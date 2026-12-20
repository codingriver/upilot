// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class ConnectingState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.Connecting;
        internal override bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        { next = signal == LifecycleSignal.SocketConnected ? LifecycleState.Authenticating : State; return next != State; }
    }
}
