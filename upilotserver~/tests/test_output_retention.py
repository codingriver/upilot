"""Small grouped regressions for the cross-language output inventory contract."""
from datetime import datetime, timedelta
import hashlib
import json

from upilot_mcp.output_paths import (
    EDITOR_STATE, FLOW_REPORTS, SNAPSHOTS, OUTPUT_RECORDS, EXPIRABLE_ROOTS, QUICK_DEBUG_OBJECT_DUMP,
)
from upilot_mcp.output_retention import record_output, hold_output, sweep_outputs, project_retention_days


def test_editor_snapshot_and_pending_publish_survive_output_expiry(tmp_path):
    assert EDITOR_STATE.as_posix() == ".upilot/temp/EditorExecutionState.json"
    snapshot = tmp_path / EDITOR_STATE
    staging = snapshot.with_suffix(".json.tmp")
    snapshot.parent.mkdir(parents=True)
    for path, contents in [(snapshot, b"published"), (staging, b"pending")]:
        path.write_bytes(contents)
        assert not record_output(tmp_path, path.name, files=[path], completed_at_ms=1)

    sweep_outputs(tmp_path, allowed_roots=EXPIRABLE_ROOTS)
    assert snapshot.read_bytes() == b"published"
    assert staging.read_bytes() == b"pending"


def test_calendar_groups_references_and_unregistered_outputs(tmp_path):
    now = datetime.now().astimezone().replace(hour=23, minute=0, second=0, microsecond=0)
    def at(days):
        return int((now + timedelta(days=days)).timestamp() * 1000)
    def make(category, name):
        directory = tmp_path / category / name
        directory.mkdir(parents=True)
        (directory / "evidence.txt").write_text(name)
        return directory
    expired = make(FLOW_REPORTS, "expired")
    boundary = make(FLOW_REPORTS, "boundary")
    current = make(FLOW_REPORTS, "current")
    unknown = make(FLOW_REPORTS, "active-unregistered")
    snapshot = make(SNAPSHOTS, "old-snapshot")
    recent = make(FLOW_REPORTS, "recent")
    for name, path, days in [("expired", expired, -3), ("boundary", boundary, -2),
                             ("current", current, -20), ("snapshot", snapshot, -20)]:
        assert record_output(tmp_path, name, directories=[path], completed_at_ms=at(days))
    assert record_output(tmp_path, "recent", directories=[recent], files=[snapshot / "evidence.txt"], completed_at_ms=at(0))
    result = sweep_outputs(tmp_path, now=now, allowed_roots=EXPIRABLE_ROOTS, protected_paths=[current])
    assert result == dict(deleted=1, protected=2, errors=0, budgetElapsed=False)
    assert not expired.exists()
    assert all(path.exists() for path in [boundary, current, unknown, snapshot, recent])
    result = sweep_outputs(tmp_path, now=now + timedelta(days=4), allowed_roots=EXPIRABLE_ROOTS)
    assert result["errors"] == 0
    assert all(not path.exists() for path in [boundary, current, snapshot, recent])
    assert unknown.exists()
    # A detached reader/export holds evidence independently of the source's finish.
    held = make(SNAPSHOTS, "reader-source")
    assert record_output(tmp_path, "reader-source", directories=[held], completed_at_ms=at(-20))
    assert hold_output(tmp_path, "reader", directories=[held])
    result = sweep_outputs(tmp_path, now=now, allowed_roots=EXPIRABLE_ROOTS)
    assert result["errors"] == 0 and held.exists()
    assert record_output(tmp_path, "reader", directories=[held], completed_at_ms=at(0))
    sweep_outputs(tmp_path, now=now + timedelta(days=2), allowed_roots=EXPIRABLE_ROOTS)
    assert held.exists()
    sweep_outputs(tmp_path, now=now + timedelta(days=3), allowed_roots=EXPIRABLE_ROOTS)
    assert not held.exists()


def test_overwrite_guards_invalid_registry_and_config_without_migration(tmp_path, caplog):
    old = int((datetime.now().astimezone() - timedelta(days=20)).timestamp() * 1000)
    path = tmp_path / QUICK_DEBUG_OBJECT_DUMP
    path.parent.mkdir(parents=True)
    path.write_text("old")
    assert record_output(tmp_path, "fixed", files=[path], completed_at_ms=old)
    path.write_text("current pending output")
    result = sweep_outputs(tmp_path, allowed_roots=EXPIRABLE_ROOTS)
    assert result["protected"] == 1 and path.exists()
    assert not record_output(tmp_path, "state", files=[tmp_path / "Library/state.json"], completed_at_ms=old)
    assert not record_output(tmp_path, "root", directories=[FLOW_REPORTS], completed_at_ms=old)
    marker = tmp_path / OUTPUT_RECORDS / (hashlib.sha256(b"fixed").hexdigest() + ".json")
    entry = json.loads(marker.read_text())
    entry["files"] = ["../escaped"]
    marker.write_text(json.dumps(entry))
    result = sweep_outputs(tmp_path, allowed_roots=EXPIRABLE_ROOTS)
    assert result["errors"] == 1 and path.exists() and marker.exists()
    config = tmp_path / ".upilot/config.json"
    config.parent.mkdir()
    config.write_text(json.dumps({"logging": {"retentionDays": 8}}))
    assert project_retention_days(tmp_path) == 3
    config.write_text(json.dumps({"outputs": {"retentionDays": 8}}))
    assert project_retention_days(tmp_path) == 8
    config.write_text(json.dumps({"outputs": {"retentionDays": True}}))
    assert project_retention_days(tmp_path) == 3


def test_state_lookup_preserves_old_records_and_reports_conflicts(tmp_path):
    import pytest
    from upilot_mcp.output_paths import LEGACY_STATE, STARTUP_STATE, state_read_path

    old = tmp_path / LEGACY_STATE / STARTUP_STATE.name
    target = tmp_path / STARTUP_STATE
    assert state_read_path(tmp_path, STARTUP_STATE) == target
    assert not target.parent.exists()
    old.parent.mkdir(parents=True)
    old.write_bytes(b"old")
    assert state_read_path(tmp_path, STARTUP_STATE) == old
    assert not target.parent.exists()
    target.parent.mkdir(parents=True)
    target.write_bytes(b"current")
    with pytest.raises(ValueError, match="locations conflict"):
        state_read_path(tmp_path, STARTUP_STATE)
    assert old.read_bytes() == b"old" and target.read_bytes() == b"current"
