using CodingRiver.UPilot.Flow.Editor;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration : IFlowFixtureCapabilityServices
    {
        public string CheckRuntimeSupport(FlowPlan plan) => FlowFixtureNativeProviders.CheckRuntimeSupport(plan);
        public string CheckPlan(FlowPlan plan, string editorIdentity) => FlowFixtureNativeProviders.CheckPlan(plan, editorIdentity);
        public bool IsRuntimeRejectionCode(string code) => FlowFixtureNativeProviders.IsRuntimeRejectionCode(code);
    }
}
