namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Main-thread, nonblocking action lifecycle. Validation checks syntax and static constraints
    /// without execution effects. Execute is dispatched at most once for an invocation, including
    /// across domain reload. Poll and Restore observe that original work and never replay it.
    /// Cleanup may be repeated, but succeeds only after owned work and resources are released.
    /// </summary>
    public interface IFlowStep
    {
        string Validate(string runId, string instanceId, string contextJson, string arguments);
        void Execute(string runId, string instanceId, string contextJson, string arguments);
        string Poll(string runId, string instanceId, string contextJson, string arguments);
        string GetError(string runId, string instanceId, string contextJson, string errorCode, string arguments);
        void Cancel(string runId, string instanceId, string contextJson, string arguments);
        string Cleanup(string runId, string instanceId, string contextJson, string arguments);
        string Restore(string runId, string instanceId, string contextJson, string arguments);
    }
}
