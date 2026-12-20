from types import FunctionType

import pytest

from upilot_mcp import source_identity, state_store, unity_status


@pytest.fixture
def selected(monkeypatch):
    monkeypatch.setattr(source_identity, "SELECTED_CODE_ENTRIES", (
        ("upilot_mcp.unity_status", "parse_unity_status"),
        ("upilot_mcp.state_store", "parse_unity_status"),
    ))


def test_live_status_parser_and_imported_binding_match_source(selected):
    result = source_identity.selected_entry_code_evidence()
    assert result["status"] == "equivalent"
    assert all(len(item["statusConstants"]) == 2 for item in result["entries"])


@pytest.mark.parametrize("constant,value", [("STATUS_NAMES", ("Unknown",)), ("V3_STATUSES", frozenset({0}))])
def test_parser_constant_drift_is_detected_even_when_code_matches(selected, monkeypatch, constant, value):
    monkeypatch.setattr(unity_status, constant, value)
    result = source_identity.selected_entry_code_evidence()
    assert result["status"] == "different"
    for entry in result["entries"]:
        assert entry["layers"][0]["status"] == "equivalent"
        assert next(c for c in entry["statusConstants"] if c["name"] == constant)["status"] == "different"


def test_old_imported_parser_binding_is_not_hidden_by_current_module(selected, monkeypatch):
    original = unity_status.parse_unity_status
    old = FunctionType(original.__code__.replace(co_consts=original.__code__.co_consts + ("old",)),
                       original.__globals__)
    monkeypatch.setattr(state_store, "parse_unity_status", old)
    result = source_identity.selected_entry_code_evidence()
    assert result["entries"][0]["status"] == "equivalent"
    assert result["entries"][1]["status"] == "different"


def test_binding_global_drift_does_not_dump_values(selected, monkeypatch):
    original = unity_status.parse_unity_status
    old_globals = dict(original.__globals__, STATUS_NAMES=("private-fixture-value",))
    monkeypatch.setattr(state_store, "parse_unity_status", FunctionType(original.__code__, old_globals))
    result = source_identity.selected_entry_code_evidence()
    assert result["status"] == "different"
    assert "private-fixture-value" not in str(result)


def test_missing_parser_is_unknown_not_equivalent(selected, monkeypatch):
    monkeypatch.delattr(state_store, "parse_unity_status")
    assert source_identity.selected_entry_code_evidence()["status"] == "unknown"


def test_shared_test_package_changes_are_bound_in_worktree_and_git_identity(tmp_path):
    import subprocess

    def git(*args):
        return subprocess.check_output(["git", "-c", "user.name=UPilot fixture",
            "-c", "user.email=fixture@example.invalid", *args], cwd=tmp_path, text=True).strip()

    git("init", "-q")
    package = tmp_path / "Tests~/UPilot.Tests"
    package.mkdir(parents=True)
    names = ("Case.cs", "Case.flow.yaml", "Case.flow.json", "Case.cs.meta", "Tests.asmdef")
    for name in names:
        (package / name).write_bytes(b"original\r\n")
    # Unity project caches and observations must never join the package inventory.
    ignored = tmp_path / "Tests~/UPilotTest/Library/cache.bin"
    ignored.parent.mkdir(parents=True)
    ignored.write_bytes(b"cache")
    git("add", ".")
    git("commit", "-qm", "fixture")
    revision = git("rev-parse", "HEAD")
    baseline, files = source_identity.source_identity_with_files(tmp_path)
    committed, committed_files = source_identity.source_identity_with_files(tmp_path, revision)
    assert baseline == committed and files == committed_files
    assert baseline["scope"] == "package-code-tests-skills-workflows-v3"
    assert set(files) == {"Tests~/UPilot.Tests/" + name for name in names}
    project = tmp_path / "Tests~/UPilotTest"
    import_before = source_identity.acceptance_import_inputs(tmp_path, project)
    for name in names:
        path = package / name
        path.write_bytes(b"changed\n")
        assert source_identity.source_identity(tmp_path)["sourceSha256"] != baseline["sourceSha256"]
        changed = source_identity.diff_acceptance_import_inputs(
            import_before, source_identity.acceptance_import_inputs(tmp_path, project))
        assert [item["path"] for item in changed["changed"]] == ["package:Tests~/UPilot.Tests/" + name]
        path.write_bytes(b"original\n")
        assert source_identity.source_identity(tmp_path) == baseline  # LF/CRLF normalize equally.
    added = package / "Added.flow.yaml"
    added.write_text("plan: added", encoding="utf-8")
    assert source_identity.source_identity(tmp_path)["fileCount"] == len(names) + 1
    added.unlink()
    removed = package / names[0]
    removed.unlink()
    assert source_identity.source_identity(tmp_path)["fileCount"] == len(names) - 1
    # A revision uses committed blobs even when files are edited/deleted on disk.
    assert source_identity.source_identity_with_files(tmp_path, revision) == (committed, committed_files)
    git("add", "-A")
    git("commit", "-qm", "remove shared test source")
    assert source_identity.source_identity(tmp_path) == source_identity.source_identity(tmp_path, "HEAD")
    assert source_identity.source_identity(tmp_path)["sourceSha256"] != baseline["sourceSha256"]
