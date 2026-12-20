"""Read-only user settings and immutable scene-policy admission snapshots."""
from __future__ import annotations

import atexit
import logging
import math
import sys
import threading
import traceback
from contextvars import ContextVar
from dataclasses import asdict, dataclass, field
from pathlib import Path
import json

from .diagnostic_logs import RepeatDiagnosticFilter
from .automation_authorization import (
    CATALOG_SCOPE_VERSION, DEFAULT_AUTOMATION_AUTHORIZATION_SCOPES, catalog_hash,
)


logger = logging.getLogger("upilot.user-settings")


def _emit_diagnostic(record: logging.LogRecord) -> None:
    owner = logger
    has_handlers = False
    visible_console = False
    while owner is not None:
        for handler in owner.handlers:
            has_handlers = True
            visible_console |= (isinstance(handler, logging.StreamHandler)
                and getattr(handler, "stream", None) is sys.stderr and handler.level <= record.levelno)
        if not owner.propagate:
            break
        owner = owner.parent
    try:
        if has_handlers:
            logger.handle(record)
    except Exception:
        visible_console = False
    if not visible_console:
        try:
            print(logging.Formatter("[UPilot] %(levelname)s %(message)s").format(record), file=sys.stderr)
        except Exception:
            pass  # A diagnostic sink failure cannot prevent safe runtime fallback.


_diagnostics = RepeatDiagnosticFilter(emit=_emit_diagnostic)
atexit.register(_diagnostics.flush)
_read_lock = threading.Lock()
_failed_paths: set[tuple[str, str]] = set()


def _user_settings_path() -> Path:
    return Path.home() / ".upilot" / "settings.json"


@dataclass(frozen=True, slots=True)
class ScenePolicySnapshot:
    policy: str
    source: str
    path: str

    def evidence(self) -> dict:
        return {"dirtyScenePolicy": self.policy, "dirtyScenePolicySource": self.source,
                "dirtyScenePolicyPath": self.path}


SCENE_POLICY_CONTEXT = ContextVar("upilot_scene_policy_snapshot", default=None)


def _read_failure(path: Path, error: Exception, *, field: str, fallback, operation: str) -> None:
    # Keep original exception types and stack frames without printing exception
    # messages, JSON content, or any Token in the document.
    frames = []
    seen = set()
    current = error
    while current is not None and id(current) not in seen:
        seen.add(id(current))
        frames.append(type(current).__qualname__ + "\n")
        for frame in traceback.extract_tb(current.__traceback__):
            # Source lines can themselves contain credentials, so retain the
            # original stack locations/functions without rendering their text.
            frames.append(f'  File "{frame.filename}", line {frame.lineno}, in {frame.name}\n')
        current = current.__cause__ or (None if current.__suppress_context__ else current.__context__)
    stack = "".join(frames)
    scope = "user-settings|" + str(path) + "|" + field
    record = logger.makeRecord(logger.name, logging.ERROR, __file__, 0,
        "User settings read failed operation=%s path=%s field=%s fallback=%s exceptionType=%s\n%s",
        (operation, str(path), field, fallback, type(error).__qualname__, stack), None,
        extra={"diagnostic_scope": scope, "diagnostic_fingerprint": stack, "upilot_exception": True})
    if _diagnostics.filter(record):
        _emit_diagnostic(record)
    _failed_paths.add((str(path), field))


def _read_user_field(field: str, default, normalize, *, operation: str):
    path = _user_settings_path()
    with _read_lock:
        value = default
        try:
            try:
                content = path.read_bytes()
            except FileNotFoundError:
                content = None
            if content is not None:
                document = json.loads(content.decode("utf-8-sig"))
                if not isinstance(document, dict):
                    raise ValueError("Expected a settings document.")
                if field in document:
                    value = normalize(document[field])
        except Exception as error:
            _read_failure(path, error, field=field, fallback=default, operation=operation)
        else:
            key = (str(path), field)
            if key in _failed_paths:
                _diagnostics.flush("user-settings|" + str(path) + "|" + field)
                _failed_paths.remove(key)
                _emit_diagnostic(logger.makeRecord(logger.name, logging.INFO, __file__, 0,
                    "User settings recovered operation=%s path=%s field=%s",
                    (operation, path, field), None))
        return value, path


def read_scene_policy() -> ScenePolicySnapshot:
    def normalize(value):
        if not isinstance(value, str) or value.strip().lower() not in {"block", "autosave", "ignore"}:
            raise ValueError("Invalid unsaved scene policy.")
        return {"block": "block", "autosave": "autoSave", "ignore": "ignore"}[value.strip().lower()]

    policy, path = _read_user_field("unsavedScenePolicy", "block", normalize, operation="read-scene-policy")
    return ScenePolicySnapshot(policy, "user-settings", str(path))


def read_service_operation_timeout_seconds() -> int:
    def normalize(value):
        if type(value) is not int or not 30 <= value <= 600:
            raise ValueError("Invalid service operation timeout.")
        return value

    value, _ = _read_user_field("serviceOperationTimeoutSeconds", 120, normalize,
        operation="read-service-operation-timeout")
    return value


def read_package_update_recovery_timeout_seconds() -> int:
    def normalize(value):
        if type(value) is not int or not 30 <= value <= 3600:
            raise ValueError("Invalid package update recovery timeout.")
        return value

    value, _ = _read_user_field("packageUpdateRecoveryTimeoutSeconds", 600, normalize,
        operation="read-package-update-recovery-timeout")
    return value


@dataclass(frozen=True, slots=True)
class AgentAuthorizationSnapshot:
    ai_queue_cleanup_allowed: bool = True
    scopes: tuple[str, ...] = DEFAULT_AUTOMATION_AUTHORIZATION_SCOPES
    catalog_hash: str = field(default_factory=catalog_hash)
    scope_version: int = CATALOG_SCOPE_VERSION
    approved_at_utc: str = ""
    source: str = "user-settings"
    path: str = ""


class _AuthorizationObject(dict):
    def __init__(self, pairs):
        super().__init__()
        self.duplicate_fields = set()
        for name, value in pairs:
            if name in self:
                self.duplicate_fields.add(name)
            self[name] = value


def _authorization_number(value):
    number = float(value)
    if not math.isfinite(number):
        raise ValueError("Expected a finite JSON number.")
    return number


def read_agent_authorization() -> AgentAuthorizationSnapshot:
    """Read one shared document; legacy project grants never participate."""
    path = _user_settings_path()
    operation = "read-agent-authorization"

    def recovered(field):
        key = (str(path), field)
        if key in _failed_paths:
            _diagnostics.flush("user-settings|" + str(path) + "|" + field)
            _failed_paths.remove(key)
            _emit_diagnostic(logger.makeRecord(logger.name, logging.INFO, __file__, 0,
                "User settings recovered operation=%s path=%s field=%s",
                (operation, path, field), None))

    def boolean(value):
        if type(value) is not bool:
            raise ValueError("Expected a boolean.")
        return value

    def string(value):
        if not isinstance(value, str):
            raise ValueError("Expected a string.")
        return value

    def scopes(value):
        if not isinstance(value, list) or any(not isinstance(item, str) or not item.strip() for item in value):
            raise ValueError("Expected a string array.")
        if len(set(value)) != len(value):
            raise ValueError("Expected unique scope strings.")
        return tuple(value)

    def version(value):
        if type(value) is not int or not 0 <= value <= 2147483647:
            raise ValueError("Expected a nonnegative int32.")
        return value

    with _read_lock:
        try:
            try:
                content = path.read_bytes()
            except FileNotFoundError:
                content = None
            document = json.loads(content.decode("utf-8-sig"), object_pairs_hook=_AuthorizationObject,
                parse_float=_authorization_number, parse_constant=_authorization_number) if content is not None else {}
            if not isinstance(document, dict):
                raise ValueError("Expected a settings document.")
        except Exception as error:
            _read_failure(path, error, field="agentAuthorization/document",
                fallback="queueCleanup=true, default authorization scopes enabled", operation=operation)
            return AgentAuthorizationSnapshot(path=str(path))
        recovered("agentAuthorization/document")

        def field(owner, name, default, normalize):
            try:
                if name in getattr(owner, "duplicate_fields", ()):
                    raise ValueError("Duplicate settings field.")
                value = normalize(owner[name]) if name in owner else default
            except Exception as error:
                _read_failure(path, error, field=name, fallback=default, operation=operation)
                return default
            recovered(name)
            return value

        queue = field(document, "aiQueueCleanupAllowed", True, boolean)
        section = document.get("agentAuthorization", {})
        try:
            if "agentAuthorization" in getattr(document, "duplicate_fields", ()):
                raise ValueError("Duplicate authorization group.")
            if not isinstance(section, dict):
                raise ValueError("Expected an authorization object.")
            known = {"automationAuthorizationScopes", "automationAuthorizationCatalogHash",
                "automationAuthorizationScopeVersion", "automationAuthorizationApprovedAtUtc"}
            if known.intersection(getattr(section, "duplicate_fields", ())):
                raise ValueError("Duplicate authorization member.")
            snapshot = AgentAuthorizationSnapshot(queue,
                scopes(section.get("automationAuthorizationScopes", list(DEFAULT_AUTOMATION_AUTHORIZATION_SCOPES))),
                string(section.get("automationAuthorizationCatalogHash", catalog_hash())),
                version(section.get("automationAuthorizationScopeVersion", CATALOG_SCOPE_VERSION)),
                string(section.get("automationAuthorizationApprovedAtUtc", "")), path=str(path))
        except Exception as error:
            _read_failure(path, error, field="agentAuthorization", fallback="default authorization scopes enabled, current catalog metadata, approvedAt=''",
                operation=operation)
            return AgentAuthorizationSnapshot(ai_queue_cleanup_allowed=queue, path=str(path))
        recovered("agentAuthorization")
        return snapshot


def capture_scene_policy() -> ScenePolicySnapshot:
    from .test_job_context import TEST_JOB_CONTEXT
    context = TEST_JOB_CONTEXT.get()
    stored = context[0].get("scenePolicySnapshot") if context else None
    if stored:
        return ScenePolicySnapshot(**stored)
    if SCENE_POLICY_CONTEXT.get() is not None:
        return SCENE_POLICY_CONTEXT.get()
    from .config import CONFIG
    return ScenePolicySnapshot(CONFIG.unsaved_scene_policy, "user-settings", CONFIG.automation_authorization_path)


def scene_policy_record() -> dict:
    return asdict(capture_scene_policy())


def capture_agent_authorization() -> AgentAuthorizationSnapshot:
    from .config import CONFIG
    return AgentAuthorizationSnapshot(CONFIG.ai_queue_cleanup_allowed, CONFIG.automation_authorization_scopes,
        CONFIG.automation_authorization_catalog_hash, CONFIG.automation_authorization_scope_version,
        CONFIG.automation_authorization_approved_at_utc, CONFIG.automation_authorization_source,
        CONFIG.automation_authorization_path)
