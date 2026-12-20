using System;
using CodingRiver.UPilot.Flow.Editor;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration : IFlowManagedFixtureInvocationServices
    {
        public IDisposable SuppressInvocation() => FlowFixtureInvocationProviders.SuppressInvocation();
        public string CheckStartInvocation(FlowPlan plan) => FlowFixtureInvocationProviders.CheckStartInvocation(plan);
        public void Bind(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity) =>
            FlowFixtureInvocationProviders.Bind(executor, plan, identity);
        public FlowInvocationDisposition Check(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity) =>
            FlowFixtureInvocationProviders.Check(executor, plan, identity);
        public void RequireContinuation(IFlowExecutor executor, FlowPlan plan, string suiteRunId, string operationId) =>
            FlowFixtureInvocationProviders.RequireContinuation(executor, plan, suiteRunId, operationId);
        public void Advance(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity,
            FlowFixtureSnapshot fixtures, bool ending, long now, Action continueOriginalOwner) =>
            FlowFixtureInvocationProviders.Advance(executor, plan, identity, fixtures, ending, now, continueOriginalOwner);
        public FlowInvocationDisposition CheckScoped(IFlowExecutor executor, FlowPlan plan,
            FlowInvocationIdentity identity, FlowFixtureSnapshot fixtures) =>
            FlowFixtureInvocationProviders.CheckScoped(executor, plan, identity, fixtures);
    }
}
