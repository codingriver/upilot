"""Cancellation retry is allowed only after a proven pre-dispatch rejection."""
import asyncio
import copy

import pytest

from upilot_mcp.domain.task_service import TaskDomainService
from upilot_mcp.responses import fail, ok


def cancellation_service(monkeypatch, replies):
    service = TaskDomainService()
    state = {
        "operationId": "op-original", "status": "running", "phase": "Running",
        "startEstablished": True, "startData": {"runId": "run-original"},
        "startedAt": 1000, "timeoutSec": 600, "deadlineMono": 98765,
        "jobSpec": {"cancelCall": {"tool": "owned.cancel", "args": {}}},
        "timing": {}, "cleanupPending": False, "lastStatusData": {},
    }
    service._operations = {state["operationId"]: state}
    monkeypatch.setattr(service, "_operation_project_matches", lambda _: True)
    monkeypatch.setattr(service, "_apply_flow_hard_reset", lambda _: False)
    monkeypatch.setattr(service, "_end_invalid_official_pending_observation", lambda _: False)
    saved, calls = [], []

    def save(value):
        saved.append(copy.deepcopy(value))
        return True

    async def invoke(call, operation_id):
        calls.append((call, operation_id))
        reply = replies[len(calls) - 1]
        if isinstance(reply, Exception):
            raise reply
        if callable(reply):
            return await reply()
        return reply

    monkeypatch.setattr(service, "_save_operation", save)
    monkeypatch.setattr(service, "_operation_invoke", invoke)
    return service, state, calls, saved


def accepted():
    return ok("cancel-receipt", {"status": "running", "runId": "run-original"})


def test_not_sent_allows_only_a_later_explicit_cancel(monkeypatch):
    rejection = fail("first", "EDITOR_NOT_READY", "Not dispatched", {"outcome": "not_sent"})
    service, state, calls, saved = cancellation_service(monkeypatch, [rejection, accepted()])

    async def exercise():
        first = await service.operation_cancel("op-original")
        assert not first.ok and first.error.code == "OPERATION_CANCEL_FAILED"
        assert first.error.detail["cancelRequested"] is False
        assert first.error.detail["cancelAttemptCount"] == 1
        assert state["cancelIntentSent"] is False and state["cancelRequestedAt"] == 0
        assert state["status"] == "running" and state["phase"] == "Running"
        assert not state["cleanupPending"] and not state.get("terminal")
        assert state["cancelResult"]["error"]["detail"]["outcome"] == "not_sent"
        await asyncio.sleep(0)
        assert len(calls) == 1  # no automatic resend
        assert saved[-1]["cancelRequested"] is False
        second = await service.operation_cancel("op-original")
        assert second.ok and state["cancelAccepted"] and state["cancelAttemptCount"] == 2
        await service.operation_cancel("op-original")
        assert len(calls) == 2
        assert all(operation_id == "op-original" for _, operation_id in calls)
        assert state["startedAt"] == 1000 and state["timeoutSec"] == 600 and state["deadlineMono"] == 98765
        assert state["startData"] == {"runId": "run-original"}

    asyncio.run(exercise())


@pytest.mark.parametrize("reply", [
    fail("unknown", "TIMEOUT", "No receipt", {"outcome": "unknown"}),
    fail("sent", "TIMEOUT", "No receipt", {"outcome": "sent"}),
    fail("missing", "TIMEOUT", "No dispatch evidence"),
    RuntimeError("transport disconnected after sending"),
    accepted(),
])
def test_uncertain_or_accepted_cancel_is_never_redispatched(monkeypatch, reply):
    service, state, calls, _ = cancellation_service(monkeypatch, [reply])

    async def exercise():
        await service.operation_cancel("op-original")
        await service.operation_cancel("op-original")
        assert len(calls) == 1 and state["cancelIntentSent"] and state["cancelRequested"]
        assert state["cancelAttemptCount"] == 1
        assert state["startedAt"] == 1000 and state["deadlineMono"] == 98765

    asyncio.run(exercise())


def test_overlapping_explicit_cancels_share_the_existing_lock(monkeypatch):
    async def exercise():
        entered, release = asyncio.Event(), asyncio.Event()

        async def first_reply():
            entered.set()
            await release.wait()
            return fail("first", "BLOCKED", "Not dispatched", {"outcome": "not_sent"})

        service, state, calls, _ = cancellation_service(monkeypatch, [first_reply, accepted()])
        first = asyncio.create_task(service.operation_cancel("op-original"))
        await entered.wait()
        second = asyncio.create_task(service.operation_cancel("op-original"))
        await asyncio.sleep(0)
        assert len(calls) == 1 and not second.done()
        release.set()
        results = await asyncio.gather(first, second)
        assert not results[0].ok and results[1].ok
        assert len(calls) == 2 and state["cancelAttemptCount"] == 2

    asyncio.run(exercise())
