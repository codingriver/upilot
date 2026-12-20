import asyncio
from types import SimpleNamespace

import pytest
from pydantic import ValidationError

from upilot_mcp.assetprobe_contract import (AUDIT_TYPES, FORWARD, REVERSE, PREFAB, SCENE,
    AuditScanRequest, AuditResultsRequest)
from upilot_mcp.domain.assetprobe_service import AssetProbeDomainService, observe_assetprobe_capabilities
from upilot_mcp.domain.status_service import StatusDomainService
from upilot_mcp.responses import ok, fail
from upilot_mcp.tool_registry import REGISTRY, dispatch_public_tool
from upilot_mcp.mcp_tools import assetprobe_tools
from upilot_mcp.output_paths import ASSETPROBE_REPORTS, EXPIRABLE_ROOTS

SCAN = "36db56ec-00c7-425e-b28b-662a463d1510"
LIFETIME = "server-original"


class Dispatcher:
    def __init__(self, *replies):
        self.replies = list(replies)
        self.calls = []

    async def call(self, request_id, command, payload, **kwargs):
        self.calls.append((command, payload, kwargs))
        assert self.replies, command
        value = self.replies.pop(0)
        if callable(value):
            return await value()
        return value


def service(*replies):
    result = AssetProbeDomainService()
    result.dispatcher = Dispatcher(*replies)
    result.server = SimpleNamespace(state=SimpleNamespace(lifecycle_id=LIFETIME, _project_path="fixture"),
        session_manager=SimpleNamespace(active=SimpleNamespace(session_id="bridge-original")), is_ready=lambda: True)
    return result


def request(mode="PrefabColliderStatistics"):
    scope = {"kind": "PrefabFolder", "folder": "Assets/Fixtures"}
    if mode in FORWARD:
        scope = {"kind": "Asset", "targetAssetPath": "Assets/Fixture.mat"}
    elif mode in REVERSE:
        scope = {"kind": "AssetSearch", "folder": "Assets", "targetAssetPath": "Assets/Fixture.png"}
        if mode == "SpriteExactReference":
            scope["targetLocalFileId"] = "21300000"
    elif mode == "DependencyManifest":
        return dict(scanId=SCAN, expectedServerLifecycleId=LIFETIME, auditType=mode,
                    scope={"kind":"AssetSet"}, options={"rootAssets":["Assets/Example.prefab"]})
    elif mode == "CleanupCandidates":
        scope = {"kind": "AssetFolder", "folder": "Assets/Candidates"}
    elif mode in SCENE:
        scope = {"kind": "CurrentScene"}
        if mode == "SceneObjectReference":
            scope["targetGlobalObjectId"] = "GlobalObjectId_V1-2-abcdef-1-0"
    return dict(scanId=SCAN, expectedServerLifecycleId=LIFETIME, auditType=mode,
        scope=scope, options={"componentType": "UnityEngine.Transform"} if mode == "ComponentUsage" else {})


@pytest.mark.parametrize("mode", sorted(AUDIT_TYPES))
def test_all_modes_have_explicit_valid_request_and_reject_unrelated_options(mode):
    value = request(mode)
    model = AuditScanRequest.model_validate(value)
    assert model.auditType == mode and model.wire()["scope"]["kind"] == value["scope"]["kind"]
    value["options"]["unsafeAutoRepair"] = True
    with pytest.raises(ValidationError):
        AuditScanRequest.model_validate(value)


def test_cleanup_options_roundtrip_and_invalid_roots():
    value = request("CleanupCandidates")
    options = {"keepPaths": ["Assets/Shared", "a" * 32], "reviewPaths": ["Packages/org.example/Dynamic.asset"]}
    assert AuditScanRequest.model_validate(dict(value, options=options)).wire()["options"] == options
    with pytest.raises(ValidationError):
        AuditScanRequest.model_validate(dict(value, options={"keepPaths": ["Assets/../Other"]}))
    with pytest.raises(ValidationError):
        AuditScanRequest.model_validate(dict(value, scope={"kind": "AssetFolder", "folder": "Packages/org.example"}))


@pytest.mark.parametrize("change", [
    {"auditType": "AuditConfiguration"}, {"auditType": "SessionStatistics"},
    {"auditType": "CurrentResultStatistics"}, {"auditType": "PrefabNested", "scope": {"kind": "CurrentScene"}},
    {"scope": {"kind": "PrefabFolder"}}, {"scope": {"kind": "SelectedRoot"}},
    {"scope": {"kind": "LoadedScenes"}},
    {"scope": {"kind": "PrefabFolder", "folder": "Assets/../Other"}},
    {"scope": {"kind": "PrefabFolder", "folder": "C:/Assets"}},
    {"scope": {"kind": "PrefabFolder", "folder": "Assets\\Prefabs"}},
    {"scope": {"kind": "SelectedPrefab", "targetAssetPath": "Assets/Test.mat"}},
    {"options": {"includeInactive": "false"}}, {"options": {"maxDepth": 1}},
    {"timeoutSec": True}, {"timeoutSec": 59}, {"timeoutSec": 7201},
    {"rules": {"source": "project"}}, {"rules": {"source": "inline"}},
    {"rules": {"source": "none", "template": {}}},
    {"rules": {"source": "inline", "template": {"ignoreRules": [{"pattern": "x", "delete": True}]}}},
])
def test_bad_scope_options_rules_and_budgets_rejected_before_dispatch(change):
    value = {**request(), **change}
    with pytest.raises(ValidationError):
        AuditScanRequest.model_validate(value)


def test_dedicated_routes_no_task_queue_or_replay_and_lost_reply_retains_scan_identity():
    async def run():
        s = service(fail("r", "TIMEOUT", "unknown reply"), ok("r", {"scanId": SCAN, "terminal": False}),
                    ok("r", {"scanId": SCAN, "cancelAccepted": True}))
        value = request()
        result = await s.assetprobe_scan(SCAN, LIFETIME, value["auditType"], value["scope"])
        assert not result.ok and result.error.detail["scanId"] == SCAN
        assert len(s.dispatcher.calls) == 1 and not hasattr(s, "_async_tasks")
        assert s.dispatcher.calls[0][1]["serverLifecycleId"] == LIFETIME
        assert s.dispatcher.calls[0][1]["timeoutSec"] == 600
        observed = await s.assetprobe_status(SCAN)
        cancelled = await s.assetprobe_cancel(SCAN)
        assert observed.ok and cancelled.ok
        assert [entry[0] for entry in s.dispatcher.calls] == ["assetprobe.scan", "assetprobe.status", "assetprobe.cancel"]
    asyncio.run(run())


def test_restart_rejects_new_start_but_permits_read_and_cancel_original_identity():
    async def run():
        s = service(ok("r", {"scanId": SCAN}), ok("r", {"scanId": SCAN}))
        s.server.state.lifecycle_id = "replacement"
        value = request()
        result = await s.assetprobe_scan(SCAN, LIFETIME, value["auditType"], value["scope"])
        assert not result.ok and result.error.code == "ASSETPROBE_SERVER_LIFETIME_MISMATCH"
        assert not s.dispatcher.calls
        assert (await s.assetprobe_status(SCAN)).ok
        assert (await s.assetprobe_cancel(SCAN)).ok
    asyncio.run(run())


def test_response_identity_mismatch_never_claims_success():
    async def run():
        s = service(ok("r", {"scanId": "other", "terminal": True, "coverageComplete": True}))
        result = await s.assetprobe_status(SCAN)
        assert not result.ok and result.error.code == "ASSETPROBE_IDENTITY_MISMATCH"
    asyncio.run(run())


def test_results_preserve_query_and_token_and_are_bounded():
    async def run():
        s = service(ok("r", {"scanId": SCAN, "items": [], "coverageComplete": False}))
        result = await s.assetprobe_results(SCAN, page_size=1000, view="prefabSummary", filters={"isTrigger": False},
            search="Fixture", sort_by="Path", descending=True, continuation_token="original-token")
        assert result.ok and not result.data["coverageComplete"]
        payload = s.dispatcher.calls[0][1]
        assert payload["continuationToken"] == "original-token" and payload["filters"]["isTrigger"] is False
        assert payload["view"] == "prefabSummary" and payload["pageSize"] == 1000
        for bad in (0, 1001, True, "200"):
            response = await s.assetprobe_results(SCAN, page_size=bad)
            assert not response.ok
        assert not (await s.assetprobe_results(SCAN, continuation_token="x" * 513)).ok
        assert len(s.dispatcher.calls) == 1
    asyncio.run(run())


def test_static_registration_and_proxy_strict_schema_matches_domain():
    async def run():
        for name in ("scan", "status", "results", "cancel"):
            descriptor = REGISTRY.resolve("unity_assetprobe_" + name)
            assert descriptor.feature == "assetprobe" and not descriptor.requires_write_access
        assert not REGISTRY.resolve("unity_assetprobe_scan").idempotent
        assert REGISTRY.resolve("unity_assetprobe_scan").required_editor_mode == "edit"
        s = service(ok("r", {"scanId": SCAN}))
        value = request()
        value["rules"] = {"source": "inline", "template": {"ignoreRules": [{"target": "AssetPath", "pattern": "Test"}]}}
        result = await dispatch_public_tool(s, "unity_assetprobe_scan", value)
        assert result.ok and s.dispatcher.calls[0][1]["rules"]["template"]["ignoreRules"][0]["pattern"] == "Test"
        result = await dispatch_public_tool(s, "unity_assetprobe_scan", {**value, "timeoutSec": "600"})
        assert not result.ok and len(s.dispatcher.calls) == 1
    asyncio.run(run())


def catalog(**changes):
    return {"protocolVersion": 1, "compiled": True, "enabled": False, "callableNow": False,
            "reason": "ASSETPROBE_DISABLED", "supportedAudits": [], **changes}


def test_capability_disabled_missing_invalid_and_disconnected_are_distinct():
    async def run():
        s = service(ok("r", catalog()))
        result = await observe_assetprobe_capabilities(s)
        assert result["observationStatus"] == "observed" and result["compiled"] and not result["enabled"]
        s = service(fail("r", "COMMAND_NOT_FOUND", "old bridge"))
        result = await observe_assetprobe_capabilities(s)
        assert result["compiled"] is False and result["reason"] == "ASSETPROBE_MODULE_UNAVAILABLE"
        s = service(ok("r", catalog(compiled="true")))
        result = await observe_assetprobe_capabilities(s)
        assert result["compiled"] is None and not result["callableNow"]
        s = service()
        s.server.is_ready = lambda: False
        result = await observe_assetprobe_capabilities(s)
        assert result["compiled"] is None and not s.dispatcher.calls
    asyncio.run(run())


def test_late_capability_reply_from_replaced_session_is_unknown():
    async def run():
        started, release = asyncio.Event(), asyncio.Event()
        async def held_reply():
            started.set()
            await release.wait()
            return ok("r", catalog(enabled=True, callableNow=True))
        s = service(held_reply)
        task = asyncio.create_task(observe_assetprobe_capabilities(s))
        try:
            await started.wait()
            assert not task.done()
            s.server.session_manager.active = SimpleNamespace(session_id="new-bridge")
            release.set()
            result = await task
            assert not result["callableNow"] and result["reason"] == "ASSETPROBE_CAPABILITY_IDENTITY_CHANGED"
        finally:
            release.set()
            if not task.done():
                await task
    asyncio.run(run())


@pytest.mark.parametrize("missing", [False, True])
def test_capabilities_get_marks_scan_unavailable_but_preserves_disabled_observers(missing):
    async def run():
        s = service(fail("r", "COMMAND_NOT_FOUND", "module absent") if missing else ok("r", catalog()),
                    *(fail("r", "COMMAND_NOT_FOUND", "optional plugin absent") for _ in range(3)))
        async def status(**kwargs):
            return ok("r", {"capabilities": {"existing": True}})
        async def execution():
            return ok("r", {})
        async def steps():
            return {"observationStatus": "observed"}
        s.mcp_status = status
        s.execution_capabilities = execution
        s._observe_step_capabilities = steps
        s._registry_tools_snapshot = lambda **kwargs: [
            {"name": "unity_assetprobe_" + name, "feature": "assetprobe", "callableNow": True}
            for name in ("scan", "status", "results", "cancel")]
        response = await StatusDomainService.capabilities_get(s)
        assert response.ok and response.data["capabilities"]["existing"]
        entries = response.data["tools"]
        assert not entries[0]["callableNow"]
        assert all(entry["callableNow"] is (not missing) for entry in entries[1:])
        assert [call[0] for call in s.dispatcher.calls] == ["assetprobe.status", "memory.capabilities", "ugui.layout.catalog", "rendering.capabilities"]
        assert all(item["compiled"] is False for item in response.data["capabilities"]["editorPlugins"].values())
    asyncio.run(run())


def test_assetprobe_reports_are_managed_outputs_not_state():
    assert str(ASSETPROBE_REPORTS).replace("\\", "/") == "Logs/UPilot/Reports/AssetProbe"
    assert ASSETPROBE_REPORTS in EXPIRABLE_ROOTS
