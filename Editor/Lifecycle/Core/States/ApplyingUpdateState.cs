// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class ApplyingUpdateState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.ApplyingUpdate;
        internal override bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        {
            next = State;
            if (kind != LifecycleOperationKind.Update) return false;
            if (signal == LifecycleSignal.UpdateReloadRequired) next = LifecycleState.WaitingForReload;
            else if (signal == LifecycleSignal.UpdateApplied) next = LifecycleState.Preparing;
            else if (signal == LifecycleSignal.UpdateInstalled) next = LifecycleState.Offline;
            return next != State;
        }
    }
}
