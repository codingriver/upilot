// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    internal sealed class AuthenticatingState : LifecycleStateNode
    {
        internal override LifecycleState State => LifecycleState.Authenticating;
        internal override bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        {
            next = signal == LifecycleSignal.AuthenticationSucceeded ? LifecycleState.Synchronizing :
                signal == LifecycleSignal.Disconnected ? LifecycleState.Connecting : State;
            return next != State;
        }
    }
}
