"""Flow request diagnostics; never schedules, retries or advances execution."""
from __future__ import annotations

import asyncio
from contextlib import contextmanager
from contextvars import ContextVar
from datetime import datetime
from functools import wraps
import json
import os
from pathlib import Path
import re
import threading
import time
import traceback
import uuid

from .daily_logs import DailyLogWriter, report_log_failure, require_safe_path
from .config import CONFIG
from .diagnostic_logs import LOG_LEVELS
from .output_paths import FLOW_JOURNAL_LOCK, FLOW_LOG

REQUEST = ContextVar("flow_journal_request", default="")
_writers = {}
_contexts = {}
_lock = threading.Lock()
_sensitive = re.compile(r"password|passwd|secret|token|authorization|cookie|api.?key", re.I)


def redact(value):
    if isinstance(value, dict):
        sensitive_target = any(_sensitive.search(str(value.get(key, ""))) for key in ("target", "selector"))
        return {key: "<redacted>" if _sensitive.search(str(key)) or sensitive_target and key in {"text", "value"}
                else redact(item) for key, item in value.items()}
    if isinstance(value, (list, tuple)):
        return [redact(item) for item in value]
    if isinstance(value, str):
        if value.lstrip().startswith(("{", "[")):
            try:
                return json.dumps(redact(json.loads(value)), ensure_ascii=False, separators=(",", ":"))
            except (ValueError, RecursionError):
                pass
        value = re.sub(r"(?i)((?:password|passwd|secret|token|authorization|cookie|api.?key)\s*[=:]\s*)([^\s,;]+)", r"\1<redacted>", value)
        return value if len(value) <= 65536 else value[:65536] + f" [truncated; originalChars={len(value)}]"
    return value


@contextmanager
def append_lock(path):
    """Same byte-range lock as Unity, on worker threads only; no business retries."""
    require_safe_path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("a+b", buffering=0) as stream:
        deadline = time.monotonic() + 2
        while True:
            try:
                stream.seek(0)
                if os.name == "nt":
                    import msvcrt
                    msvcrt.locking(stream.fileno(), msvcrt.LK_NBLCK, 1)
                else:
                    import fcntl
                    fcntl.lockf(stream.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB, 1)
                break
            except OSError:
                if time.monotonic() >= deadline:
                    raise
                time.sleep(.01)
        try:
            yield
        finally:
            stream.seek(0)
            if os.name == "nt":
                msvcrt.locking(stream.fileno(), msvcrt.LK_UNLCK, 1)
            else:
                fcntl.lockf(stream.fileno(), fcntl.LOCK_UN, 1)


def write(project, event, request_id, detail=None, *, level="INFO", operation_id="", output_directory=None, minimum_level=None):
    # Filter before redaction, JSON encoding or taking the cross-process append lock.
    minimum = (minimum_level or CONFIG.output_log_level).upper()
    if LOG_LEVELS[level.upper()] < LOG_LEVELS[minimum]:
        return True
    base = Path(output_directory) / "flow.log" if output_directory else Path(project) / FLOW_LOG
    try:
        now = datetime.now().astimezone()
        record = redact({"eventId": uuid.uuid4().hex, "eventType": event, "source": "MCP",
                         "requestId": request_id, "operationId": operation_id,
                         "timestampUtcMs": int(now.timestamp() * 1000), "detail": detail})
        line = f"[{now.isoformat(timespec='milliseconds')}] [{level}] [{event}] " + json.dumps(record, ensure_ascii=False, separators=(",", ":")) + "\n"
        with _lock:
            with append_lock(Path(project) / FLOW_JOURNAL_LOCK):
                if output_directory:
                    root = Path(project).resolve()
                    base = base.resolve()
                    base.relative_to(root)
                    require_safe_path(base)
                    base.parent.mkdir(parents=True, exist_ok=True)
                    with base.open("a", encoding="utf-8", newline="") as stream:
                        stream.write(line)
                    return True
                writer = _writers.setdefault(str(base), DailyLogWriter(base))
                return writer.append(line)
    except Exception as error:
        report_log_failure("Flow journal", base, error)
        return False


def _resolve_project_root(path: Path, confirmed_session: bool) -> Path | None:
    root = path.resolve()
    if confirmed_session or ((root / "Assets").is_dir() and
                             (root / "ProjectSettings" / "ProjectVersion.txt").is_file()):
        return root
    return None


async def _journal_project_root(service) -> Path | None:
    server = getattr(service, "server", None)
    session = getattr(getattr(server, "session_manager", None), "active", None)
    confirmed = getattr(session, "project_path", "")
    candidate = confirmed or getattr(server, "expected_project_path", "")
    if not candidate or not (path := Path(candidate)).is_absolute():
        return None
    # The startup path may have been inferred from cwd. Until a session confirms
    # it, require an actual Unity project before any project-level log write.
    return await asyncio.to_thread(_resolve_project_root, path, bool(confirmed))


async def emit(service, event, detail=None, *, level="INFO", operation_id=""):
    try:
        project = await _journal_project_root(service)
        if project is None:
            return
        request = REQUEST.get() or "flow-request-" + uuid.uuid4().hex
        identity = (str(project), operation_id)
        if operation_id and identity not in _contexts and isinstance(detail, dict) and detail.get("outputDirectory"):
            directory = Path(detail["outputDirectory"]).resolve()
            directory.relative_to(Path(project).resolve())
            # Accepted receipts carry their frozen level; historical receipts defaulted to Info.
            _contexts[identity] = (str(directory), detail.get("logLevel") or "Info")
        context = _contexts.get(identity)
        await asyncio.to_thread(write, project, event, request, detail, level=level, operation_id=operation_id,
                               output_directory=context[0] if context else None,
                               minimum_level=context[1] if context else CONFIG.output_log_level)
    except Exception as error:
        report_log_failure("Flow journal dispatch", "flow.log", error)


def journal_request(method):
    @wraps(method)
    async def recorded(self, *args, **kwargs):
        parent = REQUEST.get()
        token = REQUEST.set(parent or "flow-request-" + uuid.uuid4().hex)
        try:
            supplied = args[0] if args else kwargs.get("job_spec", kwargs.get("request"))
            await emit(self, method.__name__ + ".received", {"entry": "MCP"})
            await emit(self, method.__name__ + ".request", {"request": supplied}, level="DEBUG")
            result = await method(self, *args, **kwargs)
            data = result.data if isinstance(result.data, dict) else {}
            error = result.error
            await emit(self, method.__name__ + ".result", {
                "responseRequestId": result.request_id, "ok": result.ok,
                "status": data.get("status"), "terminal": data.get("terminal"),
                "error": {"code": error.code, "message": error.message} if error else None,
            }, level="INFO" if result.ok else "ERROR", operation_id=data.get("operationId", ""))
            await emit(self, method.__name__ + ".response", {"result": data,
                "errorDetail": error.detail if error else None}, level="DEBUG", operation_id=data.get("operationId", ""))
            return result
        except asyncio.CancelledError:
            await emit(self, method.__name__ + ".canceled", "原请求被取消；没有重发启动")
            raise
        except Exception:
            await emit(self, method.__name__ + ".exception", traceback.format_exc(), level="EXCEPTION")
            raise
        finally:
            REQUEST.reset(token)
    return recorded
