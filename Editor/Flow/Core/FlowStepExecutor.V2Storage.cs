using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private sealed class V2PreparedWork
        {
            internal FlowPreparedCheckpoint Prepared;
            internal FlowCheckpointFileSnapshot Predecessor;
            internal string PlanHash;
        }
        private sealed class V2StorageResult
        {
            internal FlowSuiteCheckpointV2 Candidate;
            internal FlowCheckpointFileSnapshot Readback;
        }
        private sealed class V2TerminationReceipt
        {
            internal readonly string WorkerId, WorkId, ReceiptId;
            internal readonly long CompletedAt;
            internal V2TerminationReceipt(string workerId, string workId, long completedAt)
            { WorkerId = workerId; WorkId = workId; CompletedAt = completedAt; ReceiptId = Guid.NewGuid().ToString("N"); }
        }
        private sealed class V2StorageTransaction
        {
            // Diagnostics only; never used for deadlines, admission or commit decisions.
            internal long[] PerformanceTicks;
            internal long PerformanceStarted, PerformanceQueued, PerformanceWorkerCompleted;
            internal FlowPerformanceLedger Performance;
            internal string PerformanceRun, PerformanceInstance;
            internal int PerformanceBytes;
            internal string WorkId, WorkerId, PreviousCommitId, Path, ServiceId, EditorId, ExpectedFenceRaw;
            internal long Revision, Deadline, NativeFailureAt, NativeCleanupDeadline;
            internal int Revoked;
            internal bool PermitIssued, Adopted;
            internal bool EvidenceOnly;
            internal bool ActionAdmission;
            internal bool CheckpointOnly;
            internal FlowStorageAbortReceipt Abort;
            internal V2StorageResult AbortResult;
            internal Exception AbortObservationError;
            internal readonly TaskCompletionSource<V2PreparedWork> Prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<bool> Permit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task<V2StorageResult> NativeTask;
            internal Task<FlowNativeResourceObservation> NativeResourceTask;
            internal Task<FlowNativeResourceObservation> ActualNativeTask;
            // Identity-bound native evidence may arrive after eligibility is revoked. Retain
            // it here as unaccepted facts; it never authorizes a parent write or business work.
            internal FlowNativeResourceObservation NativeObservation;
            internal V2TerminationReceipt Termination;
            internal FlowV2SessionFence Fence;
            internal Action AdoptedCallback;
            internal HandoffPredecessor Handoff;
            internal FlowInvocationIdentity InvocationIdentity;
            internal FlowPlan AcceptingPlan;
        }
        // Same-path in-process physical lease. Across a Domain Reload the original Session
        // pending fence stays unresolved; loss of this table never authorizes a replacement writer.
        private static readonly object V2WriterLeaseLock = new();
        private static readonly Dictionary<string, string> V2WriterLeases = new(
            Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private Func<FlowStorageStage, Task> _v2StorageStageGate;
        private FlowV2SessionFence _v2LastFence;
        private string _v2LastFenceRaw = "";
        // Exact canonical bytes only, scoped to this owner. Every use still reads Session
        // and compares the expected predecessor; admission, claims and deadlines are never cached.
        private string _v2CanonicalFenceRaw;
        private FlowCheckpointFileSnapshot _v2AcceptedBytes;
        private FlowExecutionJournal _executionJournal;
        private FlowV2CheckpointValidator.VerifiedPlanContext _v2VerifiedPlanContext;
        private string _v2Failure;
        // Retain this same failed transaction after its occupied slot becomes physically idle.
        // Late/partial native facts are diagnostic only and never an accepted execution graph.
        private V2StorageTransaction _v2UnverifiedNativeWork;
        public FlowNativeResourceObservation UnverifiedNativeObservation
        {
            get
            {
                RequireOwnerThread();
                var transaction = _v2UnverifiedNativeWork;
                var observed = transaction == null ? null : Volatile.Read(ref transaction.NativeObservation);
                return observed == null ? null : new FlowNativeResourceObservation(observed.ResourceId,
                    observed.FactsJson, observed.Terminal, observed.Verified, observed.ErrorCode, observed.NativeError);
            }
        }

        private void RequireV2FenceRaw(string expected)
        {
            using var measurement = V2Measure("fenceVerify");
            RequireOwnerThread();
            string current = V2Host.GetSessionString(SuiteFenceKey, "");
            if (!string.Equals(current, expected ?? "", StringComparison.Ordinal))
                throw new InvalidDataException("FLOW_V2_SESSION_PREDECESSOR_CHANGED");
            if (!string.IsNullOrEmpty(current) && !string.Equals(current, _v2CanonicalFenceRaw, StringComparison.Ordinal))
            {
                var decoded = V2Host.DecodeV2SessionFence(current);
                if (decoded == null || V2Host.EncodeV2SessionFence(decoded) != current)
                    throw new InvalidDataException("FLOW_V2_SESSION_PREDECESSOR_INVALID");
                _v2CanonicalFenceRaw = current.Length <= 65536 ? current : null;
            }
        }

        private void SaveV2Fence(FlowV2SessionFence fence, string expectedRaw = null)
        {
            using var measurement = V2Measure("fenceSave");
            RequireOwnerThread();
            var host = V2Host;
            RequireV2FenceRaw(expectedRaw ?? _v2LastFenceRaw);
            string json = host.EncodeV2SessionFence(fence);
            if (string.IsNullOrEmpty(json)) throw new InvalidDataException("FLOW_V2_FENCE_ENCODING_MISSING");
            host.SetSessionString(SuiteFenceKey, json);
            string readback = host.GetSessionString(SuiteFenceKey, "");
            if (!string.Equals(json, readback, StringComparison.Ordinal))
                throw new InvalidDataException("FLOW_V2_FENCE_READBACK_MISMATCH");
            var observed = host.DecodeV2SessionFence(readback);
            if (observed == null || host.EncodeV2SessionFence(observed) != json)
                throw new InvalidDataException("FLOW_V2_FENCE_SHAPE_MISMATCH");
            _v2LastFence = observed;
            _v2LastFenceRaw = readback;
            _v2CanonicalFenceRaw = readback.Length <= 65536 ? readback : null;
        }

        private void QueueV2Parent(FlowSuiteCheckpointV2 candidate, string phase, long deadline, Action adopted = null,
            bool evidenceOnly = false, Func<FlowSuiteCheckpointV2, Action, FlowSuiteCheckpointV2> workerTransform = null,
            Func<Action, Action, Action, Action, Task<FlowNativeResourceObservation>> nativeStart = null,
            Action<FlowSuiteCheckpointV2, FlowNativeResourceObservation> nativeResult = null,
            string nativeResourceId = null, bool actionAdmission = false,
            HandoffPredecessor handoff = null, FlowPlan acceptingPlan = null, int parentFixtureIndex = -1)
        {
            QueueParentStorage(candidate, phase, deadline, adopted, evidenceOnly, workerTransform,
                nativeStart, nativeResult, nativeResourceId, actionAdmission, handoff, acceptingPlan, parentFixtureIndex);
        }

        // Closed payload branch of the original storage transaction. A legacy envelope is
        // never wrapped in a fake v2 graph or passed through the v2 graph validator.
        private void QueueParentStorage(FlowSuiteCheckpointV2 candidate,
            string phase, long deadline, Action adopted = null, bool evidenceOnly = false,
            Func<FlowSuiteCheckpointV2, Action, FlowSuiteCheckpointV2> workerTransform = null,
            Func<Action, Action, Action, Action, Task<FlowNativeResourceObservation>> nativeStart = null,
            Action<FlowSuiteCheckpointV2, FlowNativeResourceObservation> nativeResult = null,
            string nativeResourceId = null, bool actionAdmission = false,
            HandoffPredecessor handoff = null, FlowPlan acceptingPlan = null, int parentFixtureIndex = -1)
        {
            if (candidate?.suite != null) V2PerformanceBegin(candidate);
            var performance = _v2Performance; var reports = _v2Reports;
            long performanceStarted = performance.Timestamp();
            var performanceTicks = performance.Enabled ? new long[V2StoragePerformanceNames.Length] : null;
            RequireOwnerThread();
            if (_suiteStorageWork != null || _suiteRecoveryFailed || _v2Failure != null)
                throw new InvalidOperationException("SUITE_STORAGE_OCCUPIED");
            if (candidate?.suite == null || (_v2Plan == null && acceptingPlan == null))
                throw new InvalidOperationException("FLOW_PARENT_PAYLOAD_INVALID");
            if (deadline <= _clock()) throw new TimeoutException("FLOW_V2_ORIGINAL_DEADLINE_EXPIRED");
            if (actionAdmission) V2RequireAdmission(true);
            // Covers commits with no business callback as well: Control, predicate, report,
            // archive and the first acceptance cannot replace unknown Session ownership.
            if (handoff != null) RequireHandoffFenceCurrent(handoff);
            else RequireV2FenceRaw(_v2LastFenceRaw);
            string previous = _acceptedV2?.commitId ?? "";
            long revision = checked((_acceptedV2?.suite.suiteRunId == candidate.suite.suiteRunId ? _acceptedV2.revision : 0) + 1);
            string commitId = FlowExecutionJournal.IsJournal(candidate.storageFormatVersion)
                ? FlowExecutionJournal.CommitId(candidate.suite.suiteRunId, revision) : Guid.NewGuid().ToString("N");
            var suite = candidate.suite;
            suite.storageCommitId = commitId; suite.storageWorkPending = false;
            suite.storagePhase = ""; suite.persistenceOutcome = "Verified";
            FlowSuiteCheckpointV2 frozen = null;
            FlowV2CheckpointValidator.VerifiedPlanContext verifiedPlanContext = null;
            {
                candidate.commitId = commitId; candidate.revision = revision;
                if (candidate.activeChild != null)
                {
                    candidate.activeChild.commitId = commitId;
                    candidate.activeChild.parentSuiteRunId = suite.suiteRunId;
                    candidate.activeChild.parentRevision = revision;
                }
                // Fixture successor rules apply within one accepted Suite. An explicit handoff
                // retains and verifies the old terminal parent separately before replacing it.
                var fixturePredecessor = handoff == null ? _acceptedV2 : null;
                FlowFixtureRuntimeTransitions.ValidateSuccessor(fixturePredecessor, candidate);
                FlowFixtureRuntimeTransitions.StampNewIntents(fixturePredecessor, candidate);
                // Initial acceptance carries the Reader result for this exact candidate.
                // Later commits bind the original accepted artifact, never the new draft.
                // Reuse only immutable-plan expectations for this original owner. Every draft
                // and readback still checks the exact artifact and all current record/fence facts.
                // New accepted plans and restored executors start with an empty context.
                var originalPlan = acceptingPlan ?? _v2Plan;
                if (acceptingPlan != null || _v2VerifiedPlanContext == null
                    || !ReferenceEquals(_v2VerifiedPlanContext.Plan, originalPlan))
                    _v2VerifiedPlanContext = new FlowV2CheckpointValidator.VerifiedPlanContext(originalPlan,
                        acceptingPlan != null ? candidate.acceptedPlan : _acceptedV2?.acceptedPlan);
                verifiedPlanContext = _v2VerifiedPlanContext;
                long measuredAt = performance.Timestamp();
                frozen = candidate; // The caller transfers this detached draft to the one storage worker.
                if (performanceTicks != null) performanceTicks[0] = performance.Timestamp() - measuredAt;
                if (!FlowExecutionJournal.IsJournal(candidate.storageFormatVersion))
                {
                    measuredAt = performance.Timestamp();
                    var validation = FlowV2CheckpointValidator.ValidateOwnedSuite(frozen, verifiedPlanContext);
                    if (performanceTicks != null) performanceTicks[1] = performance.Timestamp() - measuredAt;
                    if (!validation.StructurallyValid) throw new InvalidDataException("FLOW_V2_CANDIDATE_INVALID", validation.Exception);
                }
                suite = frozen.suite;
            }
            bool sourceOutputShared = _sourceBatchStarting && !string.IsNullOrEmpty(_sourceBatch?.outputDirectory);
            string path = Path.GetFullPath(_suiteStoragePath);
            if ((nativeStart == null) != (nativeResult == null)) throw new ArgumentException("FLOW_V2_NATIVE_RESULT_CONTRACT_REQUIRED");
            FlowResourceCheckpoint nativeResource = null;
            bool caseCaptureRelease = false;
            FlowStepRecord nativeRecord = null;
            FlowAction nativeAction = null;
            long originalCleanupDeadline = 0;
            FlowFixtureEffectCheckpoint fixtureEffect = null;
            if (nativeStart != null)
            {
                if (parentFixtureIndex >= 0)
                {
                    var binding = V2BindFixtureNative(frozen, parentFixtureIndex, nativeResourceId);
                    nativeResource = binding.Resource; fixtureEffect = binding.Effect;
                }
                else
                {
                    nativeResource = frozen.activeChild?.resourceReceipts.SingleOrDefault(item => item.resourceId == nativeResourceId);
                    // A Capture is owned by the Case (recordIndex = -1), not by the last business
                    // Step. Bind its original acquiring occurrence without inventing another writer.
                    caseCaptureRelease = nativeResource?.kind == "Capture" && nativeResource.operation == "Release"
                        && nativeResource.recordIndex == -1 && V2FactBool(nativeResource.ownedFactsJson, "runText")
                        && nativeResource.resourceId == frozen.activeChild.header.runId + "/resource/Capture/case";
                    bool supported = nativeResource != null && (caseCaptureRelease || nativeResource.kind == "Snapshot" && nativeResource.operation == "Acquire"
                        || nativeResource.kind == "UnityTestRun" && (nativeResource.operation == "TestExecute"
                            || nativeResource.operation == "TestCancel" || nativeResource.operation == "Observe" || nativeResource.operation == "Release"));
                    int index = caseCaptureRelease ? frozen.activeChild.header.steps.FindIndex(step => step.instanceId == nativeResource.instanceId)
                        : nativeResource?.recordIndex ?? -1;
                    if (!supported || index < 0 || index >= frozen.activeChild.header.steps.Count)
                        throw new InvalidDataException("FLOW_V2_NATIVE_OWNED_RESOURCE_REQUIRED");
                    nativeRecord = frozen.activeChild.header.steps[index];
                    var nativeOccurrence = frozen.activeChild.occurrences.Single(item => item.recordIndex == index);
                    nativeAction = (FlowAction)V2FindNode(nativeOccurrence.nodeId);
                    if (caseCaptureRelease && nativeAction.StepId != "upilot.console_capture_start")
                        throw new InvalidDataException("FLOW_CAPTURE_OWNER_UNVERIFIED");
                    // The Case owns this Release ticket. Its acquiring Step may have completed long before Finally.
                    if (caseCaptureRelease) originalCleanupDeadline = deadline;
                    else if (nativeRecord.cleanupStartedAtUtcMs > 0)
                        originalCleanupDeadline = V2Deadline(nativeRecord.cleanupStartedAtUtcMs, nativeAction.CleanupTimeoutMs, V2CleanupDeadlineCap(frozen.activeChild.header));
                }
            }
            var workerEligibility = V2Host.CaptureWorkerEligibility(suite.serviceLifecycleId, suite.editorIdentity)
                ?? throw new InvalidOperationException("FLOW_V2_WORKER_ELIGIBILITY_REQUIRED");
            var transaction = new V2StorageTransaction {
                WorkId = Guid.NewGuid().ToString("N"), WorkerId = Guid.NewGuid().ToString("N"),
                Path = path, PreviousCommitId = previous, Revision = revision, Deadline = deadline,
                ServiceId = suite.serviceLifecycleId, EditorId = suite.editorIdentity, AdoptedCallback = adopted
                , EvidenceOnly = evidenceOnly, ActionAdmission = actionAdmission, Handoff = handoff,
                InvocationIdentity = new FlowInvocationIdentity(suite),
                AcceptingPlan = acceptingPlan
            };
            transaction.CheckpointOnly = nativeStart == null && workerTransform == null && acceptingPlan == null
                && _acceptedV2?.suite.terminal == false;
            if (transaction.CheckpointOnly && _v2SafetyStop) transaction.Abort = V2NewStorageAbort();
            var work = new SuiteStorageWork { phase = phase, commitId = commitId, deadline = deadline, v2 = transaction };
            lock (V2WriterLeaseLock)
            {
                if (V2WriterLeases.ContainsKey(path)) throw new InvalidOperationException("FLOW_V2_WRITER_LEASE_OCCUPIED");
                V2WriterLeases.Add(path, transaction.WorkId);
            }
            _suiteStorageWork = work; // Occupied BEFORE Session writes, dispatch, Prepare or native IO.
            var fence = new FlowV2SessionFence {
                phaseProtocolVersion = frozen?.phaseProtocolVersion ?? 1,
                suiteRunId = suite.suiteRunId, operationId = suite.operationId,
                serviceLifecycleId = transaction.ServiceId, editorIdentity = transaction.EditorId,
                commitId = commitId, predecessorCommitId = previous, revision = revision,
                storageWorkId = transaction.WorkId, workerIdentity = transaction.WorkerId,
                storagePhase = phase, deadlineUtcMs = deadline, storePath = path, planHash = suite.planHash,
                storagePending = true, prepareDispatched = true,
                predecessorExists = _v2AcceptedBytes?.Exists ?? false,
                predecessorSha256 = _v2AcceptedBytes?.IsJournal == true ? "" : _v2AcceptedBytes?.Sha256 ?? "", predecessorByteCount = _v2AcceptedBytes?.ByteCount ?? 0,
                callbackClaimId = handoff == null ? _v2LastFence?.callbackClaimId ?? "" : "", callbackOccurrenceId = handoff == null ? _v2LastFence?.callbackOccurrenceId ?? "" : "",
                callbackCommitId = handoff == null ? _v2LastFence?.callbackCommitId ?? "" : "",
                callbackPurpose = handoff == null ? _v2LastFence?.callbackPurpose ?? "" : "", phaseTicketId = handoff == null ? _v2LastFence?.phaseTicketId ?? "" : "",
                callbackDispatched = handoff == null && (_v2LastFence?.callbackDispatched ?? false)
            };
            transaction.Fence = fence;
            if (phase == "Acceptance" && performance.Enabled) _v2PerformanceAt = performanceStarted;
            transaction.Performance = _v2Performance;
            transaction.PerformanceRun = frozen.activeChild?.header.runId;
            transaction.PerformanceInstance = frozen.activeChild?.header.steps.ElementAtOrDefault(frozen.activeChild.header.cursor)?.instanceId;
            transaction.PerformanceStarted = performanceStarted;
            transaction.PerformanceTicks = performanceTicks;
            try {
                fence.acceptanceOrigin = _v2LastFence?.suiteRunId == suite.suiteRunId && _v2LastFence.operationId == suite.operationId
                    ? InheritAcceptanceOrigin(_v2LastFence.acceptanceOrigin, suite)
                    : phase == "Acceptance" ? NewAcceptanceOrigin(suite, commitId) : null;
                SaveV2Fence(fence, handoff?.RawFence);
            }
            catch (Exception error)
            {
                // No Task was dispatched. Retain the occupied, explicitly unverified original slot;
                // a missing Task is never interpreted by recovery as proof of writer termination.
                FailV2Storage(work, error);
                return;
            }
            transaction.ExpectedFenceRaw = _v2LastFenceRaw;
            var expected = _v2AcceptedBytes;
            var gate = _v2StorageStageGate;
            var clock = _clock;
            var nativeDiagnostics = _v2NativeDiagnostics;
            Action wake = null;
            try
            {
                wake = (_host as IFlowStorageWakeHost)?.CaptureStorageWake(
                    () => !_suiteStorageDisposed && ReferenceEquals(_suiteStorageWork, work));
            }
            catch (Exception error) { nativeDiagnostics.Enqueue(error); }
            void NotifyReady()
            {
                // Notification failure never changes the commit result; regular owner ticks
                // still observe this original Task, receipt and unchanged fixed deadline.
                try { wake?.Invoke(); } catch (Exception error) { nativeDiagnostics.Enqueue(error); }
            }
            void Guard()
            {
                if (Volatile.Read(ref transaction.Revoked) != 0) throw new OperationCanceledException("FLOW_V2_WORK_REVOKED");
                if (!workerEligibility()) throw new InvalidOperationException("FLOW_V2_WORKER_OWNER_CHANGED");
                if (clock() >= deadline) throw new TimeoutException("FLOW_V2_ORIGINAL_DEADLINE_EXPIRED");
            }
            async Task Gate(FlowStorageStage stage)
            {
                Guard();
                if (gate != null) await (gate(stage) ?? throw new InvalidOperationException("FLOW_V2_STORAGE_GATE_MISSING_TASK")).ConfigureAwait(false);
                Guard();
            }
            if (nativeStart != null)
            {
                void NativeGuard()
                {
                    RequireOwnerThread();
                    try
                    {
                        Guard();
                        if (caseCaptureRelease) { OwnedReleaseGuard(); return; } // exact ticket; fixed original deadline
                        if (parentFixtureIndex >= 0 && (!ReferenceEquals(_suiteStorageWork, work)
                            || _acceptedV2?.commitId != transaction.PreviousCommitId || _v2CancelRequested
                            || _acceptedV2.activeChild?.header.finallyFailureAtUtcMs > 0))
                            throw new InvalidOperationException("FLOW_FIXTURE_NATIVE_OWNER_REVOKED");
                        if (_v2SafetyStop || _host.IsCompiling || nativeResource.kind == "UnityTestRun"
                            && _acceptedV2?.activeChild?.header.finallyFailureAtUtcMs > 0)
                            throw new InvalidOperationException("FLOW_V2_NATIVE_BUSINESS_REVOKED");
                        V2RequireStorageAdmission(transaction);
                        if (nativeResource.kind != "UnityTestRun") V2RequireAdmission(true);
                    }
                    catch
                    {
                        if (transaction.NativeFailureAt == 0) transaction.NativeFailureAt = Math.Min(clock(), deadline);
                        throw;
                    }
                }
                void NativeActionGuard()
                {
                    NativeGuard();
                    V2RequireAdmission(true); // Fresh stable Editor/action admission immediately before a native effect.
                }
                void OwnedReleaseGuard()
                {
                    RequireOwnerThread();
                    if (parentFixtureIndex >= 0)
                        throw new InvalidOperationException("FLOW_FIXTURE_IMPLICIT_RELEASE_FORBIDDEN");
                    if (nativeResource.kind == "UnityTestRun")
                        throw new InvalidOperationException("FLOW_UTF_IMPLICIT_RELEASE_FORBIDDEN");
                    // Revocation freezes new business work immediately. It does not grant a
                    // replacement writer or renew this original item's one release budget.
                    if (_suiteStorageDisposed || !ReferenceEquals(_suiteStorageWork, work) || !workerEligibility()
                        || transaction.ServiceId != _host.ServiceLifecycleId || transaction.EditorId != _host.EditorIdentity
                        || (_acceptedV2?.commitId ?? "") != transaction.PreviousCommitId)
                        throw new InvalidOperationException("FLOW_V2_NATIVE_RELEASE_OWNER_REVOKED");
                    RequireV2FenceRaw(transaction.ExpectedFenceRaw);
                    if (transaction.Fence.phaseTicketId != nativeResource.ticketId
                        || transaction.Fence.callbackCommitId != transaction.PreviousCommitId
                        || transaction.Fence.callbackOccurrenceId != nativeResource.instanceId)
                        throw new InvalidDataException("FLOW_V2_NATIVE_RELEASE_TICKET_MISMATCH");
                    string refusal = V2Host.CheckAcceptedObservationAdmission(this, _v2Plan);
                    if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
                    // Ordinary in-phase temporary release uses the original Acquire deadline.
                    // Only an actual failure/revocation enters the item's bounded cleanup budget.
                    bool stopping = transaction.NativeFailureAt > 0 || Volatile.Read(ref transaction.Revoked) != 0
                        || _v2SafetyStop || _host.IsCompiling || clock() >= deadline;
                    long releaseDeadline = deadline;
                    if (stopping)
                    {
                        if (transaction.NativeFailureAt == 0) transaction.NativeFailureAt = Math.Min(clock(), deadline);
                        if (transaction.NativeCleanupDeadline == 0)
                            transaction.NativeCleanupDeadline = originalCleanupDeadline > 0 ? originalCleanupDeadline
                                : V2Deadline(transaction.NativeFailureAt, nativeAction.CleanupTimeoutMs, V2CleanupDeadlineCap(frozen.activeChild.header));
                        releaseDeadline = transaction.NativeCleanupDeadline;
                        if (_v2SafetyStop) releaseDeadline = Math.Min(releaseDeadline, _v2SafetyDeadline);
                        if (V2Child?.header.finallyFailureAtUtcMs > 0)
                            releaseDeadline = Math.Min(releaseDeadline, V2Child.header.finallyCleanupDeadlineUtcMs);
                    }
                    if (clock() >= releaseDeadline) throw new TimeoutException("FLOW_V2_NATIVE_RELEASE_DEADLINE_EXPIRED");
                }
                async Task<FlowNativeResourceObservation> StartOriginalNative()
                {
                    NativeGuard();
                    if (fixtureEffect != null)
                    {
                        // This same original slot already owns the claim, native Task and all IO.
                        var claim = transaction.Fence;
                        claim.callbackClaimId = Guid.NewGuid().ToString("N");
                        claim.callbackOccurrenceId = nativeResource.instanceId;
                        claim.callbackCommitId = transaction.PreviousCommitId;
                        claim.callbackPurpose = "ParentFixture:" + fixtureEffect.purpose;
                        claim.phaseTicketId = fixtureEffect.ticketId; claim.callbackDispatched = true;
                        SaveV2Fence(claim, transaction.ExpectedFenceRaw);
                        transaction.ExpectedFenceRaw = _v2LastFenceRaw;
                        NativeGuard();
                    }
                    // Invoke on the main thread after the original slot/session receipt exists.
                    // This Task represents the real native call chain, not a timeout substitute.
                    var actual = nativeStart(NativeGuard, OwnedReleaseGuard, Guard, NativeActionGuard) ?? throw new InvalidOperationException("FLOW_V2_NATIVE_TASK_MISSING");
                    transaction.ActualNativeTask = actual;
                    using (transaction.Performance.Measure("resource/" + nativeResource.kind + "/" + nativeResource.operation + "/asyncWait",
                        transaction.PerformanceRun, transaction.PerformanceInstance))
                        return await actual;
                }
                transaction.NativeResourceTask = StartOriginalNative();
            }
            transaction.PerformanceQueued = performance.Timestamp();
            transaction.NativeTask = Task.Run(async () => {
                if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[11] = performance.Timestamp() - transaction.PerformanceQueued;
                try
                {
                    if (transaction.NativeResourceTask != null)
                    {
                        long nativeWaitStarted = performance.Timestamp();
                        var observed = await transaction.NativeResourceTask.ConfigureAwait(false);
                        if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[13] = performance.Timestamp() - nativeWaitStarted;
                        if (observed == null || observed.ResourceId != nativeResourceId)
                            throw new InvalidDataException("FLOW_V2_NATIVE_RESULT_IDENTITY_MISMATCH");
                        Volatile.Write(ref transaction.NativeObservation, observed);
                        if (observed.NativeError != null) nativeDiagnostics.Enqueue(observed.NativeError);
                        Guard(); nativeResult(frozen, observed); Guard();
                        if (!FlowExecutionJournal.IsJournal(frozen.storageFormatVersion))
                        {
                            var nativeChecked = FlowV2CheckpointValidator.ValidateOwnedSuite(frozen, verifiedPlanContext);
                            if (!nativeChecked.StructurallyValid) throw new InvalidDataException("FLOW_V2_NATIVE_CANDIDATE_INVALID", nativeChecked.Exception);
                        }
                    }
                    await Gate(FlowStorageStage.BeforePrepare).ConfigureAwait(false);
                    if (frozen.storageFormatVersion >= 5 && frozen.revision == 1 && !sourceOutputShared)
                        frozen.suite.reportDirectory = FlowRunOutput.Allocate(_evidenceProjectRoot, frozen.suite.reportDirectory,
                            frozen.suite.startedAtUtcMs, frozen.suite.suiteRunId, Guard, FlowRouteStatePath);
                    if (FlowExecutionJournal.IsJournal(frozen.storageFormatVersion))
                    {
                        if (handoff != null)
                            VerifyHandoffPredecessor(handoff, expected, Guard);
                        if (_executionJournal == null || _executionJournal.PathName != Path.Combine(FlowRunOutput.ExecutionDirectory(frozen), frozen.storageFormatVersion == 4 ? FlowExecutionJournal.LegacyFileName : FlowExecutionJournal.FileName))
                        {
                            _executionJournal = new FlowExecutionJournal(FlowRunOutput.ExecutionDirectory(frozen), frozen.storageFormatVersion, reports);
                            if (_acceptedV2?.suite.suiteRunId == frozen.suite.suiteRunId) _executionJournal.Resume(_acceptedV2, Guard);
                        }
                        if (workerTransform != null) frozen = workerTransform(frozen, Guard);
                        long start = performance.Timestamp();
                        var pending = _executionJournal.Prepare(frozen, Guard);
                        var preparedJournal = new FlowPreparedCheckpoint(path, frozen.commitId, pending.Bytes, true);
                        if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[3] = performance.Timestamp() - start;
                        transaction.PerformanceBytes = pending.Bytes.Length;
                        transaction.Prepared.TrySetResult(new V2PreparedWork { Prepared = preparedJournal,
                            Predecessor = expected ?? new FlowCheckpointFileSnapshot(path, null), PlanHash = frozen.suite.planHash });
                        NotifyReady();
                        await Gate(FlowStorageStage.PreparedBeforePermit).ConfigureAwait(false);
                        if (!await transaction.Permit.Task.ConfigureAwait(false)) throw new OperationCanceledException("FLOW_V2_WRITE_NOT_PERMITTED");
                        await Gate(FlowStorageStage.BeforeWrite).ConfigureAwait(false);
                        start = performance.Timestamp();
                        _executionJournal.Append(pending, path, Guard);
                        if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[5] = performance.Timestamp() - start;
                        await Gate(FlowStorageStage.AfterWriteBeforeComplete).ConfigureAwait(false);
                        Guard();
                        return new V2StorageResult { Candidate = frozen, Readback = new FlowCheckpointFileSnapshot(path,
                            Encoding.UTF8.GetBytes(FlowExecutionJournal.Pointer(frozen, frozen.revision))) };
                    }
                    var store = new FlowCheckpointFileStore(path);
                    long measuredAt = performance.Timestamp();
                    var predecessor = store.Read(Guard);
                    if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[2] = performance.Timestamp() - measuredAt;
                    if (expected != null && !expected.Matches(predecessor))
                        throw new InvalidDataException("FLOW_V2_PREDECESSOR_BYTES_MISMATCH");
                    if (handoff != null) VerifyHandoffPredecessor(handoff, predecessor, Guard);
                    if (expected == null && predecessor.Exists && handoff == null)
                        throw new InvalidDataException("FLOW_V2_EXISTING_PARENT_REQUIRES_RESTORE");
                    measuredAt = performance.Timestamp();
                    try { FlowCheckpointEvidenceStore.Freeze(frozen, _evidenceProjectRoot, Guard); }
                    finally { if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[8] = performance.Timestamp() - measuredAt; }
                    if (workerTransform != null)
                    {
                        Guard();
                        measuredAt = performance.Timestamp();
                        try { frozen = workerTransform(frozen, Guard) ?? throw new InvalidDataException("FLOW_V2_WORKER_CANDIDATE_MISSING"); }
                        finally { if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[9] = performance.Timestamp() - measuredAt; }
                        Guard();
                        measuredAt = performance.Timestamp();
                        var transformed = FlowV2CheckpointValidator.ValidateOwnedSuite(frozen, verifiedPlanContext);
                        if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[10] = performance.Timestamp() - measuredAt;
                        if (!transformed.StructurallyValid) throw new InvalidDataException("FLOW_V2_WORKER_CANDIDATE_INVALID", transformed.Exception);
                    }
                    FlowPreparedCheckpoint prepared;
                    string preparedPlanHash;
                    measuredAt = performance.Timestamp();
                    prepared = store.PrepareOwned(frozen, Guard); preparedPlanHash = frozen.suite.planHash;
                    if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[3] = performance.Timestamp() - measuredAt;
                    transaction.PerformanceBytes = prepared.ByteCount;
                    // Reserve bounded room for a terminal diagnostic before accepting a phase intent.
                    if (prepared.ByteCount > FlowCheckpointJsonPreflight.MaximumUtf8Bytes - 65536)
                        throw new InvalidDataException("FLOW_V2_FAILURE_RESERVE_EXHAUSTED");
                    measuredAt = performance.Timestamp();
                    transaction.Prepared.TrySetResult(new V2PreparedWork { Prepared = prepared, Predecessor = predecessor, PlanHash = preparedPlanHash });
                    NotifyReady();
                    await Gate(FlowStorageStage.PreparedBeforePermit).ConfigureAwait(false);
                    bool permitted = await transaction.Permit.Task.ConfigureAwait(false);
                    if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[4] = performance.Timestamp() - measuredAt;
                    if (!permitted) throw new OperationCanceledException("FLOW_V2_WRITE_NOT_PERMITTED");
                    await Gate(FlowStorageStage.BeforeWrite).ConfigureAwait(false);
                    measuredAt = performance.Timestamp();
                    var readback = store.WritePrepared(prepared, predecessor, Guard); // Exactly one dispatch.
                    if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[5] = performance.Timestamp() - measuredAt;
                    await Gate(FlowStorageStage.AfterWriteBeforeComplete).ConfigureAwait(false);
                    Guard();
                    // Decode exact readback on the worker. Main-thread adoption has no file IO/hashing.
                    measuredAt = performance.Timestamp();
                    var decoded = readback.Decode(_evidenceProjectRoot, Guard);
                    if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[6] = performance.Timestamp() - measuredAt;
                    measuredAt = performance.Timestamp();
                    var checkedResult = FlowV2CheckpointValidator.ValidateOwnedSuite(decoded, verifiedPlanContext);
                    if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[7] = performance.Timestamp() - measuredAt;
                    if (!checkedResult.StructurallyValid) throw new InvalidDataException("FLOW_V2_READBACK_INVALID", checkedResult.Exception);
                    Guard();
                    return new V2StorageResult { Candidate = decoded, Readback = readback };
                }
                catch (Exception error)
                {
                    transaction.Prepared.TrySetException(error);
                    if (transaction.CheckpointOnly && Volatile.Read(ref transaction.Abort) != null)
                    {
                        try
                        {
                            // Still the original occupied worker: read only, after its write chain
                            // has unwound. Revocation forbids writes, not observation of exact bytes.
                            transaction.AbortResult = V2ObserveInterruptedCheckpoint(transaction, expected, verifiedPlanContext, () => {
                                if (!workerEligibility()) throw new InvalidOperationException("FLOW_V2_WORKER_OWNER_CHANGED");
                                if (clock() >= deadline) throw new TimeoutException("FLOW_V2_ORIGINAL_DEADLINE_EXPIRED");
                            });
                        }
                        catch (Exception observationError) { transaction.AbortObservationError = observationError; }
                    }
                    throw;
                }
            });
            // A post-Task continuation is the ONLY publisher of physical termination evidence.
            transaction.NativeTask.ContinueWith(ended => {
                // Even an unexpectedly ended wrapper/worker cannot attest termination of an
                // actual native Task which is still running or still owns rendering handles.
                if (transaction.ActualNativeTask != null && !transaction.ActualNativeTask.IsCompleted) return;
                System.Threading.Interlocked.Exchange(ref transaction.PerformanceWorkerCompleted, performance.Timestamp());
                var receipt = new V2TerminationReceipt(transaction.WorkerId, transaction.WorkId, clock());
                lock (V2WriterLeaseLock)
                {
                    if (V2WriterLeases.TryGetValue(path, out string owner) && owner == transaction.WorkId)
                        V2WriterLeases.Remove(path);
                }
                Volatile.Write(ref transaction.Termination, receipt);
                NotifyReady();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private bool TickV2SuiteStorage(SuiteStorageWork work, bool allowAdvance = true)
        {
            var transaction = work.v2;
            if (transaction.NativeTask == null) return true; // Unresolved, never inferred idle.
            if (!work.failed)
            {
                if (_suiteStorageDisposed)
                    FailV2Storage(work, new InvalidOperationException(V2StorageFailureContext(transaction,
                        "FLOW_V2_OWNER_OR_DEADLINE_REVOKED", "disposed", _clock())));
                else
                {
                    long observedAt = _clock();
                    if (observedAt >= transaction.Deadline)
                        FailV2Storage(work, new TimeoutException(V2StorageFailureContext(transaction,
                            "FLOW_V2_ORIGINAL_DEADLINE_EXPIRED", "deadline_expired", observedAt)));
                    else if (transaction.ServiceId != _host.ServiceLifecycleId)
                        FailV2Storage(work, new InvalidOperationException(V2StorageFailureContext(transaction,
                            "FLOW_V2_OWNER_OR_DEADLINE_REVOKED", "service_identity_changed", observedAt)));
                    else if (transaction.EditorId != V2MeasuredEditorIdentity())
                        FailV2Storage(work, new InvalidOperationException(V2StorageFailureContext(transaction,
                            "FLOW_V2_OWNER_OR_DEADLINE_REVOKED", "editor_identity_changed", observedAt)));
                }
            }
            // Without the original continuation, observe deadlines and failed-work termination only.
            // Normal permit/adoption/callback progression waits in the original occupied slot.
            if (!allowAdvance && !work.failed) return true;
            if (!work.failed && !transaction.PermitIssued && transaction.Prepared.Task.IsCompleted)
            {
                try
                {
                    var prepared = transaction.Prepared.Task.GetAwaiter().GetResult(); // Proven completion.
                    if (!V2StorageAdmissionReady(transaction)) return true;
                    var fence = transaction.Fence;
                    fence.planHash = prepared.PlanHash;
                    fence.preparedSha256 = prepared.Prepared.Sha256; fence.preparedByteCount = prepared.Prepared.ByteCount;
                    fence.predecessorExists = prepared.Predecessor.Exists;
                    fence.predecessorSha256 = prepared.Predecessor.IsJournal ? "" : prepared.Predecessor.Sha256 ?? ""; fence.predecessorByteCount = prepared.Predecessor.ByteCount;
                    fence.writePermitted = true; fence.writeDispatched = true;
                    SaveV2Fence(fence, transaction.ExpectedFenceRaw); // Strict receipt BEFORE waking the original worker.
                    transaction.ExpectedFenceRaw = _v2LastFenceRaw;
                    transaction.PermitIssued = true;
                    transaction.Permit.TrySetResult(true);
                }
                catch (Exception error) { FailV2Storage(work, error); }
            }
            if (V2IsolateExpiredReport(work)) return true;
            if (!transaction.NativeTask.IsCompleted || Volatile.Read(ref transaction.Termination) == null) return true;
            var termination = Volatile.Read(ref transaction.Termination);
            try
            {
                if (termination.WorkerId != transaction.WorkerId || termination.WorkId != transaction.WorkId)
                    throw new InvalidDataException("FLOW_V2_TERMINATION_RECEIPT_MISMATCH");
                var result = transaction.NativeTask.GetAwaiter().GetResult(); // Real Task completed, all IO closed.
                if (work.failed) return true;
                if (termination.CompletedAt >= transaction.Deadline)
                    throw new TimeoutException("FLOW_V2_NATIVE_TASK_COMPLETED_LATE");
                if (!V2StorageAdmissionReady(transaction)) return true;
                if ((_acceptedV2?.commitId ?? "") != transaction.PreviousCommitId
                    || result.Candidate?.commitId != work.commitId
                    || result.Candidate != null && result.Candidate.revision != transaction.Revision
                    || result.Candidate?.suite?.suiteRunId != transaction.Fence.suiteRunId
                    || result.Candidate?.suite?.operationId != transaction.Fence.operationId)
                    throw new InvalidDataException("FLOW_V2_ADOPTION_PREDECESSOR_MISMATCH");
                if (transaction.PerformanceTicks != null) transaction.PerformanceTicks[12] = transaction.Performance.Timestamp()
                    - System.Threading.Interlocked.Read(ref transaction.PerformanceWorkerCompleted);
                var fence = transaction.Fence;
                fence.storagePending = false; fence.terminationReceiptId = termination.ReceiptId;
                SaveV2Fence(fence, transaction.ExpectedFenceRaw);
                transaction.ExpectedFenceRaw = _v2LastFenceRaw;
                var journalPredecessor = _acceptedV2;
                _acceptedV2 = result.Candidate; _v2AcceptedBytes = result.Readback;
                transaction.Adopted = true;
                // Keep the original slot occupied through the potentially failing completion callback.
                transaction.AdoptedCallback?.Invoke();
                V2JournalStoragePerformance(transaction, journalPredecessor, _acceptedV2);
                V2JournalCommitted(journalPredecessor, _acceptedV2);
                if (_acceptedV2.suite.stage == "CaseArchived" && journalPredecessor?.suite.stage != "CaseArchived")
                    _v2Performance.RollUpCase(journalPredecessor?.activeChild?.header.runId);
            }
            catch (Exception error) { if (!work.failed) FailV2Storage(work, error); }
            finally
            {
                if (work.failed) V2CompleteFailedStorage(work, termination);
                // Completion is proven by the private real Task AND original immutable receipt.
                // Failure stays fenced and business frozen even after the writer becomes quiescent.
                if ((transaction.Adopted || work.failed) && transaction.NativeTask.IsCompleted
                    && Volatile.Read(ref transaction.Termination) != null
                    && ReferenceEquals(_suiteStorageWork, work)) _suiteStorageWork = null;
            }
            // A verified ordinary checkpoint may feed the original owner's one remaining
            // TickAcceptedV2 call in this update. No loop, wait, extra quota or callback replay.
            // Native/report/restore and mode-changing adoption callbacks retain their yield.
            // TickAcceptedV2 rechecks cancellation, identity, safety and original deadlines.
            return !(allowAdvance && transaction.CheckpointOnly && transaction.Adopted && !work.failed
                && _suiteStorageWork == null && !_suiteStorageDisposed && !_suiteRecoveryFailed
                && _v2Failure == null && !_v2SafetyStop && _acceptedV2?.activeChild != null
                && (transaction.AdoptedCallback == null || work.phase == "ExecuteIntent"
                    || work.phase == "ControlTransition" || work.phase == "CancelIntent"));
        }

        private void V2RequireStorageAdmission(V2StorageTransaction transaction)
        {
            string refusal = V2StorageAdmissionRefusal(transaction);
            if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
        }

        private bool V2StorageAdmissionReady(V2StorageTransaction transaction)
        {
            string refusal = V2StorageAdmissionRefusal(transaction);
            // Keep the original worker/result/commit in its occupied slot. Waiting grants no
            // callback permission and never renews the transaction's original deadline.
            if (V2AdmissionPending(refusal, transaction.AcceptingPlan ?? _v2Plan, transaction.ServiceId))
            { _v2PerformanceReasonOverride = "admission/" + refusal; return false; }
            if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
            return true;
        }

        private bool V2AdmissionPending(string refusal, FlowPlan plan, string serviceId)
        {
            if (refusal == "STEP_EDITOR_STATE_UNAVAILABLE" || refusal == "STEP_EDITOR_UPDATING"
                || refusal == "STEP_EDITOR_COMPILING" || refusal == "STEP_MODE_TRANSITION_BUSY") return true;
            // Only the existing lifecycle owner's active reconnect can defer this refusal.
            return refusal == "FLOW_SERVICE_NOT_READY" && _host is IFlowV2RestoreAdmissionHost restore
                && string.IsNullOrEmpty(restore.CheckAcceptedRestoreAdmission(this, plan, serviceId, out bool pending)) && pending;
        }

        private string V2StorageAdmissionRefusal(V2StorageTransaction transaction)
        {
            using var measurement = V2Measure("storageAdmission");
            RequireOwnerThread();
            try { RequireExecutionEligibility(); }
            catch (InvalidOperationException error) when (_suiteStorageDisposed && error.Message == "STEP_EXECUTOR_DISPOSED")
            {
                throw new InvalidOperationException(V2StorageFailureContext(transaction,
                    "STEP_EXECUTOR_DISPOSED", "disposed", _clock()), error);
            }
            RequireV2FenceRaw(transaction.ExpectedFenceRaw);
            if (_v2Failure != null)
                throw new InvalidOperationException(V2StorageFailureContext(transaction,
                    "FLOW_V2_STORAGE_OWNER_REVOKED", "frozen:" + _v2Failure, _clock()));
            if (transaction.ServiceId != _host.ServiceLifecycleId)
                throw new InvalidOperationException(V2StorageFailureContext(transaction,
                    "FLOW_V2_STORAGE_OWNER_REVOKED", "service_identity_changed", _clock()));
            if (transaction.EditorId != V2MeasuredEditorIdentity())
                throw new InvalidOperationException(V2StorageFailureContext(transaction,
                    "FLOW_V2_STORAGE_OWNER_REVOKED", "editor_identity_changed", _clock()));
            long observedAt = _clock();
            if (observedAt >= transaction.Deadline)
                throw new TimeoutException(V2StorageFailureContext(transaction,
                    "FLOW_V2_ORIGINAL_DEADLINE_EXPIRED", "deadline_expired", observedAt));
            if (Volatile.Read(ref transaction.Revoked) != 0)
                throw new InvalidOperationException(V2StorageFailureContext(transaction,
                    "FLOW_V2_STORAGE_OWNER_REVOKED", "revoked", observedAt));
            string refusal = transaction.EvidenceOnly ? V2Host.CheckAcceptedObservationAdmission(this, transaction.AcceptingPlan ?? _v2Plan)
                : V2Host.CheckAcceptedPlanAdmission(this, transaction.AcceptingPlan ?? _v2Plan);
            if (!string.IsNullOrEmpty(refusal) || !transaction.ActionAdmission) return refusal;
            if (_host.IsCompiling) return "STEP_EDITOR_COMPILING";
            return V2AdmissionRefusal(true);
        }

        // Diagnostic context only. The original owner, fixed deadline and rejection path are unchanged.
        private static string V2StorageFailureContext(V2StorageTransaction transaction, string code, string reason, long observedAt)
            => code + ": reason=" + reason + " runId=" + transaction.Fence?.suiteRunId
                + " operationId=" + transaction.Fence?.operationId + " workId=" + transaction.WorkId
                + " phase=" + transaction.Fence?.storagePhase
                + " deadlineUtcMs=" + transaction.Deadline.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " observedAtUtcMs=" + observedAt.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + (transaction.PerformanceTicks == null ? "" : " " + V2StoragePerformanceDetail(transaction.PerformanceTicks));

        private void FailV2Storage(SuiteStorageWork work, Exception error)
        {
            work.failed = true;
            if (work.v2.NativeResourceTask != null) _v2UnverifiedNativeWork = work.v2;
            if (work.v2.NativeFailureAt == 0) work.v2.NativeFailureAt = Math.Min(_clock(), work.v2.Deadline);
            Interlocked.Exchange(ref work.v2.Revoked, 1);
            work.v2.Permit.TrySetResult(false);
            _v2Failure = "FLOW_V2_STORAGE_UNVERIFIED";
            _suiteRecoveryError = _v2Failure;
            _suiteRecoveryPending = false; _suiteRecoveryFailed = true;
            _v2StartReceipt = OriginalAcceptanceReceipt(FlowStartStatus.Unverified, work.v2.Fence, _v2Failure);
            try
            {
                work.v2.Fence.storageFailed = true; work.v2.Fence.errorCode = _v2Failure;
                work.v2.Fence.detail = "The original commit/worker has not been verified; execution is frozen.";
                SaveV2Fence(work.v2.Fence, work.v2.ExpectedFenceRaw ?? _v2LastFenceRaw);
                work.v2.ExpectedFenceRaw = _v2LastFenceRaw;
            }
            catch (Exception fenceError) { _host.ReportDiagnosticFailure(fenceError); }
            bool reportFailure = !work.v2.PermitIssued && work.v2.NativeResourceTask == null
                && V2IsReportStoragePhase(work.phase);
            string message = (reportFailure ? "Flow 任务报告失败，正在核验原写入许可并终结该任务。"
                : "Flow 执行记录提交未验证，业务执行保持冻结。")
                + (_v2SafetyStop && _v2SafetyCode == "STEP_COMPILATION_STARTED"
                    ? "此前已发生脚本编译中断，原写入授权已撤销；此错误发生在中止后的存储收尾阶段。"
                    : "请检查下面的原始异常、存储阶段和运行身份，确认原写入及资源收尾结果后再处理。")
                + (_v2SafetyStop ? " 原始中止码=" + _v2SafetyCode : "")
                + " suiteRunId=" + work.v2.Fence?.suiteRunId + " operationId=" + work.v2.Fence?.operationId
                + " commitId=" + work.commitId + " storagePhase=" + work.phase;
            message = V2ReportStorageFailureMessage(work, error, message);
            V2ReportFailure("Flow", message, error,
                work.v2.Fence?.suiteRunId ?? "", true);
        }
    }
}
