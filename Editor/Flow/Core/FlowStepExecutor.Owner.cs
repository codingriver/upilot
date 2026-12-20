using System;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        public static IFlowExecutor Create(IFlowStepRegistry registry, string storePath, IFlowExecutorHost host,
            out IFlowExecutorOwner owner, Func<long> clock = null, Action<string> failureDiagnostic = null)
        {
            var executor = new FlowStepExecutor(registry, storePath, host, clock, failureDiagnostic);
            owner = new OwnerControl(executor);
            return executor;
        }
        // A construction capability only. The enclosing Core remains the only state owner.
        private sealed class OwnerControl : IFlowExecutorOwner, IFlowV2ExecutorOwner, IFlowDeadlineOwner
        {
            private readonly FlowStepExecutor _executor;
            internal OwnerControl(FlowStepExecutor executor) { _executor = executor; }
            public Func<FlowStorageStage, Task> StorageStageGate
            {
                get => _executor._v2StorageStageGate;
                set { _executor.RequireControlEntry(); _executor._v2StorageStageGate = value; }
            }
            public bool StorageWorkPending => _executor._suiteStorageWork != null;
            public FlowNativeResourceObservation UnverifiedNativeObservation => _executor.UnverifiedNativeObservation;
            public Func<Func<FlowStepSuiteRun>, Task<FlowStepSuiteRun>> SuiteHistoryDispatch
            {
                get => _executor.SuiteHistoryDispatch;
                set { _executor.RequireControlEntry(); _executor.SuiteHistoryDispatch = value; }
            }
            public Func<string, Func<FlowSuiteRunEnvelope>, Task<FlowSuiteRunEnvelope>> SuiteStorageDispatch
            {
                get => _executor.SuiteStorageDispatch;
                set { _executor.RequireControlEntry(); _executor.SuiteStorageDispatch = value; }
            }
            public bool StopImmediately() => _executor.StopImmediately();
            public bool StopSuiteImmediately() => _executor.StopSuiteImmediately();
            public bool InterruptForCompilation() => _executor.InterruptForCompilation();
            public bool InterruptSuiteForCompilation() => _executor.InterruptSuiteForCompilation();
            public void Tick() => _executor.Tick();
            public void ObserveDeadlines() => _executor.ObserveExecutionDeadlines();
            public void RestoreStored() => _executor.RestoreStored();
            public void BeginRestoreWithSuiteProbe() => _executor.BeginRestoreWithSuiteProbe();
            public void Abort(string code, string message, string diagnostic = "")
            {
                _executor.V2RequestSafetyStop(code);
            }
            public void Dispose() => _executor.Dispose();
        }
    }
}
