using System;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration : IFlowExecutorServices
    {
        public IFlowExecutor CreateExecutor(IFlowStepRegistry registry, string storePath, IFlowExecutorHost host,
            out IFlowExecutorOwner owner, Func<long> clock = null, Action<string> failureDiagnostic = null) =>
            FlowStepExecutor.Create(registry, storePath, host, out owner, clock, failureDiagnostic);
        public string InputEvidenceHash(string json) => FlowStepExecutor.InputEvidenceHash(json);
        public void VerifyFrozenInputEvidence(FlowStepRecord record) => FlowStepExecutor.VerifyFrozenInputEvidence(record);
    }
}
