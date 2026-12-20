// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class PreparingState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.Preparing;
        internal override bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        {
            next = State;
            if (signal == LifecycleSignal.Disconnected && kind == LifecycleOperationKind.Disconnect)
                next = LifecycleState.Offline;
            else if (signal == LifecycleSignal.PreparedForStop &&
                (kind == LifecycleOperationKind.Stop || kind == LifecycleOperationKind.Restart || kind == LifecycleOperationKind.Update ||
                 kind == LifecycleOperationKind.Repair))
                next = LifecycleState.Stopping;
            else if (signal == LifecycleSignal.PreparedForLaunch && (kind == LifecycleOperationKind.Start || kind == LifecycleOperationKind.Update))
                next = LifecycleState.Launching;
            else if (signal == LifecycleSignal.PreparedForAttach &&
                (kind == LifecycleOperationKind.Start || kind == LifecycleOperationKind.Attach || kind == LifecycleOperationKind.Reconnect))
                next = LifecycleState.Connecting;
            return next != State;
        }
    }
}
