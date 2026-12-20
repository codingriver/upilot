using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Single native FlowPlan execution owner. Legacy records are read-only input to history.</summary>
    public sealed partial class FlowStepExecutor : IFlowExecutor, IFlowV2Executor, IFlowResettableExecutor, IFlowExecutorUpdateSource, IFlowSuiteIdentitySource, IFlowDeadlineSnapshotSource
    {
        private readonly IFlowExecutorHost _host;
        private readonly string _evidenceProjectRoot;
        private readonly IFlowStepRegistry _registry;
        public const long ImmediateStopReleaseTimeoutMs = FlowExecutorLimits.ImmediateStopReleaseTimeoutMs;
        private FlowRuntimeTimeouts ReadTimeouts => (_host as IFlowRuntimeTimeoutDefaults)?.RuntimeTimeouts ?? new FlowRuntimeTimeouts();
        private FlowRuntimeTimeouts RuntimeTimeouts => _v2Plan?.RuntimeTimeouts ?? ReadTimeouts;
        private string _captureStorePath;
        private static bool SuitePassed(string status) => status == "Succeeded" || status == "SucceededWithWarnings";
        private readonly Func<long> _clock;
        // Historical projections only. No v1 callback, scheduler or writer can adopt these records.
        private FlowStepRun _run;
        private FlowStepSuiteRun _suite;
        private IFlowEvidenceSession _evidence;
        private IFlowConsoleCollector _collector;
        private bool _ticking, _storageFailed, _callbackActive, _callbackWritable;
        private int _validationDepth;
        private readonly int _mainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
        private readonly Action<string> _failureDiagnostic;
        private FlowStepExecutor(IFlowStepRegistry registry, string storePath, IFlowExecutorHost host, Func<long> clock = null,
            Action<string> failureDiagnostic = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _host.RequireMainThread();
            _evidenceProjectRoot = Path.GetFullPath(_host.ProjectRoot);
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _lifetimeStorageEnabled = (host as IFlowLifetimeStorageHost)?.UseServiceLifetimeStorage == true;
            _preferredLifetimeStoreBasePath = storePath;
            if (_lifetimeStorageEnabled && Path.GetFullPath(storePath) == UPilotOutputPaths.Resolve(
                    UPilotOutputPaths.FlowState + "/" + UPilotOutputPaths.Files.FlowCheckpoint, _evidenceProjectRoot))
                _legacyLifetimeStoreBasePath = UPilotOutputPaths.Resolve(
                    UPilotOutputPaths.LegacyFlowState + "/" + UPilotOutputPaths.Files.FlowCheckpoint, _evidenceProjectRoot);
            _lifetimeStoreBasePath = SelectLifetimeStoreBasePath();
            _clock = clock ?? new FlowDeadlineClock().Now;
            _suiteStoragePath = _lifetimeStoreBasePath + ".suite";
            _failureDiagnostic = failureDiagnostic;
            _captureStorePath = _lifetimeStoreBasePath + ".capture";
        }

        public FlowStepRun State => IsV2Execution ? CopyGraph(_acceptedV2?.activeChild?.header) : CopyGraph(_run);
        public FlowStepSuiteRun SuiteState => IsV2Execution ? CopyGraph(_acceptedV2?.suite) : CopyGraph(_suite);
        public FlowStepSuiteRun ReadSuiteIdentity()
        {
            RequireOwnerThread();
            var suite = IsV2Execution ? _acceptedV2?.suite : _suite;
            return suite == null ? null : new FlowStepSuiteRun {
                suiteRunId = suite.suiteRunId, operationId = suite.operationId,
                serviceLifecycleId = suite.serviceLifecycleId, editorIdentity = suite.editorIdentity,
                planHash = suite.planHash, terminal = suite.terminal, finishedAtUtcMs = suite.finishedAtUtcMs
            };
        }
        public string OperationId => SourceBatchActive ? _sourceBatch.operationId : _acceptedV2?.suite.operationId ?? _v2StartReceipt?.OperationId ?? _suite?.operationId ?? _run?.operationId ?? "";
        public bool HasResettableWork => !_suiteStorageDisposed && (SourceBatchActive || _sourceBatchFault || _sourcePreparation != null || _sourceBatchReport != null || _sourceBatch?.reportOutcome == "Pending" || _suiteRecoveryFailed
            || _suiteStorageWork?.v2 != null || _suiteStorageWork?.restoreV2 != null || V2Active || _ticking
            || _storageFailed || _v2Failure != null || _v2UnverifiedNativeWork != null || _v2RestoreReconciliationPending
            || GetHandoffDiagnostic()?.blocksSuccessor == true);
        private bool ExecutionBlocked => _suiteRecoveryFailed || _storageFailed || _v2Failure != null;
        // A failed owner no longer advances the task. Its original worker may still need observation.
        // Suite ownership remains continuous across CaseArchive -> CaseReceipt and report commits.
        public bool Busy => _ticking || _callbackActive
            || (!_suiteStorageDisposed && !ExecutionBlocked && (SuiteStorageBusy || V2Active
                || SourceBatchActive && !_sourceBatchStarting || _sourcePreparation != null || _sourceBatchReport != null
                || _sourceBatch?.reportOutcome == "Pending"));
        public bool RequiresTick => Busy || !_v2NativeDiagnostics.IsEmpty || _suiteStorageWork != null || SuiteHistoryBusy || _sourcePreparation != null || _sourceBatchReport != null
            || !_suiteStorageDisposed && (SourceBatchActive || _sourceBatch?.reportOutcome == "Pending"
                || !_sourceBatchRestored && SourceBatchHost != null);
        public bool ReleasingTerminalResources => Busy && V2Active && (_v2SafetyStop || V2Child?.header.finallyFailureAtUtcMs > 0);
        public bool ReleasingImmediateStopResources => Busy && V2Active && _v2SafetyStop;
        public long ExecutionDeadlineUtcMs => V2Active ? V2CurrentDeadline : SourceBatchActive ? _sourceBatch.deadlineUtcMs : 0;
        public FlowStepValidation Validate(FlowStepPlan plan)
        { RequireOwnerThread(); _validationDepth++; try { return _host.ValidatePlan(plan); } finally { _validationDepth--; } }
        private void RequireOwnerThread()
        {
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != _mainThreadId)
                throw new InvalidOperationException("STEP_MAIN_THREAD_REQUIRED");
            _host.RequireMainThread();
        }
        private void RequireControlEntry()
        {
            RequireOwnerThread();
            if (_validationDepth != 0) throw new InvalidOperationException("STEP_VALIDATION_WRITE_FORBIDDEN");
        }
        // Disposal belongs to this executor instance. A new service lifetime cannot revive
        // a previously disposed handle by supplying the host's newer lifecycle identity.
        private void RequireExecutionEligibility()
        {
            if (_suiteStorageDisposed) throw new InvalidOperationException("STEP_EXECUTOR_DISPOSED");
            RequireNoExecutionFailure();
            if (_lifetimeStorageEnabled && !_lifetimeStorageBound) throw new InvalidOperationException("FLOW_STORAGE_RECOVERY_REQUIRED");
        }

        private void RequireNoExecutionFailure()
        {
            if (ExecutionBlocked) throw new InvalidOperationException(
                !string.IsNullOrEmpty(_suiteRecoveryError) ? _suiteRecoveryError
                : _v2Failure ?? "FLOW_STORAGE_RECOVERY_UNVERIFIED");
        }
        private void RequireRestoreRequest()
        {
            RequireControlEntry();
            if (_suiteStorageDisposed) throw new InvalidOperationException("STEP_EXECUTOR_DISPOSED");
            RequireNoExecutionFailure();
            if (Busy) throw new InvalidOperationException("STEP_EXECUTOR_BUSY");
        }
        private void RestoreStored() => BeginRestoreWithSuiteProbe();
        public void RequestCancel() { RequireControlEntry(); CancelSourceBatch(); if (RequestPendingHandoffCancel()) return; V2RequestCancel(); }
        public void RequestSuiteCancel() => RequestCancel();
        private bool StopImmediately() { bool batch = CancelSourceBatch("STEP_STOPPED_IMMEDIATELY"); return V2RequestSafetyStop("STEP_STOPPED_IMMEDIATELY") || batch; }
        private bool StopSuiteImmediately() => StopImmediately();
        private bool InterruptForCompilation()
        {
            RequireControlEntry();
            if (!V2Active)
            {
                // A terminal last Suite may still be publishing its batch row and report.
                if (SourceBatchActive && (_sourceBatch.cursor >= _sourceBatch.items.Length
                    || _sourceBatch.cursor == _sourceBatch.items.Length - 1 && _acceptedV2?.suite.terminal == true
                    && _acceptedV2.suite.operationId == _sourceBatch.operationId + "/" + _sourceBatch.items[_sourceBatch.cursor].id))
                    return true;
                CancelSourceBatch("STEP_COMPILATION_STARTED");
            }
            return V2CompilationCanWait()
                || V2RequestSafetyStop("STEP_COMPILATION_STARTED", "Unity 编译开始事件（CompilationPipeline.compilationStarted）");
        }
        private bool InterruptSuiteForCompilation() => InterruptForCompilation();
        private void Tick()
        {
            RequireControlEntry(); if (_ticking) return;
            V2PerformanceObserve(inTick: true);
            try
            {
                ObserveExecutionDeadlines();
                if (_suiteStorageDisposed) { ObserveSourceBatchTermination(); ObserveSuiteHistory(); TickSuiteStorage(); return; }
                V2ObserveFinallyDeadline();
                V2DrainNativeDiagnostics(); V2AdvanceOriginalInvocation(); if (V2DeferOriginalInvocation()) return;
                ObserveSuiteHistory(); if (TickSuiteStorage()) return;
                TickSourceBatch();
                if (IsV2Execution) TickAcceptedV2();
            }
            finally { V2PerformanceObserve(); }
        }
        public void SaveCheckpoint(string runId, string instanceId, string json) => V2WriteCheckpoint(runId, instanceId, json);
        public void SaveSharedValue(string runId, string instanceId, string key, string json) => V2WriteShared(runId, instanceId, key, json);
        public void PublishOutput(string runId, string instanceId, string key, string json) => V2PublishOutput(runId, instanceId, key, json);
        public void StartRunCapture(string runId, string instanceId) => V2StartCapture(runId, instanceId);
        public void ObserveRunCapture(string runId, string instanceId) => V2ObserveCapture(runId, instanceId);
        public string Snapshot(string runId, string instanceId, string key, string arguments, bool cancel) => V2Snapshot(runId, instanceId, key, arguments, cancel);
        public string SnapshotError(string runId, string instanceId, string key) => V2SnapshotError(runId, instanceId, key);
        public void RegisterArtifact(string runId, string instanceId, string kind, string path) => V2RegisterArtifact(runId, instanceId, kind, path);
        public string WriteTextArtifact(string runId, string instanceId, string kind, string name, string content) => V2WriteArtifact(runId, instanceId, kind, name, content, false);
        public string WriteJsonArtifact(string runId, string instanceId, string kind, string name, string content) => V2WriteArtifact(runId, instanceId, kind, name, content, true);
        public FlowStepRun Historical(string id, string operationId = null) => ReadLifetimeStepHistory(id, operationId);
        public FlowStepSuiteRun HistoricalSuite(string id, string operationId) { RequireOwnerThread(); return SuiteState?.suiteRunId == id && SuiteState.operationId == operationId ? SuiteState : ReadSuiteHistory(id, operationId); }
        private static bool SamePath(string left, string right) => string.Equals(left, right, Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        private static T CopyGraph<T>(T value) => FlowDtoGraph.Copy(value, FlowPersistenceDtoPolicy.Instance);
        private void Dispose()
        {
            RequireControlEntry(); _suiteStorageDisposed = true;
            _v2VerifiedPlanContext = null;
            _v2ObjectCase = null; _v2ObjectValues.Clear(); _v2ObjectCharacters = 0;
            _v2BindingEvaluator = null; _v2BindingPlan = null;
            IsolatePreparation();
            // Stop only the owned native caller; no business Finally/Cleanup or new launch.
            V2AdvanceOriginalInvocation(ending: true);
            if (_suiteStorageWork?.v2 != null) InterlockedRevokeV2Work();
            // Last nonblocking observation before domain teardown. Never grant a write permit,
            // invoke adoption callbacks or wait for an unfinished worker from Dispose.
            if (_suiteStorageWork?.v2?.NativeTask?.IsCompleted == true)
                TickV2SuiteStorage(_suiteStorageWork, allowAdvance: false);
            if (_suiteStorageWork?.restoreV2 != null) System.Threading.Interlocked.Exchange(ref _suiteStorageWork.restoreV2.Revoked, 1);
            _collector?.Dispose();
        }
        private static void RequireArtifactFileName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName) || fileName == "." || fileName == ".."
                || fileName.EndsWith(".", StringComparison.Ordinal) || fileName.EndsWith(" ", StringComparison.Ordinal)
                || fileName.Any(c => c < 32 || "<>:\"/\\|?*".IndexOf(c) >= 0)
                || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.IsPathRooted(fileName))
                throw new ArgumentException("STEP_ARTIFACT_FILENAME_INVALID");
            string stem = fileName.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL"
                || ((stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                    && stem.Length == 4 && ("123456789\u00b9\u00b2\u00b3".IndexOf(stem[3]) >= 0)))
                throw new ArgumentException("STEP_ARTIFACT_FILENAME_RESERVED");
        }
    }
}
