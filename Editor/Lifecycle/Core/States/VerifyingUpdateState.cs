// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class VerifyingUpdateState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.VerifyingUpdate;
        internal override bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        {
            next = State;
            if (kind != LifecycleOperationKind.Update) return false;
            if (signal == LifecycleSignal.UpdateVerified) next = LifecycleState.Ready;
            else if (signal == LifecycleSignal.Disconnected) next = LifecycleState.Connecting;
            return next != State;
        }
    }
}
