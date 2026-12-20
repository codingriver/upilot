"""The Server owns one handshake file and keeps its work in process memory."""
import asyncio
import json
from pathlib import Path
import sqlite3
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from upilot_mcp.domain.resource_service import ResourceDomainService
from upilot_mcp.domain.status_service import StatusDomainService
from upilot_mcp.domain.task_service import TaskDomainService
from upilot_mcp.output_paths import SERVER_BOOTSTRAP
from upilot_mcp.responses import fail, ok
from upilot_mcp.state_store import StateStore
from test_editor_execution_state_v2 import _snapshot


def open_store(root):
    store = StateStore()
    store.configure_project(str(root))
    return store


def fingerprint(path):
    return path.read_bytes(), path.stat().st_mtime_ns


def test_only_handshakes_write_to_server_directory(tmp_path, monkeypatch):
    monkeypatch.setattr("upilot_mcp.state_store._now_ms", lambda: 3000)
    state = open_store(tmp_path)
    receipt = tmp_path / SERVER_BOOTSTRAP
    assert not receipt.parent.exists()
    idle = _snapshot(1, phase="idle", operation_id="", terminal=False, errors_verified=False)
    assert state.commit_bridge_bootstrap(idle, {})
    before = fingerprint(receipt)
    common = {"projectPath": str(tmp_path), "lifecycleId": state.lifecycle_id, "startIntentSent": True}
    state.save_test_job(dict(common, taskId="task"))
    state.save_operation(dict(common, operationId="op"))
    state.save_console_evidence("compileOperationId", "op", {"coverage": "unavailable"})
    state.create_hang_capture(dict(common, captureId="dump", terminal=False))
    state.create_capture_attachment(dict(common, requestKey="attach", attachmentId="reader", sessionId="native"))
    assert state.reserve_capture_start(str(tmp_path), "key", "signature", "owner") is None
    batch = state.register_write_batch(["A.cs"], created_at=1000, files_sha256="hash", compile_when_edit_mode=True)
    round_ = state.freeze_write_batch_round()
    assert state.record_write_batch_round_dispatch(round_["roundId"], "req")
    owner = batch["writeBatchId"]
    for seq, phase in enumerate(("queued", "compiling", "compiler_finished", "verifying", "completed"), start=2):
        terminal = phase == "completed"
        payload = _snapshot(seq, phase=phase, write_batch_id=owner, write_batch_created_at=1000,
                            terminal=terminal, errors_verified=terminal, observed_at=2000, transition=phase)
        assert state.update_editor_execution_state(dict(payload, compileRequestId="req"))
    assert state.get_write_batch(owner)["correlationVerified"]
    assert state.record_write_batch_warnings(write_batch_id=owner, compile_operation_id="compile-a",
        compile_request_id="req", details_available=True, warnings_truncated=False, warnings=[{"message": "warning"}])
    for seq in range(7, 37):
        assert state.update_editor_execution_state(dict(payload, compileRequestId="req", sequence=seq,
                                                        snapshotId=f"session-a:{seq}", transition="heartbeat"))
    assert fingerprint(receipt) == before
    assert [p for p in tmp_path.rglob("*") if p.is_file()] == [receipt]

    reopened = open_store(tmp_path)
    assert reopened.get_write_batch(owner) is None
    assert reopened.get_write_batch_round(round_["roundId"]) is None
    assert not reopened.load_operations() and not reopened.load_test_jobs()
    assert reopened.get_console_evidence("compileOperationId", "op") is None
    assert reopened.get_hang_capture("dump") is None and not reopened.load_capture_attachments()
    assert not reopened.pending_write_batches() and reopened.next_write_batch_deadline is None
    assert not reopened.editor.authoritative and not reopened.editor.connected
    assert fingerprint(receipt) == before


@pytest.mark.parametrize("valid", [True, False])
def test_old_stores_are_never_opened_or_modified(tmp_path, valid, monkeypatch):
    paths = [tmp_path / SERVER_BOOTSTRAP.parent / "recovery.jsonl",
             tmp_path / ".upilot/temp/state/ServerState/state-v4.sqlite3",
             tmp_path / "Library/UPilot/ServerState/state-v4.sqlite3"]
    for path in paths:
        path.parent.mkdir(parents=True, exist_ok=True)
        if valid and path.suffix == ".jsonl":
            row = {"writeBatchId": "old", "status": "deferred", "compileWhenEditMode": True}
            document = {"schemaVersion": 1, "projectPath": str(tmp_path), "changes": [["batch", "old", row]]}
            path.write_bytes((json.dumps(document) + "\n").encode())
        elif valid:
            db = sqlite3.connect(path)
            try:
                db.executescript("PRAGMA user_version=4; CREATE TABLE write_batches(write_batch_id TEXT, status TEXT);"
                                 "INSERT INTO write_batches VALUES('old','deferred');")
            finally:
                db.close()
        else:
            path.write_bytes(b"invalid\n")
    for path in paths[1:3]:
        wal = path.with_name(path.name + "-wal")
        wal.write_bytes(b"unread sidecar")
        paths.append(wal)
    before = {p: fingerprint(p) for p in paths}
    original_open = Path.open
    def guard(path, *args, **kwargs):
        assert path not in before, f"Attempted to open old store {path}"
        return original_open(path, *args, **kwargs)
    with monkeypatch.context() as patch:
        patch.setattr(Path, "open", guard)
        for _ in range(2):
            state = open_store(tmp_path)
            assert not state.pending_write_batches() and state.get_write_batch("old") is None
            batch = state.register_write_batch(["B.cs"], created_at=3000, files_sha256="b", compile_when_edit_mode=False)
            assert state.get_write_batch(batch["writeBatchId"])["status"] == "pending"
    assert {p: fingerprint(p) for p in paths} == before


def test_reload_retains_deferred_work_but_new_server_has_no_dispatch_authority(tmp_path, monkeypatch):
    async def check():
        monkeypatch.setattr("upilot_mcp.state_store._now_ms", lambda: 3000)
        state = open_store(tmp_path)
        play = _snapshot(1, phase="idle", operation_id="", terminal=False, errors_verified=False)
        assert state.commit_bridge_bootstrap(dict(play, playModeState="play"), {})
        batch = state.register_write_batch(["A.cs"], created_at=1000, files_sha256="a", compile_when_edit_mode=True)
        original = batch["writeBatchId"]
        state.mark_write_batch(original, "deferred")
        deadline = state.next_write_batch_deadline
        assert deadline == 601000
        state.invalidate_editor_context()
        state.configure_project(str(tmp_path))
        assert state.pending_write_batches()[0]["writeBatchId"] == original
        reconnected = dict(play, sessionId="session-b", snapshotId="session-b:1", producerEpoch="epoch-b",
                           pendingWriteBatchId=original, playModeState="edit", transition="domain_reload_recovered")
        assert state.commit_bridge_bootstrap(reconnected, {})
        assert state.next_write_batch_deadline == deadline
        frozen = state.freeze_write_batch_round()
        assert frozen["compileMemberWriteBatchIds"] == [original]
        assert state.record_write_batch_round_dispatch(frozen["roundId"], "compile-once")
        common = {"projectPath": str(tmp_path), "lifecycleId": state.lifecycle_id, "startIntentSent": True}
        state.save_test_job(dict(common, taskId="task-unknown", startSendState="sent_unknown"))
        state.save_operation(dict(common, operationId="op-unknown"))
        reopened = open_store(tmp_path)
        assert not reopened.pending_write_batch_id and not reopened.freeze_write_batch_round()
        assert reopened.commit_bridge_bootstrap(dict(reconnected, sequence=2, snapshotId="session-b:2"), {})
        assert reopened.get_write_batch(original) is None and not reopened.freeze_write_batch_round()
        service = TaskDomainService()
        service.server = SimpleNamespace(state=reopened)
        service._async_tasks, service._operations = {}, {}
        assert (await service.task_status("task-unknown")).error.code == "TASK_NOT_FOUND"
        assert (await service.operation_status("op-unknown")).error.code == "OPERATION_NOT_FOUND"
        resources = ResourceDomainService()
        resources.server = service.server
        assert (await resources.write_batch_status(original)).error.code == "WRITE_BATCH_NOT_FOUND"

    asyncio.run(check())


def test_failed_bootstrap_cannot_publish_or_consume_batch_evidence(tmp_path, monkeypatch):
    monkeypatch.setattr("upilot_mcp.state_store._now_ms", lambda: 3000)
    state = open_store(tmp_path)
    idle = _snapshot(1, phase="idle", operation_id="", terminal=False, errors_verified=False)
    assert state.commit_bridge_bootstrap(idle, {}, {"helloId": "first"})
    receipt = tmp_path / SERVER_BOOTSTRAP
    before = fingerprint(receipt)
    batch = state.register_write_batch(["A.cs"], created_at=1000, files_sha256="a", compile_when_edit_mode=True)
    def fail_replace(*_):
        raise OSError("simulated sharing violation")
    terminal = _snapshot(2, write_batch_id=batch["writeBatchId"], write_batch_created_at=1000, observed_at=2000)
    with monkeypatch.context() as patch:
        patch.setattr("upilot_mcp.bootstrap_receipt.os.replace", fail_replace)
        assert not state.commit_bridge_bootstrap(terminal, {}, {"helloId": "second"})
    assert state.sequence == 1 and not state.editor.authoritative
    assert not state.get_write_batch(batch["writeBatchId"])["terminal"]
    assert fingerprint(receipt) == before
    assert state.commit_bridge_bootstrap(terminal, {}, {"helloId": "second"})
    assert state.get_write_batch(batch["writeBatchId"])["correlationVerified"]


def test_damaged_historical_bootstrap_waits_for_a_fresh_handshake(tmp_path):
    receipt = tmp_path / SERVER_BOOTSTRAP
    receipt.parent.mkdir(parents=True)
    receipt.write_bytes(b"truncated")
    stage = receipt.with_suffix(".json.tmp")
    stage.write_bytes(b"uncommitted")
    state = open_store(tmp_path)
    assert not state.execution_state()["ready"] and state.sequence == 0
    assert receipt.read_bytes() == b"truncated" and stage.read_bytes() == b"uncommitted"
    assert state.commit_bridge_bootstrap(_snapshot(1), {}, {"helloId": "fresh"})
    assert json.loads(receipt.read_bytes())["helloId"] == "fresh" and not stage.exists()


def test_unbatched_acceptance_uses_observed_starts_and_unity_owned_milestones(monkeypatch):
    monkeypatch.syspath_prepend(str(Path(__file__).resolve().parents[1] / "scripts"))
    from p1_compile_empty_identity import identity_checks, observe_compile

    report = {}
    for operation, key in (("first", "unbatchedTerminal"), ("second", "restoreTerminal")):
        start = dict(compileOperationId=operation, compileOrigin="unity_auto", compilePhase="compiling",
                     authoritative=True, isStale=False, terminal=False, errorsVerified=False, lastCompilerFinishedAt=0,
                     lastCompileVerifiedAt=0, lastTerminalCompileAt=0, lastCompileRequestedAt=0)
        observe_compile(report, dict(start, isStale=True, lastCompilerFinishedAt=999))
        observe_compile(report, start)
        milestones = [dict(stage=phase, observedAt=i) for i, phase in
                      enumerate(("compiling", "compiler_finished", "domain_reload", "verifying", "terminal"), start=1)]
        milestones[-1].update(phase="completed", terminal=True, errorsVerified=True)
        report[key] = {"compileOperationId": operation, "compileEvidence": {
            "compileOperationId": operation, "persistenceVerified": True, "milestones": milestones}}
    checks = identity_checks(report)
    assert checks["freshStartedEvidence"] and checks["completeLifecycle"]
    report["lifecycleSnapshots"].pop()
    evidence = report["restoreTerminal"]["compileEvidence"]
    evidence["compileOperationId"] = "first"
    checks = identity_checks(report)
    assert not checks["freshStartedEvidence"] and not checks["completeLifecycle"]
    evidence["compileOperationId"] = "second"
    evidence["milestones"].pop(2)
    assert not identity_checks(report)["completeLifecycle"]


def test_keyed_capture_never_replays_an_unknown_start(tmp_path):
    async def check():
        service = StatusDomainService()
        state = open_store(tmp_path)
        service.server = SimpleNamespace(state=state)
        entered, release = asyncio.Event(), asyncio.Event()
        async def lost_response(*args):
            entered.set()
            await release.wait()
            return fail("req", "CONNECTION_LOST", "response unknown")
        call = AsyncMock(side_effect=lost_response)
        service.dispatcher = SimpleNamespace(call=call)
        args = dict(request_key="capture-a", expected_server_lifecycle_id=state.lifecycle_id)
        first = asyncio.create_task(service.console_capture_start(**args))
        try:
            await asyncio.wait_for(entered.wait(), 2)
            duplicate = await service.console_capture_start(**args)
            assert duplicate.error.code == "CAPTURE_OWNERSHIP_RECOVERY_REQUIRED"
            assert duplicate.error.detail["startState"] == "intent_sent"
            assert (await service.console_capture_start(title="different", **args)).error.code == "CAPTURE_START_REQUEST_CONFLICT"
        finally:
            release.set()
            await asyncio.wait_for(first, 2)
        assert first.result().error.code == "CONNECTION_LOST"
        assert (await service.console_capture_start(**args)).error.detail["startState"] == "response_unknown"
        service.server.state = open_store(tmp_path)
        for stale in (args, {"request_key": "legacy-unscoped"}):
            rejected = await service.console_capture_start(**stale)
            assert rejected.error.code == "CAPTURE_START_LIFECYCLE_MISMATCH"
            assert rejected.error.detail["dispatchAttempted"] is False
        assert call.await_count == 1 and not (tmp_path / SERVER_BOOTSTRAP.parent).exists()
        call.side_effect = None
        call.return_value = ok("req", {"session": {"sessionId": "native-new"}})
        current = dict(request_key="capture-b", expected_server_lifecycle_id=service.server.state.lifecycle_id)
        started = await service.console_capture_start(**current)
        assert started.ok and started.data["ownerToken"]
        duplicate = await service.console_capture_start(**current)
        assert duplicate.error.detail["sessionId"] == "native-new" and "ownerToken" not in duplicate.error.detail
        assert (await service.console_capture_start()).ok
        assert call.await_count == 3


    asyncio.run(check())
