using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    internal sealed partial class FlowUnityExecutorHost : IFlowManagedInvocationHost
    {
        public void BindAcceptedInvocation(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity) =>
            FlowServiceBinding.RequireService<IFlowFixtureInvocationServices>().Bind(executor, plan, identity);
        public FlowInvocationDisposition CheckAcceptedInvocation(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity) =>
            FlowServiceBinding.RequireService<IFlowFixtureInvocationServices>().Check(executor, plan, identity);
        public void AdvanceAcceptedInvocation(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity,
            FlowFixtureSnapshot fixtures, bool ending, long now, System.Action continueOriginalOwner)
        {
            if (FlowServiceBinding.RequireService<IFlowFixtureInvocationServices>() is IFlowManagedFixtureInvocationServices managed)
                managed.Advance(executor, plan, identity, fixtures, ending, now, continueOriginalOwner);
        }
        public FlowInvocationDisposition CheckScopedInvocation(IFlowExecutor executor, FlowPlan plan,
            FlowInvocationIdentity identity, FlowFixtureSnapshot fixtures)
        {
            var services = FlowServiceBinding.RequireService<IFlowFixtureInvocationServices>();
            return services is IFlowManagedFixtureInvocationServices managed
                ? managed.CheckScoped(executor, plan, identity, fixtures) : services.Check(executor, plan, identity);
        }
    }
}
