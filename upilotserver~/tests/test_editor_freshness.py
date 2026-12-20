"""Editor evidence stays usable for ten minutes without weakening other gates."""
from types import SimpleNamespace

import pytest

from upilot_mcp.config import UPilotConfig, _config_from_raw
from upilot_mcp.editor_diagnostics import EDITOR_CONTEXT_STALE_MS, main_thread_observation
from upilot_mcp.server import WsOrchestratorServer
from upilot_mcp.state_store import EDITOR_STATE_CONTRACT_VERSION, StateStore


@pytest.mark.parametrize("raw", [{}, {"cache": {}}, {"cache": {"contextStaleMs": 0}}])
def test_missing_cache_limit_defaults_to_ten_minutes(raw):
    assert UPilotConfig().context_stale_ms == 600000
    assert _config_from_raw(raw).context_stale_ms == 600000


def test_explicit_cache_limit_is_preserved():
    assert _config_from_raw({"cache": {"contextStaleMs": 12345}}).context_stale_ms == 12345


@pytest.mark.parametrize("age,stale", [(15604, False), (599999, False), (600000, False), (600001, True)])
def test_cache_expiry_boundary_uses_real_snapshot_receipt(monkeypatch, tmp_path, age, stale):
    clock = [1000000]
    monkeypatch.setattr("upilot_mcp.state_store._now_ms", lambda: clock[0])
    state = StateStore()
    state.configure_project(str(tmp_path))
    assert state.commit_bridge_bootstrap({
        "stateContractVersion": EDITOR_STATE_CONTRACT_VERSION,
        "projectId": "project-a", "producerEpoch": "epoch-a", "sessionId": "session-a",
        "sequence": 1, "snapshotId": "session-a:1", "observedAt": clock[0],
        "connected": True, "authoritative": True, "source": "editor.execution_state",
        "uStatus": "EditMode", "unityState": {
            "version": 1, "kind": "unity-status", "status": 1,
            "projectPath": str(tmp_path), "producerEpoch": "unity-epoch", "domainGeneration": 1,
            "processId": 123, "processCreatedAt": 456, "sequence": 1, "observedAt": clock[0],
            "isPlaying": False, "isPaused": False, "isUpdating": False, "unityIsCompiling": False,
            "compilerRunning": False, "reloadPending": False, "playModeState": "edit",
        },
        "playModeState": "edit", "compilePhase": "completed", "compileStatus": "completed",
        "compileOperationId": "compile-a", "terminal": True, "errorsVerified": True,
        "verificationPending": False,
    }, {})
    clock[0] += age
    for execution in (state.execution_state(), state.response_context()):
        assert execution["ageMs"] == age
        assert execution["isStale"] is stale
        assert execution["authoritative"] is not stale
        assert execution["ready"] is not stale
    # Configured cache overrides remain effective, independently of the default.
    assert state.execution_state(stale_after_ms=10000)["isStale"] is True
    state.editor.connected = False
    assert state.execution_state()["blockedReason"] == "UnityDisconnected"


@pytest.mark.parametrize("snapshot_age,pump_age,connected,session,epoch,expected,reason", [
    (0, 15604, True, "session-a", "epoch-a", False, "fresh_same_identity_evidence"),
    (600000, 600000, True, "session-a", "epoch-a", False, "fresh_same_identity_evidence"),
    (0, 600001, True, "session-a", "epoch-a", True, "main_thread_pump_stale"),
    (600001, 600001, True, "session-a", "epoch-a", None, "editor_snapshot_not_fresh"),
    (0, None, True, "session-a", "epoch-a", None, "main_thread_pump_missing"),
    (0, 100, False, "session-a", "epoch-a", None, "unity_not_connected"),
    (0, 100, True, "session-b", "epoch-a", None, "identity_transition_or_missing"),
    (0, 100, True, "session-a", "", None, "identity_transition_or_missing"),
])
def test_main_thread_observation_boundary_and_identity(
    snapshot_age, pump_age, connected, session, epoch, expected, reason
):
    now = 2000000
    result = main_thread_observation({
        "receivedAt": now - snapshot_age,
        "lastMainThreadPumpAt": now - pump_age if pump_age is not None else 0,
        "unityConnected": connected, "sessionId": session, "producerEpoch": epoch,
    }, "session-a", now)
    assert result["notPumping"] is expected
    assert result["reason"] == reason


@pytest.mark.parametrize("snapshot_age,pump_age,authoritative,status,reason", [
    (0, 15604, True, "responsive", "fresh_same_identity_evidence"),
    (600000, 600000, True, "responsive", "fresh_same_identity_evidence"),
    (0, 600001, False, "waiting_editor", "main_thread_pump_stale"),
    (600001, 600001, False, "unknown", "editor_snapshot_not_fresh"),
    (0, 100, False, "unknown", "snapshot_not_authoritative"),
])
def test_server_observation_uses_same_ten_minute_boundary(
    snapshot_age, pump_age, authoritative, status, reason
):
    now = 2000000
    server = SimpleNamespace(
        session_manager=SimpleNamespace(
            active=SimpleNamespace(session_id="session-a", last_heartbeat_at=now),
            heartbeat_timeout_ms=9000,
        ),
        state=SimpleNamespace(
            editor=SimpleNamespace(session_id="session-a", last_main_thread_pump_at=now - pump_age,
                                   authoritative=authoritative),
            producer_epoch="epoch-a", received_at=now - snapshot_age,
        ),
        _editor_lifecycle_recovery=None, _editor_stall_active=None, _recent_editor_stall=None,
    )
    observation = WsOrchestratorServer._build_editor_observation(
        server, observed_at_ms=now, network_connected=True, lifecycle_observation=(None, "")
    )
    assert observation["status"] == status
    assert observation["reason"] == reason


@pytest.fixture
def stalled_editor_observation(monkeypatch):
    # Supply the admitted evidence directly to the diagnostic consumer.
    monkeypatch.setattr(WsOrchestratorServer, "_resolve_expected_project_path", staticmethod(lambda _: ""))
    server = WsOrchestratorServer()
    now = 2_000_000
    server.session_manager = SimpleNamespace(
        active=SimpleNamespace(session_id="session-a", last_heartbeat_at=now - 100),
        heartbeat_timeout_ms=9_000,
    )
    server.state.producer_epoch = "epoch-a"
    server.state.received_at = now
    server.state.editor.session_id = "session-a"
    server.state.editor.last_main_thread_pump_at = now - EDITOR_CONTEXT_STALE_MS - 1
    server.state.editor.authoritative = True
    return server, now


def test_stall_snapshot_expiry_interrupts_without_recovery(stalled_editor_observation):
    server, now = stalled_editor_observation
    first = server._sample_editor_observation(observed_at_ms=now, network_connected=True)
    assert first["status"] == "waiting_editor"

    expired_at = now + EDITOR_CONTEXT_STALE_MS + 1
    # Traffic is still arriving, but it conveys no new Editor snapshot.
    server.session_manager.active.last_heartbeat_at = expired_at - 100
    expired = server._sample_editor_observation(observed_at_ms=expired_at, network_connected=True)

    assert expired["heartbeat_age_ms"] == 100
    assert expired["status"] == "unknown"
    assert expired["reason"] == "editor_snapshot_not_fresh"
    assert expired["recent_stall"]["outcome"] == "interrupted"
    assert expired["recent_stall"]["reason"] == "editor_snapshot_not_fresh"
    assert expired["recent_stall"]["observation_count"] == 1


@pytest.mark.parametrize("producer_epoch,outcome", [("epoch-a", "recovered"), ("epoch-b", "interrupted")])
def test_stall_recovery_requires_pump_progress_from_same_identity(stalled_editor_observation, producer_epoch, outcome):
    server, now = stalled_editor_observation
    first = server._sample_editor_observation(observed_at_ms=now, network_connected=True)
    assert first["status"] == "waiting_editor"

    server.state.received_at = now + 100
    stalled = server._sample_editor_observation(observed_at_ms=now + 100, network_connected=True)
    assert stalled["status"] == "waiting_editor"
    assert stalled["observation_count"] == 2
    assert stalled["recent_stall"] is None

    server.state.producer_epoch = producer_epoch
    server.state.received_at = now + 200
    server.state.editor.last_main_thread_pump_at = now + 200
    advanced = server._sample_editor_observation(observed_at_ms=now + 200, network_connected=True)

    assert advanced["status"] == "responsive"
    assert advanced["recent_stall"]["outcome"] == outcome
    assert advanced["recent_stall"]["producer_epoch"] == "epoch-a"
    assert advanced["recent_stall"]["observation_count"] == 2


def test_stall_status_queries_do_not_change_history(stalled_editor_observation):
    server, now = stalled_editor_observation
    for offset in (0, 100):
        observed = server.editor_observation(observed_at_ms=now + offset, network_connected=True)
        assert observed["status"] == "waiting_editor"
        assert observed["observation_count"] == 0
        assert observed["recent_stall"] is None

    sampled = server._sample_editor_observation(observed_at_ms=now + 200, network_connected=True)
    assert sampled["observation_count"] == 1
    assert sampled["waiting_since_ms"] == now + 200
    for offset in (300, 400):
        observed = server.editor_observation(observed_at_ms=now + offset, network_connected=True)
        assert observed["observation_count"] == 1
        assert observed["waiting_since_ms"] == sampled["waiting_since_ms"]

    server.state.received_at = now + 500
    server.state.editor.last_main_thread_pump_at = now + 500
    observed = server.editor_observation(observed_at_ms=now + 500, network_connected=True)
    assert observed["status"] == "responsive"
    assert observed["recent_stall"] is None

    sampled = server._sample_editor_observation(observed_at_ms=now + 600, network_connected=True)
    assert sampled["recent_stall"]["outcome"] == "recovered"
    assert sampled["recent_stall"]["observation_count"] == 1
    observed = server.editor_observation(observed_at_ms=now + 700, network_connected=True)
    observed["recent_stall"]["outcome"] = "tampered"
    observed = server.editor_observation(observed_at_ms=now + 800, network_connected=True)
    assert observed["recent_stall"]["outcome"] == "recovered"
