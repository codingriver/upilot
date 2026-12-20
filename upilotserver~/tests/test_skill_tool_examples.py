"""Validate documented requests against registered tools, without dispatching them."""
from __future__ import annotations

import asyncio
import importlib.util
import json
from pathlib import Path
from unittest.mock import AsyncMock
import re

from jsonschema import Draft202012Validator, ValidationError
import pytest

from upilot_mcp import mcp_stdio_server as runtime
from upilot_mcp.mcp_tools import execution_tools, monohook_tools, resource_tools  # noqa: F401


ROOT = Path(__file__).resolve().parents[2]
EXAMPLE = re.compile(r"<!-- mcp-example: ([a-z_]+) -->\s*```json\s*(.*?)\s*```", re.DOTALL)


def _validate(name: str, arguments: dict) -> None:
    tool = runtime.mcp._tool_manager.get_tool(name)
    assert tool is not None, f"Unregistered documented tool: {name}"
    # MCP's model can ignore unknown fields; examples must never advertise them.
    schema = {**tool.parameters, "additionalProperties": False}
    Draft202012Validator(schema).validate(arguments)


def test_documented_tool_requests_match_public_schema():
    covered = set()
    for path in sorted((ROOT / "skills").glob("*/references/*.md")):
        for match in EXAMPLE.finditer(path.read_text(encoding="utf-8")):
            name, source = match.groups()
            try:
                _validate(name, json.loads(source))
            except (ValueError, ValidationError) as error:
                pytest.fail(f"{path.relative_to(ROOT)}: {name}: {error}")
            covered.add(name)
    assert {"csharp_validate", "csharp_object_dump", "unity_asset_copy",
            "unity_menu_execute", "unity_monohook_tracing_configure", "unity_monohook_tracing_events"} <= covered


def test_public_schema_rejects_the_observed_documentation_drift():
    with pytest.raises(ValidationError):
        _validate("csharp_validate", {
            "code": "value + 2", "variableTypes": [{"name": "value", "typeName": "System.Int32"}],
        })
    for field in ("updateExecutionMode", "executionMode", "updateAutoApplyOnPlayMode", "autoApplyOnPlayMode"):
        with pytest.raises(ValidationError):
            _validate("unity_monohook_tracing_configure", {field: True})


@pytest.mark.parametrize(("prompt", "owner"), [
    ("只读最近 10 条事件", "upilot-tracer"), ("断言某方法没调用", "upilot-flow"),
    ("Case 方法 P95", "upilot-flow"), ("帧耗时", "upilot-diagnostics"), ("只校验计划", "upilot-flow"),
])
def test_user_intent_has_one_documented_primary_route(prompt, owner):
    # Static routing contract, not an inference-time evaluation of an external model.
    rules = (ROOT / "skills/upilot-mcp/AGENTS.md.template").read_text(encoding="utf-8")
    routes = [line.split("|")[2].strip() for line in rules.splitlines()
              if line.startswith("|") and prompt in line.split("|")[1]]
    assert len(routes) == 1 and routes[0].startswith(f"`{owner}`")


@pytest.mark.parametrize("use_proxy", [False, True])
@pytest.mark.parametrize("operation", ["task_start", "task_execute"])
def test_consuming_trace_read_cannot_be_retried_before_dispatch(use_proxy, operation):
    from upilot_mcp.domain.task_service import TaskDomainService
    from upilot_mcp.tool_registry import REGISTRY, task_target_retryable
    events = "unity_monohook_tracing_events"
    name, args = ("unity_tool_call", {"toolName": events, "args": {"consume": True}}) if use_proxy else (events, {"consume": True})
    assert not REGISTRY.resolve(events).idempotent
    assert task_target_retryable("unity_tool_call", {"toolName": "unity_monohook_tracing_status", "args": {}})
    # No dispatcher, server, storage or task handle: the production boundary must reject before effects.
    reply = asyncio.run(getattr(TaskDomainService, operation)(object(), "trace", name, args, retry_count=1))
    assert not reply.ok and reply.error.code == "TASK_RETRY_UNSAFE"


def test_read_only_tracer_example_does_not_consume_or_apply():
    guide = (ROOT / "skills/upilot-tracer/references/monohook-tracing.md").read_text(encoding="utf-8")
    requests = [json.loads(body) for name, body in EXAMPLE.findall(guide) if name == "unity_monohook_tracing_events"]
    assert {"maxCount": 10, "consume": False} in requests


def test_scoped_flow_examples_keep_owners_and_zero_coverage_guards():
    path = ROOT / "skills/upilot-flow/assets/flow-authoring/scoped-observations.flow.json"
    cases = {c["caseId"]: c for c in json.loads(path.read_text(encoding="utf-8"))["caseDefinitions"]}
    actions = lambda key: cases[key]["normal"]["children"]
    assert [n["stepId"] for n in actions("existing")] == ["upilot.tracer_status", "upilot.tracer_events"]
    for case, family in [("zero", "tracer"), ("timing", "method_profiler")]:
        nodes = actions(case)
        start = next(n for n in nodes if n["stepId"] == f"upilot.{family}_install")
        stop = next(n for n in nodes if n["stepId"] == f"upilot.{family}_uninstall")
        assert nodes.index(start) < nodes.index(stop)
        assert stop["bindings"]["sessionId"]["output"] == {"nodeId": start["nodeId"], "scope": "currentCase", "path": "/sessionId"}
        assert cases[case]["finally"]["children"] == []
        checks = {n["bindings"]["actual"]["output"]["path"]: n["bindings"]["expected"]["literal"]
                  for n in nodes if n["stepId"].startswith("upilot.assert_output.")
                  and n["bindings"]["actual"]["output"]["nodeId"] == stop["nodeId"]}
        assert checks["/released"] is True
        if case == "zero":
            assert checks["/coverage"] == "Complete" and checks["/hitCount"] == 0


@pytest.mark.parametrize("rows", [["first"], ["first", "second", "unknown"], ["first", "second", "first"]])
def test_source_checker_rejects_stale_extra_and_duplicate_step_rows(tmp_path, rows):
    spec = importlib.util.spec_from_file_location("skill_check", ROOT / "skills/upilot-mcp/scripts/check_skill_pack.py")
    checker = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(checker)
    (tmp_path / "Steps.cs").write_text('[FlowStep("upilot.first")]\n[FlowStep("upilot.second")]')
    current = "| `upilot.first` |\n| `upilot.second` |"
    for name in ("builtin-step-index.md", "flow-focus-matrix.md"):
        (tmp_path / name).write_text(current)
    checker.check_builtin_step_inventories(tmp_path, tmp_path)
    for name in ("builtin-step-index.md", "flow-focus-matrix.md"):
        (tmp_path / name).write_text("\n".join(f"| `upilot.{step}` |" for step in rows))
        with pytest.raises(SystemExit):
            checker.check_builtin_step_inventories(tmp_path, tmp_path)
        (tmp_path / name).write_text(current)


@pytest.mark.parametrize("consume", [False, True])
def test_one_shot_event_read_keeps_the_requested_mode(consume):
    from upilot_mcp.domain.task_service import TaskDomainService
    from upilot_mcp.responses import ok
    service = object.__new__(TaskDomainService)
    service._dispatch_tool = AsyncMock(return_value=ok("observed", {"consumed": consume}))
    args = {"maxCount": 10, "consume": consume}
    result = asyncio.run(service.task_execute("read events", "unity_monohook_tracing_events", args, retry_count=0))
    assert result.ok and result.data["result"]["consumed"] is consume
    service._dispatch_tool.assert_awaited_once_with("unity_monohook_tracing_events", args)
