using System;

namespace CodingRiver.UPilot.Flow
{
    // Explicit field-only persistence shapes. None is an execution, receipt or lifecycle authority.
    [Serializable]
    public sealed class FlowAcceptedPlanCheckpoint
    {
        public string canonicalJson, hashFormat, sha256, sourceJson, sourceMapJson;
        // Optional host-owned admission settings; absent historical runs retain block semantics.
        public string executionSettingsJson;
        // Admission input only; the owner stores the decision in executionSettingsJson.
        [NonSerialized] public bool omitJUnitForAdmission;
    }

    [Serializable]
    public sealed class FlowSuiteCheckpointV2
    {
        public int storageFormatVersion;
        public string commitId;
        public long revision;
        // Absent fields identify the old protocol=0 read-only shape, never executable work.
        public int phaseProtocolVersion;
        public FlowPauseCheckpoint pause;
        public FlowStepSuiteRun suite;
        // The parent owns the only accepted artifact; an active child refers to its hash.
        public FlowAcceptedPlanCheckpoint acceptedPlan;
        // Storage 3 keeps the accepted artifact in one immutable Suite manifest.
        public FlowEvidenceReference acceptedPlanRef;
        public FlowRunCheckpointV2 activeChild;
        // Present only in explicit parent protocol two. Initial declarations are not native ownership evidence.
        public FlowFixtureGroupCheckpoint[] fixtureGroups;
    }

    [Serializable]
    public sealed class FlowFixtureGroupCheckpoint
    {
        public string groupId, state, sharedStateJson;
        public long sharedStateRevision;
        // Protocol 3 only. Shared data and group state remain authoritative in this outer DTO.
        public FlowFixtureRuntimeCheckpoint runtime;
    }

    [Serializable]
    public sealed class FlowFixtureRuntimeCheckpoint
    {
        public string activationId, activePhaseTicketId, cleanupOutcome, errorCode, detail;
        public long acquireStartedAtUtcMs, acquireDeadlineUtcMs, releaseStartedAtUtcMs, releaseDeadlineUtcMs, nextPhaseOrdinal;
        public FlowResourceCheckpoint[] resources;
        public FlowFixtureEffectCheckpoint[] effects;
        public string[] unverifiedResourceIds;
    }

    [Serializable]
    public sealed class FlowFixtureEffectCheckpoint
    {
        public string ticketId, resourceId, operation, purpose, predecessorTicketId, intentCommitId;
        public long ordinal, intentRevision, deadlineUtcMs;
        public string payloadJson, state, observationJson, errorCode;
        public bool terminal, verified;
    }

    [Serializable]
    public sealed class FlowRunCheckpointV2
    {
        public int storageFormatVersion;
        public string commitId, parentSuiteRunId;
        public long parentRevision;
        public string planHash, identityPrefix;
        public FlowStepRun header;
        public FlowControlCheckpoint control;
        public FlowOccurrenceCheckpoint[] occurrences;
        public FlowPredicateDecisionCheckpoint[] predicateDecisions;
        public FlowPrepareSelection[] prepareSelections = Array.Empty<FlowPrepareSelection>();
        public FlowActionRuntimeCheckpoint[] actionRuntime;
        public FlowPhaseCheckpoint[] phaseReceipts;
        public FlowResourceCheckpoint[] resourceReceipts;
        public string consolePolicyJson = "";
        public FlowEvidenceReference consolePolicyRef, reportSummaryRef;
    }

    [Serializable] public sealed class FlowPauseCheckpoint
    {
        public string mode, grantId, grantedOccurrenceId;
        public bool caseBoundaryStop;
        public FlowControlCommandCheckpoint[] commands;
    }
    [Serializable] public sealed class FlowControlCommandCheckpoint
    {
        public string commandId, kind, grantId;
    }
    [Serializable] public sealed class FlowActionRuntimeCheckpoint
    {
        public int recordIndex;
        public string occurrenceId;
        public bool executeDispatched, cancelDispatched, restoreObserved;
        public bool executeObserved, cancelObserved;
        public long observationRevision, plannedObservationRevision;
    }
    [Serializable] public sealed class FlowPhaseCheckpoint
    {
        public int recordIndex;
        public string occurrenceId, ticketId, phaseKey, purpose, operation, payloadJson, predecessorTicketId, state;
        public long ordinal, deadlineUtcMs;
    }
    [Serializable] public sealed class FlowResourceCheckpoint
    {
        public int recordIndex;
        public string resourceId, instanceId, kind, payloadJson, ownedFactsJson, state, ticketId, operation, errorCode;
        public long deadlineUtcMs;
        public bool terminal, verified;
    }

    [Serializable]
    public sealed class FlowOccurrenceCheckpoint
    {
        public int recordIndex;
        // Action frame activation is its occurrence identity; no duplicate result or timing fields.
        public string occurrenceId, nodeId, parentActivationId, phase, implementationRevision;
        public FlowLoopCoordinateCheckpoint[] loopAncestry;
    }

    [Serializable]
    public sealed class FlowLoopCoordinateCheckpoint
    {
        public string nodeId, activationId;
        public int iteration;
    }

    [Serializable]
    public sealed class FlowPredicateDecisionCheckpoint
    {
        public string requestId, nodeId, frameActivationId, parentActivationId, phase;
        public long requestControlRevision, acceptedControlRevision;
        public FlowLoopCoordinateCheckpoint[] loopAncestry;
        public bool known, value;
        public string errorCode, errorMessage, diagnostic;
        public FlowPredicateOperandCheckpoint[] operands;
    }

    [Serializable]
    public sealed class FlowPredicateOperandCheckpoint
    {
        public string kind, reference, jsonPointer, occurrenceId, valueJson, sourceSha256;
        public FlowPredicateScopeCheckpoint scope;
    }

    [Serializable]
    public sealed class FlowPredicateScopeCheckpoint
    {
        public string runId, selectionId, caseId, caseActivationId;
        public string loopDefinitionId, loopActivationId;
        public int iteration;
    }
}
