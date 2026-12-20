import hashlib
import json

import pytest

from upilot_mcp.flow_artifacts import read_record
from upilot_mcp.flow_ci import export_artifacts, read_exported_execution_journal
from upilot_mcp.domain.task_service import _read_stable_artifact
from upilot_mcp import flow_journal


def append_record(path, value, **identity):
    record = {"recordVersion": 1, "recordId": "commit:case", "recordType": "caseResult",
              "suiteRunId": "suite", "runId": "case", "executionCommit": "commit", "value": value, **identity}
    content = (json.dumps(record) + "\n").encode()
    reference = {key: value for key, value in record.items() if key not in {"recordVersion", "value"}}
    reference.update(referenceVersion=1, offset=path.stat().st_size if path.exists() else 0,
                     bytes=len(content), sha256=hashlib.sha256(content).hexdigest(), path=str(path),
                     kind="file", artifactKind="summary")
    with path.open("ab") as stream:
        stream.write(content)
    return reference, content


def test_batch_export_keeps_same_title_suite_ranges_and_terminal_batch_result_separate(tmp_path):
    path = tmp_path / "report-batch.jsonl"
    first, a = append_record(path, {"title": "same"}, batchId="batch", suiteRunId="one", recordId="one/9:suiteResult:",
                             recordType="suiteResult", runId="", executionCommit="one/9")
    second, b = append_record(path, {"title": "same"}, batchId="batch", suiteRunId="two", recordId="two/9:suiteResult:",
                              recordType="suiteResult", runId="", executionCommit="two/9")
    footer, c = append_record(path, {"batchId": "batch", "status": "Succeeded"}, batchId="batch", suiteRunId="",
                              recordId="batch:batchResult:", recordType="batchResult", runId="", executionCommit="batch")
    out = tmp_path / "export"
    exported = export_artifacts({"first": first, "second": second, "batch": footer}, tmp_path, out)
    for key, content in (("first", a), ("second", b), ("batch", c)):
        assert (out / exported[key]["exportRelativePath"]).read_bytes() == content
    assert not _read_stable_artifact(path, first)[1]
    with pytest.raises(ValueError, match="IDENTITY"):
        read_record(path, {**first, "suiteRunId": "two"})


def test_record_survives_append_and_detects_range_or_identity_tampering(tmp_path):
    path = tmp_path / "report-suite.jsonl"
    reference, content = append_record(path, {"outcome": "Succeeded"})
    append_record(path, {"later": True}, recordId="next")
    assert read_record(path, reference) == content
    evidence, error = _read_stable_artifact(path, reference)
    assert not error and evidence["bytes"] == reference["bytes"]
    with pytest.raises(ValueError, match="IDENTITY"):
        read_record(path, {**reference, "runId": "different"})
    path.write_bytes(b"!" + path.read_bytes()[1:])
    with pytest.raises(ValueError, match="HASH"):
        read_record(path, reference)


def test_v5_export_reads_committed_combined_resources_offline(tmp_path):
    project = tmp_path / "project"
    directory = project / "Logs/UPilot/Flow-2026-11-13_12-00-00/execution/suite"
    directory.mkdir(parents=True)
    (directory / "plan.json").write_text(json.dumps({"plan": {"name": "frozen"}}))
    (directory / "journal.jsonl").write_text(json.dumps({"version": 1, "runId": "suite", "plan": "plan.json"}) + "\n"
        + json.dumps({"seq": 2, "updates": [{"id": "step", "resourceRef": "owned"}]}) + "\n")
    (directory / "resources.jsonl").write_text(json.dumps({"seq": 1, "resourceId": "owned", "value": {"released": False}})
        + "\n" + json.dumps({"seq": 3, "resourceId": "owned", "value": {"released": True}}) + "\n")
    pointer = {"storageFormatVersion": 5, "journal": str(directory / "journal.jsonl"), "seq": 2}
    path = directory.parents[1] / "report-suite.jsonl"
    reference, _ = append_record(path, pointer, recordType="executionReference")
    reference["artifactKind"] = "executionCheckpoint"
    append_record(path, {"later": True}, recordId="later")
    exported = export_artifacts({"checkpoint": reference}, project, tmp_path / "export")
    assert len(exported) == 4
    project.rename(tmp_path / "unavailable")
    result = read_exported_execution_journal(pointer, exported, tmp_path / "export")
    assert result["resources"]["owned"] == {"released": False}


def test_diagnostic_filter_precedes_serialization_and_writes_exact_run_file(tmp_path, monkeypatch):
    run = tmp_path / "Logs/UPilot/Flow-2026-11-13_12-00-00"
    def forbidden(value):
        raise AssertionError("Filtered diagnostics must not redact or serialize")
    with monkeypatch.context() as patch:
        patch.setattr(flow_journal, "redact", forbidden)
        assert flow_journal.write(tmp_path, "step", "request", {"value": object()}, level="DEBUG",
                                  output_directory=run, minimum_level="Info")
    assert not run.exists()
    assert flow_journal.write(tmp_path, "case.completed", "request", {"status": "Succeeded"},
                              output_directory=run, minimum_level="Info")
    assert [path.name for path in run.iterdir()] == ["flow.log"]


@pytest.mark.parametrize("offset,size", [(-1, 1), (0, 0), (True, 1), (0, 64 * 1024 * 1024 + 1)])
def test_invalid_ranges_are_rejected_before_read(tmp_path, offset, size):
    with pytest.raises(ValueError, match="REFERENCE"):
        read_record(tmp_path / "missing", {"referenceVersion": 1, "offset": offset, "bytes": size})


def test_frozen_report_draft_is_rehydrated_at_original_sequence_and_verified(tmp_path):
    from upilot_mcp.flow_ci import CiError, _read_execution_journal

    body = '{"summary":"original"}'
    marker = "case/evidence"
    draft = "case/report-draft/" + hashlib.sha256(body.encode()).hexdigest()
    files = {
        "execution/suite/plan.json": "{}",
        "execution/suite/journal.jsonl": "\n".join(map(json.dumps, [
            {"plan": "plan.json"}, {"seq": 1, "updates": [{"id": "case", "reportRef": marker}]},
            {"seq": 2, "updates": []}, {"seq": 3, "updates": []}])),
    }
    rows = [
        {"seq": 1, "resourceId": marker, "value": {"reportCommitJson": body}},
        {"seq": 2, "resourceId": draft, "value": {"json": body}},
        {"seq": 2, "resourceId": marker, "value": {"reportDraftRef": draft}},
        {"seq": 3, "resourceId": marker, "value": {"reportDraftRef": draft, "next": True}},
    ]
    def read(sequence):
        files["execution/suite/resources.jsonl"] = "\n".join(map(json.dumps, rows))
        pointer = {"storageFormatVersion": 5, "journal": "execution/suite/journal.jsonl", "seq": sequence}
        return _read_execution_journal(pointer, files.__getitem__)["resources"][marker]

    assert read(1) == read(2) == {"reportCommitJson": body}
    assert read(3) == {"reportCommitJson": body, "next": True}
    rows[1]["value"]["json"] = '{"summary":"replaced"}'
    with pytest.raises(CiError, match="EVIDENCE_REPORT_DRAFT_INVALID"):
        read(3)


def test_explicit_zip_contains_only_declared_artifacts_and_deduplicates_aliases(tmp_path):
    from zipfile import ZipFile
    from upilot_mcp.flow_ci import CiError, archive_export

    root = tmp_path / "artifacts"
    root.mkdir()
    session = root / "000-session.json"
    session.write_bytes(b'{"active":false}')
    (root / "unrelated.json").write_text("private")
    item = {"path": str(session), "exportRelativePath": session.name, "bytes": session.stat().st_size,
            "sha256": hashlib.sha256(session.read_bytes()).hexdigest()}
    receipt = tmp_path / "ci-result.json"
    receipt.write_text(json.dumps({"operationId": "original", "exitCode": 0, "job": {"private": "omitted"}, "exported": {
        "manifest": {**item, "artifactKind": "consoleCapture.manifest"},
        "summary": {**item, "artifactKind": "consoleCapture.summary"}}}))
    target = tmp_path / "flow.zip"
    archive_export(receipt, target)
    with ZipFile(target) as zip_file:
        assert zip_file.namelist() == ["artifacts/000-session.json", "report-artifacts.json"]
        manifest = json.loads(zip_file.read("report-artifacts.json"))
        assert manifest["operationId"] == "original" and "job" not in manifest
        assert manifest["exported"]["manifest"]["path"] == manifest["exported"]["summary"]["path"]
        assert zip_file.read("artifacts/000-session.json") == session.read_bytes()
    with pytest.raises(FileExistsError):
        archive_export(receipt, target)
    session.write_bytes(b'{"active": true}')
    invalid = tmp_path / "invalid.zip"
    with pytest.raises(CiError, match="EVIDENCE_ARCHIVE_FILE_CHANGED"):
        archive_export(receipt, invalid)
    assert not invalid.exists()


def test_batch_publication_resolves_early_case_ranges_and_rejects_unsafe_names(tmp_path):
    project = tmp_path / "project"
    run = project / "Logs/UPilot/Flow-example"
    pending = run / "execution/suite/report.pending"
    pending.parent.mkdir(parents=True)
    original, body = append_record(pending, {"outcome": "Succeeded"})
    target = run / "report-同名-01.jsonl"
    index = run / ".summary-publishing.json"
    index.write_text(json.dumps({"items": [{"suiteRunId": "suite", "reportFile": target.name}]}))
    pending.rename(target)
    assert read_record(pending, original) == body
    index = index.rename(run / "summary.json")
    observed, error = _read_stable_artifact(pending, original)
    assert not error and observed["sha256"] == original["sha256"]
    exported = export_artifacts({"case": original}, project, tmp_path / "exported")
    assert exported["case"]["source"] == str(target)
    index.write_text(json.dumps({"items": [{"suiteRunId": "suite", "reportFile": "report-../escape.jsonl"}]}))
    with pytest.raises(ValueError, match="ROUTE_INVALID"):
        read_record(pending, original)


def test_publication_can_move_open_report_and_index_without_losing_early_reference(tmp_path, monkeypatch):
    from upilot_mcp import flow_artifacts
    run = tmp_path / "run"
    pending = run / "execution/suite/report.pending"
    pending.parent.mkdir(parents=True)
    ref, body = append_record(pending, {"outcome": "Succeeded"})
    final = run / "report-title.jsonl"
    index = run / ".summary-publishing.json"
    index.write_text(json.dumps({"items": [{"suiteRunId": "suite", "reportFile": final.name}]}))
    original = flow_artifacts._open_report

    def moving_open(path):
        stream = original(path)
        try:
            if path == pending:
                pending.rename(final)
            elif path == index:
                index.rename(run / "summary.json")
            return stream
        except BaseException:
            stream.close()
            raise

    monkeypatch.setattr(flow_artifacts, "_open_report", moving_open)
    assert _read_stable_artifact(pending, ref)[0]["sha256"] == ref["sha256"]
    assert final.exists() and not pending.exists()
    assert read_record(pending, ref) == body
    assert (run / "summary.json").exists() and not index.exists()
    assert read_record(pending, ref) == body


def test_metadata_alias_is_read_once_but_range_identities_are_still_verified(tmp_path, monkeypatch):
    from pathlib import Path
    from upilot_mcp.flow_ci import CiError
    capture = tmp_path / "session.json"
    capture.write_bytes(b"metadata")
    decl = {"kind":"file", "path":str(capture), "sha256":hashlib.sha256(b"metadata").hexdigest(), "bytes":8}
    calls = []; original = Path.read_bytes
    def counted(path):
        if path == capture: calls.append(path)
        return original(path)
    monkeypatch.setattr(Path, "read_bytes", counted)
    result = export_artifacts({"manifest":decl, "summary":dict(decl)}, tmp_path, tmp_path / "export")
    assert len(calls) == 1 and result["summary"]["path"] == result["manifest"]["path"]
    with pytest.raises(CiError, match="integrity"):
        export_artifacts({"first":decl,"bad":dict(decl, bytes=2)}, tmp_path, tmp_path / "bad")
    report = tmp_path / "report-same.jsonl"
    ref, _ = append_record(report, {})
    with pytest.raises(ValueError, match="IDENTITY"):
        export_artifacts({"case":ref, "other":dict(ref, recordId="wrong")}, tmp_path, tmp_path / "wrong")
