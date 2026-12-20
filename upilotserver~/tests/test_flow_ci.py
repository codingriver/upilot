import asyncio
import hashlib
import json
import os
import sys
from contextlib import asynccontextmanager
from pathlib import Path
from types import SimpleNamespace

import pytest

from upilot_mcp import flow_ci
from upilot_mcp.flow_ci import CiError, classify_result, export_artifacts, run_session, verify_child_summaries
from upilot_mcp.flow_ci import resolve_exported_reference, verify_evidence_references
from upilot_mcp.flow_ci import read_exported_execution_journal


def test_execution_journal_export_is_relocatable_and_keeps_original_output_reference(tmp_path):
    project = tmp_path / "project"
    suite = project / "suite"
    (suite / "resources").mkdir(parents=True)
    (suite / "execution-plan.json").write_text(json.dumps({"plan": {"name": "trusted"}}))
    journal = suite / "execution-checkpoint.jsonl"
    records = [
        {"version": 1, "runId": "run", "plan": "execution-plan.json"},
        {"seq": 1, "updates": [{"id": "step", "node": "n", "data": {"keep": 1, "remove": 2},
                                "output": {"value": 42}, "resourceRef": "run/resource"}]},
        {"seq": 2, "updates": [{"id": "step", "data": {"keep": 3}, "removeData": ["remove"], "outputRef": 1}]},
        {"seq": 3, "updates": [{"id": "step", "data": {"keep": 4}}]},
    ]
    journal.write_text("\n".join(json.dumps(row) for row in records) + "\n")
    resource = suite / "resources/run%2Fresource.jsonl"
    resource.write_text(json.dumps({"seq": 1, "value": {"released": False}}) + "\n"
                        + json.dumps({"seq": 3, "value": {"released": True}}) + "\n")
    pointer = {"storageFormatVersion": 4, "journal": str(journal), "seq": 2}
    checkpoint = suite / "execution-checkpoint.json"
    checkpoint.write_text(json.dumps(pointer))
    declared = {"checkpoint": declared_file(checkpoint, artifactKind="executionCheckpoint")}
    destination = tmp_path / "export"
    exported = export_artifacts(declared, project, destination)
    assert len(exported) == 4
    moved = tmp_path / "moved"
    destination.rename(moved)
    project.rename(tmp_path / "source-unavailable")
    result = read_exported_execution_journal(pointer, exported, moved)
    assert result["seq"] == 2
    assert result["entities"]["step"]["data"] == {"keep": 3}
    assert result["entities"]["step"]["outputRef"] == 1
    assert result["resources"]["run/resource"] == {"released": False}
    verify_evidence_references(exported, moved)
    dependency = next(v for v in exported.values() if v["source"].endswith("run%2Fresource.jsonl"))
    (moved / dependency["exportRelativePath"]).unlink()
    with pytest.raises(FileNotFoundError):
        read_exported_execution_journal(pointer, exported, moved)


def test_compact_evidence_export_deduplicates_and_requires_transitive_files(tmp_path):
    project = tmp_path / "project"
    project.mkdir()
    declarations = {}

    def artifact(name, data, kind):
        path = project / name
        path.write_text(json.dumps(data), encoding="utf-8")
        declarations[name] = declared_file(path, artifactKind=kind)
        return {"path": name, "bytes": path.stat().st_size, "sha256": declarations[name]["sha256"]}

    plan = artifact("plan.json", {"original": "完整计划"}, "acceptedPlan.canonical")
    source_map = artifact("source-map.json", {"sourcePaths": ["Assets/a.flow.json"]}, "acceptedPlan.sourceMap")
    manifest = artifact("accepted-plan.json", {"version": 1, "kind": "flow.accepted-plan", "suiteRunId": "suite",
        "operationId": "operation", "planHash": plan["sha256"], "plan": plan, "sourceMap": source_map}, "acceptedPlan.manifest")
    summary = artifact("summary.json", {"runId": "case", "operationId": "operation", "outcome": "Succeeded"}, "summary")
    checkpoint = {"storageFormatVersion": 3, "acceptedPlanRef": manifest,
        "suite": {"suiteRunId": "suite", "operationId": "operation", "planHash": plan["sha256"]},
        "activeChild": {"reportSummaryRef": summary, "consolePolicyRef": None,
                        "header": {"runId": "case", "status": "Succeeded"}}}
    artifact("execution-checkpoint.json", checkpoint, "executionCheckpoint")
    declarations["shared-plan-again"] = {**declarations["plan.json"], "instanceId": "second-case/"}
    output = tmp_path / "out"
    exported = export_artifacts(declarations, project, output)
    assert exported["plan.json"]["path"] == exported["shared-plan-again"]["path"]
    assert exported["shared-plan-again"]["instanceId"] == "second-case/"
    assert len(list(output.iterdir())) == len(declarations) - 1
    resolved = resolve_exported_reference(plan, exported)
    assert resolved.read_bytes() == (project / "plan.json").read_bytes()
    # The original project is not needed to resolve exported references.
    (project / "plan.json").unlink()
    assert resolve_exported_reference(plan, exported) == resolved
    # Windows path casing must survive export and offline reading on another OS.
    windows_map = {name: {**item, "sourceRelativePath": item["sourceRelativePath"].upper(),
                          "sourcePathComparison": "windows"} for name, item in exported.items()}
    assert resolve_exported_reference(plan, windows_map) == resolved
    import shutil
    relocated = tmp_path / "relocated"
    shutil.copytree(output, relocated)
    detached = {name: {**item, "path": "/unavailable-original-export/" + item["exportRelativePath"]}
                for name, item in windows_map.items()}
    assert resolve_exported_reference(plan, detached, relocated).read_bytes() == resolved.read_bytes()
    verify_evidence_references(detached, relocated)
    unsafe_export = {name: {**item, "exportRelativePath": "../escape.json"} for name, item in windows_map.items()}
    with pytest.raises(CiError, match="EXPORT_PATH_INVALID"):
        resolve_exported_reference(plan, unsafe_export, relocated)
    ordinal_map = {name: {**item, "sourcePathComparison": "ordinal"} for name, item in windows_map.items()}
    with pytest.raises(CiError, match="MISSING_OR_AMBIGUOUS"):
        resolve_exported_reference(plan, ordinal_map)
    ambiguous = {**windows_map, "conflict": {**windows_map["plan.json"], "path": str(tmp_path / "another.json")}}
    with pytest.raises(CiError, match="MISSING_OR_AMBIGUOUS"):
        resolve_exported_reference(plan, ambiguous)
    for bad in ("../plan.json", "/plan.json", "C:/plan.json", "a\\plan.json"):
        with pytest.raises(CiError, match="REFERENCE_INVALID"):
            resolve_exported_reference({**plan, "path": bad}, exported)
    with pytest.raises(CiError, match="MISSING_OR_AMBIGUOUS"):
        resolve_exported_reference({**plan, "sha256": "0" * 64}, exported)
    resolved.write_text("tampered")
    with pytest.raises(CiError, match="REFERENCE_CHANGED"):
        resolve_exported_reference(plan, exported)
    (project / "plan.json").write_text(json.dumps({"original": "完整计划"}), encoding="utf-8")
    incomplete = {name: value for name, value in declarations.items() if name != "source-map.json"}
    with pytest.raises(CiError, match="MISSING_OR_AMBIGUOUS"):
        export_artifacts(incomplete, project, tmp_path / "incomplete")


def terminal(**changes):
    return {"operationId": "op-1", "terminal": True, "status": "Succeeded",
            "runId": "run-1", "businessOutcome": "Succeeded", "cleanupOutcome": "Verified", "evidenceOutcome": "Verified",
            "cleanupSucceeded": True, "cleanupPending": False, "reportOutcome": "Written", "unresolvedResources": [], **changes}


def step_summary(**changes):
    return {"version": 1, "runId": "run-1", "operationId": "op-1", "outcome": "Succeeded",
            "cases": [{"id": "a", "stage": "Completed", "outcome": "Succeeded", "cleanupState": "Verified"}], **changes}


def declared_file(path, **changes):
    return {"kind": "file", "path": str(path), "bytes": path.stat().st_size,
            "sha256": hashlib.sha256(path.read_bytes()).hexdigest(), **changes}


PLAN = {"caseDefinitions": [{"caseId": "case-1", "expectedErrorCodes": []}],
        "selection": [{"selectionId": "row-1", "caseId": "case-1", "inputs": {}}]}


@pytest.mark.parametrize("code", ["STEP_TIMEOUT", "FLOW_CASE_TIMEOUT", "STEP_CLEANUP_TIMEOUT", "FLOW_FINALLY_TIMEOUT"])
def test_expected_errors_require_all_codes_and_verified_framework_release(tmp_path, code):
    summary, _ = suite_files(tmp_path, expected_failure=True)
    case = summary["caseRuns"][0]
    case.update(status="Succeeded", originalStatus="TimedOut", businessOutcome="TimedOut", errorCode=code,
                cleanupOutcome="Unverified", evidenceOutcome="Unverified", faults=[{"code": code, "blocksExecutor": False}])
    summary["status"] = "Succeeded"
    child = step_summary(runId="child-1", outcome="TimedOut", failureSignature=code, reportOutcome="Written",
                         cleanup={"frameworkReleaseOutcome": "Verified", "unresolvedResources": []},
                         cases=[{"stage": "Completed", "outcome": "TimedOut", "errorCode": code,
                                 "phaseId": "Finally", "cleanupState": "SkippedByFinallyFailure"}])
    plan = {**PLAN, "caseDefinitions": [{"caseId": "case-1", "expectedErrorCodes": [code]}]}
    assert classify_result(terminal(), summary, {"child-1": child}, plan, "a" * 64) == 0
    plan["caseDefinitions"][0]["expectedResult"] = "Failed"
    assert classify_result(terminal(), summary, {"child-1": child}, plan, "a" * 64) == 0
    case["faults"].append({"code": "SECONDARY", "blocksExecutor": False})
    assert classify_result(terminal(), summary, {"child-1": child}, plan, "a" * 64) == 2
    plan["caseDefinitions"][0]["expectedErrorCodes"].append("SECONDARY")
    assert classify_result(terminal(), summary, {"child-1": child}, plan, "a" * 64) == 0
    child["cleanup"]["unresolvedResources"] = ["capture"]
    assert classify_result(terminal(), summary, {"child-1": child}, plan, "a" * 64) == 2
    child["cleanup"]["unresolvedResources"] = []
    child["cleanup"]["frameworkReleaseOutcome"] = "Unverified"
    assert classify_result(terminal(), summary, {"child-1": child}, plan, "a" * 64) == 2
    child["cleanup"]["frameworkReleaseOutcome"] = "Verified"
    child["reportOutcome"] = "Failed"
    assert classify_result(terminal(), summary, {"child-1": child}, plan, "a" * 64) == 2
    child["reportOutcome"] = "Written"
    case["originalStatus"] = child["outcome"] = "Canceled"
    assert classify_result(terminal(), summary, {"child-1": child}, plan, "a" * 64) == 2


def suite_files(project, *, expected_failure=False):
    child = step_summary(runId="child-1")
    case = {"caseInstanceId": "case-1", "caseId": "case-1", "rowId": "row-1", "status": "Succeeded", "originalStatus": "Succeeded", "runId": "child-1",
            "businessOutcome": "Succeeded", "evidenceOutcome": "Verified", "startIntent": True,
            "startCommitted": True, "cleanupOutcome": "Verified", "reportOutcome": "Written"}
    plan_case = {"caseInstanceId": "case-1", "expectedErrorCodes": []}
    if expected_failure:
        child.update(outcome="Failed", failureSignature="EXPECTED")
        child["cases"][0].update(outcome="Failed", errorCode="EXPECTED")
        case.update(status="SucceededWithWarnings", originalStatus="Failed", businessOutcome="Failed",
                    expectedFailureMatched=True, errorCode="EXPECTED")
        plan_case["expectedErrorCodes"] = ["EXPECTED"]
    child_path = project / "child-summary.json"
    child_path.write_text(json.dumps(child))
    child_file = declared_file(child_path, artifactKind="summary", instanceId="case-1/")
    case.update(summarySha256=child_file["sha256"], artifacts=[{**child_file, "kind": "summary"}])
    summary = {"version": 2, "planHash": "a" * 64, "operationId": "op-1", "suiteRunId": "run-1", "status": case["status"],
               "caseRuns": [case], "plan": {"cases": [plan_case]}}
    path = project / "suite-summary.json"
    path.write_text(json.dumps(summary))
    return summary, {"summary": declared_file(path), "attachments[0]": child_file}


class Session:
    def __init__(self, project, *, mismatch=False, lost_start=False):
        self.project = project
        self.calls = []
        self.mismatch = mismatch
        self.lost_start = lost_start
        self.statuses = 0
        self.state_changes = {}
        self.attachments = {}

    async def initialize(self):
        pass

    async def call_tool(self, name, args):
        self.calls.append((name, args))
        if name == "unity_tools_find":
            data = {"tools": []}
        else:
            tool = args["toolName"]
            if tool == "unity_mcp_status":
                data = {"connected": True, "serverReady": True, "paths": {
                    "unityProjectAbsolute": str(self.project / "other" if self.mismatch else self.project)}}
            elif tool == "unity_automation_tests_catalog":
                data = {"version": 1, "definitions": []}
            elif tool == "unity_operation_validate":
                data = {"normalizedJobSpec": {**args["args"]["jobSpec"], "expectedPlanHash": "a" * 64}}
            elif tool == "unity_operation_start":
                if self.lost_start:
                    raise ConnectionError("lost start response")
                data = {"operationId": "op-1", "runId": "run-1"}
            elif tool == "unity_operation_status":
                self.statuses += 1
                data = terminal(terminal=self.statuses > 1, **self.state_changes)
            elif tool == "unity_operation_collect_artifacts":
                data = {"operationId": "op-1", "artifacts": {"summary": self.summary, **self.attachments}}
            else:
                raise AssertionError(tool)
        return SimpleNamespace(structuredContent={"ok": True, "data": data}, isError=False, content=[])


def _cli(monkeypatch, session, output, *, resume=None, transport=None):
    job_path = session.project / "job.json"
    job_path.write_text(json.dumps({"flowPlan": PLAN}))
    argv = ["flow_ci", "--project", str(session.project), "--job", str(job_path), "--output", str(output)]
    if resume is not None:
        argv += ["--resume", str(resume)]

    @asynccontextmanager
    async def stream(_):
        yield None, None, None

    @asynccontextmanager
    async def client(*_):
        yield session

    monkeypatch.setattr(sys, "argv", argv)
    monkeypatch.setattr(flow_ci, "streamable_http_client", transport or stream)
    monkeypatch.setattr(flow_ci, "ClientSession", client)
    return flow_ci.main()


def _resume_verified(monkeypatch, project, receipt):
    original = receipt.read_bytes()
    report = json.loads(original)
    session = Session(project)
    _, artifacts = suite_files(project)
    session.summary = artifacts.pop("summary")
    session.attachments = artifacts
    session.statuses = 1
    output = project / "observed"
    assert _cli(monkeypatch, session, output, resume=receipt) == 0
    assert receipt.read_bytes() == original
    tools = [args["toolName"] for name, args in session.calls if name == "unity_tool_call"]
    assert tools == ["unity_mcp_status", "unity_operation_status", "unity_operation_collect_artifacts"]
    result = json.loads((output / "ci-result.json").read_text())
    assert result["exitCode"] == 0 and result["exported"]["summary"]["sha256"] == session.summary["sha256"]
    for key in ("project", "job", "validation", "start", "operationId", "originalRunId", "observationDeadlineUtcMs"):
        assert result[key] == report[key]


def test_cli_task_group_interruption_keeps_receipt_for_explicit_resume(tmp_path, monkeypatch):
    entered, release = asyncio.Event(), asyncio.Event()

    class Suspended(Session):
        async def call_tool(self, name, args):
            if args.get("toolName") == "unity_operation_status":
                entered.set()
                await release.wait()
            return await super().call_tool(name, args)

    @asynccontextmanager
    async def transport(_):
        async def disconnect():
            await entered.wait()
            raise ConnectionResetError("transport interrupted during status")

        async with asyncio.timeout(5), asyncio.TaskGroup() as group:
            group.create_task(disconnect())
            yield None, None, None

    output = tmp_path / "initial"
    session = Suspended(tmp_path)
    assert _cli(monkeypatch, session, output, transport=transport) == 2
    assert entered.is_set() and not release.is_set()
    assert sum(args.get("toolName") == "unity_operation_start" for _, args in session.calls) == 1
    receipt = output / "ci-result.json"
    original = receipt.read_bytes()
    assert json.loads(original)["operationId"] == "op-1"
    assert "transport interrupted during status" in (output / "ci-interruption.json").read_text()
    second = Session(tmp_path)
    assert _cli(monkeypatch, second, output) == 2
    assert _cli(monkeypatch, second, output, resume=receipt) == 2
    assert not second.calls and receipt.read_bytes() == original
    assert asyncio.run(run_session(Session(tmp_path, mismatch=True), {"flowPlan": PLAN},
                                   str(tmp_path), output, resume=json.loads(original))) == 2
    assert receipt.read_bytes() == original
    _resume_verified(monkeypatch, tmp_path, receipt)


def test_cli_busy_published_receipt_retains_unpublished_start_response(tmp_path, monkeypatch):
    output = tmp_path / "initial"
    published, pending = output / "ci-result.json", output / "ci-result.tmp"
    held = []

    class Reader(Session):
        async def call_tool(self, name, args):
            if args.get("toolName") == "unity_operation_start":
                held.append(published.open("rb"))  # Real Windows handle without FILE_SHARE_DELETE.
            return await super().call_tool(name, args)

    if os.name != "nt":
        replace = os.replace

        def busy(source, target):
            if held and not held[0].closed and target == published:
                raise PermissionError("receipt held by another reader")
            replace(source, target)

        monkeypatch.setattr(os, "replace", busy)
    session = Reader(tmp_path)
    try:
        assert _cli(monkeypatch, session, output) == 2
        assert len(held) == 1 and held[0].read() == published.read_bytes()
    finally:
        for handle in held:
            handle.close()
    assert json.loads(published.read_bytes())["sendState"] == "sent_unknown"
    assert json.loads(pending.read_bytes())["operationId"] == "op-1"
    assert "CI_RECEIPT_PUBLISH_FAILED" in (output / "ci-interruption.json").read_text(encoding="utf-8")
    assert session.statuses == 0
    _resume_verified(monkeypatch, tmp_path, pending)


def test_cli_resume_requires_original_receipt_and_deadline(tmp_path, monkeypatch):
    output = tmp_path / "lost"
    assert _cli(monkeypatch, Session(tmp_path, lost_start=True), output) == 2
    lost = json.loads((output / "ci-result.json").read_bytes())
    receipt = dict(lost, sendState="response_received", operationId="op-1", originalRunId="run-1",
                   start={"ok": True, "data": {"operationId": "op-1", "runId": "run-1"}})
    source = tmp_path / "original.json"
    for index, data in enumerate((
        None, lost, dict(receipt, project="wrong"), dict(receipt, job={}),
        dict(receipt, operationId="op-2"), dict(receipt, originalRunId="run-2"),
        dict(receipt, serverLifecycleId="other-lifetime"), dict(receipt, validation={}),
        dict(receipt, validation={"ok": True, "data": {"normalizedJobSpec": {
            "expectedPlanHash": "a" * 64, "flowPlan": {"caseDefinitions": []}}}}),
        dict(receipt, state={"operationId": "op-2"}), dict(receipt, observationDeadlineUtcMs=1),
    )):
        source.write_text(json.dumps(data))
        session = Session(tmp_path)
        assert _cli(monkeypatch, session, tmp_path / str(index), resume=source) == 2
        assert all(args.get("toolName") in (None, "unity_mcp_status") for _, args in session.calls)
    assert "ORIGINAL_OBSERVATION_DEADLINE_EXPIRED" in (tmp_path / str(index) / "ci-result.json").read_text()


def test_ci_start_once_observes_original_operation_and_exports(tmp_path):
    project = tmp_path / "project"
    project.mkdir()
    _, artifacts = suite_files(project)
    session = Session(project)
    session.summary = artifacts.pop("summary")
    session.attachments = artifacts
    code = asyncio.run(run_session(session, {"flowPlan": PLAN}, str(project), tmp_path / "out", poll_interval=0))
    assert code == 0
    tools = [args["toolName"] for name, args in session.calls if name == "unity_tool_call"]
    assert tools.count("unity_operation_start") == 1
    assert tools.count("unity_operation_status") == 2
    assert "unity_operation_cancel" not in tools
    report = json.loads((tmp_path / "out/ci-result.json").read_text())
    assert report["operationId"] == "op-1" and report["exported"]["summary"]["sha256"] == session.summary["sha256"]

    from upilot_mcp.flow_ci import plan_identity, same_identity
    identity_plan = {"caseDefinitions": [{"caseId": "case-1"}], "selection": [
        {"selectionId": "row-1", "caseId": "case-1", "inputs": {"value": True}}]}
    identity = plan_identity(identity_plan)
    titled = json.loads(json.dumps(identity_plan))
    titled["subtitle"] = "套件副标题"
    titled["caseDefinitions"][0]["subtitle"] = "用例副标题"
    titled["selection"][0]["subtitle"] = "数据行副标题"
    assert same_identity(plan_identity(titled), identity)
    assert not same_identity(identity, {**identity, "selection": [{"selectionId": "row-1", "caseId": "case-1", "inputs": {"value": 1}}]})
    with pytest.raises(CiError):
        plan_identity({**identity_plan, "selection": identity_plan["selection"] * 2})
    lost = Session(project, lost_start=True)
    assert asyncio.run(run_session(lost, {"flowPlan": PLAN}, str(project), tmp_path / "lost", poll_interval=0)) == 2
    journal = json.loads((tmp_path / "lost/ci-result.json").read_text())
    assert journal["sendState"] == "sent_unknown" and not journal["operationId"]
    resumed = Session(project)
    resumed.summary = session.summary
    resumed.attachments = session.attachments
    assert asyncio.run(run_session(resumed, report["job"], str(project), tmp_path / "resumed", poll_interval=0, resume=report)) == 0
    resumed_tools = [args["toolName"] for name, args in resumed.calls if name == "unity_tool_call"]
    assert "unity_operation_start" not in resumed_tools and "unity_operation_validate" not in resumed_tools
    assert "unity_flow_yaml_import" not in resumed_tools and "unity_operation_cancel" not in resumed_tools
    mismatched = Session(project)
    assert asyncio.run(run_session(mismatched, report["job"], str(project), tmp_path / "wrong", poll_interval=0,
                                  resume={**report, "project": str(project / "other")})) == 2
    assert all(args.get("toolName") != "unity_operation_start" for name, args in mismatched.calls)
    from upilot_mcp.flow_native_yaml import import_native_yaml, CONTRACT
    import base64
    raw = b"format: upilot.flow\nschemaVersion: 2\n"
    source = {"sourcePath": "smoke.yaml", "rawBase64": base64.b64encode(raw).decode(), "expectedSha256": hashlib.sha256(raw).hexdigest()}
    class NativeService:
        def __init__(self): self.dispatcher = self; self.sent = []
        def _project_root(self): return project
        async def call(self, request_id, route, payload, timeout_ms):
            self.sent.append((route, payload))
            return SimpleNamespace(ok=True, data={"contract": CONTRACT, "sourceFormat": "native-yaml", "started": False,
                "sourceSha256": source["expectedSha256"], "ok": True, "flowValidation": {"ok": True},
                "authoredPlanJson": json.dumps({"source": {"path": source["sourcePath"], "sha256": source["expectedSha256"]}})})
    native = NativeService()
    assert asyncio.run(import_native_yaml(native, {"contract": CONTRACT, "sourceFormat": "native-yaml", "source": source})).ok
    assert len(native.sent) == 1 and native.sent[0][0] == "automation.flow.yaml.import"
    invalid = {**source, "expectedSha256": "0" * 64}
    assert not asyncio.run(import_native_yaml(native, {"contract": CONTRACT, "sourceFormat": "native-yaml", "source": invalid})).ok
    assert len(native.sent) == 1

    # Production v2 Suite reports have plan=null; definitions come from the exact
    # validated authored plan and must match the recorded compiled plan hash.
    v2_project = tmp_path / "v2-project"
    v2_project.mkdir()
    v2_summary, v2_artifacts = suite_files(v2_project, expected_failure=True)
    v2_summary.update(version=2, plan=None, planHash="a" * 64)
    v2_summary["caseRuns"][0].update(caseId="native-case", rowId="native-row")
    v2_plan = {"caseDefinitions": [{"caseId": "native-case", "expectedErrorCodes": ["EXPECTED"]}],
               "selection": [{"selectionId": "native-row", "caseId": "native-case", "inputs": {}}]}
    v2_exported = export_artifacts(v2_artifacts, v2_project, tmp_path / "v2-files")
    children = verify_child_summaries(v2_summary, v2_exported, v2_project)
    assert classify_result(terminal(), v2_summary, children, v2_plan, "a" * 64) == 0
    assert classify_result(terminal(), v2_summary, children, v2_plan, "b" * 64) == 2
    assert classify_result(terminal(), v2_summary, children) == 2
    v2_plan["caseDefinitions"][0]["expectedErrorCodes"] = []
    assert classify_result(terminal(), v2_summary, children, v2_plan, "a" * 64) == 2

    # A later unavailable layer must make unified JUnit fail even when pytest passed.
    import importlib.util
    import sys
    import xml.etree.ElementTree as ET
    scripts = Path(__file__).resolve().parents[1] / "scripts"
    sys.path.insert(0, str(scripts))
    try:
        spec = importlib.util.spec_from_file_location("flow_expansion_smoke_contract", scripts / "run_smoke_tests.py")
        smoke = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(smoke)
    finally:
        sys.path.remove(str(scripts))
    unified = tmp_path / "unified"
    unified.mkdir()
    (unified / "python.xml").write_text('<testsuites><testsuite><testcase name="original-leaf"/></testsuite></testsuites>')
    smoke.write_junit({"requestedLayers": ["python", "flow"], "passed": False, "python": {"passed": True}}, {}, unified)
    report_xml = ET.parse(unified / "smoke.xml").getroot()
    assert report_xml.find('.//testcase[@name="original-leaf"]') is not None
    assert report_xml.findall(".//error")


def test_ci_identity_keeps_order_and_inputs_for_grouped_suite():
    from upilot_mcp.flow_ci import plan_identity

    definitions = [{"caseId": "case"}]
    rows = [{"selectionId": row, "caseId": "case", "inputs": {"value": value}}
            for row, value in (("second", 2), ("first", 1))]
    legacy = {"caseDefinitions": definitions, "selection": rows}
    identity = plan_identity(legacy)
    assert plan_identity({"caseDefinitions": definitions, "suite": rows}) == identity
    assert plan_identity({"caseDefinitions": definitions, "suite": {"group": "执行控制", "items": rows}}) == identity
    assert identity["selection"] == rows
    for tier in (0, 1, 999, 1000, 1999, 2000, 2**31 - 1):
        assert plan_identity({**legacy, "selection": [{**row, "tier": tier} for row in rows]}) == identity
    for tier in (-1, 2**31, True, "1", 1.1, None):
        with pytest.raises(CiError):
            plan_identity({**legacy, "selection": [{**rows[0], "tier": tier}]})
    with pytest.raises(CiError):
        plan_identity({**legacy, "suite": {"items": rows}})


def test_round_timing_link_survives_ci_export_and_archive(tmp_path):
    from upilot_mcp.flow_ci import archive_export
    from zipfile import ZipFile
    src = tmp_path / "project"
    src.mkdir()
    md = src / "report.md"
    csv = src / ("round-timings-" + "a" * 64 + ".csv")
    md.write_text(f"[查看全部 4 轮明细]({csv.name})", encoding="utf-8")
    csv.write_text("round,N,mean\n4,1,100\n", encoding="utf-8")
    declared = {"report": declared_file(md, artifactKind="suiteMarkdown")}
    with pytest.raises(CiError, match="Missing declared"):
        export_artifacts(declared, src, tmp_path / "missing")
    assert not list((tmp_path / "missing").glob("*.md"))
    declared["detail"] = declared_file(csv, artifactKind="roundTimings")
    out = tmp_path / "artifacts"
    rows = export_artifacts(declared, src, out)
    assert (Path(rows["report"]["path"]).parent / csv.name).read_bytes() == csv.read_bytes()
    receipt = tmp_path / "receipt.json"
    receipt.write_text(json.dumps({"exported":rows}))
    archive = tmp_path / "retained.zip"
    archive_export(receipt, archive)
    with ZipFile(archive) as z:
        assert z.read("artifacts/" + csv.name) == csv.read_bytes()
