using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    // Persisted exact native-resource ownership. All operation rights still come from the
    // original Flow executor's committed ticket and its original main/worker guards.
    [Serializable]
    public sealed class FlowTestRunOwner
    {
        public string runId, operationId, instanceId, resourceId, executeTicketId, serviceLifecycleId;
        public long deadlineUtcMs;
        internal bool HasEvidence => !string.IsNullOrEmpty(runId) || !string.IsNullOrEmpty(operationId)
            || !string.IsNullOrEmpty(instanceId) || !string.IsNullOrEmpty(resourceId)
            || !string.IsNullOrEmpty(executeTicketId) || !string.IsNullOrEmpty(serviceLifecycleId) || deadlineUtcMs != 0;
        internal FlowTestRunOwner Copy() => (FlowTestRunOwner)MemberwiseClone();
        internal bool SameResource(FlowTestRunOwner other) => other != null
            && runId == other.runId && operationId == other.operationId && instanceId == other.instanceId
            && resourceId == other.resourceId && executeTicketId == other.executeTicketId
            && serviceLifecycleId == other.serviceLifecycleId && deadlineUtcMs == other.deadlineUtcMs;
        internal void Validate()
        {
            if (string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(operationId)
                || string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(resourceId)
                || string.IsNullOrWhiteSpace(executeTicketId) || string.IsNullOrWhiteSpace(serviceLifecycleId)
                || deadlineUtcMs <= 0)
                throw new InvalidDataException("FLOW_NATIVE_ORIGINAL_OWNER_REQUIRED");
        }
    }

    public partial class UPilotTestService
    {
        // Pending callback evidence only. No callback owns a file writer, cleanup scheduler,
        // admission, retry, replacement API, new deadline or another Flow storage slot.
        private UPilotTestRunStore.FrozenSnapshot _flowPendingEvidence;
        private long _flowEvidenceRevision, _flowCommittedEvidenceRevision;
        private Task<long> _flowActualStoreTask;
        private Exception _flowEvidenceFailure;
        private int _flowOwnerThreadId;
        private bool _flowNativeReloaded;
        private volatile bool _flowNativeOwnerRevoked;

        private bool IsFlowManagedRun => _lastResults?.flowOwner != null;
        internal bool FlowNativeEvidencePending => IsFlowManagedRun && (_flowPendingEvidence != null
            || _flowActualStoreTask != null || _flowEvidenceRevision != _flowCommittedEvidenceRevision);
        internal Task FlowNativeActualStoreTask => _flowActualStoreTask;
        internal bool FlowNativeOwnershipUnknown => IsFlowManagedRun && (_flowNativeReloaded || _flowNativeOwnerRevoked);
        internal string FlowNativePersistenceFailure => _flowEvidenceFailure?.ToString() ?? "";

        private void RequireOrdinaryNativeOwnership()
        {
            if (IsFlowManagedRun)
                throw new InvalidOperationException("FLOW_NATIVE_OWNER_REQUIRED: Cancel or release the original Flow resource through its owning Flow run.");
        }
        private void RequireFlowThread()
        {
            if (_flowOwnerThreadId == 0 || Thread.CurrentThread.ManagedThreadId != _flowOwnerThreadId)
                throw new InvalidOperationException("FLOW_NATIVE_ORIGINAL_MAIN_THREAD_REQUIRED");
        }
        private void RequireFlowOriginalOwner(FlowTestRunOwner owner)
        {
            RequireFlowThread();
            owner?.Validate();
            if (owner == null || _lastResults?.flowOwner?.SameResource(owner) != true
                || owner.serviceLifecycleId != UPilotServiceLifetime.Id || _flowNativeReloaded || _flowNativeOwnerRevoked)
                throw new InvalidOperationException("FLOW_NATIVE_ORIGINAL_OWNER_UNVERIFIED");
        }
        private void ResetFlowNativeEvidence()
        {
            if (_flowActualStoreTask != null)
                throw new InvalidOperationException("FLOW_NATIVE_ORIGINAL_STORE_TASK_NOT_OBSERVED");
            _flowPendingEvidence = null;
            _flowEvidenceRevision = _flowCommittedEvidenceRevision = 0;
            _flowEvidenceFailure = null;
            _flowOwnerThreadId = 0;
            _flowNativeReloaded = _flowNativeOwnerRevoked = false;
        }
        private void FreezePendingFlowEvidence()
        {
            // UTF callbacks remain on their original main-thread path. A lost domain never
            // gets a substitute callback or a newly scheduled writer.
            if (_flowNativeReloaded || _flowNativeOwnerRevoked) return;
            RequireFlowThread();
            if (_flowEvidenceFailure != null) return;
            try
            {
                _flowPendingEvidence = UPilotTestRunStore.Freeze(_lastResults);
                Interlocked.Increment(ref _flowEvidenceRevision);
            }
            catch (Exception error)
            {
                _flowEvidenceFailure = error;
                _lastResults.persistenceError = error.GetType().Name + ": " + error.Message;
                AddCleanupError("flow-evidence-freeze", error);
            }
        }

        // Called only by an explicit committed normal native observation/execute/cancel/
        // release phase. Observe itself never calls this method. The owning original Flow
        // slot awaits this actual Task; each IO uses that slot's worker-safe guard.
        // A normal Cleanup uses its already committed Core phase deadline, while the
        // owner's original Execute deadline stays immutable historical identity. This
        // method never creates, renews or interprets a separate cleanup window.
        internal async Task FlushFlowNativeEvidenceAsync(FlowTestRunOwner owner,
            Action checkOriginalMainOwner, Action checkOriginalWorkerOwner, long committedPhaseDeadlineUtcMs = 0)
        {
            if (checkOriginalMainOwner == null || checkOriginalWorkerOwner == null)
                throw new ArgumentNullException();
            RequireFlowOriginalOwner(owner);
            RequireFlowPhase(owner, checkOriginalMainOwner, committedPhaseDeadlineUtcMs);
            if (_flowActualStoreTask != null)
                throw new InvalidOperationException("FLOW_NATIVE_STORE_SLOT_OCCUPIED");
            if (_flowEvidenceFailure != null)
                throw new InvalidOperationException("FLOW_NATIVE_EVIDENCE_COMMIT_UNVERIFIED: no automatic retry.", _flowEvidenceFailure);
            while (_flowPendingEvidence != null)
            {
                RequireFlowOriginalOwner(owner); RequireFlowPhase(owner, checkOriginalMainOwner, committedPhaseDeadlineUtcMs);
                var source = _lastResults;
                long revision = _flowEvidenceRevision;
                // Re-freeze after the previous commit so this snapshot uses its real sequence.
                // All intervening test events remain in the same existing payload's event list.
                var frozen = UPilotTestRunStore.Freeze(source);
                string directory = RunPersistenceDirectory;
                string expectedLifetime = owner.serviceLifecycleId;
                long originalDeadline = committedPhaseDeadlineUtcMs > 0 ? committedPhaseDeadlineUtcMs : owner.deadlineUtcMs;
                void WorkerGuard()
                {
                    checkOriginalWorkerOwner();
                    if (_flowNativeOwnerRevoked || UPilotServiceLifetime.Id != expectedLifetime)
                        throw new InvalidOperationException("FLOW_NATIVE_SERVICE_LIFETIME_CHANGED");
                    if (NowMs() >= originalDeadline)
                        throw new TimeoutException("FLOW_NATIVE_ORIGINAL_PHASE_DEADLINE_EXPIRED");
                }
                var actual = Task.Run(() => UPilotTestRunStore.SaveFrozen(directory, frozen,
                    active: true, clearActive: false, checkOriginalOwner: WorkerGuard));
                _flowActualStoreTask = actual;
                long sequence;
                try { sequence = await actual; }
                catch (Exception error)
                {
                    // Observe the original physical writer even if adoption was revoked. No
                    // replacement writer, replay or assertion outcome is synthesized here.
                    RequireFlowThread();
                    _flowEvidenceFailure = error;
                    if (ReferenceEquals(_lastResults, source))
                    {
                        if (error is UPilotTestRunStore.FrozenCommitException partial)
                            source.snapshotSequence = Math.Max(source.snapshotSequence, partial.WrittenSequence);
                        source.persistenceError = error.GetType().Name + ": " + error.Message;
                        AddCleanupError("flow-evidence-store", error);
                    }
                    else ReportTestFailure("flow-evidence-store", error);
                    throw;
                }
                finally
                {
                    // await above has observed this exact task's completion/failure. Merely
                    // canceling a Flow phase cannot clear an incomplete native writer.
                    if (actual.IsCompleted && ReferenceEquals(_flowActualStoreTask, actual))
                        _flowActualStoreTask = null;
                }
                try
                {
                    RequireFlowOriginalOwner(owner); RequireFlowPhase(owner, checkOriginalMainOwner, committedPhaseDeadlineUtcMs);
                    if (!ReferenceEquals(_lastResults, source))
                        throw new InvalidOperationException("FLOW_NATIVE_EVIDENCE_OWNER_CHANGED_BEFORE_ADOPTION");
                    source.snapshotSequence = Math.Max(source.snapshotSequence, sequence);
                    source.persistenceError = "";
                    _flowCommittedEvidenceRevision = revision;
                    if (_flowEvidenceRevision == revision) _flowPendingEvidence = null;
                }
                catch (Exception error)
                {
                    _flowEvidenceFailure = error;
                    if (ReferenceEquals(_lastResults, source))
                    {
                        // Physical-write sequence is retained as history, never accepted as
                        // a successful owner adoption or terminal result after revocation.
                        source.snapshotSequence = Math.Max(source.snapshotSequence, sequence);
                        source.persistenceError = error.GetType().Name + ": " + error.Message;
                        AddCleanupError("flow-evidence-adoption", error);
                    }
                    else ReportTestFailure("flow-evidence-adoption", error);
                    throw;
                }
            }
        }

        private bool InvalidateFlowNativeOwnerForServiceReset()
        {
            if (!IsFlowManagedRun && _flowAdmissionCandidate == null) return false;
            StopCleanupScheduling();
            // A global reset invalidates task eligibility; it is not a normal committed
            // UTF resource Release. Retain exact handles and historical pending evidence.
            _flowNativeOwnerRevoked = true;
            _isRunning = false;
            _activeRunGuid = null; // Original callback proxy can no longer deliver work.
            _pendingTerminalStatus = null;
            return true;
        }

        private void RecoverFlowNativeReadOnly(bool active)
        {
            // The original persisted receipt remains the sole identity. Lost callback/API
            // ownership and any uncommitted callback evidence remain explicitly unknown.
            // No reattachment, cleanup, new watchdog, persistence, cancel or Execute occurs.
            _flowNativeReloaded = true;
            _flowOwnerThreadId = Thread.CurrentThread.ManagedThreadId;
            _isRunning = active && !_lastResults.terminal;
            _activeRunGuid = _isRunning && Guid.TryParse(_lastResults.runGuid, out _)
                && _lastResults.runGuid != _lastResults.runAdmissionId ? _lastResults.runGuid : null;
            _cleanupOwnershipUnknown = _isRunning && !_lastResults.cleanupResourcesReleased;
        }
    }
}
