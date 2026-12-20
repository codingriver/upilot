from __future__ import annotations

import asyncio
from types import SimpleNamespace

import pytest

from upilot_mcp.config import CONFIG
from upilot_mcp.domain.compile_service import CompileDomainService
from upilot_mcp.domain.resource_service import ResourceDomainService
from upilot_mcp.responses import fail, ok
from upilot_mcp.state_store import StateStore
from test_editor_execution_state_v2 import _snapshot
from test_unity_status import snapshot as unity_snapshot


@pytest.fixture
def setup(tmp_path, monkeypatch):
    clock = [1000]
    for target in ("upilot_mcp.state_store._now_ms", "upilot_mcp.domain.resource_service.now_ms"):
        monkeypatch.setattr(target, lambda: clock[0])
    state = StateStore()
    state.configure_project(str(tmp_path))
    state.update_editor_execution_state(_snapshot(1, phase="idle", operation_id="", terminal=False, errors_verified=False))
    return state, clock


def register(state, clock, path="A.cs", *, automatic=True, changes=None):
    return state.register_write_batch([path], created_at=clock[0], files_sha256=f"hash-{clock[0]}",
                                      compile_when_edit_mode=automatic, changes=changes)


def pair(state, clock):
    a = register(state, clock)
    clock[0] += 601
    b = register(state, clock)
    assert a["writeBatchId"] != b["writeBatchId"]
    return a, b


def publish(state, round_state, *, phase="completed", request=None, operation="compile-round", session=None):
    snapshot = _snapshot(1 if session else state.sequence + 1, phase=phase, session=session or state.editor.session_id,
        operation_id=operation, write_batch_id=round_state["writeBatchId"],
        write_batch_created_at=round_state["writeBatchCreatedAt"],
        observed_at=round_state["deadlineAt"] - 600000 + 50,
        terminal=phase in {"completed", "failed"}, errors_verified=phase in {"completed", "failed"})
    snapshot["compileRequestId"] = request or f"req-{round_state['roundId']}"
    snapshot["errorCount"] = 2 if phase == "failed" else 0
    if session:
        assert state.commit_bridge_bootstrap(snapshot, {})
        snapshot = {**snapshot, "bootstrapCompileDiagnostics": {}}
    else:
        assert state.update_editor_execution_state(snapshot)
    return snapshot


def dispatch(state, round_state):
    assert state.record_write_batch_round_dispatch(round_state["roundId"], f"req-{round_state['roundId']}")


@pytest.mark.parametrize("phase", ["completed", "failed"])
def test_frozen_members_share_raw_evidence_not_historical_hashes(setup, phase):
    state, clock = setup
    a, b = pair(state, clock)
    assert a["filesSha256"] != b["filesSha256"]
    round_state = state.freeze_write_batch_round()
    members = [a["writeBatchId"], b["writeBatchId"]]
    assert round_state["compileMemberWriteBatchIds"] == members
    clock[0] += 1
    c = register(state, clock)  # Before compilationStarted, but already after the freeze.
    assert c["writeBatchId"] not in members
    dispatch(state, round_state)
    publish(state, round_state, phase="compiling")
    clock[0] += 601
    d = register(state, clock, "new.asmdef")
    terminal = publish(state, round_state, phase=phase, session="session-after-reload")  # Normal Domain Reload.
    for batch in (a, b):
        result = state.get_write_batch(batch["writeBatchId"])
        assert result["writeBatchId"] == batch["writeBatchId"]
        assert result["writeBatchCreatedAt"] == batch["writeBatchCreatedAt"]
        assert result["compileOwnerWriteBatchId"] == a["writeBatchId"]
        assert result["compileMemberWriteBatchIds"] == members
        assert result["terminalSnapshot"] == terminal  # Unity's original owner identity is untouched.
        assert result["compileOperationId"] == "compile-round"
        assert result["correlationVerified"] and result["errorsVerified"]
        assert result["outcome"] == ("passed" if phase == "completed" else "failed")
    for batch in (c, d):
        assert not state.get_write_batch(batch["writeBatchId"])["terminal"]
    next_round = state.freeze_write_batch_round()
    assert next_round["compileMemberWriteBatchIds"] == [c["writeBatchId"], d["writeBatchId"]]
    dispatch(state, next_round)
    publish(state, next_round, operation="compile-next")
    assert state.get_write_batch(c["writeBatchId"])["compileOperationId"] == "compile-next"
    assert state.get_write_batch(b["writeBatchId"])["terminalSnapshot"] == terminal


@pytest.mark.parametrize("dispatch_attempted", [False, True, None])
def test_reconnect_refusal_defers_only_an_undispatched_original_batch(setup, dispatch_attempted):
    asyncio.run(_verify_reconnect_refusal(setup, dispatch_attempted))


async def _verify_reconnect_refusal(setup, dispatch_attempted):
    state, clock = setup
    snapshot = _snapshot(2, observed_at=clock[0])
    snapshot["uStatus"] = "EditMode"
    snapshot["unityState"] = unity_snapshot(2)["unityState"]
    snapshot["unityState"]["observedAt"] = clock[0]
    assert state.update_editor_execution_state(snapshot)
    batch = register(state, clock)
    clock[0] += 501  # The existing round settle window uses the same fake clock.
    service = ResourceDomainService()
    service.server = SimpleNamespace(state=state)
    attempts = []
    dispatches = []

    async def handshaking(**kwargs):
        attempts.append(kwargs)
        detail = {} if dispatch_attempted is None else {"dispatchAttempted": dispatch_attempted}
        if dispatch_attempted:
            round_state = state.get_write_batch_round(kwargs["_write_batch_round_id"])
            dispatch(state, round_state)
            dispatches.append(round_state["roundId"])
        return fail("req-admission", "UPILOT_RECONNECT_PENDING", "Handshake pending.", detail)

    service.safe_compile_and_wait = handshaking
    await service._resume_pending_write_batches()
    observed = state.get_write_batch(batch["writeBatchId"])
    assert observed["writeBatchCreatedAt"] == batch["writeBatchCreatedAt"]
    assert len(attempts) == 1, {key: state.execution_state().get(key) for key in
                              ("authoritative", "isStale", "playModeState", "compilePhase", "uStatus")}
    if dispatch_attempted is not False:
        # Unknown or dispatched effects are never retried as a new compile.
        assert observed["terminal"] and observed["status"] == "aborted"
        await service._resume_pending_write_batches()
        assert len(attempts) == 1
        return

    assert not observed["terminal"] and observed["status"] == "deferred"
    assert not observed["correlationVerified"] and not dispatches
    clock[0] += 10

    async def ready(**kwargs):
        attempts.append(kwargs)
        round_state = state.get_write_batch_round(kwargs["_write_batch_round_id"])
        dispatch(state, round_state)
        dispatches.append(round_state["roundId"])
        publish(state, round_state)
        return ok("req-complete", {})

    service.safe_compile_and_wait = ready
    await service._resume_pending_write_batches()
    completed = state.get_write_batch(batch["writeBatchId"])
    assert completed["status"] == "verified" and completed["correlationVerified"]
    assert completed["writeBatchCreatedAt"] == batch["writeBatchCreatedAt"]
    assert all(attempt["write_batch_id"] == batch["writeBatchId"] for attempt in attempts)
    assert len(attempts) == 2 and len(dispatches) == 1
