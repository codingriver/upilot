import asyncio
import copy
from types import SimpleNamespace
from unittest.mock import AsyncMock

from upilot_mcp.domain import task_service
from upilot_mcp.domain.task_service import TaskDomainService
from upilot_mcp.responses import ok


def service(monkeypatch):
    saved = []
    svc = TaskDomainService()
    svc.server = SimpleNamespace(state=SimpleNamespace(
        lifecycle_id="life", execution_state=lambda: {},
        save_operation=lambda state: saved.append(copy.deepcopy(state))))
    svc.dispatcher = SimpleNamespace(call=AsyncMock(return_value=ok("release", {"ok": True})))
    svc._operations = {}
    monkeypatch.setattr(task_service, "observe", lambda *args: None)
    return svc, saved


def test_acceptance_deadline_releases_request_without_claiming_cleanup(monkeypatch):
    async def run():
        svc, saved = service(monkeypatch)
        monkeypatch.setattr(task_service, "now_ms", lambda: 16001)
        receipt = {"operationId": "op", "suiteRunId": "suite", "commitId": "commit", "status": "Unverified"}
        state = {"operationId": "op", "lifecycleId": "life", "status": "RecoveryRequired",
                 "phase": "AcceptanceUnverified", "startedAt": 1, "timeoutSec": 10,
                 "jobSpec": {"flowPlan": {}, "cleanup": {"timeoutSec": 5}},
                 "startEstablished": True, "recoveryIdentityEstablished": True,
                 "startData": {"runId": "suite", "operationId": "op", "startReceipt": receipt},
                 "resolvedStatusCall": {"kind": "native", "route": "automation.flow.state",
                                        "payload": {"runId": "suite", "operationId": "op"}},
                 "lastStatusData": {"startReceipt": receipt, "cleanupPending": True},
                 "cleanupPending": True, "businessCleanupPending": True,
                 "flowIntentId": "intent", "flowGeneration": "0"}
        original_evidence = copy.deepcopy(state["lastStatusData"])
        svc._operations["op"] = state
        await svc._observe_operation(state)
        await asyncio.sleep(0)
        assert state["terminal"] and state["endedAt"] == 16001
        assert state["phase"] == "AcceptanceObservationExpired" and state["outcome"] == "Unknown"
        assert state["cleanupPending"] and state["businessCleanupPending"] and not state["cleanupSucceeded"]
        assert state["lastStatusData"] == original_evidence
        assert svc.dispatcher.call.await_count == 1
        call = svc.dispatcher.call.await_args
        assert call.args[1:] == ("automation.flow.intent_end", {"operationId": "intent", "flowGeneration": "0"})
        assert saved[-1]["terminal"]
        assert svc._save_operation(state)
        await asyncio.sleep(0)
        assert svc.dispatcher.call.await_count == 1, "Repeated terminal observation must not replay release"
    asyncio.run(run())


def test_cleanup_keeps_request_until_its_deadline_then_releases_it(monkeypatch):
    async def run():
        svc, saved = service(monkeypatch)
        now = [50]
        monkeypatch.setattr(task_service, "now_ms", lambda: now[0])
        state = {"operationId": "op", "jobSpec": {"flowPlan": {}}, "businessTerminal": True,
                 "businessResult": {"status": "Failed", "phase": "Normal"},
                 "businessCleanupPending": True, "cleanupDeadlineAt": 100,
                 "flowIntentId": "intent", "flowGeneration": "0"}
        svc._operations["op"] = state
        await svc._operation_stop_console_capture(state, observe_business=False)
        assert svc._save_operation(state)
        await asyncio.sleep(0)
        assert state["status"] == "CleaningUp" and state["endedAt"] == 0 and state["cleanupPending"]
        svc.dispatcher.call.assert_not_awaited()
        now[0] = 101
        await svc._operation_stop_console_capture(state, observe_business=False)
        assert svc._save_operation(state)
        await asyncio.sleep(0)
        assert state["phase"] == "CleanupTimeout" and state["endedAt"] == 101
        assert state["businessCleanupPending"] and not state["cleanupSucceeded"]
        assert state["unresolvedResources"] == ["businessCleanup"]
        assert svc.dispatcher.call.await_count == 1
    asyncio.run(run())


def test_business_terminal_alone_does_not_release_request(monkeypatch):
    async def run():
        svc, saved = service(monkeypatch)
        state = {"operationId": "op", "jobSpec": {"flowPlan": {}}, "status": "Failed",
                 "terminal": True, "endedAt": 0, "flowIntentId": "intent", "flowGeneration": "0"}
        assert svc._save_operation(state)
        await asyncio.sleep(0)
        svc.dispatcher.call.assert_not_awaited()
        state["endedAt"] = 100
        assert svc._save_operation(state)
        await asyncio.sleep(0)
        assert svc.dispatcher.call.await_count == 1
    asyncio.run(run())
