import asyncio
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta
import json
from pathlib import Path
from functools import wraps
import subprocess
import sys
from types import SimpleNamespace

import pytest

from upilot_mcp import flow_journal as journal
from upilot_mcp.daily_logs import DailyLogWriter
from upilot_mcp.domain.task_service import TaskDomainService
from upilot_mcp.output_paths import FLOW_JOURNAL_LOCK, FLOW_LOG, FLOW_REPORTS
from upilot_mcp.output_retention import record_output, sweep_outputs
from upilot_mcp.responses import fail, ok


def sync_test(method):
    @wraps(method)
    def run(*args, **kwargs):
        return asyncio.run(method(*args, **kwargs))
    return run


def journal_server(*, active=None, expected=""):
    session = SimpleNamespace(project_path=str(active)) if active else None
    return SimpleNamespace(session_manager=SimpleNamespace(active=session), expected_project_path=str(expected))


def records(root):
    files = list((root / FLOW_LOG.parent).glob("flow-*.log"))
    return [json.loads(line[line.index('{'):]) for file in files for line in file.read_text(encoding="utf-8").splitlines()]


def test_parallel_append_preserves_complete_records(tmp_path):
    with ThreadPoolExecutor(max_workers=8) as pool:
        assert all(pool.map(lambda i: journal.write(tmp_path, "step.started", str(i), {"n": i}), range(80)))
    items = records(tmp_path)
    assert sorted(item["detail"]["n"] for item in items) == list(range(80))
    assert len({item["eventId"] for item in items}) == 80


def test_processes_share_the_same_append_lock(tmp_path):
    script = "from upilot_mcp.flow_journal import write; import sys; assert all(write(sys.argv[1], 'process', sys.argv[2], {'n': n}) for n in range(25))"
    processes = [subprocess.Popen([sys.executable, "-c", script, str(tmp_path), str(i)], stdout=subprocess.PIPE, stderr=subprocess.PIPE) for i in range(3)]
    try:
        for process in processes:
            output, error = process.communicate(timeout=20)
            assert process.returncode == 0, error.decode(errors="replace")
    finally:
        for process in processes:
            if process.poll() is None:
                process.kill()
                process.communicate(timeout=5)
    items = records(tmp_path)
    assert len(items) == 75 and len({item["eventId"] for item in items}) == 75
    assert (tmp_path / "Logs" / "UPilot" / "Flow" / ".flow-journal.lock").is_file()
    assert not (tmp_path / "Library").exists()


def test_nested_parameters_and_password_targets_are_redacted():
    value = {"inputs": {"password": "sensitive-one", "name": "tester"},
             "argumentsJson": '{"target":"password-field","text":"sensitive-two"}',
             "diagnostic": "Exception: token=sensitive-three at line 20"}
    result = json.dumps(journal.redact(value))
    assert "sensitive-" not in result
    assert "tester" in result and "line 20" in result


@pytest.mark.parametrize("startup_path", ["missing", "package", "relative"])
def test_unbound_operation_does_not_write_to_working_directory(tmp_path, monkeypatch, startup_path):
    monkeypatch.chdir(tmp_path)
    (tmp_path / ".upilot").mkdir()
    (tmp_path / ".upilot" / "config.json").write_text("{}", encoding="utf-8")
    service = TaskDomainService()
    if startup_path != "missing":
        service.server = journal_server(expected=tmp_path if startup_path == "package" else ".")
    result = asyncio.run(service.operation_start({"stepPlan": None}))
    assert not result.ok and result.error.code == "FLOW_LEGACY_PLAN_RETIRED"
    assert not (tmp_path / "Logs").exists()
    assert not (tmp_path / "Library").exists()


@sync_test
async def test_mcp_rejection_is_recorded_without_unity_or_retry(tmp_path, monkeypatch):
    monkeypatch.chdir(tmp_path)
    project = tmp_path / "UnityProject"
    (project / "Assets").mkdir(parents=True)
    (project / "ProjectSettings").mkdir()
    (project / "ProjectSettings" / "ProjectVersion.txt").write_text("m_EditorVersion: 6000.4.0f1\n", encoding="utf-8")
    class Service:
        calls = 0
        server = journal_server(expected=project)
        @journal.journal_request
        async def operation_start(self, job):
            self.calls += 1
            return fail("original-request", "DISCONNECTED", "Unity unavailable", {"started": False})
    service = Service()
    result = await service.operation_start({"flowPlan": {"selection": []}})
    assert not result.ok and service.calls == 1
    assert (project / FLOW_JOURNAL_LOCK).is_file()
    assert not (tmp_path / "Logs").exists() and not (tmp_path / "Library").exists()
    items = records(project)
    assert [item["eventType"] for item in items] == ["operation_start.received", "operation_start.result"]
    assert len({item["requestId"] for item in items}) == 1
    assert items[-1]["detail"]["error"]["code"] == "DISCONNECTED"


@sync_test
async def test_nested_validation_binds_original_operation(tmp_path):
    class Service:
        server = journal_server(active=tmp_path)
        @journal.journal_request
        async def operation_validate(self, job): return ok("validation", {"valid": True})
        @journal.journal_request
        async def operation_start(self, job):
            await self.operation_validate(job)
            await journal.emit(self, "operation.bound", operation_id="op-original")
            return ok("start", {"operationId": "op-original"})
    await Service().operation_start({"flowPlan": {}})
    items = records(tmp_path)
    assert len({item["requestId"] for item in items}) == 1
    assert items[-1]["operationId"] == "op-original"
    assert journal.REQUEST.get() == ""


@sync_test
async def test_keyword_source_validation_uses_same_journal(tmp_path):
    class Service:
        server = journal_server(active=tmp_path)
        @journal.journal_request
        async def flow_validate(self, request): return ok("source-original", {"valid": False, "started": False})
    await Service().flow_validate(request={"sourceFormat": "json", "sourcePath": "Assets/invalid.flow.json"})
    items = records(tmp_path)
    assert items[0]["detail"] == {"entry": "MCP"}
    assert "Assets/invalid.flow.json" not in json.dumps(items)


def test_flow_uses_existing_three_calendar_day_retention(tmp_path, monkeypatch):
    now = datetime.now().astimezone()
    base = tmp_path / FLOW_LOG
    writer = DailyLogWriter(base, clock=lambda: now, retention=lambda: 3)
    base.parent.mkdir(parents=True)
    expired = writer.path_for((now - timedelta(days=3)).date())
    kept = writer.path_for((now - timedelta(days=2)).date())
    expired.write_text("old")
    kept.write_text("keep\n")
    other = base.parent / "upilot-2000-01-01.log"
    other.write_text("unrelated")
    monkeypatch.setitem(journal._writers, str(base), writer)
    assert journal.write(tmp_path, "operation_validate.received", "independent")
    lock_path = tmp_path / FLOW_JOURNAL_LOCK
    assert not expired.exists() and kept.exists() and other.exists() and lock_path.is_file()

    run = tmp_path / FLOW_REPORTS / "Flow-2000-01-01_00-00-00"
    assert journal.write(tmp_path, "suite.started", "run", output_directory=run)
    assert {item.name for item in run.iterdir()} == {"flow.log"}
    assert not (tmp_path / "Library").exists()
    completed = int((now - timedelta(days=3)).timestamp() * 1000)
    assert record_output(tmp_path, "completed-run", directories=[run], completed_at_ms=completed)
    result = sweep_outputs(tmp_path, now=now, allowed_roots=[FLOW_REPORTS])
    assert result["deleted"] == 1 and not run.exists() and lock_path.is_file()


@sync_test
async def test_failed_sink_does_not_change_business_result(tmp_path, monkeypatch):
    failures = []
    monkeypatch.setattr(journal, "write", lambda *a, **kw: (_ for _ in ()).throw(OSError("disk failed")))
    monkeypatch.setattr(journal, "report_log_failure", lambda *args: failures.append(args))
    class Service:
        server = journal_server(active=tmp_path)
        @journal.journal_request
        async def operation_start(self, job): return ok("original", {"operationId": "op-original"})
    result = await Service().operation_start({"flowPlan": {}})
    assert result.ok and result.data["operationId"] == "op-original"
    assert len(failures) == 4
