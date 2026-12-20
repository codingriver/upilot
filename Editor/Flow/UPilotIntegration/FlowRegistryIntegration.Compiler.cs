using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration : IFlowPlanCompilerService
    {
        public FlowCompileResult Compile(FlowPlanRequest request, IFlowStepRegistry registry, IFlowPlanValidationHost host) =>
            new FlowPlanCompiler(registry, host).Compile(request);
    }
}
