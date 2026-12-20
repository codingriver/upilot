namespace CodingRiver.UPilot.Flow
{
    /// <summary>The single Core compiler reached through the existing explicit composition provider.</summary>
    public interface IFlowPlanCompilerService
    {
        FlowCompileResult Compile(FlowPlanRequest request, IFlowStepRegistry registry, IFlowPlanValidationHost host);
    }
}
