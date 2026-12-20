// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot.Lifecycle
{
    // State policies choose a legal destination. Only ServiceLifecycleMachine commits it.
    internal abstract class LifecycleStateNode
    {
        internal abstract LifecycleState State { get; }
        internal virtual bool TryTransition(LifecycleOperationKind kind, LifecycleSignal signal, out LifecycleState next)
        { next = State; return false; }
    }
}
