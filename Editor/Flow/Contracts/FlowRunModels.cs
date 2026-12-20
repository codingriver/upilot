using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    public enum FlowStepStatus { Running, Succeeded, SucceededWithWarnings, Skipped, Failed, Canceled, TimedOut }
    public enum FlowStepRestore { Unsupported, Restored }

    [Serializable]
    public sealed class FlowStepRecord
    {
        public string optionalScreenshotsJson = "[]";
        // Only a Failed Poll result sets this. Exceptions, timeouts, cleanup and evidence failures never do.
        public bool reportedBusinessFailure;
        public string pendingOutputsJson = "{}";
        public string outputsJson = "{}";
        public string outputsSha256 = "";
        public string boundInputsSha256 = "";
        public string boundInputSourcesSha256 = "";
        public bool outputsCommitted;
        public string boundInputsJson = "{}";
        public string boundInputSourcesJson = "{}";
        public bool inputsFrozen;
        public string instanceId;
        public string typeIdentity;
        public string stage = "Pending";
        public FlowStepStatus outcome;
        public FlowStepError error;
        public string checkpointJson = "{}";
        // First temporary admission refusal owns the original execution budget, including Reload.
        // Zero preserves the existing deadline for records that never waited for admission.
        public long admissionStartedAtUtcMs;
        public long startedAtUtcMs;
        public long cleanupStartedAtUtcMs;
        public long finishedAtUtcMs;
        public long executionLogCleanupFinishedAtUtcMs;
        public bool cancelSent;
        public bool gizmosEnableAttempted;
        public bool gizmosCloseAttempted;
        public string[] gizmosWindowIds = Array.Empty<string>();
        // Unknown is intentional for old records: absence is not release evidence.
        public string cleanupState = "Unknown";
        public string cleanupRecoveryError = "";
    }

    [Serializable]
    public sealed class FlowStepError
    {
        public string code = "";
        public string message = "";
        public string diagnostic = "";
    }

    [Serializable]
    public sealed class FlowStepDisposition
    {
        public string requestId, reason, runId, operationId, originalStatus, backupPath, backupSha256;
        public long disposedAtUtcMs, backupBytes;
        public bool originalTerminal;
    }

    [Serializable]
    public sealed class FlowStepRun
    {
        public int version = 1;
        // Optional Suite-owned absolute Case limit; zero preserves standalone Plan v1 behavior.
        // Original full Case reservation, including shutdown and framework evidence.
        public long caseDeadlineUtcMs;
        public long finallyDeadlineUtcMs;
        public string runId;
        public string operationId;
        public string editorIdentity;
        public string planHash;
        // Zero preserves both the plan hash and execution semantics of older records.
        public int gizmosPolicyVersion;
        public FlowGizmosState gizmosState;
        public FlowStepPlan plan;
        public List<FlowStepRecord> steps = new();
        public int cursor;
        public string stage = "Executing";
        public string status = "Running";
        public bool terminal;
        public bool cleanupPending;
        public bool recoveryRequired;
        public FlowStepDisposition disposition;
        public int cleanupTrackingVersion;
        public string recoveryBlockedReason = "";
        public string cleanupRecoveryRequestId = "";
        public string cleanupRecoveryState = "";
        public long cleanupRecoveryDeadlineUtcMs;
        public string resourceRecoveryError = "";
        public bool cancelRequested;
        // Zero preserves the ordinary lifecycle for existing stored runs.
        public long immediateStopRequestedAtUtcMs;
        // Empty outcomes and a zero marker keep historical records unknown, never implicitly verified.
        public long finallyFailureAtUtcMs;
        public long finallyCleanupDeadlineUtcMs;
        public string cleanupOutcome = "";
        public string[] unresolvedResources = Array.Empty<string>();
        public string reportOutcome = "";
        public string terminalCommitFailure = "", terminalPersistenceOutcome = "";
        // Set only by the existing evidence verification boundary; legacy records remain unknown.
        public string evidenceOutcome = "Unknown";
        public long compilationStartedAtUtcMs;
        public string compilationPhase = "";
        public string compilationInstanceId = "";
        public string compilationReportState = "";
        public long startedAtUtcMs;
        public long finishedAtUtcMs;
        public long finalizationDeadlineUtcMs;
        public string serviceLifecycleId;
        // Empty for legacy runs: historical tasks do not receive backfilled text logs.
        public string executionLogTimeZoneId = "";
        public FlowStepError error;
        public List<FlowStepError> secondaryErrors = new();
        public string sharedCheckpointJson = "{}";
        public FlowStepInputBinding[] inputBindings = Array.Empty<FlowStepInputBinding>();
        public string captureSessionId = "";
        public bool captureOwned;
        public bool captureStartIntent;
        public bool captureStopVerified;
        public long captureStartSequence;
        public long captureEndSequence = -1;
        public List<FlowLogInterval> intervals = new();
        public long intervalStartSequence;
        public FlowReportArtifact[] artifacts = Array.Empty<FlowReportArtifact>();
        public List<FlowReportArtifact> registeredArtifacts = new();
        public List<FlowSnapshotRecord> snapshots = new();
        public FlowReportLogSummary logSummary;
        public string reportCommitJson = "";
        public string reportDirectory;
    }

    [Serializable]
    public sealed class FlowStepSuiteRun
    {
        [System.Runtime.Serialization.OptionalField] public string logLevel;
        public int version = 1;
        // Missing historical values remain policy 0, readable but ineligible for active recovery.
        public int budgetPolicyVersion;
        // Zero means the original definition/input evidence was not recorded; never backfill history.
        public int acceptanceSnapshotContractVersion;
        public string acceptanceSnapshotOutcome = "Unknown";
        public FlowStepSuiteAcceptanceSnapshot acceptanceSnapshot;
        public string suiteRunId, operationId, serviceLifecycleId, editorIdentity;
        public string planHash;
        public FlowStepSuitePlan plan;
        public FlowStepSuiteCaseResult[] caseRuns = Array.Empty<FlowStepSuiteCaseResult>();
        public int cursor;
        public string status = "Running", stage = "BetweenCases";
        public bool terminal, cancelRequested;
        public long startedAtUtcMs, deadlineUtcMs, finishedAtUtcMs;
        public long reportDeadlineUtcMs;
        public bool storageWorkPending;
        public string storagePhase = "", storageCommitId = "", persistenceOutcome = "Pending";
        public bool childInitializationCompleted;
        public string pendingCompletionStatus = "", pendingCompletionCode = "", pendingCompletionDetail = "";
        public bool reportWorkPending;
        public bool caseVerificationWorkPending;
        public string errorCode = "", detail = "", reportDirectory = "", reportOutcome = "Pending";
        public string businessOutcome = "Pending", cleanupOutcome = "Pending", evidenceOutcome = "Pending";
        public FlowReportArtifact[] artifacts = Array.Empty<FlowReportArtifact>();
    }

    [Serializable]
    public sealed class FlowStepSuiteCaseResult
    {
        // Additive receipt: null = legacy (inspect original child), empty = isolated,
        // nonempty = exact native resource/callback preventing successor execution.
        [System.Runtime.Serialization.OptionalField] public string executionBlocker;
        // Committed diagnostics only; null preserves the shape of older checkpoints.
        [System.Runtime.Serialization.OptionalField] public FlowFailureAttribution[] faults;
        public string caseId, displayName, rowId, caseInstanceId, runId;
        public string status = "NotRun";
        public string originalStatus = "NotRun";
        public string businessOutcome = "Unknown";
        public bool expectedFailureMatched;
        public string errorCode = "", detail = "", reportDirectory = "", summarySha256 = "";
        public string cleanupOutcome = "Unknown", evidenceOutcome = "Unknown", reportOutcome = "Unknown";
        public long startedAtUtcMs, finishedAtUtcMs;
        public long deadlineUtcMs;
        public bool startIntent, startCommitted;
        public FlowReportArtifact[] artifacts = Array.Empty<FlowReportArtifact>();
    }

    [Serializable]
    public sealed class FlowSnapshotRecord
    {
        public string instanceId, evidenceKey, requestKey, arguments, snapshotId = "";
        public string status = "Running", errorCode = "", message = "";
        public string diagnostic = "";
        public long requestedAt, cancelRequestedAt;
        public bool cancelIntent, unresolved, recorded;
    }

    [Serializable]
    public sealed class FlowSuiteRunEnvelope
    {
        public int version = 1;
        public string commitId;
        public FlowStepSuiteRun suite;
        public FlowStepRun child;
    }
}
