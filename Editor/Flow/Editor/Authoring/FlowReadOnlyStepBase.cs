using System;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Declares protocol support for observations that never request a native phase.</summary>
    public abstract class FlowReadOnlyStepBase : FlowPhasedStepBase
    {
        public sealed override void ExecuteCommittedPhase(FlowCommittedPhase phase) =>
            throw new InvalidOperationException("FLOW_READ_ONLY_STEP_HAS_NO_NATIVE_PHASE");
    }
}
