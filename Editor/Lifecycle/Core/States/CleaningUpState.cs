// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    // Failed Start/Restart releases only verified owned processes under its original deadline.
    internal sealed class CleaningUpState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.CleaningUp;
        internal override bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        {
            next = signal == LifecycleSignal.CleanupCompleted ? LifecycleState.Faulted : State;
            return next != State;
        }
    }
}
