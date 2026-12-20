"""Read verified Flow artifacts and compare complete-step execution cost; never runs Flow.

Usage: python scripts/flow_execution_cost_report.py BEFORE.json [AFTER.json] --output RESULT.json
Inputs are official full unity_operation_collect_artifacts observations (direct or SDK wrapper).
"""
import argparse
import hashlib
import json
import math
from pathlib import Path
import statistics
import sys
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "upilotserver~" / "src"))
from upilot_mcp.flow_artifacts import read_record, decode_record, console_range
from upilot_mcp.flow_ci import _read_execution_journal


def read(path):
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def metrics(values):
    ordered = sorted(values)
    if not ordered:
        raise ValueError("No complete assertion steps; missing evidence is not zero cost")
    return {"count": len(values), "medianMs": statistics.median(values),
            "p95Ms": ordered[math.ceil(len(values) * .95) - 1], "maxMs": max(values)}


def verify_artifact(target, value):
    # A shared unity.log is not the artifact: only the declared Case slice is.
    # This is an offline audit, so keep the original frame, identity and SHA checks.
    if value.get("referenceVersion") == 2:
        console_range(target, value)
        return
    if value.get("artifactKind") == "consoleCapture.range" or target.name.lower() == "unity.log":
        raise ValueError("Invalid capture range reference: " + str(target))
    if value.get("referenceVersion") == 1:
        content = read_record(target, value)
        size, sha = len(content), hashlib.sha256(content)
    else:
        size, sha = 0, hashlib.sha256()
        with target.open("rb") as stream:
            for chunk in iter(lambda: stream.read(65536), b""):
                size += len(chunk)
                sha.update(chunk)
    if size != value["bytes"] or sha.hexdigest() != value["sha256"]:
        raise ValueError("Artifact bytes/hash mismatch: " + str(target))


def plan_actions(plan):
    actions = {}
    def walk(case_id, node):
        if isinstance(node, list):
            for child in node:
                walk(case_id, child)
        elif isinstance(node, dict):
            if node.get("kind") == "Action":
                key = (case_id, node["nodeId"], node["stepId"])
                if key in actions:
                    raise ValueError("Ambiguous frozen Action: " + str(key))
                actions[key] = node["arguments"]
                return  # arguments/bindings/metadata are data, not plan nodes
            for value in node.values():
                walk(case_id, value)
    for case in plan["caseDefinitions"]:
        for phase in ("normal", "finally"):
            walk(case["caseId"], case[phase])
    return actions


def action_shape(actions, case, item, row):
    # Slim omits authored arguments and empty bindings. Recover them from original,
    # verified evidence rather than inventing {} or treating a missing row as empty.
    args = actions[(case["caseId"], item["nodeId"], item["stepId"])]
    def object_value(value):
        return json.loads(value) if isinstance(value, str) else value
    if "arguments" in item and item["arguments"] != args and object_value(item["arguments"]) != args:
        raise ValueError("Frozen Action arguments mismatch: " + item["id"])
    if "boundInputsJson" in item:
        inputs = object_value(item["boundInputsJson"])
        if "inputs" in row and row["inputs"] != inputs:
            raise ValueError("Bound input evidence mismatch: " + item["id"])
    else:
        inputs = row["inputs"]
    if not isinstance(inputs, dict):
        raise ValueError("Bound inputs object required: " + item["id"])
    return [case["rowId"], item["nodeId"], item["stepId"], item["phaseId"], args, inputs]


def analyze(path, status_path=None):
    envelope = read(path)
    envelope = envelope.get("result", envelope)
    if not envelope.get("ok"):
        raise ValueError("Artifact tool failed")
    data = envelope["data"]
    if data.get("artifactErrors") or data.get("responseDetailLevel") != "full":
        raise ValueError("Full artifact collection without errors is required")
    verified = {}
    for value in data["artifacts"].values():
        if value.get("kind") != "file":
            continue
        target = Path(value["path"])
        verify_artifact(target, value)
        verified[(str(target).lower(), value.get("offset", 0), value["bytes"], value["sha256"])] = value
    def value_of(item):
        target = Path(item["path"])
        return decode_record(read_record(target, item), item) if item.get("referenceVersion") == 1 else read(target)
    suite_path = data["artifacts"]["summary"]["path"]
    suite = value_of(data["artifacts"]["summary"])
    if suite["status"] != "Succeeded" or not suite["terminal"]:
        raise ValueError("Benchmark must actually succeed")
    operation_ms = None
    if status_path:
        terminal = read(status_path)
        terminal = terminal.get("result", terminal)["data"]
        if terminal["operationId"] != data["operationId"] or not terminal["terminal"] or terminal["status"] != "Succeeded" \
                or not terminal["cleanupSucceeded"] or terminal["unresolvedResources"]:
            raise ValueError("Original Operation terminal/cleanup mismatch")
        operation_ms = terminal["elapsedMs"]
    plan_file = next((v for v in data["artifacts"].values() if v.get("artifactKind") == "acceptedPlan.canonical"), None)
    first_checkpoint = next(v for v in data["artifacts"].values() if v.get("artifactKind") == "executionCheckpoint")
    first_pointer = value_of(first_checkpoint)
    journal_plan = _read_execution_journal(first_pointer, lambda name: Path(name).read_text(encoding="utf-8"))["plan"]["plan"] if first_pointer.get("storageFormatVersion") in (4, 5) else None
    plan = value_of(plan_file) if plan_file else journal_plan
    if not plan:
        raise ValueError("The original frozen plan is missing")
    def without_revision(value):
        if isinstance(value, list):
            return [without_revision(x) for x in value]
        if isinstance(value, dict):
            return {k: without_revision(v) for k, v in value.items() if k != "implementationRevision"}
        return value
    plan_shape = hashlib.sha256(json.dumps(without_revision(plan), sort_keys=True).encode()).hexdigest()
    actions = plan_actions(plan)
    cases, assertions, cycles, shapes = [], [], [], []
    for case in suite["caseRuns"]:
        for key in ("businessOutcome", "cleanupOutcome", "evidenceOutcome", "reportOutcome"):
            if case[key] != {"businessOutcome": "Succeeded", "cleanupOutcome": "Verified",
                             "evidenceOutcome": "Verified", "reportOutcome": "Written"}[key]:
                raise ValueError("Unverified Case: " + case["runId"] + "/" + key)
        def artifact(kind):
            value = next(x for x in case["artifacts"] if x["kind"] == kind)
            if (str(Path(value["path"])).lower(), value.get("offset", 0), value["bytes"], value["sha256"]) not in verified:
                raise ValueError("Case artifact absent from full official collection")
            return value_of(value)
        report = artifact("summary")
        checkpoint = artifact("executionCheckpoint")
        if checkpoint.get("storageFormatVersion") in (4, 5):
            restored = _read_execution_journal(checkpoint, lambda name: Path(name).read_text(encoding="utf-8"))
            records = {key: {**row, "instanceId": key, "stage": row.get("state"), "outcome": row.get("result")}
                       for key, row in restored["entities"].items()}
        else:
            records = {x["instanceId"]: x for x in checkpoint["activeChild"]["header"]["steps"]}
        values, normal = [], []
        case_cycles = []
        for index, item in enumerate(report["cases"]):
            shapes.append(action_shape(actions, case, item, records[item["id"]]))
            if item["stepId"] != "upilot.assert_output.boolean":
                continue
            record = records[item["id"]]
            start = record["admissionStartedAtUtcMs"]
            end = record["finishedAtUtcMs"]
            if start <= 0 or end < start or record["stage"] != "Completed":
                raise ValueError("Incomplete step timing: " + item["id"])
            elapsed = end - start
            assertions.append(elapsed)
            values.append(elapsed)
            if item["phaseId"] == "Normal":
                normal.append(elapsed)
            if index + 1 < len(report["cases"]):
                following = records[report["cases"][index + 1]["id"]]["admissionStartedAtUtcMs"]
                if following <= end:
                    raise ValueError("Next admission does not follow completed cleanup")
                cycles.append(following - start)
                case_cycles.append(following - start)
        quarter = max(1, len(normal) // 4)
        performance = report.get("performance") or {}
        cases.append({"caseId": case["caseId"], "rowId": case["rowId"], "runId": case["runId"],
                      "durationMs": case["finishedAtUtcMs"] - case["startedAtUtcMs"],
                      "assertions": metrics(values),
                      "admissionToNextAdmission": metrics(case_cycles),
                      "historyGrowthRatio": statistics.median(normal[-quarter:]) / statistics.median(normal[:quarter]),
                      "firstQuarterMedianMs": statistics.median(normal[:quarter]),
                      "lastQuarterMedianMs": statistics.median(normal[-quarter:]),
                      "performanceSamples": len(performance.get("samples", [])),
                      "droppedSamples": performance.get("droppedSamples"),
                      "phaseEvidenceComplete": bool(performance.get("samples")) and performance.get("droppedSamples") == 0})
    return {"operationId": data["operationId"], "suiteRunId": suite["suiteRunId"],
            "suiteSummary": suite_path, "suiteSummarySha256": data["artifacts"]["summary"]["sha256"],
            "planHash": suite["planHash"], "planShapeSha256": plan_shape, "verifiedArtifactFiles": len(verified),
            "shapeSha256": hashlib.sha256(json.dumps(shapes, ensure_ascii=False, sort_keys=True).encode()).hexdigest(),
            "suiteDurationMs": suite["finishedAtUtcMs"] - suite["startedAtUtcMs"], "operationDurationMs": operation_ms,
            "stepCount": len(shapes), "assertions": metrics(assertions), "admissionToNextAdmission": metrics(cycles), "cases": cases,
            "metric": "assertions: admission through cleanup callback completion; admissionToNextAdmission also includes final durable cleanup/control acknowledgement. Final assertions without a next admission are excluded only from that second metric. P95 nearest-rank; Operation duration includes report/cleanup terminal observation."}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("before")
    parser.add_argument("after", nargs="?")
    parser.add_argument("--output", required=True)
    parser.add_argument("--before-status")
    parser.add_argument("--after-status")
    args = parser.parse_args()
    result = {"before": analyze(args.before, args.before_status)}
    if args.after:
        result["after"] = analyze(args.after, args.after_status)
        before, after = result["before"], result["after"]
        if before["shapeSha256"] != after["shapeSha256"] or before["planShapeSha256"] != after["planShapeSha256"] \
                or before["stepCount"] != after["stepCount"]:
            raise ValueError("Authored/bound test shape changed: causal comparison refused")
        reduction = 1 - after["assertions"]["medianMs"] / before["assertions"]["medianMs"]
        cycle_reduction = 1 - after["admissionToNextAdmission"]["medianMs"] / before["admissionToNextAdmission"]["medianMs"]
        result["comparison"] = {"medianReductionPercent": reduction * 100,
                                "p95ReductionPercent": (1 - after["assertions"]["p95Ms"] / before["assertions"]["p95Ms"]) * 100,
                                "suiteReductionPercent": (1 - after["suiteDurationMs"] / before["suiteDurationMs"]) * 100,
                                "completeCycleMedianReductionPercent": cycle_reduction * 100,
                                "medianTargetPassed": reduction >= .5 and cycle_reduction >= .5,
                                "afterPhaseEvidenceComplete": all(x["phaseEvidenceComplete"] for x in after["cases"])}
    target = Path(args.output)
    if target.exists():
        raise ValueError("Preserve existing comparison evidence: " + str(target))
    target.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(result, ensure_ascii=False))


if __name__ == "__main__":
    main()
