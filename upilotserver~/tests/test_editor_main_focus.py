import asyncio
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from upilot_mcp.domain.status_service import StatusDomainService
from upilot_mcp.responses import fail, ok


@pytest.fixture
def service(monkeypatch):
    monkeypatch.setattr("sys.platform", "win32")
    domain = StatusDomainService()
    domain._resolve_verified_unity_window = lambda: {"ok": True, "targetPid": 17, "hwnd": 70}
    domain._revalidate_window_target = lambda target: (True, "")
    domain.dispatcher = SimpleNamespace(call=AsyncMock())
    return domain


@pytest.mark.parametrize("before, after, pid, issued, native, expected", [
    (80, 70, 17, True, True, True),       # switched to exact main HWND
    (70, 70, 17, False, False, True),     # already there; no native activation
    (80, 70, 17, True, False, True),      # final readback wins over the first native BOOL
    (80, 81, 17, True, True, False),      # another Unity window is not the main window
    (80, 80, 18, True, False, False),     # refused; foreground still belongs to another app
])
def test_focus_uses_bridge_readback(service, before, after, pid, issued, native, expected):
    service.dispatcher.call.return_value = ok("bridge", {
        "beforeHwnd": before, "foregroundHwnd": after, "foregroundPid": pid,
        "requestIssued": issued, "setForegroundResult": native,
    })
    reply = asyncio.run(service.editor_focus())
    assert reply.ok is expected
    facts = reply.data if expected else reply.error.detail
    assert facts["foregroundVerified"] is expected and facts["requestIssued"] is issued
    service.dispatcher.call.assert_awaited_once()
    _, command, payload = service.dispatcher.call.await_args.args
    assert command == "editor.mainWindow.focus" and payload["hwnd"] == 70 and payload["targetPid"] == 17
    assert payload["deadlineUtcMs"] > 0


def test_refusal_does_not_replay(service):
    refusal = fail("bridge", "UNITY_DESKTOP_FOCUS_INPUT_HELD", "Input held")
    service.dispatcher.call.return_value = refusal
    assert asyncio.run(service.editor_focus()) is refusal
    service.dispatcher.call.assert_awaited_once()


def test_target_changed_does_not_dispatch(service):
    service._revalidate_window_target = lambda target: (False, "window_owner_changed")
    reply = asyncio.run(service.editor_focus())
    assert not reply.ok and reply.error.code == "WINDOW_IDENTITY_CHANGED"
    service.dispatcher.call.assert_not_awaited()


def test_focus_state_distinguishes_same_pid_floating_window(service):
    service._foreground_window = lambda: 81
    service._window_process_id = lambda hwnd: 17
    service._window_text = lambda hwnd: "floating"
    service._resolve_verified_unity_window = lambda: {"ok": True, "targetPid": 17, "hwnd": 70, "title": "Unity", "className": "UnityContainerWndClass"}
    service.server = SimpleNamespace(state=SimpleNamespace(execution_state=lambda: {}))
    service._queued_editor_diagnostics = lambda _: {}
    reply = asyncio.run(service.editor_focus_state())
    assert reply.ok and not reply.data["unityFocused"]
