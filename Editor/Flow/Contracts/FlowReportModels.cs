using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    // Only the chosen index is persisted; all labels and skipped actions derive from the frozen plan.
    [Serializable]
    public sealed class FlowPrepareSelection
    {
        public string nodeId;
        public int selected;
    }

    [Serializable]
    public sealed class FlowReportPrepare
    {
        public string sequenceId, matchedNodeId, entryNodeId;
        public string[] matched, notMatched, notChecked, skipped;
    }

    [Serializable]
    public sealed class FlowReportCreateRequest
    {
        public string outputDirectory;
        public string runId;
        public long startedAtUtcMs;
    }

    [Serializable]
    public sealed class FlowReportEvent
    {
        public int version = 1;
        public string runId;
        public long sequence = -1;
        public long timestampUtcMs;
        public string eventType;
        public string phaseId;
        public string caseId;
        public string outcome;
        public string detail;
    }

    [Serializable]
    public sealed class FlowReportPhase
    {
        public string id;
        public long startedAtUtcMs;
        public long finishedAtUtcMs;
        public string outcome;
        public string detail;
    }

    [Serializable]
    public sealed class FlowReportCase
    {
        [System.Runtime.Serialization.OptionalField] public string optionalScreenshotsJson;
        // Actual occurrence (not nodeId). Absent when this action was outside a verified capture.
        [System.Runtime.Serialization.OptionalField] public FlowCaptureRange captureRange;
        // Optional for legacy summaries; identifies the accepted native Action across loop occurrences.
        public string nodeId;
        public string id;
        public string stepId;
        // Frozen display text; absent in older reports.
        public string subtitle;
        public string phaseId;
        public string stage;
        public long startedAtUtcMs;
        public long cleanupStartedAtUtcMs;
        public long finishedAtUtcMs;
        public string outcome;
        [System.Runtime.Serialization.OptionalField] public string errorCode;
        public string cleanupState;
        // Optional evidence fields; historical summaries retain their original bytes and meaning.
        [System.Runtime.Serialization.OptionalField] public string arguments, checkpointJson, errorDiagnostic;
        [System.Runtime.Serialization.OptionalField] public string boundInputsJson, boundInputSourcesJson, boundInputsSha256, boundInputSourcesSha256;
        [System.Runtime.Serialization.OptionalField] public string outputsJson, outputsSha256;
        public bool outputsCommitted;
        [System.Runtime.Serialization.OptionalField] public string detail;
    }

    [Serializable]
    public sealed class FlowReportLogSummary
    {
        public string sessionId;
        public long fromSequenceInclusive;
        public long toSequenceExclusive;
        public bool policyValid;
        public bool passed;
        public bool evidenceComplete;
        public int totalCount;
        public int allowedCount;
        public int blockedCount;
        public int ignoredCount;
        public long lostRecordCount;
        public FlowReportLogSample[] blockingSamples = Array.Empty<FlowReportLogSample>();
        public int omittedBlockingCount;
        public FlowReportLogGroup[] blockingGroups = Array.Empty<FlowReportLogGroup>();
        public int omittedBlockingGroupCount;
        public FlowLogRuleSummary[] ruleSummaries = Array.Empty<FlowLogRuleSummary>();
        public int omittedRuleSummaryCount;
        public FlowDiagnostic[] diagnostics = Array.Empty<FlowDiagnostic>();
        public int omittedDiagnosticCount;
        public bool diagnosticsTextTruncated;
    }

    [Serializable]
    public sealed class FlowReportLogGroup
    {
        public FlowReportLogSample representative;
        public int count;
        public long firstSequence, lastSequence;
    }

    [Serializable]
    public sealed class FlowReportLogSample
    {
        public long sequence;
        public string level;
        public string instanceId;
        public string phaseId;
        public string ruleId;
        public string disposition;
        public string reason;
        public string fingerprint;
        public string message;
        public bool hasStackTrace;
        public bool textTruncated;
    }

    [Serializable]
    public sealed class FlowReportArtifactReference
    {
        public string kind;
        public string instanceId;
        public string path;
        public bool external;
        public long bytes;
        public string sha256;
        public string diagnostic;
    }

    [Serializable]
    public sealed class FlowReportSummary
    {
        // writerReceipt: trusted live writer + disk envelope, NOT a post-write payload hash.
        // fullReadback: full declared segment independently re-read. Missing = historical/unavailable.
        [System.Runtime.Serialization.OptionalField] public string captureVerificationMode;
        [System.Runtime.Serialization.OptionalField] public long captureFullReadbackBytes;
        [System.Runtime.Serialization.OptionalField] public string captureVerificationReason;
        // Logical bytes read in these distinct stages, excluding small envelope headers and external export.
        [System.Runtime.Serialization.OptionalField] public long captureRecoveryReadBytes, captureSealHashReadBytes, capturePolicyReadBytes;
        // Suite rows refer to this Case run; absolute offsets never span unrelated capture sessions.
        [System.Runtime.Serialization.OptionalField] public FlowCaptureRange captureRange;
        public int version = 1;
        public int exportVersion;
        public string runId;
        public string operationId;
        public long startedAtUtcMs;
        public long finishedAtUtcMs;
        public string outcome;
        public string failureSignature;
        // Absent historical dimensions are unknown, never inferred from the report file's existence.
        public string businessOutcome = "Unknown", cleanupOutcome = "Unknown", evidenceOutcome = "Unknown", reportOutcome = "Unknown";
        public string detail;
        [System.Runtime.Serialization.OptionalField] public FlowPerformanceSnapshot performance;
        [System.Runtime.Serialization.OptionalField] public string[] evaluatedPredicateNodeIds;
        public FlowReportPrepare[] prepare = Array.Empty<FlowReportPrepare>();
        public FlowReportPhase[] phases = Array.Empty<FlowReportPhase>();
        public FlowReportCase[] cases = Array.Empty<FlowReportCase>();
        public FlowReportLogSummary logSummary;
        public FlowGizmosState gizmos;
        public FlowReportCleanupSummary cleanup;
        public FlowReportArtifactReference[] artifacts = Array.Empty<FlowReportArtifactReference>();
    }

    [Serializable]
    public sealed class FlowReportArtifact
    {
        [System.Runtime.Serialization.OptionalField] public int referenceVersion;
        [System.Runtime.Serialization.OptionalField] public long offset;
        [System.Runtime.Serialization.OptionalField] public long firstLine, lastLine;
        [System.Runtime.Serialization.OptionalField] public string recordId, recordType, suiteRunId, runId, executionCommit;
        public string kind;
        public string instanceId;
        public string path;
        public string projectRelativePath;
        public long bytes;
        public string sha256;
    }

    [Serializable]
    public sealed class FlowGizmosObservation
    {
        public string phase, windowId, view, status, code, message;
        public bool desired, actualKnown, actual, changed;
    }

    [Serializable]
    public sealed class FlowGizmosState
    {
        public int policyVersion = 1;
        public bool initializationAttempted, initializationCompleted, finalCloseAttempted, finalCloseVerified;
        public List<FlowGizmosObservation> observations = new();
    }

    [Serializable]
    public sealed class FlowReportCleanupSummary
    {
        public int version = 1;
        public string frameworkReleaseOutcome;
        public string stepCleanupOutcome;
        // This records declared Finally execution, not proof that all business changes were undone.
        public string businessFinallyOutcome;
        public string[] unresolvedResources = Array.Empty<string>();
        public FlowReportCase[] finallyItems = Array.Empty<FlowReportCase>();
    }

    [Serializable]
    public sealed class FlowConsolePolicyDocument
        {
            public int version = 1;
            public string runId;
            public string sessionId;
            public long fromSequenceInclusive;
            public long toSequenceExclusive;
            public FlowLogPolicyResult policy;
        }
}
