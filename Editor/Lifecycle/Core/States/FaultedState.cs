// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class FaultedState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.Faulted;
    }
}
