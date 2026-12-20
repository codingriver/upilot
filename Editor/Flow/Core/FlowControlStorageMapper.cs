using System;
using System.IO;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Explicit immutable-control/public-field DTO mapping. No serialization, IO, clock,
    /// identity issuance, action records or dispatch. Raw JSON shape and parent/header cross-binding
    /// belong to the versioned envelope reader, before this mapper is called.</summary>
    internal static class FlowControlStorageMapper
    {
        internal const int StorageFormatVersion = 1;
        internal const int MaximumFrames = 65;
        internal const int MaximumAbandonments = 2;

        internal static FlowControlCheckpoint ToCheckpoint(FlowPlan plan, FlowControlState state)
        {
            Validate(plan, state);
            return new FlowControlCheckpoint
            {
                storageFormatVersion = FlowLoopSemantics.ControlFormat(plan),
                planHash = state.PlanHash, runId = state.RunId, selectionId = state.SelectionId,
                caseId = state.CaseId, caseActivationId = state.CaseActivationId,
                revision = state.Revision, nextOrdinal = state.NextOrdinal,
                phase = state.Phase.ToString(), phaseStarted = state.PhaseStarted,
                pendingOccurrenceId = state.PendingOccurrenceId, pendingPredicateId = state.PendingPredicateId,
                frames = state.Frames.Select(ToFrame).ToArray(),
                loopTimings = FlowLoopSemantics.ControlFormat(plan) >= FlowLoopSemantics.ExtendedControlFormatVersion
                    ? state.LoopTimings.Select(item => new FlowLoopTimingCheckpoint { nodeId = item.NodeId, activationId = item.ActivationId,
                        parentLoopActivationId = item.ParentLoopActivationId, startedAtUtcMs = item.StartedAtUtcMs, deadlineUtcMs = item.DeadlineUtcMs }).ToArray() : null,
                abandonments = state.Abandonments.Select(value => new FlowControlAbandonmentCheckpoint
                {
                    phase = value.Phase.ToString(), reason = value.Reason.ToString(), detail = value.Detail,
                    frames = value.Frames.Select(ToFrame).ToArray()
                }).ToArray()
            };
        }

        internal static FlowControlState FromCheckpoint(FlowPlan plan, FlowControlCheckpoint checkpoint)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            Require(checkpoint != null && checkpoint.storageFormatVersion == FlowLoopSemantics.ControlFormat(plan),
                "FLOW_CONTROL_STORE_VERSION");
            Require(checkpoint.pendingOccurrenceId != null && checkpoint.pendingPredicateId != null,
                "FLOW_CONTROL_STORE_PENDING");
            CheckCollection(checkpoint.frames, MaximumFrames);
            CheckCollection(checkpoint.abandonments, MaximumAbandonments);
            Require(checkpoint.storageFormatVersion == StorageFormatVersion ? checkpoint.loopTimings == null : checkpoint.loopTimings != null,
                "FLOW_CONTROL_STORE_LOOP_TIMINGS");
            var timings = (checkpoint.loopTimings ?? Array.Empty<FlowLoopTimingCheckpoint>()).Select(item => {
                Require(item != null, "FLOW_CONTROL_STORE_LOOP_TIMINGS");
                return new FlowControlLoopTiming(item.nodeId, item.activationId, item.parentLoopActivationId, item.startedAtUtcMs, item.deadlineUtcMs);
            }).ToArray();
            var frames = checkpoint.frames.Select(FromFrame).ToArray();
            var abandonments = checkpoint.abandonments.Select(value =>
            {
                Require(value != null && value.detail != null, "FLOW_CONTROL_STORE_ABANDONMENT");
                CheckCollection(value.frames, MaximumFrames);
                return new FlowControlAbandonment(Parse<FlowControlPhase>(value.phase),
                    Parse<FlowControlStopReason>(value.reason), value.detail, value.frames.Select(FromFrame));
            }).ToArray();
            var state = new FlowControlState(checkpoint.planHash, checkpoint.runId, checkpoint.selectionId,
                checkpoint.caseId, checkpoint.caseActivationId, checkpoint.revision, checkpoint.nextOrdinal,
                Parse<FlowControlPhase>(checkpoint.phase), checkpoint.phaseStarted, frames,
                checkpoint.pendingOccurrenceId, checkpoint.pendingPredicateId, abandonments, timings);
            Validate(plan, state);
            return state;
        }

        private static FlowControlFrameCheckpoint ToFrame(FlowControlFrame frame) => new()
        {
            nodeId = frame.NodeId, activationId = frame.ActivationId, parentActivationId = frame.ParentActivationId,
            stage = frame.Stage.ToString(), nextChild = frame.NextChild,
            selectedBranch = frame.SelectedBranch, iteration = frame.Iteration,
            loopStartedAtUtcMs = frame.LoopStartedAtUtcMs, loopDeadlineUtcMs = frame.LoopDeadlineUtcMs, prepareDeadlineUtcMs = frame.PrepareDeadlineUtcMs
        };
        private static FlowControlFrame FromFrame(FlowControlFrameCheckpoint frame)
        {
            Require(frame != null, "FLOW_CONTROL_STORE_FRAME");
            return new FlowControlFrame(frame.nodeId, frame.activationId, frame.parentActivationId,
                Parse<FlowControlStage>(frame.stage), frame.nextChild, frame.selectedBranch, frame.iteration, frame.loopStartedAtUtcMs, frame.loopDeadlineUtcMs, frame.prepareDeadlineUtcMs);
        }
        private static T Parse<T>(string text) where T : struct, Enum
        {
            if (text == null || !Enum.TryParse(text, false, out T value) || !Enum.IsDefined(typeof(T), value)
                || value.ToString() != text) throw new InvalidDataException("FLOW_CONTROL_STORE_ENUM");
            return value;
        }
        private static void CheckCollection<T>(T[] values, int maximum)
            => Require(values != null && values.Length <= maximum, "FLOW_CONTROL_STORE_COLLECTION");
        private static void Validate(FlowPlan plan, FlowControlState state)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (state == null) throw new ArgumentNullException(nameof(state));
            Require(state.Frames.Count <= MaximumFrames && state.Abandonments.Count <= MaximumAbandonments,
                "FLOW_CONTROL_STORE_COLLECTION");
            // Reuse the actual reducer's constructor-time state invariants. No identities/facts are
            // supplied, and pause+zero quota permit no structural advancement or action effect.
            var validation = new FlowControlReducer(plan).Reduce(state,
                new FlowControlFacts(state.Revision, paused: true), 0);
            Require(validation.Effect != FlowControlEffectKind.Blocked,
                string.IsNullOrEmpty(validation.ErrorCode) ? "FLOW_CONTROL_STORE_STATE" : validation.ErrorCode);
            Require(ReferenceEquals(validation.State, state) && validation.Transitions == 0 && !validation.SafetyFactMerged
                && validation.Request == null && validation.AcceptedPredicate == null,
                "FLOW_CONTROL_STORE_VALIDATION_EFFECT");
        }
        private static void Require(bool condition, string code)
        { if (!condition) throw new InvalidDataException(code); }
    }
}
