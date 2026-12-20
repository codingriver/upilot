import asyncio
import copy
from types import SimpleNamespace
from unittest.mock import AsyncMock

from upilot_mcp import mcp_stdio_server  # noqa: F401 -- register public tools
from upilot_mcp.domain import test_service
from upilot_mcp.domain.test_service import TestDomainService
from upilot_mcp.responses import ok
from upilot_mcp.tool_registry import REGISTRY, dispatch_public_tool


def target():
    return dict(projectPath="D:/project", serviceLifecycleId="life", generation="0",
                batchId="batch", suiteRunId="suite", pendingIntentIds=["original-intent"])


def service(monkeypatch):
    monkeypatch.setattr(test_service, "refresh_config_if_changed", lambda: None)
    monkeypatch.setattr(test_service.CONFIG, "write_access_approved", True)
    svc = TestDomainService()
    svc.dispatcher = SimpleNamespace(call=AsyncMock(return_value=ok("reply", {"ok": True})))
    return svc


def test_status_is_one_original_owner_read_and_preserves_unknown_and_dynamic_counts(monkeypatch):
    svc = service(monkeypatch)
    data = {"initialized": False, "error": "recovery failed", "stepProgress": {"totalKnown": False, "generated": 13},
            "responsibility": {"executionBlocked": True, "isolatedWorkPending": 2}}
    reply = ok("reply", data)
    svc.dispatcher.call.return_value = reply
    assert asyncio.run(svc.flow_status("batch", "run", "full")) is reply
    call = svc.dispatcher.call.await_args
    assert call.args[1:] == ("automation.flow.status", {"batchId": "batch", "runId": "run", "detailLevel": "full"})
    assert not svc.__dict__.get("_operations")
    for args in ((None, "", "summary"), ("", "", "invalid")):
        assert not asyncio.run(svc.flow_status(*args)).ok
    assert svc.dispatcher.call.await_count == 1


def test_reset_requires_exact_observed_shape_and_write_access_without_dispatch(monkeypatch):
    svc = service(monkeypatch)
    for expected in (None, {}, {**target(), "generation": ""}, {**target(), "extra": 1},
                     {**target(), "pendingIntentIds": None}, {**target(), "pendingIntentIds": [None]}):
        assert not asyncio.run(svc.flow_reset(expected, "manual reset")).ok
    assert not asyncio.run(svc.flow_reset(target(), " ")).ok
    monkeypatch.setattr(test_service.CONFIG, "write_access_approved", False)
    assert asyncio.run(svc.flow_reset(target(), "manual reset")).error.code == "WRITE_ACCESS_NOT_APPROVED"
    svc.dispatcher.call.assert_not_awaited()


def test_reset_dispatches_once_and_does_not_infer_release_or_restart(monkeypatch):
    svc = service(monkeypatch)
    expected = target()
    original = copy.deepcopy(expected)
    reply = ok("reset", {"executionRevoked": True, "businessCleanup": "Skipped", "executorInitialized": False,
                         "technicalReleaseErrors": [{"stage": "release"}]})
    svc.dispatcher.call.return_value = reply
    assert asyncio.run(svc.flow_reset(expected, "requested stop")) is reply
    assert expected == original
    assert svc.dispatcher.call.await_count == 1
    assert svc.dispatcher.call.await_args.args[1:] == ("automation.flow.reset", {"expected": original, "reason": "requested stop"})


def test_unknown_reset_response_is_not_replayed(monkeypatch):
    svc = service(monkeypatch)
    svc.dispatcher.call.side_effect = TimeoutError("unknown outcome")
    try:
        asyncio.run(svc.flow_reset(target(), "requested stop"))
        assert False
    except TimeoutError:
        pass
    assert svc.dispatcher.call.await_count == 1


def test_public_proxy_uses_the_same_handlers_and_declares_permissions(monkeypatch):
    from upilot_mcp import tool_registry
    svc = service(monkeypatch)
    monkeypatch.setattr(tool_registry, "refresh_config_if_changed", lambda: None)
    query = REGISTRY.resolve("unity_flow_status")
    reset = REGISTRY.resolve("unity_flow_reset")
    assert query.idempotent and not query.destructive and not query.requires_write_access
    assert reset.destructive and not reset.idempotent and reset.requires_write_access
    result = asyncio.run(dispatch_public_tool(svc, "unity_flow_status", {"batchId": "batch", "detailLevel": "full"}))
    assert result.ok
    assert svc.dispatcher.call.await_args.args[2]["batchId"] == "batch"
    assert asyncio.run(dispatch_public_tool(svc, "unity_flow_reset", {"expected": target(), "reason": "manual"})).ok
