using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Composition port only; the existing provider retains the original lexical invocation credentials.</summary>
    public interface IFlowFixtureInvocationServices
    {
        IDisposable SuppressInvocation();
        string CheckStartInvocation(FlowPlan plan);
        void Bind(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity);
        FlowInvocationDisposition Check(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity);
        void RequireContinuation(IFlowExecutor executor, FlowPlan plan, string suiteRunId, string operationId);
    }
    public interface IFlowManagedFixtureInvocationServices : IFlowFixtureInvocationServices
    {
        void Advance(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity,
            FlowFixtureSnapshot fixtures, bool ending, long now, Action continueOriginalOwner);
        FlowInvocationDisposition CheckScoped(IFlowExecutor executor, FlowPlan plan,
            FlowInvocationIdentity identity, FlowFixtureSnapshot fixtures);
    }
}
