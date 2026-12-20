"""Bounded release contracts using temporary files; no build, Unity or publication."""
from copy import deepcopy
from datetime import datetime, timedelta, timezone
import importlib.util
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import threading
from types import SimpleNamespace

import pytest

from upilot_mcp import release_evidence

REPO = Path(__file__).resolve().parents[2]


def load(relative):
    path = REPO / relative
    spec = importlib.util.spec_from_file_location(path.stem, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def test_generated_skill_release_outputs_have_lf_checkout_attributes():
    manifest = json.loads((REPO / "skills/upilot-mcp/template-manifest.json").read_text(encoding="utf-8"))
    paths = [
        f"skills/{entry['directory']}/{relative}"
        for entry in manifest["skills"]
        for relative in ("SKILL.md", "agents/openai.yaml")
    ]
    paths.extend(f".agents/skills/{entry['directory']}/SKILL.md" for entry in manifest["skills"])

    result = subprocess.run(
        ["git", "check-attr", "eol", "--", *paths],
        cwd=REPO,
        capture_output=True,
        text=True,
        check=True,
    )
    assert result.stdout.splitlines() == [f"{path}: eol: lf" for path in paths]


def test_quality_selection_exists_and_failed_contracts_remain_a_failed_gate(tmp_path, monkeypatch):
    quality = load("upilotserver~/scripts/check_release_quality.py")
    assert quality.CONTRACT_TESTS and len(set(quality.CONTRACT_TESTS)) == len(quality.CONTRACT_TESTS)
    for name in quality.CONTRACT_TESTS:
        assert (REPO / "upilotserver~/tests" / name).is_file(), name
    calls, doc_options = [], []

    def run(command, **kwargs):
        calls.append(command)
        kwargs["stdout"].write("controlled contract failure\n" if "pytest" in command else "checked\n")
        return SimpleNamespace(returncode=1 if "pytest" in command else 0)

    def docs(*args, **kwargs):
        doc_options.append(kwargs)
        return {"errorCheckIds": [], "warningCheckIds": []}

    monkeypatch.setattr(quality, "REPO", tmp_path)
    monkeypatch.setattr(quality, "subprocess", SimpleNamespace(run=run,
        STDOUT=quality.subprocess.STDOUT, TimeoutExpired=quality.subprocess.TimeoutExpired,
        SubprocessError=quality.subprocess.SubprocessError))
    monkeypatch.setattr(quality, "tool_inventory", lambda: {"tools": []})
    monkeypatch.setattr(quality, "documentation_checks", docs)
    monkeypatch.setattr(quality, "sweep_outputs", lambda *a, **k: None)
    monkeypatch.setattr(quality, "record_output", lambda *a, **k: None)
    monkeypatch.delenv("UPILOT_ACCEPTANCE_RUN_ID", raising=False)
    output = tmp_path / "quality"
    assert quality.main(["--output", str(output)]) == 1
    report = json.loads((output / "quality.json").read_text())
    assert not report["passed"] and report["sourceUnchanged"]
    assert report["testScope"] == list(quality.CONTRACT_TESTS)
    assert [step["name"] for step in report["steps"]] == ["contracts", "skill", "toolInventory"]
    assert [arg for arg in calls[0] if arg.startswith("tests/")] == ["tests/" + name for name in quality.CONTRACT_TESTS]
    assert not doc_options[0]["include_registry"] and not doc_options[0]["include_todo_id"]
    assert not doc_options[0]["include_history"]
    assert report["documentation"]["checked"] and not report["documentation"]["strict"]


def test_historical_docs_only_enter_checks_and_snapshot_when_enabled(tmp_path):
    quality = load("upilotserver~/scripts/check_release_quality.py")
    archive = tmp_path / quality._ARCHIVE
    archive.parent.mkdir()
    archive.write_text("# Archive", encoding="utf-8")
    evidence = archive.parent / "TestEvidence.json"
    evidence.write_text("{", encoding="utf-8")

    default = quality.documentation_checks(tmp_path)
    statuses = {check["checkId"]: check["status"] for check in default["checks"]}
    assert statuses["docs.archive"] == statuses["docs.evidence"] == "skipped"
    assert not any(path.startswith("Documentation~/") for path in default["inputSnapshot"])

    enabled = quality.documentation_checks(tmp_path, include_history=True)
    statuses = {check["checkId"]: check["status"] for check in enabled["checks"]}
    assert statuses["docs.archive"] == "passed"
    assert statuses["docs.evidence"] == "failed"
    assert {path.relative_to(tmp_path).as_posix() for path in (archive, evidence)} <= enabled["inputSnapshot"].keys()

    evidence.unlink()
    missing = quality.documentation_checks(tmp_path, include_history=True)
    assert "docs.evidence" in missing["warningCheckIds"]


def test_release_version_sync_preserves_unrelated_bytes_and_check_is_read_only(tmp_path):
    sync = load("upilotserver~/deploy/sync_release_version.py")
    package = tmp_path / "package.json"
    project = tmp_path / "upilotserver~/pyproject.toml"
    project.parent.mkdir()
    original_package = b'{\r\n  "version": "1.2.3",\r\n  "description": "keep"\r\n}\r\n'
    original_project = b'[project]\r\nname = "fixture"\r\nversion = "1.2.3"\r\n[tool.fixture]\r\nversion = "unrelated"\r\n'
    package.write_bytes(original_package)
    project.write_bytes(original_project)
    lock = project.parent / "uv.lock"
    original_lock = b'[[package]]\nname = "upilot-mcp"\nversion = "1.2.3"\n[[package]]\nname = "other"\nversion = "1.2.3"\n'
    lock.write_bytes(original_lock)
    with pytest.raises(RuntimeError, match="not synchronized"):
        sync.sync_release_version(tmp_path, "v1.2.4", check=True)
    assert package.read_bytes() == original_package and project.read_bytes() == original_project
    assert lock.read_bytes() == original_lock
    assert len(sync.sync_release_version(tmp_path, "v1.2.4")) == 3
    assert lock.read_bytes() == original_lock.replace(b'1.2.3', b'1.2.4', 1)
    assert package.read_bytes() == original_package.replace(b"1.2.3", b"1.2.4")
    assert project.read_bytes() == original_project.replace(b"1.2.3", b"1.2.4")
    assert sync.sync_release_version(tmp_path, "1.2.4", check=True) == []


def test_controlled_release_evidence_rejects_wrong_identity_age_and_incomplete_results():
    source = {"sourceCommit": "a" * 40, "sourceSha256": "b" * 64, "scope": "fixture"}
    run = {"repository": {"full_name": "owner/repo"}, "head_repository": {"full_name": "owner/repo"},
        "path": release_evidence.EVIDENCE_WORKFLOW, "head_branch": "main", "head_sha": source["sourceCommit"],
        "event": "workflow_dispatch", "conclusion": "success", "status": "completed",
        "updated_at": datetime.now(timezone.utc).isoformat()}
    release_evidence.verify_workflow_run(run, "owner/repo", source["sourceCommit"])
    for key, value in (("head_repository", {"full_name": "fork/repo"}), ("head_sha", "c" * 40),
                       ("updated_at", (datetime.now(timezone.utc) - timedelta(days=8)).isoformat())):
        with pytest.raises(ValueError):
            release_evidence.verify_workflow_run({**run, key: value}, "owner/repo", source["sourceCommit"])
    report = dict.fromkeys(("acceptancePassed", "cleanupVerified", "testIdentityVerified", "sourceUnchanged", "requireTests"), True)
    report.update(sourceIdentity=source, sourceIdentityAfter=source, runGuid="fixture-run", endedAt=1,
        fixtures=list(release_evidence.REQUIRED_FIXTURES), steps={
            "compile": {"ok": True, "data": {"errorsVerified": True, "errorTotal": 0, "status": "completed"}},
            "testStatus": {"ok": True, "data": {"status": "completed", "runGuid": "fixture-run",
                "resultAuthoritative": True, "failed": 0, "skipped": 0, "total": 3,
                "cleanupSucceeded": True, "cleanupPending": False, "unresolvedResources": [],
                "selectors": [{"kind": "fixture", "selector": name, "matchedCount": 1}
                    for name in release_evidence.REQUIRED_FIXTURES]}}})
    release_evidence.verify_required_summary(report, source)
    for field in ("cleanupVerified", "sourceUnchanged", "testIdentityVerified"):
        with pytest.raises(ValueError):
            release_evidence.verify_required_summary({**report, field: False}, source)
    mismatched = deepcopy(report)
    mismatched["steps"]["testStatus"]["data"]["runGuid"] = "another-run"
    with pytest.raises(ValueError, match="incomplete"):
        release_evidence.verify_required_summary(mismatched, source)


def test_release_preparation_loads_with_only_the_standard_library():
    script = REPO / "upilotserver~/src/upilot_mcp/release_evidence.py"
    code = ("import importlib.util,sys; "
            f"spec=importlib.util.spec_from_file_location('evidence', {str(script)!r}); "
            "module=importlib.util.module_from_spec(spec); spec.loader.exec_module(module); "
            "assert 'upilot_mcp' not in sys.modules")
    subprocess.run([sys.executable, "-S", "-B", "-c", code], cwd=REPO, check=True, timeout=30)


@pytest.mark.parametrize("fault", [None, "missing", "wrong-source", "failed", "unknown-attempt"])
def test_prepare_release_pins_successful_ci_using_only_run_metadata(tmp_path, monkeypatch, capsys, fault):
    ci = load("upilotserver~/scripts/verify_release_ci.py")
    source = "a" * 40
    run_url = "https://github.com/owner/repo/actions/runs/123"
    run = {"path": ci.WORKFLOW, "event": "push", "head_branch": "main",
           "head_sha": "b" * 40 if fault == "wrong-source" else source,
           "repository": {"full_name": "owner/repo"}, "head_repository": {"full_name": "owner/repo"},
           "run_attempt": None if fault == "unknown-attempt" else 2, "status": "completed",
           "conclusion": "failure" if fault == "failed" else "success", "html_url": run_url}
    run_list = f"repos/owner/repo/actions/workflows/quality-check.yml/runs?head_sha={source}&branch=main&per_page=100"
    calls = []

    def api(path, timeout=30):
        calls.append(path)
        if path == run_list:
            return {"workflow_runs": [] if fault == "missing" else [
                {"id": 123, "event": "push", "head_sha": source}]}
        assert path == "repos/owner/repo/actions/runs/123"
        return run

    output = tmp_path / "github-output"
    monkeypatch.setenv("GITHUB_REPOSITORY", "owner/repo")
    monkeypatch.setenv("GITHUB_OUTPUT", str(output))
    monkeypatch.setenv("UPILOT_ACCEPTANCE_RUN_ID", "456")
    monkeypatch.setattr(sys, "argv", ["verify_release_ci.py", "--source-commit", source, "--status-only"])
    monkeypatch.setattr(ci, "api", api)
    monkeypatch.setattr(ci, "command", lambda *a, **k: pytest.fail("Preparation must not download evidence"))
    monkeypatch.setattr(ci, "verify_unity_evidence", lambda *a: pytest.fail("Unity evidence belongs downstream"))

    if fault is None:
        assert ci.main() == 0
        assert output.read_text() == "quality_run_id=123\nquality_run_attempt=2\n"
        assert json.loads(capsys.readouterr().out) == {"sourceCommit": source, "qualityRunId": 123,
                                                     "qualityRunAttempt": 2, "qualityRunUrl": run_url}
    else:
        assert ci.main() == 1
        assert not output.exists()
    assert calls == ([run_list] if fault == "missing" else [run_list, "repos/owner/repo/actions/runs/123"])


@pytest.mark.parametrize("fault", ["none", "rerun", "wrong-source", "bad-report", "bad-attempt", "bad-hash"])
def test_parallel_ci_metadata_keeps_provenance_report_and_final_attempt_checks(tmp_path, monkeypatch, fault):
    ci = load("upilotserver~/scripts/verify_release_ci.py")
    monkeypatch.setenv("GITHUB_REPOSITORY", "owner/repo")
    source, run_id, attempt = "a" * 40, 123, 1
    run = {"path": ci.WORKFLOW, "event": "push", "head_branch": "main", "head_sha": source,
           "repository": {"full_name": "owner/repo"}, "head_repository": {"full_name": "owner/repo"},
           "run_attempt": attempt, "status": "completed", "conclusion": "success",
           "run_started_at": "2026-01-01T00:00:00Z"}
    jobs = [{"name": f"contracts ({platform})", "status": "completed", "conclusion": "success",
             "steps": [{"name": name, "conclusion": "success"} for name in
                       ("Check contracts and Skill pack", "Preserve source-bound quality evidence")]}
            for platform in ci.PLATFORMS]
    artifacts = [{"id": index, "name": f"upilot-quality-{platform}-{source}", "expired": False,
                  "workflow_run": {"id": run_id, "head_sha": source}, "created_at": run["run_started_at"]}
                 for index, platform in enumerate(ci.PLATFORMS, 1)]
    barrier = threading.Barrier(3, timeout=10)
    observations = []

    def api(path, timeout=30):
        if path.endswith("/123"):
            observations.append(path)
            return {**run, "run_attempt": 2} if fault == "rerun" and len(observations) > 1 else dict(run)
        barrier.wait()
        if path.endswith("/attempts/1"):
            return {**run, "head_sha": "b" * 40} if fault == "wrong-source" else {
                **run, "run_attempt": 2 if fault == "bad-attempt" else attempt}
        if "/jobs?" in path:
            return {"jobs": jobs}
        return {"total_count": len(artifacts), "artifacts": artifacts}

    def command(args, timeout=30):
        target = Path(args[args.index("--dir") + 1])
        for artifact in artifacts:
            folder = target / artifact["name"]
            folder.mkdir()
            identity = {"sourceCommit": source, "sourceSha256": "b" * 64,
                        "scope": "package-code-tests-skills-workflows-v3", "fileCount": 1}
            steps = []
            for name, filename in zip(("contracts", "skill", "toolInventory"), ("contracts.log", "skill.log", "tools.json")):
                content = b"checked\n"
                (folder / filename).write_bytes(content)
                steps.append({"name": name, "exitCode": 0, "bytes": len(content), "sha256": hashlib.sha256(content).hexdigest()})
            report = {"passed": fault != "bad-report", "sourceUnchanged": True,
                      "sourceIdentity": identity, "sourceIdentityAfter": identity,
                      "testScope": ci.expected_contracts(), "documentation": {"checked": True, "passed": True}, "steps": steps}
            content = json.dumps(report).encode()
            (folder / "quality.json").write_bytes(content)
            digest = "0" * 64 if fault == "bad-hash" else hashlib.sha256(content).hexdigest()
            (folder / "quality.json.sha256").write_text(digest, encoding="ascii")
            (folder / "contracts.xml").write_text('<testsuite tests="1" failures="0" errors="0" skipped="0"/>', encoding="utf-8")
        return ""

    monkeypatch.setattr(ci, "api", api)
    monkeypatch.setattr(ci, "command", command)
    if fault == "none":
        result = ci.verify(source, run_id, attempt, 30)
        assert result["qualityRunAttempt"] == attempt and len(result["platforms"]) == 2
        assert len(observations) == 2
    elif fault == "bad-hash":
        with pytest.raises(ValueError, match="hash does not match"):
            ci.verify(source, run_id, attempt, 30)
    else:
        with pytest.raises(ValueError):
            ci.verify(source, run_id, attempt, 30)
