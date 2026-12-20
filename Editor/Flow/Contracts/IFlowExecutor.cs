using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow
{
    public static class FlowExecutorLimits { public const long ImmediateStopReleaseTimeoutMs = 10000; }
    /// <summary>Fresh detached identity projection. No plan, Case history, artifacts or cached admission.</summary>
    public interface IFlowSuiteIdentitySource
    {
        FlowStepSuiteRun ReadSuiteIdentity();
    }
    /// <summary>Optional readiness notification. The returned signal is worker-safe;
    /// the predicate and original owner update run only on the captured main thread.
    /// No execution, lifecycle, deadline or write-permit authority is transferred.</summary>
    public interface IFlowStorageWakeHost
    {
        Action CaptureStorageWake(Func<bool> originalWorkPending);
    }
    public interface IFlowStepFailure { string Code { get; } }
    public sealed class FlowStepException : Exception, IFlowStepFailure
    {
        public string Code { get; }
        public FlowStepException(string code, string message, Exception innerException = null) : base(message, innerException) { Code = code; }
    }
    [Serializable] public sealed class FlowStepResult
    {
        public FlowStepStatus status;
        public string errorCode = "";
        public static FlowStepResult Result(FlowStepStatus status, string code = "") => new() { status = status, errorCode = code };
    }
    [Serializable] public sealed class FlowBoundInputSource
    {
        public string runId, producerInstanceId, producerTypeIdentity, outputKey, valueSha256, outputsSha256;
        public string consumerInstanceId, inputName;
    }
    [Serializable] public sealed class FlowCompilationDiagnostic
    {
        public string operationId, instanceId, phase, businessCleanup, resourceError;
        public long compilationStartedAtUtcMs;
        public FlowStepError[] secondaryErrors;
    }
    [Serializable] public sealed class FlowFinallyFailureDiagnostic
    {
        public string triggerInstanceId, cleanupOutcome;
        public long cleanupDeadlineUtcMs;
        public string[] unresolvedResources;
        public FlowStepError primaryError;
        public FlowStepError[] secondaryErrors;
    }
    public sealed class FlowSnapshotResourceState
    {
        public string runId, operationId, reportDirectory;
        public FlowSnapshotRecord[] snapshots;
        public FlowReportArtifact[] artifacts;
    }
    public interface IFlowSnapshotAccess
    {
        string Begin(string instanceId, string evidenceKey, string arguments);
        string Poll(string instanceId, string evidenceKey, bool cancel = false);
        string Error(string instanceId, string evidenceKey);
        bool CompleteItem(string instanceId, bool stopOnFailure = false, Func<bool> withinDeadline = null);
        bool StopAndObserveRelease(FlowSnapshotRecord record, Func<bool> withinDeadline = null);
    }
    public interface IFlowCaptureObservation
    {
        string sessionId { get; }
        bool active { get; }
        long nextSequence { get; }
    }
    public interface IFlowOwnedCapture
    {
        string SessionId { get; }
        void Start();
        IFlowCaptureObservation Observe();
        bool StopAndVerify(long now, out IFlowCaptureObservation manifest, out FlowReportArtifact[] artifacts,
            Action<FlowReportArtifact[]> register = null, Func<bool> withinDeadline = null);
    }
    public interface IFlowEvidenceSession { long Boundary(); }
    // An optional capability: legacy hosts continue to own their existing sequence-only intervals.
    public interface IFlowBookmarkSession : IFlowEvidenceSession { long Mark(string instanceId, bool endExclusive); }
    public interface IFlowConsoleCollector : IDisposable
    {
        bool Complete { get; }
        IReadOnlyList<FlowConsoleRecord> Records { get; }
        FlowLogEvidence Evidence { get; }
        void Poll();
    }
    public interface IFlowGizmosWindow { string id { get; } string view { get; } }
    public interface IFlowGizmosAccess
    {
        IFlowGizmosWindow[] Find(bool scene, bool game);
        bool Read(IFlowGizmosWindow window);
        void Set(IFlowGizmosWindow window, bool enabled);
    }
    /// <summary>Optional synchronous callback observation; supplies no execution or lifecycle authority.</summary>
    public interface IFlowProfiledCallbackHost
    {
        IDisposable EnterProfiledCallback(IFlowExecutor executor, bool writable, Action onCompilationStarted, string purpose);
    }
    public interface IFlowExecutorHost : IFlowRunStoreHost
    {
        bool IsCompiling { get; }
        void RequireMainThread();
        string CheckPlanAdmission(IFlowExecutor executor, FlowStepPlan plan);
        string ServiceLifecycleId { get; }
        string ProjectRoot { get; }
        string FlowReportsDirectory { get; }
        string DiagnosticObservationSource { get; }
        IFlowReportCodec ReportCodec { get; }
        IFlowGizmosAccess GizmosAccess { get; }
        FlowStepValidation ValidatePlan(FlowStepPlan plan);
        string CheckCurrentStepAdmission(FlowStepMetadata metadata);
        string CheckRestoreAdmission(FlowStepMetadata metadata, out bool compilationStarted);
        IDisposable EnterCallback(IFlowExecutor executor, bool writable, Action onCompilationStarted);
        Exception CreateStepFailure(string code, string message, Exception exception);
        FlowStepPlan ClonePlan(FlowStepPlan plan);
        FlowStepRun CloneRun(FlowStepRun run);
        string EncodeValidation(FlowStepValidation value);
        string EncodeGizmos(FlowGizmosObservation value);
        string EncodeBoundInputSource(FlowBoundInputSource value);
        string EncodeCompilationDiagnostic(FlowCompilationDiagnostic value);
        string EncodeFinallyFailureDiagnostic(FlowFinallyFailureDiagnostic value);
        string EncodeErrors(FlowStepError[] items);
        IFlowOwnedCapture CreateOwnedCapture(string path, string runId, bool restore);
        IFlowEvidenceSession BorrowCapture(string sessionId);
        void VerifyStoppedCapture(IFlowCaptureObservation manifest);
        string CaptureManifestPath(string sessionId);
        IFlowConsoleCollector CreateConsoleCollector(string sessionId, long from, long to);
        IFlowSnapshotAccess CreateSnapshotAccess(FlowSnapshotResourceState state, Action<FlowSnapshotResourceState, bool> commit, Func<long> clock);
        void CloseDiagnostics(string runId);
        void ReportFailure(string category, string message, Exception exception, string scope, bool terminal);
        void ReportWarning(string category, string message, string scope);
        void ReportDiagnosticFailure(Exception exception);
    }
    /// <summary>Background observation may outlive logical execution (history reads or revoked workers).</summary>
    public interface IFlowExecutorUpdateSource
    {
        bool RequiresTick { get; }
    }
    public interface IFlowExecutor
    {
        FlowStepRun State { get; }
        FlowStepSuiteRun SuiteState { get; }
        string OperationId { get; }
        /// <summary>
        /// An execution is still owned from acceptance/recovery through all Cases and finalization.
        /// Historical outcomes and failed recovery alone do not occupy the executor.
        /// This is activity, not permission to start: admission also checks faults and original work.
        /// </summary>
        bool Busy { get; }
        bool InitialRecoveryPending { get; }
        string InitialRecoveryError { get; }
        bool ReleasingTerminalResources { get; }
        bool ReleasingImmediateStopResources { get; }
        long ExecutionDeadlineUtcMs { get; }
        FlowStepValidation Validate(FlowStepPlan plan);
        FlowStepRun Historical(string runId, string operationId = null);
        FlowStepSuiteRun HistoricalSuite(string suiteRunId, string operationId);
        void RequestCancel();
        void RequestSuiteCancel();
        void SaveCheckpoint(string runId, string instanceId, string checkpointJson);
        void SaveSharedValue(string runId, string instanceId, string key, string valueJson);
        void PublishOutput(string runId, string instanceId, string key, string valueJson);
        void StartRunCapture(string runId, string instanceId);
        void ObserveRunCapture(string runId, string instanceId);
        string Snapshot(string runId, string instanceId, string evidenceKey, string arguments, bool cancel);
        string SnapshotError(string runId, string instanceId, string evidenceKey);
        void RegisterArtifact(string runId, string instanceId, string kind, string path);
        string WriteTextArtifact(string runId, string instanceId, string kind, string fileName, string content);
        string WriteJsonArtifact(string runId, string instanceId, string kind, string fileName, string rawJson);
    }
    /// <summary>Opt-in path layout only; the host supplies no recovery or lifecycle authority.</summary>
    public interface IFlowLifetimeStorageHost { bool UseServiceLifetimeStorage { get; } }

    public interface IFlowExecutionSettingsHost
    {
        string CaptureExecutionSettingsJson();
    }

    /// <summary>Host-only capability returned at construction. It holds no execution state.</summary>
    public interface IFlowExecutorOwner : IDisposable
    {
        Func<Func<FlowStepSuiteRun>, Task<FlowStepSuiteRun>> SuiteHistoryDispatch { get; set; }
        Func<string, Func<FlowSuiteRunEnvelope>, Task<FlowSuiteRunEnvelope>> SuiteStorageDispatch { get; set; }
        bool StopImmediately();
        bool StopSuiteImmediately();
        bool InterruptForCompilation();
        bool InterruptSuiteForCompilation();
        void Tick();
        void RestoreStored();
        void BeginRestoreWithSuiteProbe();
        void Abort(string code, string message, string diagnostic = "");
    }
    public interface IFlowExecutorServices
    {
        IFlowExecutor CreateExecutor(IFlowStepRegistry registry, string storePath, IFlowExecutorHost host,
            out IFlowExecutorOwner owner, Func<long> clock = null, Action<string> failureDiagnostic = null);
        string InputEvidenceHash(string json);
        void VerifyFrozenInputEvidence(FlowStepRecord record);
    }
}
