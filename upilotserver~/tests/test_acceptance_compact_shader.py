from __future__ import annotations

import asyncio
import json
import pytest
from pathlib import Path
from types import SimpleNamespace

from upilot_mcp.domain.resource_service import ResourceDomainService
from upilot_mcp.config import CONFIG
from upilot_mcp.domain.task_service import TaskDomainService
from upilot_mcp.domain.test_service import TestDomainService
from upilot_mcp.responses import ok
from upilot_mcp.tool_registry import REGISTRY
from upilot_mcp.mcp_tools import resource_tools as _resource_tools  # noqa: F401
from upilot_mcp.mcp_tools import test_tools as _test_tools  # noqa: F401


@pytest.fixture(autouse=True)
def _acceptance_write_grant(monkeypatch):
    monkeypatch.setattr(CONFIG, "write_access_approved", True)


class _Dispatcher:
    def __init__(self) -> None:
        self.calls: list[tuple[str, dict]] = []

    async def call(self, request_id: str, name: str, payload: dict, **_kwargs):
        self.calls.append((name, payload))
        return ok(request_id, {"assetPath": payload.get("assetPath", ""), "messages": []})


def test_shader_diagnostics_forward_and_register_as_read_only() -> None:
    service = ResourceDomainService.__new__(ResourceDomainService)
    service.dispatcher = _Dispatcher()
    inspected = asyncio.run(service.shader_inspect("Assets/Test.shader"))
    checked = asyncio.run(service.shader_check_errors("Assets/Test.shader", include_warnings=False))

    assert inspected.ok and checked.ok
    assert service.dispatcher.calls == [
        ("shader.inspect", {"assetPath": "Assets/Test.shader"}),
        ("shader.checkErrors", {"assetPath": "Assets/Test.shader", "includeWarnings": False}),
    ]
    for name in ("unity_shader_inspect", "unity_shader_check_errors"):
        descriptor = REGISTRY.resolve(name)
        assert descriptor is not None
        assert descriptor.destructive is False
        assert descriptor.idempotent is True


class _AcceptanceService(TestDomainService):
    def __init__(self, expected_project: Path, *, active_capture: bool = False) -> None:
        self.expected_project = expected_project
        self.status_calls = 0
        self.active_capture = active_capture

    async def mcp_status(self, **_kwargs):
        return ok("status", {"connected": True, "serverReady": True, "paths": {"unityProjectAbsolute": str(self.expected_project)}})

    async def ensure_ready(self, **_kwargs): return ok("ready", {"ready": True})
    async def console_capture_list(self, **_kwargs):
        return ok("captures", {"sessions": [{"sessionId": "old", "active": True}] if self.active_capture else []})
    async def console_capture_stop(self, **_kwargs):
        pytest.fail("Package acceptance must not stop another task's capture")
    async def safe_compile_and_wait(self, **_kwargs): return ok("compile", {"status": "success", "errorsVerified": True, "errorTotal": 0})
    async def test_list(self, **_kwargs): return ok("list", {"tests": ["UPilot.Test"]})
    async def test_run(self, **_kwargs): return ok("run", {"status": "started", "runGuid": "run-1"})
    async def test_results(self, run_guid=""):
        self.status_calls += 1
        assert run_guid == "run-1"
        return ok("test-status", {
            "status": "completed", "runGuid": run_guid, "resultAuthoritative": True,
            "cleanupPending": False, "cleanupSucceeded": True, "cleanupStatus": "completed",
            "cleanupErrors": [], "unresolvedResources": [],
            "total": 1, "passed": 1, "failed": 0, "noTests": False,
        })
    async def compile_errors(self, *_args, **_kwargs): return ok("errors", {"total": 0, "errors": []})
    async def console_search_logs(self, **_kwargs): return ok("console", {"logs": []})


def test_acceptance_checks_correlated_clean_result_without_cross_capture_cleanup(tmp_path, monkeypatch) -> None:
    expected = (Path(__file__).resolve().parents[2] / "Tests~" / "UPilotTest").resolve()
    service = _AcceptanceService(expected)
    result = asyncio.run(service._execute_upilot_acceptance_run(timeout_sec=10, write_artifact=False))

    assert result.ok and result.data["acceptancePassed"] is True
    assert "failureCode" not in result.data
    assert "failureMessage" not in result.data
    assert result.data["stoppedConsoleCaptures"] == []
    assert result.data["discoveredTestCount"] == 1
    descriptor = REGISTRY.resolve("unity_upilot_acceptance_run")
    assert descriptor is not None and descriptor.idempotent is False
    # The persistent Task entry must use the same exact selector contract before admission.
    class TaskAcceptance(TaskDomainService, TestDomainService):
        pass
    queued = TaskAcceptance()
    queued.server = SimpleNamespace(state=SimpleNamespace(lifecycle_id="test-lifetime",
                                                          _project_path=str(tmp_path)))
    monkeypatch.setattr("upilot_mcp.domain.task_service.refresh_config_if_changed", lambda: None)
    preflight = asyncio.run(queued.task_start("preflight", "unity_upilot_acceptance_run",
        {"testNames": ["Fixture.Case"], "preflightOnly": True}, retry_count=0))
    assert not preflight.ok and preflight.error.code == "TEST_TASK_PREFLIGHT_ONLY"


class _WindowVerificationService(TestDomainService):
    def __init__(self, windows):
        self.windows = windows
        self.queries = []
        self.captures = []

    async def compile_wait(self, **_kwargs):
        return ok("compile", {"status": "finished"})

    async def editor_windows_list(self, **filters):
        self.queries.append(filters)
        windows = [window for window in self.windows
                   if (not filters.get("title_filter") or window["title"] == filters["title_filter"])
                   and (not filters.get("type_filter") or window["fullTypeName"] == filters["type_filter"])]
        return ok("windows", {"windows": windows})

    async def resource_window_diagnostics(self):
        return ok("diagnostics", {})

    async def resource_console_summary(self):
        return ok("console", {})

    async def fast_capture(self, targets, **_kwargs):
        assert _kwargs == {"optional_attachment": True}
        self.captures.append(targets)
        return ok("capture", {"outputPaths": ["reserved.png"], "saved": False, "terminal": False})


def test_verify_window_keeps_title_type_and_instance_selection_separate() -> None:
    window = {"title": "Inspector", "fullTypeName": "Fixture.InspectorWindow",
              "typeName": "InspectorWindow", "instanceId": 17, "domainGeneration": "domain-1"}
    cases = (
        ({"window_title": "Inspector"}, {"title_filter": "Inspector"}, [window], ""),
        ({"full_type_name": "Fixture.InspectorWindow"}, {"type_filter": "Fixture.InspectorWindow"}, [window], ""),
        ({"instance_id": "17", "domain_generation": "domain-1"}, {}, [window], ""),
        ({"window_title": "Fixture.InspectorWindow"}, {"title_filter": "Fixture.InspectorWindow"}, [window], "WINDOW_NOT_FOUND"),
        ({"instance_id": "17", "domain_generation": "stale-domain"}, {}, [window], "WINDOW_DOMAIN_MISMATCH"),
        ({"window_title": "Inspector"}, {"title_filter": "Inspector"},
         [window, {**window, "instanceId": 18}], "WINDOW_AMBIGUOUS"),
    )
    for arguments, query, windows, error_code in cases:
        service = _WindowVerificationService(windows)
        response = asyncio.run(service.verify_window(**arguments))
        assert response.ok, arguments
        assert service.queries == [query], arguments
        match = response.data["windowMatch"]
        assert match["windowOpen"] is (not error_code), arguments
        if error_code:
            assert match["code"] == error_code, arguments
            assert not service.captures, arguments
            assert response.data["screenshot"]["sideEffectsMayHaveOccurred"] is False, arguments
        else:
            assert match["instanceId"] == 17 and match["domainGeneration"] == "domain-1", arguments
            assert response.data["screenshot"]["saved"] is False
            assert service.captures == [[{
                "kind": "editorWindow", "targetId": "verified-window", "instanceId": "17",
                "domainGeneration": "domain-1", "fullTypeName": "Fixture.InspectorWindow",
            }]], arguments
