using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Read-only projection of the sole Core owner. Never used to advance execution.</summary>
    [Serializable] public sealed class FlowResponsibilitySnapshot
    {
        public string contract = "upilot.flow.responsibility/1";
        public FlowTaskResponsibility batch, suite, @case, executor;
        public FlowTaskResponsibility[] suites = Array.Empty<FlowTaskResponsibility>(), cases = Array.Empty<FlowTaskResponsibility>();
        public FlowFailureAttribution[] faults = Array.Empty<FlowFailureAttribution>();
        public bool executionBlocked;
        public int isolatedWorkPending;
        public string blockingFaultId = "", blockingReason = "";
    }

    [Serializable] public sealed class FlowTaskResponsibility
    {
        public string scope, ownerId, parentOwnerId, operationId;
        public string batchId = "", sourceItemId = "", suiteRunId = "", caseRunId = "";
        public string caseId = "", caseInstanceId = "", status = "", phase = "";
        public bool terminal;
        public long deadlineUtcMs, finishedAtUtcMs;
        public string[] ownFaultIds = Array.Empty<string>(), childFaultIds = Array.Empty<string>(), affectedByFaultIds = Array.Empty<string>();
    }

    [Serializable] public sealed class FlowFailureAttribution
    {
        public string faultId, ownerScope, ownerId, code, message, phase;
        public string operationId = "";
        public string causedByFaultId = "", batchId = "", sourceItemId = "", suiteRunId = "", caseRunId = "";
        public string caseId = "", caseInstanceId = "", occurrenceId = "", stepId = "";
        public bool blocksExecutor;
    }

    public interface IFlowResponsibilityDiagnostics
    {
        FlowResponsibilitySnapshot GetResponsibilitySnapshot();
    }
}
