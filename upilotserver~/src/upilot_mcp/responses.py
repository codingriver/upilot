from __future__ import annotations

from .models import ToolError, ToolResponse
from .protocol import now_ms


def summary_context(context: dict) -> dict:
    """Project existing facts without refreshing them or inferring readiness."""
    keep = {
        "connected", "unityConnected", "serverReady", "ready", "status", "blocked", "blockedReason", "nextAction",
        "authoritative", "source", "isStale", "updatedAt", "contextUpdatedAt", "ageMs", "timestamp",
        "projectId", "projectPath", "processId", "processCreatedAt", "sessionId", "serverLifecycleId", "producerEpoch",
        "sequence", "snapshotId", "domainGeneration", "lastHeartbeatAt", "uStatus", "playModeState",
        "isPlaying", "isPaused", "isCompiling", "isUpdating", "activeScene", "compileStatus", "compilePhase",
        "compileRequestId", "compileOperationId", "compileErrorCount", "compileWarningCount", "writeBatchId",
        "writeBatchCreatedAt", "compileOwnerWriteBatchId", "compileMemberWriteBatchIds", "lastCompileVerifiedAt",
        "terminal", "verificationPending", "errorsVerified", "correlationVerified",
        "compileEvidenceUnavailableReason", "flowDeadline", "flowDeadlineObservation", "flowReset",
        "businessAdmissionOpen", "maintenanceOwnerId", "maintenanceKind", "maintenanceDeadlineAtUtcMs",
    }
    result = {key: value for key, value in context.items() if key in keep}
    result["detailLevel"] = "summary"
    result["omittedFields"] = sorted(set(context) - keep)
    return result


def ok(
    request_id: str,
    data: dict,
    *,
    context: dict | None = None,
    timing: dict | None = None,
) -> ToolResponse:
    return ToolResponse(
        ok=True,
        data=data,
        error=None,
        request_id=request_id,
        timestamp=now_ms(),
        context=context,
        timing=timing,
    )


def fail(
    request_id: str,
    code: str,
    message: str,
    detail: dict | None = None,
    *,
    context: dict | None = None,
    timing: dict | None = None,
) -> ToolResponse:
    return ToolResponse(
        ok=False,
        data=None,
        error=ToolError(code=code, message=message, detail=detail or {}),
        request_id=request_id,
        timestamp=now_ms(),
        context=context,
        timing=timing,
    )
