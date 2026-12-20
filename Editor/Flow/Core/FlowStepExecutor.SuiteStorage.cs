using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private sealed class SuiteStorageWork
        {
            public string phase, commitId;
            public long deadline, completedAt;
            public bool failed;
            public Task<FlowSuiteRunEnvelope> task;
            public Action<FlowSuiteRunEnvelope> complete;
            // v2 extends this original slot. The private real Task, never an injected wrapper,
            // remains its physical writer-termination authority.
            public V2StorageTransaction v2;
            public V2RestoreTransaction restoreV2;
        }
        private string _suiteStoragePath;
        private SuiteStorageWork _suiteStorageWork;
        private bool _suiteStorageDisposed, _suiteRecoveryPending, _suiteRecoveryFailed;
        private string _suiteRecoveryError;
        private Task<FlowStepSuiteRun> _suiteHistoryTask;
        private FlowStepSuiteRun _suiteHistory;
        private long _suiteHistoryDeadline;
        private long _suiteHistoryCompletedAt;
        private Func<Func<FlowStepSuiteRun>, Task<FlowStepSuiteRun>> SuiteHistoryDispatch { get; set; }
        private Func<string, Func<FlowSuiteRunEnvelope>, Task<FlowSuiteRunEnvelope>> SuiteStorageDispatch { get; set; }
        private bool SuiteStorageBusy => _suiteStorageWork != null || _suiteRecoveryPending;
        private bool SuiteHistoryBusy => _suiteHistoryTask != null;
        public bool InitialRecoveryPending => _suiteRecoveryPending;
        public string InitialRecoveryError => _suiteRecoveryError ?? "";
        private string SuiteFenceKey => "UPilot.SuiteStorage:" + _suiteStoragePath;
        private bool HasSuiteStorageFence => !string.IsNullOrEmpty(_host.GetSessionString(SuiteFenceKey, ""));

        private void DispatchSuiteStorage(string phase, string commitId, long deadline, Func<FlowSuiteRunEnvelope> read, Action<FlowSuiteRunEnvelope> complete)
        {
            var work = new SuiteStorageWork { phase = phase, commitId = commitId, deadline = deadline, complete = complete };
            _suiteStorageWork = work;
            FlowSuiteRunEnvelope Read() { try { return read(); } finally { Interlocked.Exchange(ref work.completedAt, _clock()); } }
            try { work.task = SuiteStorageDispatch == null ? Task.Run(Read) : SuiteStorageDispatch(phase, Read); }
            catch (Exception error) { _suiteStorageWork = null; FailSuiteStorage(error); }
        }
        private bool TickSuiteStorage()
        {
            var work = _suiteStorageWork; if (work == null) return false;
            if (work.v2 != null) return TickV2SuiteStorage(work);
            if (work.restoreV2 != null) return TickV2Restore(work);
            if (work.task?.IsCompleted != true)
            {
                if (!work.failed && _clock() >= work.deadline) { work.failed = true; FailSuiteStorage(new TimeoutException("FLOW_HISTORY_READ_DEADLINE_EXPIRED")); }
                return true;
            }
            _suiteStorageWork = null;
            try {
                var result = work.task.GetAwaiter().GetResult();
                if (!work.failed && !_suiteStorageDisposed && Interlocked.Read(ref work.completedAt) < work.deadline) work.complete(result);
                else if (!work.failed) FailSuiteStorage(new TimeoutException("FLOW_HISTORY_READ_DEADLINE_EXPIRED"));
            }
            catch (Exception error) { if (!work.failed) FailSuiteStorage(error); else SuiteDiagnostic("FLOW_HISTORY_WORKER_FAILED", error); }
            return true;
        }
        private void FailSuiteStorage(Exception error)
        {
            _suiteRecoveryPending = false; _suiteRecoveryFailed = true;
            _suiteRecoveryError = "FLOW_STORAGE_RECOVERY_UNVERIFIED: " + error.GetBaseException().Message;
            SuiteDiagnostic("FLOW_STORAGE_RECOVERY_UNVERIFIED", error);
        }
        private void BeginRestoreWithSuiteProbe()
        {
            RequireRestoreRequest();
            LifetimeStorageInputs lifetime = null;
            try
            {
                if (_lifetimeStorageEnabled && _lifetimeStorageBound) throw new InvalidOperationException("FLOW_STORAGE_ALREADY_BOUND");
                lifetime = CaptureLifetimeStorageInputs();
                _lifetimeRestoreInputs = lifetime;
                if (lifetime == null) { if (V2TryBeginRestore()) return; }
                else
                {
                    var pins = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(lifetime.Roots,
                        root => root.V2Fence?.serviceLifecycleId == lifetime.ServiceId));
                    if (pins.Length > 1) throw new InvalidDataException("FLOW_STORAGE_CURRENT_LIFETIME_AMBIGUOUS");
                    if (pins.Length == 1)
                    {
                        // Even a failed/incomplete current fence pins its original physical path.
                        BindLifetimeStorage(pins[0].Path, lifetime);
                        if (V2TryBeginRestore()) return;
                        throw new InvalidDataException("FLOW_STORAGE_PINNED_FENCE_MISSING");
                    }
                }
            }
            catch (Exception error) { FailSuiteStorage(error); return; }
            _suiteStorageDisposed = false; _suiteRecoveryPending = true;
            long deadline = checked(_clock() + ReadTimeouts.recoveryMs);
            Func<bool> eligibility;
            try { eligibility = V2Host.CaptureWorkerEligibility(_host.ServiceLifecycleId, _host.EditorIdentity)
                ?? throw new InvalidOperationException("FLOW_STORAGE_WORKER_ELIGIBILITY_REQUIRED"); }
            catch (Exception error) { FailSuiteStorage(error); return; }
            string selectedPath = null;
            var recoveryClock = _clock;
            void Guard()
            {
                if (recoveryClock() >= deadline || !eligibility())
                    throw new TimeoutException("FLOW_STORAGE_ORIGINAL_RECOVERY_EXPIRED");
            }
            DispatchSuiteStorage("Recovery", "", deadline, () => {
                Guard();
                var selected = lifetime == null ? null : SelectLifetimeStorage(lifetime, Guard);
                var bytes = selected?.ParentBytes ?? new FlowCheckpointFileStore(_suiteStoragePath).Read(Guard);
                if (bytes.Exists) throw new InvalidDataException("FLOW_V2_SESSION_FENCE_REQUIRED");
                selectedPath = selected?.Root.Path;
                Guard();
                return new FlowSuiteRunEnvelope();
            }, envelope => {
                if (lifetime != null) BindLifetimeStorage(selectedPath, lifetime);
                _suiteRecoveryPending = false;
            });
        }
        private FlowStepSuiteRun ReadSuiteHistory(string id, string operationId)
        {
            if (!Guid.TryParseExact(id, "N", out _) || string.IsNullOrWhiteSpace(operationId)) throw new ArgumentException("SUITE_ID_INVALID");
            ObserveSuiteHistory();
            if (!_suiteHistoryIsStep && _suiteHistory?.suiteRunId == id && _suiteHistory.operationId == operationId) return CopyGraph(_suiteHistory);
            if (_suiteHistoryTask != null) throw new InvalidOperationException("SUITE_HISTORY_READ_BUSY");
            var lifetime = CaptureLifetimeStorageInputs(includeHistoryFences: true);
            _suiteHistoryIsStep = false; _stepHistoryRead = null;
            _suiteHistory = new FlowStepSuiteRun { suiteRunId = id, operationId = operationId, stage = "LoadingHistory", status = "Unknown",
                businessOutcome = "Unknown", cleanupOutcome = "Unverified", evidenceOutcome = "Unknown",
                reportOutcome = "Unverified", storageWorkPending = true };
            _suiteHistoryDeadline = _clock() + ReadTimeouts.historyReadMs;
            _suiteHistoryCompletedAt = 0;
            long originalDeadline = _suiteHistoryDeadline;
            var historyClock = _clock;
            // Projection travels with the same physical history worker, never a second read or admission source.
            FlowFixtureSnapshot fixtures = null;
            _suiteHistoryFixtureSnapshot = null;
            _suiteHistoryFixtureRead = () => fixtures;
            Func<FlowStepSuiteRun> read = () => {
                try { return ReadSuiteHistoryByFormat(id, operationId, originalDeadline, historyClock, out fixtures, lifetime); }
                finally { Interlocked.Exchange(ref _suiteHistoryCompletedAt, _clock()); }
            };
            _suiteHistoryTask = SuiteHistoryDispatch == null ? Task.Run(read) : SuiteHistoryDispatch(read);
            return CopyGraph(_suiteHistory);
        }
        private void ObserveSuiteHistory()
        {
            if (_suiteHistoryTask == null) return;
            if (!_suiteHistoryTask.IsCompleted)
            {
                if (_clock() >= _suiteHistoryDeadline)
                {
                    RetainIsolatedWork(_suiteHistoryTask);
                    _suiteHistoryTask = null;
                    if (!_suiteHistory.terminal) FailSuiteHistory(new TimeoutException("The original historical read observation deadline expired."));
                    _suiteHistory.storageWorkPending = false;
                    _suiteHistoryFixtureRead = null; _stepHistoryRead = null;
                }
                return;
            }
            var completed = _suiteHistoryTask; _suiteHistoryTask = null;
            try {
                var result = completed.GetAwaiter().GetResult();
                if (_suiteHistory.terminal) { _suiteHistory.storageWorkPending = false; return; }
                if (Interlocked.Read(ref _suiteHistoryCompletedAt) <= 0 || Interlocked.Read(ref _suiteHistoryCompletedAt) >= _suiteHistoryDeadline)
                    throw new TimeoutException("Historical read completed after its original observation deadline.");
                _suiteHistory = result;
                if (_suiteHistoryIsStep) _stepHistory = _stepHistoryRead?.Invoke();
                _suiteHistoryFixtureSnapshot = _suiteHistoryFixtureRead?.Invoke();
            } catch (Exception ex) { FailSuiteHistory(ex); }
            finally { _suiteHistoryFixtureRead = null; _stepHistoryRead = null; }
        }
        private void FailSuiteHistory(Exception ex)
        {
            _suiteHistoryFixtureSnapshot = null;
            _suiteHistory.terminal = true; _suiteHistory.status = "Unknown"; _suiteHistory.stage = "HistoryUnverified";
            _suiteHistory.businessOutcome = "Unknown"; _suiteHistory.cleanupOutcome = "Unverified"; _suiteHistory.evidenceOutcome = "Unverified";
            _suiteHistory.storageWorkPending = _suiteHistoryTask?.IsCompleted == false;
            _suiteHistory.persistenceOutcome = "Unverified"; _suiteHistory.reportOutcome = "Unverified";
            _suiteHistory.errorCode = "SUITE_HISTORY_FAILED"; _suiteHistory.detail = ex.Message;
            if (_suiteHistoryIsStep)
            {
                _stepHistory.stage = "HistoryUnverified"; _stepHistory.terminal = true; _stepHistory.status = "Unknown";
                _stepHistory.recoveryRequired = true; _stepHistory.cleanupOutcome = "Unverified";
                _stepHistory.reportOutcome = "Unverified"; _stepHistory.evidenceOutcome = "Unverified";
                _stepHistory.error = new FlowStepError { code = "STEP_HISTORY_FAILED", message = ex.Message };
            }
            SuiteDiagnostic("SUITE_HISTORY_FAILED", ex);
        }
    }
}
