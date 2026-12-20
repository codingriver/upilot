"""Run the fixed repository smoke manifest through pytest and official Unity APIs.

This is a thin submission/observation adapter. It never retries a test start,
changes the manifest after failures, or performs service recovery.
"""
import argparse
import asyncio
import copy
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import time
import uuid
import xml.etree.ElementTree as ET

from flow_test_acceptance import EvidenceCalls, ObservationStopped, data_of, endpoint_lock
from upilot_mcp.output_paths import SMOKE_REPORTS, ACCEPTANCE_LOCKS, output_path
from upilot_mcp.output_retention import record_output, sweep_outputs, project_retention_days

ROOT = Path(__file__).resolve().parents[2]


def run_python(manifest, output):
    nodes = [item["nodeId"] for item in manifest["python"]]
    if not nodes or len(nodes) != len(set(nodes)):
        raise ValueError("Python smoke selectors must be nonempty and unique.")
    xml_path = output / "python.xml"
    command = [sys.executable, "-m", "pytest", *nodes, "-q", "--tb=short",
               f"--junitxml={xml_path}"]
    result = subprocess.run(command, cwd=ROOT / "upilotserver~", capture_output=True,
                            text=True, encoding="utf-8", errors="replace")
    (output / "python.log").write_text(result.stdout + "\n" + result.stderr, encoding="utf-8")
    suites = ET.parse(xml_path).getroot().findall(".//testsuite")
    counts = {key: sum(int(s.get(key, "0")) for s in suites)
              for key in ("tests", "failures", "errors", "skipped")}
    passed = (result.returncode == 0 and counts["tests"] == len(nodes)
              and all(counts[key] == 0 for key in ("failures", "errors", "skipped")))
    return {"passed": passed, "expected": len(nodes), "exitCode": result.returncode, **counts}


async def run_unity(manifest, output, port, budget):
    call = EvidenceCalls("UPilotTest", port, output.name)
    records = []

    def save():
        # Each revision is immutable; persist dispatch intent before sending.
        target = output / f"unity-{time.time_ns()}-{uuid.uuid4().hex}.json"
        target.write_text(json.dumps(records, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    status = data_of(await call("unity_mcp_status", {}))
    actual = status.get("paths", {}).get("unityProjectAbsolute")
    if (not actual or Path(actual).resolve() != (ROOT / manifest["project"]).resolve()
            or status.get("connected") is not True or status.get("serverReady") is not True):
        raise ObservationStopped("Exact canonical project and ready connection are required.")
    for mode in ("EditMode", "PlayMode"):
        items = [item for item in manifest["unity"] if item["testMode"] == mode]
        expected = {(item["assembly"], item["testName"]) for item in items}
        if not expected or len(expected) != len(items):
            raise ValueError("Unity smoke identities must be nonempty and unique per mode.")
        ready = data_of(await call("unity_ensure_ready", {
            "requiredEditorMode": "edit", "editorModeControl": "manual"}))
        ready = ready.get("executionState", ready)
        if not (ready.get("ready") is True and ready.get("authoritative") is True
                and ready.get("isStale") is False):
            raise ObservationStopped("Fresh authoritative EditMode readiness is required.")
        selectors = {"testMode": mode, "testNames": sorted({item["testName"] for item in items}),
                     "requireAllSelectorsMatch": True}
        selection = data_of(await call("unity_test_list", selectors))
        actual = {(item.get("assembly"), item.get("fullName"))
                  for item in selection.get("selectedTests", [])}
        if (selection.get("selectionValid") is not True or selection.get("unmatchedSelectors")
                or actual != expected or selection.get("matchedCount") != len(items)
                or not selection.get("selectionDomain") or not selection.get("selectionSnapshotId")):
            raise ObservationStopped("Discovered assembly/test identities differ from the frozen smoke manifest.")
        arguments = {**selectors, "expectedSelectionDomain": selection["selectionDomain"],
                     "expectedSelectionSnapshotId": selection["selectionSnapshotId"],
                     "timeoutSec": budget, "stopActiveCaptures": False, "requireTests": True,
                     "writeArtifact": True, "preflightOnly": False}
        record = {"mode": mode, "expected": len(items), "arguments": arguments,
                  "sendState": "sent_unknown"}
        records.append(record)
        save()
        deadline = time.monotonic() + budget
        started = data_of(await call("unity_upilot_acceptance_run", arguments))
        task_id = started.get("taskId")
        if not task_id:
            raise ObservationStopped("No task receipt; inspect immutable evidence and never replay start.")
        record.update(taskId=task_id, sendState="response_received")
        save()
        print(json.dumps({"mode": mode, "taskId": task_id, "expected": len(items)}), flush=True)
        while time.monotonic() < deadline:
            async with asyncio.timeout(max(0.001, deadline - time.monotonic())):
                task = data_of(await call("unity_task_status", {"taskId": task_id, "detailLevel": "summary"}))
            if task.get("taskId") != task_id:
                raise ObservationStopped("Task identity changed; original task remains unconfirmed.")
            if task.get("terminal") is True:
                record["terminal"] = task
                summary = task.get("result", {}).get("result", {})
                tests = task.get("tests", {})
                artifact = summary.get("artifact", {})
                if artifact.get("path"):
                    artifact_path = Path(artifact["path"])
                    if not artifact_path.is_absolute():
                        artifact_path = ROOT / manifest["project"] / artifact_path
                    raw = artifact_path.read_bytes()
                    record["artifactVerified"] = (len(raw) == artifact.get("bytes")
                        and hashlib.sha256(raw).hexdigest() == artifact.get("sha256"))
                record["passed"] = (summary.get("acceptancePassed") is True
                    and all(summary.get(key) is True for key in
                            ("cleanupVerified", "testIdentityVerified", "sourceUnchanged"))
                    and tests.get("total") == len(items) and tests.get("passed") == len(items)
                    and tests.get("failed") == 0 and tests.get("skipped") == 0
                    and tests.get("resultAuthoritative") is True
                    and tests.get("cleanupSucceeded") is True and record.get("artifactVerified") is True)
                save()
                print(json.dumps({"mode": mode, "passed": record["passed"], "tests": tests}), flush=True)
                if not record["passed"]:
                    return {"passed": False, "runs": records}
                break
            await asyncio.sleep(min(3, max(0, deadline - time.monotonic())))
        else:
            raise ObservationStopped("Original task observation deadline expired; do not restart or replay.")
    return {"passed": True, "runs": records}


async def resume_unity(journal_path, manifest, output, port):
    """Observe only the last original task, within its accepted server deadline."""
    records = json.loads(journal_path.read_text(encoding="utf-8"))
    if not isinstance(records, list) or not records or not records[-1].get("taskId"):
        raise ValueError("Resume requires an existing Unity journal with a task receipt.")
    record = records[-1]
    mode = record["mode"]
    items = [item for item in manifest["unity"] if item["testMode"] == mode]
    names = sorted({item["testName"] for item in items})
    if record["arguments"].get("testNames") != names or record.get("expected") != len(items):
        raise ValueError("Original task selection differs from the current manifest.")
    call = EvidenceCalls("UPilotTest", port, output.name)
    while True:
        task = data_of(await call("unity_task_status", {
            "taskId": record["taskId"], "detailLevel": "summary"}))
        if (task.get("taskId") != record["taskId"] or not task.get("projectPath")
                or Path(task["projectPath"]).resolve() != (ROOT / manifest["project"]).resolve()):
            raise ObservationStopped("Original task or project identity changed.")
        if task.get("terminal") is True:
            summary = task.get("result", {}).get("result", {})
            tests = task.get("tests", {})
            artifact = summary.get("artifact", {})
            artifact_verified = False
            if artifact.get("path"):
                path = Path(artifact["path"])
                if not path.is_absolute():
                    path = ROOT / manifest["project"] / path
                raw = path.read_bytes()
                artifact_verified = (len(raw) == artifact.get("bytes")
                    and hashlib.sha256(raw).hexdigest() == artifact.get("sha256"))
            passed = (summary.get("acceptancePassed") is True and artifact_verified
                and all(summary.get(key) is True for key in
                        ("cleanupVerified", "testIdentityVerified", "sourceUnchanged"))
                and tests.get("total") == len(items) and tests.get("passed") == len(items)
                and tests.get("failed") == 0 and tests.get("skipped") == 0
                and tests.get("resultAuthoritative") is True and tests.get("cleanupSucceeded") is True)
            return {"passed": passed, "mode": mode, "resumedFrom": str(journal_path.resolve()),
                    "taskId": record["taskId"], "terminal": task, "artifactVerified": artifact_verified}
        deadline = task.get("deadlineAt")
        if not isinstance(deadline, (int, float)) or time.time() * 1000 >= deadline:
            raise ObservationStopped("Original task deadline expired; termination remains unconfirmed.")
        await asyncio.sleep(min(3, max(0, deadline / 1000 - time.time())))


def write_junit(result, manifest, output):
    """Preserve native leaves; represent absent/unverified evidence explicitly."""
    root = ET.Element("testsuites")
    for layer in result["requestedLayers"]:
        suite = ET.SubElement(root, "testsuite", name="UPilot.Smoke." + layer)
        layer_result = result.get(layer, {})
        if layer == "python" and (output / "python.xml").exists():
            for leaf in ET.parse(output / "python.xml").getroot().iter("testcase"):
                suite.append(copy.deepcopy(leaf))
        elif layer == "unity" and layer_result:
            records = layer_result.get("runs") or [layer_result]
            for record in records:
                mode = record.get("mode") or record.get("terminal", {}).get("testMode")
                for item in manifest["unity"]:
                    if item["testMode"] != mode:
                        continue
                    leaf = ET.SubElement(suite, "testcase", name=item["testName"], classname=item["assembly"])
                    if record.get("passed") is not True:
                        ET.SubElement(leaf, "error", message="Native run did not verify this leaf; inspect its original artifact.")
        elif layer == "flow" and layer_result:
            records = layer_result.get("runs") or [layer_result]
            for record in records:
                if not record.get("journal"):
                    continue
                evidence = json.loads(Path(record["journal"]).read_text(encoding="utf-8"))
                exported = evidence.get("exported") or {}
                original = [item for name, item in exported.items() if name == "junit"
                            or item.get("artifactKind") == "junit" and not item.get("instanceId")]
                if len(original) != 1:
                    raise ValueError("Each Flow source requires one declared root JUnit artifact.")
                if len(original) == 1:
                    raw = Path(original[0]["path"]).read_bytes()
                    if hashlib.sha256(raw).hexdigest() != original[0]["sha256"] or len(raw) != original[0]["bytes"]:
                        raise ValueError("Flow JUnit artifact changed after collection.")
                    leaves = [copy.deepcopy(leaf) for leaf in ET.fromstring(raw).iter("testcase")]
                    for leaf in leaves:
                        suite.append(leaf)
                    # Preserve warning/expected-failure semantics alongside the original exporter.
                    summary = exported.get("summary")
                    if summary:
                        raw = Path(summary["path"]).read_bytes()
                        if hashlib.sha256(raw).hexdigest() != summary["sha256"] or len(raw) != summary["bytes"]:
                            raise ValueError("Flow summary artifact changed after collection.")
                        rows = json.loads(raw).get("caseRuns", [])
                        for leaf in leaves:
                            row = next((r for r in rows if leaf.get("name") == f'{r["caseId"]}[{r["rowId"]}]'), None)
                            if row:
                                properties = ET.SubElement(leaf, "properties")
                                for field in ("status", "originalStatus", "expectedFailureMatched", "cleanupOutcome", "evidenceOutcome", "reportOutcome"):
                                    ET.SubElement(properties, "property", name=field, value=str(row.get(field)))
        if not suite.findall("testcase"):
            leaf = ET.SubElement(suite, "testcase", name=layer + ".evidence", classname="UPilot.Smoke")
            ET.SubElement(leaf, "error", message=layer_result.get("error") or result.get("reason") or "Layer did not produce verified leaf evidence.")
        elif layer_result.get("passed") is not True and not suite.findall(".//failure") and not suite.findall(".//error"):
            leaf = ET.SubElement(suite, "testcase", name=layer + ".verification", classname="UPilot.Smoke")
            ET.SubElement(leaf, "error", message="Layer evidence or cleanup did not pass verification.")
    if result.get("passed") is not True and not root.findall(".//failure") and not root.findall(".//error"):
        suite = ET.SubElement(root, "testsuite", name="UPilot.Smoke.Infrastructure")
        leaf = ET.SubElement(suite, "testcase", name="verification")
        ET.SubElement(leaf, "error", message=result.get("reason") or "Smoke observation is incomplete.")
    for suite in root.findall("testsuite"):
        suite.set("tests", str(len(suite.findall("testcase"))))
        for kind, plural in (("failure", "failures"), ("error", "errors"), ("skipped", "skipped")):
            suite.set(plural, str(len(suite.findall("testcase/" + kind))))
    ET.ElementTree(root).write(output / "smoke.xml", encoding="utf-8", xml_declaration=True)


async def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--layer", choices=("python", "unity", "flow", "all"), default="all")
    parser.add_argument("--flow-module", help="Run only this exact Flow manifest module; default runs all Flow modules.")
    parser.add_argument("--manifest", type=Path, default=ROOT / "Tests~/SmokeTests.json")
    parser.add_argument("--port", type=int, default=8011)
    parser.add_argument("--budget", type=float, default=900)
    parser.add_argument("--resume", type=Path, help="Observe the original Unity task journal, or Flow ci-result.json with --layer flow; never submit tests")
    args = parser.parse_args()
    if not 0 < args.budget <= 3600:
        parser.error("budget must be between 0 and 3600 seconds")
    manifest = json.loads(args.manifest.read_text(encoding="utf-8"))
    if manifest.get("schemaVersion") != 2 or manifest.get("project") != "Tests~/UPilotTest":
        parser.error("Only the canonical repository smoke manifest is supported")
    if args.flow_module:
        if args.layer != "flow":
            parser.error("--flow-module requires --layer flow")
        selected = [item for item in manifest.get("flow", []) if item["module"] == args.flow_module]
        if len(selected) != 1:
            parser.error("--flow-module must match exactly one manifest module")
        manifest = {**manifest, "flow": selected}
    project = (ROOT / "Tests~/UPilotTest").resolve()
    days = project_retention_days(project)
    await asyncio.to_thread(sweep_outputs, project, days, allowed_roots=[SMOKE_REPORTS])
    output = output_path(project, SMOKE_REPORTS) / ("smoke-" + uuid.uuid4().hex)
    output.mkdir(parents=True, exist_ok=False)
    result = {"manifest": str(args.manifest.resolve()), "manifestSha256":
              hashlib.sha256(args.manifest.read_bytes()).hexdigest(), "output": str(output)}
    result["flowModules"] = [item["module"] for item in manifest.get("flow", [])]
    result["requestedLayers"] = (["flow"] if args.layer == "flow" else ["unity"]) if args.resume else (
        ["python", "unity", "flow"] if args.layer == "all" else [args.layer])
    try:
        if args.resume:
            with endpoint_lock(output_path(project, ACCEPTANCE_LOCKS) / f"flow-acceptance-{args.port}.lock"):
                if args.layer == "flow":
                    from flow_smoke import run_flow
                    result["flow"] = await run_flow(manifest, output, args.port, args.budget, args.resume)
                else:
                    result["unity"] = await resume_unity(args.resume, manifest, output, args.port)
            result["passed"] = result["flow" if args.layer == "flow" else "unity"]["passed"]
        elif args.layer in ("python", "all"):
            result["python"] = await asyncio.to_thread(run_python, manifest, output)
            print(json.dumps(result["python"]), flush=True)
        if not args.resume and args.layer in ("unity", "all") and result.get("python", {"passed": True})["passed"]:
            with endpoint_lock(output_path(project, ACCEPTANCE_LOCKS) / f"flow-acceptance-{args.port}.lock"):
                result["unity"] = await run_unity(manifest, output, args.port, args.budget)
        if (not args.resume and args.layer in ("flow", "all")
                and all(result.get(layer, {"passed": True})["passed"] for layer in ("python", "unity"))):
            from flow_smoke import run_flow
            with endpoint_lock(output_path(project, ACCEPTANCE_LOCKS) / f"flow-acceptance-{args.port}.lock"):
                result["flow"] = await run_flow(manifest, output, args.port, args.budget)
        if not args.resume:
            result["passed"] = all(result.get(layer, {}).get("passed") is True
                               for layer in (("python", "unity", "flow") if args.layer == "all" else (args.layer,)))
    except (Exception, asyncio.CancelledError) as exc:
        result.update(passed=False, unconfirmed=True, reason=type(exc).__name__)
        if isinstance(exc, ObservationStopped):
            result["reason"] = str(exc)
    (output / "result.json").write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    try:
        write_junit(result, manifest, output)
    except Exception as error:
        result.update(passed=False, unconfirmed=True, reason="JUnit export failed: " + type(error).__name__)
        suite = ET.Element("testsuite", name="UPilot.Smoke.Export", tests="1", errors="1")
        ET.SubElement(ET.SubElement(suite, "testcase", name="export"), "error", message=result["reason"])
        ET.ElementTree(suite).write(output / "smoke.xml", encoding="utf-8", xml_declaration=True)
        (output / "result.json").write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(result, ensure_ascii=False), flush=True)
    if not result.get("unconfirmed"):
        await asyncio.to_thread(record_output, project, "smoke/" + output.name, directories=[output])
    return 0 if result["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(asyncio.run(main()))
