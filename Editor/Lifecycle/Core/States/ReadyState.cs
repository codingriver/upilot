// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class ReadyState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.Ready;
        internal override bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        { next = signal == LifecycleSignal.Disconnected ? LifecycleState.Offline : State; return next != State; }
    }
}
