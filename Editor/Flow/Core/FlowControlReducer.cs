using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Pure control reduction for one frozen selection/case activation. This is not a runner.
    /// Each transition consumes at most one owner-supplied identity token. Core must share the fixed
    /// MaxTransitionsPerTick budget across all Reduce calls in one Tick, persist before dispatch,
    /// and never treat repeated Waiting requests as permission to Execute again.</summary>
    internal sealed class FlowControlReducer
    {
        private readonly FlowPlan _plan;
        private readonly Dictionary<string, FlowNode> _nodes = new(StringComparer.Ordinal);
        public FlowControlReducer(FlowPlan plan)
        {
            _plan = plan ?? throw new ArgumentNullException(nameof(plan));
            foreach (var item in plan.Cases) { Index(item.Normal, 0); Index(item.Finally, 0); }
        }
        private void Index(FlowNode node, int depth)
        {
            if (node == null || string.IsNullOrWhiteSpace(node.NodeId) || depth > 64 || _nodes.Count >= 10000 || _nodes.ContainsKey(node.NodeId))
                throw new ArgumentException("The reducer requires a validated frozen AST.", nameof(node));
            _nodes.Add(node.NodeId, node);
            if (node is FlowSequence sequence) foreach (var child in sequence.Children) Index(child, depth + 1);
            else if (node is FlowIf condition) { Index(condition.Then, depth + 1); if (condition.Else != null) Index(condition.Else, depth + 1); }
            else if (node is FlowBoundedLoop loop) { if (loop.Probe != null) Index(loop.Probe, depth + 1); Index(loop.Body, depth + 1); }
            else if (!(node is FlowAction)) throw new ArgumentException("Unknown control node kind.", nameof(node));
        }

        public FlowControlReduction Reduce(FlowControlState state, FlowControlFacts facts,
            int transitionQuota = FlowPlanCompiler.MaxTransitionsPerTick)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (facts == null) throw new ArgumentNullException(nameof(facts));
            try { return new Reduction(this, state, facts, transitionQuota).Run(); }
            catch (InvalidInput ex) { return new FlowControlReduction(state, FlowControlEffectKind.Blocked, 0, errorCode: ex.Code, errorMessage: ex.Message); }
        }

        private sealed class InvalidInput : Exception
        {
            public string Code { get; }
            public InvalidInput(string code, string message) : base(message) { Code = code; }
        }
        private static void Require(bool value, string code, string message) { if (!value) throw new InvalidInput(code, message); }
        private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.Ordinal);
        private static bool SameScope(FlowPredicateScope a, FlowPredicateScope b) => a != null && b != null
            && Same(a.RunId, b.RunId) && Same(a.SelectionId, b.SelectionId) && Same(a.CaseId, b.CaseId)
            && Same(a.CaseActivationId, b.CaseActivationId) && Same(a.LoopDefinitionId, b.LoopDefinitionId)
            && Same(a.LoopActivationId, b.LoopActivationId) && a.Iteration == b.Iteration;

        private sealed class Reduction
        {
            private readonly FlowControlReducer _owner;
            private readonly FlowControlState _source;
            private readonly FlowControlFacts _facts;
            private readonly int _quota;
            private readonly FlowCase _case;
            private readonly bool _skipFinally;
            private readonly List<FlowControlFrame> _frames;
            private readonly List<FlowControlAbandonment> _abandonments;
            private readonly List<FlowControlLoopTiming> _timings;
            private readonly Dictionary<long, string> _tokens = new();
            private readonly HashSet<string> _usedIds = new(StringComparer.Ordinal);
            private FlowControlPhase _phase;
            private bool _started;
            private long _ordinal;
            private string _pendingAction, _pendingPredicate;
            private int _transitions;
            private bool _safetyMerged;
            private FlowControlPredicateEvidence _accepted;
            private FlowControlFrame Top => _frames[_frames.Count - 1];
            private FlowNode Node => _owner._nodes[Top.NodeId];

            public Reduction(FlowControlReducer owner, FlowControlState source, FlowControlFacts facts, int quota)
            {
                _owner = owner; _source = source; _facts = facts; _quota = quota;
                Require(quota >= 0 && quota <= FlowPlanCompiler.MaxTransitionsPerTick, "FLOW_CONTROL_QUOTA", "The tick quota must be within the compiler's fixed bound.");
                Require(source.Revision >= 0 && source.Revision < long.MaxValue && source.NextOrdinal >= 0
                    && source.NextOrdinal <= long.MaxValue - FlowPlanCompiler.MaxTransitionsPerTick, "FLOW_CONTROL_REVISION", "Invalid revision or identity ordinal.");
                Require(source.Revision == facts.ExpectedRevision, "FLOW_CONTROL_STALE_FACTS", "Facts do not belong to this state revision.");
                Require(Same(source.PlanHash, owner._plan.PlanHash) && !string.IsNullOrWhiteSpace(source.RunId)
                    && !string.IsNullOrWhiteSpace(source.CaseActivationId) && !Same(source.RunId, source.CaseActivationId),
                    "FLOW_CONTROL_IDENTITY", "The original distinct plan/run/case identities are required.");
                var selection = owner._plan.Suite.Selection.SingleOrDefault(s => Same(s.SelectionId, source.SelectionId));
                Require(selection != null && Same(selection.CaseId, source.CaseId), "FLOW_CONTROL_SELECTION", "Selection/case identity does not match the plan.");
                _skipFinally = owner._plan.Suite.SkipsFinally(source.SelectionId);
                _case = owner._plan.Cases.SingleOrDefault(c => Same(c.CaseId, source.CaseId));
                Require(_case != null, "FLOW_CONTROL_CASE", "The case is missing from the frozen plan.");
                _frames = source.Frames.ToList(); _abandonments = source.Abandonments.ToList(); _timings = source.LoopTimings.ToList();
                _phase = source.Phase; _started = source.PhaseStarted; _ordinal = source.NextOrdinal;
                _pendingAction = source.PendingOccurrenceId; _pendingPredicate = source.PendingPredicateId;
                _usedIds.Add(source.CaseActivationId); _usedIds.Add(source.RunId);
                ValidateState();
                // Core's already-committed first hard failure is an absorbing safety fact, not schedulable
                // structure work. Unrelated queued tokens/results cannot defer it. Core verifies that its
                // source occurrence belongs to this exact child/header before supplying this trusted fact.
                if (!string.IsNullOrEmpty(facts.HardFinallyFailureOccurrenceId)) return;
                Require(facts.Identities.Count <= FlowPlanCompiler.MaxTransitionsPerTick, "FLOW_CONTROL_TOKENS", "Too many identity tokens.");
                var suppliedIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var token in facts.Identities)
                {
                    Require(token != null && token.Ordinal >= source.NextOrdinal && token.Ordinal < source.NextOrdinal + FlowPlanCompiler.MaxTransitionsPerTick
                        && !string.IsNullOrWhiteSpace(token.Id) && !_tokens.ContainsKey(token.Ordinal) && suppliedIds.Add(token.Id)
                        && !_usedIds.Contains(token.Id), "FLOW_CONTROL_TOKENS", "Identity tokens must have unique ordinals and identities.");
                    _tokens.Add(token.Ordinal, token.Id);
                }
                Require(!(facts.Completion != null && facts.Predicate != null), "FLOW_CONTROL_FACTS", "Only one pending result may be supplied.");
                if (facts.Completion != null)
                    Require(!string.IsNullOrEmpty(_pendingAction) && Same(_pendingAction, facts.Completion.OccurrenceId), "FLOW_CONTROL_OCCURRENCE", "Completion does not match the pending occurrence.");
                if (facts.Predicate != null)
                    Require(!string.IsNullOrEmpty(_pendingPredicate) && Same(_pendingPredicate, facts.Predicate.RequestId)
                        && Same(Top.NodeId, facts.Predicate.NodeId) && SameScope(Scope(), facts.Predicate.Scope) && facts.Predicate.Result != null,
                        "FLOW_CONTROL_PREDICATE_IDENTITY", "Predicate evidence does not match the exact pending request/scope.");
            }

            // This validation always runs before quota, pause, pending-work and terminal branches.
            // Storage separately proves header/record/receipt/deadline cross-binding; there is no record copy here.
            private void ValidateState()
            {
                Require(Enum.IsDefined(typeof(FlowControlPhase), _phase), "FLOW_CONTROL_PHASE", "Unknown control phase.");
                Require(_started || _frames.Count == 0, "FLOW_CONTROL_FRAMES", "Unstarted control cannot retain frames.");
                Require(_phase == FlowControlPhase.Normal || _phase == FlowControlPhase.Finally || _frames.Count == 0,
                    "FLOW_CONTROL_FRAMES", "Finished control cannot retain live frames.");
                Require(string.IsNullOrEmpty(_pendingAction) || string.IsNullOrEmpty(_pendingPredicate), "FLOW_CONTROL_PENDING", "Action and predicate cannot both be pending.");
                Require(_abandonments.Count <= 2, "FLOW_CONTROL_ABANDONMENTS", "A Case can abandon at most Normal and Finally once each.");
                int historicalFrames = 0;
                for (int i = 0; i < _abandonments.Count; i++)
                {
                    var abandoned = _abandonments[i];
                    Require(abandoned != null && (abandoned.Phase == FlowControlPhase.Normal || abandoned.Phase == FlowControlPhase.Finally)
                        && Enum.IsDefined(typeof(FlowControlStopReason), abandoned.Reason) && abandoned.Reason != FlowControlStopReason.None
                        && !string.IsNullOrWhiteSpace(abandoned.Detail), "FLOW_CONTROL_ABANDONMENT", "An abandonment has an invalid phase, reason or source detail.");
                    Require(i == 0 || _abandonments[i - 1].Phase == FlowControlPhase.Normal && abandoned.Phase == FlowControlPhase.Finally,
                        "FLOW_CONTROL_ABANDONMENTS", "Abandonments must occur once in Normal then Finally order.");
                    Require(abandoned.Phase != FlowControlPhase.Normal || i == 0, "FLOW_CONTROL_ABANDONMENTS", "Normal abandonment cannot follow another boundary.");
                    ValidateFrames(abandoned.Frames, abandoned.Phase);
                    historicalFrames = checked(historicalFrames + abandoned.Frames.Count);
                    ValidateAbandonmentBoundary(abandoned);
                }
                Require(_phase != FlowControlPhase.Normal || _abandonments.Count == 0, "FLOW_CONTROL_ABANDONMENTS", "Normal cannot follow a committed abandonment.");
                if (_phase == FlowControlPhase.Finally || _phase == FlowControlPhase.Completed)
                    Require(_abandonments.All(a => a.Phase == FlowControlPhase.Normal), "FLOW_CONTROL_ABANDONMENTS", "Finally abandonment cannot resume business control.");
                if (_phase == FlowControlPhase.Completed)
                    Require(_started && _ordinal >= ((_abandonments.Count == 0 ? 1 : historicalFrames) + (_skipFinally ? 0 : 1)),
                        "FLOW_CONTROL_COMPLETED_STATE", "Completed control must account for the executed phase roots.");
                if (_phase == FlowControlPhase.Abandoned)
                    Require(!_started && _ordinal > 0 && _abandonments.Count > 0 && _abandonments[_abandonments.Count - 1].Phase == FlowControlPhase.Finally,
                        "FLOW_CONTROL_ABANDONED_STATE", "Abandoned control requires its committed Finally boundary.");
                ValidateFrames(_frames, _phase);
                var timingIds = new HashSet<string>(StringComparer.Ordinal);
                var timingById = new Dictionary<string, FlowControlLoopTiming>(StringComparer.Ordinal);
                Require(_timings.Count <= _ordinal, "FLOW_CONTROL_LOOP_TIMING", "Loop receipts cannot exceed original issued identities.");
                foreach (var timing in _timings)
                {
                    Require(timing != null && !string.IsNullOrWhiteSpace(timing.ActivationId) && timingIds.Add(timing.ActivationId)
                        && !Same(timing.ActivationId, _source.RunId) && !Same(timing.ActivationId, _source.CaseActivationId)
                        && _owner._nodes.TryGetValue(timing.NodeId ?? "", out var definition) && definition is FlowBoundedLoop,
                        "FLOW_CONTROL_LOOP_TIMING", "Loop timing receipts require unique original timed activations.");
                    var timed = (FlowBoundedLoop)_owner._nodes[timing.NodeId];
                    Require(timed.TimeoutMs.HasValue && timing.StartedAtUtcMs > 0 && timing.StartedAtUtcMs <= long.MaxValue - timed.TimeoutMs.Value
                        && timing.DeadlineUtcMs > timing.StartedAtUtcMs && timing.DeadlineUtcMs <= timing.StartedAtUtcMs + timed.TimeoutMs.Value
                        && timing.ParentLoopActivationId != null,
                        "FLOW_CONTROL_LOOP_TIMING", "A loop timing receipt must preserve the original finite budget.");
                    if (timing.ParentLoopActivationId.Length > 0)
                        Require(timingById.TryGetValue(timing.ParentLoopActivationId, out var parent)
                            && timing.StartedAtUtcMs >= parent.StartedAtUtcMs && timing.DeadlineUtcMs <= parent.DeadlineUtcMs,
                            "FLOW_CONTROL_LOOP_TIMING", "A nested timing receipt must follow and remain within its accepted parent.");
                    timingById.Add(timing.ActivationId, timing);
                }
                foreach (var frame in _frames.Concat(_abandonments.SelectMany(item => item.Frames)).Where(item => item.LoopDeadlineUtcMs > 0))
                    Require(timingById.TryGetValue(frame.ActivationId, out var timing) && Same(timing.NodeId, frame.NodeId)
                        && timing.StartedAtUtcMs == frame.LoopStartedAtUtcMs && timing.DeadlineUtcMs == frame.LoopDeadlineUtcMs,
                        "FLOW_CONTROL_LOOP_TIMING", "Active and abandoned timed frames must match their immutable original receipt.");
                foreach (var timing in _timings)
                {
                    Require(!_usedIds.Contains(timing.ActivationId) || _frames.Concat(_abandonments.SelectMany(item => item.Frames))
                        .Any(frame => Same(frame.ActivationId, timing.ActivationId) && Same(frame.NodeId, timing.NodeId)),
                        "FLOW_CONTROL_LOOP_TIMING", "A loop receipt cannot alias another retained frame or owner identity.");
                    _usedIds.Add(timing.ActivationId);
                }
                Require(_ordinal >= historicalFrames + _frames.Count + (string.IsNullOrEmpty(_pendingPredicate) ? 0 : 1),
                    "FLOW_CONTROL_ORDINAL", "The consumed identity ordinal cannot be behind retained activations/requests.");
                if (!string.IsNullOrEmpty(_pendingAction)) Require(_frames.Count > 0 && Node is FlowAction
                    && Top.Stage == FlowControlStage.WaitingAction && Same(Top.ActivationId, _pendingAction), "FLOW_CONTROL_PENDING", "Pending action has no matching frame.");
                else if (_frames.Count > 0) Require(Top.Stage != FlowControlStage.WaitingAction, "FLOW_CONTROL_PENDING", "The action's durable pending identity is missing.");
                if (!string.IsNullOrEmpty(_pendingPredicate))
                    Require(_frames.Count > 0 && Top.Stage == FlowControlStage.PredicatePending && _usedIds.Add(_pendingPredicate), "FLOW_CONTROL_PENDING", "Pending predicate has no unique matching frame.");
                else if (_frames.Count > 0) Require(Top.Stage != FlowControlStage.PredicatePending, "FLOW_CONTROL_PENDING", "The predicate's durable request identity is missing.");
            }
            private void ValidateFrames(IReadOnlyList<FlowControlFrame> frames, FlowControlPhase phase)
            {
                Require(frames.Count <= 65, "FLOW_CONTROL_FRAMES", "Invalid frame depth.");
                for (int i = 0; i < frames.Count; i++)
                {
                    var frame = frames[i];
                    Require(frame != null && !string.IsNullOrEmpty(frame.NodeId) && _owner._nodes.ContainsKey(frame.NodeId) && !string.IsNullOrWhiteSpace(frame.ActivationId)
                        && _usedIds.Add(frame.ActivationId), "FLOW_CONTROL_FRAME", "A frame has an unknown node or repeated activation identity.");
                    Require(Same(frame.ParentActivationId, i == 0 ? _source.CaseActivationId : frames[i - 1].ActivationId),
                        "FLOW_CONTROL_PARENT", "Frame ancestry is not contiguous.");
                    var node = _owner._nodes[frame.NodeId];
                    bool stage = node is FlowAction ? frame.Stage == FlowControlStage.Enter || frame.Stage == FlowControlStage.WaitingAction
                        : node is FlowSequence ? frame.Stage == FlowControlStage.Enter || frame.Stage == FlowControlStage.PreparePending || frame.Stage == FlowControlStage.SequenceNext
                        : node is FlowIf ? frame.Stage == FlowControlStage.Enter || frame.Stage == FlowControlStage.PredicatePending || frame.Stage == FlowControlStage.IfBranch || frame.Stage == FlowControlStage.Done
                        : frame.Stage == FlowControlStage.Enter || frame.Stage == FlowControlStage.LoopProbe || frame.Stage == FlowControlStage.LoopPredicate
                            || frame.Stage == FlowControlStage.PredicatePending || frame.Stage == FlowControlStage.LoopBody || frame.Stage == FlowControlStage.LoopNext || frame.Stage == FlowControlStage.Done;
                    Require(stage && frame.SelectedBranch >= -1 && (node is FlowSequence prepareSequence && prepareSequence.PrepareTimeoutMs > 0
                        ? frame.SelectedBranch <= prepareSequence.Children.Count : frame.SelectedBranch <= 1), "FLOW_CONTROL_FRAME_STAGE", "The stage is invalid for this node.");
                    Require(node is FlowIf || node is FlowSequence prepared && prepared.PrepareTimeoutMs > 0 || frame.SelectedBranch == -1, "FLOW_CONTROL_BRANCH", "Only If frames carry branch choices.");
                    Require(node is FlowSequence || frame.NextChild == 0, "FLOW_CONTROL_CHILD", "Only Sequence frames carry child cursors.");
                    Require(node is FlowBoundedLoop || frame.Iteration == 0, "FLOW_CONTROL_ITERATION", "Only loop frames carry iterations.");
                    if (node is FlowIf condition)
                    {
                        Require((frame.Stage == FlowControlStage.Enter || frame.Stage == FlowControlStage.PredicatePending)
                            ? frame.SelectedBranch == -1 : frame.SelectedBranch >= 0, "FLOW_CONTROL_BRANCH", "The branch choice does not match the If stage.");
                        Require(frame.Stage != FlowControlStage.IfBranch || frame.SelectedBranch == 1 || condition.Else != null,
                            "FLOW_CONTROL_BRANCH", "A missing Else cannot have a branch pending to push.");
                    }
                    if (node is FlowSequence seq) Require(frame.NextChild >= 0 && frame.NextChild <= seq.Children.Count
                        && (frame.Stage != FlowControlStage.Enter || frame.NextChild == 0), "FLOW_CONTROL_CHILD", "The child cursor is invalid for its stage.");
                    if (node is FlowSequence preparedSequence && preparedSequence.PrepareTimeoutMs > 0)
                        Require(frame.Stage == FlowControlStage.Enter ? frame.SelectedBranch == -1 && frame.PrepareDeadlineUtcMs == 0
                            : frame.PrepareDeadlineUtcMs > 0 && (frame.Stage == FlowControlStage.PreparePending ? frame.SelectedBranch == -1 : frame.SelectedBranch >= 0),
                            "FLOW_PREPARE_FRAME", "Prepare must keep its original deadline and one selected entry.");
                    else Require(frame.PrepareDeadlineUtcMs == 0, "FLOW_PREPARE_FRAME", "Only preparation sequences carry matching deadlines.");
                    if (node is FlowBoundedLoop loop)
                    {
                        Require(frame.Iteration >= 0 && (frame.Iteration < loop.MaxIterations
                            || loop.FinalProbeOnLimit && frame.Iteration == loop.MaxIterations
                                && frame.Stage != FlowControlStage.Enter && frame.Stage != FlowControlStage.LoopBody && frame.Stage != FlowControlStage.LoopNext)
                            && (frame.Stage != FlowControlStage.Enter || frame.Iteration == 0), "FLOW_CONTROL_ITERATION", "The iteration is invalid for its stage.");
                        if (loop.TimeoutMs.HasValue)
                            Require(frame.LoopStartedAtUtcMs > 0 && frame.LoopDeadlineUtcMs > frame.LoopStartedAtUtcMs
                                && frame.LoopStartedAtUtcMs <= long.MaxValue - loop.TimeoutMs.Value
                                && frame.LoopDeadlineUtcMs <= frame.LoopStartedAtUtcMs + loop.TimeoutMs.Value
                                && (i == 0 || frame.LoopDeadlineUtcMs <= FlowLoopSemantics.ActiveDeadline(frames.Take(i))),
                                "FLOW_CONTROL_LOOP_DEADLINE", "A timed loop requires its original fixed positive deadline within its enclosing loop caps.");
                        else Require(frame.LoopStartedAtUtcMs == 0 && frame.LoopDeadlineUtcMs == 0,
                            "FLOW_CONTROL_LOOP_DEADLINE", "An untimed loop cannot invent clock state.");
                    }
                    else Require(frame.LoopStartedAtUtcMs == 0 && frame.LoopDeadlineUtcMs == 0,
                        "FLOW_CONTROL_LOOP_DEADLINE", "Only timed loops carry loop clock facts.");
                    if (i == 0) Require((phase == FlowControlPhase.Normal || phase == FlowControlPhase.Finally)
                        && Same(frame.NodeId, (phase == FlowControlPhase.Normal ? _case.Normal : _case.Finally).NodeId), "FLOW_CONTROL_ROOT", "The frame root belongs to another phase.");
                    else Require(IsChild(frames[i - 1], frame.NodeId), "FLOW_CONTROL_CHILD", "The child does not match its parent's committed position.");
                }
            }
            private void ValidateAbandonmentBoundary(FlowControlAbandonment abandoned)
            {
                var frame = abandoned.Frames.LastOrDefault();
                var node = frame == null ? null : _owner._nodes[frame.NodeId];
                switch (abandoned.Reason)
                {
                    case FlowControlStopReason.PrepareFailed:
                        Require(node is FlowSequence prepared && prepared.PrepareTimeoutMs > 0 && frame.Stage == FlowControlStage.PreparePending,
                            "FLOW_PREPARE_FAILURE", "Prepare failure must retain its pending boundary."); break;
                    case FlowControlStopReason.ActionFailed:
                    case FlowControlStopReason.ActionTimedOut:
                    case FlowControlStopReason.ActionCanceled:
                        Require(abandoned.Phase == FlowControlPhase.Normal && node is FlowAction
                            && frame.Stage == FlowControlStage.WaitingAction && Same(frame.ActivationId, abandoned.Detail),
                            "FLOW_CONTROL_ABANDONMENT_BOUNDARY", "Normal action abandonment requires its exact action boundary.");
                        break;
                    case FlowControlStopReason.PredicateUnknown:
                        Require((node is FlowIf || node is FlowBoundedLoop) && frame.Stage == FlowControlStage.PredicatePending,
                            "FLOW_CONTROL_ABANDONMENT_BOUNDARY", "Unknown predicate abandonment requires its predicate boundary.");
                        break;
                    case FlowControlStopReason.LimitExceeded:
                        Require(node is FlowBoundedLoop loop && Same(frame.NodeId, abandoned.Detail)
                            && (frame.Stage == FlowControlStage.LoopNext && frame.Iteration == loop.MaxIterations - 1 && !loop.FinalProbeOnLimit
                                || frame.Stage == FlowControlStage.PredicatePending && frame.Iteration == loop.MaxIterations && loop.FinalProbeOnLimit),
                            "FLOW_CONTROL_ABANDONMENT_BOUNDARY", "Limit abandonment requires the last bounded iteration boundary.");
                        break;
                    case FlowControlStopReason.LoopTimedOut:
                        Require(abandoned.Frames.Any(item => Same(item.NodeId, abandoned.Detail) && item.LoopDeadlineUtcMs > 0)
                            && (frame == null || frame.Stage != FlowControlStage.WaitingAction),
                            "FLOW_CONTROL_ABANDONMENT_BOUNDARY", "Loop timeout requires its accepted timed loop and no pending business action.");
                        break;
                    case FlowControlStopReason.OwnerStop:
                        Require(abandoned.Phase == FlowControlPhase.Normal && (frame == null || frame.Stage != FlowControlStage.WaitingAction),
                            "FLOW_CONTROL_ABANDONMENT_BOUNDARY", "Owner stop cannot skip an action's unsettled Core lifecycle.");
                        break;
                    case FlowControlStopReason.FinallyHardFailure:
                        Require(abandoned.Phase == FlowControlPhase.Finally, "FLOW_CONTROL_ABANDONMENT_BOUNDARY", "Hard-Finally source must belong to Finally.");
                        break;
                }
            }
            private bool IsChild(FlowControlFrame parent, string nodeId)
            {
                var node = _owner._nodes[parent.NodeId];
                if (node is FlowSequence seq) return parent.Stage == FlowControlStage.SequenceNext && parent.NextChild > 0 && Same(seq.Children[parent.NextChild - 1].NodeId, nodeId);
                if (node is FlowIf condition) return parent.Stage == FlowControlStage.Done && parent.SelectedBranch >= 0
                    && Same((parent.SelectedBranch == 1 ? condition.Then : condition.Else)?.NodeId, nodeId);
                if (node is FlowBoundedLoop loop) return parent.Stage == FlowControlStage.LoopPredicate && Same(loop.Probe?.NodeId, nodeId)
                    || parent.Stage == FlowControlStage.LoopNext && Same(loop.Body.NodeId, nodeId);
                return false;
            }

            public FlowControlReduction Run()
            {
                if (!string.IsNullOrEmpty(_facts.HardFinallyFailureOccurrenceId))
                {
                    if (_phase == FlowControlPhase.Abandoned && _abandonments.Any(a => a.Reason == FlowControlStopReason.FinallyHardFailure
                        && Same(a.Detail, _facts.HardFinallyFailureOccurrenceId))) return Result(FlowControlEffectKind.Abandoned);
                    Require(_phase == FlowControlPhase.Finally, "FLOW_CONTROL_FINALLY_IDENTITY", "The committed hard-Finally failure must belong to this child's Finally phase.");
                    Abandon(FlowControlStopReason.FinallyHardFailure, _facts.HardFinallyFailureOccurrenceId); _safetyMerged = true;
                    return Result(FlowControlEffectKind.Abandoned);
                }
                if (_facts.Completion != null)
                {
                    var complete = _facts.Completion;
                    Require(complete.Status != FlowStepStatus.Running && Enum.IsDefined(typeof(FlowStepStatus), complete.Status), "FLOW_CONTROL_COMPLETION", "A completion must have a terminal action status.");
                    bool success = complete.Status == FlowStepStatus.Succeeded || complete.Status == FlowStepStatus.SucceededWithWarnings
                        || complete.Status == FlowStepStatus.Skipped && ((FlowAction)Node).AllowSkipped;
                    if (!complete.ResultCommitted || !complete.CleanupTerminal) return Result(FlowControlEffectKind.Waiting);
                    Require(!success || complete.CleanupVerified || complete.HardFailure, "FLOW_CONTROL_CLEANUP", "A successful occurrence needs verified cleanup before control may advance.");
                    if (_quota == 0) return Result(FlowControlEffectKind.Yielded);
                    bool hard = complete.HardFailure || complete.Status == FlowStepStatus.Failed || complete.Status == FlowStepStatus.TimedOut
                        || complete.Status == FlowStepStatus.Skipped && !((FlowAction)Node).AllowSkipped;
                    if (_phase == FlowControlPhase.Normal && _owner._plan.ExecutionPolicy?.RunOptions.ContinueOnStepFailure == true
                        && complete.CleanupVerified && !complete.HardFailure
                        && complete.Status == FlowStepStatus.Failed) hard = false;
                    var reason = complete.Status == FlowStepStatus.TimedOut ? FlowControlStopReason.ActionTimedOut
                        : complete.Status == FlowStepStatus.Canceled ? FlowControlStopReason.ActionCanceled : FlowControlStopReason.ActionFailed;
                    if (_phase == FlowControlPhase.Finally && hard) Abandon(FlowControlStopReason.FinallyHardFailure, complete.OccurrenceId);
                    else if (_phase == FlowControlPhase.Normal && (hard || complete.Status == FlowStepStatus.Canceled)) Abandon(reason, complete.OccurrenceId);
                    else { _frames.RemoveAt(_frames.Count - 1); _pendingAction = ""; }
                    _transitions++;
                    // Commit action consumption before another request, including when facts are replayed.
                    return Result(_phase == FlowControlPhase.Abandoned ? FlowControlEffectKind.Abandoned : FlowControlEffectKind.Commit);
                }
                if (string.IsNullOrEmpty(_pendingAction) && _frames.Any(item => item.LoopDeadlineUtcMs > 0)
                    && !(_quota == 0 && _facts.Paused && _facts.NowUtcMs == 0))
                {
                    Require(_facts.NowUtcMs > 0, "FLOW_CONTROL_CLOCK_REQUIRED", "Timed control requires the original owner's clock fact.");
                    var expired = _frames.FirstOrDefault(item => item.LoopDeadlineUtcMs > 0 && _facts.NowUtcMs >= item.LoopDeadlineUtcMs);
                    if (expired != null)
                    {
                        if (_quota == 0) return Result(FlowControlEffectKind.Yielded);
                        Abandon(FlowControlStopReason.LoopTimedOut, expired.NodeId); _transitions++;
                        return Result(_phase == FlowControlPhase.Abandoned ? FlowControlEffectKind.Abandoned : FlowControlEffectKind.Commit);
                    }
                }
                if (_facts.StopNormal && _phase == FlowControlPhase.Normal && string.IsNullOrEmpty(_pendingAction) && !_facts.Paused)
                {
                    if (_quota == 0) return Result(FlowControlEffectKind.Yielded);
                    Abandon(FlowControlStopReason.OwnerStop, "Owner requested Normal stop."); _transitions++;
                    return Result(FlowControlEffectKind.Commit);
                }
                if (_facts.PrepareStartAt.HasValue || _facts.PrepareError != null)
                {
                    Require(Node is FlowSequence sequence && sequence.PrepareTimeoutMs > 0 && Top.Stage == FlowControlStage.PreparePending,
                        "FLOW_PREPARE_FACT", "Matching result must belong to the pending Sequence.");
                    if (_facts.Paused) return Result(FlowControlEffectKind.Paused);
                    if (_quota == 0) return Result(FlowControlEffectKind.Yielded);
                    string error = _facts.NowUtcMs >= Top.PrepareDeadlineUtcMs ? "FLOW_PREPARE_TIMEOUT" : _facts.PrepareError;
                    if (error != null) Abandon(FlowControlStopReason.PrepareFailed, error);
                    else
                    {
                        Require(_facts.PrepareStartAt >= 0 && _facts.PrepareStartAt <= ((FlowSequence)Node).Children.Count, "FLOW_PREPARE_ENTRY", "Invalid entry.");
                        Set(Top.Change(FlowControlStage.SequenceNext, selectedBranch: _facts.PrepareStartAt.Value));
                    }
                    _transitions++;
                    return Result(FlowControlEffectKind.Commit);
                }
                if (_facts.Predicate != null)
                {
                    if (_facts.Paused) return Result(FlowControlEffectKind.Paused);
                    if (_quota == 0) return Result(FlowControlEffectKind.Yielded);
                    _accepted = _facts.Predicate; _pendingPredicate = "";
                    if (!_accepted.Result.Ok) Abandon(FlowControlStopReason.PredicateUnknown,
                        string.IsNullOrWhiteSpace(_accepted.Result.ErrorCode) ? "FLOW_PREDICATE_UNKNOWN" : _accepted.Result.ErrorCode);
                    else if (Node is FlowIf)
                        Set(Top.Change(_accepted.Result.Value.Value ? FlowControlStage.IfBranch : ((FlowIf)Node).Else == null ? FlowControlStage.Done : FlowControlStage.IfBranch,
                            selectedBranch: _accepted.Result.Value.Value ? 1 : 0));
                    else if (_accepted.Result.Value.Value && ((FlowBoundedLoop)Node).FinalProbeOnLimit
                        && Top.Iteration == ((FlowBoundedLoop)Node).MaxIterations)
                        Abandon(FlowControlStopReason.LimitExceeded, Node.NodeId);
                    else Set(Top.Change(_accepted.Result.Value.Value ? FlowControlStage.LoopBody : FlowControlStage.Done));
                    _transitions++;
                    return Result(_phase == FlowControlPhase.Abandoned ? FlowControlEffectKind.Abandoned : FlowControlEffectKind.Commit);
                }
                if (_phase == FlowControlPhase.Completed) return Result(FlowControlEffectKind.Completed);
                if (_phase == FlowControlPhase.Abandoned) return Result(FlowControlEffectKind.Abandoned);
                if (_facts.Paused) return Result(FlowControlEffectKind.Paused);
                if (!string.IsNullOrEmpty(_pendingAction) || !string.IsNullOrEmpty(_pendingPredicate)) return Result(FlowControlEffectKind.Waiting);
                while (_transitions < _quota)
                {
                    if (_frames.Count == 0)
                    {
                        if (!_started)
                        {
                            if (_phase == FlowControlPhase.Finally && _skipFinally)
                            {
                                _started = true;
                                _phase = FlowControlPhase.Completed;
                                _transitions++;
                                return Result(FlowControlEffectKind.Completed);
                            }
                            if (!Push(_phase == FlowControlPhase.Normal ? _case.Normal : _case.Finally)) return Result(FlowControlEffectKind.Blocked, "FLOW_CONTROL_ID_REQUIRED", "The next owner identity token is missing.");
                            _started = true;
                        }
                        else if (_phase == FlowControlPhase.Normal) { _phase = FlowControlPhase.Finally; _started = false; }
                        else { _phase = FlowControlPhase.Completed; _transitions++; return Result(FlowControlEffectKind.Completed); }
                        _transitions++; continue;
                    }
                    var frame = Top; var node = Node;
                    if (node is FlowAction)
                    {
                        Set(frame.Change(FlowControlStage.WaitingAction)); _pendingAction = frame.ActivationId; _transitions++;
                        return Result(FlowControlEffectKind.Action, request: Request(_pendingAction));
                    }
                    if (node is FlowSequence sequence)
                    {
                        if (frame.Stage == FlowControlStage.Enter)
                        {
                            if (sequence.PrepareTimeoutMs > 0)
                            {
                                Require(_facts.NowUtcMs > 0 && _facts.CaseDeadlineUtcMs > _facts.NowUtcMs, "FLOW_PREPARE_CLOCK", "Matching requires the original Case deadline.");
                                Set(frame.Change(FlowControlStage.PreparePending, prepareDeadlineUtcMs:
                                    Math.Min(_facts.CaseDeadlineUtcMs, checked(_facts.NowUtcMs + sequence.PrepareTimeoutMs))));
                                _transitions++;
                                return Result(FlowControlEffectKind.Commit);
                            }
                            Set(frame.Change(FlowControlStage.SequenceNext));
                        }
                        else if (frame.Stage == FlowControlStage.PreparePending) return Result(FlowControlEffectKind.Waiting);
                        else if (frame.NextChild == sequence.Children.Count) _frames.RemoveAt(_frames.Count - 1);
                        else
                        {
                            if (!HasToken()) return Result(FlowControlEffectKind.Blocked, "FLOW_CONTROL_ID_REQUIRED", "The next owner identity token is missing.");
                            Set(frame.Change(FlowControlStage.SequenceNext, nextChild: frame.NextChild + 1));
                            var child = sequence.Children[frame.NextChild];
                            bool omit = child is FlowAction prepared && (prepared.Prepare == "check"
                                || prepared.Prepare == "true" && frame.NextChild < sequence.PrepareEntry(frame.SelectedBranch));
                            if (!omit) Push(child);
                        }
                    }
                    else if (node is FlowIf condition)
                    {
                        if (frame.Stage == FlowControlStage.Enter) return PredicateRequest();
                        if (frame.Stage == FlowControlStage.Done) _frames.RemoveAt(_frames.Count - 1);
                        else
                        {
                            if (!HasToken()) return Result(FlowControlEffectKind.Blocked, "FLOW_CONTROL_ID_REQUIRED", "The next owner identity token is missing.");
                            var branch = frame.SelectedBranch == 1 ? condition.Then : condition.Else;
                            Require(branch != null && frame.Stage == FlowControlStage.IfBranch, "FLOW_CONTROL_BRANCH", "A committed branch is required.");
                            Set(frame.Change(FlowControlStage.Done)); Push(branch);
                        }
                    }
                    else if (node is FlowBoundedLoop loop)
                    {
                        if (frame.Stage == FlowControlStage.Enter) Set(frame.Change(FlowControlStage.LoopProbe));
                        else if (frame.Stage == FlowControlStage.LoopProbe)
                        {
                            if (loop.Probe != null && !HasToken()) return Result(FlowControlEffectKind.Blocked, "FLOW_CONTROL_ID_REQUIRED", "The next owner identity token is missing.");
                            Set(frame.Change(FlowControlStage.LoopPredicate)); if (loop.Probe != null) Push(loop.Probe);
                        }
                        else if (frame.Stage == FlowControlStage.LoopPredicate) return PredicateRequest();
                        else if (frame.Stage == FlowControlStage.LoopBody)
                        {
                            if (!HasToken()) return Result(FlowControlEffectKind.Blocked, "FLOW_CONTROL_ID_REQUIRED", "The next owner identity token is missing.");
                            Set(frame.Change(FlowControlStage.LoopNext)); Push(loop.Body);
                        }
                        else if (frame.Stage == FlowControlStage.LoopNext)
                        {
                            if (frame.Iteration + 1 >= loop.MaxIterations && !loop.FinalProbeOnLimit)
                            {
                                Abandon(FlowControlStopReason.LimitExceeded, loop.NodeId); _transitions++;
                                return Result(_phase == FlowControlPhase.Abandoned ? FlowControlEffectKind.Abandoned : FlowControlEffectKind.Commit);
                            }
                            Set(frame.Change(FlowControlStage.LoopProbe, iteration: frame.Iteration + 1));
                        }
                        else if (frame.Stage == FlowControlStage.Done) _frames.RemoveAt(_frames.Count - 1);
                        else throw new InvalidInput("FLOW_CONTROL_LOOP_STAGE", "Unexpected loop stage.");
                    }
                    _transitions++;
                }
                return Result(FlowControlEffectKind.Yielded);
            }

            private bool HasToken() => _tokens.ContainsKey(_ordinal);
            private string TakeToken()
            {
                string id = _tokens[_ordinal]; _ordinal++;
                Require(_usedIds.Add(id), "FLOW_CONTROL_ID_REUSED", "An activation or request identity was reused."); return id;
            }
            private bool Push(FlowNode node)
            {
                if (!HasToken()) return false;
                string parent = _frames.Count == 0 ? _source.CaseActivationId : Top.ActivationId;
                long started = 0, deadline = 0;
                if (node is FlowBoundedLoop loop && loop.TimeoutMs.HasValue)
                {
                    started = _facts.NowUtcMs;
                    long phaseDeadline = _phase == FlowControlPhase.Finally ? _facts.FinallyDeadlineUtcMs : _facts.CaseDeadlineUtcMs;
                    Require(started > 0 && started <= long.MaxValue - loop.TimeoutMs.Value && phaseDeadline > started,
                        "FLOW_CONTROL_CLOCK_REQUIRED", "Timed loop activation requires a valid owner time and original Case deadline.");
                    deadline = Math.Min(checked(started + loop.TimeoutMs.Value),
                        Math.Min(phaseDeadline, FlowLoopSemantics.ActiveDeadline(_frames)));
                    Require(deadline > started, "FLOW_CONTROL_LOOP_DEADLINE", "The enclosing loop budget already expired.");
                }
                string activation = TakeToken();
                if (deadline > 0) _timings.Add(new FlowControlLoopTiming(node.NodeId, activation,
                    _frames.LastOrDefault(item => item.LoopDeadlineUtcMs > 0)?.ActivationId ?? "", started, deadline));
                _frames.Add(new FlowControlFrame(node.NodeId, activation, parent, loopStartedAtUtcMs: started, loopDeadlineUtcMs: deadline)); return true;
            }
            private void Set(FlowControlFrame frame) => _frames[_frames.Count - 1] = frame;
            private FlowControlReduction PredicateRequest()
            {
                if (!HasToken()) return Result(FlowControlEffectKind.Blocked, "FLOW_CONTROL_ID_REQUIRED", "The next owner identity token is missing.");
                _pendingPredicate = TakeToken(); Set(Top.Change(FlowControlStage.PredicatePending)); _transitions++;
                return Result(FlowControlEffectKind.Predicate, request: Request(_pendingPredicate));
            }
            private void Abandon(FlowControlStopReason reason, string detail)
            {
                _abandonments.Add(new FlowControlAbandonment(_phase, reason, detail, _frames));
                _frames.Clear(); _pendingAction = ""; _pendingPredicate = ""; _started = false;
                _phase = _phase == FlowControlPhase.Normal ? FlowControlPhase.Finally : FlowControlPhase.Abandoned;
            }
            private List<FlowControlLoopCoordinate> Loops()
            {
                var result = new List<FlowControlLoopCoordinate>();
                foreach (var frame in _frames) if (_owner._nodes[frame.NodeId] is FlowBoundedLoop)
                    result.Add(new FlowControlLoopCoordinate(frame.NodeId, frame.ActivationId, frame.Iteration));
                return result;
            }
            private FlowPredicateScope Scope()
            {
                var loop = Loops().LastOrDefault();
                return new FlowPredicateScope(_source.RunId, _source.SelectionId, _source.CaseId, _source.CaseActivationId,
                    loop?.NodeId ?? "", loop?.ActivationId ?? "", loop?.Iteration ?? -1);
            }
            private FlowControlRequest Request(string id) => new(id, Top.NodeId, Top.ActivationId, Top.ParentActivationId, _phase, Scope(), Loops());
            private FlowControlReduction Result(FlowControlEffectKind effect, string errorCode = "", string errorMessage = "", FlowControlRequest request = null)
            {
                var state = _transitions == 0 && !_safetyMerged ? _source : new FlowControlState(_source.PlanHash, _source.RunId, _source.SelectionId,
                    _source.CaseId, _source.CaseActivationId, checked(_source.Revision + 1), _ordinal, _phase, _started,
                    _frames, _pendingAction, _pendingPredicate, _abandonments, _timings);
                return new FlowControlReduction(state, effect, _transitions, request, _accepted, errorCode, errorMessage, _safetyMerged);
            }
        }
    }
}
