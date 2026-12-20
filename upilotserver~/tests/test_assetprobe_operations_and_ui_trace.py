import asyncio
from types import SimpleNamespace

import pytest

from upilot_mcp import mcp_stdio_server as runtime
from upilot_mcp.domain.assetprobe_service import AssetProbeDomainService
from upilot_mcp.domain.test_service import TestDomainService
from upilot_mcp.maintenance_admission import tool_block, command_block
from upilot_mcp.responses import ok, fail
from upilot_mcp.tool_registry import REGISTRY, task_target_retryable, without_schema_titles


SOURCE = {"guid": "a" * 32, "localFileId": "9223372036854775807"}
TARGET = {"guid": "b" * 32, "localFileId": "21300000"}


class Dispatcher:
    def __init__(self, response=None):
        self.calls = []
        self.response = response or ok("wire", {"requestId": "original", "operationTaskId": "task"})

    async def call(self, request_id, command, payload, **kwargs):
        self.calls.append((command, payload, kwargs))
        return self.response


def service(cls=AssetProbeDomainService, response=None):
    instance = cls()
    instance.dispatcher = Dispatcher(response)
    instance.server = SimpleNamespace(state=SimpleNamespace(lifecycle_id="server-original"))
    return instance


def test_preview_preserves_exact_sprite_identity_selection_and_fixed_owner():
    async def run():
        s = service()
        for selected in (None, [], ["component/property"]):
            result = await s.assetprobe_sprite_replace_preview("preview", "server-original", SOURCE, TARGET,
                ["Assets/Fixtures"], selected_item_ids=selected)
            assert result.ok
            command, payload, _ = s.dispatcher.calls[-1]
            assert command == "assetprobe.sprite_replace.preview"
            assert payload["source"] == SOURCE and payload["target"] == TARGET
            assert payload["selectedItemIds"] == selected
            assert payload["serverLifecycleId"] == "server-original"
            assert payload["requestId"] == "preview" and "timeoutSec" not in payload
        assert len(s.dispatcher.calls) == 3
    asyncio.run(run())


@pytest.mark.parametrize("change", [
    {"source": {**SOURCE, "localFileId": 21300000}}, {"source": {**SOURCE, "localFileId": "0"}},
    {"source": {**SOURCE, "localFileId": "9223372036854775808"}}, {"paths": []},
    {"paths": ["Assets/../Outside"]}, {"paths": ["Packages/Package"]}, {"recursive": "true"},
    {"include_image": False, "include_sprite_renderer": False}, {"request_id": " "},
])
def test_invalid_sprite_request_never_dispatches(change):
    async def run():
        s = service()
        args = dict(request_id="preview", expected_server_lifecycle_id="server-original", source=SOURCE,
                    target=TARGET, paths=["Assets/Fixtures"])
        response = await s.assetprobe_sprite_replace_preview(**{**args, **change})
        assert not response.ok and not s.dispatcher.calls
    asyncio.run(run())


def test_apply_unknown_outcome_is_returned_once_without_post_failure_probe_or_retry():
    async def run():
        original = fail("wire", "TIMEOUT", "receipt unknown", {"sideEffectsMayHaveOccurred": True})
        s = service(response=original)
        result = await s.assetprobe_sprite_replace_apply("apply", "server-original", "plan", "token")
        assert result is original and len(s.dispatcher.calls) == 1
        assert s.dispatcher.calls[0][0] == "assetprobe.sprite_replace.apply"
        assert s.dispatcher.calls[0][1]["token"] == "token"
        assert not hasattr(s, "_operations")
        s.server.state.lifecycle_id = "replacement"
        response = await s.assetprobe_sprite_replace_apply("apply", "server-original", "plan", "token")
        assert response.error.code == "ASSETPROBE_SERVER_LIFETIME_MISMATCH"
        assert len(s.dispatcher.calls) == 1
    asyncio.run(run())


def test_operation_queries_forward_ids_and_paging_without_reconstruction():
    async def run():
        missing = fail("wire", "ASSETPROBE_OPERATION_NOT_FOUND", "current domain has no result")
        s = service(response=missing)
        assert (await s.assetprobe_operations_catalog()) is missing
        assert (await s.assetprobe_operation_status("original")) is missing
        assert (await s.assetprobe_operation_results("original", offset=12, limit=500)) is missing
        assert (await s.assetprobe_operation_cancel("original")) is missing
        assert [c[0] for c in s.dispatcher.calls] == ["assetprobe.operations." + name for name in
            ("catalog", "status", "results", "cancel")]
        assert s.dispatcher.calls[2][1] == {"taskIdOrRequestId": "original", "offset": 12, "limit": 500}
        for limit in (0, 501, True):
            assert not (await s.assetprobe_operation_results("original", limit=limit)).ok
        assert len(s.dispatcher.calls) == 4
    asyncio.run(run())


def test_ui_start_preserves_unity_lifetime_and_wire_ids_then_filters_and_stops():
    async def run():
        s = service(TestDomainService)
        result = await s.monohook_tracing_ui_start("request", "unity-lifetime", ["18446744073709551615"],
            ["RectTransform.anchoredPosition"], scope="subtree", capture_stack_trace=True)
        assert result.ok
        command, payload, _ = s.dispatcher.calls[0]
        assert command == "monohook.tracing.ui.start"
        assert payload["expectedServiceLifetime"] == "unity-lifetime"
        assert payload["targetInstanceIds"] == [18446744073709551615]
        assert payload["durationSeconds"] == 30 and payload["cleanupSeconds"] == 10
        assert payload["sampleDeltas"] is False
        assert "serverLifecycleId" not in payload
        await s.monohook_tracing_ui_start("explicit", "unity-lifetime", ["42"], ["Image.sprite"], sample_deltas=True)
        assert s.dispatcher.calls[-1][1]["sampleDeltas"] is True
        await s.monohook_tracing_events()
        assert s.dispatcher.calls[-1][1] == {"maxCount": 100, "consume": False}
        await s.monohook_tracing_events(3, True, "diagnostic", "Image.sprite", "sampled_delta")
        assert s.dispatcher.calls[-1][1] == {"maxCount": 3, "consume": True,
            "diagnosticSessionId": "diagnostic", "propertyName": "Image.sprite", "observationSource": "sampled_delta"}
        await s.monohook_tracing_ui_stop("diagnostic")
        assert s.dispatcher.calls[-1][:2] == ("monohook.tracing.ui.stop", {"diagnosticSessionId": "diagnostic"})
    asyncio.run(run())


@pytest.mark.parametrize("change", [{"duration_seconds": 301}, {"duration_seconds": float("nan")},
    {"cleanup_seconds": 11}, {"target_instance_ids": []}, {"target_instance_ids": ["0"]},
    {"target_instance_ids": ["18446744073709551616"]}, {"target_instance_ids": [42]},
    {"property_names": []}, {"property_names": [" "]}, {"scope": "everything"},
    {"stack_trace_max_frames": 65}, {"stack_trace_sample_every_n": 0}])
def test_ui_invalid_request_never_starts(change):
    async def run():
        s = service(TestDomainService)
        args = dict(request_id="request", expected_service_lifetime="unity-lifetime", target_instance_ids=["42"],
                    property_names=["Image.sprite"])
        result = await s.monohook_tracing_ui_start(**{**args, **change})
        assert not result.ok and not s.dispatcher.calls
    asyncio.run(run())


def test_new_effects_cannot_be_replayed_and_public_schema_retains_old_audits():
    tools = {tool.name: tool for tool in asyncio.run(runtime.mcp.list_tools())}
    for name in ("unity_assetprobe_sprite_replace_preview", "unity_assetprobe_sprite_replace_apply",
                 "unity_assetprobe_operation_cancel", "unity_monohook_tracing_ui_start", "unity_monohook_tracing_ui_stop"):
        assert name in tools and not task_target_retryable(name, {})
    for name in ("scan", "status", "results", "cancel"):
        assert "unity_assetprobe_" + name in tools
    assert REGISTRY.resolve("unity_assetprobe_sprite_replace_apply").requires_write_access
    assert not REGISTRY.resolve("unity_assetprobe_sprite_replace_preview").requires_write_access
    assert tools["unity_assetprobe_sprite_replace_preview"].inputSchema["properties"]["selectedItemIds"]["default"] is None
    assert set(tools["unity_monohook_tracing_ui_start"].inputSchema["required"]) == {
        "requestId", "expectedServiceLifetime", "targetInstanceIds", "propertyNames"}
    assert tools["unity_monohook_tracing_ui_start"].inputSchema["properties"]["sampleDeltas"]["default"] is False
    assert not any("retry" in name or "restore" in name for name in tools if name.startswith("unity_assetprobe_"))


def test_query_and_cancel_use_existing_owner_admission_effects():
    effects = []
    server = SimpleNamespace(connection=SimpleNamespace(admission_allows=lambda effect, *_: effects.append(effect) or True))
    tool_block(server, "unity_assetprobe_operation_status")
    command_block(server, "assetprobe.operations.cancel", {})
    tool_block(server, "unity_monohook_tracing_ui_stop")
    command_block(server, "monohook.tracing.ui.start", {})
    assert effects == ["observe", "manager_control", "manager_control", "business"]


def test_late_registration_compacts_schema_and_preserves_validation():
    isolated = runtime._UPilotFastMCP("schema-test")

    @isolated.tool()
    def echo(title: str):
        return title

    schema = asyncio.run(isolated.list_tools())[0].inputSchema
    assert without_schema_titles(schema) == schema and "title" in schema["properties"]
