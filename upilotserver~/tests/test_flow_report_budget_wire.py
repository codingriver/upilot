import pytest

from upilot_mcp.flow_plan import flow_request_errors


def errors(budget):
    plan = {"format": "upilot.flow", "schemaVersion": 2, "budget": budget,
            "caseDefinitions": [{"caseId": "case", "normal": {"kind": "Sequence", "nodeId": "normal", "children": []},
                                 "finally": {"kind": "Sequence", "nodeId": "finally", "children": []}}],
            "selection": [{"selectionId": "case", "caseId": "case", "inputs": {}}]}
    return flow_request_errors({"flowPlan": plan})


def test_optional_report_budget_preserves_legacy_and_accepts_explicit_duration():
    assert errors({"totalMs": 90000}) == []
    assert errors({"totalMs": 90000, "reportTimeoutMs": 30000}) == []


@pytest.mark.parametrize("value", [True, False, 0, -1, 1.5, "30000", None, 2147483648])
def test_report_budget_rejects_non_positive_non_integer_or_overflow(value):
    assert any(e["path"] == "flowPlan.budget.reportTimeoutMs"
               for e in errors({"totalMs": 90000, "reportTimeoutMs": value}))


def test_report_budget_does_not_admit_unknown_or_frozen_internal_settings():
    assert errors({"totalMs": 90000, "runtimeTimeouts": {}})
    assert errors({"reportTimeoutMs": 30000})
