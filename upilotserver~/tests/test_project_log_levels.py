import asyncio
import atexit
from http.client import HTTPConnection
import json
import logging
import os
from pathlib import Path
import socket
import subprocess
import sys
import time
from types import SimpleNamespace
from urllib.request import build_opener, ProxyHandler

import pytest

from upilot_mcp import flow_journal, mcp_main, mcp_stdio_server
from upilot_mcp.config import ProjectSettingsError, _config_from_raw
from upilot_mcp.diagnostic_logs import LOG_LEVELS, RepeatDiagnosticFilter
from upilot_mcp.flow_artifacts import console_range
from upilot_mcp.output_paths import SERVER_BOOTSTRAP
from upilot_mcp.state_store import StateStore
from test_flow_unity_log import _case


@pytest.mark.parametrize("minimum", LOG_LEVELS)
def test_server_file_and_console_thresholds_are_frozen_at_start(minimum, tmp_path, monkeypatch, capsys):
    config = _config_from_raw({"outputs": {"logLevel": minimum.title()}})
    monkeypatch.setattr(mcp_main, "SERVER_LOG_LEVEL", config.output_log_level)
    monkeypatch.setenv("UPILOT_LOG_FILE", str(tmp_path / "server.log"))
    logger = logging.getLogger("upilot")
    root = logging.getLogger()
    monkeypatch.setattr(root, "handlers", [])
    levels = {scope: scope.level for scope in
              (root, logger, logging.getLogger("upilot_mcp"), logging.getLogger("uvicorn"))}
    try:
        mcp_main._setup_logging()
        monkeypatch.setattr(flow_journal.CONFIG, "output_log_level", "DEBUG")
        for method in ("debug", "info", "warning", "error", "critical"):
            getattr(logger, method)("marker-" + method)
        try:
            raise RuntimeError("original stack")
        except RuntimeError:
            logger.exception("marker-exception")
        for name in ("websockets.server", "mcp.server.sse", "uvicorn.error"):
            logging.getLogger(name).debug("dependency-raw-frame")
        try:
            raise OSError("isolated call log failure")
        except OSError as error:
            mcp_stdio_server._report_mcp_call_log_failure("write", tmp_path / "call.log", error)
        for _ in range(2):
            logger.error("observation-probe", extra={"diagnostic_scope": "observation",
                                                     "upilot_exception": True})
        mcp_stdio_server._flush_mcp_observation_diagnostics("observation")
        capture, ref = _case("case", "session", 0, 1)
        artifact = tmp_path / "unity.log"
        artifact.write_bytes(capture)
        console_range(artifact, ref)
        receipt = tmp_path / SERVER_BOOTSTRAP
        receipt.parent.mkdir(parents=True)
        receipt.write_text("{", encoding="utf-8")
        StateStore().configure_project(str(tmp_path))
        console = capsys.readouterr().err
        disk = next(tmp_path.glob("server-*.log")).read_text(encoding="utf-8")
        for marker, level in (("debug", "DEBUG"), ("info", "INFO"), ("warning", "WARNING"),
                              ("error", "ERROR"), ("critical", "ERROR"), ("exception", "EXCEPTION")):
            expected = LOG_LEVELS[level] >= LOG_LEVELS[minimum]
            assert ("marker-" + marker in disk) == expected
            assert ("marker-" + marker in console) == (expected or level in {"ERROR", "EXCEPTION"})
        assert "EXCEPTION  marker-exception" in disk and "RuntimeError: original stack" in disk
        for output in (disk, console):
            assert "dependency-raw-frame" not in output
            assert output.count("ERROR log MCP call write") == 1
            assert "OSError: isolated call log failure" in output
            assert output.count("observation-probe") == 2  # first and recovery summary
            assert output.count("repeated count=1") == 1
            assert output.count("Could not read the last Bridge handshake") == 1
            assert "JSONDecodeError" in output
            assert output.count("[CaptureRead]") == int(LOG_LEVELS[minimum] <= logging.WARNING)
    finally:
        for handler in root.handlers:
            for diagnostic in handler.filters:
                if isinstance(diagnostic, RepeatDiagnosticFilter):
                    atexit.unregister(diagnostic.flush)
            handler.close()
        for scope, level in levels.items():
            scope.setLevel(level)


def test_old_projects_default_to_info_and_invalid_project_level_is_rejected():
    assert _config_from_raw({}).output_log_level == "INFO"
    with pytest.raises(ProjectSettingsError, match="outputs.logLevel"):
        _config_from_raw({"outputs": {"logLevel": "typo"}})


def test_broken_startup_settings_report_the_failure_once(tmp_path):
    script = Path(__file__).resolve().parents[1] / "run_upilot_mcp.py"
    config = tmp_path / ".upilot" / "config.json"
    config.parent.mkdir()
    config.write_text("{", encoding="utf-8")
    result = subprocess.run([sys.executable, str(script), "--project-path", str(tmp_path)],
                            cwd=tmp_path, capture_output=True, timeout=25)
    assert result.returncode != 0
    assert result.stderr.count(b"Settings failed operation=startup-load") == 1
    assert b"JSONDecodeError" in result.stderr


@pytest.mark.parametrize("minimum,visible", [("Debug", True), ("Info", True), ("Exception", False)])
def test_real_http_process_routes_access_logs_through_project_filters(tmp_path, minimum, visible):
    script = Path(__file__).resolve().parents[1] / "run_upilot_mcp.py"
    config = tmp_path / ".upilot" / "config.json"
    config.parent.mkdir()
    config.write_text(json.dumps({"outputs": {"logLevel": minimum}}), encoding="utf-8")
    env = {**os.environ, "HOME": str(tmp_path), "USERPROFILE": str(tmp_path),
           "UPILOT_LOG_FILE": str(tmp_path / "server.log"), "PYTHONIOENCODING": "utf-8"}
    with socket.socket() as http, socket.socket() as ws:
        http.bind(("127.0.0.1", 0))
        ws.bind(("127.0.0.1", 0))
        http_port, ws_port = http.getsockname()[1], ws.getsockname()[1]
    worker = subprocess.Popen([sys.executable, str(script), "--project-path", str(tmp_path),
                               "--transport", "http", "--http-port", str(http_port), "--port", str(ws_port)],
                              cwd=tmp_path, env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    try:
        deadline = time.monotonic() + 25
        opener = build_opener(ProxyHandler({}))
        while True:
            try:
                with opener.open(f"http://127.0.0.1:{http_port}/?log-audit", timeout=1) as response:
                    assert response.status == 200
                    break
            except OSError:
                assert worker.poll() is None and time.monotonic() < deadline, "HTTP worker did not start"
                time.sleep(.05)
        if minimum == "Debug":
            probe = HTTPConnection("127.0.0.1", http_port, timeout=2)
            try:
                probe.request("GET", "/websocket-header-probe", headers={
                    "Upgrade": "websocket", "Connection": "Upgrade", "Sec-WebSocket-Version": "13",
                    "Sec-WebSocket-Key": "dGhlIHNhbXBsZSBub25jZQ==", "Authorization": "Bearer test-wire-header"})
                assert probe.getresponse().status == 403  # HTTP endpoint has no WebSocket route.
            finally:
                probe.close()
    finally:
        worker.terminate()
        stdout, stderr = worker.communicate(timeout=10)
    files = b"".join(log.read_bytes() for log in tmp_path.glob("server-*.log"))
    assert all(b"test-wire-header" not in output for output in (stdout, stderr, files))
    assert b"GET /?log-audit " not in stdout
    for output in (stderr, files):
        assert output.count(b"GET /?log-audit ") == int(visible)
        assert (b"Started server process" in output) == visible


def test_flow_journal_uses_frozen_owner_and_current_project_before_acceptance(tmp_path, monkeypatch):
    service = SimpleNamespace(server=SimpleNamespace(
        session_manager=SimpleNamespace(active=SimpleNamespace(project_path=str(tmp_path)))))
    monkeypatch.setattr(flow_journal.CONFIG, "output_log_level", "DEBUG")
    run = tmp_path / "A"

    async def exercise():
        await flow_journal.emit(service, "suite.started", {"outputDirectory": str(run), "logLevel": "Debug"}, operation_id="A")
        monkeypatch.setattr(flow_journal.CONFIG, "output_log_level", "EXCEPTION")
        await flow_journal.emit(service, "step.completed", {"outputDirectory": str(run), "logLevel": "Exception"},
                                operation_id="A", level="DEBUG")
        await flow_journal.emit(service, "validation.failed", level="ERROR")
        await flow_journal.emit(service, "validation.exception", level="EXCEPTION")

    asyncio.run(exercise())
    assert "step.completed" in (run / "flow.log").read_text(encoding="utf-8")
    text = next(tmp_path.rglob("flow-*.log")).read_text(encoding="utf-8")
    assert "validation.exception" in text and "validation.failed" not in text


def test_tool_call_files_follow_exception_threshold(tmp_path, monkeypatch):
    monkeypatch.setattr(mcp_stdio_server, "SERVER_LOG_LEVEL", "EXCEPTION")
    monkeypatch.setattr(mcp_stdio_server, "_mcp_tool_log_project_root", lambda: tmp_path)
    identity = dict(call_id="once", started_at="now", started_clock=time.perf_counter())
    write = mcp_stdio_server._write_mcp_tool_call_log
    write("csharp_eval", {}, event="call.start", **identity)
    write("csharp_eval", {}, event="call.end", result={"ok": False}, **identity)
    write("csharp_eval", {}, event="call.end", error=ValueError("original"), **identity)
    records = [json.loads(line) for line in next(tmp_path.rglob("*.log")).read_text(encoding="utf-8").splitlines()]
    assert [(item["level"], item["error"]["message"]) for item in records] == [("EXCEPTION", "original")]
