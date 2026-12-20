using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Pure detached projection of the accepted parent's sole action records. No IO or latest fallback.</summary>
    public sealed class FlowAcceptedOutputResolver : IFlowPredicateOutputResolver
    {
        private sealed class ActionLocation
        {
            internal FlowAction Action;
            internal string Phase;
            internal FlowBoundedLoop[] Loops;
        }
        private readonly FlowSuiteCheckpointV2 _accepted;
        private readonly FlowPlan _plan;
        private readonly int _beforeRecordIndex;
        private readonly Dictionary<string, ActionLocation> _actions = new(StringComparer.Ordinal);
        public FlowAcceptedOutputResolver(FlowPlan acceptedPlan, FlowSuiteCheckpointV2 acceptedParent, int beforeRecordIndex = int.MaxValue)
        {
            _plan = acceptedPlan ?? throw new ArgumentNullException(nameof(acceptedPlan));
            if (acceptedParent == null) throw new ArgumentNullException(nameof(acceptedParent));
            _accepted = FlowExecutionJournal.IsJournal(acceptedParent.storageFormatVersion) ? acceptedParent
                : FlowDtoGraph.Copy(acceptedParent, FlowPersistenceDtoPolicy.Instance);
            if (beforeRecordIndex < 0) throw new ArgumentOutOfRangeException(nameof(beforeRecordIndex));
            _beforeRecordIndex = beforeRecordIndex;
            var control = _accepted.activeChild?.control;
            if (control == null) return;
            var definitions = _plan.Cases.Where(item => item.CaseId == control.caseId).ToArray();
            if (definitions.Length != 1) return;
            void Index(FlowNode node, string phase, List<FlowBoundedLoop> loops)
            {
                if (node is FlowAction action)
                    _actions.Add(action.NodeId, new ActionLocation { Action = action, Phase = phase, Loops = loops.ToArray() });
                else if (node is FlowSequence sequence)
                    foreach (var child in sequence.Children) Index(child, phase, loops);
                else if (node is FlowIf branch)
                { Index(branch.Then, phase, loops); if (branch.Else != null) Index(branch.Else, phase, loops); }
                else if (node is FlowBoundedLoop loop)
                {
                    var nested = new List<FlowBoundedLoop>(loops) { loop };
                    if (loop.Probe != null) Index(loop.Probe, phase, nested);
                    Index(loop.Body, phase, nested);
                }
            }
            Index(definitions[0].Normal, "Normal", new List<FlowBoundedLoop>());
            Index(definitions[0].Finally, "Finally", new List<FlowBoundedLoop>());
        }
        private FlowAcceptedOutputResolver(FlowAcceptedOutputResolver source, int beforeRecordIndex)
        {
            if (beforeRecordIndex < 0) throw new ArgumentOutOfRangeException(nameof(beforeRecordIndex));
            _plan = source._plan; _accepted = source._accepted;
            _actions = source._actions; _beforeRecordIndex = beforeRecordIndex;
        }
        // All views share one privately detached immutable graph, avoiding a complete parent copy per consumer.
        internal FlowAcceptedOutputResolver BeforeRecord(int index) => new(this, index);
        public FlowPredicateOutputLookup Resolve(FlowPredicateOutputQuery query)
        {
            FlowPredicateOutputLookup Rejected(FlowPredicateOutputStatus status) => new(status);
            var child = _accepted.activeChild; var control = child?.control; var header = child?.header;
            if (query?.Scope == null || control == null || header?.steps == null || child.occurrences == null
                || _accepted.acceptedPlan?.sha256 != _plan.PlanHash || child.planHash != _plan.PlanHash || header.planHash != _plan.PlanHash
                || control.planHash != _plan.PlanHash || query.PlanHash != _plan.PlanHash
                || query.Scope.RunId != header.runId || control.runId != header.runId
                || query.Scope.SelectionId != control.selectionId || query.Scope.CaseId != control.caseId
                || query.Scope.CaseActivationId != control.caseActivationId)
                return Rejected(FlowPredicateOutputStatus.Stale);
            var suite = _accepted.suite;
            if (suite?.caseRuns == null || child.commitId != _accepted.commitId || child.parentRevision != _accepted.revision
                || child.parentSuiteRunId != suite.suiteRunId || suite.planHash != _plan.PlanHash
                || header.operationId != suite.operationId || header.serviceLifecycleId != suite.serviceLifecycleId
                || header.editorIdentity != suite.editorIdentity)
                return Rejected(FlowPredicateOutputStatus.Stale);
            var rows = suite.caseRuns.Where(row => row != null && row.runId == header.runId).ToArray();
            if (rows.Length != 1 || rows[0].rowId != control.selectionId || rows[0].caseId != control.caseId
                || rows[0].caseInstanceId != control.caseActivationId || !rows[0].startCommitted || !rows[0].startIntent)
                return Rejected(FlowPredicateOutputStatus.Stale);
            if (!_actions.TryGetValue(query.ProducerNodeId ?? "", out var location)) return Rejected(FlowPredicateOutputStatus.Missing);
            var action = location.Action;
            if (query.TypeIdentity != action.TypeIdentity || query.ImplementationRevision != action.ImplementationRevision)
                return Rejected(FlowPredicateOutputStatus.Stale);
            var matches = new List<FlowOccurrenceCheckpoint>();
            foreach (var occurrence in child.occurrences)
            {
                if (occurrence == null || occurrence.nodeId != query.ProducerNodeId || occurrence.recordIndex >= _beforeRecordIndex) continue;
                var ancestry = occurrence.loopAncestry;
                if (ancestry == null || ancestry.Length != location.Loops.Length) return Rejected(FlowPredicateOutputStatus.Unverified);
                var activations = new HashSet<string>(StringComparer.Ordinal);
                for (int index = 0; index < ancestry.Length; index++)
                    if (ancestry[index] == null || ancestry[index].nodeId != location.Loops[index].NodeId
                        || string.IsNullOrWhiteSpace(ancestry[index].activationId) || !activations.Add(ancestry[index].activationId)
                        || !FlowLoopSemantics.AllowsIteration(location.Loops[index], ancestry[index].iteration, location.Action.NodeId))
                        return Rejected(FlowPredicateOutputStatus.Unverified);
                var inner = ancestry.LastOrDefault();
                bool sameLoop = inner == null
                    ? query.Scope.LoopDefinitionId == "" && query.Scope.LoopActivationId == "" && query.Scope.Iteration == -1
                    : query.Scope.LoopDefinitionId == inner.nodeId && query.Scope.LoopActivationId == inner.activationId && query.Scope.Iteration == inner.iteration;
                if (sameLoop) matches.Add(occurrence);
            }
            if (matches.Count == 0) return Rejected(FlowPredicateOutputStatus.Missing);
            if (matches.Count != 1) return Rejected(FlowPredicateOutputStatus.Unverified);
            var found = matches[0];
            if (found.recordIndex < 0 || found.recordIndex >= header.steps.Count || found.phase != location.Phase
                || found.implementationRevision != action.ImplementationRevision)
                return Rejected(FlowPredicateOutputStatus.Stale);
            var record = header.steps[found.recordIndex];
            if (record == null || record.instanceId != found.occurrenceId || record.typeIdentity != action.TypeIdentity
                || string.IsNullOrWhiteSpace(found.occurrenceId)) return Rejected(FlowPredicateOutputStatus.Stale);
            if (record.outcome != FlowStepStatus.Succeeded && record.outcome != FlowStepStatus.SucceededWithWarnings)
                return Rejected(FlowPredicateOutputStatus.Failed);
            if (!record.outputsCommitted || record.stage != "Completed") return Rejected(FlowPredicateOutputStatus.Uncommitted);
            if (record.cleanupState != "Verified") return Rejected(FlowPredicateOutputStatus.Unverified);
            if (record.outputsJson == null || !FlowExecutionJournal.IsJournal(_accepted.storageFormatVersion)
                && (record.outputsSha256 == null || FlowCanonicalJson.Hash(record.outputsJson) != record.outputsSha256))
                return Rejected(FlowPredicateOutputStatus.Unverified);
            return new FlowPredicateOutputLookup(FlowPredicateOutputStatus.Available,
                new FlowPredicateOutputOccurrence(query.PlanHash, query.Scope, query.ProducerNodeId, action.TypeIdentity,
                    action.ImplementationRevision, found.occurrenceId,
                    record.outcome == FlowStepStatus.Succeeded ? FlowPredicateProducerOutcome.Succeeded : FlowPredicateProducerOutcome.SucceededWithWarnings,
                    record.outputsCommitted, true, record.outputsJson, record.outputsSha256));
        }
    }
}
