namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Explicit provider declaration for the single registry's Flow metadata.
    /// Discovery reads type assignability without constructing a Step. This contract is not a sandbox.
    /// It does not change the serialized legacy FlowStepMetadata contract.
    /// </summary>
    public interface IFlowReadOnlyStep { }
}
