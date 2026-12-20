import asyncio
import copy
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from upilot_mcp import mcp_stdio_server as runtime
from upilot_mcp.domain.resource_service import ResourceDomainService
from upilot_mcp.domain.status_service import StatusDomainService
from upilot_mcp.domain.task_service import TaskDomainService
from upilot_mcp.responses import fail, ok
from upilot_mcp.tool_facade import McpToolFacade
from upilot_mcp.tool_registry import (
    REGISTRY, _normalize_proxy_arguments, proxy_argument_schema,
    task_target_retryable, without_schema_titles,
)


LEGACY_CALLS = {
    "unity_build_start": {"buildTarget": "StandaloneWindows64", "outputPath": "Builds/Test"},
    "unity_flow_control": {"operationId": "op", "runId": "run", "commandId": "cmd", "command": "Pause"},
    "unity_monohook_tracing_configure": {"masterEnabled": False},
    "unity_monohook_tracing_events": {"maxCount": 3},
    "unity_reflection_call": {"typeName": "System.Math", "methodName": "Abs"},
    "unity_reflection_find": {"typeName": "UnityEngine.Transform", "methodName": "Find"},
    "unity_reflection_operation_cancel": {"operationId": "op"},
    "unity_reflection_operation_status": {"operationId": "op"},
    "unity_reflection_operation_wait": {"operationId": "op", "timeoutSec": 1},
    "unity_screenshot_compare": {"baselinePath": "a.png", "candidatePath": "b.png"},
    "unity_screenshot_pixel_stats": {"path": "a.png", "histogramBins": 8},
    "unity_type_exists": {"typeName": "UnityEngine.Transform"},
}
NON_REPEATABLE = ["unity_editor_undo", "unity_editor_redo", "unity_editor_execute_command", "unity_open_editor", "unity_build_start"]


def test_every_public_tool_and_proxy_share_fields_required_flags_and_defaults():
    facade = object.__new__(McpToolFacade)
    for tool in asyncio.run(runtime.mcp.list_tools()):
        descriptor = REGISTRY.resolve(tool.name)
        entries = proxy_argument_schema(getattr(facade, descriptor.facade_method), tool.name)
        props = tool.inputSchema.get("properties", {})
        assert {e["name"] for e in entries} == set(props), tool.name
        assert {e["name"] for e in entries if e["required"]} == set(tool.inputSchema.get("required", [])), tool.name
        for entry in entries:
            field = props[entry["name"]]
            assert ("default" in entry) == ("default" in field), (tool.name, entry)
            if "default" in entry:
                assert entry["default"] == field["default"], (tool.name, entry)
            assert entry.get("schema") == {k: v for k, v in field.items() if k != "default"}, (tool.name, entry)


@pytest.mark.parametrize("name,arguments", LEGACY_CALLS.items())
def test_public_and_existing_proxy_spellings_normalize_equally_and_reject_conflicts(name, arguments):
    facade = object.__new__(McpToolFacade)
    method = getattr(facade, REGISTRY.resolve(name).facade_method)
    mapping = {entry["name"]: entry["facadeName"] for entry in proxy_argument_schema(method, name)}
    legacy = {mapping[k]: v for k, v in arguments.items()}
    public_result, error = _normalize_proxy_arguments(method, arguments, name)
    assert error is None
    assert _normalize_proxy_arguments(method, legacy, name) == (public_result, None)
    duplicate = next(k for k in arguments if mapping[k] != k)
    _, error = _normalize_proxy_arguments(method, {**arguments, mapping[duplicate]: arguments[duplicate]}, name)
    assert error["duplicateArguments"]
    _, error = _normalize_proxy_arguments(method, {**arguments, "unexpectedField": 1}, name)
    assert error["unknownArguments"] == ["unexpectedField"]


def test_proxy_uses_public_defaults_and_does_not_accept_new_aliases():
    facade = object.__new__(McpToolFacade)
    args, error = _normalize_proxy_arguments(facade.ensure_ready, {}, "unity_ensure_ready")
    assert error is None and args["timeout_s"] == 120
    _, error = _normalize_proxy_arguments(facade.ensure_ready, {"timeout_s": 1}, "unity_ensure_ready")
    assert error["unknownArguments"] == ["timeout_s"]


@pytest.mark.parametrize("name", NON_REPEATABLE)
@pytest.mark.parametrize("proxy", [False, True])
def test_non_idempotent_unknown_result_is_never_replayed(name, proxy):
    service = TaskDomainService()
    service._dispatch_tool = AsyncMock(side_effect=TimeoutError("response lost after execution"))
    tool, args = ("unity_tool_call", {"toolName": name, "args": {}}) if proxy else (name, {})
    assert not task_target_retryable(tool, args)
    rejected = asyncio.run(service.task_execute("test", tool, args, retry_count=1))
    assert rejected.error.code == "TASK_RETRY_UNSAFE"
    service._dispatch_tool.assert_not_awaited()
    unknown = asyncio.run(service.task_execute("test", tool, args, retry_count=0))
    assert unknown.error.code == "TASK_FAILED"
    assert service._dispatch_tool.await_count == 1


@pytest.mark.parametrize("query,expected", [
    ("截图", "unity_fast_capture"), ("帮我截图", "unity_fast_capture"),
    ("帮我截图对比", "unity_screenshot_compare"), ("帮我证据截图", "unity_snapshot_capture"),
    ("screenshot", "unity_fast_capture"), ("take screenshot", "unity_fast_capture"),
    ("编译错误", "unity_compile_errors"), ("compile errors", "unity_compile_errors"),
    ("ＵＮＩＴＹ＿ＣＯＭＰＩＬＥ＿ＥＲＲＯＲＳ", "unity_compile_errors"),
    ("测试目录", "unity_automation_tests_catalog"),
])
def test_search_handles_bilingual_intent_and_unicode_normalization(query, expected):
    found = REGISTRY.find(query=query, limit=5)
    assert found[0]["name"] == expected
    assert "csharp_eval" not in {item["name"] for item in found}


def test_search_empty_browse_unknown_text_and_exact_match_remain_distinct():
    assert REGISTRY.find(query="", limit=3)
    for query in ("毫无关联的检索词", "zzzauditnomatch", "!!!"):
        assert REGISTRY.find(query=query) == []
    assert [t["name"] for t in REGISTRY.find(query="unity_compile_errors")] == ["unity_compile_errors"]


def test_schema_projection_preserves_title_fields_defaults_examples_and_validation():
    schema = {"title": "Input", "type": "object", "required": ["title"],
              "properties": {"title": {"title": "Title", "type": "string", "minLength": 1},
                             "options": {"type": "object", "default": {"title": "default"},
                                         "examples": [{"title": "example"}], "properties": {"title": {"title": "Nested", "enum": ["a"]}}}}}
    original = copy.deepcopy(schema)
    compact = without_schema_titles(schema)
    assert schema == original
    assert compact["required"] == ["title"]
    assert compact["properties"]["title"] == {"type": "string", "minLength": 1}
    assert compact["properties"]["options"]["default"] == {"title": "default"}
    assert compact["properties"]["options"]["examples"] == [{"title": "example"}]
    assert compact["properties"]["options"]["properties"]["title"] == {"enum": ["a"]}
    tools = {tool.name: tool for tool in asyncio.run(runtime.mcp.list_tools())}
    for name in ["unity_console_capture_start", "execution_session", "unity_profiler_capture_start"]:
        assert "title" in tools[name].inputSchema["properties"]
    for tool in tools.values():
        assert without_schema_titles(tool.inputSchema) == tool.inputSchema


def test_summary_preserves_scene_data_context_truth_and_failure_evidence():
    context = {"projectId": "project", "projectPath": "D:/project", "sessionId": "session", "producerEpoch": "epoch", "sequence": 3,
               "ready": False, "authoritative": False, "isStale": True, "blockedReason": "reloading",
               "verificationPending": True, "errorsVerified": False, "lastCompileVerifiedAt": 0,
               "flowDeadline": {"deadlineAt": 42}, "unityState": {"diagnostic": "long detail"}}
    reply = ok("request", {"scenes": [{"scenePath": "Assets/A.unity", "isDirty": True}]}, context=context)
    service = ResourceDomainService()
    service.dispatcher = SimpleNamespace(call=AsyncMock(return_value=reply))
    summary = asyncio.run(service.scene_list("summary"))
    wire = runtime._payload(summary).structuredContent
    assert wire["data"] == reply.data
    for key in set(context) - {"unityState"}:
        assert wire["context"][key] == context[key]
    assert wire["context"]["omittedFields"] == ["unityState"]
    assert "unityState" in context
    failure = fail("request", "UNKNOWN_RESULT", "Original evidence", {"originalId": "id"}, context=context)
    failure.detail_level = "summary"
    assert runtime._payload(failure).structuredContent["context"] == context
    assert runtime._payload(failure).structuredContent["error"]["detail"] == {"originalId": "id"}


@pytest.mark.parametrize("connected", [False, True])
def test_status_summary_keeps_identity_staleness_and_verification_without_inventing_readiness(monkeypatch, connected):
    execution = {"ready": False, "authoritative": False, "isStale": True, "blockedReason": "unverified",
                 "compilePhase": "verifying", "compileEvidenceUnavailableReason": "pending",
                 "compileStartupObservation": None, "errorsVerified": False, "verificationPending": True,
                 "compileRequestId": "compile", "lastCompileVerifiedAt": 0, "producerEpoch": "epoch",
                 "sessionId": "session", "sequence": 4, "unityState": {"detail": "large"}}
    service = StatusDomainService()
    service.server = SimpleNamespace(
        session_manager=SimpleNamespace(active=None), is_ready=lambda: connected,
        state=SimpleNamespace(execution_state=lambda: copy.deepcopy(execution),
                              compile=SimpleNamespace(status="running", error_count=0, warning_count=0, started_at=1, finished_at=0)),
        bridge_readiness_status=lambda: {"bridgeReady": connected, "businessAdmissionOpen": False,
                                        "maintenanceOwnerId": "maintenance", "maintenanceDeadlineAtUtcMs": 42},
        mcp_label="test", host="127.0.0.1", port=0)
    service.dispatcher = SimpleNamespace(timeout_policy_snapshot=lambda: {})
    service._status_project_root = lambda: None
    service._startup_record_exists = lambda root: False
    service._read_startup_summary = lambda *args: {}
    service._read_server_restart_summary = lambda *args: {}
    service._get_verified_unity_process_identity = lambda *args: (0, {})
    monkeypatch.setattr("upilot_mcp.domain.status_service.read_maintenance_summary", lambda *args: {})
    full = asyncio.run(service.mcp_status(include_capabilities=False))
    summary = asyncio.run(service.mcp_status(include_capabilities=False, detail_level="summary"))
    assert full.data["editor"]["unityState"] == execution["unityState"]
    for key in ("connected", "serverReady", "bridgeReady", "paths", "session", "runtimeIdentity", "compile",
                "businessAdmissionOpen", "maintenanceOwnerId", "maintenanceDeadlineAtUtcMs"):
        assert summary.data[key] == full.data[key]
    for key in set(execution) - {"unityState", "compileStartupObservation"}:
        assert summary.data["editor"][key] == execution[key]
    assert summary.data["editor"]["source"] == "cache"
    assert "executionState" in summary.data["omittedFields"]
    assert "unityState" in summary.data["editor"]["omittedFields"]


def test_discovery_summary_is_opt_in_and_preserves_candidates_without_duplicate_arrays(monkeypatch):
    service = StatusDomainService()
    rows = [{"name": "unity_type_exists", "exactMatch": True, "callableNow": False, "unavailableReason": "UNITY_NOT_CONNECTED",
             "proxyArguments": [{"name": "typeName"}], "facade_method": "type_exists"}]
    service._registry_tools_snapshot = lambda **kwargs: copy.deepcopy(rows)
    full = asyncio.run(service.tools_find(query="unity_type_exists"))
    summary = asyncio.run(service.tools_find(query="unity_type_exists", detail_level="summary"))
    assert full.data["exactMatches"] == rows and full.detail_level == "full"
    assert summary.data["tools"][0]["unavailableReason"] == "UNITY_NOT_CONNECTED"
    assert "proxyArguments" not in summary.data["tools"][0]
    assert "exactMatches" not in summary.data


def test_catalog_summary_preserves_all_ids_and_availability_without_mutating_full_data():
    original = {"version": 1, "definitions": [{"path": "a.flow.yaml", "valid": False, "requestJson": "large", "diagnostics": ["bad"]}],
                "sourceRootDirectory": "Packages/tests", "sourceDiscoveryComplete": False,
                "sourceDiscoveryDiagnostics": [{"code": "FLOW_SOURCE_SCAN_FAILED"}],
                "sources": [{"path": "a.flow.yaml", "sourceFormat": "yaml", "unvalidated": True,
                             "document": {"selection": [{"selectionId": "selected", "caseId": "case"}]}, "diagnostics": ["bad"]}],
                "steps": [{"stepId": "s", "description": "do something", "metadata": {"large": "schema"}}],
                "availability": [{"stepId": "s", "status": "Unavailable", "reason": "missing provider"}]}
    service = TaskDomainService()
    service.dispatcher = SimpleNamespace(call=AsyncMock(side_effect=lambda *a, **kw: ok("request", copy.deepcopy(original))))
    full = asyncio.run(service.automation_tests_catalog())
    summary = asyncio.run(service.automation_tests_catalog("summary"))
    assert full.data == original
    assert [s["stepId"] for s in summary.data["steps"]] == ["s"]
    assert summary.data["steps"][0]["availability"] == original["availability"][0]
    assert summary.data["definitions"][0]["diagnostics"] == ["bad"]
    assert "requestJson" not in summary.data["definitions"][0]
    assert "metadata" not in summary.data["steps"][0]
    for key in ("sources", "sourceRootDirectory", "sourceDiscoveryComplete", "sourceDiscoveryDiagnostics"):
        assert summary.data[key] == original[key]


@pytest.mark.parametrize("kind", ["scene_list", "automation_tests_catalog", "mcp_status", "tools_find"])
def test_invalid_detail_is_rejected_before_dispatch_or_status_reads(kind):
    facade = object.__new__(McpToolFacade)
    result = asyncio.run(getattr(facade, kind)(detail_level="invalid"))
    assert result.error.code == "INVALID_DETAIL_LEVEL"
