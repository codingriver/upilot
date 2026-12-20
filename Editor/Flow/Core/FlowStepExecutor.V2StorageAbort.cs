using System;
using System.IO;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private FlowStorageAbortReceipt V2NewStorageAbort() =>
            _v2SafetyCode != "STEP_COMPILATION_STARTED" && _v2SafetyCode != "STEP_STOPPED_IMMEDIATELY" && _v2SafetyCode != "FLOW_FINALLY_TIMEOUT" ? null
            : new FlowStorageAbortReceipt { code = _v2SafetyCode, requestedAtUtcMs = _v2SafetyRequestedAt,
                releaseDeadlineUtcMs = _v2SafetyDeadline, reportDeadlineUtcMs = _v2SafetyReportDeadline };

        private V2StorageResult V2ObserveInterruptedCheckpoint(V2StorageTransaction transaction,
            FlowCheckpointFileSnapshot predecessor, FlowV2CheckpointValidator.VerifiedPlanContext plan, Action guard)
        {
            var bytes = new FlowCheckpointFileStore(transaction.Path).Read(guard);
            var prepared = transaction.Prepared.Task.Status == TaskStatus.RanToCompletion
                ? transaction.Prepared.Task.GetAwaiter().GetResult().Prepared : null;
            if (bytes.IsJournal)
            {
                var observed = bytes.Decode(_evidenceProjectRoot, guard);
                if (observed.suite.suiteRunId != transaction.Fence.suiteRunId || observed.suite.operationId != transaction.Fence.operationId
                    || observed.suite.serviceLifecycleId != transaction.ServiceId || observed.suite.editorIdentity != transaction.EditorId
                    || observed.revision != transaction.Revision && observed.revision != transaction.Revision - 1)
                    throw new InvalidDataException("FLOW_JOURNAL_ORIGINAL_SEQUENCE_UNRESOLVED");
                return new V2StorageResult { Candidate = observed, Readback = bytes };
            }
            bool original = predecessor != null && predecessor.Exists && predecessor.Matches(bytes);
            bool candidate = transaction.PermitIssued && prepared != null && bytes.Exists
                && bytes.ByteCount == prepared.ByteCount && bytes.Sha256 == prepared.Sha256;
            if (!original && !candidate) throw new InvalidDataException("FLOW_V2_ABORT_CHECKPOINT_BYTES_UNVERIFIED");
            var parent = bytes.Decode(_evidenceProjectRoot, guard);
            if (parent.commitId != (original ? transaction.PreviousCommitId : transaction.Fence.commitId)
                || parent.revision != (original ? transaction.Revision - 1 : transaction.Revision)
                || parent.suite.suiteRunId != transaction.Fence.suiteRunId || parent.suite.operationId != transaction.Fence.operationId
                || parent.suite.serviceLifecycleId != transaction.ServiceId || parent.suite.editorIdentity != transaction.EditorId)
                throw new InvalidDataException("FLOW_V2_ABORT_CHECKPOINT_IDENTITY_UNVERIFIED");
            var validation = FlowV2CheckpointValidator.ValidateOwnedSuite(parent, plan);
            if (!validation.StructurallyValid) throw new InvalidDataException("FLOW_V2_ABORT_CHECKPOINT_INVALID", validation.Exception);
            guard();
            return new V2StorageResult { Candidate = parent, Readback = bytes };
        }

        private void V2CompleteFailedStorage(SuiteStorageWork work, V2TerminationReceipt termination)
        {
            var transaction = work.v2;
            try
            {
                if (termination.WorkId != transaction.WorkId || termination.WorkerId != transaction.WorkerId)
                    throw new InvalidDataException("FLOW_V2_TERMINATION_RECEIPT_MISMATCH");
                if (transaction.ServiceId != _host.ServiceLifecycleId || transaction.EditorId != _host.EditorIdentity)
                    throw new InvalidDataException("FLOW_V2_ABORT_OWNER_CHANGED");
                RequireV2FenceRaw(transaction.ExpectedFenceRaw);
                var fence = transaction.Fence;
                fence.storagePending = false; fence.terminationReceiptId = termination.ReceiptId;
                fence.detail = "Original worker terminated; interrupted write remains unverified unless exact abort-only evidence is present.";
                // Termination is truthful even for late, native or unrecoverable failures. It
                // alone never clears storageFailed or grants successor execution.
                SaveV2Fence(fence, transaction.ExpectedFenceRaw);
                transaction.ExpectedFenceRaw = _v2LastFenceRaw;
                V2JournalStorageAbort(fence, "Terminated", "原写入者已结束；写入、资源和收尾验证分别判定。");
                if (V2CanIsolateReport(work)
                    && _acceptedV2?.suite.terminal == false
                    && V2IsReportStoragePhase(work.phase))
                {
                    V2TerminateTask(_acceptedV2.activeChild == null ? "Suite" : "Case",
                        "FLOW_TASK_REPORT_FAILED", "原报告工作已结束且未取得检查点写入许可；任务失败，不封锁无关新任务。", "Failed");
                    return;
                }
                if (transaction.AbortObservationError != null)
                    V2ReportFailure("Flow", "Interrupted checkpoint observation failed.", transaction.AbortObservationError, fence.suiteRunId, true);
                var abort = transaction.Abort;
                if (!transaction.CheckpointOnly || transaction.Adopted || abort == null
                    || termination.CompletedAt >= transaction.Deadline || _clock() >= transaction.Deadline
                    || _clock() >= abort.reportDeadlineUtcMs) return;
                var observed = transaction.NativeTask.Status == TaskStatus.RanToCompletion
                    ? transaction.NativeTask.GetAwaiter().GetResult() : transaction.AbortResult;
                if (observed == null || observed.Candidate.suite.terminal
                    || (_acceptedV2?.commitId ?? "") != transaction.PreviousCommitId) return;
                // The exact selected candidate can already contain a narrower report budget
                // that the pre-adoption owner had not seen. Preserve that original bound too.
                if (observed.Candidate.suite.reportDeadlineUtcMs > 0)
                    abort.reportDeadlineUtcMs = Math.Min(abort.reportDeadlineUtcMs, observed.Candidate.suite.reportDeadlineUtcMs);
                if (observed.Candidate.activeChild?.header.finalizationDeadlineUtcMs > 0)
                    abort.reportDeadlineUtcMs = Math.Min(abort.reportDeadlineUtcMs, observed.Candidate.activeChild.header.finalizationDeadlineUtcMs);
                abort.releaseDeadlineUtcMs = Math.Min(abort.releaseDeadlineUtcMs, abort.reportDeadlineUtcMs);
                if (_clock() >= abort.reportDeadlineUtcMs) return;
                abort.observedCommitId = observed.Candidate.commitId; abort.observedRevision = observed.Candidate.revision;
                abort.observedSha256 = observed.Readback.IsJournal ? "" : observed.Readback.Sha256; abort.observedByteCount = observed.Readback.ByteCount;
                abort.terminatedAtUtcMs = termination.CompletedAt;
                fence.storageAbort = abort;
                fence.detail = "Original worker and exact checkpoint bytes verified; only abort finalization is authorized under original deadlines.";
                SaveV2Fence(fence, transaction.ExpectedFenceRaw);
                transaction.ExpectedFenceRaw = _v2LastFenceRaw;
                V2JournalStorageAbort(fence, "AbortOnlyVerified", "检查点已核验；仅允许原期限内中止收尾，旧业务回调不会重放。");
                if (!_suiteStorageDisposed) V2AdoptStorageAbort(observed.Candidate, observed.Readback, abort);
            }
            catch (Exception error)
            {
                V2ReportFailure("Flow", "Failed to persist original writer termination/abort evidence; execution remains frozen.", error,
                    transaction.Fence.suiteRunId, true);
            }
        }

        private void V2AdoptStorageAbort(FlowSuiteCheckpointV2 parent, FlowCheckpointFileSnapshot bytes, FlowStorageAbortReceipt abort)
        {
            if (_clock() >= abort.reportDeadlineUtcMs || abort.reportDeadlineUtcMs > parent.suite.deadlineUtcMs
                || parent.suite.reportDeadlineUtcMs > 0 && abort.reportDeadlineUtcMs > parent.suite.reportDeadlineUtcMs
                || parent.activeChild?.header.finalizationDeadlineUtcMs > 0 && abort.reportDeadlineUtcMs > parent.activeChild.header.finalizationDeadlineUtcMs
                || parent.activeChild != null && abort.reportDeadlineUtcMs > parent.activeChild.header.caseDeadlineUtcMs)
                throw new InvalidDataException("FLOW_V2_ABORT_ORIGINAL_DEADLINE_EXPIRED");
            _acceptedV2 = parent; _v2AcceptedBytes = bytes;
            _executionJournal = null; // Rebuild append caches from the original observed revision, never replay interrupted work.
            _v2SafetyStop = true; _v2SafetyCode = abort.code; _v2SafetyRequestedAt = abort.requestedAtUtcMs;
            _v2SafetyDeadline = abort.releaseDeadlineUtcMs; _v2SafetyReportDeadline = abort.reportDeadlineUtcMs;
            _v2Step = null; _v2StepOccurrence = null; _v2ExecuteReady = null; _v2CancelReady = null;
            _v2RestoreNeeded = false; _v2RestoreReconciliationPending = false;
            _v2RestoreFixtureReconciliationPending = false; _v2RestoreCaptureIds = Array.Empty<string>();
            _suiteRecoveryPending = false; _suiteRecoveryFailed = false; _suiteRecoveryError = ""; _v2Failure = null;
            _v2StartReceipt = OriginalAcceptanceReceipt(FlowStartStatus.Accepted, _v2LastFence);
        }

        private void V2JournalStorageAbort(FlowV2SessionFence fence, string outcome, string detail)
        {
            if (!(_host is IFlowJournalHost sink)) return;
            try
            {
                sink.WriteFlowJournal(new FlowJournalEvent {
                    eventType = "checkpoint.interrupted", operationId = fence.operationId, suiteRunId = fence.suiteRunId,
                    commitId = fence.commitId, phase = fence.storagePhase, level = "INFO", outcome = outcome,
                    detail = detail + " workId=" + fence.storageWorkId + " workerId=" + fence.workerIdentity
                        + " terminationReceiptId=" + fence.terminationReceiptId
                        + " observedCommitId=" + (fence.storageAbort?.observedCommitId ?? "") });
            }
            catch (Exception error) { try { _host.ReportDiagnosticFailure(error); } catch { } }
        }
    }
}
