using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor : IFlowResponsibilityDiagnostics
    {
        private static bool ExecutorOwnsFailure(string code) => code == "FLOW_V2_EXECUTOR_EXCEPTION"
            || code == "FLOW_V2_OWNER_IDENTITY_CHANGED" || code == "FLOW_ORIGINAL_INVOCATION_RELEASE_UNVERIFIED";

        private static FlowFailureAttribution ResponsibilityFault(FlowStepSuiteRun suite, FlowStepSuiteCaseResult row,
            string scope, string code, string message, string phase, string occurrence = "", string stepId = "")
        {
            if (ExecutorOwnsFailure(code)) scope = "Executor";
            string owner = scope == "Executor" ? suite.serviceLifecycleId + "/" + suite.editorIdentity
                : scope == "Case" ? row.runId : suite.suiteRunId;
            return new FlowFailureAttribution { faultId = scope + ":" + owner + ":" + code + (occurrence == "" ? "" : ":" + occurrence),
                ownerScope = scope, ownerId = owner, code = code, message = message ?? "", phase = phase ?? "",
                operationId = suite.operationId, suiteRunId = suite.suiteRunId, caseRunId = row?.runId ?? "",
                caseId = row?.caseId ?? "", caseInstanceId = row?.caseInstanceId ?? "", occurrenceId = occurrence, stepId = stepId,
                blocksExecutor = scope == "Executor" };
        }

        private static FlowFailureAttribution[] CaseFaults(FlowStepSuiteRun suite, FlowStepSuiteCaseResult row,
            FlowRunCheckpointV2 child, FlowPlan plan)
        {
            if (row.expectedFailureMatched) return Array.Empty<FlowFailureAttribution>();
            if (child == null && row.faults != null) return CopyGraph(row.faults);
            var faults = new List<FlowFailureAttribution>();
            void Add(FlowStepError error, FlowStepRecord record = null)
            {
                if (string.IsNullOrEmpty(error?.code) || error.code == "STEP_CANCELED") return;
                var occurrence = child?.occurrences.FirstOrDefault(item => item.occurrenceId == record?.instanceId);
                string step = plan == null || occurrence == null ? "" : (plan.Cases.SelectMany(item => V2Nodes(item.Normal).Concat(V2Nodes(item.Finally)))
                    .FirstOrDefault(item => item.NodeId == occurrence.nodeId) as FlowAction)?.StepId ?? "";
                faults.Add(ResponsibilityFault(suite, row, "Case", error.code, error.message,
                    occurrence?.phase ?? child?.header.stage ?? "Completed", record?.instanceId ?? "", step));
            }
            if (child != null)
            {
                foreach (var record in child.header.steps) Add(record.error, record);
                // The header is the accepted primary error. GetError later enriches the
                // Step message without changing that root, so text equality is not identity.
                if (child.header.error != null && !faults.Any(item => item.code == child.header.error.code)) Add(child.header.error);
                foreach (var error in child.header.secondaryErrors)
                    if (error != null && !faults.Any(item => item.code == error.code && item.message == error.message)) Add(error);
            }
            if (!SuitePassed(row.status) && row.status != "Canceled" && row.status != "Skipped"
                && !string.IsNullOrEmpty(row.errorCode) && !faults.Any(item => item.code == row.errorCode))
                Add(new FlowStepError { code = row.errorCode, message = row.detail });
            return faults.GroupBy(item => item.faultId).Select(group => group.First()).ToArray();
        }

        private List<FlowFailureAttribution> CurrentSuiteFaults()
        {
            var suite = _acceptedV2?.suite ?? _suite;
            var faults = new List<FlowFailureAttribution>();
            if (suite == null) return faults;
            foreach (var row in suite.caseRuns)
                faults.AddRange(CaseFaults(suite, row, _acceptedV2?.activeChild?.header.runId == row.runId ? _acceptedV2.activeChild : null, _v2Plan));
            bool childCause = faults.Any(item => item.code == suite.errorCode)
                || suite.errorCode == "SUITE_CASE_FINALIZATION_FAILED" && faults.Count > 0;
            if (!string.IsNullOrEmpty(suite.errorCode) && suite.status != "Canceled" && !childCause)
                faults.Add(ResponsibilityFault(suite, null, "Suite", suite.errorCode, suite.detail, suite.stage));
            var receipt = _v2LastFence?.taskTermination;
            if (receipt?.scope == "Suite" && !faults.Any(item => item.code == receipt.code))
                faults.Add(ResponsibilityFault(suite, null, "Suite", receipt.code, receipt.detail, "Finalizing"));
            if (_v2SafetyStop && ExecutorOwnsFailure(_v2SafetyCode)
                && !faults.Any(item => item.ownerScope == "Executor" && item.code == _v2SafetyCode))
                faults.Add(ResponsibilityFault(suite, null, "Executor", _v2SafetyCode, V2SafetyReason(_v2SafetyCode), suite.stage));
            return faults;
        }

        private FlowFailureAttribution[] SourceItemFaults(FlowSourceBatchItem source)
        {
            var faults = CurrentSuiteFaults();
            foreach (var fault in faults) { fault.batchId = _sourceBatch.batchId; fault.sourceItemId = source.id; }
            return faults.ToArray();
        }

        public FlowResponsibilitySnapshot GetResponsibilitySnapshot()
        {
            RequireOwnerThread();
            var suite = _acceptedV2?.suite ?? _suite; var child = _acceptedV2?.activeChild; var batch = _sourceBatch;
            var source = batch?.items.FirstOrDefault(item => !string.IsNullOrEmpty(item.suiteRunId) && item.suiteRunId == suite?.suiteRunId);
            var faults = CurrentSuiteFaults();
            // Only the current owner's facts can block admission. Historical batch
            // items retain their attribution without becoming a new blocking authority.
            var currentExecutorFault = faults.FirstOrDefault(item => item.ownerScope == "Executor" && item.blocksExecutor);
            foreach (var fault in faults) { fault.batchId = source == null ? "" : batch.batchId; fault.sourceItemId = source?.id ?? ""; }
            FlowTaskResponsibility Task(string scope, string id, string parent, string operation, string status, string phase,
                bool terminal, long deadline, long finished) => new() { scope = scope, ownerId = id ?? "", parentOwnerId = parent ?? "",
                    operationId = operation ?? "", status = status ?? "", phase = phase ?? "", terminal = terminal,
                    deadlineUtcMs = deadline, finishedAtUtcMs = finished };
            var suiteTask = suite == null ? null : Task("Suite", suite.suiteRunId, source == null ? "" : batch.batchId,
                suite.operationId, suite.status, suite.stage, suite.terminal, suite.deadlineUtcMs, suite.finishedAtUtcMs);
            if (suiteTask != null) { suiteTask.suiteRunId = suite.suiteRunId; suiteTask.batchId = source == null ? "" : batch.batchId; suiteTask.sourceItemId = source?.id ?? ""; }
            var result = new FlowResponsibilitySnapshot { suite = suiteTask,
                batch = batch == null ? null : Task("Batch", batch.batchId, "", batch.operationId, batch.status,
                    batch.reportOutcome == "Pending" ? "Reporting" : batch.terminal ? "Completed" : "Scheduling",
                    batch.terminal, batch.deadlineUtcMs, batch.finishedAtUtcMs) };
            if (batch != null)
            {
                result.batch.batchId = batch.batchId;
                result.suites = batch.items.Select(item => {
                    if (item == source) return suiteTask;
                    bool terminal = SuitePassed(item.status) || SourceItemFailed(item) || item.status == "Canceled" || item.status == "Skipped";
                    var task = Task("Suite", string.IsNullOrEmpty(item.suiteRunId) ? batch.batchId + "/" + item.id : item.suiteRunId,
                        batch.batchId, batch.operationId + "/" + item.id, item.status, item.phase, terminal,
                        string.IsNullOrEmpty(item.suiteRunId) ? item.preparationDeadlineUtcMs : 0, 0);
                    task.batchId = batch.batchId; task.sourceItemId = item.id; task.suiteRunId = item.suiteRunId ?? "";
                    return task;
                }).ToArray();
                if (SourceBatchActive && batch.cursor < result.suites.Length) result.suite = result.suites[batch.cursor];
                else if (result.suite == null && result.suites.Length > 0) result.suite = result.suites[Math.Min(batch.cursor, result.suites.Length - 1)];
                foreach (var item in batch.items)
                {
                    if (item != source && item.faults?.Length > 0) faults.AddRange(CopyGraph(item.faults));
                    else if (SourceItemFailed(item) && string.IsNullOrEmpty(item.suiteRunId) && !string.IsNullOrEmpty(item.errorCode))
                        faults.Add(new FlowFailureAttribution { faultId = "Suite:" + batch.batchId + "/" + item.id + ":" + item.errorCode,
                            ownerScope = "Suite", ownerId = batch.batchId + "/" + item.id, code = item.errorCode, message = item.detail,
                            phase = "Preparation", operationId = batch.operationId + "/" + item.id, batchId = batch.batchId, sourceItemId = item.id });
                }
                void BatchFault(string code, string message, string phase) => faults.Add(new FlowFailureAttribution {
                    faultId = "Batch:" + batch.batchId + ":" + code, ownerScope = "Batch", ownerId = batch.batchId,
                    code = code, message = message, phase = phase, operationId = batch.operationId, batchId = batch.batchId });
                if (batch.errorCode == "FLOW_SOURCE_BATCH_TIMEOUT") BatchFault(batch.errorCode, "批次总预算已耗尽。", "Scheduling");
                if (batch.reportOutcome == "Unverified") BatchFault(batch.errorCode == "FLOW_SOURCE_BATCH_REPORT_TIMEOUT"
                    ? batch.errorCode : "FLOW_SOURCE_BATCH_REPORT_UNVERIFIED", "批次报告未验证。", "Reporting");
            }
            else result.suites = suiteTask == null ? Array.Empty<FlowTaskResponsibility>() : new[] { suiteTask };
            if (suite != null && result.suite?.suiteRunId == suite.suiteRunId)
            {
                result.cases = suite.caseRuns.Select(row => {
                    var run = child?.header.runId == row.runId ? child.header : null;
                    bool notStarted = suite.terminal && row.status == "NotRun";
                    var task = Task("Case", row.runId, suite.suiteRunId, suite.operationId, run?.status ?? (notStarted ? "Skipped" : row.status),
                        run?.stage ?? (row.finishedAtUtcMs > 0 ? "Completed" : notStarted ? "NotStarted" : "Pending"), run?.terminal ?? (row.finishedAtUtcMs > 0 || row.status == "Skipped" || notStarted),
                        run?.caseDeadlineUtcMs ?? row.deadlineUtcMs, run?.finishedAtUtcMs ?? row.finishedAtUtcMs);
                    task.batchId = source == null ? "" : batch.batchId; task.sourceItemId = source?.id ?? "";
                    task.suiteRunId = suite.suiteRunId; task.caseRunId = row.runId; task.caseId = row.caseId; task.caseInstanceId = row.caseInstanceId;
                    return task;
                }).ToArray();
                result.@case = result.cases.FirstOrDefault(item => item.caseRunId == child?.header.runId)
                    ?? result.cases.LastOrDefault(item => item.finishedAtUtcMs > 0);
            }
            string blocker = ExecutionBlocked ? !string.IsNullOrEmpty(_suiteRecoveryError) ? _suiteRecoveryError : _v2Failure ?? "FLOW_EXECUTOR_STATE_UNVERIFIED"
                : _sourceBatchFault ? "FLOW_SOURCE_BATCH_CHECKPOINT_UNVERIFIED"
                : _v2UnverifiedNativeWork != null ? "FLOW_EXECUTOR_NATIVE_WORK_UNVERIFIED" : "";
            var handoff = GetHandoffDiagnostic();
            if (string.IsNullOrEmpty(blocker) && currentExecutorFault != null) blocker = currentExecutorFault.code;
            bool handoffIsBlocker = string.IsNullOrEmpty(blocker) && handoff?.blocksSuccessor == true && suite?.terminal == true;
            if (handoffIsBlocker) blocker = handoff.code;
            result.executionBlocked = !string.IsNullOrEmpty(blocker);
            result.executor = Task("Executor", _host.ServiceLifecycleId + "/" + _host.EditorIdentity, "", OperationId,
                result.executionBlocked ? "Faulted" : Busy ? "Busy" : "Idle", "Admission", false, ExecutionDeadlineUtcMs, 0);
            if (result.executionBlocked)
            {
                var fault = currentExecutorFault;
                if (fault == null)
                {
                    // An unfinished predecessor is a consequence of an active storage/recovery fault,
                    // not its cause. Only use handoff attribution when it actually blocks admission.
                    var issue = handoffIsBlocker ? handoff.issues.FirstOrDefault(item => item.category == "ExecutionSafety" || item.category == "CheckpointIntegrity") : null;
                    var cause = faults.FirstOrDefault(item => item.ownerScope != "Executor" && !string.IsNullOrEmpty(issue?.caseRunId) && item.caseRunId == issue.caseRunId);
                    fault = new FlowFailureAttribution { faultId = "Executor:" + result.executor.ownerId + ":" + blocker,
                        ownerScope = "Executor", ownerId = result.executor.ownerId, code = blocker,
                        message = handoffIsBlocker ? handoff.detail : blocker, phase = "Admission", blocksExecutor = true,
                        operationId = suite?.operationId ?? OperationId, suiteRunId = suite?.suiteRunId ?? "", caseRunId = issue?.caseRunId ?? "",
                        batchId = source == null ? "" : batch.batchId, sourceItemId = source?.id ?? "", causedByFaultId = cause?.faultId ?? "" };
                    faults.Add(fault);
                }
                result.blockingFaultId = fault.faultId; result.blockingReason = fault.message;
            }
            faults = faults.GroupBy(item => item.faultId).Select(group => group.First()).ToList();
            foreach (var task in result.suites.Concat(result.cases).Concat(new[] { result.batch, result.suite, result.@case, result.executor }).Where(item => item != null))
            {
                task.ownFaultIds = faults.Where(item => item.ownerScope == task.scope && item.ownerId == task.ownerId).Select(item => item.faultId).ToArray();
                task.childFaultIds = faults.Where(item => task.scope == "Batch" ? item.ownerScope != "Batch" && item.ownerScope != "Executor" && item.batchId == task.ownerId
                    : task.scope == "Suite" && item.ownerScope == "Case" && item.suiteRunId == task.ownerId).Select(item => item.faultId).ToArray();
                task.affectedByFaultIds = faults.Where(item => item.ownerScope == "Executor" && (task.scope == "Batch" && item.batchId == task.ownerId
                    || task.scope == "Suite" && item.suiteRunId == task.ownerId || task.scope == "Case" && item.caseRunId == task.ownerId)).Select(item => item.faultId).ToArray();
            }
            result.faults = faults.ToArray(); result.isolatedWorkPending = _isolatedWork.Keys.Count(item => !item.IsCompleted);
            return result;
        }
    }
}
