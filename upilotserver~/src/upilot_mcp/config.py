from __future__ import annotations

import copy
import atexit
import hashlib
import json
import logging
import os
import sys
import threading
import time
import traceback
import tomllib
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any
from urllib.parse import urlparse
from .diagnostic_logs import LOG_LEVELS, RepeatDiagnosticFilter
from .editor_diagnostics import EDITOR_CONTEXT_STALE_MS
from .output_paths import DEFAULT_RETENTION_DAYS, MAX_RETENTION_DAYS
from .automation_authorization import (
    CATALOG_SCOPE_VERSION, DEFAULT_AUTOMATION_AUTHORIZATION_SCOPES, authorization_status, catalog_hash,
)
from .user_settings import (read_agent_authorization, read_scene_policy,
    read_service_operation_timeout_seconds, read_package_update_recovery_timeout_seconds)


@dataclass(slots=True)
class UPilotConfig:
    schema_version: int = 2
    http_host: str = "127.0.0.1"
    http_port: int = 8011
    ws_host: str = "127.0.0.1"
    ws_port: int = 8765
    context_stale_ms: int = EDITOR_CONTEXT_STALE_MS
    output_retention_days: int = DEFAULT_RETENTION_DAYS
    output_log_level: str = "INFO"
    write_access_approved: bool = True
    unsaved_scene_policy: str = "block"
    automation_authorization_scopes: tuple[str, ...] = DEFAULT_AUTOMATION_AUTHORIZATION_SCOPES
    automation_authorization_catalog_hash: str = field(default_factory=catalog_hash)
    automation_authorization_scope_version: int = CATALOG_SCOPE_VERSION
    automation_authorization_approved_at_utc: str = ""
    automation_authorization_source: str = "user-settings"
    automation_authorization_path: str = ""
    ai_queue_cleanup_allowed: bool = True
    service_operation_timeout_seconds: int = 120
    package_update_recovery_timeout_seconds: int = 600


def _project_config_path() -> Path:
    args = sys.argv[1:]
    for index, argument in enumerate(args):
        if argument != "--project-path" and not argument.startswith("--project-path="):
            continue
        value = argument.partition("=")[2] if "=" in argument else (
            args[index + 1] if index + 1 < len(args) else "")
        try:
            root = Path(value.strip()).expanduser()
            if not value.strip() or not root.is_absolute():
                raise ValueError("--project-path requires an absolute Unity project path.")
            return root.resolve() / ".upilot" / "config.json"
        except (OSError, ValueError):
            logging.getLogger("upilot.config").exception(
                "Server startup project path is invalid: --project-path=%r", value)
            raise
    explicit = os.getenv("UPILOT_CONFIG", "").strip()
    if explicit:
        return Path(explicit).expanduser().resolve()
    return (Path.cwd() / ".upilot" / "config.json").resolve()


def configured_project_root() -> Path:
    """Return the trusted project root implied by the Server startup config."""
    return _project_config_path().parent.parent.resolve()


_logger = logging.getLogger("upilot.config")


def _emit_diagnostic(record: logging.LogRecord) -> None:
    # Match the user-settings boundary: failures must remain visible with file logging disabled.
    owner = _logger
    visible_console = False
    while owner is not None:
        visible_console |= any(isinstance(handler, logging.StreamHandler)
            and getattr(handler, "stream", None) is sys.stderr and handler.level <= record.levelno
            for handler in owner.handlers)
        if not owner.propagate:
            break
        owner = owner.parent
    try:
        if _logger.hasHandlers():
            _logger.handle(record)
    except Exception:
        visible_console = False
    if not visible_console:
        try:
            print(logging.Formatter("[UPilot] %(levelname)s %(message)s").format(record), file=sys.stderr)
        except Exception:
            pass


_diagnostics = RepeatDiagnosticFilter(emit=_emit_diagnostic)
atexit.register(_diagnostics.flush)


def _report_settings_failure(operation: str, error: Exception, *, scope: str, source=None, field="document") -> None:
    # Preserve exception types and stack locations without raw JSON, Token values or unsafe messages.
    field = getattr(error, "field", field)
    frames = []
    seen = set()
    current = error
    while current is not None and id(current) not in seen:
        seen.add(id(current))
        frames.append(type(current).__qualname__)
        frames.extend(f"{frame.filename}:{frame.lineno} in {frame.name}"
            for frame in traceback.extract_tb(current.__traceback__))
        current = current.__cause__ or (None if current.__suppress_context__ else current.__context__)
    stack = "\n".join(frames)
    effect = "startup-aborted" if operation == "startup-load" else "permissions-suspended"
    record = _logger.makeRecord(_logger.name, logging.ERROR, __file__, 0,
        "Settings failed operation=%s path=%s field=%s source=%s effect=%s exceptionType=%s\n%s",
        (operation, str(_project_config_path()), field, source or {}, effect, type(error).__qualname__, stack), None,
        extra={"diagnostic_scope": scope, "diagnostic_fingerprint": operation + "|" + field + "|" + stack,
               "upilot_exception": True})
    if _diagnostics.filter(record):
        _emit_diagnostic(record)


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate project configuration property.")
        result[key] = value
    return result


class ProjectSettingsError(ValueError):
    def __init__(self, field: str):
        self.field = field
        super().__init__("Invalid project configuration field: " + field)


def _parse_project_document(content: str) -> dict[str, Any]:
    def reject_constant(_value):
        raise ProjectSettingsError("document")
    parsed = json.loads(content, object_pairs_hook=_unique_object, parse_constant=reject_constant)
    if not isinstance(parsed, dict):
        raise ValueError("Project configuration must be an object.")
    return parsed


def _read_project_document(path: Path) -> tuple[dict[str, Any], str]:
    try:
        content = path.read_bytes()
    except FileNotFoundError:
        return {}, "missing"
    return _parse_project_document(content.decode("utf-8-sig")), hashlib.sha256(content).hexdigest()


def load_config() -> UPilotConfig:
    try:
        raw, _ = _read_project_document(_project_config_path())
        return _config_from_raw(raw)
    except (OSError, ValueError, TypeError) as error:
        _report_settings_failure("startup-load", error, scope="project-settings-load")
        raise


def _config_from_raw(raw: dict[str, Any]) -> UPilotConfig:
    for name in ("mcp", "cache", "safety", "outputs"):
        if name in raw and not isinstance(raw[name], dict):
            raise ProjectSettingsError(name)
    mcp = raw.get("mcp") if isinstance(raw.get("mcp"), dict) else {}
    cache = raw.get("cache") if isinstance(raw.get("cache"), dict) else {}
    safety = raw.get("safety") if isinstance(raw.get("safety"), dict) else {}
    outputs_config = raw.get("outputs") if isinstance(raw.get("outputs"), dict) else {}
    log_level = outputs_config.get("logLevel", "Info")
    if not isinstance(log_level, str) or log_level.upper() not in LOG_LEVELS:
        raise ProjectSettingsError("outputs.logLevel")
    for section, values, names in (("mcp", mcp, ("httpPort", "wsPort")),
            ("cache", cache, ("contextStaleMs",)), ("", raw, ("schemaVersion",))):
        for name in names:
            if name in values and type(values[name]) is not int:
                raise ProjectSettingsError((section + "." if section else "") + name)
    for name in ("httpHost", "wsHost"):
        if name in mcp and not isinstance(mcp[name], str):
            raise ProjectSettingsError("mcp." + name)
    for name in ("httpPort", "wsPort"):
        if name in mcp and not 1 <= mcp[name] <= 65535:
            raise ProjectSettingsError("mcp." + name)
    approved = safety.get("writeAccessApproved", True)
    if type(approved) is not bool:
        raise ProjectSettingsError("safety.writeAccessApproved")
    days = outputs_config.get("retentionDays", DEFAULT_RETENTION_DAYS)
    days = days if type(days) is int and 1 <= days <= MAX_RETENTION_DAYS else DEFAULT_RETENTION_DAYS

    def env_int(name: str, fallback: int) -> int:
        value = os.getenv(name, "").strip()
        if not value:
            return fallback
        try:
            return int(value)
        except ValueError:
            return fallback

    return UPilotConfig(
        schema_version=int(raw.get("schemaVersion") or 2),
        http_host=os.getenv("UPILOT_HTTP_HOST", str(mcp.get("httpHost") or "127.0.0.1")),
        http_port=env_int("UPILOT_HTTP_PORT", int(mcp.get("httpPort") or 8011)),
        ws_host=os.getenv("UPILOT_HOST", str(mcp.get("wsHost") or "127.0.0.1")),
        ws_port=env_int("UPILOT_PORT", int(mcp.get("wsPort") or 8765)),
        context_stale_ms=max(250, int(cache.get("contextStaleMs") or EDITOR_CONTEXT_STALE_MS)),
        output_retention_days=days,
        output_log_level=log_level.upper(),
        write_access_approved=approved,
    )


CONFIG = load_config()
# General Server outputs keep the value from this process start. Unbound Flow
# requests can read the latest verified project snapshot separately.
SERVER_LOG_LEVEL = CONFIG.output_log_level
_CONFIG_LOCK = threading.Lock()
_CONFIG_LAST_DISK_HASH = ""
_CONFIG_LAST_LOADED_AT = int(time.time() * 1000)
_CONFIG_LOAD_ERROR = ""
_CONFIG_RAW_CACHE: dict[str, Any] = {}
_CONFIG_RAW_CACHE_KEY: tuple[str, str] | None = None
_CONFIG_STATUS_SNAPSHOT: dict[str, Any] = {}
_CONFIG_FAILURE_SCOPE = ""


def _runtime_config_hash(config: UPilotConfig) -> str:
    payload = {name: getattr(config, name) for name in config.__slots__}
    return hashlib.sha256(
        json.dumps(payload, sort_keys=True, separators=(",", ":")).encode("utf-8")
    ).hexdigest()


def _suspend_settings_permissions() -> None:
    # Keep the last non-permission values for diagnosis; invalid settings cannot grant new effects.
    CONFIG.write_access_approved = False
    CONFIG.unsaved_scene_policy = "block"
    CONFIG.automation_authorization_scopes = ()
    CONFIG.automation_authorization_catalog_hash = ""
    CONFIG.automation_authorization_scope_version = 0
    CONFIG.automation_authorization_approved_at_utc = ""
    CONFIG.ai_queue_cleanup_allowed = False


def refresh_config_if_changed(force: bool = False) -> dict[str, Any]:
    """Return memory, or explicitly reload safe fields when force=True."""
    global _CONFIG_LAST_DISK_HASH, _CONFIG_LAST_LOADED_AT, _CONFIG_LOAD_ERROR
    global _CONFIG_RAW_CACHE, _CONFIG_RAW_CACHE_KEY, _CONFIG_STATUS_SNAPSHOT, _CONFIG_FAILURE_SCOPE
    # Queries never read, repair or republish configuration.
    with _CONFIG_LOCK:
        if not force:
            return copy.deepcopy(_CONFIG_STATUS_SNAPSHOT)
    path = _project_config_path()
    with _CONFIG_LOCK:
        disk_hash = _CONFIG_LAST_DISK_HASH
        disk_config = CONFIG
        try:
            raw, disk_hash = _read_project_document(path)
            disk_config = _config_from_raw(raw)
            _CONFIG_RAW_CACHE = raw
            _CONFIG_RAW_CACHE_KEY = (str(path), disk_hash)
            for name in ("context_stale_ms", "output_retention_days", "output_log_level", "write_access_approved"):
                setattr(CONFIG, name, getattr(disk_config, name))
            _CONFIG_LAST_DISK_HASH = disk_hash
            _CONFIG_LAST_LOADED_AT = int(time.time() * 1000)
            _CONFIG_LOAD_ERROR = ""
            _diagnostics.flush("project-settings-load")
            if _CONFIG_FAILURE_SCOPE:
                _diagnostics.flush(_CONFIG_FAILURE_SCOPE)
                _CONFIG_FAILURE_SCOPE = ""
        except (OSError, ValueError, TypeError) as error:
            _CONFIG_LOAD_ERROR = "PROJECT_SETTINGS_INVALID:" + type(error).__qualname__
            _suspend_settings_permissions()
            _report_settings_failure("explicit-reload", error, scope="project-settings-load")

        # The shared user document changes independently of the project hash.
        scene_policy = read_scene_policy()
        CONFIG.unsaved_scene_policy = scene_policy.policy
        authorization = read_agent_authorization()
        CONFIG.automation_authorization_scopes = authorization.scopes
        CONFIG.automation_authorization_catalog_hash = authorization.catalog_hash
        CONFIG.automation_authorization_scope_version = authorization.scope_version
        CONFIG.automation_authorization_approved_at_utc = authorization.approved_at_utc
        CONFIG.automation_authorization_source = authorization.source
        CONFIG.automation_authorization_path = authorization.path
        CONFIG.ai_queue_cleanup_allowed = authorization.ai_queue_cleanup_allowed
        CONFIG.service_operation_timeout_seconds = read_service_operation_timeout_seconds()
        CONFIG.package_update_recovery_timeout_seconds = read_package_update_recovery_timeout_seconds()

        restart_fields = ("http_host", "http_port", "ws_host", "ws_port")
        changed_restart_fields = [
            field for field in restart_fields
            if getattr(disk_config, field) != getattr(CONFIG, field)
        ]
        restart_required = bool(changed_restart_fields)
        _CONFIG_STATUS_SNAPSHOT = {
            "configPath": str(path),
            "diskConfigHash": disk_hash,
            "runtimeConfigHash": _runtime_config_hash(CONFIG),
            "configLastLoadedAt": _CONFIG_LAST_LOADED_AT,
            "diskConfigChanged": restart_required or bool(_CONFIG_LOAD_ERROR),
            "restartRequired": restart_required,
            "restartFields": changed_restart_fields,
            "configLoadError": _CONFIG_LOAD_ERROR,
            "projectSettingsValid": not bool(_CONFIG_LOAD_ERROR),
            "writeAccessApproved": CONFIG.write_access_approved,
            "unsavedScenePolicy": CONFIG.unsaved_scene_policy,
            "unsavedScenePolicySource": scene_policy.source,
            "unsavedScenePolicyPath": scene_policy.path,
            "automationAuthorization": {**authorization_status(CONFIG.automation_authorization_scopes, CONFIG.automation_authorization_catalog_hash, CONFIG.automation_authorization_scope_version),
                "approvedAtUtc": authorization.approved_at_utc, "source": authorization.source, "path": authorization.path},
        }

        return copy.deepcopy(_CONFIG_STATUS_SNAPSHOT)



def apply_bridge_settings(snapshot: dict, *, source: dict | None = None) -> bool:
    """Apply only a live, ordered, authenticated Bridge context's non-secret settings.

    StateStore checks the context identity/sequence before calling this function.
    Endpoint changes remain diagnostic; they never change the listener or lifecycle.
    """
    global _CONFIG_LAST_LOADED_AT, _CONFIG_RAW_CACHE, _CONFIG_LOAD_ERROR, _CONFIG_FAILURE_SCOPE
    source = {name: (source or {}).get(name) for name in ("sessionId", "producerEpoch", "snapshotId", "sequence")}
    scope = "bridge-settings|" + str(source.get("sessionId")) + "|" + str(source.get("producerEpoch"))
    field = "version"
    try:
        if not isinstance(snapshot, dict) or type(snapshot.get("version")) is not int or snapshot["version"] != 1:
            raise ValueError("Unsupported runtime settings version.")
        field = "projectSettingsValid"
        if snapshot.get("projectSettingsValid", True) is not True:
            raise ValueError("Unity project settings are unavailable.")
        field = "userSettingsJson"
        user = json.loads(snapshot["userSettingsJson"], object_pairs_hook=_unique_object)
        field = "projectSettingsJson"
        project = _parse_project_document(snapshot["projectSettingsJson"])
        if not isinstance(user, dict) or not isinstance(project, dict):
            raise ValueError("Expected settings objects.")
        field = "unsavedScenePolicy"
        policy = user["unsavedScenePolicy"]
        if policy not in ("block", "autoSave", "ignore"):
            raise ValueError("Invalid scene policy.")
        field = "agentAuthorization"
        queue = user["aiQueueCleanupAllowed"]
        authorization = user["agentAuthorization"]
        scopes = authorization["automationAuthorizationScopes"]
        if type(queue) is not bool or not isinstance(scopes, list) or any(not isinstance(v, str) for v in scopes):
            raise ValueError("Invalid authorization settings.")
        if len(set(scopes)) != len(scopes):
            raise ValueError("Duplicate authorization scopes.")
        for name in ("automationAuthorizationCatalogHash", "automationAuthorizationApprovedAtUtc"):
            if not isinstance(authorization[name], str):
                raise ValueError("Invalid authorization metadata.")
        if type(authorization["automationAuthorizationScopeVersion"]) is not int or authorization["automationAuthorizationScopeVersion"] < 0:
            raise ValueError("Invalid authorization version.")
        field = "operationTimeouts"
        service_timeout = user["serviceOperationTimeoutSeconds"]
        update_timeout = user["packageUpdateRecoveryTimeoutSeconds"]
        if type(service_timeout) is not int or not 30 <= service_timeout <= 600 or type(update_timeout) is not int or not 30 <= update_timeout <= 3600:
            raise ValueError("Invalid operation timeout.")
        field = "userSettingsPath"
        path = snapshot["userSettingsPath"]
        if not isinstance(path, str):
            raise ValueError("Invalid settings path.")
        field = "projectSettings"
        desired = _config_from_raw(project)
    except (KeyError, TypeError, ValueError) as error:
        field = getattr(error, "field", field)
        with _CONFIG_LOCK:
            _CONFIG_FAILURE_SCOPE = scope
            _CONFIG_LOAD_ERROR = "BRIDGE_SETTINGS_INVALID:" + field + ":" + type(error).__qualname__
            _suspend_settings_permissions()
            _CONFIG_STATUS_SNAPSHOT.update(
                runtimeSettingsApplied=False, runtimeSettingsObservation={**source, "applied": False,
                    "errorCode": "BRIDGE_SETTINGS_INVALID", "failedField": field, "observedAt": int(time.time() * 1000)},
                projectSettingsValid=False, configLoadError=_CONFIG_LOAD_ERROR,
                configSource="bridge-memory-rejected", diskConfigChanged=True,
                writeAccessApproved=False, unsavedScenePolicy="block", runtimeConfigHash=_runtime_config_hash(CONFIG),
                automationAuthorization={**authorization_status((), "", 0), "source": "invalid-settings"})
        _report_settings_failure("bridge-apply", error, scope=scope, source=source, field=field)
        return False
    with _CONFIG_LOCK:
        recovering = bool(_CONFIG_LOAD_ERROR)
        recovery_scope = _CONFIG_FAILURE_SCOPE
        _CONFIG_FAILURE_SCOPE = ""
        changed = (_CONFIG_RAW_CACHE != project or CONFIG.unsaved_scene_policy != policy
            or CONFIG.service_operation_timeout_seconds != service_timeout
            or CONFIG.package_update_recovery_timeout_seconds != update_timeout
            or CONFIG.automation_authorization_scopes != tuple(scopes) or CONFIG.ai_queue_cleanup_allowed != queue)
        CONFIG.unsaved_scene_policy = policy
        CONFIG.ai_queue_cleanup_allowed = queue
        CONFIG.automation_authorization_scopes = tuple(scopes)
        CONFIG.automation_authorization_catalog_hash = authorization["automationAuthorizationCatalogHash"]
        CONFIG.automation_authorization_scope_version = authorization["automationAuthorizationScopeVersion"]
        CONFIG.automation_authorization_approved_at_utc = authorization["automationAuthorizationApprovedAtUtc"]
        CONFIG.automation_authorization_source = "user-settings"
        CONFIG.automation_authorization_path = path
        CONFIG.service_operation_timeout_seconds = service_timeout
        CONFIG.package_update_recovery_timeout_seconds = update_timeout
        for name in ("context_stale_ms", "output_retention_days", "output_log_level", "write_access_approved"):
            setattr(CONFIG, name, getattr(desired, name))
        _CONFIG_RAW_CACHE = project
        _CONFIG_LAST_LOADED_AT = int(time.time() * 1000)
        _CONFIG_LOAD_ERROR = ""
        restart_fields = [name for name in ("http_host", "http_port", "ws_host", "ws_port") if getattr(CONFIG, name) != getattr(desired, name)]
        _CONFIG_STATUS_SNAPSHOT.update(
            configSource="bridge-memory", configLastLoadedAt=_CONFIG_LAST_LOADED_AT,
            runtimeConfigHash=_runtime_config_hash(CONFIG), writeAccessApproved=CONFIG.write_access_approved,
            unsavedScenePolicy=policy, unsavedScenePolicySource="user-settings", unsavedScenePolicyPath=path,
            restartRequired=bool(restart_fields), restartFields=restart_fields, configLoadError="",
            projectSettingsValid=True, runtimeSettingsApplied=True,
            runtimeSettingsObservation={**source, "applied": True, "errorCode": "", "observedAt": _CONFIG_LAST_LOADED_AT},
            diskConfigChanged=bool(restart_fields),
            automationAuthorization={**authorization_status(CONFIG.automation_authorization_scopes,
                CONFIG.automation_authorization_catalog_hash, CONFIG.automation_authorization_scope_version),
                "approvedAtUtc": CONFIG.automation_authorization_approved_at_utc, "source": "user-settings", "path": path})
    if recovering:
        _diagnostics.flush(recovery_scope or scope)
        _diagnostics.flush("project-settings-load")
    if recovering or changed:
        _logger.info("Runtime settings published source=bridge-memory snapshotId=%s recovered=%s scenePolicy=%s",
            source.get("snapshotId"), recovering, policy)
    return True


def config_status_snapshot() -> dict[str, Any]:
    """Read the last explicit config observation without loading or applying disk changes."""
    with _CONFIG_LOCK:
        return copy.deepcopy(_CONFIG_STATUS_SNAPSHOT)


refresh_config_if_changed(force=True)


def diagnose_client_configs(project_root: Path | None = None) -> dict[str, Any]:
    root = (project_root or Path.cwd()).resolve()
    registrations: list[dict[str, Any]] = []
    issues: list[dict[str, str]] = []

    codex_path = root / ".codex" / "config.toml"
    if codex_path.is_file():
        try:
            parsed = tomllib.loads(codex_path.read_text(encoding="utf-8-sig"))
            servers = parsed.get("mcp_servers", {}) if isinstance(parsed, dict) else {}
            if isinstance(servers, dict):
                for name, value in servers.items():
                    if not isinstance(value, dict):
                        continue
                    registrations.append({
                        "client": "codex",
                        "file": str(codex_path),
                        "name": str(name),
                        "transport": str(value.get("transport") or ""),
                        "url": str(value.get("url") or ""),
                        "command": str(value.get("command") or ""),
                        "args": value.get("args") if isinstance(value.get("args"), list) else [],
                        "timeoutS": value.get("tool_timeout_sec"),
                    })
        except (OSError, ValueError) as exc:
            issues.append({"code": "CLIENT_CONFIG_PARSE_ERROR", "message": f"{codex_path}: {exc}"})

    for client, relative in (
        ("generic", ".mcp.json"),
        ("cursor", ".cursor/mcp.json"),
        ("vscode", ".vscode/mcp.json"),
    ):
        path = root / relative
        if not path.is_file():
            continue
        try:
            parsed = json.loads(path.read_text(encoding="utf-8-sig"))
            servers: dict[str, Any] = {}
            if isinstance(parsed, dict):
                for key in ("mcpServers", "servers"):
                    candidate = parsed.get(key)
                    if isinstance(candidate, dict):
                        servers.update(candidate)
            if isinstance(servers, dict):
                for name, value in servers.items():
                    if not isinstance(value, dict):
                        continue
                    registrations.append({
                        "client": client,
                        "file": str(path),
                        "name": str(name),
                        "transport": str(value.get("transport") or value.get("type") or ""),
                        "url": str(value.get("url") or value.get("serverUrl") or ""),
                        "command": str(value.get("command") or ""),
                        "args": value.get("args") if isinstance(value.get("args"), list) else [],
                        "timeoutS": value.get("timeout") or value.get("tool_timeout_sec"),
                    })
        except (OSError, ValueError) as exc:
            issues.append({"code": "CLIENT_CONFIG_PARSE_ERROR", "message": f"{path}: {exc}"})

    expected_url = f"http://127.0.0.1:{CONFIG.http_port}/mcp"
    expected_normalized = expected_url.lower().rstrip("/")
    by_client_and_url: dict[tuple[str, str], list[str]] = {}
    for item in registrations:
        url = str(item.get("url") or "").strip().lower().rstrip("/")
        name = str(item.get("name") or "")
        command = str(item.get("command") or "")
        args = item.get("args") if isinstance(item.get("args"), list) else []
        transport = str(item.get("transport") or "").strip().lower()
        identity = " ".join([name, url, command, *[str(arg) for arg in args]]).lower()
        parsed_url = urlparse(url) if url else None
        try:
            url_port = parsed_url.port if parsed_url else None
        except ValueError:
            url_port = None
        is_upilot = (
            "upilot" in identity
            or url_port in {CONFIG.http_port, CONFIG.ws_port}
            and parsed_url is not None
            and parsed_url.hostname in {"127.0.0.1", "localhost", "::1"}
        )
        item["isUpilot"] = is_upilot
        if not is_upilot:
            continue

        process_config = bool(command or args) or transport in {"stdio", "process", "command"}
        if process_config:
            bridge_port_arg = any(
                str(arg) == str(CONFIG.ws_port) or str(arg).endswith(f"={CONFIG.ws_port}")
                for arg in args
            )
            detail = " It also exposes the internal Unity Bridge port." if bridge_port_arg else ""
            issues.append({
                "code": "NON_HTTP_UPILOT_TRANSPORT",
                "message": (
                    f"{item['client']}:{item['name']} uses a command/process MCP registration.{detail} "
                    "Third-party AI clients must use Streamable HTTP only."
                ),
                "nextAction": f"Replace it with url = \"{expected_url}\" and remove command, args, and stdio transport settings.",
            })

        if not url:
            continue
        client = str(item.get("client") or "unknown")
        by_client_and_url.setdefault((client, url), []).append(str(item["name"]))
        if parsed_url and (parsed_url.scheme in {"ws", "wss"} or url_port == CONFIG.ws_port):
            issues.append({
                "code": "INTERNAL_BRIDGE_PORT_USED",
                "message": f"{item['client']}:{item['name']} points to an internal WebSocket port: {item['url']}",
                "nextAction": f"Use the public MCP endpoint {expected_url} instead.",
            })

        valid_http_shape = bool(
            parsed_url
            and parsed_url.scheme in {"http", "https"}
            and parsed_url.hostname in {"127.0.0.1", "localhost", "::1"}
            and parsed_url.path.rstrip("/") == "/mcp"
        )
        primary_registration = name.strip().lower() == "upilot"
        endpoint_mismatch = not valid_http_shape or (
            primary_registration and url != expected_normalized
        )
        if endpoint_mismatch:
            issues.append({
                "code": "MCP_HTTP_ENDPOINT_MISMATCH",
                "message": f"{item['client']}:{item['name']} should use {expected_url}",
                "nextAction": "Use an HTTP /mcp URL. For concurrent projects, give each project a distinct MCP name and HTTP port.",
            })
        timeout = item.get("timeoutS")
        if isinstance(timeout, (int, float)) and timeout < 120:
            issues.append({
                "code": "CLIENT_TIMEOUT_TOO_LOW",
                "message": f"{item['client']}:{item['name']} timeout is {timeout}s; use at least 120s for Unity operations",
                "nextAction": "Set the client tool timeout to at least 120 seconds; 300 seconds is recommended.",
            })

    for (client, url), names in by_client_and_url.items():
        if len(names) > 1:
            issues.append({
                "code": "DUPLICATE_MCP_ENDPOINT",
                "message": f"{client} registers endpoint {url} multiple times: {', '.join(names)}",
                "nextAction": "Keep one registration per client and endpoint.",
            })

    return {
        "projectRoot": str(root),
        "expectedEndpoint": expected_url,
        "registrations": registrations,
        "issues": issues,
        "ok": not issues,
    }
