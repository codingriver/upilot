using System;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Resource intents use the original executor's typed native resource phases.</summary>
    public abstract class FlowResourceStepBase : FlowPhasedStepBase
    {
        public sealed override void ExecuteCommittedPhase(FlowCommittedPhase phase) =>
            throw new InvalidOperationException("FLOW_RESOURCE_PHASE_OWNED_BY_EXECUTOR");
    }
}
