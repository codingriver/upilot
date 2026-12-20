// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class RepairingState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.Repairing;
        internal override bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        {
            next = State;
            if (kind == LifecycleOperationKind.Repair && signal == LifecycleSignal.RepairApplied)
                next = LifecycleState.Launching;
            return next != State;
        }
    }
}
