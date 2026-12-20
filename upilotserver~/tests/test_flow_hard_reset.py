import asyncio
import copy
from types import SimpleNamespace
from unittest.mock import AsyncMock

from upilot_mcp.domain import task_service
from upilot_mcp.domain.task_service import TaskDomainService
from upilot_mcp.responses import ok
from test_operation_flow_plan import request


def service(monkeypatch):
    execution = {"authoritative": True, "isStale": False,
                 "flowReset": {"serviceLifecycleId": "life", "generation": "0"}}
    saved = []
    svc = TaskDomainService()
    svc.server = SimpleNamespace(state=SimpleNamespace(execution_state=lambda: copy.deepcopy(execution),
                                save_operation=lambda state: saved.append(copy.deepcopy(state))))
    svc._operations = {}
    monkeypatch.setattr(task_service, "observe", lambda *args: None)
    return svc, execution, saved


def test_reset_ends_only_current_flow_operations_and_never_revives_late_results(monkeypatch):
    async def run():
        svc, execution, saved = service(monkeypatch)
        active = {"operationId": "active", "jobSpec": {"flowPlan": {}}, "status": "Running",
                  "flowGeneration": "0", "flowServiceLifetime": "life"}
        terminal_pending = {"operationId": "pending", "jobSpec": {"flowPlan": {}}, "status": "Failed",
                            "terminal": True, "cleanupPending": True}
        historical = {"operationId": "history", "jobSpec": {"flowPlan": {}}, "status": "Succeeded", "terminal": True}
        other = {"operationId": "other", "jobSpec": {"nativeTest": {}}, "status": "Running"}
        svc._operations = {state["operationId"]: state for state in (active, terminal_pending, historical, other)}
        entered = asyncio.Event()
        release = asyncio.Event()
        async def observe_late():
            entered.set()
            await release.wait()
        handle = asyncio.create_task(observe_late())
        svc._operation_observers = {"active": handle}
        try:
            await entered.wait()
            assert not handle.done()
            execution["flowReset"]["generation"] = "reset-1"
            svc._observe_flow_reset(execution)
            try:
                await handle
                assert False, "Original observer must be canceled"
            except asyncio.CancelledError:
                pass
            assert active["status"] == terminal_pending["status"] == "Aborted"
            assert not active["cleanupSucceeded"] and not active["cleanupPending"]
            assert historical["status"] == "Succeeded" and other["status"] == "Running"
            svc._merge_operation_status(active, {"status": "Running", "terminal": False})
            active.update(status="Running", terminal=False, endedAt=0)  # late direct status-path assignment
            assert svc._save_operation(active)
            svc._resume_operation_observer(active)
            assert active["status"] == "Aborted" and active["terminal"]
            assert handle.cancelled()
        finally:
            release.set()
            if not handle.done(): handle.cancel()
            await asyncio.gather(handle, return_exceptions=True)
    asyncio.run(run())


def test_unknown_or_stale_boundary_is_not_a_reset(monkeypatch):
    svc, execution, saved = service(monkeypatch)
    state = {"jobSpec": {"flowPlan": {}}, "status": "Running", "flowGeneration": "0"}
    execution["flowReset"]["generation"] = "later"
    execution["isStale"] = True
    assert not svc._apply_flow_hard_reset(state)
    execution["isStale"] = False
    execution["authoritative"] = False
    assert not svc._apply_flow_hard_reset(state)
    assert state["status"] == "Running" and not saved


def test_reset_during_real_start_validation_does_not_dispatch_admission_or_start(monkeypatch):
    async def run():
        svc, execution, saved = service(monkeypatch)
        entered, release = asyncio.Event(), asyncio.Event()
        async def validate(*args, **kwargs):
            entered.set()
            await release.wait()
            return ok("validation", {"normalizedJobSpec": request(), "executionSupported": True})
        svc.operation_validate = validate
        svc.dispatcher = SimpleNamespace(call=AsyncMock())
        task = asyncio.create_task(svc._operation_start_registered(request(), "request", "0", "life", "intent"))
        try:
            await entered.wait()
            assert not task.done()
            execution["flowReset"]["generation"] = "later"
            release.set()
            result = await task
            assert not result.ok and result.error.code == "FLOW_HARD_RESET"
            svc.dispatcher.call.assert_not_awaited()
            assert not svc._operations and not saved
        finally:
            release.set()
            await asyncio.gather(task, return_exceptions=True)
    asyncio.run(run())


def test_snapshot_reset_cancels_suspended_public_start_without_waiting_for_validation(monkeypatch):
    async def run():
        svc, execution, saved = service(monkeypatch)
        entered, release = asyncio.Event(), asyncio.Event()
        monkeypatch.setattr(task_service, "refresh_config_if_changed", lambda: None)
        monkeypatch.setattr(task_service.CONFIG, "write_access_approved", True)
        async def validate(*args, **kwargs):
            entered.set()
            await release.wait()
            return ok("validation", {})
        svc.operation_validate = validate
        svc.dispatcher = SimpleNamespace(call=AsyncMock(return_value=ok("intent", {"ok": True})))
        task = asyncio.create_task(TaskDomainService.operation_start.__wrapped__(svc, request()))
        try:
            await entered.wait()
            assert not task.done() and not release.is_set()
            execution["flowReset"]["generation"] = "later"
            svc._observe_flow_reset(execution)
            result = await asyncio.wait_for(task, 2)
            assert not release.is_set(), "Hard reset must not wait for the suspended validation"
            assert not result.ok and result.error.code == "FLOW_HARD_RESET"
            assert not svc._operations and not svc._flow_start_requests
            assert [call.args[1] for call in svc.dispatcher.call.await_args_list] == ["automation.flow.intent_begin"]
        finally:
            release.set()
            await asyncio.gather(task, return_exceptions=True)
    asyncio.run(run())
