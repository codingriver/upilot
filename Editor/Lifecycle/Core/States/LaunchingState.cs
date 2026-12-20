// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class LaunchingState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.Launching;
        internal override bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        { next = signal == LifecycleSignal.LaunchCompleted ? LifecycleState.Connecting : State; return next != State; }
    }
}
