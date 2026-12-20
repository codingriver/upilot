"""Fixture wire shapes forward unchanged to Core; Server never grants provider capability."""
import asyncio
import copy
import json

import pytest

from test_operation_flow_plan import request, service, core_preview
from upilot_mcp.flow_plan import flow_request_errors
from upilot_mcp.responses import ok


def fixture_request(contract=2):
    job = request()
    group = {"contractVersion": contract, "groupId": "plain", "selectionIds": ["row"],
        "host": {"kind": "EditorWindow", "typeName": "Declared.Window, Declared.Assembly",
                 "acquisitionPolicy": "CreateOwned", "closePolicy": "CloseOwned"},
        "uiSession": {"providerId": "unity.ui-elements/1"},
        "sharedStateSchema": {"type": "object", "properties": {"count": {"type": "integer"}},
                              "required": ["count"], "additionalProperties": False},
        "sharedStateDefaults": {"count": 0}, "budget": {"acquireMs": 1000, "releaseMs": 2000}}
    if contract == 2:
        def operation(key, resource, name):
            return {"key": key, "resource": resource, "operation": name, "arguments": {}}
        group["lifecyclePolicy"] = {"version": 1, "providerId": "unity.editor.ui-elements/1",
            "acquire": [operation("baseline", "Host", "Prepare"), operation("create", "Host", "Create"),
                        operation("session", "UiSession", "Create"), operation("bind", "UiSession", "Bind")],
            "release": [operation("detach", "UiSession", "Detach"), operation("dispose", "UiSession", "Dispose"),
                        operation("close", "Host", "CloseOwned")]}
    job["flowPlan"]["fixtureGroups"] = [group]
    return job


@pytest.mark.parametrize("budget", [None, {}, {"acquireMs": 1234}, {"releaseMs": 5678}])
def test_fixture_budget_omissions_reach_core_without_server_defaults(budget):
    svc, calls = service(); job = fixture_request()
    group = job["flowPlan"]["fixtureGroups"][0]
    if budget is None:
        del group["budget"]
    else:
        group["budget"] = budget
    original = copy.deepcopy(job)
    result = asyncio.run(svc.operation_validate(job))
    assert result.ok and len(calls) == 1
    assert json.loads(calls[0][1]["planJson"])["fixtureGroups"] == original["flowPlan"]["fixtureGroups"]
    assert job == original


@pytest.mark.parametrize("budget", [None, [], {"acquireMs": 0}, {"releaseMs": -1},
                                   {"acquireMs": True}, {"releaseMs": "1000"}, {"unknown": 1}])
def test_present_invalid_fixture_budget_still_rejects_before_core(budget):
    svc, calls = service(); job = fixture_request()
    job["flowPlan"]["fixtureGroups"][0]["budget"] = budget
    result = asyncio.run(svc.operation_validate(job))
    assert not result.ok and result.error.code == "INVALID_JOB_SPEC"
    assert any(error["path"].startswith("flowPlan.fixtureGroups[0].budget")
               for error in result.error.detail["errors"])
    assert not calls


@pytest.mark.parametrize("path,value", [(("contractVersion",), True)])
def test_closed_nested_fixture_shape_rejects_before_core(path, value):
    svc, calls = service(); job = fixture_request(); target = job["flowPlan"]["fixtureGroups"][0]
    for part in path[:-1]: target = target[part]
    target[path[-1]] = value
    result = asyncio.run(svc.operation_validate(job))
    assert not result.ok and result.error.code == "INVALID_JOB_SPEC"
    assert all(error["path"].startswith("flowPlan.fixtureGroups") for error in result.error.detail["errors"])
    assert not calls and not svc.__dict__.get("_operations")
