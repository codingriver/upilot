// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class SynchronizingState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.Synchronizing;
        internal override bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        {
            next = signal == LifecycleSignal.BootstrapSucceeded
                ? (kind == LifecycleOperationKind.Update ? LifecycleState.VerifyingUpdate : LifecycleState.Ready) :
                signal == LifecycleSignal.Disconnected ? LifecycleState.Connecting : State;
            return next != State;
        }
    }
}
