using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    [Serializable] public sealed class FlowResetTarget
    {
        public string projectPath, serviceLifecycleId, generation, batchId, suiteRunId;
        public string[] pendingIntentIds;
    }
    [Serializable] public sealed class FlowStatusItem
    {
        public string id = "", displayName = "", operationId = "", suiteRunId = "", runId = "", caseId = "", rowId = "";
        public string status = "", phase = "", errorCode = "", businessOutcome = "", cleanupOutcome = "", evidenceOutcome = "", reportOutcome = "";
        public bool present, active, terminal;
        public int ordinal;
        public long deadlineUtcMs;
    }
    [Serializable] public sealed class FlowStatusStep
    {
        public bool present;
        public long timeoutMs, cleanupTimeoutMs, deadlineUtcMs, remainingMs;
        public string timeoutSource = "execution-plan";
        public int ordinal;
        public string nodeId = "", stepId = "", instanceId = "", phase = "", stage = "", cleanupState = "";
    }
    [Serializable] public sealed class FlowStatusSnapshot
    {
        public bool ok = true, initialized, busy, requestPending, hasResettableWork;
        public string contract = "upilot.flow.status/1", source = "unity.flow.owner", detailLevel, error = "";
        public long observedAtUtcMs;
        public FlowResetTarget resetTarget;
        public FlowStatusItem batch, currentItem, suite, @case;
        public FlowProgressCounts batchProgress, caseProgress;
        public FlowStepProgressSnapshot stepProgress;
        public FlowStatusStep currentStep;
        public FlowStatusItem[] items = Array.Empty<FlowStatusItem>(), cases = Array.Empty<FlowStatusItem>();
        public FlowResponsibilitySnapshot responsibility;
        public bool controlAvailable;
        public string controlMode = "", controlCommitId = "", lastCommandId = "", lastCommandKind = "", grantedOccurrenceId = "";
        public long controlRevision, pauseDeadlineUtcMs;
    }
    public sealed partial class FlowExecutionService
    {
        // Read identity only. Do not initialize ResetScope or the executor from a query.
        internal static FlowResetTarget ReadResetTarget()
        {
            RequireMainThread();
            string lifetime = UPilotServiceLifetime.Id;
            string generation = s_resetScope?.ServiceLifetime == lifetime ? s_resetScope.Generation
                : UnityEditor.SessionState.GetString("UPilot.Flow.ResetGeneration:" + lifetime, "0");
            string[] pending = s_resetScope?.ServiceLifetime == lifetime ? s_resetScope.PendingIds
                : UnityEditor.SessionState.GetString("UPilot.Flow.ResetGeneration:" + lifetime + ":" + generation, "")
                    .Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).OrderBy(id => id, StringComparer.Ordinal).ToArray();
            return new FlowResetTarget {
                projectPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..")), serviceLifecycleId = lifetime,
                generation = generation, batchId = (s_executor?.CoreExecutor as IFlowSourceBatchExecutor)?.SourceBatch?.batchId ?? "",
                suiteRunId = s_executor?.SuiteState?.suiteRunId ?? "", pendingIntentIds = pending
            };
        }
        public static string StatusFlowJson(string batchId = "", string runId = "", string detailLevel = "summary") =>
            JsonUtility.ToJson(ReadFlowStatus(batchId, runId, detailLevel));
        private static FlowStatusSnapshot ReadFlowStatus(string batchId, string runId, string detailLevel)
        {
            RequireMainThread();
            var snapshot = GetCurrentSnapshot();
            if (!string.IsNullOrEmpty(batchId) && snapshot.sourceBatch?.batchId != batchId
                || !string.IsNullOrEmpty(runId) && snapshot.suite?.suiteRunId != runId && snapshot.run?.runId != runId)
                throw new InvalidOperationException("FLOW_STATUS_TARGET_MISMATCH");
            return ProjectFlowStatus(snapshot, ReadResetTarget(), detailLevel, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        internal static FlowStatusSnapshot ProjectFlowStatus(CurrentSnapshot snapshot, FlowResetTarget target, string detailLevel, long observedAt)
        {
            if (detailLevel != "summary" && detailLevel != "full") throw new ArgumentException("FLOW_STATUS_DETAIL_INVALID");
            bool full = detailLevel == "full";
            var batch = snapshot.sourceBatch;
            var source = batch?.terminal == false && batch.cursor >= 0 && batch.cursor < batch.items.Length ? batch.items[batch.cursor] : null;
            // A deferred source can be preparing while the last Suite remains available as history.
            var suite = snapshot.suite;
            if (source != null && source.suiteRunId != suite?.suiteRunId) suite = null;
            var child = suite != null && snapshot.run?.operationId == suite.operationId
                && suite.caseRuns.Any(row => row.runId == snapshot.run.runId) ? snapshot.run : null;
            var caseRows = suite?.caseRuns ?? Array.Empty<FlowStepSuiteCaseResult>();
            var row = child == null ? null : caseRows.FirstOrDefault(item => item.runId == child.runId);
            var definition = row == null ? null : snapshot.acceptedPlan?.Cases.FirstOrDefault(item => item.CaseId == row.caseId);
            var result = new FlowStatusSnapshot {
                initialized = snapshot.initialized, busy = snapshot.busy, requestPending = snapshot.requestPending,
                hasResettableWork = snapshot.hasResettableWork, error = snapshot.error ?? "", detailLevel = detailLevel,
                observedAtUtcMs = observedAt, resetTarget = target,
                batch = batch == null ? new FlowStatusItem() : new FlowStatusItem { present = true, id = batch.batchId,
                    operationId = batch.operationId, status = batch.status, phase = batch.reportOutcome == "Pending" ? "Reporting" : batch.terminal ? "Completed" : "Scheduling",
                    active = !batch.terminal, terminal = batch.terminal, deadlineUtcMs = batch.deadlineUtcMs, errorCode = batch.errorCode,
                    reportOutcome = batch.reportOutcome },
                currentItem = source == null ? new FlowStatusItem() : SourceStatus(source, batch, batch.cursor),
                suite = suite == null ? new FlowStatusItem() : new FlowStatusItem { present = true, id = suite.suiteRunId,
                    suiteRunId = suite.suiteRunId, operationId = suite.operationId, status = suite.status, phase = suite.stage,
                    active = !suite.terminal, terminal = suite.terminal, deadlineUtcMs = suite.deadlineUtcMs, errorCode = suite.errorCode,
                    businessOutcome = suite.businessOutcome, cleanupOutcome = suite.cleanupOutcome, evidenceOutcome = suite.evidenceOutcome, reportOutcome = suite.reportOutcome },
                @case = row == null ? new FlowStatusItem() : CaseStatus(row, child, suite, Array.IndexOf(caseRows, row), definition),
                batchProgress = FlowProgressProjection.Batch(batch), caseProgress = FlowProgressProjection.Cases(caseRows, suite?.terminal == true),
                stepProgress = FlowProgressProjection.Steps(definition, child, row), currentStep = new FlowStatusStep(),
                responsibility = snapshot.responsibility == null ? null : FlowJson.Copy(snapshot.responsibility)
            };
            if (!full && result.responsibility != null)
            {
                result.responsibility.suites = Array.Empty<FlowTaskResponsibility>();
                result.responsibility.cases = Array.Empty<FlowTaskResponsibility>();
                result.responsibility.faults = result.responsibility.faults.Where(f => f.faultId == result.responsibility.blockingFaultId).ToArray();
            }
            if (full)
            {
                result.items = (batch?.items ?? Array.Empty<FlowSourceBatchItem>()).Select((item, index) => SourceStatus(item, batch, index)).ToArray();
                result.cases = caseRows.Select((item, index) => CaseStatus(item, item == row ? child : null, suite, index, item == row ? definition : null)).ToArray();
            }
            var control = snapshot.control;
            if (suite != null && control?.SuiteRunId == suite.suiteRunId && control.OperationId == suite.operationId)
            {
                result.controlAvailable = true; result.controlMode = control.Mode; result.controlRevision = control.Revision;
                result.controlCommitId = control.CommitId; result.lastCommandId = control.LastCommandId; result.lastCommandKind = control.LastCommandKind;
                result.grantedOccurrenceId = control.GrantedOccurrenceId; result.pauseDeadlineUtcMs = control.PauseDeadlineUtcMs;
            }
            if (child?.terminal == false && child.cursor >= 0 && child.cursor < child.steps.Count)
            {
                var record = child.steps[child.cursor];
                var occurrence = snapshot.occurrences?.FirstOrDefault(item => item.RecordIndex == child.cursor && item.InstanceId == record.instanceId);
                var action = definition == null ? null : FlowProgressProjection.Nodes(definition.Normal)
                    .Concat(FlowProgressProjection.Nodes(definition.Finally)).OfType<FlowAction>().FirstOrDefault(item => item.NodeId == occurrence?.NodeId);
                if (record.stage != "Completed" && record.finishedAtUtcMs == 0)
                    result.currentStep = new FlowStatusStep { present = true, ordinal = child.cursor + 1,
                        nodeId = occurrence?.NodeId ?? "", stepId = action?.StepId ?? "", instanceId = record.instanceId,
                        phase = child.stage, stage = record.stage, cleanupState = record.cleanupState,
                        timeoutMs = action?.TimeoutMs ?? 0, cleanupTimeoutMs = action?.CleanupTimeoutMs ?? 0,
                        deadlineUtcMs = snapshot.executionDeadlineUtcMs,
                        remainingMs = Math.Max(0, snapshot.executionDeadlineUtcMs - observedAt) };
            }
            return result;
        }
        private static FlowStatusItem SourceStatus(FlowSourceBatchItem item, FlowSourceBatchCheckpoint batch, int index) => new() {
            present = true, id = item.id, displayName = item.displayName, operationId = batch.operationId + "/" + item.id,
            suiteRunId = item.suiteRunId ?? "", status = item.status, phase = item.phase, ordinal = index + 1,
            active = !batch.terminal && batch.cursor == index && !FlowProgressProjection.IsTerminal(item.status),
            terminal = FlowProgressProjection.IsTerminal(item.status), errorCode = item.errorCode ?? "",
            cleanupOutcome = item.cleanupOutcome ?? "", evidenceOutcome = item.evidenceOutcome ?? "", reportOutcome = item.reportOutcome ?? "",
            deadlineUtcMs = string.IsNullOrEmpty(item.suiteRunId) ? item.preparationDeadlineUtcMs : 0
        };
        private static FlowStatusItem CaseStatus(FlowStepSuiteCaseResult row, FlowStepRun run, FlowStepSuiteRun suite, int index, FlowCase definition = null)
        {
            bool skipped = suite.terminal && row.status == "NotRun";
            return new FlowStatusItem { present = true, id = row.caseInstanceId, displayName = row.displayName,
                caseId = row.caseId, rowId = row.rowId, runId = row.runId, suiteRunId = suite.suiteRunId, operationId = suite.operationId,
                status = run?.status ?? (skipped ? "Skipped" : row.status), phase = run?.stage ?? (skipped ? "NotStarted" : row.finishedAtUtcMs > 0 ? "Completed" : "Pending"),
                ordinal = index + 1, active = run?.terminal == false, terminal = run?.terminal ?? (skipped || row.finishedAtUtcMs > 0 || row.status == "Skipped"),
                deadlineUtcMs = run?.finalizationDeadlineUtcMs > 0 ? run.finalizationDeadlineUtcMs
                    : run?.finallyDeadlineUtcMs > 0 ? run.finallyDeadlineUtcMs
                    : run != null && definition?.FinallyTimeoutMs > 0 ? checked(run.startedAtUtcMs + definition.CaseTimeoutMs)
                    : run?.caseDeadlineUtcMs ?? row.deadlineUtcMs, errorCode = row.errorCode,
                businessOutcome = row.businessOutcome, cleanupOutcome = run?.cleanupOutcome ?? row.cleanupOutcome,
                evidenceOutcome = run?.evidenceOutcome ?? row.evidenceOutcome, reportOutcome = run?.reportOutcome ?? row.reportOutcome };
        }
    }
}
