from __future__ import annotations

import asyncio
import os
from types import SimpleNamespace
from uuid import uuid4
from unittest.mock import AsyncMock

from upilot_mcp.domain import status_service
from upilot_mcp.responses import ok


def make_service(monkeypatch, project, supports_soft=True):
    session = SimpleNamespace(session_id="session", project_path=str(project), supports_soft_restart=supports_soft)
    reservation = SimpleNamespace(snapshot=lambda: SimpleNamespace(generation="generation"),
                                  try_reserve_maintenance=lambda *_: True,
                                  release_maintenance=lambda *_: None)
    service = status_service.StatusDomainService()
    service.server = SimpleNamespace(session_manager=SimpleNamespace(active=session),
                                     is_ready=lambda: True, connection=reservation)
    service._status_project_root = lambda: project
    service.dispatcher = SimpleNamespace(call_maintenance_control=AsyncMock(
        return_value=ok("accepted", {"status": "accepted"})))
    monkeypatch.setattr(status_service, "read_maintenance_summary", lambda *_: {
        "latest": None, "unavailableReason": "", "expectedMaintenanceId": "", "expectedBridgeSessionId": "session",
    })
    args = dict(maintenance_id=str(uuid4()), target="server", reason="test", expected_project_path=str(project),
                expected_server_process_id=os.getpid(), expected_bridge_session_id="session")
    return service, args


def test_default_dispatches_hard_without_waiting(monkeypatch, tmp_path):
    service, args = make_service(monkeypatch, tmp_path, supports_soft=False)
    assert asyncio.run(service.service_restart(**args)).ok
    sent = service.dispatcher.call_maintenance_control.await_args.args[1]
    assert sent["restartMode"] == "hard"
    assert "reservationGeneration" not in sent


def test_soft_waits_for_real_idle_and_reserves_after_drain(monkeypatch, tmp_path):
    service, args = make_service(monkeypatch, tmp_path)
    sequence = []

    async def inventory():
        sequence.append("inventory")
        ongoing = sequence == ["inventory"]
        return ok("queue", {"complete": True, "isStale": False, "projectPath": str(tmp_path),
                            "items": [{"type": "Task", "id": "active"}] if ongoing else []})

    service.queue_inventory = inventory
    service.server.connection.try_reserve_maintenance = lambda *_: sequence.append("reserve") or True
    result = asyncio.run(service.service_restart(**args, restart_mode="soft"))
    assert result.ok
    assert sequence == ["inventory", "inventory", "reserve", "inventory"]
    sent = service.dispatcher.call_maintenance_control.await_args.args[1]
    assert sent["restartMode"] == "soft" and sent["reservationGeneration"] == "generation"


def test_soft_timeout_never_dispatches_or_replays_and_old_bridge_refuses(monkeypatch, tmp_path):
    service, args = make_service(monkeypatch, tmp_path)
    monkeypatch.setattr(status_service.CONFIG, "service_operation_timeout_seconds", 0.03)
    service.queue_inventory = AsyncMock(
        return_value=ok("busy", {"complete": True, "isStale": False, "projectPath": str(tmp_path),
                                 "items": [{"type": "Task", "id": "still-running"}]}))
    result = asyncio.run(service.service_restart(**args, restart_mode="soft"))
    assert result.error.code == "SOFT_RESTART_TIMEOUT"
    assert result.error.detail["sideEffectsMayHaveOccurred"] is False
    replay = asyncio.run(service.service_restart(**args, restart_mode="soft"))
    assert replay.error.code == "SOFT_RESTART_NOT_REPLAYED"
    service.dispatcher.call_maintenance_control.assert_not_awaited()

    old, old_args = make_service(monkeypatch, tmp_path, supports_soft=False)
    rejected = asyncio.run(old.service_restart(**old_args, restart_mode="soft"))
    assert rejected.error.code == "SOFT_RESTART_UNSUPPORTED"
    old.dispatcher.call_maintenance_control.assert_not_awaited()
