using System;
namespace CodingRiver.UPilot.Flow
{
    /// <summary>Optional, read-only, nonblocking environment match. Exceptions are failures, not mismatches.</summary>
    public interface IFlowPrepareStep
    {
        bool MatchPrepareState(FlowPrepareContext context);
    }
    /// <summary>Frozen arguments and identity only; no State writer, output publisher or resource owner.</summary>
    public sealed class FlowPrepareContext
    {
        public FlowJsonValue Arguments { get; }
        public string RunId { get; }
        public string CaseId { get; }
        public string NodeId { get; }
        public long DeadlineUtcMs { get; }
        public FlowPrepareContext(FlowJsonValue arguments, string runId, string caseId, string nodeId, long deadlineUtcMs)
        { Arguments = arguments ?? throw new ArgumentNullException(nameof(arguments)); RunId = runId; CaseId = caseId; NodeId = nodeId; DeadlineUtcMs = deadlineUtcMs; }
    }
}
