using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Finite facts for one bound native action, never a runner, global lifecycle state or deadline.
    /// Each DispatchOnce requires a different phase ticket committed by the original Core owner.
    /// The binding may not acquire resources, repair a session, fall back to another driver or execute a private loop.
    /// </summary>
    public interface IFlowNativeActionBinding<TRoot> where TRoot : class
    {
        TRoot Root { get; }
        string DriverName { get; }
        string NextKind { get; }
        bool ReadyForNext { get; }
        bool Dispatched { get; }
        bool ReadbackVerified { get; }
        bool MutationUnverified { get; }
        int CompletedCalls { get; }
        string ReceiptJson { get; }
        void DispatchOnce(string kind, string originalTicketId, Action checkOriginalOwner);
        bool Observe(Action checkOriginalOwner);
    }

    /// <summary>
    /// Optional action port on the original retained resource instance. Binding looks up that instance's
    /// exact already-ready host/session credentials; it must not create a fixture, driver or resource lease.
    /// No SDK type crosses this boundary and no second provider registry is introduced.
    /// </summary>
    public interface IFlowFixtureNativeActionResources<TRoot> : IFlowFixtureNativeResources<TRoot> where TRoot : class
    {
        IFlowNativeActionBinding<TRoot> BindReadyAction(string runId, string activationId,
            string hostFactsJson, string uiFactsJson, string action, string argumentsJson, Action checkOriginalOwner);
    }
}
