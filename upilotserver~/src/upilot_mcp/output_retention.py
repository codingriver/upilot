"""Expiry of explicitly owned completed outputs, never recovery or service state.

Unity owns the automatic sweep of a live project's shared output registry. CLI
writers may sweep only their own report category. No old files are discovered.
"""
from __future__ import annotations

from datetime import datetime, timedelta
import hashlib
import json
import logging
import os
import re
from pathlib import Path
import stat
import threading
import time

from .output_paths import (
    DEFAULT_RETENTION_DAYS, MAX_RETENTION_DAYS, ROOT, OUTPUT_RECORDS,
    EXPIRABLE_ROOTS, RECORD_VERSION, MAX_RECORD_BYTES, SWEEP_BUDGET_SECONDS, output_path,
)

_lock = threading.RLock()
_logger = logging.getLogger("upilot.outputs")


def normalize_days(value: object) -> int:
    return value if type(value) is int and 1 <= value <= MAX_RETENTION_DAYS else DEFAULT_RETENTION_DAYS


def project_retention_days(project_root: str | Path) -> int:
    path = output_path(project_root, Path(".upilot") / "config.json")
    try:
        document = json.loads(path.read_text(encoding="utf-8-sig"))
        outputs = document.get("outputs", {}) if isinstance(document, dict) else {}
        return normalize_days(outputs.get("retentionDays") if isinstance(outputs, dict) else None)
    except FileNotFoundError:
        return DEFAULT_RETENTION_DAYS
    except Exception:
        _logger.exception("Read output retention failed path=%s; using default days=%s", path, DEFAULT_RETENTION_DAYS)
        return DEFAULT_RETENTION_DAYS


def _safe(path: Path) -> None:
    for candidate in (path, *path.parents):
        try:
            info = candidate.lstat()
        except FileNotFoundError:
            continue
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400:
            raise ValueError("Output contains a symbolic link or junction: " + str(candidate))


def _target(project: Path, value: str | Path, *, directory: bool) -> Path:
    raw = Path(value)
    target = Path(os.path.abspath(raw if raw.is_absolute() else project / raw))
    _safe(target)
    output_root = output_path(project, ROOT)
    if target.is_relative_to(output_root):
        name = target.relative_to(output_root).parts
        if name and re.fullmatch(r"Flow-\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}(?:-\d{2,})?", name[0]):
            return target
    roots = [output_path(project, root) for root in EXPIRABLE_ROOTS]
    if target in roots or not any(target.is_relative_to(root) for root in roots):
        raise ValueError("Output expiry target is not inside a managed output category")
    if target.is_relative_to(output_path(project, OUTPUT_RECORDS)):
        raise ValueError("Output registry cannot be an expiry target")
    return target


def _hash_file(path: Path, guard=lambda: None) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        while chunk := stream.read(65536):
            guard()
            digest.update(chunk)
    return digest.hexdigest()


def record_output(project_root: str | Path, owner: str, *, directories=(), files=(),
                  completed_at_ms: int | None = None, _hold: bool = False) -> bool:
    """Call only after the owning operation has verified completion/release.

    Explicit exports outside Logs/UPilot remain caller-owned and are not enrolled.
    """
    try:
        project = output_path(project_root, Path())
        directories, files = tuple(directories), tuple(files)
        if not owner or len(owner) > 1024:
            raise ValueError("A bounded output owner identity is required")
        for value in directories + files:
            path = Path(os.path.abspath(value if Path(value).is_absolute() else project / value))
            if not path.is_relative_to(output_path(project, ROOT)):
                return False  # An explicit external export remains caller-owned.
        with _lock:
            dirs = [_target(project, value, directory=True) for value in directories]
            paths = [_target(project, value, directory=False) for value in files]
            if not dirs and not paths:
                return False
            if any(not directory.is_dir() for directory in dirs):
                raise ValueError("Completed output directory is missing")
            completed = int(time.time() * 1000) if completed_at_ms is None else completed_at_ms
            if type(completed) is not int or completed < 0 or completed == 0 and not _hold:
                raise ValueError("Verified output completion time is required")
            payload = {
                "version": RECORD_VERSION, "owner": owner, "completedAtUtcMs": completed,
                "directories": [p.relative_to(project).as_posix() for p in dirs],
                "files": [p.relative_to(project).as_posix() for p in paths],
                "fileSha256": [_hash_file(p) for p in paths],
            }
            encoded = json.dumps(payload, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
            if len(encoded) > MAX_RECORD_BYTES:
                raise ValueError("Output registry entry is too large")
            root = output_path(project, OUTPUT_RECORDS)
            _safe(root)
            root.mkdir(parents=True, exist_ok=True)
            path = root / (hashlib.sha256(owner.encode("utf-8")).hexdigest() + ".json")
            temporary = path.with_suffix(f".{os.getpid()}.{threading.get_ident()}.tmp")
            try:
                _safe(path)
                temporary.write_bytes(encoded)
                os.replace(temporary, path)
            finally:
                temporary.unlink(missing_ok=True)
        return True
    except Exception:
        _logger.exception("Record completed output failed owner=%s project=%s", owner, project_root)
        return False


def hold_output(project_root: str | Path, owner: str, *, directories) -> bool:
    """Retain evidence for a reader/export until its owner records completion.

    This inventory grants no execution authority. A crashed/unknown reader keeps
    its data for inspection; its task is never resumed by output maintenance.
    """
    return record_output(project_root, owner, directories=directories, completed_at_ms=0, _hold=True)


def protected_output_paths(project_root: str | Path, days: int = DEFAULT_RETENTION_DAYS, *,
                           now: datetime | None = None, guard=lambda: None) -> list[Path]:
    """Read evidence holds and recent references; invalid inventories refuse cleanup."""
    project = output_path(project_root, Path())
    cutoff = (now or datetime.now().astimezone()).astimezone().date() - timedelta(days=normalize_days(days) - 1)
    root = output_path(project, OUTPUT_RECORDS)
    _safe(root)
    protected = []
    for marker in root.glob("*.json"):
        guard(); _safe(marker)
        if marker.stat().st_size > MAX_RECORD_BYTES:
            raise ValueError("Output registry entry is too large")
        entry = json.loads(marker.read_text(encoding="utf-8"))
        owner = entry.get("owner")
        if (entry.get("version") != RECORD_VERSION or not isinstance(owner, str) or not owner
                or marker.stem != hashlib.sha256(owner.encode("utf-8")).hexdigest()):
            raise ValueError("Output registry identity mismatch")
        completed = entry.get("completedAtUtcMs")
        if type(completed) is not int or completed < 0:
            raise ValueError("Output registry completion is missing")
        if completed == 0 or datetime.fromtimestamp(completed / 1000).astimezone().date() >= cutoff:
            protected.extend(_target(project, p, directory=True) for p in entry["directories"])
            protected.extend(_target(project, p, directory=False) for p in entry["files"])
    return protected


def sweep_outputs(project_root: str | Path, days: int = DEFAULT_RETENTION_DAYS, *,
                  allowed_roots, protected_paths=(), now: datetime | None = None,
                  budget_seconds: float = SWEEP_BUDGET_SECONDS) -> dict:
    """Bounded, explicit-category sweep. No file mtime guesses or old-path fallback."""
    project = output_path(project_root, Path())
    allowed = [Path(os.path.abspath(p if Path(p).is_absolute() else project / p)) for p in allowed_roots]
    protected = [Path(os.path.abspath(p if Path(p).is_absolute() else project / p)) for p in protected_paths]
    today = (now or datetime.now().astimezone()).astimezone().date()
    cutoff = today - timedelta(days=normalize_days(days) - 1)
    deadline = time.monotonic() + max(0.01, min(budget_seconds, 30.0))
    result = {"deleted": 0, "protected": 0, "errors": 0, "budgetElapsed": False}
    root = output_path(project, OUTPUT_RECORDS)

    def guard():
        if time.monotonic() >= deadline:
            raise TimeoutError("Output cleanup budget elapsed")

    def remove(directory):
        guard(); _safe(directory)
        if not directory.exists():
            return
        for child in directory.iterdir():
            guard(); _safe(child)
            if child.is_dir():
                remove(child)
            else:
                child.unlink()
        guard(); directory.rmdir()

    try:
        _safe(root)
        if not root.exists():
            return result
        # Referenced evidence lives at least as long as every recent referring report.
        protected.extend(protected_output_paths(project, days, now=now, guard=guard))
        for marker in root.glob("*.json"):
            guard()
            try:
                with _lock:
                    _safe(marker)
                    if marker.stat().st_size > MAX_RECORD_BYTES:
                        raise ValueError("Output registry entry is too large")
                    entry = json.loads(marker.read_text(encoding="utf-8"))
                    owner = entry.get("owner")
                    if (entry.get("version") != RECORD_VERSION or not isinstance(owner, str)
                            or marker.stem != hashlib.sha256(owner.encode("utf-8")).hexdigest()):
                        raise ValueError("Output registry identity mismatch")
                    completed = entry.get("completedAtUtcMs")
                    if type(completed) is not int or completed < 0:
                        raise ValueError("Output registry completion is missing")
                    if completed == 0 or datetime.fromtimestamp(completed / 1000).astimezone().date() >= cutoff:
                        continue
                    dirs = [_target(project, p, directory=True) for p in entry["directories"]]
                    files = [_target(project, p, directory=False) for p in entry["files"]]
                    targets = dirs + files
                    hashes = entry["fileSha256"]
                    if not targets or len(files) != len(hashes):
                        raise ValueError("Output registry inventory is incomplete")
                    if not all(any(p == a or p.is_relative_to(a) for a in allowed) for p in targets):
                        continue
                    if any(p == q or p.is_relative_to(q) or q.is_relative_to(p) for p in targets for q in protected):
                        result["protected"] += 1; continue
                    if any(p.exists() and _hash_file(p, guard) != h for p, h in zip(files, hashes)):
                        result["protected"] += 1; continue
                    # Check all children before deleting any of this operation's files.
                    for directory in dirs:
                        stack = [directory]
                        while stack:
                            guard(); current = stack.pop(); _safe(current)
                            if current.exists() and current.is_dir():
                                stack.extend(current.iterdir())
                    for directory in dirs:
                        remove(directory)
                    for path in files:
                        guard(); _safe(path); path.unlink(missing_ok=True)
                    marker.unlink()
                    result["deleted"] += 1
            except TimeoutError:
                raise
            except Exception:
                result["errors"] += 1
                _logger.exception("Expire output failed marker=%s", marker)
    except TimeoutError:
        result["budgetElapsed"] = True
    except Exception:
        result["errors"] += 1
        _logger.exception("Enumerate output registry failed project=%s", project)
    return result
