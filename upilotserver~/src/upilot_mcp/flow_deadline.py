"""Read-only supervision of deadlines published by the sole Unity Flow owner.

No callbacks, reset, cancellation, resource release or new execution authority.
An expired observation is NOT evidence that blocked Unity/native work has exited.
"""
from __future__ import annotations

import asyncio
from copy import deepcopy
import logging
import time

logger = logging.getLogger(__name__)


class FlowDeadlineObservation:
    def __init__(self, clock=time.monotonic):
        self.clock = clock
        self.facts = None
        self.identity = None
        self.expires_at = 0.0
        self.expired = False
        self._timer = None
        self.changed = None

    def close(self):
        if self._timer is not None:
            self._timer.cancel()
            self._timer = None

    def update(self, facts, reset):
        if not isinstance(facts, dict) or not isinstance(reset, dict):
            return  # Missing facts are unknown; disconnect/reload never clears an original deadline.
        boundary = (reset.get("serviceLifecycleId"), reset.get("generation"))
        if not all(isinstance(value, str) and value for value in boundary):
            return
        if facts.get("active") is not True:
            self.close()
            self.facts = None
            self.identity = None
            self.expired = False
            return
        if type(facts.get("remainingMs")) is not int or facts["remainingMs"] < 0:
            return
        if type(facts.get("deadlineUtcMs")) is not int or facts["deadlineUtcMs"] <= 0:
            return
        identity = (*boundary, str(facts.get("operationId") or ""),
                    str(facts.get("batchId") or facts.get("runId") or facts.get("phase") or ""))
        expires = self.clock() + facts["remainingMs"] / 1000.0
        # Recovery has not reconstructed the original operation yet. It cannot replace
        # a known task's fixed deadline with a fresh recovery budget in the same lifetime.
        if self.identity is not None and self.identity[:2] == boundary and self.identity[2] and not identity[2]:
            self.expires_at = min(self.expires_at, expires)
            self.observe()
            return
        if self.identity == identity:
            # Reconnect, heartbeat, phase updates and a wall-clock jump cannot renew a task.
            self.expires_at = min(self.expires_at, expires)
        else:
            self.expires_at, self.expired = expires, False
        self.identity, self.facts = identity, deepcopy(facts)
        self.close()
        self.observe()
        if not self.expired:
            try:
                self._timer = asyncio.get_running_loop().call_later(max(0, self.expires_at - self.clock()), self._on_timer)
            except RuntimeError:
                pass  # Pure tests may advance a fake clock without an event loop.

    def _on_timer(self):
        self._timer = None
        # Windows event-loop timers can wake before the monotonic deadline.
        remaining = self.expires_at - self.clock()
        if self.facts is not None and not self.expired and remaining > 0:
            self._timer = asyncio.get_running_loop().call_later(max(0.001, remaining), self._on_timer)
        else:
            self.observe()

    def observe(self):
        if self.facts is None or self.expired or self.clock() < self.expires_at:
            return
        self.expired = True
        self.close()
        logger.error("Flow original hard deadline expired: operation=%s batch=%s run=%s phase=%s; physical termination unverified",
                     self.facts.get("operationId"), self.facts.get("batchId"), self.facts.get("runId"), self.facts.get("phase"))
        if self.changed is not None:
            self.changed()

    def result(self, batch_id="", run_id="", operation_id=""):
        self.observe()
        facts = self.facts
        if not self.expired or facts is None:
            return None
        if (batch_id and batch_id != facts.get("batchId") or run_id and run_id != facts.get("runId")
                or operation_id and operation_id != facts.get("operationId")):
            return None
        item = {"present": True, "active": False, "terminal": True, "status": "TimedOut",
                "phase": "HardDeadlineExpired", "errorCode": "FLOW_EXTERNAL_DEADLINE_EXPIRED",
                "businessOutcome": "Unknown", "cleanupOutcome": "Unverified", "evidenceOutcome": "Unverified",
                "reportOutcome": "Unverified", "operationId": facts.get("operationId", ""),
                "deadlineUtcMs": facts["deadlineUtcMs"]}
        return {"ok": True, "contract": "upilot.flow.status/1", "source": "server.flow.deadline_observation",
                "busy": False, "terminal": True, "status": "TimedOut", "requestPending": False,
                "executionTermination": "Unverified", "businessOutcome": "Unknown",
                "cleanupOutcome": "Unverified", "reportOutcome": "Unverified", "evidenceOutcome": "Unverified",
                "deadline": deepcopy(facts), "operationId": facts.get("operationId", ""),
                "runId": facts.get("runId", ""), "error": "FLOW_EXTERNAL_DEADLINE_EXPIRED",
                "batch": {**item, "id": facts["batchId"]} if facts.get("batchId") else {"present": False},
                "suite": {**item, "id": facts["runId"], "suiteRunId": facts["runId"]} if facts.get("runId") else {"present": False},
                "responsibility": {"executionBlocked": True},
                "nextAction": "Inspect the original Unity owner and Hang diagnostics; do not replay Start. Physical execution and resource release remain unverified."}

    async def observe_call(self, call, batch_id="", run_id=""):
        """Bound one read by its published task deadline, even if the main thread cannot answer."""
        immediate = self.result(batch_id, run_id)
        if immediate is not None:
            return immediate, None
        # An unrelated named history read must not inherit the active task's deadline.
        matching = self.facts is not None and (not batch_id or batch_id == self.facts.get("batchId")) and (not run_id or run_id == self.facts.get("runId"))
        if not matching:
            return None, await call()
        original_identity = self.identity
        work = asyncio.create_task(call())
        work.add_done_callback(lambda done: done.exception() if not done.cancelled() else None)
        try:
            original_deadline = self.expires_at
            done = set()
            while not work.done() and self.clock() < original_deadline:
                done, _ = await asyncio.wait({work}, timeout=max(0.001, original_deadline - self.clock()))
                if done:
                    break
            result = self.result(batch_id, run_id) if original_identity == self.identity else None
            if result is not None:
                if not work.done():
                    work.cancel()  # Read-only request; never join a cancellation-resistant dispatcher.
                return result, None
            if work in done:
                return None, work.result()
            # A reset/new owner changed the target while the read was pending. Keep its original read budget.
            work.cancel()
            raise TimeoutError("Original Flow status observation deadline expired")
        except BaseException:
            if not work.done():
                work.cancel()
            raise
