using System;
using System.Collections.Generic;
using System.Linq;
namespace CodingRiver.UPilot.Flow
{
    public interface IFlowInitialControlExecutor
    {
        FlowStartReceipt StartAccepted(FlowAcceptedPlanCheckpoint acceptedPlan, string operationId, string initialCommandId, FlowControlCommandKind initialControl);
    }
    public interface IFlowControlSnapshotSource
    {
        FlowControlSnapshot ReadControlSnapshot(string suiteRunId, string operationId);
    }
    /// <summary>Detached committed owner facts. A caller cannot advance the owner's control state.</summary>
    public sealed class FlowControlSnapshot
    {
        public IReadOnlyList<FlowPrepareSelection> PrepareSelections { get; }
        private readonly HashSet<string> _evaluatedPredicates;
        private readonly HashSet<string> _activeNodes;
        private readonly Dictionary<string, bool> _singlePassDecisions = new(StringComparer.Ordinal);
        internal bool? SinglePassDecision(string nodeId) =>
            _singlePassDecisions.TryGetValue(nodeId, out bool value) ? value : (bool?)null;
        internal string PredicateRunId { get; }
        internal bool HasEvaluatedPredicate(string nodeId) => _evaluatedPredicates.Contains(nodeId);
        internal bool HasActiveNode(string nodeId) => _activeNodes.Contains(nodeId);

        // A new activation in a loop must not inherit a previous iteration's decision.
        internal static HashSet<string> EvaluatedPredicates(FlowRunCheckpointV2 child)
        {
            var decisions = child?.predicateDecisions ?? Array.Empty<FlowPredicateDecisionCheckpoint>();
            var nodes = new HashSet<string>(decisions.Select(item => item.nodeId), StringComparer.Ordinal);
            var current = child?.control?.frames?.LastOrDefault();
            if (current != null && !decisions.Any(item => item.frameActivationId == current.activationId))
                nodes.Remove(current.nodeId);
            return nodes;
        }

        public string SuiteRunId { get; }
        public string OperationId { get; }
        public string CommitId { get; }
        public long Revision { get; }
        public long DeadlineUtcMs { get; }
        public long PausedAtUtcMs { get; }
        public long PauseDeadlineUtcMs { get; }
        public string PauseTimeoutPolicy { get; }
        public string Mode { get; }
        public string LastCommandId { get; }
        public string LastCommandKind { get; }
        public string GrantId { get; }
        public string GrantedOccurrenceId { get; }
        public IReadOnlyList<string> CommandIds { get; }
        public bool Terminal { get; }
        public FlowControlSnapshot(FlowSuiteCheckpointV2 parent, long pausedAtUtcMs = 0, long pauseDeadlineUtcMs = 0, string pauseTimeoutPolicy = "")
        {
            if (parent?.suite == null || parent.pause == null) throw new ArgumentException("FLOW_CONTROL_PARENT_REQUIRED", nameof(parent));
            PrepareSelections = Array.AsReadOnly((parent.activeChild?.prepareSelections ?? Array.Empty<FlowPrepareSelection>())
                .Select(item => new FlowPrepareSelection { nodeId = item.nodeId, selected = item.selected }).ToArray());
            PredicateRunId = parent.activeChild?.header?.runId;
            _evaluatedPredicates = EvaluatedPredicates(parent.activeChild);
            _activeNodes = new HashSet<string>((parent.activeChild?.control?.frames ?? Array.Empty<FlowControlFrameCheckpoint>())
                .Where(frame => frame.stage != "Done").Select(frame => frame.nodeId), StringComparer.Ordinal);
            // A loop iteration cannot decide which branch the remaining iterations will take.
            foreach (var decision in parent.activeChild?.predicateDecisions ?? Array.Empty<FlowPredicateDecisionCheckpoint>())
                if (decision.known && decision.loopAncestry?.Length == 0)
                    _singlePassDecisions[decision.nodeId] = decision.value;
            SuiteRunId = parent.suite.suiteRunId; OperationId = parent.suite.operationId;
            CommitId = parent.commitId; Revision = parent.revision; DeadlineUtcMs = parent.suite.deadlineUtcMs;
            Mode = parent.pause.mode; GrantId = parent.pause.grantId; GrantedOccurrenceId = parent.pause.grantedOccurrenceId;
            CommandIds = Array.AsReadOnly((parent.pause.commands ?? Array.Empty<FlowControlCommandCheckpoint>()).Select(item => item.commandId).ToArray());
            var last = parent.pause.commands?.LastOrDefault();
            LastCommandId = last?.commandId ?? ""; LastCommandKind = last?.kind ?? "";
            PausedAtUtcMs = pausedAtUtcMs; PauseDeadlineUtcMs = pauseDeadlineUtcMs; PauseTimeoutPolicy = pauseTimeoutPolicy ?? "";
            Terminal = parent.suite.terminal;
        }
    }
}
