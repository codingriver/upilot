using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace CodingRiver.UPilot.Flow.Core
{
    // Explicit v2 persistence shapes: protocol 0 legacy, protocol 1 phased receipts, protocol 2 fixture definitions.
    // Shared Run DTO evolution must not silently change this storage format.
    // Adding/removing/renaming a persistent field or changing its exact type requires
    // explicit format evolution/migration or an approved revision of this manifest.
    internal static class FlowV2CheckpointSchema
    {
        private const string Changed = "FLOW_CHECKPOINT_JSON_SCHEMA_CHANGED";
        // Array indices are the original persisted numeric values, exactly 0 through 6.
        private static readonly string[] FrozenStatusNames =
        {
            "Running", "Succeeded", "SucceededWithWarnings", "Skipped", "Failed", "Canceled", "TimedOut"
        };

        // Metadata only. Keys never admit project-defined or arbitrary business types.
        private static readonly Dictionary<Type, string> FrozenNames = new()
        {
            { typeof(FlowFailureAttribution), "batchId blocksExecutor caseId caseInstanceId caseRunId causedByFaultId code faultId message occurrenceId operationId ownerId ownerScope phase sourceItemId stepId suiteRunId" },
            { typeof(FlowAcceptedPlanCheckpoint), "canonicalJson executionSettingsJson hashFormat sha256 sourceJson sourceMapJson" },
            { typeof(FlowControlAbandonmentCheckpoint), "detail frames phase reason" },
            { typeof(FlowControlCheckpoint), "abandonments caseActivationId caseId frames loopTimings nextOrdinal pendingOccurrenceId pendingPredicateId phase " +
                "phaseStarted planHash revision runId selectionId storageFormatVersion" },
            { typeof(FlowControlFrameCheckpoint), "activationId iteration loopDeadlineUtcMs loopStartedAtUtcMs nextChild nodeId parentActivationId prepareDeadlineUtcMs selectedBranch stage" },
            { typeof(FlowDiagnostic), "argumentPath code index message severity stage subjectId" },
            { typeof(FlowEvidenceReference), "bytes path sha256" },
            { typeof(FlowGizmosObservation), "actual actualKnown changed code desired message phase status view windowId" },
            { typeof(FlowGizmosState), "finalCloseAttempted finalCloseVerified initializationAttempted initializationCompleted observations " +
                "policyVersion" },
            { typeof(FlowLogInterval), "caseId fromSequenceInclusive phaseId toSequenceExclusive" },
            { typeof(FlowLogRuleSummary), "action allowedCount blockedCount budgetApplicable effectiveMatchCount firstSequence index lastSequence " +
                "maximumCount overBudgetCount ruleId textTruncated valid" },
            { typeof(FlowLoopCoordinateCheckpoint), "activationId iteration nodeId" },
            { typeof(FlowOccurrenceCheckpoint), "implementationRevision loopAncestry nodeId occurrenceId parentActivationId phase recordIndex" },
            { typeof(FlowPrepareSelection), "nodeId selected" },
            { typeof(FlowPredicateDecisionCheckpoint), "acceptedControlRevision diagnostic errorCode errorMessage frameActivationId known loopAncestry nodeId " +
                "operands parentActivationId phase requestControlRevision requestId value" },
            { typeof(FlowPredicateOperandCheckpoint), "jsonPointer kind occurrenceId reference scope sourceSha256 valueJson" },
            { typeof(FlowPredicateScopeCheckpoint), "caseActivationId caseId iteration loopActivationId loopDefinitionId runId selectionId" },
            { typeof(FlowReportArtifact), "bytes executionCommit firstLine instanceId kind lastLine offset path projectRelativePath recordId recordType referenceVersion runId sha256 suiteRunId" },
            { typeof(FlowReportLogGroup), "count firstSequence lastSequence representative" },
            { typeof(FlowReportLogSample), "disposition fingerprint hasStackTrace instanceId level message phaseId reason ruleId sequence " +
                "textTruncated" },
            { typeof(FlowReportLogSummary), "allowedCount blockedCount blockingGroups blockingSamples diagnostics diagnosticsTextTruncated " +
                "evidenceComplete fromSequenceInclusive ignoredCount lostRecordCount omittedBlockingCount " +
                "omittedBlockingGroupCount omittedDiagnosticCount omittedRuleSummaryCount passed policyValid " +
                "ruleSummaries sessionId toSequenceExclusive totalCount" },
            { typeof(FlowRunCheckpointV2), "actionRuntime commitId consolePolicyJson consolePolicyRef control header identityPrefix occurrences parentRevision parentSuiteRunId phaseReceipts planHash " +
                "predicateDecisions prepareSelections reportSummaryRef resourceReceipts storageFormatVersion" },
            { typeof(FlowSnapshotRecord), "arguments cancelIntent cancelRequestedAt diagnostic errorCode evidenceKey instanceId message recorded " +
                "requestKey requestedAt snapshotId status unresolved" },
            { typeof(FlowStepDisposition), "backupBytes backupPath backupSha256 disposedAtUtcMs operationId originalStatus originalTerminal reason " +
                "requestId runId" },
            { typeof(FlowStepError), "code diagnostic message" },
            { typeof(FlowStepInputBinding), "consumerInstanceId inputName outputKey producerInstanceId" },
            { typeof(FlowStepRecord), "admissionStartedAtUtcMs boundInputSourcesJson boundInputSourcesSha256 boundInputsJson boundInputsSha256 " +
                "cancelSent checkpointJson cleanupRecoveryError cleanupStartedAtUtcMs cleanupState error " +
                "executionLogCleanupFinishedAtUtcMs finishedAtUtcMs gizmosCloseAttempted gizmosEnableAttempted " +
                "gizmosWindowIds inputsFrozen instanceId optionalScreenshotsJson outcome outputsCommitted outputsJson outputsSha256 " +
                "pendingOutputsJson reportedBusinessFailure stage startedAtUtcMs typeIdentity" },
            { typeof(FlowStepRun), "artifacts cancelRequested captureEndSequence captureOwned captureSessionId captureStartIntent " +
                "captureStartSequence captureStopVerified caseDeadlineUtcMs cleanupOutcome cleanupPending " +
                "cleanupRecoveryDeadlineUtcMs cleanupRecoveryRequestId cleanupRecoveryState cleanupTrackingVersion " +
                "compilationInstanceId compilationPhase compilationReportState compilationStartedAtUtcMs cursor " +
                "disposition editorIdentity error evidenceOutcome executionLogTimeZoneId finalizationDeadlineUtcMs " +
                "finallyCleanupDeadlineUtcMs finallyDeadlineUtcMs finallyFailureAtUtcMs finishedAtUtcMs gizmosPolicyVersion gizmosState " +
                "immediateStopRequestedAtUtcMs inputBindings intervalStartSequence intervals logSummary operationId plan " +
                "planHash recoveryBlockedReason recoveryRequired registeredArtifacts reportCommitJson reportDirectory " +
                "reportOutcome resourceRecoveryError runId secondaryErrors serviceLifecycleId sharedCheckpointJson " +
                "snapshots stage startedAtUtcMs status steps terminal terminalCommitFailure terminalPersistenceOutcome " +
                "unresolvedResources version" },
            { typeof(FlowStepSuiteCaseResult), "artifacts businessOutcome caseId caseInstanceId cleanupOutcome deadlineUtcMs detail displayName " +
                "errorCode evidenceOutcome executionBlocker expectedFailureMatched faults finishedAtUtcMs originalStatus reportDirectory " +
                "reportOutcome rowId runId startCommitted startIntent startedAtUtcMs status summarySha256" },
            { typeof(FlowStepSuiteRun), "acceptanceSnapshot acceptanceSnapshotContractVersion acceptanceSnapshotOutcome artifacts " +
                "budgetPolicyVersion businessOutcome cancelRequested caseRuns caseVerificationWorkPending " +
                "childInitializationCompleted cleanupOutcome cursor deadlineUtcMs detail editorIdentity errorCode " +
                "evidenceOutcome finishedAtUtcMs logLevel operationId pendingCompletionCode pendingCompletionDetail " +
                "pendingCompletionStatus persistenceOutcome plan planHash reportDeadlineUtcMs reportDirectory " +
                "reportOutcome reportWorkPending serviceLifecycleId stage startedAtUtcMs status storageCommitId " +
                "storagePhase storageWorkPending suiteRunId terminal version" },
            { typeof(FlowSuiteCheckpointV2), "acceptedPlan acceptedPlanRef activeChild commitId fixtureGroups pause phaseProtocolVersion revision storageFormatVersion suite" },
        };

        private static readonly Dictionary<Type, string> RuntimeNames = new()
        {
            { typeof(FlowPauseCheckpoint), "caseBoundaryStop commands grantId grantedOccurrenceId mode" },
            { typeof(FlowControlCommandCheckpoint), "commandId grantId kind" },
            { typeof(FlowActionRuntimeCheckpoint), "cancelDispatched cancelObserved executeDispatched executeObserved observationRevision occurrenceId plannedObservationRevision recordIndex restoreObserved" },
            { typeof(FlowPhaseCheckpoint), "deadlineUtcMs occurrenceId operation ordinal payloadJson phaseKey predecessorTicketId purpose recordIndex state ticketId" },
            { typeof(FlowResourceCheckpoint), "deadlineUtcMs errorCode instanceId kind operation ownedFactsJson payloadJson recordIndex resourceId state terminal ticketId verified" },
        };

        private static readonly Dictionary<Type, string> FixtureNames = new()
        {
            { typeof(FlowFixtureGroupCheckpoint), "groupId runtime sharedStateJson sharedStateRevision state" },
        };

        // Each entry follows that owner's ordinally sorted FrozenNames exactly.
        // Legacy declarations are frozen too, but their object graphs stay forbidden.
        private static readonly Dictionary<Type, Type[]> FrozenTypes = new()
        {
            { typeof(FlowAcceptedPlanCheckpoint), new Type[]
            {
                typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string)
            } },
            { typeof(FlowControlAbandonmentCheckpoint), new Type[]
            {
                typeof(string), typeof(FlowControlFrameCheckpoint[]), typeof(string), typeof(string)
            } },
            { typeof(FlowControlCheckpoint), new Type[]
            {
                typeof(FlowControlAbandonmentCheckpoint[]), typeof(string), typeof(string), typeof(FlowControlFrameCheckpoint[]), typeof(FlowLoopTimingCheckpoint[]), typeof(long), typeof(string), typeof(string),
                typeof(string), typeof(bool), typeof(string), typeof(long), typeof(string), typeof(string), typeof(int)
            } },
            { typeof(FlowControlFrameCheckpoint), new Type[]
            {
                typeof(string), typeof(int), typeof(long), typeof(long), typeof(int), typeof(string), typeof(string), typeof(long), typeof(int), typeof(string)
            } },
            { typeof(FlowDiagnostic), new Type[]
            {
                typeof(string), typeof(string), typeof(int), typeof(string), typeof(string), typeof(string), typeof(string)
            } },
            { typeof(FlowEvidenceReference), new[] { typeof(long), typeof(string), typeof(string) } },
            { typeof(FlowGizmosObservation), new Type[]
            {
                typeof(bool), typeof(bool), typeof(bool), typeof(string), typeof(bool), typeof(string), typeof(string),
                typeof(string), typeof(string), typeof(string)
            } },
            { typeof(FlowGizmosState), new Type[]
            {
                typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(List<FlowGizmosObservation>), typeof(int)
            } },
            { typeof(FlowLogInterval), new Type[]
            {
                typeof(string), typeof(long), typeof(string), typeof(long)
            } },
            { typeof(FlowLogRuleSummary), new Type[]
            {
                typeof(string), typeof(int), typeof(int), typeof(bool), typeof(int), typeof(long), typeof(int),
                typeof(long), typeof(int), typeof(int), typeof(string), typeof(bool), typeof(bool)
            } },
            { typeof(FlowLoopCoordinateCheckpoint), new Type[]
            {
                typeof(string), typeof(int), typeof(string)
            } },
            { typeof(FlowOccurrenceCheckpoint), new Type[]
            {
                typeof(string), typeof(FlowLoopCoordinateCheckpoint[]), typeof(string), typeof(string), typeof(string), typeof(string), typeof(int)
            } },
            { typeof(FlowPredicateDecisionCheckpoint), new Type[]
            {
                typeof(long), typeof(string), typeof(string), typeof(string), typeof(string), typeof(bool), typeof(FlowLoopCoordinateCheckpoint[]),
                typeof(string), typeof(FlowPredicateOperandCheckpoint[]), typeof(string), typeof(string), typeof(long), typeof(string), typeof(bool)
            } },
            { typeof(FlowPredicateOperandCheckpoint), new Type[]
            {
                typeof(string), typeof(string), typeof(string), typeof(string), typeof(FlowPredicateScopeCheckpoint), typeof(string), typeof(string)
            } },
            { typeof(FlowPredicateScopeCheckpoint), new Type[]
            {
                typeof(string), typeof(string), typeof(int), typeof(string), typeof(string), typeof(string), typeof(string)
            } },
            { typeof(FlowReportArtifact), new Type[]
            {
                typeof(long), typeof(string), typeof(long), typeof(string), typeof(string), typeof(long), typeof(long), typeof(string), typeof(string),
                typeof(string), typeof(string), typeof(int), typeof(string), typeof(string), typeof(string)
            } },
            { typeof(FlowReportLogGroup), new Type[]
            {
                typeof(int), typeof(long), typeof(long), typeof(FlowReportLogSample)
            } },
            { typeof(FlowReportLogSample), new Type[]
            {
                typeof(string), typeof(string), typeof(bool), typeof(string), typeof(string), typeof(string), typeof(string),
                typeof(string), typeof(string), typeof(long), typeof(bool)
            } },
            { typeof(FlowReportLogSummary), new Type[]
            {
                typeof(int), typeof(int), typeof(FlowReportLogGroup[]), typeof(FlowReportLogSample[]), typeof(FlowDiagnostic[]), typeof(bool), typeof(bool),
                typeof(long), typeof(int), typeof(long), typeof(int), typeof(int), typeof(int), typeof(int),
                typeof(bool), typeof(bool), typeof(FlowLogRuleSummary[]), typeof(string), typeof(long), typeof(int)
            } },
            { typeof(FlowRunCheckpointV2), new Type[]
            {
                typeof(FlowActionRuntimeCheckpoint[]), typeof(string), typeof(string), typeof(FlowEvidenceReference), typeof(FlowControlCheckpoint), typeof(FlowStepRun), typeof(string), typeof(FlowOccurrenceCheckpoint[]), typeof(long), typeof(string),
                typeof(FlowPhaseCheckpoint[]), typeof(string), typeof(FlowPredicateDecisionCheckpoint[]), typeof(FlowPrepareSelection[]), typeof(FlowEvidenceReference), typeof(FlowResourceCheckpoint[]), typeof(int)
            } },
            { typeof(FlowSnapshotRecord), new Type[]
            {
                typeof(string), typeof(bool), typeof(long), typeof(string), typeof(string), typeof(string), typeof(string),
                typeof(string), typeof(bool), typeof(string), typeof(long), typeof(string), typeof(string), typeof(bool)
            } },
            { typeof(FlowStepDisposition), new Type[]
            {
                typeof(long), typeof(string), typeof(string), typeof(long), typeof(string), typeof(string), typeof(bool),
                typeof(string), typeof(string), typeof(string)
            } },
            { typeof(FlowStepError), new Type[]
            {
                typeof(string), typeof(string), typeof(string)
            } },
            { typeof(FlowStepInputBinding), new Type[]
            {
                typeof(string), typeof(string), typeof(string), typeof(string)
            } },
            { typeof(FlowStepRecord), new Type[]
            {
                typeof(long), typeof(string), typeof(string), typeof(string), typeof(string), typeof(bool), typeof(string),
                typeof(string), typeof(long), typeof(string), typeof(FlowStepError), typeof(long), typeof(long), typeof(bool),
                typeof(bool), typeof(string[]), typeof(bool), typeof(string), typeof(string), typeof(FlowStepStatus), typeof(bool), typeof(string),
                typeof(string), typeof(string), typeof(bool), typeof(string), typeof(long), typeof(string)
            } },
            { typeof(FlowStepRun), new Type[]
            {
                typeof(FlowReportArtifact[]), typeof(bool), typeof(long), typeof(bool), typeof(string), typeof(bool), typeof(long),
                typeof(bool), typeof(long), typeof(string), typeof(bool), typeof(long), typeof(string), typeof(string),
                typeof(int), typeof(string), typeof(string), typeof(string), typeof(long), typeof(int), typeof(FlowStepDisposition),
                typeof(string), typeof(FlowStepError), typeof(string), typeof(string), typeof(long), typeof(long), typeof(long),
                typeof(long), typeof(long), typeof(int), typeof(FlowGizmosState), typeof(long), typeof(FlowStepInputBinding[]), typeof(long),
                typeof(List<FlowLogInterval>), typeof(FlowReportLogSummary), typeof(string), typeof(FlowStepPlan), typeof(string), typeof(string), typeof(bool),
                typeof(List<FlowReportArtifact>), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(List<FlowStepError>),
                typeof(string), typeof(string), typeof(List<FlowSnapshotRecord>), typeof(string), typeof(long), typeof(string), typeof(List<FlowStepRecord>),
                typeof(bool), typeof(string), typeof(string), typeof(string[]), typeof(int)
            } },
            { typeof(FlowFailureAttribution), new Type[]
            {
                typeof(string), typeof(bool), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string),
                typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string),
                typeof(string), typeof(string), typeof(string)
            } },
            { typeof(FlowStepSuiteCaseResult), new Type[]
            {
                typeof(FlowReportArtifact[]), typeof(string), typeof(string), typeof(string), typeof(string), typeof(long), typeof(string),
                typeof(string), typeof(string), typeof(string), typeof(string), typeof(bool), typeof(FlowFailureAttribution[]), typeof(long), typeof(string), typeof(string),
                typeof(string), typeof(string), typeof(string), typeof(bool), typeof(bool), typeof(long), typeof(string),
                typeof(string)
            } },
            { typeof(FlowStepSuiteRun), new Type[]
            {
                typeof(FlowStepSuiteAcceptanceSnapshot), typeof(int), typeof(string), typeof(FlowReportArtifact[]), typeof(int), typeof(string), typeof(bool),
                typeof(FlowStepSuiteCaseResult[]), typeof(bool), typeof(bool), typeof(string), typeof(int), typeof(long), typeof(string),
                typeof(string), typeof(string), typeof(string), typeof(long), typeof(string), typeof(string), typeof(string), typeof(string),
                typeof(string), typeof(string), typeof(FlowStepSuitePlan), typeof(string), typeof(long), typeof(string), typeof(string),
                typeof(bool), typeof(string), typeof(string), typeof(long), typeof(string), typeof(string), typeof(string),
                typeof(bool), typeof(string), typeof(bool), typeof(int)
            } },
            { typeof(FlowSuiteCheckpointV2), new Type[]
            {
                typeof(FlowAcceptedPlanCheckpoint), typeof(FlowEvidenceReference), typeof(FlowRunCheckpointV2), typeof(string), typeof(FlowFixtureGroupCheckpoint[]), typeof(FlowPauseCheckpoint), typeof(int), typeof(long), typeof(int), typeof(FlowStepSuiteRun)
            } },
        };

        // Loaded type declarations are immutable for this assembly/domain. Verify the entire
        // closed set once, retaining only reflection metadata; every input graph is still checked.
        private static readonly Lazy<Dictionary<Type, FieldInfo[]>> ValidatedFields = new(BuildValidatedFields);

        static FlowV2CheckpointSchema()
        {
            FrozenNames.Add(typeof(FlowLoopTimingCheckpoint), "activationId deadlineUtcMs nodeId parentLoopActivationId startedAtUtcMs");
            FrozenTypes.Add(typeof(FlowLoopTimingCheckpoint), new[] { typeof(string), typeof(long), typeof(string), typeof(string), typeof(long) });
            foreach (var pair in RuntimeNames) FrozenNames.Add(pair.Key, pair.Value);
            foreach (var pair in FixtureNames) FrozenNames.Add(pair.Key, pair.Value);
            FrozenTypes.Add(typeof(FlowFixtureGroupCheckpoint), new[] { typeof(string), typeof(FlowFixtureRuntimeCheckpoint), typeof(string), typeof(long), typeof(string) });
            FrozenNames.Add(typeof(FlowFixtureRuntimeCheckpoint), "acquireDeadlineUtcMs acquireStartedAtUtcMs activationId activePhaseTicketId cleanupOutcome detail effects errorCode nextPhaseOrdinal releaseDeadlineUtcMs releaseStartedAtUtcMs resources unverifiedResourceIds");
            FrozenTypes.Add(typeof(FlowFixtureRuntimeCheckpoint), new[] { typeof(long), typeof(long), typeof(string), typeof(string), typeof(string), typeof(string), typeof(FlowFixtureEffectCheckpoint[]), typeof(string), typeof(long), typeof(long), typeof(long), typeof(FlowResourceCheckpoint[]), typeof(string[]) });
            FrozenNames.Add(typeof(FlowFixtureEffectCheckpoint), "deadlineUtcMs errorCode intentCommitId intentRevision observationJson operation ordinal payloadJson predecessorTicketId purpose resourceId state terminal ticketId verified");
            FrozenTypes.Add(typeof(FlowFixtureEffectCheckpoint), new[] { typeof(long), typeof(string), typeof(string), typeof(long), typeof(string), typeof(string), typeof(long), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(bool), typeof(string), typeof(bool) });
            FrozenTypes.Add(typeof(FlowPauseCheckpoint), new[] { typeof(bool), typeof(FlowControlCommandCheckpoint[]), typeof(string), typeof(string), typeof(string) });
            FrozenTypes.Add(typeof(FlowControlCommandCheckpoint), new[] { typeof(string), typeof(string), typeof(string) });
            FrozenTypes.Add(typeof(FlowActionRuntimeCheckpoint), new[] { typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(long), typeof(string), typeof(long), typeof(int), typeof(bool) });
            FrozenTypes.Add(typeof(FlowPhaseCheckpoint), new[] { typeof(long), typeof(string), typeof(string), typeof(long), typeof(string), typeof(string), typeof(string), typeof(string), typeof(int), typeof(string), typeof(string) });
            FrozenTypes.Add(typeof(FlowPrepareSelection), new[] { typeof(string), typeof(int) });
            FrozenTypes.Add(typeof(FlowResourceCheckpoint), new[] { typeof(long), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(int), typeof(string), typeof(string), typeof(bool), typeof(string), typeof(bool) });
        }

        // Protocol zero is the exact previously frozen raw shape, never a permissive optional-field mode.
        internal static FieldInfo[] Fields(Type type, int protocol, int controlFormat = 1, int storageFormat = 2)
        {
            if (storageFormat != 2 && storageFormat != 3)
                throw new InvalidDataException(Changed + ": Invalid storage format.");
            if (controlFormat != FlowControlStorageMapper.StorageFormatVersion && controlFormat != FlowLoopSemantics.ExtendedControlFormatVersion && controlFormat != FlowLoopSemantics.PrepareControlFormatVersion)
                throw new InvalidDataException(Changed + ": Invalid control format.");
            var fields = Fields(type);
            if (type == typeof(FlowRunCheckpointV2) && controlFormat < FlowLoopSemantics.PrepareControlFormatVersion)
                fields = System.Array.FindAll(fields, field => field.Name != "prepareSelections");
            if (type == typeof(FlowControlFrameCheckpoint) && controlFormat < FlowLoopSemantics.PrepareControlFormatVersion)
                fields = System.Array.FindAll(fields, field => field.Name != "prepareDeadlineUtcMs");
            // Formats 2 and 3 predate the journal. Its range identity and diagnostic log level
            // belong to the shared CLR DTOs, but never to these historical JSON envelopes.
            if (type == typeof(FlowReportArtifact))
                fields = Array.FindAll(fields, field => field.Name == "bytes" || field.Name == "instanceId" || field.Name == "kind"
                    || field.Name == "path" || field.Name == "projectRelativePath" || field.Name == "sha256");
            // Optional attachments are journal-only; historical formats 2/3 keep their exact shapes.
            if (type == typeof(FlowStepRecord)) fields = Array.FindAll(fields, field => field.Name != "optionalScreenshotsJson");
            if (type == typeof(FlowStepSuiteRun)) fields = Array.FindAll(fields, field => field.Name != "logLevel");
            // Version dispatch is explicit: old envelopes retain their exact original field set.
            if (type == typeof(FlowSuiteCheckpointV2))
                fields = System.Array.FindAll(fields, field => field.Name != (storageFormat == 3 ? "acceptedPlan" : "acceptedPlanRef"));
            if (type == typeof(FlowRunCheckpointV2))
                fields = System.Array.FindAll(fields, field => storageFormat == 3 ? field.Name != "consolePolicyJson"
                    : field.Name != "consolePolicyRef" && field.Name != "reportSummaryRef");
            if (type == typeof(FlowStepRun) && storageFormat < 4)
                fields = System.Array.FindAll(fields, field => field.Name != "finallyDeadlineUtcMs");
            if (type == typeof(FlowStepRun) && storageFormat == 3)
                fields = System.Array.FindAll(fields, field => field.Name != "reportCommitJson");
            if (type == typeof(FlowControlFrameCheckpoint) && controlFormat == FlowControlStorageMapper.StorageFormatVersion)
                fields = System.Array.FindAll(fields, field => field.Name != "loopStartedAtUtcMs" && field.Name != "loopDeadlineUtcMs");
            if (controlFormat == FlowControlStorageMapper.StorageFormatVersion)
            {
                if (type == typeof(FlowLoopTimingCheckpoint)) throw new InvalidDataException(Changed + ": Loop timing requires control format two.");
                if (type == typeof(FlowControlCheckpoint)) fields = System.Array.FindAll(fields, field => field.Name != "loopTimings");
            }
            bool fixtureRuntime = type == typeof(FlowFixtureRuntimeCheckpoint) || type == typeof(FlowFixtureEffectCheckpoint);
            if (protocol == FlowFixtureGroup.RuntimeParentProtocolVersion) return fields;
            if (protocol == FlowFixtureGroup.ParentProtocolVersion)
            {
                if (fixtureRuntime) throw new InvalidDataException(Changed + ": Protocol two cannot contain fixture runtime.");
                if (type == typeof(FlowFixtureGroupCheckpoint))
                    return System.Array.FindAll(fields, field => field.Name != "runtime");
                return fields;
            }
            if ((protocol != 0 && protocol != 1) || FixtureNames.ContainsKey(type) || fixtureRuntime || (protocol == 0 && RuntimeNames.ContainsKey(type)))
                throw new InvalidDataException(Changed + ": Invalid phase protocol DTO.");
            var legacy = new List<FieldInfo>();
            foreach (var field in fields)
            {
                if (type == typeof(FlowSuiteCheckpointV2) && field.Name == "fixtureGroups") continue;
                if (protocol == 1) { legacy.Add(field); continue; }
                if (type == typeof(FlowSuiteCheckpointV2) && (field.Name == "pause" || field.Name == "phaseProtocolVersion")) continue;
                if (type == typeof(FlowRunCheckpointV2) && (field.Name == "actionRuntime" || field.Name == "phaseReceipts" || field.Name == "resourceReceipts" || field.Name == "consolePolicyJson")) continue;
                legacy.Add(field);
            }
            return legacy.ToArray();
        }

        // Validate even DTO declarations absent from this particular graph. This must run before
        // legacy graph copying or any new DTO constructor, so schema drift cannot be hidden by null/empty fields.
        internal static void Validate() => _ = ValidatedFields.Value;

        private static Dictionary<Type, FieldInfo[]> BuildValidatedFields()
        {
            AssertStatusMapping();
            var result = new Dictionary<Type, FieldInfo[]>();
            foreach (var type in FrozenNames.Keys) result.Add(type, ValidateFields(type));
            return result;
        }

        internal static FieldInfo[] Fields(Type type)
        {
            if (type == null || !FrozenNames.ContainsKey(type))
                throw new InvalidDataException(Changed + ": Type is outside the frozen v2 DTO set.");
            // Callers can reorder or replace their array without changing the verified metadata.
            return (FieldInfo[])ValidatedFields.Value[type].Clone();
        }

        private static FieldInfo[] ValidateFields(Type type)
        {
            // Check the exact allowlist before inspecting any type's fields/constructors.
            if (type == null || !FrozenNames.TryGetValue(type, out string frozenNames))
                throw new InvalidDataException(Changed + ": Type is outside the frozen v2 DTO set.");
            if (!type.IsClass || !type.IsSealed || !type.IsSerializable
                || type.BaseType != typeof(object)
                || type.Assembly != typeof(FlowSuiteCheckpointV2).Assembly
                || type.Namespace != typeof(FlowSuiteCheckpointV2).Namespace
                || type.GetConstructor(Type.EmptyTypes) == null)
                throw SchemaChanged(type, null, "Frozen DTO declaration changed.");

            string[] expectedNames = frozenNames.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            Type[] expectedTypes = FrozenTypes[type];
            if (expectedNames.Length != expectedTypes.Length)
                throw SchemaChanged(type, null, "Frozen metadata field/type counts differ.");

            var actual = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (actual.ContainsKey(field.Name))
                    throw SchemaChanged(type, field.Name, "Duplicate field declaration.");
                actual.Add(field.Name, field);
            }

            // Build a private metadata array; Fields returns a detached copy to callers.
            var result = new FieldInfo[expectedNames.Length];
            var expected = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < expectedNames.Length; index++)
            {
                string name = expectedNames[index];
                if (!expected.Add(name) || (index > 0
                    && StringComparer.Ordinal.Compare(expectedNames[index - 1], name) >= 0))
                    throw SchemaChanged(type, name, "Frozen field names must be unique and ordinally sorted.");
                if (!actual.TryGetValue(name, out FieldInfo field))
                    throw SchemaChanged(type, name, "Frozen field is missing.");
                if (!field.IsPublic || field.IsStatic || field.IsInitOnly || field.IsLiteral
                    || field.IsNotSerialized || field.DeclaringType != type)
                    throw SchemaChanged(type, name, "Frozen field must remain a writable public serialized instance field.");
                if (field.FieldType != expectedTypes[index])
                    throw SchemaChanged(type, name, "Frozen field's exact declared type changed.");

                // Null-only fields are checked before allowed-type traversal: their legacy
                // declarations are intentionally not part of the 28-type reachable graph.
                if (!IsNullOnly(field)) AssertAllowedFieldType(type, field.Name, field.FieldType);
                result[index] = field;
            }
            foreach (var pair in actual)
            {
                var field = pair.Value;
                if (field.IsPublic && !field.IsStatic && !field.IsNotSerialized
                    && !expected.Contains(field.Name))
                    throw SchemaChanged(type, field.Name, "Unexpected persistent field.");
            }
            return result;
        }

        internal static bool IsNullOnly(FieldInfo field)
        {
            if (field == null) return false;
            return (field.DeclaringType == typeof(FlowStepSuiteRun)
                    && (field.Name == "plan" || field.Name == "acceptanceSnapshot"))
                || (field.DeclaringType == typeof(FlowStepRun) && field.Name == "plan");
        }

        internal static bool IsDefinedStatus(int value)
        {
            Validate();
            return value >= 0 && value < FrozenStatusNames.Length;
        }

        private static void AssertStatusMapping()
        {
            Type type = typeof(FlowStepStatus);
            if (Enum.GetUnderlyingType(type) != typeof(int)
                || Enum.GetNames(type).Length != FrozenStatusNames.Length)
                throw SchemaChanged(type, null, "Frozen status enum declaration changed.");
            for (int value = 0; value < FrozenStatusNames.Length; value++)
                if (!string.Equals(Enum.GetName(type, value), FrozenStatusNames[value], StringComparison.Ordinal))
                    throw SchemaChanged(type, null, "Frozen status enum name/value mapping changed.");
        }

        private static void AssertAllowedFieldType(Type owner, string fieldName, Type type)
        {
            if (type == typeof(int) || type == typeof(long) || type == typeof(bool)
                || type == typeof(string)) return;
            if (type == typeof(FlowStepStatus))
            {
                AssertStatusMapping();
                return;
            }
            if (FrozenNames.ContainsKey(type)) return;
            if (type.IsArray)
            {
                Type element = type.GetElementType();
                if (type.GetArrayRank() != 1 || type != element.MakeArrayType())
                    throw SchemaChanged(owner, fieldName, "Only one-dimensional zero-based arrays are supported.");
                AssertAllowedFieldType(owner, fieldName, element);
                return;
            }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                AssertAllowedFieldType(owner, fieldName, type.GetGenericArguments()[0]);
                return;
            }
            throw SchemaChanged(owner, fieldName, "Field type is outside the frozen v2 DTO policy.");
        }

        private static InvalidDataException SchemaChanged(Type owner, string fieldName, string detail)
        {
            return new InvalidDataException(Changed + ": " + owner.Name
                + (fieldName == null ? "" : "." + fieldName) + ": " + detail);
        }
    }
}
