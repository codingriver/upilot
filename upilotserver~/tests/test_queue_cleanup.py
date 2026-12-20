import asyncio
import copy
import hashlib
import json
import logging
from pathlib import Path
from types import SimpleNamespace

import pytest

from upilot_mcp.domain.queue_service import QueueDomainService, authorization
from upilot_mcp.domain.test_service import TestDomainService
from upilot_mcp.protocol import now_ms
from upilot_mcp.queue_audit import outcome
from upilot_mcp.queue_audit import notice, safe_text
from upilot_mcp.responses import ok, fail
from upilot_mcp.state_store import StateStore
from test_editor_execution_state_v2 import _snapshot


class Service(QueueDomainService):
    def __init__(self, root):
        store = StateStore()
        store.configure_project(str(root))
        snapshot = _snapshot(1, observed_at=now_ms())
        snapshot["lastMainThreadPumpAt"] = now_ms() + 100000
        store.update_editor_execution_state(snapshot)
        self.server = SimpleNamespace(
            state=store, session_manager=SimpleNamespace(active=SimpleNamespace(
                project_path=str(root), identity_verified=True, process_id=123,
                process_created_at=1, process_role="main", session_id="fixture-session")),
            is_ready=lambda: True, _pending={}, _suspended={})
        self._async_tasks, self._operations = {}, {}
        self.calls = []
        self.dispatcher = SimpleNamespace(call=self.dispatch)

    async def dispatch(self, *args, **kwargs):
        if len(args) > 1 and args[1] == "test.status":
            return ok("test", {"status": "idle"})
        return ok("log", {})

    async def console_capture_list(self, **kwargs):
        return ok("captures", {"sessions": [], "activeCount": 0})

    async def task_cancel(self, target):
        self.calls.append(target)
        return ok("cancel", {"cancelAccepted": True, "terminal": False, "cleanupPending": True})

    def task(self, identity="t"):
        value = dict(taskId=identity, lifecycleId=self.server.state.lifecycle_id, projectPath=self.server.state.project_path, trackedTest=True, durable=False,
                     status="running", terminal=False, runGuid="run-" + identity)
        self.server.state.save_test_job(value)
        return value

    def batch(self):
        store = self.server.state
        batch = store.register_write_batch(["missing.cs"], created_at=now_ms() - 5000,
                                          files_sha256="hash", compile_when_edit_mode=True)
        store.mark_write_batch(batch["writeBatchId"], "recovery_required", error="Original unknown")
        return batch["writeBatchId"]


def test_queue_authorization_defaults_and_explicit_values(tmp_path, user_settings_file, monkeypatch):
    from upilot_mcp import config
    for name in ("CONFIG", "_CONFIG_STATUS_SNAPSHOT", "_CONFIG_RAW_CACHE", "_CONFIG_RAW_CACHE_KEY",
            "_CONFIG_LAST_DISK_HASH", "_CONFIG_LAST_LOADED_AT", "_CONFIG_LOAD_ERROR"):
        monkeypatch.setattr(config, name, copy.deepcopy(getattr(config, name)))
    monkeypatch.setattr(config, "_project_config_path", lambda: tmp_path / ".upilot" / "config.json")
    config.refresh_config_if_changed(force=True)
    assert not user_settings_file.exists()
    assert authorization(tmp_path) == (True, "")
    for value in (False, True):
        user_settings_file.write_text(json.dumps({"aiQueueCleanupAllowed": value}), encoding="utf-8")
        config.refresh_config_if_changed(force=True)
        assert authorization(tmp_path) == (value, "" if value else "QUEUE_CLEANUP_NOT_APPROVED")
    user_settings_file.write_text("{}", encoding="utf-8")
    config.refresh_config_if_changed(force=True)
    assert authorization(tmp_path) == (True, "")


def test_failed_soft_stop_preserves_original_error_without_restarting(tmp_path):
    async def run():
        service = Service(tmp_path)
        service.task("original")
        restart_calls = []

        async def failed_cancel(target):
            return fail("original", "TASK_CANCELLATION_UNSUPPORTED", "No cooperative stop.")

        async def restart(**kwargs):
            restart_calls.append(kwargs)
            return ok("restart", {})

        service.task_cancel = failed_cancel
        service.service_restart = restart
        target = dict(target_type="Task", target_id="original", action="cancel", reason="fixture only")
        preview = await service.queue_cleanup(**target)
        assert preview.ok, preview
        result = await service.queue_cleanup(**target, dry_run=False,
            expected_project_path=str(tmp_path), confirm_token=preview.data["confirmToken"])
        assert not result.ok
        assert result.error.code == "TASK_CANCELLATION_UNSUPPORTED"
        assert not restart_calls

    asyncio.run(run())
