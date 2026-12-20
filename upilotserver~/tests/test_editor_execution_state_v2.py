from __future__ import annotations


import asyncio
import inspect
import json
from pathlib import Path
from types import SimpleNamespace

import pytest

from upilot_mcp.config import CONFIG
from upilot_mcp.dispatcher import CommandDispatcher
from upilot_mcp.domain.status_service import StatusDomainService
from upilot_mcp.domain.resource_service import ResourceDomainService
from upilot_mcp.models import WsMessage
from upilot_mcp.output_paths import SERVER_BOOTSTRAP
from upilot_mcp.responses import fail, ok
from upilot_mcp.server import WsOrchestratorServer
from upilot_mcp.state_store import EDITOR_STATE_CONTRACT_VERSION, StateStore


@pytest.fixture(autouse=True)
def controlled_batch_clock(monkeypatch):
    # These evidence fixtures deliberately use small timestamps. Deadline tests
    # advance their own clock; real wall time must not expire unrelated batches.
    monkeypatch.setattr("upilot_mcp.state_store._now_ms", lambda: 3000)
    monkeypatch.setattr("upilot_mcp.domain.resource_service.now_ms", lambda: 3000)


def _snapshot(
    sequence: int,
    *,
    epoch: str = "epoch-a",
    session: str = "session-a",
    phase: str = "completed",
    operation_id: str = "compile-a",
    write_batch_id: str = "",
    write_batch_created_at: int = 0,
    observed_at: int = 1000,
    terminal: bool = True,
    errors_verified: bool = True,
    transition: str = "compile_completed",
) -> dict:
    return {
        "stateContractVersion": EDITOR_STATE_CONTRACT_VERSION,
        "projectId": "project-a",
        "producerEpoch": epoch,
        "sessionId": session,
        "sequence": sequence,
        "snapshotId": f"{session}:{sequence}",
        "transition": transition,
        "observedAt": observed_at,
        "connected": True,
        "authoritative": True,
        "source": "editor.execution_state",
        "playModeState": "edit",
        "isCompiling": phase in {"queued", "compiling"},
        "compileStatus": phase,
        "compilePhase": phase,
        "compileOperationId": operation_id,
        "writeBatchId": write_batch_id,
        "writeBatchCreatedAt": write_batch_created_at,
        "compileOrigin": "mcp",
        "terminal": terminal,
        "verificationPending": not terminal,
        "errorsVerified": errors_verified,
        "lastCompilerFinishedAt": observed_at - 10,
        "lastCompileVerifiedAt": observed_at if errors_verified else 0,
        "lastTerminalCompileAt": observed_at if terminal else 0,
    }


def test_only_correlated_terminal_snapshot_verifies_pending_batch(tmp_path: Path) -> None:
    state = StateStore()
    state.configure_project(str(tmp_path))
    batch = state.register_write_batch(
        [str(tmp_path / "A.cs")], created_at=1000, files_sha256="a", compile_when_edit_mode=True
    )
    batch_id = batch["writeBatchId"]

    historical = _snapshot(1, write_batch_id="old-batch", write_batch_created_at=500, observed_at=900)
    assert state.update_editor_execution_state(historical)
    assert state.execution_state()["correlationVerified"] is False
    assert state.pending_write_batch_id == batch_id

    queued = _snapshot(
        2,
        phase="queued",
        write_batch_id=batch_id,
        write_batch_created_at=1000,
        observed_at=1010,
        terminal=False,
        errors_verified=False,
        transition="compile_queued",
    )
    assert state.update_editor_execution_state(queued)
    assert state.execution_state()["ready"] is False
    assert state.get_write_batch(batch_id)["compileOperationId"] == "compile-a"

    verified = _snapshot(
        3,
        write_batch_id=batch_id,
        write_batch_created_at=1000,
        observed_at=1100,
    )
    assert state.update_editor_execution_state(verified)
    execution = state.execution_state()
    assert execution["correlationVerified"] is True
    assert execution["lastCompileVerifiedAt"] >= 1000
    assert state.get_write_batch(batch_id)["status"] == "verified"

    restored = StateStore()
    restored.configure_project(str(tmp_path))
    assert not restored.execution_state()["correlationVerified"]
    assert restored.get_write_batch(batch_id) is None


def test_session_scoped_order_keeps_history_and_compile_evidence_separate(tmp_path):
    state = StateStore()
    state.configure_project(str(tmp_path))
    historical = _snapshot(467)
    assert state.commit_bridge_bootstrap(historical, {})
    for invalid in (historical, _snapshot(466), _snapshot(1, session="session-b"),
                    _snapshot(468, epoch="replacement-epoch")):
        assert not state.update_editor_execution_state(invalid)
    assert state.sequence == 467 and state.editor.session_id == "session-a"
    for invalid in (dict(_snapshot(468), sequence=True), dict(_snapshot(468), sequence="468"),
                    dict(_snapshot(468), stateContractVersion=2),
                    dict(_snapshot(468), snapshotId="session-other:468"),
                    dict(_snapshot(468), sessionId="")):
        assert not state.update_editor_execution_state(invalid)
    assert state.update_editor_execution_state(_snapshot(468))  # Ordinary reconnect keeps the session cursor.

    # Disk history is readable, but is neither readiness nor a live ordering barrier.
    restored = StateStore()
    restored.configure_project(str(tmp_path))
    assert restored.sequence == 467 and restored.accepted_snapshot_count == 0
    assert not restored.execution_state()["authoritative"]
    restored.live_update_allowed = lambda: False
    replacement = _snapshot(1, session="session-b", phase="compiler_finished", terminal=False, errors_verified=False)
    assert not restored.update_editor_execution_state(replacement)
    # A live replacement also requires a bootstrap; the old session can never return through heartbeat.
    assert state.commit_bridge_bootstrap(replacement, {})
    assert state.sequence == 1 and state.editor.session_id == "session-b"
    assert not state.update_editor_execution_state(_snapshot(1000))
    assert not state.commit_bridge_bootstrap(replacement, {})
    assert state.update_editor_execution_state(_snapshot(2, session="session-b"))
    bootstrap = json.loads((tmp_path / SERVER_BOOTSTRAP).read_bytes())
    assert bootstrap["state"]["snapshotId"] == "session-b:1"
    assert state.sequence == 2
    restored = StateStore()
    restored.configure_project(str(tmp_path))
    assert restored.sequence == 1 and not restored.editor.authoritative


@pytest.mark.parametrize("old_phase", ["completed", "failed", "compiling"])
def test_new_process_empty_compile_identity_replaces_projection_but_retains_history(tmp_path, old_phase):
    state = StateStore()
    state.configure_project(str(tmp_path))
    batch = state.register_write_batch(
        [str(tmp_path / "A.cs")], created_at=1000, files_sha256="a", compile_when_edit_mode=True
    )
    old = _snapshot(
        1, phase=old_phase, write_batch_id=batch["writeBatchId"], write_batch_created_at=1000,
        terminal=old_phase != "compiling", errors_verified=old_phase != "compiling", observed_at=1100,
    )
    old.update(compileRequestId="old-request", processId=123, processCreatedAt=456)
    assert state.commit_bridge_bootstrap(old, {})
    saved_batch = state.get_write_batch(batch["writeBatchId"])

    current = _snapshot(
        1, epoch="epoch-b", session="session-b", phase="unknown", operation_id="",
        terminal=False, errors_verified=False, observed_at=2000, transition="startup_observed",
    )
    current.update(
        processId=123, processCreatedAt=457, compileRequestId="", compileOrigin="",
        originatingCommandRequestId="", verificationPending=False, compileStartedAt=0,
        compileFinishedAt=0, lastCompileRequestedAt=0, lastCompileStartedAt=0,
        lastCompilerFinishedAt=0, lastCompileVerifiedAt=0, lastTerminalCompileAt=0,
        compileEvidenceUnavailableReason="compile_not_observed", compileEvidence=None,
    )
    assert state.commit_bridge_bootstrap(current, {})
    execution = state.execution_state()
    assert execution["compileOperationId"] == execution["compileRequestId"] == execution["writeBatchId"] == ""
    assert execution["compilePhase"] == "unknown"
    assert not execution["terminal"] and not execution["errorsVerified"]
    assert not execution["verificationPending"] and not execution["correlationVerified"]
    assert execution["lastCompilerFinishedAt"] == execution["lastCompileVerifiedAt"] == 0
    assert state.get_write_batch(batch["writeBatchId"]) == saved_batch
    assert not state.update_editor_execution_state(dict(old, sequence=2, snapshotId="session-a:2"))

    # A new task is accepted only from the current session; old late results cannot revive history.
    new_task = dict(current, sequence=2, snapshotId="session-b:2", compileOperationId="new-compile",
                    compileRequestId="new-request", compilePhase="compiling", compileStatus="compiling",
                    verificationPending=True, compileOrigin="mcp")
    assert state.update_editor_execution_state(new_task)
    assert state.compile.compile_operation_id == "new-compile"
    assert not state.update_editor_execution_state(dict(old, sequence=3, snapshotId="session-a:3"))
    assert state.compile.compile_operation_id == "new-compile"
    restored = StateStore()
    restored.configure_project(str(tmp_path))
    assert restored.get_write_batch(batch["writeBatchId"]) is None
    assert restored.compile.compile_operation_id == ""
