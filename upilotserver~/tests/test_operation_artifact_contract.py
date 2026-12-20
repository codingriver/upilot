"""Operation attachments use explicit file declarations, with isolated project files."""
from copy import deepcopy
import hashlib

from upilot_mcp.domain import task_service
from upilot_mcp.domain.task_service import TaskDomainService


def state(project, artifacts):
    return {"operationId": "artifact-contract", "projectPath": str(project),
            "jobSpec": {"flowPlan": {}}, "lastStatusData": {"artifacts": artifacts}}


def test_explicit_artifacts_preserve_metadata_and_verify_files(tmp_path):
    path = tmp_path / "report.json"
    content = b'first\nlast\n'
    path.write_bytes(content)
    digest = hashlib.sha256(content).hexdigest()
    declaration = {"kind": "file", "path": path.name, "bytes": len(content), "sha256": digest,
                   "instanceId": "case-1", "artifactKind": "report"}
    original = state(tmp_path, {"summary": declaration, "attachments": [declaration],
                               "pending": False, "phase": "completed", "hashText": digest,
                               "pathText": path.name, "startReceipt": {"status": "committed"},
                               "extra": {"kind": "metadata", "value": {"path": "not-a-file"}}})
    original["jobSpec"]["artifactRules"] = {"readReportTailLines": 1}
    snapshot = deepcopy(original)
    artifacts, errors = TaskDomainService()._collect_operation_artifacts(original, 2000)
    assert errors == [] and original == snapshot
    for name in ("summary", "attachments[0]"):
        item = artifacts[name]
        assert item["path"] == str(path.resolve()) and item["exists"] is True
        assert item["sha256"] == digest and item["bytes"] == len(content)
        assert item["instanceId"] == "case-1" and item["artifactKind"] == "report"
        assert item["tail"] == "last"
    for name in ("pending", "phase", "hashText", "pathText", "startReceipt"):
        assert artifacts[name] == {"kind": "metadata", "value": snapshot["lastStatusData"]["artifacts"][name]}
    assert artifacts["extra"] == {"kind": "metadata", "value": {"path": "not-a-file"}}

    bad = {**declaration, "bytes": len(content) + 1, "sha256": "0" * 64}
    artifacts, errors = TaskDomainService()._collect_operation_artifacts(state(tmp_path, {"summary": bad}), 0)
    assert {error["error"] for error in errors} == {"ARTIFACT_DECLARED_BYTES_MISMATCH", "ARTIFACT_DECLARED_SHA256_MISMATCH"}
    assert artifacts["summary"]["sha256"] == bad["sha256"]
    assert artifacts["summary"]["actualSha256"] == digest
    assert artifacts["summary"]["actualBytes"] == len(content)


def test_invalid_declarations_never_read_files_or_expand_scope(tmp_path, monkeypatch, caplog):
    path = tmp_path / "available.json"
    path.write_text("{}", encoding="utf-8")

    def unexpected_read(_):
        raise AssertionError("An invalid declaration must not read a file.")

    monkeypatch.setattr(task_service, "_read_stable_artifact", unexpected_read)
    cases = [
        ({"summary": {"path": path.name}}, "ARTIFACT_KIND_INVALID"),
        ({"summary": {"file": path.name}}, "ARTIFACT_KIND_INVALID"),
        ({"summary": {"kind": "FILE", "path": path.name}}, "ARTIFACT_KIND_INVALID"),
        ({"summary": {"kind": [], "path": path.name}}, "ARTIFACT_KIND_INVALID"),
        ({"summary": {"kind": "file", "file": path.name}}, "ARTIFACT_FILE_PATH_INVALID"),
        ({"summary": {"kind": "file", "path": path.name, "file": path.name}}, "ARTIFACT_FILE_PATH_INVALID"),
        ({"attachments": {}}, "ARTIFACT_ATTACHMENTS_INVALID"),
        ({"attachments": [path.name]}, "ARTIFACT_ATTACHMENT_INVALID"),
        ({"attachments": [{"path": path.name}]}, "ARTIFACT_ATTACHMENT_INVALID"),
        ({"summary": {"kind": "file", "path": "../outside.json"}}, "ARTIFACT_PATH_OUTSIDE_PROJECT"),
        ({"summary": {"kind": "file", "path": "missing.json"}}, "ARTIFACT_MISSING"),
        ({"summary": {"kind": "file", "path": "."}}, "ARTIFACT_NOT_A_FILE"),
        ({"attachments": [{"kind": "file", "path": path.name}], "attachments[0]": "reserved"}, "ARTIFACT_NAME_CONFLICT"),
    ]
    cases.extend(({"summary": {"kind": "file", "path": value}}, "ARTIFACT_FILE_PATH_INVALID")
                 for value in (None, "", " ", 1, True, [], {}))
    for source, expected in cases:
        snapshot = state(tmp_path, source)
        before = deepcopy(snapshot)
        _, errors = TaskDomainService()._collect_operation_artifacts(snapshot, 0)
        assert [error["error"] for error in errors] == [expected], source
        assert snapshot == before
    assert any(record.levelname == "ERROR" and "artifact-contract" in record.getMessage() for record in caplog.records)
    assert TaskDomainService()._collect_operation_artifacts(state(tmp_path, {"attachments": []}), 0) == ({}, [])
