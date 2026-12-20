"""Protect smoke preparation and evidence failures without starting a second runner."""
import base64
import importlib.util
import json
import asyncio
import hashlib
import sys
from pathlib import Path
import xml.etree.ElementTree as ET

import pytest

spec = importlib.util.spec_from_file_location(
    "flow_smoke_inputs", Path(__file__).resolve().parents[1] / "scripts/flow_smoke_inputs.py")
smoke = importlib.util.module_from_spec(spec)
spec.loader.exec_module(smoke)


def script(name):
    directory = str(Path(__file__).resolve().parents[1] / "scripts")
    sys.path.insert(0, directory)
    try:
        return __import__(name)
    finally:
        sys.path.remove(directory)


def test_source_staging_removes_only_owned_files_even_when_import_fails(tmp_path, monkeypatch):
    monkeypatch.setattr(smoke, "ROOT", tmp_path)
    project = tmp_path / "Project"
    fixtures = tmp_path / "fixtures"
    fixtures.mkdir()
    (fixtures / "group.stepgroup.json").write_text('{"path":"__PREPARE_FIXTURES__/nested"}')
    source = tmp_path / "case.yaml"
    source.write_text('path: __PREPARE_FIXTURES__/group.stepgroup.json\n')
    workspace = project / "Assets/UPilotTestWorkspace"
    workspace.mkdir(parents=True)
    existing = workspace / "user.txt"
    existing.write_text("keep")
    with pytest.raises(RuntimeError, match="import rejected"):
        with smoke.staged_sources([{"path": "case.yaml", "fixtures": "fixtures"}], project) as sources:
            rendered = base64.b64decode(sources[0]["rawBase64"]).decode()
            group = project / rendered.removeprefix("path: ").strip()
            assert group.is_file()
            assert "__PREPARE_FIXTURES__" not in group.read_text()
            raise RuntimeError("import rejected")
    assert list(workspace.iterdir()) == [existing]
    assert "__PREPARE_FIXTURES__" in source.read_text()
    assert (fixtures / "group.stepgroup.json").is_file()


def test_manifest_identity_keeps_native_sources_independent():
    item = {"caseIds": ["case"], "selection": [{"caseId": "case", "selectionId": "row", "inputs": {"n": 8}}]}
    assert smoke.expected_identity([item]) == item
    with pytest.raises(ValueError, match="independent complete plans"):
        smoke.expected_identity([item, item])
    assert item["selection"][0]["caseId"] == "case"


def test_reload_report_assertion_rejects_missing_selection_and_changed_skip_list(tmp_path, monkeypatch):
    receipt = {"sequenceId": "normal", "matchedNodeId": "check", "entryNodeId": "$end",
               "matched": ["check"], "notMatched": [], "notChecked": ["first"], "skipped": ["first"]}
    item = {"prepareReports": {"reload": [receipt]}}
    summary = tmp_path / "summary.json"
    summary.write_text(json.dumps({"caseRuns": [{"caseId": "reload", "runId": "run"}]}))
    evidence = {"exported": {"summary": {"path": str(summary)}}}
    children = {"run": {"prepare": []}}
    monkeypatch.setattr(smoke.flow_ci, "verify_child_summaries", lambda *args: children)
    with pytest.raises(ValueError, match="Prepare report mismatch"):
        smoke.verify_prepare_reports([item], evidence, tmp_path)
    children["run"]["prepare"] = [dict(receipt)]
    assert smoke.verify_prepare_reports([item], evidence, tmp_path) == ["reload"]
    children["run"]["prepare"][0]["skipped"] = []
    with pytest.raises(ValueError, match="Prepare report mismatch"):
        smoke.verify_prepare_reports([item], evidence, tmp_path)


def test_multiple_junit_roots_preserve_expected_failure_properties_without_child_duplicates(tmp_path):
    runner = script("run_smoke_tests")
    runs = []
    for index in range(2):
        name = f"case{index}"
        junit = tmp_path / f"{index}.xml"
        junit.write_text(f'<testsuite><testcase name="{name}[row]" /></testsuite>')
        summary = tmp_path / f"{index}.json"
        summary.write_text(json.dumps({"caseRuns": [{"caseId": name, "rowId": "row",
                                                    "expectedFailureMatched": index == 0,
                                                    "cleanupOutcome": "Verified"}]}))
        def declaration(path, kind, instance=""):
            raw = path.read_bytes()
            return {"path": str(path), "bytes": len(raw), "sha256": hashlib.sha256(raw).hexdigest(),
                    "artifactKind": kind, "instanceId": instance}
        evidence = {"exported": {"junit": declaration(junit, "junit"),
                                 "child-junit": declaration(junit, "junit", "child/"),
                                 "summary": declaration(summary, "summary")}}
        journal = tmp_path / f"ci-{index}.json"
        journal.write_text(json.dumps(evidence))
        runs.append({"passed": True, "journal": str(journal)})
    runner.write_junit({"requestedLayers": ["flow"], "passed": True,
                       "flow": {"passed": True, "runs": runs}}, {}, tmp_path)
    result = ET.parse(tmp_path / "smoke.xml")
    leaves = result.findall(".//testcase")
    assert [leaf.get("name") for leaf in leaves] == ["case0[row]", "case1[row]"]
    assert leaves[0].find("properties/property[@name='expectedFailureMatched']").get("value") == "True"
    assert not result.findall(".//error")


def test_suite_failure_keeps_prior_receipt_and_resume_only_observes_original(tmp_path, monkeypatch):
    adapter = script("flow_smoke")
    items = [{"module": name, "caseIds": [name], "selection": [{"caseId": name, "selectionId": name, "inputs": {}}]}
             for name in ("base", "prepare", "later")]
    calls = []
    async def source(manifest, output, port, budget, resume_path=None):
        item = manifest["flow"][0]
        calls.append((item["module"], resume_path))
        if item["module"] == "prepare" and resume_path is None:
            raise ValueError("import rejected")
        return {"passed": True, "expected": 1, "operationId": "original-" + item["module"]}
    monkeypatch.setattr(adapter, "_run_source", source)
    result = asyncio.run(adapter.run_flow({"flow": items}, tmp_path, 8011, 30))
    assert result["passed"] is False
    assert [row[0] for row in calls] == ["base", "prepare"]
    assert result["runs"][0]["operationId"] == "original-base"
    assert result["runs"][1]["error"] == "import rejected"
    resume = tmp_path / "original.json"
    resume.write_text(json.dumps({"operationId": "original-prepare", "expectedIdentity": smoke.expected_identity([items[1]])}))
    calls.clear()
    result = asyncio.run(adapter.run_flow({"flow": items}, tmp_path, 8011, 30, resume))
    assert result["passed"] is True
    assert calls == [("prepare", resume)]


def test_endpoint_lock_initializes_missing_parent(tmp_path):
    helper = script("flow_test_acceptance")
    path = tmp_path / "state/AcceptanceLocks/flow.lock"
    with helper.endpoint_lock(path):
        assert path.is_file()
    assert path.read_bytes() == b"0"
    with helper.endpoint_lock(path):
        assert path.is_file()


def test_legacy_endpoint_lock_remains_exclusive_without_creating_old_root(tmp_path):
    from upilot_mcp.output_paths import ACCEPTANCE_LOCKS, LEGACY_STATE

    helper = script("flow_test_acceptance")
    name = "flow-acceptance-8011.lock"
    current = tmp_path / ACCEPTANCE_LOCKS / name
    old = tmp_path / LEGACY_STATE / "AcceptanceLocks" / name
    with helper.endpoint_lock(current):
        assert not old.parent.exists()
    with helper.endpoint_lock(old):
        with pytest.raises(OSError):
            with helper.endpoint_lock(current):
                pytest.fail("Both endpoint owners acquired the lock")
    with helper.endpoint_lock(current):
        assert current.is_file()
