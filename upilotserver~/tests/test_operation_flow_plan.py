"""Flow v2 wire admission uses the live Operation boundary without a new runner."""
import asyncio
import copy
import itertools
import json
import hashlib
from dataclasses import asdict
from types import SimpleNamespace

import pytest

from upilot_mcp import mcp_stdio_server as runtime  # noqa: F401 -- populate public registry
from upilot_mcp.domain.task_service import TaskDomainService
from upilot_mcp.flow_plan import FLOW_HASH_FORMAT, PLAN_FIELDS
from upilot_mcp.responses import fail, ok
from upilot_mcp.tool_registry import disabled_orchestration_target, dispatch_public_tool


def request():
    return {"flowPlan": {
        "format": "upilot.flow", "schemaVersion": 2, "name": "example",
        "budget": {"totalMs": 90000},
        "requirements": {"editorModes": ["EditMode"], "requiresReady": True},
        "caseDefinitions": [{"caseId": "case", "normal": {
            "kind": "Sequence", "nodeId": "normal", "children": [{
                "kind": "Action", "nodeId": "literal", "stepId": "project.action",
                "arguments": {"text": "  中\n${operation.operationId}  "},
            }]}, "finally": {"kind": "Sequence", "nodeId": "finally", "children": []}}],
        "selection": [{"selectionId": "row", "caseId": "case", "inputs": {}}],
    }}


def core_preview():
    # Core evidence is deliberately supplied, not compiled or rehashed by Server.
    canonical = '{"format":"upilot.flow.compiled","schemaVersion":2}'
    return {"ok": True, "schemaVersion": 2, "budgetSeconds": 480,
            "hashFormat": FLOW_HASH_FORMAT, "planHash": hashlib.sha256(canonical.encode("utf-8")).hexdigest(),
            "canonicalJson": canonical,
            "diagnostics": [], "budgetPreview": {"source": "Core"}}


def service(reply=None):
    svc = TaskDomainService()
    calls = []

    async def call(request_id, route, payload, **kwargs):
        calls.append((route, copy.deepcopy(payload)))
        assert route == "automation.flow.validate"
        return reply if reply is not None else ok(request_id, core_preview())

    svc.dispatcher = SimpleNamespace(call=call)
    return svc, calls


@pytest.mark.parametrize("grouped,skip", [(False, None), (True, None), (True, False), (True, True)])
def test_native_suite_shapes_reach_core_without_rewriting_the_source(grouped, skip):
    job = request()
    plan = job["flowPlan"]
    rows = plan.pop("selection")
    rows[0]["tier"] = 2000
    plan["suite"] = {"group": "执行控制", "items": rows} if grouped else rows
    if skip is not None:
        plan["suite"]["skipIntermediateFinally"] = skip
    svc, calls = service()
    result = asyncio.run(svc.operation_validate(job))
    assert result.ok and len(calls) == 1
    assert json.loads(calls[0][1]["planJson"]) == plan
    assert result.data["normalizedJobSpec"]["flowPlan"] == plan


@pytest.mark.parametrize("invalid, retain_alias, path", [
    ({"group": "执行控制", "items": []}, False, "flowPlan.suite.items"),
    ({"group": [], "items": [{"selectionId": "row", "caseId": "case", "inputs": {}}]}, False, "flowPlan.suite.group"),
    ({"items": [{"selectionId": "row", "caseId": "case"}]}, False, "flowPlan.suite.items[0].inputs"),
    *[({"items": [{"selectionId": "a", "caseId": "c", "inputs": {}},
                   {"selectionId": "b", "caseId": "c", "inputs": {}, "tier": value}]}, False, "flowPlan.suite.items[1].tier")
      for value in (None, False, -1, 2.5, "2000", 2**31)],
    ({"skipIntermediateFinally": "true", "items": [{"selectionId": "a", "caseId": "c", "inputs": {}}]},
     False, "flowPlan.suite.skipIntermediateFinally"),
    ([], True, "flowPlan.suite"),
])
def test_native_suite_shape_errors_use_the_authored_path(invalid, retain_alias, path):
    job = request()
    plan = job["flowPlan"]
    if not retain_alias:
        del plan["selection"]
    plan["suite"] = invalid
    svc, calls = service()
    result = asyncio.run(svc.operation_validate(job))
    assert not result.ok and calls == []
    assert any(error["path"] == path for error in result.error.detail["errors"])


@pytest.mark.parametrize("subtitle", ["", "  ", "  中文副标题 😀  "])
def test_subtitles_reach_core_unchanged_at_all_authoring_levels(subtitle):
    job = request()
    for target in (job["flowPlan"], job["flowPlan"]["caseDefinitions"][0], job["flowPlan"]["selection"][0]):
        target["subtitle"] = subtitle
    svc, calls = service()
    result = asyncio.run(svc.operation_validate(job))
    assert result.ok and len(calls) == 1
    assert json.loads(calls[0][1]["planJson"]) == job["flowPlan"]
    assert result.data["normalizedJobSpec"]["flowPlan"] == job["flowPlan"]


@pytest.mark.parametrize("level,path", [("suite", "flowPlan.subtitle"),
    ("case", "flowPlan.caseDefinitions[0].subtitle"), ("selection", "flowPlan.selection[0].subtitle")])
@pytest.mark.parametrize("invalid", [None, 42, True, {}, []])
def test_non_string_subtitles_are_rejected_before_dispatch(level, path, invalid):
    job = request()
    target = {"suite": job["flowPlan"], "case": job["flowPlan"]["caseDefinitions"][0],
        "selection": job["flowPlan"]["selection"][0]}[level]
    target["subtitle"] = invalid
    svc, calls = service()
    result = asyncio.run(svc.operation_validate(job))
    assert not result.ok and calls == []
    assert any(error["path"] == path for error in result.error.detail["errors"])



@pytest.mark.parametrize("observation", [
    {"currentHandoff": {"blocksSuccessor": True, "code": "FLOW_HANDOFF_PREDECESSOR_NOT_VERIFIED_TERMINAL"}},
    {"currentResponsibility": {"executionBlocked": True, "blockingReason": "FLOW_EXECUTOR_RESOURCE_NOT_ISOLATED"}},
])
def test_static_validation_preserves_known_executor_blocker_without_start(observation):
    preview = {**core_preview(), "executionSupported": True, "executionObservedAtUtcMs": 12345, **observation}
    svc, calls = service(ok("core-preview", preview))
    result = asyncio.run(svc.operation_validate(request()))
    assert result.ok and result.data["valid"] is True
    assert result.data["executionSupported"] is True
    assert "current executor blocks new work" in result.data["nextAction"]
    assert "Call unity_operation_start" not in result.data["nextAction"]
    assert result.data["flowValidation"]["executionObservedAtUtcMs"] == 12345
    for key, value in observation.items():
        assert result.data["flowValidation"][key] == value
    assert len(calls) == 1 and calls[0][0] == "automation.flow.validate"
    assert not svc.__dict__.get("_operations")


@pytest.mark.parametrize("observation", [{}, {"currentHandoff": None, "currentResponsibility": None},
    {"currentHandoff": {"blocksSuccessor": False}, "currentResponsibility": {"executionBlocked": False}}])
def test_static_validation_never_promises_future_runtime_admission(observation):
    preview = {**core_preview(), "executionSupported": True, **observation}
    svc, calls = service(ok("core-preview", preview))
    result = asyncio.run(svc.operation_validate(request()))
    assert result.ok and "fresh runtime admission is checked again" in result.data["nextAction"]
    assert len(calls) == 1 and not svc.__dict__.get("_operations")


def test_artifact_rules_accept_only_tail_display_options_before_dispatch():
    for rules in ({"fromStatusFields": ["report"]}, {"fieldKinds": {"report": "file"}},
                  None, [], {"readReportTailLines": -1}, {"readReportTailLines": True},
                  {"readReportTailLines": "2"}):
        svc, calls = service()
        job = request()
        job["artifactRules"] = rules
        result = asyncio.run(svc.operation_validate(job))
        assert not result.ok and result.error.code == "INVALID_JOB_SPEC"
        assert result.error.detail["errors"][0]["path"].startswith("artifactRules")
        assert calls == []
    for rules in ({}, {"readReportTailLines": 0}, {"readReportTailLines": 2}):
        svc, calls = service()
        job = request()
        job["artifactRules"] = rules
        result = asyncio.run(svc.operation_validate(job))
        assert result.ok and len(calls) == 1
        assert result.data["normalizedJobSpec"]["artifactRules"] == rules


@pytest.mark.parametrize("field", ["stepPlan"])
@pytest.mark.parametrize("value", [None])
@pytest.mark.parametrize("method", ["operation_start"])
def test_retired_plan_presence_never_dispatches_import_or_allocates_an_operation(field, value, method):
    svc, calls = service()
    original = {field: value}
    result = asyncio.run(getattr(svc, method)(copy.deepcopy(original)))
    assert not result.ok and result.error.code == "FLOW_LEGACY_PLAN_RETIRED"
    assert result.error.detail["started"] is False
    assert "jobSpec.flowPlan" in result.error.detail["nextAction"]
    assert calls == [] and not svc.__dict__.get("_operations")
    assert original == {field: value}
    from upilot_mcp.flow_plan import flow_request_errors
    current = request()
    options = {"Headed": True, "DebugOnFailure": False, "StopOnFirstFailure": False,
        "ContinueOnStepFailure": False, "ScreenshotOnFailure": False, "RequireOfficialHost": False,
        "RequireOfficialPointerDriver": False, "RequireInputSystemKeyboardDriver": False,
        "Unattended": True, "EnableVerboseLog": False, "GenerateSingleReport": True,
        "DefaultTimeoutMs": 10000, "PreStepDelayMs": 0, "PauseTimeoutMs": 30000,
        "CaseIndex": 0, "TotalCases": 1, "ReportOutputPath": "Reports", "ScreenshotPath": "Screenshots",
        "ExecutionSource": "mcp", "PauseTimeoutPolicy": "auto_abort"}
    current["flowPlan"]["executionPolicy"] = {"contract": "upilot.flow.execution-policy/2",
        "configurationPolicy": "project-defaults", "configurationIdentity": "1" * 64,
        "runOptions": options, "sourceGroups": [{"sourceId": "source", "selectionIds": ["row"]}]}
    assert flow_request_errors(current) == []
    current["flowPlan"]["executionPolicy"]["contract"] = "upilot.flow.execution-policy/3"
    options["LogLevel"] = "Exception"
    assert flow_request_errors(current) == []
    options["ExecutionId"] = "retired"
    assert any(item["code"] == "FLOW_EXECUTION_POLICY_INVALID" for item in flow_request_errors(current))


def test_operation_accepts_unity_authored_timeout_snapshot():
    svc, calls = service()
    job = request()
    defaults = {"stepMs": 10000, "reportMs": 15000, "stepOverrides": {}}
    job["flowPlan"]["timeoutDefaults"] = defaults
    result = asyncio.run(svc.operation_validate(job))
    assert result.ok and len(calls) == 1
    assert result.data["normalizedJobSpec"]["flowPlan"]["timeoutDefaults"] == defaults

    svc, calls = service()
    job["flowPlan"]["timeoutDefaults"] = []
    result = asyncio.run(svc.operation_validate(job))
    assert not result.ok
    assert not calls
    assert result.error.detail["errors"][0]["path"] == "flowPlan.timeoutDefaults"


@pytest.mark.parametrize("configured,budget,expected", [(12, 10, 12), (600, 480, 600), (480, 480, 480)])
def test_operation_uses_core_frozen_project_timeout(configured, budget, expected):
    preview = {**core_preview(), "budgetSeconds": budget, "operationTimeoutSeconds": configured}
    svc, calls = service(ok("core", preview))
    result = asyncio.run(svc.operation_validate(request()))
    assert result.ok and result.data["normalizedJobSpec"]["timeoutSec"] == expected
    job = request(); job["timeoutSec"] = expected + 1
    result = asyncio.run(svc.operation_validate(job))
    assert result.ok and result.data["normalizedJobSpec"]["timeoutSec"] == expected + 1


@pytest.mark.parametrize("invalid", [True, 0, -1, float("inf"), "600", 479])
def test_operation_rejects_invalid_core_timeout_without_start(invalid):
    svc, calls = service(ok("core", {**core_preview(), "operationTimeoutSeconds": invalid}))
    result = asyncio.run(svc.operation_validate(request()))
    assert not result.ok and result.error.code == "FLOW_VALIDATION_CONTRACT_INVALID"
    assert len(calls) == 1 and not svc.__dict__.get("_operations")
