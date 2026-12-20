using System;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Unity host composition. Flow.Core owns all execution state and accepted starts.</summary>
    public sealed partial class FlowExecutorHostBinding : IDisposable
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileExecutorTick = new("UPilot.Flow.Executor.Tick");

        private readonly IFlowExecutor _core;
        // Retains the original host, never another executor or fixture owner.
        private readonly FlowUnityExecutorHost _host;
        internal UnityEngine.UIElements.VisualElement ResolveReadyUiRoot(string runId, string activationId,
            string hostFactsJson, string uiFactsJson) => _host.ResolveReadyUiRoot(runId, activationId, hostFactsJson, uiFactsJson);
        internal UnityEditor.EditorWindow ResolveReadyUiHost(string runId, string activationId,
            string hostFactsJson, string uiFactsJson) => _host.ResolveReadyUiHost(runId, activationId, hostFactsJson, uiFactsJson);
        private readonly IFlowExecutorOwner _owner;
        internal IFlowNativeActionBinding<UnityEngine.UIElements.VisualElement> BindReadyUiAction(string runId, string activationId,
            string hostFactsJson, string uiFactsJson, string action, string argumentsJson, Action checkOriginalOwner) =>
            _host.BindReadyUiAction(runId, activationId, hostFactsJson, uiFactsJson, action, argumentsJson, checkOriginalOwner);
        internal IFlowExecutorOwner OwnerExecutor => _owner;
        internal IFlowExecutor CoreExecutor => _core;
        internal FlowExecutionService.AdmissionResult CheckAcceptedPlanAdmission(FlowPlan plan) => _host.CheckAcceptedPlanAdmissionResult(null, plan);
        internal FlowFixtureSnapshot ReadFixtureSnapshot(string suiteRunId, string operationId) =>
            (_core as IFlowFixtureSnapshotSource)?.ReadFixtureSnapshot(suiteRunId, operationId);
        internal const long ImmediateStopReleaseTimeoutMs = FlowExecutorLimits.ImmediateStopReleaseTimeoutMs;
        internal FlowExecutorHostBinding(FlowStepDiscovery registry, string storePath, Func<long> clock = null,
            IFlowUnityGizmosAccess gizmosAccess = null,
            Action<string> failureDiagnostic = null, bool useServiceLifetimeStorage = false)
        {
            _host = new FlowUnityExecutorHost(registry, gizmosAccess, useServiceLifetimeStorage);
            _core = FlowServiceBinding.RequireService<IFlowExecutorServices>().CreateExecutor(
                registry.CoreRegistry, storePath, _host, out _owner, clock, failureDiagnostic);
            _host.StorageReady = () => FlowExecutionService.WakeOriginalStorage(this);
        }
        public FlowStepRun State => FlowJson.Copy(_core.State);
        public FlowStepSuiteRun SuiteState => FlowJson.Copy(_core.SuiteState);
        internal string OperationId => _core.OperationId;
        internal FlowStartReceipt StartReceipt => (_core as IFlowV2Executor)?.StartReceipt;
        internal bool StorageWorkPending => (_owner as IFlowV2ExecutorOwner)?.StorageWorkPending == true;
        public bool Busy => _core.Busy;
        internal bool RequiresTick => (_core as IFlowExecutorUpdateSource)?.RequiresTick ?? _core.Busy;
        internal bool InitialRecoveryPending => _core.InitialRecoveryPending;
        internal string InitialRecoveryError => _core.InitialRecoveryError;
        internal bool ReleasingTerminalResources => _core.ReleasingTerminalResources;
        internal bool ReleasingImmediateStopResources => _core.ReleasingImmediateStopResources;
        internal long ExecutionDeadlineUtcMs => _core.ExecutionDeadlineUtcMs;
        public FlowStepValidation Validate(FlowStepPlan plan) => FlowJson.Copy(_core.Validate(FlowJson.Copy(plan)));
        internal FlowStepRun Historical(string runId, string operationId = null) => FlowJson.Copy(_core.Historical(runId, operationId));
        public FlowStepSuiteRun HistoricalSuite(string suiteRunId, string operationId) => FlowJson.Copy(_core.HistoricalSuite(suiteRunId, operationId));
        public void RequestCancel() => _core.RequestCancel();
        public void RequestSuiteCancel() => _core.RequestSuiteCancel();
        internal bool StopImmediately() => _owner.StopImmediately();
        internal bool StopSuiteImmediately() => _owner.StopSuiteImmediately();
        internal bool InterruptForCompilation() => _owner.InterruptForCompilation();
        internal bool InterruptSuiteForCompilation() => _owner.InterruptSuiteForCompilation();
        private bool _finalWriterReloadLock;
        private void HoldFinalWriterReloadLock(bool hold)
        {
            if (_finalWriterReloadLock == hold) return;
            if (hold) UnityEditor.EditorApplication.LockReloadAssemblies();
            else UnityEditor.EditorApplication.UnlockReloadAssemblies();
            _finalWriterReloadLock = hold;
        }
        private void UpdateFinalWriterReloadLock() => HoldFinalWriterReloadLock(
            !UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode && (_core as IFlowFinalExitStorage)?.WritingFinalEvidence == true);
        internal void ObserveDeadlines()
        {
            try { (_owner as IFlowDeadlineOwner)?.ObserveDeadlines(); }
            finally { UpdateFinalWriterReloadLock(); }
        }
        internal void Tick()
        {
            using var profile = ProfileExecutorTick.Auto();
            try { _owner.Tick(); }
            finally { UpdateFinalWriterReloadLock(); }
        }
        internal void RestoreStored() => _owner.RestoreStored();
        internal void BeginRestoreWithSuiteProbe() => _owner.BeginRestoreWithSuiteProbe();
        internal void Finish(string status, string code, string message, string diagnostic = "")
        {
            if (status != "Aborted") throw new ArgumentException("STEP_OWNER_STATUS_FORBIDDEN", nameof(status));
            _owner.Abort(code, message, diagnostic);
        }
        internal void SaveCheckpoint(string runId, string instanceId, string checkpointJson) => _core.SaveCheckpoint(runId, instanceId, checkpointJson);
        internal void SaveSharedValue(string runId, string instanceId, string key, string valueJson) => _core.SaveSharedValue(runId, instanceId, key, valueJson);
        internal void PublishOutput(string runId, string instanceId, string key, string valueJson) => _core.PublishOutput(runId, instanceId, key, valueJson);
        internal void StartRunCapture(string runId, string instanceId) => _core.StartRunCapture(runId, instanceId);
        internal void ObserveRunCapture(string runId, string instanceId) => _core.ObserveRunCapture(runId, instanceId);
        internal string Snapshot(string runId, string instanceId, string evidenceKey, string arguments, bool cancel) => _core.Snapshot(runId, instanceId, evidenceKey, arguments, cancel);
        internal string SnapshotError(string runId, string instanceId, string evidenceKey) => _core.SnapshotError(runId, instanceId, evidenceKey);
        internal void RegisterArtifact(string runId, string instanceId, string kind, string path) => _core.RegisterArtifact(runId, instanceId, kind, path);
        internal string WriteTextArtifact(string runId, string instanceId, string kind, string fileName, string content) => _core.WriteTextArtifact(runId, instanceId, kind, fileName, content);
        internal string WriteJsonArtifact(string runId, string instanceId, string kind, string fileName, string rawJson) => _core.WriteJsonArtifact(runId, instanceId, kind, fileName, rawJson);
        internal static string InputEvidenceHash(string json) => FlowServiceBinding.RequireService<IFlowExecutorServices>().InputEvidenceHash(json);
        internal static void VerifyFrozenInputEvidence(FlowStepRecord record) =>
            FlowServiceBinding.RequireService<IFlowExecutorServices>().VerifyFrozenInputEvidence(FlowJson.Copy(record));
        internal static void ValidateInputBindings(FlowStepPlan plan, FlowStepDiscovery registry, FlowStepInputBinding[] bindings) =>
            FlowServiceBinding.DefinitionServices.ValidateInputBindings(FlowJson.Copy(plan), registry.CoreRegistry,
                bindings?.Select(FlowJson.Copy).ToArray());
        internal void ReleaseHardResetResources() => _host.ReleaseHardResetResources();
        public void Dispose() => Dispose(false);
        internal void Dispose(bool domainReload)
        {
            HoldFinalWriterReloadLock(false);
            _host.StorageReady = null;
            try { _owner.Dispose(); }
            catch (Exception original)
            {
                try { _host.ReleaseMethodTimingOnDispose(domainReload); }
                catch (Exception cleanup) { throw new AggregateException("Flow owner disposal and profiler release failed.", original, cleanup); }
                throw;
            }
            _host.ReleaseMethodTimingOnDispose(domainReload);
        }

        private Func<Func<FlowStepSuiteRun>, Task<FlowStepSuiteRun>> _suiteHistoryDispatch;
        internal Func<Func<FlowStepSuiteRun>, Task<FlowStepSuiteRun>> SuiteHistoryDispatch
        {
            get => _suiteHistoryDispatch;
            set {
                _suiteHistoryDispatch = value;
                _owner.SuiteHistoryDispatch = value == null ? null : work => ConvertTask(
                    value(() => FlowJson.Copy(work())), FlowJson.Copy);
            }
        }
        private Func<string, Func<FlowSuiteRunEnvelope>, Task<FlowSuiteRunEnvelope>> _suiteStorageDispatch;
        internal Func<string, Func<FlowSuiteRunEnvelope>, Task<FlowSuiteRunEnvelope>> SuiteStorageDispatch
        {
            get => _suiteStorageDispatch;
            set {
                _suiteStorageDispatch = value;
                _owner.SuiteStorageDispatch = value == null ? null : (phase, work) => ConvertTask(
                    value(phase, () => FlowJson.Copy(work())), FlowJson.Copy);
            }
        }
        // Preserve synchronous completion for existing dispatcher gates; await only incomplete work.
        private static Task<TOutput> ConvertTask<TInput, TOutput>(Task<TInput> task, Func<TInput, TOutput> convert)
        {
            if (task == null) return null;
            if (task.Status == TaskStatus.RanToCompletion) return Task.FromResult(convert(task.GetAwaiter().GetResult()));
            return AwaitConverted(task, convert);
        }
        private static async Task<TOutput> AwaitConverted<TInput, TOutput>(Task<TInput> task, Func<TInput, TOutput> convert) => convert(await task.ConfigureAwait(false));
    }
}
