// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class WaitingForReloadState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.WaitingForReload;
        internal override bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        {
            next = kind == LifecycleOperationKind.Update && signal == LifecycleSignal.UpdateReloadRecovered
                ? LifecycleState.ApplyingUpdate : State;
            return next != State;
        }
    }
}
