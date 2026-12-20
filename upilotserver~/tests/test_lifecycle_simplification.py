"""Lifecycle contract regressions. Fixtures only: never restart an actual service."""
import asyncio
from copy import deepcopy
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest
from upilot_mcp.domain.task_service import TaskDomainService
from upilot_mcp.domain.test_service import TestDomainService
from upilot_mcp.domain import queue_service
from upilot_mcp.queue_audit import audited, observe, outcome
from upilot_mcp.responses import ok, fail
from upilot_mcp.state_store import StateStore


@pytest.mark.parametrize("kind", ["test", "operation"])
def test_terminal_once_and_new_service_cannot_revive_history(tmp_path, kind):
    store = StateStore()
    store.configure_project(str(tmp_path))
    key = "taskId" if kind == "test" else "operationId"
    save = store.save_test_job if kind == "test" else store.save_operation
    load = store.load_test_jobs if kind == "test" else store.load_operations
    state = {key: "original", "lifecycleId": store.lifecycle_id, "projectPath": str(tmp_path), "terminal": False, "status": "running"}
    save(state)
    state.update(terminal=True, endedAt=123, status="failed", error="original error")
    save(state)
    original = deepcopy(load()[0])
    state.update(terminal=False, endedAt=0, status="running")
    save(state)
    assert load() == [original]
    replacement = StateStore()
    replacement.configure_project(str(tmp_path))
    new_save = replacement.save_test_job if kind == "test" else replacement.save_operation
    new_load = replacement.load_test_jobs if kind == "test" else replacement.load_operations
    assert new_load() == []
    new_save(state)  # explicit old generation
    state.pop("lifecycleId")
    new_save(state)  # even a callback without generation cannot reuse an archived ID
    assert new_load() == []
    assert load() == [original]
