namespace CodingRiver.UPilot.Flow
{
    /// <summary>Strict v2 envelope codec contract. Existing v1 codec and routing remain separate.
    /// Decode must validate raw primitive presence, JSON types/fields and resource bounds before DTO allocation;
    /// a DTO alone cannot establish those facts. Typed cross-binding follows decode and grants no execution permission.</summary>
    public interface IFlowV2PersistenceCodec
    {
        string SerializeSuiteCheckpoint(FlowSuiteCheckpointV2 checkpoint, bool pretty);
        FlowSuiteCheckpointV2 DeserializeSuiteCheckpoint(string json);
    }
}
