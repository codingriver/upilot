import asyncio
import json
from pathlib import Path
from types import SimpleNamespace

import pytest
from pydantic import ValidationError

from upilot_mcp import mcp_stdio_server as runtime
from upilot_mcp.domain.editor_plugin_service import EditorPluginDomainService, COMMANDS, START_TOOLS, observe_editor_plugin_capabilities
from upilot_mcp.mcp_tools.memory_explorer_tools import MemoryStart
from upilot_mcp.mcp_tools.ugui_layout_tools import LayoutStart, LayoutApply, LayoutParameters
from upilot_mcp.mcp_tools.rendering_diagnostics_tools import RenderingScan, RenderingQuery, RenderingOverlay, RenderingEvidence
from upilot_mcp.responses import ok, fail
from upilot_mcp.tool_registry import REGISTRY, _PUBLIC_TOOL_HANDLERS

ID = "36db56ec-00c7-425e-b28b-662a463d1510"
LIFETIME = "original-server"

class Dispatcher:
    def __init__(self, response=None): self.calls = []; self.response = response
    async def call(self, request_id, command, payload, **kwargs):
        self.calls.append((command, payload))
        return self.response or ok(request_id, {"requestId": payload.get("requestId")})

def service():
    value = EditorPluginDomainService()
    value.server = SimpleNamespace(state=SimpleNamespace(lifecycle_id=LIFETIME, _project_path="fixture"),
        session_manager=SimpleNamespace(active=SimpleNamespace(session_id="bridge")), is_ready=lambda: True)
    value.dispatcher = Dispatcher()
    return value

@pytest.mark.parametrize("model", [MemoryStart, LayoutStart, RenderingScan])
def test_mutation_schema_rejects_unknown_authorization_and_bool_budget(model):
    request = {"requestId": ID, "expectedServerLifecycleId": LIFETIME}
    model.model_validate(request)
    with pytest.raises(ValidationError): model.model_validate({**request, "authorization": {"parentRunId": "forged"}})
    with pytest.raises(ValidationError): model.model_validate({**request, "schemaVersion": 2})
    if model is not LayoutStart:
        with pytest.raises(ValidationError): model.model_validate({**request, "timeoutSeconds": True})

def test_lifetime_mismatch_and_invalid_payload_never_dispatch():
    async def run():
        value = service()
        response = await value.editor_plugin_request("memory.start", {"requestId": ID, "expectedServerLifecycleId": "old"})
        assert not response.ok and response.error.code == "PLUGIN_SERVER_LIFETIME_MISMATCH"
        assert not value.dispatcher.calls
        response = await value.editor_plugin_request("rendering.scan", {"requestId": ID, "expectedServerLifecycleId": LIFETIME, "authorization": {}})
        assert not response.ok and not value.dispatcher.calls
        response = await value.editor_plugin_request("arbitrary.execute", {})
        assert not response.ok and not value.dispatcher.calls

    asyncio.run(run())

def test_one_dispatch_preserves_original_id_and_does_not_replay_unknown_effect():
    async def run():
        value = service(); value.dispatcher.response = fail("wire", "TIMEOUT", "Reply unavailable")
        response = await value.editor_plugin_request("memory.start", {"requestId": ID, "expectedServerLifecycleId": LIFETIME})
        assert len(value.dispatcher.calls) == 1
        assert value.dispatcher.calls[0][1]["requestId"] == ID
        assert value.dispatcher.calls[0][1]["serverLifecycleId"] == LIFETIME
        assert response.error.detail["requestId"] == ID
        assert "do not replay" in response.error.detail["nextAction"]

    asyncio.run(run())

def test_capabilities_keep_missing_and_identity_changed_unknown():
    async def run():
        value = service()
        class Missing:
            async def call(self, request_id, command, payload, **kwargs):
                return fail(request_id, "COMMAND_NOT_FOUND", "Excluded module")
        value.dispatcher = Missing()
        result = await observe_editor_plugin_capabilities(value)
        assert len(result) == 3
        assert all(x["compiled"] is False and x["callableNow"] is False for x in result.values())
        class Changed:
            async def call(self, request_id, command, payload, **kwargs):
                value.server.state.lifecycle_id += "new"
                return ok(request_id, {"protocolVersion":1, "compiled":True, "enabled":True, "callableNow":True, "reason":""})
        value.dispatcher = Changed()
        result = await observe_editor_plugin_capabilities(value)
        assert all(not x["callableNow"] and x["reason"] == "PLUGIN_CAPABILITY_IDENTITY_CHANGED" for x in result.values())

    asyncio.run(run())

def test_pages_bind_snapshot_and_queries():
    with pytest.raises(ValidationError): RenderingQuery.model_validate({"requestId": ID, "offset":100})
    value = RenderingQuery.model_validate({"requestId":ID,"offset":100,"expectedSnapshotId":"snapshot","queryKey":"original"})
    assert value.offset == 100
    with pytest.raises(ValidationError): LayoutApply.model_validate({"requestId":ID,"expectedServerLifecycleId":LIFETIME,"planId":"plan"})

def test_overlay_requires_original_domain_and_evidence_keeps_two_original_ids():
    identity = {"requestId":ID, "expectedServerLifecycleId":LIFETIME}
    with pytest.raises(ValidationError): RenderingOverlay.model_validate({**identity,"scanId":"scan","windowWireId":"42"})
    assert RenderingOverlay.model_validate({**identity,"scanId":"scan","windowWireId":"42","domainId":"original"}).domainId == "original"
    request = RenderingEvidence.model_validate({**identity,"scanId":"scan-a","sampleId":"sample-b"})
    assert request.scanId == "scan-a" and request.sampleId == "sample-b"

@pytest.mark.parametrize("value", [float("nan"), float("inf"), float("-inf")])
def test_layout_rejects_nonfinite_geometry_and_color(value):
    with pytest.raises(ValidationError): LayoutParameters.model_validate({"width":value})
    with pytest.raises(ValidationError): LayoutParameters.model_validate({"color":{"r":value}})

def test_explicit_tool_groups_permissions_and_no_generic_public_dispatch():
    for name in ("unity_ugui_apply", "unity_ugui_document_apply", "unity_ugui_reference_apply", "unity_rendering_sample_start"):
        descriptor = REGISTRY.resolve(name)
        assert descriptor.requires_write_access and not descriptor.idempotent
    assert not REGISTRY.resolve("unity_rendering_scan").requires_write_access
    assert REGISTRY.resolve("unity_rendering_sample_start").required_editor_mode == "play"
    assert REGISTRY.resolve("unity_editor_plugin_request") is None
    for name in ("unity_ugui_capture_cancel", "unity_memory_cancel", "unity_rendering_cancel", "unity_rendering_sample_cancel", "unity_rendering_overlay_stop"):
        assert name not in START_TOOLS, "Original cleanup must remain discoverable when a plugin is busy or disabled."

def test_direct_mcp_write_route_uses_permission_gate(monkeypatch):
    async def run():
        rejected = object()
        monkeypatch.setattr(runtime, "_reject_write_if_unapproved", lambda name: rejected)
        result = await _PUBLIC_TOOL_HANDLERS["unity_ugui_apply"]({"requestId":ID,"planId":"p","token":"t","expectedServerLifecycleId":LIFETIME})
        assert result is rejected

    asyncio.run(run())

def test_core_has_no_reverse_plugin_references_and_feature_assemblies_are_separate():
    root = Path(__file__).parents[2]
    core = json.loads((root / "Editor/Core/UPilot.Editor.asmdef").read_text(encoding="utf-8-sig"))
    assert not any(any(word in ref for word in ("MemoryExplorer", "UGUILayout", "RenderingDiagnostics")) for ref in core["references"])
    paths = [root / "Editor/MemoryExplorer/Core/UPilot.MemoryExplorer.Core.asmdef",
             root / "Editor/MemoryExplorer/Editor/UPilot.MemoryExplorer.Editor.asmdef",
             root / "Editor/UGUILayout/UPilot.UGUILayout.Editor.asmdef",
             root / "Editor/RenderingFacts/UPilot.Rendering.Facts.Editor.asmdef",
             root / "Editor/RenderingDiagnostics/UPilot.RenderingDiagnostics.Editor.asmdef"]
    definitions = [json.loads(p.read_text(encoding="utf-8-sig")) for p in paths]
    assert len({item["name"] for item in definitions}) == len(paths)
    assert definitions[0]["noEngineReferences"] is True
    for item in definitions:
        assert "UPilot.Editor" not in item.get("references", [])

def test_frame_debugger_contract_and_permissions():
    for action in ("start", "select", "stop", "events", "status", "details"):
        name = "unity_frame_debugger_" + action
        descriptor = REGISTRY.resolve(name)
        writing = action in ("start", "select", "stop")
        assert descriptor.requires_write_access == writing
        assert descriptor.idempotent != writing
        assert (name in START_TOOLS) == (action == "start")

    async def check():
        owner = service()
        for action, args in [
            ("events", {"offset": 1}), ("events", {"limit": 501}),
            ("start", {"expectedServerLifecycleId": "stale"}),
            ("start", {"timeoutSeconds": True, "expectedServerLifecycleId": LIFETIME}),
            ("select", {"eventIndex": 0}), ("details", {"eventIndex": -1, "expectedSnapshotId": "s"}),
        ]:
            result = await owner.editor_plugin_request("rendering.frameDebugger." + action, {"requestId": ID, **args})
            assert not result.ok
        assert not owner.dispatcher.calls
        result = await owner.editor_plugin_request("rendering.frameDebugger.start",
            {"requestId": ID, "expectedServerLifecycleId": LIFETIME})
        assert result.ok and len(owner.dispatcher.calls) == 1
        assert owner.dispatcher.calls[0][1]["timeoutSeconds"] == 120

    asyncio.run(check())
