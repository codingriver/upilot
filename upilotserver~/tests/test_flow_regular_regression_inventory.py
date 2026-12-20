"""Source contracts only. Runtime acceptance belongs to the real Unity Flow executor."""
import json
from pathlib import Path

import yaml


REPO = Path(__file__).resolve().parents[2]
FLOW = REPO / "Tests~/UPilot.Tests/Tests/Flow"


def load(path):
    text = path.read_text(encoding="utf-8-sig")
    return json.loads(text) if path.suffix == ".json" else yaml.safe_load(text)


def members(plan):
    suite = plan.get("suite", plan.get("selection", []))
    return suite["items"] if isinstance(suite, dict) else suite


def test_prepare_compaction_preserves_conditions_and_independent_ci_inputs():
    plan = load(FLOW / "Suites/prepare-acceptance.flow.yaml")
    assert [(r["selectionId"], r["tier"]) for r in members(plan)] == [("cold", 1000), ("warm", 1000), ("repeat", 1000), ("reload", 1)]
    cases = {c["caseId"]: c for c in plan["caseDefinitions"]}
    assert cases["warm"]["normal"]["children"][0]["stepId"] == "upilot.console_capture_start"
    groups = {n["nodeId"]: n for n in cases["repeat"]["normal"]["children"] if n["kind"] == "StepGroup"}
    output = groups["dynamic-8/group"]["bindings"]["value"]["output"]
    assert (output["nodeId"], output["path"], output["scope"]) == ("dynamic-8/producer", "/value", "currentCase")
    ci = load(REPO / "Tests~/SmokeTests.json")
    for plan_name in ("NativeSmoke.flow.yaml", "PrepareSmoke.plan.yaml"):
        source = next(p for p in ci["flow"] if p.get("path", "").endswith("/" + plan_name))
        assert [r["selectionId"] for r in source["selection"]] == [r["selectionId"] for r in members(load(REPO / source["path"]))]


def test_regression_negative_rows_have_independent_failures_and_cleanup():
    required = {
        ("control-flow-limits", "loop-limit"): "FLOW_LOOP_LIMIT_EXCEEDED",
        ("prefab-guard", "stale-token"): "FLOW_PREFAB_PATCH_UNVERIFIED",
        ("method-wait-regression", "wait-timeout"): "STEP_TIMEOUT",
        ("method-wait-regression", "return-mismatch"): "STEP_ASSERTION_FAILED",
    }
    for (suite, case_id), code in required.items():
        case = next(c for c in load(FLOW / f"Suites/{suite}.flow.json")["caseDefinitions"] if c["caseId"] == case_id)
        assert case["expectedErrorCodes"] == [code]
        assert case["finally"]["children"]
        if case_id == "loop-limit":
            loop, forbidden = case["normal"]["children"]
            assert loop["maxIterations"] == 2 and "timeoutMs" not in loop
            assert forbidden["arguments"]["label"] == "forbidden"
            assert case["finally"]["children"][0]["arguments"]["expected"] == "tick,tick,"
