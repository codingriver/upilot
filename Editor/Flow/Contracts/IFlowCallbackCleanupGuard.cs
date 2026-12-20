namespace CodingRiver.UPilot.Flow
{
    /// <summary>Checks the original owner's accepted Cleanup callback and its existing deadline; creates no budget.</summary>
    public interface IFlowCallbackCleanupGuard
    {
        void RequireOriginalCleanup(string runId, string instanceId);
    }
}
