using CodingRiver.UPilot.Flow;
using UnityEngine;
namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.open_scene", Subtitle = "打开场景", Description = "在 EditMode 中打开已保存的场景。", ArgumentsExample = "{\"scenePath\":\"Assets/Scenes/Launch.unity\"}", TimeoutSeconds = 120)]
    public sealed class OpenSceneStep : FlowPhasedStepBase, IFlowStepMetadataProvider, IFlowPrepareStep, IFlowEffectiveArgumentValidator
    {
        public bool MatchPrepareState(FlowPrepareContext context) => FlowPrepareEnvironment.Edit(context);
        public FlowStepMetadata DescribeMetadata() => FlowPrepareEnvironment.SceneMetadata();
        public FlowArgumentValidationResult ValidateEffectiveArguments(FlowArgumentValidationRequest request) =>
            FlowPrepareEnvironment.ValidateSceneArguments(request, false);
        public override string Validate(string runId, string instanceId, string contextJson, string arguments) =>
            EditorStepOperations.ValidateScene(FlowPrepareEnvironment.SceneArgument(arguments, ReadInputsJson(contextJson)), false);
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            arguments = FlowPrepareEnvironment.SceneArgument(arguments, ReadInputsJson(contextJson));
            EditorStepOperations.CheckOpen(arguments);
            var state = new EditorModePhaseState { requested = true, scenePath = arguments, sceneGuid = EditorStepOperations.FreezeSceneGuid(arguments) };
            EditorStepOperations.FreezeScenePolicy(state, contextJson, AcceptedExecution);
            if (AcceptedExecution)
            {
                SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(state));
                ProposePhase(runId, instanceId, "open", "editor.scene.open", JsonUtility.ToJson(state)); return;
            }
            SaveCheckpoint(runId, instanceId, "{\"requested\":true}");
            EditorStepOperations.Open(arguments, state);
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "editor.scene.open");
            var state = JsonUtility.FromJson<EditorModePhaseState>(phase.PayloadJson);
            EditorStepOperations.RequireSceneIdentity(state.scenePath, state.sceneGuid);
            EditorStepOperations.Open(state.scenePath, state);
            state.sceneOpened = true; SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(state));
        }
        public override string Poll(string runId, string instanceId, string contextJson, string arguments) => ResultJson(
            EditorStepOperations.Stable && EditorStepOperations.IsOpen(FlowPrepareEnvironment.SceneArgument(arguments, ReadInputsJson(contextJson))) ? "Succeeded" : "Running");
        public override string Restore(string runId, string instanceId, string contextJson, string arguments) =>
            EditorStepOperations.Requested(contextJson) && EditorStepOperations.IsOpen(FlowPrepareEnvironment.SceneArgument(arguments, ReadInputsJson(contextJson)))
                ? "{\"status\":\"Restored\"}" : "{\"status\":\"Unsupported\"}";
    }
}
