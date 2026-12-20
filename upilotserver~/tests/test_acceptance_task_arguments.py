from __future__ import annotations

import asyncio
import copy
from dataclasses import asdict
from pathlib import Path
from types import SimpleNamespace

import pytest

from upilot_mcp import mcp_stdio_server as runtime
from upilot_mcp.config import CONFIG
from upilot_mcp.domain.task_service import TaskDomainService
from upilot_mcp.domain.test_service import TestDomainService
from upilot_mcp.mcp_tools import test_tools
from upilot_mcp.responses import ok
from upilot_mcp.test_job_context import TEST_JOB_CONTEXT, checkpoint
from upilot_mcp.tool_registry import dispatch_public_tool


class _Store:
    def __init__(self, tmp_path):
        self.lifecycle_id = "test-lifetime"
        self._project_path = str(
            (Path(__file__).resolve().parents[2] / "Tests~" / "UPilotTest").resolve()
        )
        self.saved = []

    def save_test_job(self, state):
        self.saved.append(copy.deepcopy(state))


class _AcceptanceTaskService(TaskDomainService, TestDomainService):
    def __init__(self, tmp_path):
        self.server = SimpleNamespace(state=_Store(tmp_path))
        self._async_tasks = {}
        self._async_task_handles = {}


@pytest.fixture
def service(tmp_path, monkeypatch):
    facade = _AcceptanceTaskService(tmp_path)
    monkeypatch.setattr(CONFIG, "write_access_approved", True)
    monkeypatch.setattr("upilot_mcp.tool_registry.refresh_config_if_changed", lambda: None)
    monkeypatch.setattr("upilot_mcp.domain.task_service.refresh_config_if_changed", lambda: None)
    monkeypatch.setattr("upilot_mcp.domain.task_service.now_ms", lambda: 1_790_000_000_000)
    monkeypatch.setattr(test_tools, "_get_facade", lambda: facade)
    return facade


async def _call(service, route, arguments):
    if route == "native":
        response = await runtime.mcp._tool_manager.call_tool("unity_upilot_acceptance_run", arguments)
        return response.structuredContent
    return asdict(await dispatch_public_tool(service, "unity_upilot_acceptance_run", arguments))


@pytest.mark.parametrize("route", ["native", "proxy"])
def test_acceptance_queues_and_executes_once_with_normalized_arguments(service, monkeypatch, route):
    async def run():
        started, release = asyncio.Event(), asyncio.Event()
        received = []

        async def execute(**arguments):
            received.append(arguments)
            started.set()
            await release.wait()
            return ok("probe", {"status": "completed", "failed": 0})

        monkeypatch.setattr(service, "_execute_upilot_acceptance_run", execute)
        arguments = {
            "testMode": "PlayMode", "timeoutSec": 120,
            "stopActiveCaptures": False, "requireTests": False, "writeArtifact": False,
            "testNames": ["Fixture.Case"], "fixtures": ["Fixture"],
            "assemblies": ["Tests"], "categories": ["Profiler"], "matchMode": "intersection",
            "requireAllSelectorsMatch": False, "expectedSelectionDomain": "domain-1",
            "expectedSelectionSnapshotId": "snapshot-1", "preflightOnly": False,
        }
        expected = {
            "test_mode": "PlayMode", "timeout_sec": 120,
            "stop_active_captures": False, "require_tests": False, "write_artifact": False,
            "test_names": ["Fixture.Case"], "fixtures": ["Fixture"],
            "assemblies": ["Tests"], "categories": ["Profiler"], "match_mode": "intersection",
            "require_all_selectors_match": False, "expected_selection_domain": "domain-1",
            "expected_selection_snapshot_id": "snapshot-1", "preflight_only": False,
        }
        async with asyncio.timeout(3):
            try:
                response = await _call(service, route, arguments)
                assert response["ok"], response.get("error")
                task = response["data"]
                assert task["status"] == "queued" and task["durable"] is False
                assert task["toolArgs"] == expected
                assert service.server.state.saved[0]["taskId"] == task["taskId"]
                assert service.server.state.saved[0]["toolArgs"] == expected
                assert 0 < task["deadlineAt"] - task["startedAt"] <= 120_000
                await started.wait()
                assert received == [expected]
                assert not service._async_task_handles[task["taskId"]].done()
                saved = copy.deepcopy(service.server.state.saved)
                for _ in range(2):
                    status = await service.task_status(task["taskId"])
                    assert status.ok and status.data["deadlineAt"] == task["deadlineAt"]
                    assert status.data["phase"] == "executing"
                assert service.server.state.saved == saved
                assert received == [expected]
            finally:
                release.set()
                for handle in service._async_task_handles.values():
                    await handle
            final = service._async_tasks[task["taskId"]]
            assert final["terminal"] is True and final["status"] == "completed"
            assert final["deadlineAt"] == task["deadlineAt"]
            assert received == [expected]

    asyncio.run(run())


def test_native_test_task_preserves_original_run_and_cleanup_evidence(service, monkeypatch):
    async def run():
        async with asyncio.timeout(3):
            for cleaned in (True, False):
                started, release = asyncio.Event(), asyncio.Event()
                calls = []
                original_run = "native-clean" if cleaned else "native-unverified"

                async def dispatch(tool, arguments):
                    calls.append(("start", tool, arguments))
                    started.set()
                    await release.wait()
                    checkpoint("started", runGuid=original_run, startIntentSent=True,
                               startSendState="response_received")
                    return ok("start", {"runGuid": original_run, "status": "started"})

                async def results(run_guid=""):
                    calls.append(("result", run_guid))
                    return ok("result", {
                        "runGuid": run_guid, "status": "completed", "failed": 0,
                        "resultAuthoritative": True, "cleanupPending": False,
                        "cleanupSucceeded": cleaned, "cleanupStatus": "completed" if cleaned else "failed",
                        "cleanupErrors": [] if cleaned else ["Release unverified"],
                        "unresolvedResources": [] if cleaned else ["Runner"],
                    })

                monkeypatch.setattr(service, "_dispatch_tool", dispatch)
                monkeypatch.setattr(service, "test_results", results)
                arguments = {"testNames": ["Fixture.Case"]}
                response = await service.task_start("native", "unity_test_run", arguments, timeout_s=120)
                assert response.ok
                original = response.data
                handle = service._async_task_handles[original["taskId"]]
                try:
                    await started.wait()
                    assert not handle.done() and not release.is_set()
                    saved = copy.deepcopy(service.server.state.saved)
                    for _ in range(2):
                        status = await service.task_status(original["taskId"])
                        assert status.ok and status.data["deadlineAt"] == original["deadlineAt"]
                    assert service.server.state.saved == saved
                    assert calls == [("start", "unity_test_run", arguments)]
                    release.set()
                    await handle
                    final = service._async_tasks[original["taskId"]]
                    assert final["terminal"] is True
                    assert final["status"] == ("completed" if cleaned else "aborted")
                    assert final["cleanupSucceeded"] is cleaned
                    assert final["runGuid"] == original_run
                    assert final["deadlineAt"] == original["deadlineAt"]
                    if not cleaned:
                        assert final["error"]["code"] == "TEST_RECOVERY_REQUIRED"
                    for _ in range(2):
                        await service.task_status(original["taskId"])
                    assert calls == [("start", "unity_test_run", arguments), ("result", original_run)]
                    assert service._async_task_handles[original["taskId"]] is handle
                    assert TEST_JOB_CONTEXT.get() is None
                finally:
                    release.set()
                    await asyncio.gather(handle, return_exceptions=True)

    asyncio.run(run())


@pytest.mark.parametrize("route", ["native", "proxy"])
def test_preflight_stays_read_only_without_creating_a_task(service, monkeypatch, route):
    received = []

    async def execute(**arguments):
        received.append(arguments)
        return ok("preflight", {"preflightOnly": True})

    monkeypatch.setattr(CONFIG, "write_access_approved", False)
    monkeypatch.setattr(service, "_execute_upilot_acceptance_run", execute)
    response = asyncio.run(_call(service, route, {"preflightOnly": True, "fixtures": ["Profiler"]}))
    assert response["ok"] and response["data"]["preflightOnly"] is True
    assert received[0]["preflight_only"] is True
    assert received[0]["fixtures"] == ["Profiler"]
    assert service.server.state.saved == [] and service._async_tasks == {}


@pytest.mark.parametrize("arguments,code", [
    ({"fixtures": []}, "TEST_SELECTORS_INVALID"),
    ({"expectedSelectionDomain": "domain-1"}, "TEST_SELECTORS_INVALID"),
    ({"timeoutSec": 0}, "TEST_TASK_TIMEOUT_INVALID"),
    ({"test_mode": "EditMode"}, "INVALID_TOOL_ARGUMENTS"),
])
def test_invalid_acceptance_arguments_never_persist_a_task(service, arguments, code):
    response = asyncio.run(_call(service, "proxy", arguments))
    assert not response["ok"] and response["error"]["code"] == code
    assert service.server.state.saved == [] and service._async_tasks == {}


def test_task_timeout_has_no_restart_option_or_connection_recovery(service, monkeypatch):
    from upilot_mcp.tool_registry import _normalize_proxy_arguments

    async def run():
        tools = await runtime.mcp.list_tools()
        task_tool = next(tool for tool in tools if tool.name == "unity_task_execute")
        assert "restartUnityOnTimeout" not in task_tool.inputSchema["properties"]
        for retired in ("restartUnityOnTimeout", "restart_unity_on_timeout"):
            _, error = _normalize_proxy_arguments(service.task_execute, {
                "taskName": "bounded", "toolName": "unity_mcp_status", retired: True,
            }, "unity_task_execute")
            assert error is not None
            assert retired in error["unknownArguments"]

        started, release = asyncio.Event(), asyncio.Event()
        calls = []

        async def dispatch(tool, arguments):
            calls.append(tool)
            started.set()
            await release.wait()
            return ok("late", {})

        async def forbidden_recovery(*args, **kwargs):
            raise AssertionError("Timeout must not trigger a connection recovery wait.")

        monkeypatch.setattr(service, "_dispatch_tool", dispatch)
        monkeypatch.setattr(service, "ensure_ready", forbidden_recovery)
        async with asyncio.timeout(3):
            handle = asyncio.create_task(service.task_execute(
                "bounded", "unity_mcp_status", timeout_s=0.1, max_total_s=1, retry_count=0))
            try:
                await started.wait()
                assert not handle.done() and not release.is_set()
                result = await handle
                assert not result.ok and result.error.code == "TASK_FAILED"
                assert result.error.detail["attempts"] == 1
                assert [event["event"] for event in result.error.detail["events"]] == ["timeout"]
                assert calls == ["unity_mcp_status"]
            finally:
                release.set()
                if not handle.done():
                    handle.cancel()
                await asyncio.gather(handle, return_exceptions=True)

    asyncio.run(run())
