"""Generate the UI regression jobs."""
import argparse
import json
from pathlib import Path

FLOW = Path(__file__).resolve().parents[1]
PACKAGE = "Packages/io.github.codingriver.upilot.tests/Tests/Flow/"
EDITOR_SUITE = "Suites/UIToolkit/UIToolkit-Editor.flow.json"
IMGUI_SUITE = "Suites/IMGUI/IMGUI-Editor.flow.json"
UGUI_SUITE = "Suites/UGUI/UGUI.flow.json"
TOOLKIT_SUITE = "Suites/UIToolkit/UIToolkit-Runtime.flow.json"


def read(relative):
    return json.loads((FLOW / relative).read_text(encoding="utf-8"))


def expand_groups(case):
    # The Operation API accepts prepared Sequences. Keep this projection limited
    # to the flat, unparameterized StepGroups used by the two UI reference cases.
    for phase in ("normal", "finally"):
        for node in case[phase]["children"]:
            if node["kind"] == "Action":
                continue
            if (node["kind"] != "StepGroup" or set(node) != {"kind", "nodeId", "path"}
                    or not node["path"].startswith(PACKAGE + "StepGroups/")):
                raise ValueError(node["nodeId"])
            group = read(node.pop("path").removeprefix(PACKAGE))
            if set(group) != {"schema", "schemaVersion", "steps"}:
                raise ValueError(node["nodeId"])
            node.update(kind="Sequence", children=group["steps"])
            for step in node["children"]:
                if step["kind"] != "Action" or "bindings" in step:
                    raise ValueError(step["nodeId"])
                step["nodeId"] = node["nodeId"] + "/" + step["nodeId"]


def regression_plan(source):
    suite = read(source)
    rows = [item for item in suite["suite"]["items"] if item.get("tier", 0) >= 1000]
    cases = {item["caseId"] for item in rows}
    selected = {item["selectionId"] for item in rows}
    suite["suite"]["items"] = rows
    suite["caseDefinitions"] = [item for item in suite["caseDefinitions"] if item["caseId"] in cases]
    if "fixtureGroups" in suite:
        for group in suite["fixtureGroups"]:
            group["selectionIds"] = [item for item in group["selectionIds"] if item in selected]
        suite["fixtureGroups"] = [group for group in suite["fixtureGroups"] if group["selectionIds"]]
    for case in suite["caseDefinitions"]:
        expand_groups(case)
    suite.pop("sourceMap", None)
    return suite


def jobs():
    yield "editor-toolkit", regression_plan(EDITOR_SUITE)
    imgui = regression_plan(IMGUI_SUITE)
    # Keep the historical CI identity for the same save test.
    save = next(case for case in imgui["caseDefinitions"] if case["caseId"] == "save")
    save["caseId"] = "case0"
    save["normal"]["nodeId"] = "case0-normal"
    save["finally"]["nodeId"] = "case0-finally"
    row = next(row for row in imgui["suite"]["items"] if row["caseId"] == "save")
    row.update(caseId="case0", selectionId="case/row")
    yield "editor-imgui", imgui
    plans = [regression_plan(source) for source in (UGUI_SUITE, TOOLKIT_SUITE)]
    yield "runtime-ui", {
        "format": "upilot.flow", "schemaVersion": 2, "name": "runtime-ui",
        "subtitle": "UGUI 布局与两个运行时主用例", "budget": {"totalMs": 4800000},
        "caseDefinitions": [case for plan in plans for case in plan["caseDefinitions"]],
        "suite": {"group": "UI", "items": [row for plan in plans for row in plan["suite"]["items"]]},
    }


def write_json(path, value, check):
    content = json.dumps(value, ensure_ascii=False, indent=2) + "\n"
    if check:
        if path.read_text(encoding="utf-8") != content:
            raise SystemExit(f"Regenerate {path}")
    else:
        path.write_bytes(content.encode("utf-8"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true")
    args = parser.parse_args()
    for name, plan in jobs():
        job = dict(displayName=name, timeoutSec=5000, pollIntervalSec=1, consoleCapture=dict(enabled=False),
                   cleanup=dict(requireEditMode=True, timeoutSec=60), flowPlan=plan)
        write_json(FLOW / "Jobs" / (name + ".job.json"), job, args.check)
