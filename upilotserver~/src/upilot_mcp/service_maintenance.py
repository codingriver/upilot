"""Read-only maintenance authorization, shared defaults and Unity-owned journal."""
from __future__ import annotations

import json
import os
import time
from pathlib import Path

from .output_paths import MAINTENANCE_STATE, state_read_path


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON field: {key}")
        result[key] = value
    return result


def same_path(left: object, right: object) -> bool:
    if not isinstance(left, (str, Path)) or not isinstance(right, (str, Path)) or not str(left) or not str(right):
        return False
    try:
        return os.path.normcase(os.path.abspath(left)) == os.path.normcase(os.path.abspath(right))
    except (OSError, ValueError):
        return False


def capture_summary(project: Path | None, session=None, *, now_ms: int | None = None) -> dict:
    from .config import CONFIG, config_status_snapshot, configured_project_root

    if project is not None and not same_path(project, configured_project_root()):
        project = None
    result = {
        "effectiveApproved": False,
        "restartTimeoutSeconds": CONFIG.service_operation_timeout_seconds,
        "configError": "", "unavailableReason": "PROJECT_IDENTITY_UNAVAILABLE",
        "nextAction": "Verify the configured project and its authenticated Bridge session.",
        "recordStatus": "missing", "latest": None, "deadlineExceeded": False,
        "terminalConfirmed": False, "expectedMaintenanceId": "",
        "expectedProjectPath": str(project or ""), "expectedServerProcessId": os.getpid(),
        "expectedBridgeSessionId": str(getattr(session, "session_id", "") or ""),
    }
    if project is None:
        return result
    config = config_status_snapshot()
    if config.get("projectSettingsValid") is not True:
        result.update(configError=config.get("configLoadError", ""), unavailableReason="SERVICE_MAINTENANCE_CONFIG_INVALID",
                      nextAction="Repair the invalid project settings before requesting maintenance.")
    elif same_path(getattr(session, "project_path", None), project) and result["expectedBridgeSessionId"]:
        result.update(effectiveApproved=True, unavailableReason="",
                      nextAction="Supply the current project, Server and Bridge identities for an explicit restart.")

    try:
        path = state_read_path(project, MAINTENANCE_STATE)
        if not path.exists():
            return result
        record = json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=_unique_object)
        if not isinstance(record, dict) or record.get("schemaVersion") != 1 or record.get("serviceOperationContract") != 2 or not record.get("maintenanceId"):
            raise ValueError("Invalid maintenance journal.")
        if not same_path(record.get("projectPath"), project):
            raise ValueError("Maintenance journal belongs to a different project.")
        if record.get("status") not in {"accepted", "running", "succeeded", "failed", "timed_out"}:
            raise ValueError("Invalid maintenance status.")
        record["restartMode"] = record.get("restartMode") or "hard"
        if record["restartMode"] not in {"hard", "soft"}:
            raise ValueError("Invalid maintenance restart mode.")
        deadline = record.get("deadlineAtUtcMs")
        accepted = record.get("acceptedAtUtcMs")
        if type(deadline) is not int or type(accepted) is not int or deadline <= accepted:
            raise ValueError("Invalid maintenance deadline.")
        result.update(recordStatus="current", latest=record, expectedMaintenanceId=record["maintenanceId"])
        result["terminalConfirmed"] = record.get("status") in {"succeeded", "failed", "timed_out"}
        current = int(time.time() * 1000) if now_ms is None else now_ms
        result["deadlineExceeded"] = current >= deadline and not result["terminalConfirmed"]
        result["elapsedMs"] = max(0, (record.get("endedAtUtcMs") or current) - accepted)
        result["remainingMs"] = max(0, deadline - current) if not result["terminalConfirmed"] else 0
        if result["deadlineExceeded"]:
            result["observationStatus"] = "deadline_exceeded_unconfirmed"
            result["nextAction"] = "Deadline exceeded but Unity has not confirmed a terminal result. Inspect service identity; do not replay."
    except (OSError, ValueError, TypeError, AttributeError) as ex:
        result.update(recordStatus="corrupt", effectiveApproved=False, recordError=str(ex)[:512],
                      unavailableReason="SERVICE_RESTART_RECOVERY_REQUIRED",
                      nextAction="Inspect the persisted maintenance record; do not replay or replace it automatically.")
    return result
