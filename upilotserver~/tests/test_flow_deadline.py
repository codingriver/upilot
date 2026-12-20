import asyncio
from types import SimpleNamespace
from unittest.mock import AsyncMock

from upilot_mcp.flow_deadline import FlowDeadlineObservation
from upilot_mcp.domain.test_service import TestDomainService
from upilot_mcp.responses import ok


def facts(remaining=1000, **kwargs):
    return dict(active=True, remainingMs=remaining, deadlineUtcMs=123456, operationId="op", batchId="batch", runId="run", phase="Batch", **kwargs)


RESET = dict(serviceLifecycleId="life", generation="0")


def test_original_deadline_not_renewed_by_heartbeat_reconnect_or_missing_snapshot():
    now = [100.0]
    observer = FlowDeadlineObservation(lambda: now[0])
    observer.update(facts(), RESET)
    now[0] += 0.7
    observer.update(facts(9000), RESET)
    observer.update(None, RESET)
    now[0] += 0.3
    result = observer.result()
    assert result["terminal"] and result["status"] == "TimedOut"
    assert result["executionTermination"] == "Unverified"
    assert result["businessOutcome"] == "Unknown"
    assert observer.result(batch_id="another") is None
    assert observer.result(run_id="another") is None
    assert observer.result(operation_id="another") is None
    observer.update(facts(9000), RESET)
    assert observer.result()["terminal"]


def test_complete_or_new_reset_boundary_retires_old_observation():
    observer = FlowDeadlineObservation(lambda: 0)
    observer.update(facts(0), RESET)
    assert observer.result()
    observer.update(facts(1000), {**RESET, "generation": "1"})
    assert observer.result() is None
    observer.update(dict(active=False), {**RESET, "generation": "1"})
    assert observer.facts is None


def test_invalid_or_unknown_data_never_creates_success():
    observer = FlowDeadlineObservation(lambda: 0)
    for item in (None, {}, dict(active=True), {**facts(), "remainingMs": -1}, {**facts(), "remainingMs": True}):
        observer.update(item, RESET)
        assert observer.facts is None
    observer.update(facts(), {})
    assert observer.facts is None


def test_independent_timer_expires_without_unity_tick_heartbeat_or_query():
    async def run():
        observer = FlowDeadlineObservation()
        reached = asyncio.Event()
        observer.changed = reached.set
        observer.update(facts(20), RESET)
        await asyncio.wait_for(reached.wait(), 1)
        assert observer.expired
        observer.close()
    asyncio.run(run())


def test_pending_status_read_ends_at_flow_deadline_even_when_dispatcher_ignores_cancel():
    async def run():
        observer = FlowDeadlineObservation()
        observer.update(facts(30), RESET)
        entered, release, exited = asyncio.Event(), asyncio.Event(), asyncio.Event()
        calls = 0
        async def read():
            nonlocal calls
            calls += 1
            entered.set()
            try:
                await release.wait()
            except asyncio.CancelledError:
                await release.wait()
            finally:
                exited.set()
            return ok("late", {"status": "Succeeded"})
        task = asyncio.create_task(observer.observe_call(read, "batch", "run"))
        await entered.wait()
        assert not task.done() and not release.is_set()
        try:
            expired, reply = await asyncio.wait_for(task, 1)
            assert expired["status"] == "TimedOut" and reply is None
            assert not exited.is_set() and calls == 1
            release.set()
            await asyncio.wait_for(exited.wait(), 1)
            assert observer.result()["status"] == "TimedOut"
        finally:
            release.set()
            observer.close()
    asyncio.run(run())


def test_status_returns_expiration_without_dispatching_to_hung_editor():
    svc = TestDomainService()
    observer = FlowDeadlineObservation(lambda: 0)
    observer.update(facts(0), RESET)
    svc.server = SimpleNamespace(state=SimpleNamespace(flow_deadline=observer))
    svc.dispatcher = SimpleNamespace(call=AsyncMock())
    response = asyncio.run(svc.flow_status("batch", "run"))
    assert response.ok and response.data["terminal"]
    assert response.data["cleanupOutcome"] == "Unverified"
    svc.dispatcher.call.assert_not_awaited()


def test_normal_status_and_unrelated_named_read_preserve_reply():
    async def run():
        observer = FlowDeadlineObservation()
        observer.update(facts(), RESET)
        reply = ok("reply", {"terminal": True, "status": "Succeeded"})
        for name in ("batch", "unrelated"):
            expired, actual = await observer.observe_call(AsyncMock(return_value=reply), name)
            assert expired is None and actual is reply
        observer.close()
    asyncio.run(run())


def test_stopping_server_cancels_deadline_timer():
    async def run():
        observer = FlowDeadlineObservation()
        observer.update(facts(100), RESET)
        handle = observer._timer
        observer.close()
        assert handle.cancelled()
    asyncio.run(run())


def test_reload_recovery_cannot_replace_known_original_task_deadline():
    now = [0.0]
    observer = FlowDeadlineObservation(lambda: now[0])
    observer.update(facts(100), RESET)
    now[0] = 0.05
    observer.update({**facts(60000), "operationId": "", "runId": "", "batchId": "", "phase": "Recovery"}, RESET)
    now[0] = 0.1
    assert observer.result(operation_id="op")["terminal"]


def test_operation_observes_original_flow_expiry_without_claiming_business_completion():
    from upilot_mcp.domain.task_service import TaskDomainService
    svc = TaskDomainService()
    observer = FlowDeadlineObservation(lambda: 0)
    observer.update(facts(0), RESET)
    svc.server = SimpleNamespace(state=SimpleNamespace(flow_deadline=observer))
    svc._operations = {"op": {"operationId": "op", "status": "Running", "startedAt": 1, "endedAt": 0}}
    svc._operation_project_matches = lambda state: True
    svc._save_operation = lambda state: True
    svc.dispatcher = SimpleNamespace(call=AsyncMock())
    response = asyncio.run(svc.operation_status("op"))
    assert response.ok and response.data["terminal"]
    assert response.data["outcome"] == "TimedOut"
    assert response.data["businessTerminal"] is False
    assert response.data["executionTermination"] == "Unverified"
    assert response.data["cleanupOutcome"] == "Unverified"
    svc.dispatcher.call.assert_not_awaited()
