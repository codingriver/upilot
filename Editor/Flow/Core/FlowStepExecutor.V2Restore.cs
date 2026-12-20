using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private bool _v2RestoreReconciliationPending;
        private string[] _v2RestoreCaptureIds = Array.Empty<string>();
        private sealed class V2RestoreResult
        {
            internal FlowSuiteCheckpointV2 Parent;
            internal FlowCheckpointFileSnapshot Bytes;
            internal FlowPlan Plan;
        }
        private sealed class V2RestoreTransaction
        {
            internal string RawFence, WorkId, WorkerId, ServiceId, EditorId, RevocationCode, ArchiveCaseId, ArchiveRunId;
            internal long Deadline;
            internal int Revoked;
            internal FlowV2SessionFence Fence;
            internal Task<V2RestoreResult> NativeTask;
            internal V2TerminationReceipt Termination;
        }

        private bool V2TryBeginRestore()
        {
            string raw = _host.GetSessionString(SuiteFenceKey, "");
            if (string.IsNullOrEmpty(raw)) return false;
            // Inspect a discriminator only. Any malformed record stays unresolved, never a
            // vanished same-session fence or permission to fall back to a standalone child.
            try
            {
                var parsed = FlowJsonCodec.ParseObject(raw);
                var version = FlowJsonSchema.Property(parsed, "storageFormatVersion");
                if (version == null) throw new InvalidDataException("FLOW_V2_SESSION_VERSION_REQUIRED");
                if (version.Value != "2") throw new InvalidDataException("FLOW_V2_SESSION_VERSION_UNSUPPORTED");
                var fence = V2Host.DecodeV2SessionFence(raw);
                if (fence == null || V2Host.EncodeV2SessionFence(fence) != raw || fence.storageFormatVersion != 2
                    || (fence.phaseProtocolVersion != 1 && fence.phaseProtocolVersion != 3) || fence.storePath != Path.GetFullPath(_suiteStoragePath))
                    throw new InvalidDataException("FLOW_V2_SESSION_FENCE_INVALID");
                _v2LastFence = fence;
                _v2LastFenceRaw = raw;
                _v2StartReceipt = OriginalAcceptanceReceipt(FlowStartStatus.Unverified, fence);
                if (fence.taskTermination?.writerIsolation == "Unresolved")
                    throw new InvalidDataException(fence.taskTermination.code + ": " + fence.taskTermination.detail);
                if (fence.taskTermination?.writerIsolation != "RevokedBeforePermit"
                    && (fence.storagePending || string.IsNullOrWhiteSpace(fence.workerIdentity) || string.IsNullOrWhiteSpace(fence.terminationReceiptId)))
                    throw new InvalidDataException("FLOW_V2_WRITER_TERMINATION_UNVERIFIED");
                if (fence.storageAbort == null && fence.taskTermination == null && (fence.storageFailed || !fence.prepareDispatched || !fence.writePermitted || !fence.writeDispatched
                    || fence.preparedByteCount <= 0))
                    throw new InvalidDataException("FLOW_V2_STORAGE_RESULT_UNVERIFIED");
                if (fence.serviceLifecycleId != _host.ServiceLifecycleId || fence.editorIdentity != _host.EditorIdentity)
                    throw new InvalidDataException("FLOW_V2_RESTORE_OWNER_CHANGED");
                BeginV2ParentRestore(raw, fence);
            }
            catch (Exception error)
            {
                _suiteRecoveryPending = false; _suiteRecoveryFailed = true;
                _suiteRecoveryError = "FLOW_V2_RESTORE_UNVERIFIED"; _v2Failure = _suiteRecoveryError;
                _v2StartReceipt = new FlowStartReceipt(FlowStartStatus.Unverified, _v2StartReceipt?.SuiteRunId ?? "",
                    _v2StartReceipt?.OperationId ?? "", _v2StartReceipt?.CommitId ?? "", _suiteRecoveryError);
                V2ReportFailure("Flow", "The original parent/session receipts do not authorize restoration. "
                    + V2DiagnosticContext(), error, _v2StartReceipt?.SuiteRunId ?? "", true);
            }
            return true;
        }
        private void BeginV2ParentRestore(string raw, FlowV2SessionFence fence)
        {
            var transaction = new V2RestoreTransaction { RawFence = raw, Fence = fence,
                WorkId = Guid.NewGuid().ToString("N"), WorkerId = Guid.NewGuid().ToString("N"),
                ServiceId = fence.serviceLifecycleId, EditorId = fence.editorIdentity,
                Deadline = Math.Min(checked(_clock() + ReadTimeouts.recoveryMs), fence.taskTermination != null ? long.MaxValue : fence.storageAbort?.reportDeadlineUtcMs ?? long.MaxValue) };
            var work = new SuiteStorageWork { phase = "RecoveryRead", commitId = fence.commitId, deadline = transaction.Deadline, restoreV2 = transaction };
            string path = Path.GetFullPath(_suiteStoragePath); var clock = _clock;
            var workerEligibility = V2Host.CaptureWorkerEligibility(transaction.ServiceId, transaction.EditorId)
                ?? throw new InvalidOperationException("FLOW_V2_WORKER_ELIGIBILITY_REQUIRED");
            _suiteStorageWork = work; _suiteRecoveryPending = true;
            void Guard()
            {
                if (Volatile.Read(ref transaction.Revoked) != 0 && !string.IsNullOrEmpty(transaction.RevocationCode))
                    throw new InvalidOperationException(transaction.RevocationCode);
                if (Volatile.Read(ref transaction.Revoked) != 0 || clock() >= transaction.Deadline || !workerEligibility())
                    throw new TimeoutException("FLOW_V2_RESTORE_OBSERVATION_EXPIRED");
            }
            var lifetime = _lifetimeRestoreInputs;
            transaction.NativeTask = Task.Run(() => {
                RequireLifetimeSelection(lifetime, path, Guard);
                var bytes = new FlowCheckpointFileStore(path).Read(Guard);
                var abort = fence.storageAbort;
                if (!bytes.Exists || !bytes.IsJournal && (bytes.ByteCount != (fence.taskTermination?.observedByteCount ?? abort?.observedByteCount ?? fence.preparedByteCount)
                    || bytes.Sha256 != (fence.taskTermination?.observedSha256 ?? abort?.observedSha256 ?? fence.preparedSha256)))
                    throw new InvalidDataException("FLOW_V2_PARENT_RECEIPT_BYTES_MISMATCH");
                var parent = bytes.Decode(_evidenceProjectRoot, Guard);
                if (parent.phaseProtocolVersion != fence.phaseProtocolVersion || parent.commitId != (fence.taskTermination?.observedCommitId ?? abort?.observedCommitId ?? fence.commitId)
                    || parent.revision != (fence.taskTermination?.observedRevision ?? abort?.observedRevision ?? fence.revision)
                    || parent.suite.suiteRunId != fence.suiteRunId || parent.suite.operationId != fence.operationId
                    || parent.suite.serviceLifecycleId != fence.serviceLifecycleId || parent.suite.editorIdentity != fence.editorIdentity
                    || !FlowExecutionJournal.IsJournal(parent.storageFormatVersion) && parent.acceptedPlan.sha256 != fence.planHash)
                    throw new InvalidDataException("FLOW_V2_PARENT_RECEIPT_IDENTITY_MISMATCH");
                InheritAcceptanceOrigin(fence.acceptanceOrigin, parent.suite);
                var artifact = parent.acceptedPlan;
                var decoded = FlowExecutionJournal.IsJournal(parent.storageFormatVersion)
                    ? new FlowCompiledPlanReader().ReadTrusted(artifact)
                    : new FlowCompiledPlanReader().Read(artifact.canonicalJson, artifact.hashFormat, artifact.sha256, artifact.sourceJson, artifact.sourceMapJson);
                if (!decoded.Ok) throw new InvalidDataException("FLOW_V2_RESTORE_ARTIFACT_INVALID", decoded.Exception);
                Guard();
                // 仅在本次恢复事务内复用精确原始产物的解码结果，不重复编译同一冻结计划。
                var verifiedPlan = new FlowV2CheckpointValidator.VerifiedPlanContext(decoded.Plan, artifact);
                if (!FlowExecutionJournal.IsJournal(parent.storageFormatVersion))
                {
                    var structural = FlowV2CheckpointValidator.ValidateOwnedSuite(parent, verifiedPlan);
                    if (!structural.StructurallyValid) throw new InvalidDataException("FLOW_V2_PARENT_INVALID", structural.Exception);
                }
                // New parents carry exact child isolation receipts. Legacy children are read
                // once for native ownership, never to certify report/evidence completeness.
                foreach (var row in parent.suite.caseRuns.Take(parent.suite.cursor))
                {
                    if (row.executionBlocker != null) continue;
                    transaction.ArchiveCaseId = row.caseId; transaction.ArchiveRunId = row.runId;
                    string archive = Path.Combine(path + ".history", parent.suite.suiteRunId, row.runId + ".json");
                    var original = new FlowCheckpointFileStore(archive).Read(Guard).Decode(_evidenceProjectRoot, Guard);
                    if (original.suite.suiteRunId != parent.suite.suiteRunId || original.activeChild?.header.runId != row.runId
                        || original.suite.operationId != parent.suite.operationId)
                        throw new InvalidDataException("FLOW_V2_PRIOR_CASE_IDENTITY_MISMATCH");
                    row.executionBlocker = V2ChildExecutionBlocker(original.activeChild);
                }
                transaction.ArchiveCaseId = transaction.ArchiveRunId = "";
                if (fence.taskTermination != null) parent = V2ApplyTaskTermination(parent, fence.taskTermination, decoded.Plan);
                if (parent.suite.terminal) V2VerifyTerminalRestore(parent, bytes, path, Guard);
                Guard();
                return new V2RestoreResult { Parent = parent, Bytes = bytes, Plan = decoded.Plan };
            });
            transaction.NativeTask.ContinueWith(ended => {
                Volatile.Write(ref transaction.Termination, new V2TerminationReceipt(transaction.WorkerId, transaction.WorkId, clock()));
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        private bool TickV2Restore(SuiteStorageWork work)
        {
            var transaction = work.restoreV2;
            if (_suiteStorageDisposed || transaction.ServiceId != _host.ServiceLifecycleId || transaction.EditorId != _host.EditorIdentity
                || _clock() >= transaction.Deadline) Interlocked.Exchange(ref transaction.Revoked, 1);
            if (!transaction.NativeTask.IsCompleted || Volatile.Read(ref transaction.Termination) == null) return true;
            bool waitingForAdmission = false;
            try
            {
                var result = transaction.NativeTask.GetAwaiter().GetResult();
                VerifyLifetimeStorageInputs(_lifetimeRestoreInputs);
                var termination = Volatile.Read(ref transaction.Termination);
                if (Volatile.Read(ref transaction.Revoked) != 0 || termination.CompletedAt >= transaction.Deadline
                    || termination.WorkerId != transaction.WorkerId || termination.WorkId != transaction.WorkId
                    || _host.GetSessionString(SuiteFenceKey, "") != transaction.RawFence)
                    throw new InvalidDataException("FLOW_V2_RESTORE_CURRENT_RECEIPT_CHANGED");
                // A verified completed parent is adopted as read-only history in this Domain.
                // It preserves the original Failed/TimedOut/etc. result and performs no recovery
                // callbacks, registration factories, invocation recovery or native reconciliation.
                if (result.Parent.suite.terminal)
                {
                    _v2Plan = result.Plan; _acceptedV2 = result.Parent; _v2AcceptedBytes = result.Bytes;
                    V2JournalRestored();
                    _v2CancelRequested = transaction.Fence.acceptanceCancel != null;
                    _suiteRecoveryPending = false; _suiteRecoveryFailed = false; _suiteRecoveryError = ""; _v2Failure = null;
                    _v2RestoreNeeded = false; _v2RestoreReconciliationPending = false;
                    _v2RestoreFixtureReconciliationPending = false; _v2RestoreCaptureIds = Array.Empty<string>();
                    _v2ExecuteReady = null; _v2CancelReady = null; _v2Step = null; _v2StepOccurrence = null; _v2NextPoll = 0;
                    // This receipt retains original acceptance only. A successor still passes
                    // CaptureHandoffPredecessor and its physical archive/resource checks.
                    _v2StartReceipt = OriginalAcceptanceReceipt(FlowStartStatus.Accepted, transaction.Fence);
                    var diagnostic = GetHandoffDiagnostic();
                    if (diagnostic.blocksSuccessor)
                        V2ReportWarning("Flow", "已恢复上次 Flow 终态；执行器仍存在未隔离的资源或所有权问题，后续任务暂不能启动。"
                            + " 原始错误码=" + result.Parent.suite.errorCode + " 原始原因：" + result.Parent.suite.detail
                            + " 交接详情：" + diagnostic.detail
                            + " 请按“诊断中心”里的 Executor 故障检查原资源和检查点；普通任务失败不要求重置执行器。", result.Parent.suite.suiteRunId);
                    return true;
                }
                string rejection;
                if (_host is IFlowV2RestoreAdmissionHost restoreAdmission)
                {
                    rejection = restoreAdmission.CheckAcceptedRestoreAdmission(this, result.Plan,
                        transaction.ServiceId, out bool pending);
                    if (string.IsNullOrEmpty(rejection) && pending)
                    { waitingForAdmission = true; return true; }
                }
                else rejection = V2Host.CheckAcceptedObservationAdmission(this, result.Plan);
                if (!string.IsNullOrEmpty(rejection)) throw new InvalidOperationException(rejection);
                if (transaction.Fence.storageAbort != null)
                {
                    // Only framework-owned abort finalization: no business factories, Restore,
                    // Execute, phase planners or adoption callback from the interrupted write.
                    _v2Plan = result.Plan;
                    V2AdoptStorageAbort(result.Parent, result.Bytes, transaction.Fence.storageAbort);
                    V2JournalStorageAbort(transaction.Fence, "AbortOnlyRestored", "重载后核验原检查点；沿原截止时间中止收尾。");
                    return true;
                }
                var finalExit = V2FinalEditModeExit(result.Plan, result.Parent);
                // Completed project Steps may have new assemblies after the deferred compile.
                // Only this already-dispatched built-in can resume, with its exact original revision.
                if (finalExit != null) V2VerifyActionRegistration(finalExit);
                else if (!V2OnlySuiteReportRemains(result.Parent)) V2VerifyRegistrations(result.Plan);
                // Persisted IDs cannot recreate a lost domain-local caller credential.
                var invocation = V2Invocation(result.Plan, new FlowInvocationIdentity(result.Parent.suite));
                if (invocation != FlowInvocationDisposition.NotRequired && invocation != FlowInvocationDisposition.Authorized)
                    throw new InvalidOperationException("FLOW_ORIGINAL_INVOCATION_RESTORE_FORBIDDEN");
                _v2Plan = result.Plan; _acceptedV2 = result.Parent; _v2AcceptedBytes = result.Bytes;
                V2JournalRestored();
                _v2CancelRequested = transaction.Fence.acceptanceCancel != null;
                _suiteRecoveryPending = false; _suiteRecoveryFailed = false; _suiteRecoveryError = ""; _v2Failure = null;
                _v2ExecuteReady = null; _v2CancelReady = null; _v2Step = null; _v2StepOccurrence = null; _v2NextPoll = 0;
                _v2RestoreNeeded = V2Record != null && V2Record.startedAtUtcMs > 0 && V2Record.stage != "Completed";
                _v2RestoreReconciliationPending = result.Parent.activeChild != null;
                _v2RestoreFixtureReconciliationPending = result.Parent.phaseProtocolVersion == 3;
                _v2RestoreCaptureIds = result.Parent.activeChild?.resourceReceipts.Where(item => item.kind == "Capture"
                    && (V2FactBool(item.ownedFactsJson, "acquired") || !string.IsNullOrEmpty(V2Fact(item.ownedFactsJson, "sessionId"))
                        || item.operation == "Acquire" && !string.IsNullOrEmpty(V2Fact(item.ownedFactsJson, "credentialPath"))))
                    .Select(item => item.resourceId).ToArray() ?? Array.Empty<string>();
                var run = result.Parent.activeChild?.header;
                if (run != null && (run.compilationStartedAtUtcMs > 0 || run.immediateStopRequestedAtUtcMs > 0))
                {
                    _v2SafetyStop = true;
                    _v2SafetyCode = V2FinallyTotalExpired(run) ? "FLOW_FINALLY_TIMEOUT"
                        : run.compilationStartedAtUtcMs > 0 ? "STEP_COMPILATION_STARTED" : "STEP_STOPPED_IMMEDIATELY";
                    _v2SafetyRequestedAt = run.compilationStartedAtUtcMs > 0 ? run.compilationStartedAtUtcMs : run.immediateStopRequestedAtUtcMs;
                    _v2SafetyDeadline = Math.Min(run.caseDeadlineUtcMs, checked(_v2SafetyRequestedAt + RuntimeTimeouts.stopReleaseMs));
                    if (_v2SafetyCode == "FLOW_FINALLY_TIMEOUT") _v2SafetyDeadline = Math.Min(_v2SafetyDeadline, run.finallyDeadlineUtcMs);
                    if (V2Record?.cleanupStartedAtUtcMs > 0) _v2SafetyDeadline = Math.Min(_v2SafetyDeadline, V2CurrentDeadline);
                    _v2SafetyReportDeadline = run.finalizationDeadlineUtcMs;
                }
                _v2StartReceipt = OriginalAcceptanceReceipt(_v2RestoreFixtureReconciliationPending ? FlowStartStatus.Unverified : FlowStartStatus.Accepted, transaction.Fence);
            }
            catch (Exception error)
            {
                _suiteRecoveryPending = false; _suiteRecoveryFailed = true; _suiteRecoveryError = "FLOW_V2_RESTORE_UNVERIFIED";
                _v2Failure = _suiteRecoveryError;
                _v2StartReceipt = OriginalAcceptanceReceipt(FlowStartStatus.Unverified, transaction.Fence, _suiteRecoveryError);
                V2ReportFailure("Flow", "Parent-only restoration failed; no child or callback was substituted. "
                    + V2DiagnosticContext() + " restoreWorkId=" + transaction.WorkId + " restoreWorkerId=" + transaction.WorkerId
                    + " archiveCaseId=" + (transaction.ArchiveCaseId ?? "") + " archiveRunId=" + (transaction.ArchiveRunId ?? "")
                    + " deadlineUtcMs=" + transaction.Deadline.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " revocationCode=" + (transaction.RevocationCode ?? ""), error,
                    transaction.Fence.suiteRunId, true);
            }
            finally { if (!waitingForAdmission && ReferenceEquals(_suiteStorageWork, work)) _suiteStorageWork = null; }
            return true;
        }

        // History integrity only: cleanup/evidence and native observation outcomes are retained
        // facts, not prerequisites for displaying a terminal result. The original Session,
        // writer termination, identities, archive bytes and artifact hashes remain mandatory.
        // Successor admission independently requires all strict handoff checks.
        private void V2VerifyTerminalRestore(FlowSuiteCheckpointV2 parent, FlowCheckpointFileSnapshot bytes,
            string path, Action guard)
        {
            var suite = parent.suite;
            if (!suite.terminal || suite.stage != "Completed" || suite.finishedAtUtcMs <= 0 || parent.activeChild != null
                || suite.storageWorkPending || suite.caseVerificationWorkPending || suite.persistenceOutcome != "Verified")
                throw new InvalidDataException("FLOW_V2_TERMINAL_RESTORE_CHECKPOINT_INCOMPLETE");
            guard();
        }

        private static void V2VerifyTerminalRestoreChild(FlowSuiteCheckpointV2 archived,
            FlowSuiteCheckpointV2 parent, FlowStepSuiteCaseResult row, Action guard)
        {
            guard();
            var structural = FlowV2CheckpointValidator.ValidateSuite(archived);
            if (!structural.StructurallyValid) throw new InvalidDataException("FLOW_V2_TERMINAL_RESTORE_CHILD_INVALID", structural.Exception);
            var child = archived.activeChild;
            if (child?.header == null || !child.header.terminal || child.header.stage != "Completed" || child.header.finishedAtUtcMs <= 0)
                throw new InvalidDataException("FLOW_V2_TERMINAL_RESTORE_CHILD_INCOMPLETE: caseId=" + row.caseId + " runId=" + row.runId);
            if (archived.suite.operationId != parent.suite.operationId
                || archived.suite.serviceLifecycleId != parent.suite.serviceLifecycleId || archived.suite.editorIdentity != parent.suite.editorIdentity
                || child.header.operationId != parent.suite.operationId || child.header.serviceLifecycleId != parent.suite.serviceLifecycleId
                || child.header.editorIdentity != parent.suite.editorIdentity || child.header.reportOutcome != row.reportOutcome
                || child.header.cleanupOutcome != row.cleanupOutcome || child.header.evidenceOutcome != row.evidenceOutcome
                || child.phaseReceipts == null || child.actionRuntime == null || child.resourceReceipts == null)
                throw new InvalidDataException("FLOW_V2_TERMINAL_RESTORE_CHILD_IDENTITY_MISMATCH: caseId=" + row.caseId + " runId=" + row.runId);
            // Unknown callback/resource observations remain unknown. This branch never
            // restores callbacks, reconciles native resources or grants another execution.
            foreach (var artifact in child.header.artifacts) FlowV2ReportFiles.Verify(artifact, guard);
            foreach (var artifact in child.header.registeredArtifacts) FlowV2ReportFiles.Verify(artifact, guard);
            guard();
        }

        private bool V2TickRestoreReconciliation()
        {
            if (!_v2RestoreReconciliationPending) return false;
            RequireV2FenceRaw(_v2LastFenceRaw);
            _v2RestoreReconciliationPending = false;
            if (V2Child == null) return false;
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            bool changed = false, unconfirmedAction = false;
            var fence = _v2LastFence;
            if (fence.callbackDispatched && fence.callbackCommitId == candidate.commitId)
            {
                var resource = candidate.activeChild.resourceReceipts.SingleOrDefault(item => item.ticketId == fence.phaseTicketId);
                if (resource != null && resource.state == "IntentCommitted")
                { resource.state = "Unknown"; resource.verified = false; changed = unconfirmedAction = true; }
                var phase = candidate.activeChild.phaseReceipts.SingleOrDefault(item => item.ticketId == fence.phaseTicketId);
                if (phase != null && phase.state == "IntentCommitted")
                { phase.state = "Unknown"; changed = unconfirmedAction = true; }
            }
            // Snapshot native target bindings are process/domain objects. Without the original
            // binding an undispatched acquisition is explicitly unresolved; never rerun selectors.
            foreach (var resource in candidate.activeChild.resourceReceipts.Where(item => item.kind == "Snapshot"
                && item.state == "IntentCommitted" && item.operation == "Acquire"))
            { resource.state = "Unknown"; resource.verified = false; changed = unconfirmedAction = true; }
            // All native UTF ownership is tied to the original Flow domain. Even a
            // previously accepted but undispatched ticket cannot start a new native run,
            // flush evidence, cancel or reattach callbacks after this owner was rebuilt.
            foreach (var resource in candidate.activeChild.resourceReceipts.Where(item => item.kind == "UnityTestRun" && !item.verified))
            {
                resource.state = "Unknown"; resource.verified = false;
                if (string.IsNullOrEmpty(resource.errorCode)) resource.errorCode = "FLOW_UTF_RESTORE_OWNERSHIP_UNKNOWN";
                changed = unconfirmedAction = true;
            }
            var record = V2Record;
            if (record != null && record.stage != "Completed")
            {
                var runtime = V2Runtime;
                unconfirmedAction |= runtime.executeDispatched && !runtime.executeObserved
                    || runtime.cancelDispatched && !runtime.cancelObserved;
                if (unconfirmedAction && !_v2SafetyStop && V2Child.header.finallyFailureAtUtcMs == 0)
                {
                    V2ApplyFailure(candidate, "STEP_RESTORE_DISPATCH_UNCONFIRMED", FlowStepStatus.Failed, cleanup: true);
                    _v2RestoreNeeded = false; changed = true;
                }
            }
            if (!changed) return false;
            QueueV2Parent(candidate, "RestoreDispatchObservation", V2PersistenceDeadline(candidate), evidenceOnly: true);
            return true;
        }

        private bool V2TickCaptureHydration()
        {
            if (_v2RestoreCaptureIds.Length == 0) return false;
            if (_v2SafetyStop && _clock() >= _v2SafetyDeadline
                || V2Child?.header.finallyFailureAtUtcMs > 0 && _clock() >= V2Child.header.finallyCleanupDeadlineUtcMs)
            { _v2RestoreCaptureIds = Array.Empty<string>(); return false; }
            string id = _v2RestoreCaptureIds[0];
            var resource = V2Child.resourceReceipts.Single(item => item.resourceId == id && item.kind == "Capture");
            var worker = V2Host.NativeResources as IFlowV2NativeResourceWorker
                ?? throw new InvalidOperationException("FLOW_V2_NATIVE_WORKER_REQUIRED");
            var request = V2ResourceRequest(resource);
            var phase = new FlowCommittedResourcePhase(request, FlowNativeResourceOperation.Observe,
                resource.ticketId, resource.ownedFactsJson);
            string expectedFacts = resource.ownedFactsJson;
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            // This is read-only credential observation under the same original storage slot.
            // The existing accepted operation/ticket is retained; no Prepare/token creation,
            // Acquire, Stop or unknown effect is substituted during restoration.
            QueueV2Parent(candidate, "RestoreCaptureCredentials", V2PersistenceDeadline(candidate), evidenceOnly: true,
                adopted: () => _v2RestoreCaptureIds = _v2RestoreCaptureIds.Skip(1).ToArray(),
                workerTransform: (parent, guard) => {
                    guard(); var observed = worker.ExecuteFrozen(phase, guard); guard();
                    if (observed == null || observed.ResourceId != id || observed.FactsJson != expectedFacts
                        || !string.IsNullOrEmpty(observed.ErrorCode))
                        throw new InvalidDataException("FLOW_V2_CAPTURE_CREDENTIAL_OBSERVATION_INVALID", observed?.NativeError);
                    return parent;
                });
            return true;
        }
    }
}
