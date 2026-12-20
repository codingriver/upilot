// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class StoppingState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.Stopping;
        internal override bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        {
            next = State;
            if (signal != LifecycleSignal.StopCompleted) return false;
            if (kind == LifecycleOperationKind.Stop) next = LifecycleState.Offline;
            else if (kind == LifecycleOperationKind.Restart) next = LifecycleState.Launching;
            else if (kind == LifecycleOperationKind.Update) next = LifecycleState.ApplyingUpdate;
            else if (kind == LifecycleOperationKind.Repair) next = LifecycleState.Repairing;
            return next != State;
        }
    }
}
