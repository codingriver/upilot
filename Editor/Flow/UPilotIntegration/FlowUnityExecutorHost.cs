using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Typed Unity effects and exact v1 codecs. Execution policy/state live in Flow.Core.</summary>
    internal sealed partial class FlowUnityExecutorHost : IFlowV2ExecutorHost, IFlowLifetimeStorageHost, IFlowStorageGenerationHost, IFlowExecutionSettingsHost, IFlowV2RestoreAdmissionHost, IFlowProfiledCallbackHost, IFlowRuntimeTimeoutDefaults, IFlowTimedEvidenceHost, IFlowFieldLimitRegistryHost
    {
        IFlowStepRegistry IFlowFieldLimitRegistryHost.RegistryFor(FlowFieldLimits limits) => FlowExecutionService.RegistryForLimits(limits);
        public FlowRuntimeTimeouts RuntimeTimeouts => UPilotFlowProjectSettings.instance.RuntimeTimeouts;
        public bool UseServiceLifetimeStorage { get; }
        public string FlowStorageGeneration { get; }
        private readonly Func<bool> _resetEligible;
        private readonly FlowStepDiscovery _registry;
        private readonly IFlowGizmosAccess _gizmos;
        private static FlowUnityPersistenceHost Persistence => FlowUnityPersistenceHost.Instance;
        internal FlowUnityExecutorHost(FlowStepDiscovery registry, IFlowUnityGizmosAccess gizmos, bool useServiceLifetimeStorage = false)
        {
            UseServiceLifetimeStorage = useServiceLifetimeStorage;
            FlowStorageGeneration = useServiceLifetimeStorage ? FlowExecutionService.CurrentResetGeneration : "0";
            _resetEligible = useServiceLifetimeStorage ? FlowExecutionService.CaptureResetEligibility() : () => true;
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _gizmos = gizmos == null ? null : new GizmosAdapter(gizmos);
        }
        public bool IsCompiling
        {
            get
            {
                var status = UStatusService.Current;
                return UStatusService.IsCompiling(status) || status == UStatus.CompileDomainReloading ||
                    UStatusService.Activity(status) == "reload_pending";
            }
        }
        public void RequireMainThread() => FlowExecutionService.RequireMainThread();
        public string CheckPlanAdmission(IFlowExecutor executor, FlowStepPlan plan) =>
            FlowExecutionService.CheckExecutorAdmission(executor, FlowJson.Copy(plan));
        public string ServiceLifecycleId => UPilotServiceLifetime.Id;
        public string EditorIdentity => Persistence.EditorIdentity;
        public string ProjectRoot => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        public string FlowReportsDirectory => UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports, ProjectRoot);
        public string DiagnosticObservationSource => Logger.ServiceObservationSource;
        public IFlowReportCodec ReportCodec => FlowUnityReportCodec.Instance;
        public IFlowGizmosAccess GizmosAccess => _gizmos;
        public FlowStepValidation ValidatePlan(FlowStepPlan plan) => FlowJson.Copy(
            FlowPlanValidation.Validate(FlowJson.Copy(plan), _registry));
        public string CheckCurrentStepAdmission(FlowStepMetadata metadata) =>
            FlowExecutionService.CheckCurrentStepAdmission(FlowJson.Copy(metadata));
        public string CheckRestoreAdmission(FlowStepMetadata metadata, out bool compilationStarted) =>
            FlowExecutionService.CheckRestoreAdmission(FlowJson.Copy(metadata), out compilationStarted);
        public IDisposable EnterCallback(IFlowExecutor executor, bool writable, Action onCompilationStarted) =>
            FlowExecutionService.EnterCoreCallback(executor, writable, onCompilationStarted);
        public IDisposable EnterProfiledCallback(IFlowExecutor executor, bool writable, Action onCompilationStarted, string purpose) =>
            FlowExecutionService.EnterCoreCallback(executor, writable, onCompilationStarted, purpose);
        public Exception CreateStepFailure(string code, string message, Exception exception) => new FlowStepException(code, message, exception);
        public FlowStepPlan ClonePlan(FlowStepPlan plan) => FlowJson.Copy(
            FlowJson.Copy(FlowJson.Copy(plan)));
        public FlowStepRun CloneRun(FlowStepRun run) => FlowJson.Copy(
            FlowJson.Copy(FlowJson.Copy(run)));
        public string EncodeValidation(FlowStepValidation value) => JsonUtility.ToJson(FlowJson.Copy(value));
        public string EncodeGizmos(FlowGizmosObservation value) => JsonUtility.ToJson(FlowJson.Copy(value));
        public string EncodeBoundInputSource(FlowBoundInputSource value) => JsonUtility.ToJson(new FlowBoundInputSource
        {
            runId = value.runId, producerInstanceId = value.producerInstanceId, producerTypeIdentity = value.producerTypeIdentity,
            outputKey = value.outputKey, valueSha256 = value.valueSha256, outputsSha256 = value.outputsSha256,
            consumerInstanceId = value.consumerInstanceId, inputName = value.inputName,
        });
        [Serializable] private sealed class CompilationDiagnostic
        {
            public string operationId, instanceId, phase, businessCleanup, resourceError;
            public long compilationStartedAtUtcMs;
            public FlowStepError[] secondaryErrors;
        }
        public string EncodeCompilationDiagnostic(FlowCompilationDiagnostic value) => JsonUtility.ToJson(new CompilationDiagnostic
        {
            operationId = value.operationId, instanceId = value.instanceId, phase = value.phase,
            businessCleanup = value.businessCleanup, resourceError = value.resourceError,
            compilationStartedAtUtcMs = value.compilationStartedAtUtcMs,
            secondaryErrors = value.secondaryErrors?.Select(FlowJson.Copy).ToArray(),
        });
        [Serializable] private sealed class FinallyFailureDiagnostic
        {
            public string triggerInstanceId, cleanupOutcome;
            public long cleanupDeadlineUtcMs;
            public string[] unresolvedResources;
            public FlowStepError primaryError;
            public FlowStepError[] secondaryErrors;
        }
        public string EncodeFinallyFailureDiagnostic(FlowFinallyFailureDiagnostic value) => JsonUtility.ToJson(new FinallyFailureDiagnostic
        {
            triggerInstanceId = value.triggerInstanceId, cleanupOutcome = value.cleanupOutcome,
            cleanupDeadlineUtcMs = value.cleanupDeadlineUtcMs, unresolvedResources = value.unresolvedResources,
            primaryError = FlowJson.Copy(value.primaryError),
            secondaryErrors = value.secondaryErrors?.Select(FlowJson.Copy).ToArray(),
        });
        [Serializable] private sealed class Errors { public FlowStepError[] items; }
        public string EncodeErrors(FlowStepError[] items) => JsonUtility.ToJson(new Errors { items = items?.Select(FlowJson.Copy).ToArray() });
        // Identical field declaration order to the existing SessionState fence.
        public IFlowOwnedCapture CreateOwnedCapture(string path, string runId, bool restore) => new OwnedCapture(new FlowRunCapture(path, runId, restore));
        public IFlowEvidenceSession BorrowCapture(string sessionId) => new EvidenceSession(FlowEvidenceSession.Borrow(sessionId));
        public void VerifyStoppedCapture(IFlowCaptureObservation manifest) => FlowRunCapture.VerifyStopped(((CaptureObservation)manifest).Manifest);
        public string CaptureManifestPath(string sessionId) => UPilotConsoleCaptureApi.Status(sessionId).session?.manifestPath;
        public IFlowConsoleCollector CreateConsoleCollector(string sessionId, long from, long to) => new ConsoleCollector(new FlowConsoleCollector(sessionId, from, to));
        public IFlowConsoleCollector CreateConsoleCollector(string sessionId, long from, long to, int timeoutMs) => new ConsoleCollector(new FlowConsoleCollector(sessionId, from, to, timeoutMs / 1000d));
        public IFlowSnapshotAccess CreateSnapshotAccess(FlowSnapshotResourceState state, Action<FlowSnapshotResourceState, bool> commit, Func<long> clock) => new SnapshotAccess(state, commit, clock);
        public void CloseDiagnostics(string runId) => Logger.CloseDiagnostics(runId);
        public void ReportFailure(string category, string message, Exception exception, string scope, bool terminal) => Logger.ReportFailure(category, message + FlowUnityLogFormat.FailureContext(exception), exception, scope: scope, terminal: terminal);
        public void ReportWarning(string category, string message, string scope) => Logger.ReportWarning(category, message, scope);
        public void ReportDiagnosticFailure(Exception exception) =>
            Logger.WriteDiagnostic(Logger.LogLevel.Exception, "Flow", "Step 诊断输出失败" + FlowUnityLogFormat.FailureContext(exception),
                (Logger.LogLevel)FlowJournal.EffectiveLevel, exception);

        public string GetSessionString(string key, string defaultValue) => Persistence.GetSessionString(key, defaultValue);
        public void SetSessionString(string key, string value) => Persistence.SetSessionString(key, value);
        public void EraseSessionString(string key) => Persistence.EraseSessionString(key);
        public string SerializePlanHashProjection(FlowStepPlan value, int version) => Persistence.SerializePlanHashProjection(value, version);
        public string SerializeStepRun(FlowStepRun value, bool pretty) => Persistence.SerializeStepRun(value, pretty);
        public FlowStepRun DeserializeStepRun(string json) => Persistence.DeserializeStepRun(json);
        public string SerializeSuiteRun(FlowStepSuiteRun value, bool pretty) => Persistence.SerializeSuiteRun(value, pretty);
        public FlowStepSuiteRun DeserializeSuiteRun(string json) => Persistence.DeserializeSuiteRun(json);
        public string SerializeSuiteEnvelope(FlowSuiteRunEnvelope value, bool pretty) => Persistence.SerializeSuiteEnvelope(value, pretty);
        public FlowSuiteRunEnvelope DeserializeSuiteEnvelope(string json) => Persistence.DeserializeSuiteEnvelope(json);
        public string SerializeSuitePlan(FlowStepSuitePlan value, bool pretty) => Persistence.SerializeSuitePlan(value, pretty);
        public string SerializeSuiteRequest(FlowStepSuiteRequest value) => Persistence.SerializeSuiteRequest(value);
        public string SerializeAcceptance(FlowStepSuiteAcceptanceSnapshot value) => Persistence.SerializeAcceptance(value);
        public string SerializeMetadata(FlowStepMetadata value) => Persistence.SerializeMetadata(value);
        public FlowStepMetadata DeserializeMetadata(string json) => Persistence.DeserializeMetadata(json);

        private sealed class CaptureObservation : IFlowCaptureObservation
        {
            internal readonly ConsoleCaptureManifest Manifest;
            internal CaptureObservation(ConsoleCaptureManifest manifest) { Manifest = manifest; }
            public string sessionId => Manifest.sessionId;
            public bool active => Manifest.active;
            public long nextSequence => Manifest.nextSequence;
        }
        private sealed class OwnedCapture : IFlowOwnedCapture
        {
            private readonly FlowRunCapture _capture;
            internal OwnedCapture(FlowRunCapture capture) { _capture = capture; }
            public string SessionId => _capture.SessionId;
            public void Start() => _capture.Start();
            public IFlowCaptureObservation Observe() => new CaptureObservation(_capture.Observe());
            public bool StopAndVerify(long now, out IFlowCaptureObservation manifest, out FlowReportArtifact[] artifacts,
                Action<FlowReportArtifact[]> register = null, Func<bool> withinDeadline = null)
            {
                var stopped = _capture.StopAndVerify(now, out var observed, out var files,
                    register == null ? null : values => register(values?.Select(FlowJson.Copy).ToArray()), withinDeadline);
                manifest = observed == null ? null : new CaptureObservation(observed);
                artifacts = files?.Select(FlowJson.Copy).ToArray();
                return stopped;
            }
        }
        private sealed class EvidenceSession : IFlowBookmarkSession
        {
            private readonly FlowEvidenceSession _session;
            internal EvidenceSession(FlowEvidenceSession session) { _session = session; }
            public long Boundary() => _session.Boundary();
            public long Mark(string instanceId, bool endExclusive) => UPilotConsoleCaptureApi.FlowMark(_session.SessionId, instanceId, endExclusive);
        }
        private sealed class ConsoleCollector : IFlowConsoleCollector
        {
            private readonly FlowConsoleCollector _collector;
            internal ConsoleCollector(FlowConsoleCollector collector) { _collector = collector; }
            public bool Complete => _collector.Complete;
            public IReadOnlyList<FlowConsoleRecord> Records => _collector.Records;
            public FlowLogEvidence Evidence => FlowJson.Copy(_collector.Evidence);
            public void Poll() => _collector.Poll();
            public void Dispose() => _collector.Dispose();
        }
        private sealed class GizmosWindow : IFlowGizmosWindow
        {
            internal readonly FlowGizmosWindow Window;
            internal GizmosWindow(FlowGizmosWindow window) { Window = window; }
            public string id => Window.id;
            public string view => Window.view;
        }
        private sealed class GizmosAdapter : IFlowGizmosAccess
        {
            private readonly IFlowUnityGizmosAccess _access;
            internal GizmosAdapter(IFlowUnityGizmosAccess access) { _access = access; }
            public IFlowGizmosWindow[] Find(bool scene, bool game) => _access.Find(scene, game).Select(window => (IFlowGizmosWindow)new GizmosWindow(window)).ToArray();
            public bool Read(IFlowGizmosWindow window) => _access.Read(((GizmosWindow)window).Window);
            public void Set(IFlowGizmosWindow window, bool enabled) => _access.Set(((GizmosWindow)window).Window, enabled);
        }
        // A detached resource request; never a second execution/run owner. Only Core commits patches.
        private sealed class SnapshotAccess : IFlowSnapshotAccess
        {
            private readonly FlowStepRun _resources;
            private readonly FlowSnapshotEvidence _access;
            private readonly Action<FlowSnapshotResourceState, bool> _commit;
            internal SnapshotAccess(FlowSnapshotResourceState state, Action<FlowSnapshotResourceState, bool> commit, Func<long> clock)
            {
                _commit = commit;
                _resources = new FlowStepRun {
                    runId = state.runId, operationId = state.operationId, reportDirectory = state.reportDirectory,
                    snapshots = state.snapshots?.Select(FlowJson.Copy).ToList() ?? new(),
                    registeredArtifacts = state.artifacts?.Select(FlowJson.Copy).ToList() ?? new(),
                };
                _access = new FlowSnapshotEvidence(_resources, () => Commit(true), clock);
            }
            private void Commit(bool persist) => _commit(new FlowSnapshotResourceState {
                runId = _resources.runId, operationId = _resources.operationId, reportDirectory = _resources.reportDirectory,
                snapshots = _resources.snapshots.Select(FlowJson.Copy).ToArray(),
                artifacts = _resources.registeredArtifacts.Select(FlowJson.Copy).ToArray(),
            }, persist);
            private T Invoke<T>(Func<T> call) { try { return call(); } finally { Commit(false); } }
            public string Begin(string instanceId, string evidenceKey, string arguments) => Invoke(() => _access.Begin(instanceId, evidenceKey, arguments));
            public string Poll(string instanceId, string evidenceKey, bool cancel = false) => Invoke(() => _access.Poll(instanceId, evidenceKey, cancel));
            public string Error(string instanceId, string evidenceKey) => _access.Error(instanceId, evidenceKey);
            public bool CompleteItem(string instanceId, bool stopOnFailure = false, Func<bool> withinDeadline = null) =>
                Invoke(() => _access.CompleteItem(instanceId, stopOnFailure, withinDeadline));
            public bool StopAndObserveRelease(FlowSnapshotRecord record, Func<bool> withinDeadline = null) => Invoke(() => {
                var resource = _resources.snapshots.Single(value => value.instanceId == record.instanceId && value.evidenceKey == record.evidenceKey);
                return _access.StopAndObserveRelease(resource, withinDeadline: withinDeadline);
            });
        }
    }
}
