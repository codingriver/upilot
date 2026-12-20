"""Internal context shared by the existing test and task services."""
import asyncio
from contextvars import ContextVar

from .protocol import now_ms


class TestJobCancelledBeforeStart(Exception):
    pass


TEST_JOB_CONTEXT = ContextVar("upilot_test_job", default=None)
TEST_RUN_REPORT_CONTEXT = ContextVar("upilot_test_run_report", default=None)


def checkpoint(phase: str = "", **fields) -> None:
    context = TEST_JOB_CONTEXT.get()
    if context is not None:
        state, persist = context
        if state.get("terminal") or state.get("endedAt"):
            raise asyncio.CancelledError("The test task has already ended; late work is discarded.")
        if phase != "finalized" and state.get("cancelRequested") and not state.get("startIntentSent") and not state.get("runGuid"):
            raise TestJobCancelledBeforeStart("Cancelled before test start.")
    if fields.get("startSendState") == "sent_unknown":
        report = TEST_RUN_REPORT_CONTEXT.get()
        if report is not None:
            report["runnerStartAttempted"] = True
    if context is None:
        return
    state.update(fields)
    if phase:
        state["phase"] = phase
    state["updatedAt"] = now_ms()
    persist(state)
