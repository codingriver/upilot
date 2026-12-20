using CodingRiver.UPilot.Flow;
using System;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>One existing pause/resume command, verified from the same service's actual mode.</summary>
    public abstract class PlayModePauseStepBase : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        protected abstract bool Pause { get; }
        [Serializable] private sealed class Checkpoint
        {
            public bool intent;
            public string requestedMode, observedMode;
            public GenericOkPayload receipt;
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { FlowCapabilityJson.Object(arguments); return ValidationOk(); }
            catch (FormatException ex) { return ValidationError("STEP_ARGUMENTS_INVALID", ex.Message); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            try { FlowCapabilityJson.Object(arguments); }
            catch (FormatException ex) { throw new FlowStepException("STEP_ARGUMENTS_INVALID", ex.Message, ex); }
            var service = new UPilotPlayInputService();
            if (service.CurrentPlayModeChangedPayload().state == "edit")
                throw new FlowStepException("STEP_PLAYMODE_REQUIRED", "Pause/resume requires an existing PlayMode session.");
            UPilotEditorAutomationService.RequireMutationAllowed();
            var checkpoint = new Checkpoint { intent = true, requestedMode = Pause ? "pause" : "play" };
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(checkpoint));
            if (AcceptedExecution)
            {
                checkpoint.observedMode = service.CurrentPlayModeChangedPayload().state;
                ProposePhase(runId, instanceId, "pauseState", "editor.mode.pauseState", JsonUtility.ToJson(checkpoint)); return;
            }
            checkpoint.receipt = service.SetPlayMode(Pause ? "pause" : "resume");
            checkpoint.observedMode = service.CurrentPlayModeChangedPayload().state;
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(checkpoint));
            if (!checkpoint.receipt.ok || checkpoint.observedMode != checkpoint.requestedMode)
                throw new FlowStepException("STEP_PLAYMODE_STATE_MISMATCH", "Pause/resume readback did not match: " + JsonUtility.ToJson(checkpoint));
            Succeed();
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "editor.mode.pauseState");
            var checkpoint = JsonUtility.FromJson<Checkpoint>(phase.PayloadJson);
            if (checkpoint.requestedMode != (Pause ? "pause" : "play"))
                throw new FlowStepException("FLOW_PHASE_PAYLOAD_MISMATCH", "Pause target does not match this action.");
            var service = new UPilotPlayInputService();
            if (service.CurrentPlayModeChangedPayload().state != checkpoint.observedMode || checkpoint.observedMode == "edit")
                throw new FlowStepException("STEP_PLAYMODE_STATE_CHANGED", "The original pause/resume baseline changed before dispatch.");
            UPilotEditorAutomationService.RequireMutationAllowed();
            checkpoint.receipt = service.SetPlayMode(Pause ? "pause" : "resume");
            checkpoint.observedMode = service.CurrentPlayModeChangedPayload().state;
            SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(checkpoint));
            if (!checkpoint.receipt.ok || checkpoint.observedMode != checkpoint.requestedMode)
                throw new FlowStepException("STEP_PLAYMODE_STATE_MISMATCH", "Pause/resume readback did not match the frozen request.");
            Succeed();
        }
        public FlowStepMetadata DescribeMetadata() => new()
        {
            allowedModes = new[] { "play", "pause" },
            requirements = new[] { "authoritativeEditor", "writeAccess" },
            completionKind = "observedResult", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
        };
    }
}
