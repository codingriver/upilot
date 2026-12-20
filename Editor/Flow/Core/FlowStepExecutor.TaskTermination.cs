using System;
using System.IO;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private static string V2ResourceExecutionBlocker(FlowResourceCheckpoint resource)
        {
            if (resource == null) return "FLOW_RESOURCE_RECEIPT_MISSING";
            // File/evidence outcomes are task-local; their worker lifetime is checked separately.
            if (resource.kind == "Artifact" || resource.kind == "AssetTransfer") return "";
            bool observed = resource.state == "Observed" && resource.terminal;
            // The service rejected this acquisition before it touched the other owner's session.
            if (observed && resource.verified && resource.kind == "Capture" && resource.operation == "Acquire"
                && resource.errorCode == "FLOW_CAPTURE_OCCUPIED" && !V2HasOwnedResourceFacts(resource)) return "";
            if (observed && (resource.kind == "Capture" && V2FactBool(resource.ownedFactsJson, "released")
                || resource.kind == "Snapshot" && V2FactBool(resource.ownedFactsJson, "nativeCleanupVerified"))) return "";
            if (observed && resource.verified && (resource.kind == "Host"
                && (V2FactBool(resource.ownedFactsJson, "closed") || V2FactBool(resource.ownedFactsJson, "detached"))
                || resource.kind == "UiSession" && V2FactBool(resource.ownedFactsJson, "disposed"))) return "";
            bool owns = V2HasOwnedResourceFacts(resource)
                || V2FactBool(resource.ownedFactsJson, "acquireDispatched")
                || (resource.kind == "Host" || resource.kind == "UiSession" || resource.kind == "Workspace" || resource.kind == "UnityTestRun")
                    && (V2FactBool(resource.ownedFactsJson, "acquired") || V2FactBool(resource.ownedFactsJson, "acquireDispatched")
                        || V2FactBool(resource.ownedFactsJson, "testOwnershipUnknown") || !string.IsNullOrEmpty(V2Fact(resource.ownedFactsJson, "runGuid"))
                        || !string.IsNullOrEmpty(V2Fact(resource.ownedFactsJson, "hostLease")) || !string.IsNullOrEmpty(V2Fact(resource.ownedFactsJson, "sessionLease")));
            if (!owns) return "";
            if (resource.kind != "Host" && resource.kind != "UiSession" && resource.kind != "Snapshot"
                && resource.terminal && resource.verified && resource.state == "Observed"
                && (resource.operation == "Release" || resource.operation == "Verify")) return "";
            return "FLOW_EXECUTOR_RESOURCE_NOT_ISOLATED: resourceId=" + resource.resourceId + " kind=" + resource.kind
                + " operation=" + resource.operation + " state=" + resource.state;
        }
        private static string V2ChildExecutionBlocker(FlowRunCheckpointV2 child)
        {
            if (child?.resourceReceipts == null || child.actionRuntime == null || child.phaseReceipts == null)
                return "FLOW_EXECUTOR_RECEIPTS_MISSING";
            if (ExecutorOwnsFailure(child.header.error?.code)) return child.header.error.code;
            return child.resourceReceipts.Select(V2ResourceExecutionBlocker).FirstOrDefault(item => !string.IsNullOrEmpty(item)) ?? "";
        }
        private static string V2FixtureExecutionBlocker(FlowSuiteCheckpointV2 parent)
        {
            if (parent.phaseProtocolVersion != 3) return "";
            foreach (var group in parent.fixtureGroups)
            {
                if (group.runtime.cleanupOutcome == "PreservedByPolicy") continue;
                foreach (var resource in group.runtime.resources)
                {
                    string blocker = V2ResourceExecutionBlocker(resource);
                    if (!string.IsNullOrEmpty(blocker)) return "fixtureGroup=" + group.groupId + " " + blocker;
                }
            }
            return "";
        }

        // Uses the existing Session fence and its original writer receipt. No background
        // retry, new timeout, or physical write is started after the task budget expires.
        private void V2TerminateTask(string scope, string code, string detail, string status = "TimedOut", bool isolatedReport = false)
        {
            if (_acceptedV2 == null || _v2LastFence?.taskTermination != null) return;
            if (_suiteStorageDisposed || _acceptedV2.suite.serviceLifecycleId != _host.ServiceLifecycleId
                || _acceptedV2.suite.editorIdentity != _host.EditorIdentity) throw new InvalidOperationException("FLOW_TASK_TERMINATION_OWNER_CHANGED");
            if (!isolatedReport && _suiteStorageWork != null && (_suiteStorageWork.v2?.NativeTask?.IsCompleted != true
                || _suiteStorageWork.v2.Termination == null))
                throw new InvalidOperationException("FLOW_EXECUTOR_WRITER_TERMINATION_UNVERIFIED");
            if (_v2AcceptedBytes?.Exists != true || _v2LastFence == null) throw new InvalidDataException("FLOW_TASK_TERMINATION_CHECKPOINT_MISSING");
            var receipt = new FlowTaskTerminationReceipt { scope = scope, code = code, detail = detail ?? "", status = status,
                observedCommitId = _acceptedV2.commitId, observedRevision = _acceptedV2.revision,
                observedSha256 = _v2AcceptedBytes.IsJournal ? "" : _v2AcceptedBytes.Sha256, observedByteCount = _v2AcceptedBytes.ByteCount, finishedAtUtcMs = _clock(),
                writerIsolation = isolatedReport ? "RevokedBeforePermit" : "Terminated" };
            var fence = V2Host.DecodeV2SessionFence(_v2LastFenceRaw);
            fence.taskTermination = receipt;
            SaveV2Fence(fence, _v2LastFenceRaw);
            if (V2Child is { } timingOwner && V2Host.NativeResources is IFlowV2MethodTimingRevocation revocation)
            {
                try { revocation.DisarmMethodTiming(timingOwner.header.runId); }
                catch (Exception error) { _host.ReportDiagnosticFailure(error); }
            }
            _acceptedV2 = V2ApplyTaskTermination(FlowExecutionDraft.Create(_acceptedV2), receipt, _v2Plan);
            _v2Failure = null; _suiteRecoveryFailed = false; _suiteRecoveryError = "";
            _v2RestoreNeeded = _v2RestoreReconciliationPending = _v2RestoreFixtureReconciliationPending = false;
            _v2ExecuteReady = _v2CancelReady = null; _v2Step = null; _v2StepOccurrence = null;
            try { _collector?.Dispose(); }
            catch (Exception error) { _host.ReportDiagnosticFailure(error); }
            finally { _collector = null; _evidence = null; }
            _v2StartReceipt = OriginalAcceptanceReceipt(FlowStartStatus.Accepted, fence);
            V2ReportFailure("Flow", "Flow 任务已依据原预算终结：scope=" + scope + " code=" + code
                + "；报告/清理未验证项保持原事实。", status == "TimedOut" ? new TimeoutException(code + ": " + detail)
                    : new InvalidOperationException(code + ": " + detail), _acceptedV2.suite.suiteRunId, true, synthetic: true);
        }

        // All report-only stages share the same original permit and resource isolation checks.
        private static bool V2IsReportStoragePhase(string phase) => phase == "ReportIntent"
            || phase == "ReportCommit" || phase == "CaseArchive" || phase == "SuiteReportCommit";

        private bool V2IsolateExpiredReport(SuiteStorageWork work)
        {
            var transaction = work.v2;
            if (!work.failed || !V2CanIsolateReport(work)
                || _acceptedV2?.suite.terminal != false || transaction.NativeTask.IsCompleted
                || !V2IsReportStoragePhase(work.phase)) return false;
            // Revocation + false permit forbid this worker from ever writing the shared
            // checkpoint. Any in-flight export is confined to this run's immutable paths.
            try
            {
                V2TerminateTask(_acceptedV2.activeChild == null ? "Suite" : "Case", "FLOW_TASK_REPORT_TIMEOUT",
                    "原报告工作超时，已撤销尚未授予的检查点写入许可；物理工作未确认结束，其迟到结果不再接纳。", isolatedReport: true);
            }
            catch (Exception error)
            { _host.ReportDiagnosticFailure(error); return false; }
            lock (V2WriterLeaseLock)
                if (V2WriterLeases.TryGetValue(transaction.Path, out var owner) && owner == transaction.WorkId)
                    V2WriterLeases.Remove(transaction.Path);
            RetainIsolatedWork(transaction.NativeTask);
            if (ReferenceEquals(_suiteStorageWork, work)) _suiteStorageWork = null;
            return true;
        }
        private bool V2CanIsolateReport(SuiteStorageWork work) => !_suiteStorageDisposed
            && work.v2.ServiceId == _host.ServiceLifecycleId && work.v2.EditorId == _host.EditorIdentity
            && !work.v2.PermitIssued && !work.v2.Fence.writePermitted && !work.v2.Fence.writeDispatched
            && work.v2.NativeResourceTask == null && _v2LastFence?.storageFailed == true
            && _v2LastFence.storageWorkId == work.v2.WorkId
            && _v2LastFenceRaw == work.v2.ExpectedFenceRaw && _host.GetSessionString(SuiteFenceKey, "") == _v2LastFenceRaw;

        private static FlowSuiteCheckpointV2 V2ApplyTaskTermination(FlowSuiteCheckpointV2 parent, FlowTaskTerminationReceipt receipt, FlowPlan plan)
        {
            if (parent.commitId != receipt.observedCommitId || parent.revision != receipt.observedRevision)
                throw new InvalidDataException("FLOW_TASK_TERMINATION_IDENTITY_MISMATCH");
            var suite = parent.suite;
            if (receipt.scope == "Case" && parent.activeChild == null) throw new InvalidDataException("FLOW_TASK_TERMINATION_CASE_MISSING");
            string executorError = ExecutorOwnsFailure(suite.pendingCompletionCode) ? suite.pendingCompletionCode
                : ExecutorOwnsFailure(suite.errorCode) ? suite.errorCode : "";
            if (parent.activeChild != null)
            {
                var run = parent.activeChild.header;
                var row = suite.caseRuns[suite.cursor];
                row.executionBlocker = V2ChildExecutionBlocker(parent.activeChild);
                row.status = row.originalStatus = receipt.status; row.businessOutcome = run.status;
                row.finishedAtUtcMs = receipt.finishedAtUtcMs;
                row.errorCode = run.error?.code ?? receipt.code; row.detail = run.error?.message ?? receipt.detail;
                row.cleanupOutcome = run.cleanupOutcome == "Verified" || run.cleanupOutcome == "NotRequired" ? run.cleanupOutcome : "Unverified";
                row.evidenceOutcome = run.evidenceOutcome == "Verified" || run.evidenceOutcome == "NotRequired" ? run.evidenceOutcome : "Unverified";
                row.reportOutcome = run.reportOutcome == "Written" ? "Written" : "Unverified";
                row.artifacts = run.artifacts; row.reportDirectory = run.reportDirectory;
                row.summarySha256 = run.artifacts.FirstOrDefault(item => item.kind == "summary")?.sha256 ?? "";
                var faults = CaseFaults(suite, row, parent.activeChild, plan).ToList();
                if (receipt.scope == "Case" && !faults.Any(item => item.code == receipt.code))
                    faults.Add(ResponsibilityFault(suite, row, "Case", receipt.code, receipt.detail, "Finalizing"));
                row.faults = faults.ToArray();
                suite.cursor++;
                parent.activeChild = null;
            }
            foreach (var row in suite.caseRuns.Skip(suite.cursor)) { row.status = "Skipped"; row.detail = "前序任务已终结，本项未执行。"; }
            suite.status = suite.businessOutcome = receipt.status;
            suite.errorCode = suite.pendingCompletionCode = receipt.code; suite.detail = suite.pendingCompletionDetail = receipt.detail;
            if (!string.IsNullOrEmpty(executorError)) suite.errorCode = executorError;
            suite.pendingCompletionStatus = receipt.status;
            suite.terminal = true; suite.stage = "Completed"; suite.finishedAtUtcMs = receipt.finishedAtUtcMs;
            suite.reportOutcome = "Unverified"; suite.reportWorkPending = suite.storageWorkPending = suite.caseVerificationWorkPending = false;
            suite.cleanupOutcome = suite.caseRuns.Take(suite.cursor).All(row => HandoffVerified(row.cleanupOutcome))
                && V2FixturesCleanupVerified(parent) ? "Verified" : "Unverified";
            suite.evidenceOutcome = "Unverified";
            return parent;
        }
    }
}
