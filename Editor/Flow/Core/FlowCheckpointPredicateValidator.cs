using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Check persisted predicate facts only. No admission, history synthesis or latest lookup.</summary>
    internal static class FlowCheckpointPredicateValidator
    {
        private const string Invalid = "FLOW_CHECKPOINT_PREDICATE_INVALID";
        private const string EvidenceInvalid = "FLOW_CHECKPOINT_PREDICATE_EVIDENCE";

        internal static void Validate(FlowCheckpointBinding context, IList<string> unsupportedReasons)
        {
            Require(context != null && unsupportedReasons != null, Invalid, "activeChild.predicateDecisions", "Predicate validation context is missing.");
            var decisions = context.Envelope.activeChild.predicateDecisions;
            Require(decisions != null, Invalid, "activeChild.predicateDecisions", "Predicate decisions must be an explicit array.");
            var requests = new HashSet<string>(StringComparer.Ordinal);
            var evaluations = new HashSet<string>(StringComparer.Ordinal);
            var selectedInputs = decisions.Length == 0 ? null : FlowJsonCodec.ParseJson(context.Selection.InputsJson);
            string selectedInputsHash = decisions.Length == 0 ? "" : FlowCanonicalJson.Hash(context.Selection.InputsJson);
            long lastAccepted = 0;
            bool finallyDecisions = false;
            for (int index = 0; index < decisions.Length; index++)
            {
                string path = "activeChild.predicateDecisions[" + index + "]";
                var decision = decisions[index];
                Require(decision != null && !string.IsNullOrWhiteSpace(decision.requestId)
                    && requests.Add(decision.requestId), Invalid, path + ".requestId", "Each accepted predicate needs a distinct request ID.");
                Require(!string.IsNullOrWhiteSpace(decision.frameActivationId) && !string.IsNullOrWhiteSpace(decision.parentActivationId),
                    Invalid, path, "The original predicate frame and parent activation are required.");
                Require(decision.requestControlRevision >= 1 && decision.requestControlRevision < long.MaxValue
                    && decision.acceptedControlRevision == decision.requestControlRevision + 1
                    && decision.acceptedControlRevision <= context.Control.Revision
                    && decision.requestControlRevision > lastAccepted,
                    Invalid, path + ".acceptedControlRevision", "Predicate request and acceptance must use consecutive ordered control revisions.");
                lastAccepted = decision.acceptedControlRevision;
                Require(decision.errorCode != null && decision.errorMessage != null && decision.diagnostic != null,
                    Invalid, path, "Predicate error strings must be explicitly present.");
                Require(context.Nodes.TryGetValue(decision.nodeId ?? "", out var binding)
                    && (binding.Node is FlowIf || binding.Node is FlowBoundedLoop)
                    && Same(binding.Phase, decision.phase), Invalid, path + ".nodeId", "Predicate node and phase must belong to the selected frozen Case.");
                Require((!finallyDecisions || Same(decision.phase, "Finally"))
                    && (context.Control.Phase != FlowControlPhase.Normal || Same(decision.phase, "Normal")),
                    Invalid, path + ".phase", "Accepted predicate history cannot move from Finally back to Normal or precede its phase.");
                finallyDecisions |= Same(decision.phase, "Finally");
                ValidateLoops(context, decision, binding, path);
                Require(evaluations.Add(EvaluationKey(decision)), Invalid, path, "One frame/iteration cannot accept multiple predicate results.");
                if (string.IsNullOrEmpty(binding.ParentNodeId))
                    Require(Same(decision.parentActivationId, context.Control.CaseActivationId), Invalid, path + ".parentActivationId", "A predicate phase root belongs to the original Case activation.");

                bool retained = ValidateRetainedFrame(context, decision, binding, path);
                if (!retained) Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_PREDICATE_HISTORY_UNSUPPORTED");
                string predicate = binding.Node is FlowIf branch ? branch.PredicateJson : ((FlowBoundedLoop)binding.Node).PredicateJson;
                var operands = PredicateOperands(predicate);
                Require(decision.operands != null && decision.operands.Length <= operands.Count,
                    EvidenceInvalid, path + ".operands", "Persisted operands must be a prefix of the frozen predicate evaluation order.");
                for (int operandIndex = 0; operandIndex < decision.operands.Length; operandIndex++)
                    ValidateOperand(context, decision, operands[operandIndex], decision.operands[operandIndex],
                        selectedInputs, selectedInputsHash, path + ".operands[" + operandIndex + "]");

                if (!decision.known)
                {
                    Require(!string.IsNullOrWhiteSpace(decision.errorCode) && !string.IsNullOrWhiteSpace(decision.errorMessage),
                        Invalid, path, "Unknown decisions must retain their original error code and message.");
                    // Do not evaluate, resolve outputs, or consult later record cleanup/outcome here.
                    if (!HasUnknownBoundary(context, decision, path))
                        Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_PREDICATE_UNKNOWN_BOUNDARY_UNSUPPORTED");
                    Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_PREDICATE_UNKNOWN_ORIGIN_UNSUPPORTED");
                    continue;
                }

                Require(decision.errorCode.Length == 0 && decision.errorMessage.Length == 0 && decision.diagnostic.Length == 0,
                    Invalid, path, "A known pure result cannot carry an unknown-predicate error or exception diagnostic.");
                Require(decision.operands.Length == operands.Count, EvidenceInvalid, path + ".operands", "Known results need every operand in evaluator order.");
                var resolver = new ExactResolver(context, decision, path);
                var evaluated = new FlowPredicateEvaluator().Evaluate(context.Plan, decision.nodeId, Scope(context, decision), resolver);
                if (evaluated.Exception != null)
                    throw new FlowCheckpointValidationException(EvidenceInvalid, path,
                        "Pure evaluation of the persisted known evidence failed.", evaluated.Exception);
                Require(evaluated.Ok && evaluated.Value.Value == decision.value,
                    EvidenceInvalid, path, "The persisted known result differs from pure evaluation of its exact evidence.");
                Require(evaluated.Operands.Count == decision.operands.Length, EvidenceInvalid, path + ".operands", "Evaluator evidence count differs from the checkpoint.");
                for (int operandIndex = 0; operandIndex < evaluated.Operands.Count; operandIndex++)
                    CompareEvidence(decision.operands[operandIndex], evaluated.Operands[operandIndex], path + ".operands[" + operandIndex + "]");
                if (resolver.HasOutput)
                    Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_PREDICATE_PRODUCER_HISTORY_UNSUPPORTED");
            }

            // An Unknown abandonment without its original decision cannot be reconstructed from current facts.
            foreach (var abandoned in context.Control.Abandonments.Where(item => item.Reason == FlowControlStopReason.PredicateUnknown))
            {
                var frame = abandoned.Frames.Last();
                if (!decisions.Any(item => item != null && !item.known && Same(item.phase, abandoned.Phase.ToString())
                    && Same(item.nodeId, frame.NodeId) && Same(item.frameActivationId, frame.ActivationId)
                    && Same(item.parentActivationId, frame.ParentActivationId) && Same(item.errorCode, abandoned.Detail)
                    && SameLoops(item.loopAncestry, FrameLoops(context, abandoned.Frames, abandoned.Frames.Count - 1))))
                    Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_PREDICATE_UNKNOWN_BOUNDARY_UNSUPPORTED");
            }
        }

        private static void ValidateLoops(FlowCheckpointBinding context, FlowPredicateDecisionCheckpoint decision,
            FlowCheckpointNodeBinding binding, string path)
        {
            var expected = binding.LoopNodeIds.ToList();
            if (binding.Node is FlowBoundedLoop) expected.Add(binding.Node.NodeId);
            Require(decision.loopAncestry != null && decision.loopAncestry.Length == expected.Count,
                Invalid, path + ".loopAncestry", "Predicate coordinates must retain every enclosing loop, including a predicate loop itself.");
            var activations = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < expected.Count; index++)
            {
                var coordinate = decision.loopAncestry[index];
                Require(coordinate != null && Same(coordinate.nodeId, expected[index])
                    && !string.IsNullOrWhiteSpace(coordinate.activationId) && activations.Add(coordinate.activationId)
                    && context.Nodes.TryGetValue(coordinate.nodeId, out var loopBinding) && loopBinding.Node is FlowBoundedLoop,
                    Invalid, path + ".loopAncestry[" + index + "]", "Loop ancestry must have exact outer-to-inner definitions and distinct activations.");
                var loop = (FlowBoundedLoop)context.Nodes[coordinate.nodeId].Node;
                Require(FlowLoopSemantics.AllowsIteration(loop, coordinate.iteration, binding.Node.NodeId, true),
                    Invalid, path + ".loopAncestry[" + index + "].iteration", "Predicate loop iteration exceeds its frozen bound.");
            }
            if (binding.Node is FlowBoundedLoop)
                Require(Same(decision.loopAncestry.Last().activationId, decision.frameActivationId),
                    Invalid, path + ".frameActivationId", "The predicate loop must use its own original frame activation.");
        }

        private static bool ValidateRetainedFrame(FlowCheckpointBinding context, FlowPredicateDecisionCheckpoint decision,
            FlowCheckpointNodeBinding binding, string path)
        {
            bool witnessed = CheckFrames(context, decision, context.Control.Frames, context.Control.Phase.ToString(), binding, true, path);
            foreach (var abandoned in context.Control.Abandonments)
            {
                int last = abandoned.Frames.Count - 1;
                if (abandoned.Reason == FlowControlStopReason.PredicateUnknown
                    && MatchesCoordinates(context, decision, abandoned.Frames, last, abandoned.Phase.ToString()))
                    Require(!decision.known, Invalid, path, "A known decision contradicts the same original PredicateUnknown abandonment.");
                witnessed |= CheckFrames(context, decision, abandoned.Frames, abandoned.Phase.ToString(), binding, false, path);
            }
            return witnessed;
        }

        private static bool CheckFrames(FlowCheckpointBinding context, FlowPredicateDecisionCheckpoint decision,
            IReadOnlyList<FlowControlFrame> frames, string phase, FlowCheckpointNodeBinding binding, bool live, string path)
        {
            for (int index = 0; index < frames.Count; index++)
            {
                var frame = frames[index];
                if (!Same(frame.ActivationId, decision.frameActivationId)) continue;
                Require(Same(frame.NodeId, decision.nodeId) && Same(phase, decision.phase)
                    && Same(frame.ParentActivationId, decision.parentActivationId), Invalid, path, "Retained predicate frame identity disagrees with its original coordinates.");
                // A loop activation survives iterations. Check every coordinate, including the
                // predicate loop itself, before treating a retained stage as contradictory.
                if (!SameLoops(decision.loopAncestry, FrameLoops(context, frames, index))) return false;
                // A distinct request ID does not make an accepted decision compatible with a
                // currently unaccepted request at the same frame/node/phase/full iteration.
                Require(!live || frame.Stage != FlowControlStage.PredicatePending, Invalid, path,
                    "An accepted decision cannot share the currently pending predicate coordinates.");
                if (!decision.known)
                {
                    Require(frame.Stage == FlowControlStage.PredicatePending && frame.SelectedBranch == -1,
                        Invalid, path, "An unknown decision cannot retain a selected branch or an advanced predicate frame.");
                    return true;
                }
                if (binding.Node is FlowIf)
                {
                    Require(frame.Stage == FlowControlStage.IfBranch || frame.Stage == FlowControlStage.Done,
                        Invalid, path, "A known If decision must retain its accepted branch stage at the same coordinates.");
                    Require(frame.SelectedBranch == (decision.value ? 1 : 0), Invalid, path + ".value",
                        "The known decision disagrees with the retained branch choice.");
                }
                else
                {
                    bool limitProbe = !live && binding.Node is FlowBoundedLoop finalLoop && finalLoop.FinalProbeOnLimit
                        && frame.Iteration == finalLoop.MaxIterations && frame.Stage == FlowControlStage.PredicatePending && decision.value
                        && context.Control.Abandonments.Any(item => item.Reason == FlowControlStopReason.LimitExceeded
                            && item.Frames.Contains(frame) && Same(item.Detail, finalLoop.NodeId));
                    Require(frame.Stage == FlowControlStage.LoopBody || frame.Stage == FlowControlStage.LoopNext
                        || frame.Stage == FlowControlStage.Done || limitProbe, Invalid, path,
                        "A known loop decision must retain its accepted body or completed stage at the same coordinates.");
                    if (frame.Stage == FlowControlStage.LoopBody || frame.Stage == FlowControlStage.LoopNext)
                        Require(decision.value, Invalid, path + ".value", "Only a known true loop predicate may enter its body.");
                    if (frame.Stage == FlowControlStage.Done)
                        Require(!decision.value, Invalid, path + ".value", "A retained completed loop predicate must have been false.");
                }
                return true;
            }
            return false;
        }

        private static bool MatchesCoordinates(FlowCheckpointBinding context, FlowPredicateDecisionCheckpoint decision,
            IReadOnlyList<FlowControlFrame> frames, int index, string phase)
            => index >= 0 && Same(frames[index].ActivationId, decision.frameActivationId)
                && Same(frames[index].NodeId, decision.nodeId) && Same(frames[index].ParentActivationId, decision.parentActivationId)
                && Same(phase, decision.phase) && SameLoops(decision.loopAncestry, FrameLoops(context, frames, index));

        private static bool HasUnknownBoundary(FlowCheckpointBinding context, FlowPredicateDecisionCheckpoint decision, string path)
        {
            foreach (var abandoned in context.Control.Abandonments)
            {
                int last = abandoned.Frames.Count - 1;
                if (abandoned.Reason != FlowControlStopReason.PredicateUnknown
                    || !MatchesCoordinates(context, decision, abandoned.Frames, last, abandoned.Phase.ToString())) continue;
                Require(abandoned.Frames[last].Stage == FlowControlStage.PredicatePending && Same(abandoned.Detail, decision.errorCode),
                    Invalid, path, "Unknown decision does not match its original PredicateUnknown abandonment boundary.");
                return true;
            }
            return false;
        }

        private static List<XElement> PredicateOperands(string predicate)
        {
            var result = new List<XElement>();
            var pending = new Stack<XElement>();
            pending.Push(FlowJsonCodec.ParseJson(predicate));
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                string op = Property(current, "op").Value;
                if (op == "and" || op == "or")
                {
                    var args = Property(current, "args").Elements().ToArray();
                    for (int index = args.Length - 1; index >= 0; index--) pending.Push(args[index]);
                }
                else if (op == "not") pending.Push(Property(current, "arg"));
                else { result.Add(Property(current, "left")); result.Add(Property(current, "right")); }
            }
            return result;
        }

        private static void ValidateOperand(FlowCheckpointBinding context, FlowPredicateDecisionCheckpoint decision,
            XElement operand, FlowPredicateOperandCheckpoint evidence, XElement selectedInputs, string selectedInputsHash, string path)
        {
            Require(evidence != null && evidence.kind != null && evidence.reference != null && evidence.jsonPointer != null
                && evidence.occurrenceId != null && evidence.valueJson != null && evidence.sourceSha256 != null && evidence.scope != null,
                EvidenceInvalid, path, "Every persisted operand field and its scope must be present.");
            try
            {
                FlowPlanCompiler.CheckSnapshotInput(evidence.valueJson, 4 * 1024 * 1024);
                Require(Same(FlowCanonicalJson.Canonicalize(evidence.valueJson), evidence.valueJson) && IsHash(evidence.sourceSha256),
                    EvidenceInvalid, path, "Operand values must be canonical JSON with a lowercase source SHA256.");
            }
            catch (Exception failure) when (failure is FormatException || failure is ArgumentException || failure is OverflowException)
            { throw new FlowCheckpointValidationException(EvidenceInvalid, path, "Operand JSON is invalid or exceeds its resource bound.", failure); }
            var literal = Property(operand, "literal");
            var input = Property(operand, "input");
            if (literal != null)
            {
                string value = FlowCanonicalJson.Write(literal);
                Require(Same(evidence.kind, "literal") && evidence.reference.Length == 0 && evidence.jsonPointer.Length == 0
                    && evidence.occurrenceId.Length == 0 && SameScope(evidence.scope, Scope(context, decision))
                    && Same(evidence.valueJson, value) && Same(evidence.sourceSha256, FlowCanonicalJson.Hash(value)),
                    EvidenceInvalid, path, "Literal evidence differs from the frozen operand or its invocation scope.");
            }
            else if (input != null)
            {
                string name = Property(input, "name").Value;
                var value = Property(selectedInputs, name);
                Require(value != null && Same(evidence.kind, "input") && Same(evidence.reference, name)
                    && evidence.jsonPointer.Length == 0 && evidence.occurrenceId.Length == 0
                    && SameScope(evidence.scope, CaseScope(context))
                    && Same(evidence.valueJson, FlowCanonicalJson.Write(value))
                    && Same(evidence.sourceSha256, selectedInputsHash),
                    EvidenceInvalid, path, "Input evidence differs from the exact frozen selected input and Case scope.");
            }
            else
            {
                var output = Property(operand, "output");
                string producer = Property(output, "nodeId").Value;
                bool caseScope = Same(Property(output, "scope").Value, "currentCase");
                Require(Same(evidence.kind, "output") && Same(evidence.reference, producer)
                    && Same(evidence.jsonPointer, Property(output, "path").Value) && !string.IsNullOrWhiteSpace(evidence.occurrenceId)
                    && SameScope(evidence.scope, caseScope ? CaseScope(context) : Scope(context, decision)),
                    EvidenceInvalid, path, "Output evidence differs from the frozen producer, pointer or exact invocation scope.");
                // Unknown deliberately does not read the output record, even when it is now available.
                if (!decision.known && context.Occurrences.TryGetValue(evidence.occurrenceId, out var occurrence))
                    ValidateProducerCoordinates(context, decision, evidence, occurrence, path);
            }
        }

        private sealed class ExactResolver : IFlowPredicateOutputResolver
        {
            private readonly Dictionary<string, FlowPredicateOutputOccurrence> _outputs = new(StringComparer.Ordinal);
            internal bool HasOutput => _outputs.Count > 0;
            internal ExactResolver(FlowCheckpointBinding context, FlowPredicateDecisionCheckpoint decision, string path)
            {
                foreach (var evidence in decision.operands.Where(item => Same(item.kind, "output")))
                {
                    Require(context.Occurrences.TryGetValue(evidence.occurrenceId, out var occurrence), EvidenceInvalid, path, "Known output evidence has no exact persisted producer occurrence.");
                    ValidateProducerCoordinates(context, decision, evidence, occurrence, path);
                    Require(occurrence.recordIndex >= 0 && occurrence.recordIndex < context.Envelope.activeChild.header.steps.Count,
                        EvidenceInvalid, path, "Producer record index is outside the sole header record list.");
                    var record = context.Envelope.activeChild.header.steps[occurrence.recordIndex];
                    var action = (FlowAction)context.Nodes[occurrence.nodeId].Node;
                    Require(record != null && Same(record.instanceId, occurrence.occurrenceId) && Same(record.typeIdentity, action.TypeIdentity)
                        && Same(occurrence.implementationRevision, action.ImplementationRevision)
                        && Same(record.stage, "Completed") && record.outputsCommitted && Same(record.cleanupState, "Verified")
                        && (record.outcome == FlowStepStatus.Succeeded || record.outcome == FlowStepStatus.SucceededWithWarnings)
                        && Same(record.outputsSha256, evidence.sourceSha256), EvidenceInvalid, path, "Known output evidence is not the exact successful committed verified producer record.");
                    var scope = ToScope(evidence.scope);
                    var output = new FlowPredicateOutputOccurrence(context.Plan.PlanHash, scope, occurrence.nodeId,
                        action.TypeIdentity, action.ImplementationRevision, occurrence.occurrenceId,
                        record.outcome == FlowStepStatus.Succeeded ? FlowPredicateProducerOutcome.Succeeded : FlowPredicateProducerOutcome.SucceededWithWarnings,
                        record.outputsCommitted, Same(record.cleanupState, "Verified"), record.outputsJson, record.outputsSha256);
                    if (_outputs.TryGetValue(evidence.reference, out var prior))
                        Require(Same(prior.OccurrenceId, output.OccurrenceId) && Same(prior.OutputsSha256, output.OutputsSha256)
                            && SameScope(evidence.scope, prior.Scope), EvidenceInvalid, path, "One producer lookup cannot select conflicting occurrences or source snapshots.");
                    else _outputs.Add(evidence.reference, output);
                }
            }
            public FlowPredicateOutputLookup Resolve(FlowPredicateOutputQuery query)
            {
                if (query == null || !_outputs.TryGetValue(query.ProducerNodeId, out var output)
                    || !Same(query.PlanHash, output.PlanHash) || !Same(query.TypeIdentity, output.TypeIdentity)
                    || !Same(query.ImplementationRevision, output.ImplementationRevision) || !SameScope(output.Scope, query.Scope))
                    return new FlowPredicateOutputLookup(FlowPredicateOutputStatus.Missing);
                return new FlowPredicateOutputLookup(FlowPredicateOutputStatus.Available, output);
            }
        }

        private static void ValidateProducerCoordinates(FlowCheckpointBinding context, FlowPredicateDecisionCheckpoint decision,
            FlowPredicateOperandCheckpoint evidence, FlowOccurrenceCheckpoint occurrence, string path)
        {
            Require(Same(occurrence.nodeId, evidence.reference) && Same(occurrence.phase, decision.phase)
                && context.Nodes.TryGetValue(occurrence.nodeId, out var binding) && binding.Node is FlowAction,
                EvidenceInvalid, path, "The referenced producer belongs to another node or phase.");
            bool caseScoped = evidence.scope.loopDefinitionId.Length == 0;
            Require(occurrence.loopAncestry != null
                && (caseScoped ? occurrence.loopAncestry.Length == 0 : SameLoops(occurrence.loopAncestry, decision.loopAncestry)),
                EvidenceInvalid, path, "Producer evidence must match the complete original loop ancestry, not just its nearest loop.");
        }

        private static void CompareEvidence(FlowPredicateOperandCheckpoint stored, FlowPredicateOperandEvidence actual, string path)
            => Require(Same(stored.kind, actual.Kind) && Same(stored.reference, actual.Reference)
                && Same(stored.jsonPointer, actual.JsonPointer) && Same(stored.occurrenceId, actual.OccurrenceId)
                && Same(stored.valueJson, actual.ValueJson) && Same(stored.sourceSha256, actual.SourceSha256)
                && SameScope(stored.scope, actual.Scope), EvidenceInvalid, path, "Persisted evidence differs from the actual evaluator's exact ordered evidence.");

        private static FlowPredicateScope Scope(FlowCheckpointBinding context, FlowPredicateDecisionCheckpoint decision)
        {
            var loop = decision.loopAncestry.LastOrDefault();
            return new FlowPredicateScope(context.Control.RunId, context.Selection.SelectionId, context.Case.CaseId,
                context.Control.CaseActivationId, loop?.nodeId ?? "", loop?.activationId ?? "", loop?.iteration ?? -1);
        }
        private static FlowPredicateScope CaseScope(FlowCheckpointBinding context)
            => new(context.Control.RunId, context.Selection.SelectionId, context.Case.CaseId, context.Control.CaseActivationId);
        private static FlowPredicateScope ToScope(FlowPredicateScopeCheckpoint scope)
            => new(scope.runId, scope.selectionId, scope.caseId, scope.caseActivationId, scope.loopDefinitionId, scope.loopActivationId, scope.iteration);
        private static bool SameScope(FlowPredicateScopeCheckpoint stored, FlowPredicateScope actual)
            => stored != null && actual != null && Same(stored.runId, actual.RunId) && Same(stored.selectionId, actual.SelectionId)
                && Same(stored.caseId, actual.CaseId) && Same(stored.caseActivationId, actual.CaseActivationId)
                && Same(stored.loopDefinitionId, actual.LoopDefinitionId) && Same(stored.loopActivationId, actual.LoopActivationId)
                && stored.iteration == actual.Iteration;
        private static bool SameScope(FlowPredicateScope stored, FlowPredicateScope actual)
            => stored != null && actual != null && Same(stored.RunId, actual.RunId) && Same(stored.SelectionId, actual.SelectionId)
                && Same(stored.CaseId, actual.CaseId) && Same(stored.CaseActivationId, actual.CaseActivationId)
                && Same(stored.LoopDefinitionId, actual.LoopDefinitionId) && Same(stored.LoopActivationId, actual.LoopActivationId)
                && stored.Iteration == actual.Iteration;
        private static FlowLoopCoordinateCheckpoint[] FrameLoops(FlowCheckpointBinding context, IReadOnlyList<FlowControlFrame> frames, int last)
            => frames.Take(last + 1).Where(frame => context.Nodes[frame.NodeId].Node is FlowBoundedLoop)
                .Select(frame => new FlowLoopCoordinateCheckpoint { nodeId = frame.NodeId, activationId = frame.ActivationId, iteration = frame.Iteration }).ToArray();
        private static bool SameLoops(FlowLoopCoordinateCheckpoint[] left, FlowLoopCoordinateCheckpoint[] right)
            => left != null && right != null && left.Length == right.Length && left.Zip(right, (a, b) => a != null && b != null
                && Same(a.nodeId, b.nodeId) && Same(a.activationId, b.activationId) && a.iteration == b.iteration).All(item => item);
        private static string EvaluationKey(FlowPredicateDecisionCheckpoint decision)
        {
            var value = new StringBuilder();
            foreach (string field in new[] { decision.frameActivationId, decision.nodeId, decision.phase }) value.Append(field.Length).Append(':').Append(field);
            foreach (var loop in decision.loopAncestry) value.Append(loop.nodeId.Length).Append(':').Append(loop.nodeId)
                .Append(loop.activationId.Length).Append(':').Append(loop.activationId).Append(':').Append(loop.iteration).Append(';');
            return value.ToString();
        }
        private static XElement Property(XElement node, string name) => FlowJsonSchema.Property(node, name);
        private static bool IsHash(string value) => value != null && value.Length == 64
            && value.All(character => character >= '0' && character <= '9' || character >= 'a' && character <= 'f');
        private static void Unsupported(IList<string> reasons, string code) { if (!reasons.Contains(code)) reasons.Add(code); }
        private static bool Same(string left, string right) => FlowCheckpointChecks.Same(left, right);
        private static void Require(bool condition, string code, string path, string message) => FlowCheckpointChecks.Require(condition, code, path, message);
    }
}
