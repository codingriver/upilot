"""Read the Unity-owned package update journal without recovering or dispatching work."""
from __future__ import annotations

import json
import re
import stat
from pathlib import Path
from uuid import UUID

from .output_paths import UPDATE_STATE, state_read_path
from .service_maintenance import same_path


class UpdateJournalError(ValueError):
    pass


def normalize_update_id(value: str) -> str:
    if not isinstance(value, str) or str(UUID(value)) != value.lower():
        raise ValueError("updateId must use UUID hyphen notation.")
    return value.lower()


def normalize_update_version(value: str) -> str:
    if not isinstance(value, str):
        raise ValueError("version must be a stable semantic version or an empty string.")
    normalized = value.strip()
    if normalized.startswith("v"):
        normalized = normalized[1:]
    if normalized and not re.fullmatch(r"(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)", normalized):
        raise ValueError("version must be a stable semantic version or an empty string.")
    return normalized


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise UpdateJournalError("Duplicate update journal field: " + key)
        result[key] = value
    return result


def read_update_record(project: Path, update_id: str) -> dict | None:
    """Missing is unknown; corrupt evidence is an error, never permission to replay."""
    identity = normalize_update_id(update_id)
    path = project
    try:
        relative = state_read_path(project, UPDATE_STATE / (identity + ".json")).relative_to(project)
        for part in relative.parts:
            path = path / part
            attributes = path.lstat()
            if stat.S_ISLNK(attributes.st_mode) or (
                getattr(attributes, "st_file_attributes", 0)
                & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
            ):
                raise UpdateJournalError("Update journal paths must not contain links or reparse points.")
        if not stat.S_ISREG(attributes.st_mode) or attributes.st_size > 1024 * 1024:
            raise UpdateJournalError("Invalid update journal file.")
        record = json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=_unique_object)
    except FileNotFoundError:
        return None
    except (OSError, ValueError, TypeError) as exc:
        raise UpdateJournalError("Cannot read the Unity-owned update journal.") from exc
    if not isinstance(record, dict):
        raise UpdateJournalError("Update journal must be an object.")
    if type(record.get("schemaVersion")) is not int or record["schemaVersion"] != 1:
        raise UpdateJournalError("Unsupported update journal schema.")
    # Match UPilotMcpUpdateJournal.Parse: v1 can only describe historical results.
    protocol = record.get("upilotUpdateProtocolVersion")
    legacy_terminal = protocol == 1 and record.get("status") in ("succeeded", "failed", "cancelled")
    if type(protocol) is not int or (protocol != 2 and not legacy_terminal):
        raise UpdateJournalError("Unsupported update journal protocol.")
    if record.get("updateId") != identity or not same_path(record.get("projectPath"), project):
        raise UpdateJournalError("Update journal identity or project does not match.")
    if record.get("status") not in {"accepted", "running", "succeeded", "failed", "cancelled"}:
        raise UpdateJournalError("Invalid update journal status.")
    if record.get("outcome") not in {"None", "Succeeded", "Failed", "Cancelled"}:
        raise UpdateJournalError("Invalid update journal outcome.")
    for field in ("operationId", "requestedVersion", "targetUpmVersion", "targetServerVersion", "targetGitCommit",
                  "oldBridgeSessionId", "phase", "errorCode", "error", "failurePhase", "nextAction",
                  "stopOperationId", "startOperationId"):
        if not isinstance(record.get(field), str):
            raise UpdateJournalError("Invalid update journal field: " + field)
    for field in ("unityProcessId", "unityProcessCreatedAt", "oldServerProcessId", "acceptedAtUtcMs", "deadlineAtUtcMs"):
        if type(record.get(field)) is not int or record[field] <= 0:
            raise UpdateJournalError("Invalid update journal field: " + field)
    if (record["deadlineAtUtcMs"] <= record["acceptedAtUtcMs"] or not record["oldBridgeSessionId"]
            or normalize_update_version(record["requestedVersion"]) != record["requestedVersion"]
            or type(record.get("upmDispatchAttempted")) is not bool):
        raise UpdateJournalError("Invalid update journal request or deadline.")
    return record
