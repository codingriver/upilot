from __future__ import annotations

import asyncio
from copy import deepcopy

import pytest
from pathlib import Path
from types import SimpleNamespace

from upilot_mcp.console_evidence import begin_console_evidence, finish_console_evidence
from upilot_mcp.domain.compile_service import CompileDomainService
from upilot_mcp.domain.status_service import StatusDomainService
from upilot_mcp.domain.test_service import TestDomainService
from upilot_mcp.responses import fail, ok
from upilot_mcp.state_store import StateStore


class _ExecutionState:
    def __init__(self) -> None:
        self.session = "session-a"

    def execution_state(self):
        return {
            "sessionId": self.session,
            "producerEpoch": "epoch-a",
            "snapshotId": f"{self.session}:1",
            "observedAt": 10,
        }


def test_capture_boundaries_are_reused_without_stop_authority() -> None:
    class Dispatcher:
        def __init__(self) -> None:
            self.calls = []

        async def call(self, _request_id, name, payload, timeout_ms=None):
            self.calls.append((name, payload, timeout_ms))
            if name == "console.capture.list":
                return ok("list", {"sessions": [{"sessionId": "capture-a", "active": True, "nextSequence": 7}]})
            if name == "console.capture.status":
                return ok("status", {"sessionId": "capture-a", "active": True, "nextSequence": 11, "droppedCount": 0})
            raise AssertionError(name)

    async def scenario() -> None:
        dispatcher = Dispatcher()
        state = _ExecutionState()
        evidence = await begin_console_evidence(dispatcher, state)
        completed = await finish_console_evidence(dispatcher, state, evidence)
        assert completed["source"] == "persistentCapture"
        assert completed["startSequence"] == 7 and completed["endSequence"] == 11
        assert completed["coverage"] == "complete"
        state.session = "session-b"
        changed = await finish_console_evidence(dispatcher, state, evidence)
        assert changed["coverage"] == "partial" and changed["gapReason"] == "bridge_session_boundary"
        assert all(name != "console.capture.stop" for name, _, _ in dispatcher.calls)

    asyncio.run(scenario())
