from __future__ import annotations

from copy import deepcopy

import pytest

from upilot_mcp.state_store import EDITOR_STATE_CONTRACT_VERSION, StateStore
from upilot_mcp.unity_status import STATUS_NAMES, read_unity_status


def snapshot(sequence=1, *, status="EditMode", phase="completed", native_compiling=False):
    mode = "play" if status == "Playing" else "pause" if status == "Paused" else "edit"
    unity = {
        "kind": "unity-status", "version": 1, "status": STATUS_NAMES.index(status),
        "projectPath": "C:/fixture", "producerEpoch": "unity-owner", "domainGeneration": 1,
        "processId": 123, "processCreatedAt": 456, "sequence": sequence, "observedAt": 3000,
        "isPlaying": mode in ("play", "pause"), "isPaused": mode == "pause", "isUpdating": False,
        "unityIsCompiling": native_compiling, "compilerRunning": status == "Compiling",
        "reloadPending": status.endswith("Reloading"), "playModeState": mode,
        "compileCycleId": "cycle-a", "reloadId": "reload-a" if status.endswith("Reloading") else "",
    }
    return {
        "stateContractVersion": EDITOR_STATE_CONTRACT_VERSION,
        "projectId": "project-a", "producerEpoch": "compile-owner", "sessionId": "bridge-a",
        "sequence": sequence, "snapshotId": f"bridge-a:{sequence}", "observedAt": 3000,
        "connected": True, "authoritative": True, "source": "editor.execution_state",
        "processId": 123, "processCreatedAt": 456,
        "uStatus": status, "unityState": unity, "playModeState": mode,
        "isCompiling": native_compiling, "isUpdating": False,
        "compileStatus": phase, "compilePhase": phase, "compileOperationId": "compile-a",
        "terminal": phase in ("completed", "failed"),
        "verificationPending": phase not in ("completed", "failed"),
        "errorsVerified": phase in ("completed", "failed"),
    }


@pytest.fixture
def state(monkeypatch, tmp_path):
    monkeypatch.setattr("upilot_mcp.state_store._now_ms", lambda: 3000)
    value = StateStore()
    value.configure_project(str(tmp_path))
    return value


@pytest.mark.parametrize("phase,reason", [
    ("queued", "CompilationQueued"),
    ("compiler_finished", "CompileVerificationPending"),
    ("verifying", "CompileVerificationPending"),
])
def test_compile_workflow_does_not_become_unity_compiling(state, phase, reason):
    assert state.update_editor_execution_state(snapshot(phase=phase))
    result = state.execution_state()
    assert result["uStatus"] == "EditMode"
    assert result["isCompiling"] is False
    assert result["blockedReason"] == reason
    assert result["ready"] is False


def test_deferred_write_batch_keeps_playmode(state, tmp_path):
    state.register_write_batch([str(tmp_path / "A.cs")], created_at=3000, files_sha256="a", compile_when_edit_mode=True)
    assert state.update_editor_execution_state(snapshot(status="Playing"))
    result = state.execution_state()
    assert result["uStatus"] == "Playing"
    assert result["isCompiling"] is False
    assert result["compileDeferredReason"] == "PlayMode"


@pytest.mark.parametrize("status", ["Reloading", "CompileReloading", "PlayModeReloading"])
def test_reload_never_reopens_a_completed_compile(state, status):
    assert state.update_editor_execution_state(snapshot(status=status))
    result = state.execution_state()
    assert result["uStatus"] == status
    assert result["compilePhase"] == "completed"
    assert result["isCompiling"] is False
    assert result["blockedReason"] == "Unity" + status


def test_observed_compile_is_separate_from_request(state):
    assert state.update_editor_execution_state(snapshot(status="Compiling", phase="compiling", native_compiling=True))
    result = state.execution_state()
    assert result["uStatus"] == "Compiling"
    assert result["isCompiling"] is True


def test_compile_messages_do_not_write_unity_state(state):
    assert state.update_editor_execution_state(snapshot(status="Playing"))
    original = deepcopy(state.editor.unity_state)
    state.update_compile_status({"status": "queued"})
    state.update_compile_pipeline({"phase": "started"})
    state.update_compile_lifecycle({"phase": "finished", "errorCount": 0})
    assert state.editor.unity_state == original
    assert state.editor.is_compiling is False
    assert state.execution_state()["uStatus"] == "Playing"


def test_connection_loss_does_not_mutate_saved_unity_observation(state):
    assert state.update_editor_execution_state(snapshot(status="Playing"))
    original = deepcopy(state.editor.unity_state)
    state.editor.connected = False
    result = state.execution_state()
    assert result["uStatus"] == "Unknown"
    assert result["unityState"] == original
    assert result["blockedReason"] == "UnityDisconnected"


def test_older_unity_snapshot_cannot_override_newer_one(state):
    assert state.update_editor_execution_state(snapshot(2, status="Playing"))
    delayed = snapshot(3)
    delayed["unityState"]["sequence"] = 1
    assert state.update_editor_execution_state(delayed) is False
    assert state.execution_state()["uStatus"] == "Playing"


def test_unknown_snapshot_cannot_claim_ready_using_old_booleans(state):
    data = snapshot()
    data.pop("unityState")
    assert state.update_editor_execution_state(data)
    assert state.execution_state()["uStatus"] == "Unknown"
    assert state.execution_state()["ready"] is False


@pytest.mark.parametrize("field,value", [("processId", 999), ("uStatus", "Playing")])
def test_identity_or_status_disagreement_is_not_authoritative(field, value):
    data = snapshot()
    data[field] = value
    assert read_unity_status(data) is None


@pytest.mark.parametrize("phase", ["completed", "queued"])
def test_reload_event_does_not_invent_compile_state(tmp_path, phase):
    import asyncio
    from dataclasses import asdict
    from bridge_readiness_helpers import message
    from test_bridge_frame_boundaries import loopback

    async def scenario():
        async with loopback(tmp_path) as (server, connect, _dispatch):
            await connect("before")
            data = snapshot(2, status="PlayModeReloading", phase=phase)
            data.update(sessionId="before", snapshotId="before:2",
                        producerEpoch=server.state.producer_epoch,
                        processId=101, processCreatedAt=202)
            data["unityState"].update(projectPath=str(tmp_path), processId=101, processCreatedAt=202)
            assert server.state.update_editor_execution_state(data)
            original_compile = asdict(server.state.compile)
            original_unity = deepcopy(server.state.editor.unity_state)
            # Even a legacy boundary claiming a compile is not a compile snapshot.
            await server._handle_message(message("event", "domain_reload.starting", {
                "compilePhase": "domain_reload", "isCompiling": True,
            }, session="before"), ["before"], server._ws)
            assert asdict(server.state.compile) == original_compile
            assert server.state.editor.unity_state == original_unity
            assert server.state.editor.is_compiling is False

    asyncio.run(scenario())


def unified_snapshot(status="EditModeIdle", *, sequence=1, legacy_phase="completed"):
    payload = snapshot(sequence, phase=legacy_phase)
    unity = deepcopy(payload["unityState"])
    playing = status.startswith("PlayMode")
    paused = "Paused" in status
    unity.update(version=2, status=STATUS_NAMES.index(status), isPlaying=playing, isPaused=paused,
                 playModeState="pause" if playing and paused else "play" if playing else "edit",
                 isUpdating=status.endswith("UpdatingAssets"), compilerRunning=status.endswith("Compiling"),
                 unityIsCompiling=status.endswith("Compiling") or status.endswith("CompileDeferred"))
    payload.update(uStatusName=status, uStatusSnapshot=unity, playModeState=unity["playModeState"])
    return payload


@pytest.mark.parametrize("status,reason", [
    ("EditModeCompileUnverified", "CompileEvidenceUnknown"),
    ("EditModePausedCompileUnverified", "CompileEvidenceUnknown"),
    ("EditModeCompileQueued", "CompilationQueued"),
    ("EditModeCompiling", "CompilationInProgress"),
    ("EditModeCompilerFinished", "CompileVerificationPending"),
    ("EditModeCompileVerifying", "CompileVerificationPending"),
    ("EditModeCompileFailed", "CompileErrors"),
    ("EditModeCompileVerificationFailed", "CompileVerificationFailed"),
    ("EditModeUpdatingAssets", "UnityEditModeUpdatingAssets"),
    ("PlayModeCompileDeferred", "CompileDeferred"),
    ("PlayModePausedCompileDeferred", "CompileDeferred"),
    ("PlayModeCompiling", "CompilationInProgress"),
    ("BuildingPlayer", "UnityBuildingPlayer"),
])
def test_unified_authority_cannot_be_overridden_by_legacy_success(state, status, reason):
    assert state.update_editor_execution_state(unified_snapshot(status))
    result = state.execution_state()
    assert result["uStatus"] == status
    assert result["blockedReason"] == reason
    assert result["ready"] is False


@pytest.mark.parametrize("status,reason", [("EditModeIdle", ""), ("EditModePausedIdle", "EditorPaused")])
def test_unified_idle_is_not_reclassified_using_legacy_compile_phase(state, status, reason):
    assert state.update_editor_execution_state(unified_snapshot(status, legacy_phase="unknown"))
    result = state.execution_state()
    assert result["uStatus"] == status
    assert result["ready"] is (not reason)
    assert result["blockedReason"] == reason


@pytest.mark.parametrize("status", ["PlayModeIdle", "PlayModePausedIdle"])
def test_unified_play_mode_still_obeys_operation_mode_gate(state, status):
    assert state.update_editor_execution_state(unified_snapshot(status))
    assert state.execution_state()["blockedReason"] == "PlayMode"


def test_unified_deferred_compilation_is_not_physical_compilation(state):
    assert state.update_editor_execution_state(unified_snapshot("PlayModePausedCompileDeferred"))
    assert state.execution_state()["isCompiling"] is False


@pytest.mark.parametrize("field,value", [("version", 1), ("status", 9999), ("processId", 999), ("status", True)])
def test_invalid_v2_never_falls_back_to_healthy_v1(state, field, value):
    payload = unified_snapshot()
    payload["uStatusSnapshot"][field] = value
    assert read_unity_status(payload) is None
    assert state.update_editor_execution_state(payload)
    assert state.execution_state()["uStatus"] == "Unknown"
    assert state.execution_state()["ready"] is False


def test_delayed_unified_receipt_cannot_replace_newer_snapshot(state):
    assert state.update_editor_execution_state(unified_snapshot("PlayModeIdle", sequence=2))
    delayed = unified_snapshot(sequence=3)
    delayed["uStatusSnapshot"]["sequence"] = 1
    assert not state.update_editor_execution_state(delayed)
    assert state.execution_state()["uStatus"] == "PlayModeIdle"


def test_unified_snapshot_does_not_lose_pending_write_batch_gate(state, tmp_path):
    state.register_write_batch([str(tmp_path / "A.cs")], created_at=3000, files_sha256="a", compile_when_edit_mode=True)
    assert state.update_editor_execution_state(unified_snapshot())
    result = state.execution_state()
    assert result["ready"] is False
    assert result["blockedReason"] == "PendingCodeSync"


@pytest.mark.parametrize("status,playing,paused", [
    ("EditModeIdle", False, False),
    ("EditModePausedIdle", False, True),
    ("PlayModeIdle", True, False),
    ("PlayModePausedIdle", True, True),
])
def test_unified_mode_facts_preserve_edit_mode_pause(state, status, playing, paused):
    assert state.update_editor_execution_state(unified_snapshot(status))
    result = state.execution_state()
    assert result["isPlaying"] is playing
    assert result["isPaused"] is paused
    assert result["unityState"]["isPaused"] is paused
    assert result["playModeState"] == ("pause" if playing and paused else "play" if playing else "edit")


def test_edit_mode_pause_defers_the_original_write_batch(state, tmp_path, monkeypatch):
    import asyncio
    from types import SimpleNamespace
    from upilot_mcp.domain.compile_service import CompileDomainService
    from upilot_mcp.domain.resource_service import ResourceDomainService
    from upilot_mcp.responses import fail

    clock = [3000]
    monkeypatch.setattr("upilot_mcp.state_store._now_ms", lambda: clock[0])
    monkeypatch.setattr("upilot_mcp.domain.resource_service.now_ms", lambda: clock[0])
    assert state.update_editor_execution_state(unified_snapshot("EditModePausedIdle"))
    batch = state.register_write_batch([str(tmp_path / "A.cs")], created_at=clock[0],
        files_sha256="a", compile_when_edit_mode=True)
    deadline = state._write_batch_deadlines[batch["writeBatchId"]]
    service = ResourceDomainService()
    service.server = SimpleNamespace(state=state)
    service._observe_flow_reset = lambda execution: None
    scheduled, attempts = [], []
    service._schedule_write_batch_resume = lambda: scheduled.append(True)

    async def observe_compile(**kwargs):
        attempts.append(kwargs)
        return fail("fixture", "EDITOR_CONTEXT_NOT_READY", "Test observer does not dispatch Unity effects.",
                    {"dispatchAttempted": False})

    service.safe_compile_and_wait = observe_compile

    async def scenario():
        clock[0] += 501
        paused = state.execution_state()
        assert paused["isPaused"] and paused["playModeState"] == "edit"
        assert paused["compileDeferredReason"] == "EditorPaused"
        assert service._write_batch_waiting_diagnostics(batch, paused)["waitingReason"] == "paused"
        rejected = CompileDomainService._compile_precondition_error("fixture", paused)
        assert rejected is not None and rejected.error.detail["dispatchAttempted"] is False
        await service._on_editor_execution_state(paused)
        await service._resume_pending_write_batches()
        assert not scheduled and not attempts
        assert not state.get_write_batch(batch["writeBatchId"])["terminal"]
        assert state._write_batch_deadlines[batch["writeBatchId"]] == deadline

        unpaused = unified_snapshot(sequence=2)
        unpaused["observedAt"] = unpaused["uStatusSnapshot"]["observedAt"] = clock[0]
        assert state.update_editor_execution_state(unpaused)
        await service._on_editor_execution_state(state.execution_state())
        assert scheduled == [True]
        await service._resume_pending_write_batches()
        assert len(attempts) == 1
        assert attempts[0]["write_batch_id"] == batch["writeBatchId"]
        assert attempts[0]["write_batch_created_at"] == batch["writeBatchCreatedAt"]
        assert state._write_batch_deadlines[batch["writeBatchId"]] == deadline

    asyncio.run(scenario())


def test_python_wire_names_match_csharp_enum():
    import re
    from pathlib import Path
    source = (Path(__file__).resolve().parents[2] / "Editor/Core/UStatus.cs").read_text(encoding="utf-8-sig")
    entries = re.findall(r"^\s*(\w+) = (\d+),", source.split("public enum UStatus", 1)[1].split("    }", 1)[0], re.M)
    assert [(name, int(index)) for name, index in entries] == list(zip(STATUS_NAMES, range(len(STATUS_NAMES))))


# V3 separates current Unity facts from operation evidence. V1/V2 tests above retain their original meaning.
def native_snapshot(status="EditModeIdle", *, sequence=1, phase="unknown"):
    payload = unified_snapshot(status, sequence=sequence, legacy_phase=phase)
    unity = payload["uStatusSnapshot"]
    unity.update(version=3, factsObserved=True, scriptCompilationFailed=status.endswith("CompileFailed"),
                 nativeCompilerFactsAvailable=True, compilationRequested=False, scriptsCompiledSinceReload=False,
                 reloadPending=status.endswith("DomainReloading"))
    return payload


@pytest.mark.parametrize("phase", ["unknown", "queued", "compiler_finished", "verifying", "failed", "completed"])
def test_v3_native_idle_does_not_depend_on_compile_task(state, phase):
    assert state.update_editor_execution_state(native_snapshot(phase=phase))
    current = state.execution_state()
    assert current["uStatus"] == "EditModeIdle"
    assert current["ready"] is True
    assert current["compilePhase"] == phase


@pytest.mark.parametrize("status,reason", [
    ("EditModeCompiling", "CompilationInProgress"),
    ("EditModeCompileFailed", "CompileErrors"),
    ("EditModeCompileReloadPending", "DomainReloadPending"),
    ("DomainReloading", "UnityDomainReloading"),
    ("CompileDomainReloading", "UnityCompileDomainReloading"),
    ("PlayModeDomainReloading", "UnityPlayModeDomainReloading"),
])
def test_v3_native_activity_cannot_be_cleared_by_successful_task(state, status, reason):
    payload = native_snapshot(status, phase="completed")
    payload["uStatusSnapshot"]["compilerRunning"] = False  # the native flag can precede a callback
    assert state.update_editor_execution_state(payload)
    current = state.execution_state()
    assert current["uStatus"] == status
    assert current["blockedReason"] == reason
    assert current["isCompiling"] is status.endswith("Compiling")


@pytest.mark.parametrize("status", ["EditModeCompileUnverified", "EditModeCompileQueued", "EditModeCompilerFinished",
                                   "EditModeCompileVerifying", "EditModeCompileVerificationFailed", "CompileReloading"])
def test_v3_rejects_retired_states_without_healthy_legacy_fallback(state, status):
    payload = native_snapshot(status)
    assert read_unity_status(payload) is None
    assert state.update_editor_execution_state(payload)
    assert state.execution_state()["uStatus"] == "Unknown"


def test_v3_idle_never_finishes_pending_write_batch(state, tmp_path):
    batch = state.register_write_batch([str(tmp_path / "A.cs")], created_at=3000, files_sha256="a", compile_when_edit_mode=True)
    assert state.update_editor_execution_state(native_snapshot(phase="verifying"))
    current = state.execution_state()
    assert current["uStatus"] == "EditModeIdle"
    assert current["blockedReason"] == "PendingCodeSync"
    assert not state.get_write_batch(batch["writeBatchId"])["terminal"]


def test_v3_transport_refresh_does_not_renew_native_observation(state, monkeypatch):
    from upilot_mcp.editor_diagnostics import EDITOR_CONTEXT_STALE_MS
    payload = native_snapshot()
    payload["uStatusSnapshot"]["observedAt"] = 1000
    now = 1000 + EDITOR_CONTEXT_STALE_MS + 1
    monkeypatch.setattr("upilot_mcp.state_store._now_ms", lambda: now)
    payload["observedAt"] = payload["updatedAt"] = now
    assert state.update_editor_execution_state(payload)
    assert state.execution_state()["uStatus"] == "Unknown"
    assert state.execution_state()["isStale"] is True


def test_v3_has_exactly_thirty_publishable_states():
    from upilot_mcp.unity_status import V3_STATUSES
    assert len(V3_STATUSES) == 30


@pytest.mark.parametrize("field,value,reason", [
    ("kind", "bad", "invalid_kind"), ("version", 99, "unsupported_version"),
    ("version", True, "unsupported_version"), ("status", 999, "invalid_status"),
    ("status", 13, "retired_status"), ("sequence", 0, "invalid_positive_integer"),
    ("projectPath", "", "invalid_nonempty_string"), ("factsObserved", 1, "invalid_boolean"),
    ("isPlaying", "secret-input", "invalid_boolean"), ("processId", 999, "process_identity_mismatch"),
])
def test_rejected_status_preserves_safe_cause_and_recovers(state, field, value, reason):
    from upilot_mcp.unity_status import parse_unity_status
    payload = native_snapshot()
    payload["uStatusSnapshot"][field] = value
    parsed, diagnostic = parse_unity_status(payload)
    assert parsed is None and read_unity_status(payload) is None
    assert diagnostic["reason"] == reason and diagnostic["field"] == field
    assert "secret-input" not in str(diagnostic)
    assert state.update_editor_execution_state(payload)
    before = state.execution_state()
    assert before["blockedReason"] == "UnityStatusRejected" and not before["authoritative"]
    assert before["unityStatusDiagnostic"] == diagnostic
    assert not state.verify_editor_context({"snapshotId": state.snapshot_id, "sessionId": state.editor.session_id,
                                            "playModeState": "edit", "authoritative": True})
    assert state.execution_state()["source"] != "editor-context-conflict"
    assert state.execution_state()["unityStatusDiagnostic"] == diagnostic
    recovered = native_snapshot(sequence=2)
    assert state.update_editor_execution_state(recovered)
    assert state.execution_state()["ready"]
    assert state.execution_state()["unityStatusDiagnostic"] is None


def test_status_rejection_does_not_mask_disconnection_or_staleness(state, monkeypatch):
    payload = native_snapshot()
    payload["uStatusName"] = "wrong"
    assert state.update_editor_execution_state(payload)
    assert state.execution_state()["unityStatusDiagnostic"]["reason"] == "status_name_mismatch"
    state.editor.connected = False
    assert state.execution_state()["blockedReason"] == "UnityDisconnected"
    state.editor.connected = True
    monkeypatch.setattr("upilot_mcp.state_store._now_ms", lambda: 999999)
    assert state.execution_state()["blockedReason"] == "EditorContextStale"
    assert state.execution_state()["unityStatusDiagnostic"]["field"] == "uStatusName"


@pytest.mark.parametrize("rejected", [False, True])
def test_pending_batch_unknown_status_reports_actual_block_without_changing_owner(state, tmp_path, rejected):
    from types import SimpleNamespace
    from upilot_mcp.domain.resource_service import ResourceDomainService
    from upilot_mcp.domain.compile_service import CompileDomainService
    batch = state.register_write_batch([str(tmp_path / "A.cs")], created_at=3000,
                                      files_sha256="a", compile_when_edit_mode=True)
    payload = native_snapshot("Unknown", phase="completed")
    if rejected:
        payload["uStatusSnapshot"]["version"] = 99
    assert state.update_editor_execution_state(payload)
    before = state.get_write_batch(batch["writeBatchId"])
    service = ResourceDomainService.__new__(ResourceDomainService)
    service.server = SimpleNamespace(state=state)
    execution = state.execution_state()
    result = service._write_batch_waiting_diagnostics(before, execution)
    expected = "UnityStatusRejected" if rejected else "UnityStatusUnknown"
    assert result["waitingReason"] == "editor_blocked"
    assert result["waitingBlockedReason"] == expected
    assert result["waitingNextAction"] == execution["nextAction"]
    assert state.get_write_batch(batch["writeBatchId"]) == before
    compile_service = CompileDomainService.__new__(CompileDomainService)
    compile_service.server = service.server
    assert execution["terminal"]  # Historical compile completion cannot finish this new batch.
    state.compile.write_batch_id = "previous-compile-batch"
    result = compile_service._compile_waiting_diagnostics(execution)
    assert result["waitingReason"] == "editor_blocked"
    assert result["waitingBlockedReason"] == expected
    result = service._write_batch_waiting_diagnostics({**before, "terminal": True}, execution)
    assert result["waitingReason"] == "none" and result["waitingBlockedReason"] == ""


@pytest.mark.parametrize("bootstrap", [False, True])
def test_only_committed_bootstrap_retains_status_rejection_after_restart(state, bootstrap):
    payload = native_snapshot()
    payload["uStatusSnapshot"]["version"] = 99
    if bootstrap:
        assert state.commit_bridge_bootstrap(payload, {})
    else:
        assert state.update_editor_execution_state(payload)
    assert state.execution_state()["unityStatusDiagnostic"]["reason"] == "unsupported_version"
    restored = StateStore()
    restored.configure_project(state.project_path)
    result = restored.execution_state()
    assert not result["ready"] and not result["authoritative"]
    if bootstrap:
        assert result["unityStatusDiagnostic"]["reason"] == "unsupported_version"
    else:
        assert result["unityStatusDiagnostic"] is None
