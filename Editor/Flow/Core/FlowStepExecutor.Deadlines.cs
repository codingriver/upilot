using System;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        public FlowDeadlineSnapshot ReadDeadlineSnapshot()
        {
            RequireOwnerThread();
            var batch = _sourceBatch;
            if (batch != null && (!batch.terminal || batch.reportOutcome == "Pending"))
                return new FlowDeadlineSnapshot { active = true, operationId = batch.operationId, batchId = batch.batchId,
                    runId = _acceptedV2?.suite.terminal == false ? _acceptedV2.suite.suiteRunId : "", deadlineUtcMs = batch.deadlineUtcMs, phase = "Batch" };
            var suite = _acceptedV2?.suite;
            if (suite?.terminal == false)
                return new FlowDeadlineSnapshot { active = true, operationId = suite.operationId, runId = suite.suiteRunId,
                    deadlineUtcMs = suite.deadlineUtcMs, phase = suite.stage };
            var work = _suiteStorageWork;
            return work == null ? new FlowDeadlineSnapshot() : new FlowDeadlineSnapshot { active = true,
                operationId = OperationId, deadlineUtcMs = work.deadline, phase = work.phase };
        }

        private long SourceBatchExecutionDeadline => _sourceBatch.deadlineUtcMs
            - (_sourceBatch.reportTimeoutMs > 0 ? _sourceBatch.reportTimeoutMs : 5000);

        // This is part of the original owner, not an additional runner. It never invokes
        // business callbacks and runs even when mode, admission or storage cannot advance.
        private void ObserveExecutionDeadlines()
        {
            RequireControlEntry();
            if (_suiteStorageDisposed || _callbackActive || _ticking) return;
            try
            {
                RestoreSourceBatch();
                long now = _clock();
                V2ObserveFinallyDeadline();
                TickSourceBatchReport();
                ObserveSuiteHistory();
                if (SourceBatchActive && _sourcePreparation != null && _sourceBatch.cursor < _sourceBatch.items.Length
                    && now >= _sourceBatch.items[_sourceBatch.cursor].preparationDeadlineUtcMs)
                {
                    var item = _sourceBatch.items[_sourceBatch.cursor];
                    IsolatePreparation();
                    FailSourcePreparation(item, new TimeoutException("FLOW_SOURCE_PREPARATION_TIMEOUT"));
                }
                var work = _suiteStorageWork;
                if (work != null && now >= work.deadline)
                {
                    if (work.v2 != null)
                    {
                        if (!work.failed) FailV2Storage(work, new TimeoutException("FLOW_V2_ORIGINAL_DEADLINE_EXPIRED"));
                        if (!V2IsolateExpiredReport(work))
                        {
                            Interlocked.Exchange(ref work.v2.Revoked, 1);
                            work.v2.Permit.TrySetResult(false);
                            EndUnverifiedExecution("FLOW_V2_STORAGE_TIMEOUT", "原存储工作超过期限；任务结束，物理写入或资源退出尚未确认。");
                            RetainExpiredWork(work.v2.NativeTask);
                            if (ReferenceEquals(_suiteStorageWork, work)) _suiteStorageWork = null;
                        }
                    }
                    else
                    {
                        if (work.restoreV2 != null) Interlocked.Exchange(ref work.restoreV2.Revoked, 1);
                        FailSuiteStorage(new TimeoutException("FLOW_STORAGE_RECOVERY_TIMEOUT"));
                        RetainExpiredWork(work.restoreV2?.NativeTask ?? (Task)work.task);
                        if (ReferenceEquals(_suiteStorageWork, work)) _suiteStorageWork = null;
                    }
                }
                if (SourceBatchActive && now >= _sourceBatch.deadlineUtcMs) { ExpireSourceBatch(); return; }
                if (SourceBatchActive && ExecutionBlocked)
                { FinishSourceBatch("Failed", "FLOW_SOURCE_BATCH_EXECUTION_UNVERIFIED"); return; }
                if (_acceptedV2?.suite.terminal != false || _v2Failure != null) return;
                long hardDeadline = _acceptedV2.suite.deadlineUtcMs;
                if (V2Child != null) hardDeadline = Math.Min(hardDeadline, V2Child.header.caseDeadlineUtcMs);
                if (_v2SafetyStop) hardDeadline = Math.Min(hardDeadline, _v2SafetyReportDeadline);
                if (now >= hardDeadline)
                {
                    if (_suiteStorageWork == null)
                        V2TerminateTask(V2Child == null ? "Suite" : "Case", "FLOW_EXECUTION_DEADLINE_EXPIRED", "原完整任务期限已到，停止剩余执行、清理和报告。");
                    else EndUnverifiedExecution("FLOW_EXECUTION_DEADLINE_EXPIRED", "原完整任务期限已到，存储或资源退出尚未确认。");
                    return;
                }
                if (_suiteStorageWork != null || _v2SafetyStop) return;
                if (V2TickNormalDeadline()) return;
                if (V2Record != null && V2Record.stage != "Completed" && V2Child.header.stage != "Finalizing"
                    && now >= V2CurrentDeadline) V2TimeoutAction();
            }
            catch (Exception error)
            {
                EndUnverifiedExecution("FLOW_DEADLINE_FINALIZATION_FAILED", error.Message, "Failed");
                if (SourceBatchActive) FinishSourceBatch("Failed", "FLOW_DEADLINE_FINALIZATION_FAILED", error.Message);
                _host.ReportDiagnosticFailure(error);
            }
        }

        private void RetainExpiredWork(Task task)
        {
            RetainIsolatedWork(task);
        }

        private void ExpireSourceBatch()
        {
            if (!SourceBatchActive) return;
            _sourceBatch.cancelRequested = true;
            _sourceBatch.errorCode = "FLOW_SOURCE_BATCH_TIMEOUT";
            if (_acceptedV2?.suite.terminal == false)
                EndUnverifiedExecution("FLOW_SOURCE_BATCH_TIMEOUT", "整批硬期限已到；剩余步骤、Finally 和报告不再获得额外预算。");
            FinishSourceBatch("TimedOut", "FLOW_SOURCE_BATCH_TIMEOUT");
        }

        // An unresolved writer can block successor admission, never completion of its task.
        // This does not claim physical cancellation or permit replay after Reload.
        private void EndUnverifiedExecution(string code, string detail, string status = "TimedOut")
        {
            _v2Failure = _suiteRecoveryError = code;
            _suiteRecoveryFailed = true; _suiteRecoveryPending = false;
            _v2ExecuteReady = _v2CancelReady = null;
            _v2SafetyStop = true; _v2FinallyRevoked = true;
            var work = _suiteStorageWork;
            if (work?.v2 != null)
            {
                Interlocked.Exchange(ref work.v2.Revoked, 1);
                work.v2.Permit.TrySetResult(false);
                if (work.v2.NativeResourceTask != null) _v2UnverifiedNativeWork = work.v2;
            }
            if (work?.restoreV2 != null) Interlocked.Exchange(ref work.restoreV2.Revoked, 1);
            if (work != null)
            {
                RetainIsolatedWork(work.v2?.NativeTask ?? work.restoreV2?.NativeTask ?? (Task)work.task);
                if (ReferenceEquals(_suiteStorageWork, work)) _suiteStorageWork = null;
            }
            if (_acceptedV2?.suite.terminal != false) return;
            var receipt = new FlowTaskTerminationReceipt { scope = "Suite", code = code, detail = detail ?? "", status = status,
                observedCommitId = _acceptedV2.commitId, observedRevision = _acceptedV2.revision,
                observedSha256 = _v2AcceptedBytes?.IsJournal == true ? "" : _v2AcceptedBytes?.Sha256 ?? "",
                observedByteCount = _v2AcceptedBytes?.ByteCount ?? 0, finishedAtUtcMs = _clock(), writerIsolation = "Unresolved" };
            _acceptedV2 = V2ApplyTaskTermination(FlowExecutionDraft.Create(_acceptedV2), receipt, _v2Plan);
            _acceptedV2.suite.cleanupOutcome = "Unverified";
            if (_v2LastFence != null)
            {
                try
                {
                    var fence = V2Host.DecodeV2SessionFence(_v2LastFenceRaw);
                    fence.storageFailed = true; fence.errorCode = code; fence.taskTermination = receipt;
                    SaveV2Fence(fence, _v2LastFenceRaw);
                }
                catch (Exception error) { _host.ReportDiagnosticFailure(error); }
            }
        }
    }
}
