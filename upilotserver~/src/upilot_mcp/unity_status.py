"""Read-only Unity status projection. Only UStatusService produces these facts."""
from __future__ import annotations

from typing import Any
from copy import deepcopy

STATUS_NAMES = (
    'Unknown',
    'EditMode',
    'EnteringPlayMode',
    'Playing',
    'Paused',
    'ExitingPlayMode',
    'UpdatingAssets',
    'Compiling',
    'Reloading',
    'CompileReloading',
    'PlayModeReloading',
    'Quitting',
    'EditModeIdle',
    'EditModeCompileUnverified',
    'EditModeCompileQueued',
    'EditModeCompiling',
    'EditModeCompilerFinished',
    'EditModeCompileVerifying',
    'EditModeCompileFailed',
    'EditModeCompileVerificationFailed',
    'EditModeUpdatingAssets',
    'EditModePausedIdle',
    'EditModePausedCompileUnverified',
    'EditModePausedCompileQueued',
    'EditModePausedCompiling',
    'EditModePausedCompilerFinished',
    'EditModePausedCompileVerifying',
    'EditModePausedCompileFailed',
    'EditModePausedCompileVerificationFailed',
    'EditModePausedUpdatingAssets',
    'PlayModeIdle',
    'PlayModeCompileUnverified',
    'PlayModeCompileQueued',
    'PlayModeCompiling',
    'PlayModeCompilerFinished',
    'PlayModeCompileVerifying',
    'PlayModeCompileFailed',
    'PlayModeCompileVerificationFailed',
    'PlayModeUpdatingAssets',
    'PlayModeCompileDeferred',
    'PlayModePausedIdle',
    'PlayModePausedCompileUnverified',
    'PlayModePausedCompileQueued',
    'PlayModePausedCompiling',
    'PlayModePausedCompilerFinished',
    'PlayModePausedCompileVerifying',
    'PlayModePausedCompileFailed',
    'PlayModePausedCompileVerificationFailed',
    'PlayModePausedUpdatingAssets',
    'PlayModePausedCompileDeferred',
    'BuildingPlayer',
    'EditModeCompileReloadPending',
    'EditModePausedCompileReloadPending',
    'PlayModeCompileReloadPending',
    'PlayModePausedCompileReloadPending',
    'DomainReloading',
    'CompileDomainReloading',
    'PlayModeDomainReloading',
)

V3_STATUSES = frozenset({0, 2, 5, 11, 12, 15, 18, 20, 21, 24, 27, 29, 30, 33, 36, 38,
                        39, 40, 43, 46, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57})

RELOAD_STATUSES = frozenset({"Reloading", "CompileReloading", "PlayModeReloading", "DomainReloading", "CompileDomainReloading", "PlayModeDomainReloading"})


def read_unity_status(payload: dict[str, Any]) -> dict[str, Any] | None:
    """Compatibility API; callers needing rejection evidence use parse_unity_status."""
    return parse_unity_status(payload)[0]


def parse_unity_status(payload: dict[str, Any]) -> tuple[dict[str, Any] | None, dict[str, Any] | None]:
    """Return safe field-level evidence without copying rejected payload values."""
    unified = "uStatusSnapshot" in payload
    source = "uStatusSnapshot" if unified else "unityState"
    value = payload.get(source)
    version = value.get("version") if isinstance(value, dict) else None
    supported = (2, 3) if unified else (1,)

    def reject(reason: str, field: str):
        return None, {"code": "UNITY_STATUS_REJECTED", "reason": reason, "source": source,
                      "field": field, "receivedVersion": version if type(version) is int else None,
                      "supportedVersions": list(supported)}

    if not isinstance(value, dict):
        return reject("snapshot_missing_or_invalid", source)
    if value.get("kind") != "unity-status":
        return reject("invalid_kind", "kind")
    if type(version) is not int or version not in supported:
        return reject("unsupported_version", "version")
    status = value.get("status")
    if type(status) is not int or not 0 <= status < (len(STATUS_NAMES) if version == 3 else 51 if version == 2 else 12):
        return reject("invalid_status", "status")
    if version == 3 and status not in V3_STATUSES:
        return reject("retired_status", "status")
    if unified and status in (1, 3, 4, 6, 7):
        return reject("retired_status", "status")
    if payload.get("uStatusName" if unified else "uStatus") != STATUS_NAMES[status]:
        return reject("status_name_mismatch", "uStatusName" if unified else "uStatus")
    for name in ("processId", "processCreatedAt", "sequence", "observedAt", "domainGeneration"):
        if type(value.get(name)) is not int or value[name] <= 0:
            return reject("invalid_positive_integer", name)
    for name in ("projectPath", "producerEpoch"):
        if not isinstance(value.get(name), str) or not value[name].strip():
            return reject("invalid_nonempty_string", name)
    for name in ("isPlaying", "isPaused", "isUpdating", "unityIsCompiling", "compilerRunning", "reloadPending"):
        if type(value.get(name)) is not bool:
            return reject("invalid_boolean", name)
    if version == 3:
        for name in ("factsObserved", "scriptCompilationFailed", "nativeCompilerFactsAvailable", "compilationRequested", "scriptsCompiledSinceReload"):
            if type(value.get(name)) is not bool:
                return reject("invalid_boolean", name)
    for name in ("processId", "processCreatedAt"):
        if name in payload and payload[name] != value[name]:
            return reject("process_identity_mismatch", name)
    return deepcopy(value), None


def status_name(value: dict[str, Any] | None) -> str:
    return STATUS_NAMES[value["status"]] if value is not None else "Unknown"


def is_older(value: dict[str, Any], previous: dict[str, Any] | None) -> bool:
    return previous is not None and all(value[key] == previous[key] for key in (
        "projectPath", "processId", "processCreatedAt", "producerEpoch"
    )) and value["sequence"] < previous["sequence"]


def execution_block(value: dict[str, Any]) -> str:
    """Label a committed status; never reconstruct it from mode/compile records."""
    name = status_name(value)
    suffixes = {
        "CompileUnverified": "CompileEvidenceUnknown",
        "CompileQueued": "CompilationQueued",
        "CompileDeferred": "CompileDeferred",
        "Compiling": "CompilationInProgress",
        "CompilerFinished": "CompileVerificationPending",
        "CompileReloadPending": "DomainReloadPending",
        "CompileVerifying": "CompileVerificationPending",
        "CompileFailed": "CompileErrors",
        "CompileVerificationFailed": "CompileVerificationFailed",
    }
    if name in ("EditModeIdle", "EditModePausedIdle", "PlayModeIdle", "PlayModePausedIdle"):
        return ""
    return next((reason for suffix, reason in suffixes.items() if name.endswith(suffix)), "Unity" + name)
