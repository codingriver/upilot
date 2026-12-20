using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    // Execution-local control only. Core still owns action records, deadlines, resources and run terminal commit.
    internal enum FlowControlPhase { Normal, Finally, Completed, Abandoned }
    internal enum FlowControlStage { Enter, PreparePending, SequenceNext, PredicatePending, IfBranch, LoopProbe, LoopPredicate, LoopBody, LoopNext, WaitingAction, Done }
    internal enum FlowControlEffectKind { Action, Predicate, Commit, Waiting, Paused, Yielded, Completed, Abandoned, Blocked }
    internal enum FlowControlStopReason { None, ActionFailed, ActionTimedOut, ActionCanceled, PredicateUnknown, LimitExceeded, OwnerStop, FinallyHardFailure, LoopTimedOut, PrepareFailed }

    internal sealed class FlowControlFrame
    {
        public string NodeId { get; }
        public string ActivationId { get; }
        public string ParentActivationId { get; }
        public FlowControlStage Stage { get; }
        public int NextChild { get; }
        public int SelectedBranch { get; }
        public int Iteration { get; }
        public long PrepareDeadlineUtcMs { get; }
        public long LoopStartedAtUtcMs { get; }
        public long LoopDeadlineUtcMs { get; }
        public FlowControlFrame(string nodeId, string activationId, string parentActivationId,
            FlowControlStage stage = FlowControlStage.Enter, int nextChild = 0, int selectedBranch = -1, int iteration = 0,
            long loopStartedAtUtcMs = 0, long loopDeadlineUtcMs = 0, long prepareDeadlineUtcMs = 0)
        {
            NodeId = nodeId; ActivationId = activationId; ParentActivationId = parentActivationId;
            Stage = stage; NextChild = nextChild; SelectedBranch = selectedBranch; Iteration = iteration;
            PrepareDeadlineUtcMs = prepareDeadlineUtcMs;
            LoopStartedAtUtcMs = loopStartedAtUtcMs; LoopDeadlineUtcMs = loopDeadlineUtcMs;
        }
        internal FlowControlFrame Change(FlowControlStage stage, int? nextChild = null, int? selectedBranch = null, int? iteration = null, long? prepareDeadlineUtcMs = null)
            => new(NodeId, ActivationId, ParentActivationId, stage, nextChild ?? NextChild, selectedBranch ?? SelectedBranch, iteration ?? Iteration,
                LoopStartedAtUtcMs, LoopDeadlineUtcMs, prepareDeadlineUtcMs ?? PrepareDeadlineUtcMs);
    }

    // A compact durable skipped-tree fact. The frozen AST and suspended frames describe the unvisited suffix;
    // loops are never expanded into fabricated action records.
    internal sealed class FlowControlAbandonment
    {
        public FlowControlPhase Phase { get; }
        public FlowControlStopReason Reason { get; }
        public string Detail { get; }
        public IReadOnlyList<FlowControlFrame> Frames { get; }
        public FlowControlAbandonment(FlowControlPhase phase, FlowControlStopReason reason, string detail, IEnumerable<FlowControlFrame> frames)
        { Phase = phase; Reason = reason; Detail = detail ?? ""; Frames = Array.AsReadOnly(frames.ToArray()); }
    }

    internal sealed class FlowControlLoopTiming
    {
        public string NodeId { get; }
        public string ActivationId { get; }
        public string ParentLoopActivationId { get; }
        public long StartedAtUtcMs { get; }
        public long DeadlineUtcMs { get; }
        public FlowControlLoopTiming(string nodeId, string activationId, string parentLoopActivationId, long startedAtUtcMs, long deadlineUtcMs)
        { NodeId = nodeId; ActivationId = activationId; ParentLoopActivationId = parentLoopActivationId; StartedAtUtcMs = startedAtUtcMs; DeadlineUtcMs = deadlineUtcMs; }
    }

    internal sealed class FlowControlState
    {
        public string PlanHash { get; }
        public string RunId { get; }
        public string SelectionId { get; }
        public string CaseId { get; }
        public string CaseActivationId { get; }
        public long Revision { get; }
        public long NextOrdinal { get; }
        public FlowControlPhase Phase { get; }
        public bool PhaseStarted { get; }
        public IReadOnlyList<FlowControlFrame> Frames { get; }
        public string PendingOccurrenceId { get; }
        public string PendingPredicateId { get; }
        public IReadOnlyList<FlowControlAbandonment> Abandonments { get; }
        public IReadOnlyList<FlowControlLoopTiming> LoopTimings { get; }
        public FlowControlState(string planHash, string runId, string selectionId, string caseId, string caseActivationId,
            long revision = 0, long nextOrdinal = 0, FlowControlPhase phase = FlowControlPhase.Normal,
            bool phaseStarted = false, IEnumerable<FlowControlFrame> frames = null, string pendingOccurrenceId = "",
            string pendingPredicateId = "", IEnumerable<FlowControlAbandonment> abandonments = null,
            IEnumerable<FlowControlLoopTiming> loopTimings = null)
        {
            PlanHash = planHash; RunId = runId; SelectionId = selectionId; CaseId = caseId; CaseActivationId = caseActivationId;
            Revision = revision; NextOrdinal = nextOrdinal; Phase = phase; PhaseStarted = phaseStarted;
            Frames = Array.AsReadOnly((frames ?? Array.Empty<FlowControlFrame>()).ToArray());
            PendingOccurrenceId = pendingOccurrenceId ?? ""; PendingPredicateId = pendingPredicateId ?? "";
            Abandonments = Array.AsReadOnly((abandonments ?? Array.Empty<FlowControlAbandonment>()).ToArray());
            LoopTimings = Array.AsReadOnly((loopTimings ?? Array.Empty<FlowControlLoopTiming>()).ToArray());
        }
    }

    // Tokens are prepared by the owner. The reducer never generates GUIDs, derives IDs, or allocates a new run.
    // All IDs must be globally unique within this case activation, including already consumed IDs.
    // Core persists its original identity seed/prefix plus ordinal (or the issued tokens) with the snapshot;
    // restore must not generate a new seed or reuse a consumed ordinal. These get-only models require
    // explicit mapping to the existing Contracts public-field storage DTO policy.
    internal sealed class FlowControlIdentityToken
    {
        public long Ordinal { get; }
        public string Id { get; }
        public FlowControlIdentityToken(long ordinal, string id) { Ordinal = ordinal; Id = id; }
    }

    internal sealed class FlowControlActionCompletion
    {
        public string OccurrenceId { get; }
        public FlowStepStatus Status { get; }
        public bool ResultCommitted { get; }
        public bool CleanupTerminal { get; }
        public bool CleanupVerified { get; }
        public bool HardFailure { get; }
        public FlowControlActionCompletion(string occurrenceId, FlowStepStatus status, bool resultCommitted,
            bool cleanupTerminal, bool cleanupVerified, bool hardFailure = false)
        {
            OccurrenceId = occurrenceId; Status = status; ResultCommitted = resultCommitted;
            CleanupTerminal = cleanupTerminal; CleanupVerified = cleanupVerified; HardFailure = hardFailure;
        }
    }

    internal sealed class FlowControlPredicateEvidence
    {
        public string RequestId { get; }
        public string NodeId { get; }
        public FlowPredicateScope Scope { get; }
        public FlowPredicateResult Result { get; }
        public FlowControlPredicateEvidence(string requestId, string nodeId, FlowPredicateScope scope, FlowPredicateResult result)
        { RequestId = requestId; NodeId = nodeId; Scope = scope; Result = result; }
    }

    internal sealed class FlowControlFacts
    {
        public long ExpectedRevision { get; }
        public bool Paused { get; }
        public IReadOnlyList<FlowControlIdentityToken> Identities { get; }
        public FlowControlActionCompletion Completion { get; }
        public FlowControlPredicateEvidence Predicate { get; }
        public int? PrepareStartAt { get; }
        public string PrepareError { get; }
        // Only Core's committed first hard-Finally failure may supply this fact, including before owned release ends.
        public string HardFinallyFailureOccurrenceId { get; }
        // An owner stop without a pending action abandons Normal; an active action must first reach its Core boundary.
        public bool StopNormal { get; }
        public long NowUtcMs { get; }
        public long CaseDeadlineUtcMs { get; }
        public long FinallyDeadlineUtcMs { get; }
        public FlowControlFacts(long expectedRevision, IEnumerable<FlowControlIdentityToken> identities = null,
            FlowControlActionCompletion completion = null, FlowControlPredicateEvidence predicate = null,
            bool paused = false, string hardFinallyFailureOccurrenceId = "", bool stopNormal = false,
            long nowUtcMs = 0, long caseDeadlineUtcMs = 0, long finallyDeadlineUtcMs = 0,
            int? prepareStartAt = null, string prepareError = null)
        {
            ExpectedRevision = expectedRevision; Identities = Array.AsReadOnly((identities ?? Array.Empty<FlowControlIdentityToken>()).ToArray());
            Completion = completion; Predicate = predicate; Paused = paused;
            PrepareStartAt = prepareStartAt; PrepareError = prepareError;
            HardFinallyFailureOccurrenceId = hardFinallyFailureOccurrenceId ?? ""; StopNormal = stopNormal;
            NowUtcMs = nowUtcMs; CaseDeadlineUtcMs = caseDeadlineUtcMs;
            FinallyDeadlineUtcMs = finallyDeadlineUtcMs > 0 ? finallyDeadlineUtcMs : caseDeadlineUtcMs;
        }
    }

    internal sealed class FlowControlLoopCoordinate
    {
        public string NodeId { get; }
        public string ActivationId { get; }
        public int Iteration { get; }
        public FlowControlLoopCoordinate(string nodeId, string activationId, int iteration)
        { NodeId = nodeId; ActivationId = activationId; Iteration = iteration; }
    }

    // A request is never permission to dispatch before the owner atomically commits the returned state and intent.
    internal sealed class FlowControlRequest
    {
        public string Id { get; }
        public string NodeId { get; }
        public string FrameActivationId { get; }
        public string ParentActivationId { get; }
        public FlowControlPhase Phase { get; }
        public FlowPredicateScope Scope { get; }
        public IReadOnlyList<FlowControlLoopCoordinate> LoopAncestry { get; }
        public FlowControlRequest(string id, string nodeId, string frameActivationId, string parentActivationId,
            FlowControlPhase phase, FlowPredicateScope scope, IEnumerable<FlowControlLoopCoordinate> loops)
        {
            Id = id; NodeId = nodeId; FrameActivationId = frameActivationId; ParentActivationId = parentActivationId;
            Phase = phase; Scope = scope; LoopAncestry = Array.AsReadOnly(loops.ToArray());
        }
    }

    internal sealed class FlowControlReduction
    {
        public FlowControlState State { get; }
        public FlowControlEffectKind Effect { get; }
        public FlowControlRequest Request { get; }
        // The owner persists this provenance with State in the same commit. It is not an output record copy.
        public FlowControlPredicateEvidence AcceptedPredicate { get; }
        public int Transitions { get; }
        public bool SafetyFactMerged { get; }
        public string ErrorCode { get; }
        public string ErrorMessage { get; }
        public FlowControlReduction(FlowControlState state, FlowControlEffectKind effect, int transitions,
            FlowControlRequest request = null, FlowControlPredicateEvidence acceptedPredicate = null,
            string errorCode = "", string errorMessage = "", bool safetyFactMerged = false)
        {
            State = state; Effect = effect; Transitions = transitions; Request = request; AcceptedPredicate = acceptedPredicate;
            ErrorCode = errorCode; ErrorMessage = errorMessage;
            SafetyFactMerged = safetyFactMerged;
        }
    }
}
