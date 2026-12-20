namespace CodingRiver.UPilot.Flow
{
    /// <summary>Read-only access to the retained provider's original exact host and root credentials.</summary>
    public interface IFlowFixtureNativeHostResources<TRoot, THost> : IFlowFixtureNativeResources<TRoot>
        where TRoot : class where THost : class
    {
        /// <summary>Never creates, discovers, focuses or replaces a host. Revalidates the original ready credentials.</summary>
        THost ResolveReadyHost(string runId, string activationId, string hostFactsJson, string uiFactsJson);
    }
}
