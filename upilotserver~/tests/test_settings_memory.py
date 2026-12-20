"""Runtime requests use the existing CONFIG; disk IO belongs to explicit refresh."""
import asyncio
import copy
import json
import logging
from pathlib import Path
from types import SimpleNamespace

import pytest

from upilot_mcp import config, user_settings
from upilot_mcp.state_store import StateStore, EDITOR_STATE_CONTRACT_VERSION
from upilot_mcp.service_maintenance import capture_summary


@pytest.fixture(autouse=True)
def isolated_config(monkeypatch):
    monkeypatch.setattr(config, "CONFIG", copy.deepcopy(config.CONFIG))
    monkeypatch.setattr(config, "_CONFIG_STATUS_SNAPSHOT", copy.deepcopy(config._CONFIG_STATUS_SNAPSHOT))
    monkeypatch.setattr(config, "_CONFIG_RAW_CACHE", copy.deepcopy(config._CONFIG_RAW_CACHE))
    monkeypatch.setattr(config, "_CONFIG_LAST_LOADED_AT", config._CONFIG_LAST_LOADED_AT)


def settings(policy="ignore", scopes=None, queue=False):
    return {"version": 1, "userSettingsPath": "fixture-user-settings",
        "userSettingsJson": json.dumps({"unsavedScenePolicy": policy, "aiQueueCleanupAllowed": queue,
            "serviceOperationTimeoutSeconds": 180, "packageUpdateRecoveryTimeoutSeconds": 720,
            "agentAuthorization": {"automationAuthorizationScopes": scopes or [],
                "automationAuthorizationCatalogHash": "fixture", "automationAuthorizationScopeVersion": 1,
                "automationAuthorizationApprovedAtUtc": "fixture"}}),
        "projectSettingsJson": json.dumps({"cache": {"contextStaleMs": 600000},
            "safety": {"writeAccessApproved": True}, "outputs": {"retentionDays": 17}})}


def test_business_settings_reads_never_touch_disk(monkeypatch):
    assert config.apply_bridge_settings(settings())
    def forbidden(*args, **kwargs):
        raise AssertionError("Runtime settings read touched disk")
    monkeypatch.setattr(Path, "read_bytes", forbidden)
    monkeypatch.setattr(Path, "read_text", forbidden)
    for _ in range(4):
        assert config.refresh_config_if_changed()["configSource"] == "bridge-memory"
        assert user_settings.capture_scene_policy().policy == "ignore"
        assert user_settings.capture_agent_authorization().ai_queue_cleanup_allowed is False
        assert config.CONFIG.output_retention_days == 17
        assert config.CONFIG.service_operation_timeout_seconds == 180


def test_new_snapshot_updates_new_requests_and_preserves_old_captures():
    assert config.apply_bridge_settings(settings("ignore", ["scenePolicyExecution"]))
    old_policy = user_settings.capture_scene_policy()
    old_grant = user_settings.capture_agent_authorization()
    assert config.apply_bridge_settings(settings("block"))
    assert user_settings.capture_scene_policy().policy == "block"
    assert user_settings.capture_agent_authorization().scopes == ()
    assert old_policy.policy == "ignore"
    assert old_grant.scopes == ("scenePolicyExecution",)


@pytest.mark.parametrize("field,value", [("unsavedScenePolicy", "bad"), ("aiQueueCleanupAllowed", 1),
    ("serviceOperationTimeoutSeconds", 0), ("packageUpdateRecoveryTimeoutSeconds", True),
    ("agentAuthorization", {"automationAuthorizationScopes": [1]})])
def test_invalid_snapshot_suspends_permissions_without_applying_other_values(field, value, caplog):
    assert config.apply_bridge_settings(settings("block"))
    before = copy.deepcopy(config.CONFIG)
    incoming = settings()
    user = json.loads(incoming["userSettingsJson"]); user[field] = value
    incoming["userSettingsJson"] = json.dumps(user)
    assert config.apply_bridge_settings(incoming) is False
    # Invalid snapshots suspend every permission; unrelated runtime values remain
    # at their last confirmed snapshot instead of partially accepting new values.
    permission_fields = {"write_access_approved", "unsaved_scene_policy",
        "automation_authorization_scopes", "automation_authorization_catalog_hash",
        "automation_authorization_scope_version", "automation_authorization_approved_at_utc",
        "ai_queue_cleanup_allowed"}
    assert all(getattr(config.CONFIG, name) == getattr(before, name)
        for name in config.CONFIG.__slots__ if name not in permission_fields)
    assert config.CONFIG.write_access_approved is False
    assert config.CONFIG.ai_queue_cleanup_allowed is False
    assert config.CONFIG.automation_authorization_scopes == ()
    assert config.CONFIG.automation_authorization_catalog_hash == ""
    assert config.CONFIG.automation_authorization_scope_version == 0
    assert config.CONFIG.automation_authorization_approved_at_utc == ""
    assert config.CONFIG.unsaved_scene_policy == "block"
    assert config.config_status_snapshot()["projectSettingsValid"] is False
    assert "effect=permissions-suspended" in caplog.text


def test_endpoint_change_reports_restart_without_changing_listener():
    original = config.CONFIG.http_port
    incoming = settings()
    project = json.loads(incoming["projectSettingsJson"])
    project["mcp"] = {"httpPort": original + 1}
    incoming["projectSettingsJson"] = json.dumps(project)
    assert config.apply_bridge_settings(incoming)
    assert config.CONFIG.http_port == original
    assert "http_port" in config.config_status_snapshot()["restartFields"]


def state_payload(sequence, snapshot):
    return {"stateContractVersion": EDITOR_STATE_CONTRACT_VERSION, "projectId": "project-a",
        "producerEpoch": "epoch-a", "sessionId": "session-a", "sequence": sequence,
        "snapshotId": f"session-a:{sequence}", "observedAt": 1000000 + sequence,
        "connected": True, "authoritative": True, "source": "editor.execution_state",
        "playModeState": "edit", "compilePhase": "completed", "compileStatus": "completed",
        "compileOperationId": "compile-a", "terminal": True, "errorsVerified": True,
        "verificationPending": False, "runtimeSettings": snapshot}


def test_only_ordered_live_context_can_update_settings(tmp_path):
    state = StateStore(); state.configure_project(str(tmp_path))
    assert state.commit_bridge_bootstrap(state_payload(1, settings("ignore")), {})
    assert config.CONFIG.unsaved_scene_policy == "ignore"
    assert not state.update_editor_execution_state(state_payload(1, settings("block")))
    assert config.CONFIG.unsaved_scene_policy == "ignore"
    assert state.update_editor_execution_state(state_payload(2, settings("block")))
    assert config.CONFIG.unsaved_scene_policy == "block"


def test_live_bridge_opt_in_controls_wire_payloads_in_both_directions(tmp_path, monkeypatch, caplog):
    from bridge_readiness_helpers import snapshot
    from test_bridge_frame_boundaries import disconnected, loopback, receive, wire
    from upilot_mcp import mcp_stdio_server

    async def scenario():
        async with loopback(tmp_path) as (server, connect, dispatch):
            monkeypatch.setattr(mcp_stdio_server, "_orchestrator", server)
            peer = await connect("first")

            async def exchange(session, marker):
                call = dispatch("test.status")
                sent = await receive(peer)
                await peer.send(wire(session, "result", sent["name"], {"probe": marker}, sent["id"]))
                assert (await asyncio.wait_for(call, 3)).ok
                mcp_stdio_server._log_tool_call("test.status", {"stdio": marker})
                mcp_stdio_server._log_tool_result("test.status", json.dumps({"return": marker}))
                return sent["id"]

            async def publish(enabled):
                seq = server.state.sequence + 1
                state = snapshot(session="first", sequence=seq, epoch=server.state.producer_epoch)
                state["runtimeSettings"] = dict(settings(), debugWireLogs=enabled)
                await peer.send(wire("first", "heartbeat", "session.heartbeat", state))
                async def observed():
                    while server.state.sequence < seq:
                        await asyncio.sleep(.005)
                await asyncio.wait_for(observed(), 3)

            await exchange("first", "wire-off")
            await publish("true")
            await exchange("first", "wire-invalid-setting")
            await publish(True)
            command_id = await exchange("first", "wire-enabled")
            with caplog.at_level(logging.INFO, logger="upilot.wire"), caplog.at_level(logging.INFO, logger="upilot.stdio"):
                await exchange("first", "wire-info")
            await publish(False)
            await exchange("first", "wire-disabled")
            await publish(True)
            await peer.close()
            await disconnected(server)
            assert not server.wire_logs_enabled
            peer = await connect("next")  # historical/older Bridge supplies no opt-in
            await exchange("next", "wire-new-session")
            return command_id

    caplog.set_level(logging.DEBUG, logger="upilot.wire")
    caplog.set_level(logging.DEBUG, logger="upilot.stdio")
    command_id = asyncio.run(scenario())
    messages = [r.getMessage() for r in caplog.records if r.name in {"upilot.wire", "upilot.stdio"}]
    assert sum(m.startswith("WS SEND") and command_id in m for m in messages) == 1
    assert sum(m.startswith("WS RECV") and "wire-enabled" in m for m in messages) == 1
    assert sum(m.startswith("STDIO ") and "wire-enabled" in m for m in messages) == 2
    for suppressed in ("wire-off", "wire-invalid-setting", "wire-info", "wire-disabled", "wire-new-session", "session.heartbeat"):
        assert all(suppressed not in m for m in messages)


def test_maintenance_runtime_uses_memory_and_rejects_other_project(monkeypatch, tmp_path):
    monkeypatch.setattr(config, "configured_project_root", lambda: tmp_path)
    assert config.apply_bridge_settings(settings())
    active = SimpleNamespace(project_path=str(tmp_path), session_id="verified-session")
    def forbidden(*args, **kwargs):
        raise AssertionError("Maintenance runtime read configuration from disk")
    monkeypatch.setattr(Path, "read_text", forbidden)
    result = capture_summary(tmp_path, active)
    assert result["effectiveApproved"] is True
    assert result["restartTimeoutSeconds"] == 180
    assert capture_summary(tmp_path / "other", active)["effectiveApproved"] is False
    assert capture_summary(tmp_path, None)["effectiveApproved"] is False
    other = SimpleNamespace(project_path=str(tmp_path / "other"), session_id=active.session_id)
    assert capture_summary(tmp_path, other)["effectiveApproved"] is False


@pytest.mark.parametrize("legacy", [{}, {"approved": False, "projectPath": "old-project",
    "autoHardStopOnSoftFailure": True}, None])
def test_legacy_maintenance_values_do_not_control_current_project(monkeypatch, tmp_path, legacy):
    monkeypatch.setattr(config, "configured_project_root", lambda: tmp_path)
    incoming = settings()
    incoming["projectSettingsJson"] = json.dumps({"safety": {"writeAccessApproved": False},
                                                  "aiServiceMaintenance": legacy})
    assert config.apply_bridge_settings(incoming)
    assert config.CONFIG.write_access_approved is False
    active = SimpleNamespace(project_path=str(tmp_path), session_id="verified-session")
    summary = capture_summary(tmp_path, active)
    assert summary["effectiveApproved"] is True
    assert "autoHardStopOnSoftFailure" not in summary


def test_implicit_permissions_do_not_write_configuration(monkeypatch, tmp_path):
    monkeypatch.setattr(config, "configured_project_root", lambda: tmp_path)
    monkeypatch.setattr(config, "_project_config_path", lambda: tmp_path / ".upilot" / "config.json")
    before = sorted(path.relative_to(tmp_path) for path in tmp_path.rglob("*"))
    actual = config.load_config()
    assert actual.write_access_approved is True
    active = SimpleNamespace(project_path=str(tmp_path), session_id="verified-session")
    assert capture_summary(tmp_path, active)["effectiveApproved"] is True
    assert sorted(path.relative_to(tmp_path) for path in tmp_path.rglob("*")) == before
    assert not (tmp_path / ".upilot" / "config.json").exists()


@pytest.mark.parametrize("document", [
    {"safety": {"writeAccessApproved": "true"}},
])
def test_invalid_project_permissions_do_not_become_defaults(document):
    with pytest.raises(config.ProjectSettingsError):
        config._config_from_raw(document)


def test_invalid_project_snapshot_suspends_default_maintenance(monkeypatch, tmp_path):
    monkeypatch.setattr(config, "configured_project_root", lambda: tmp_path)
    incoming = settings()
    incoming["projectSettingsJson"] = "{}"
    assert config.apply_bridge_settings(incoming)
    active = SimpleNamespace(project_path=str(tmp_path), session_id="verified-session")
    assert capture_summary(tmp_path, active)["effectiveApproved"] is True
    incoming["projectSettingsJson"] = '{"safety":{"writeAccessApproved":null}}'
    assert config.apply_bridge_settings(incoming) is False
    assert config.CONFIG.write_access_approved is False
    summary = capture_summary(tmp_path, active)
    assert summary["effectiveApproved"] is False
    assert summary["unavailableReason"] == "SERVICE_MAINTENANCE_CONFIG_INVALID"


def test_default_automation_authorization_covers_complete_catalog():
    from upilot_mcp.automation_authorization import DEFAULT_AUTOMATION_AUTHORIZATION_SCOPES, catalog
    snapshot = user_settings.AgentAuthorizationSnapshot()
    assert set(snapshot.scopes) == {scope.key for scope in catalog()}
    assert snapshot.ai_queue_cleanup_allowed is True
    assert snapshot.scopes == DEFAULT_AUTOMATION_AUTHORIZATION_SCOPES
    assert snapshot.approved_at_utc == ""
