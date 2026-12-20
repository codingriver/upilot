// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class RestoringState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.Restoring;
    }
}
