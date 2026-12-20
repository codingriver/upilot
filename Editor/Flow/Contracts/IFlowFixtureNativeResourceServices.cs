namespace CodingRiver.UPilot.Flow
{
    /// <summary>The original native resource instance and its exact existing root credentials; never a reconstructed handle.</summary>
    public interface IFlowFixtureNativeResources<TRoot> : IFlowV2NativeResources where TRoot : class
    {
        /// <summary>Lookup only. Requires this instance's original live provider/host/session credentials; never creates resources.</summary>
        TRoot ResolveReadyRoot(string runId, string activationId, string hostFactsJson, string uiFactsJson);
    }

    /// <summary>Composition only. The caller retains its existing per-host resource instance; this service owns no cache or lease.</summary>
    public interface IFlowFixtureNativeResourceServices<TRoot> where TRoot : class
    {
        IFlowFixtureNativeResources<TRoot> CreateFixtureNativeResources(string editorIdentity);
    }
}
