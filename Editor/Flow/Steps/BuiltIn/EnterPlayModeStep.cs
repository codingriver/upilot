using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.enter_play_mode", Subtitle = "进入运行模式", Description = "进入 PlayMode，可选择先打开已保存的场景。", ArgumentsExample = "{\"scenePath\":\"Assets/Scenes/Launch.unity\"}", TimeoutSeconds = 180)]
    public sealed class EnterPlayModeStep : FlowPhasedStepBase, IFlowStepMetadataProvider, IFlowPrepareStep, IFlowEffectiveArgumentValidator
    {
        public bool MatchPrepareState(FlowPrepareContext context) => FlowPrepareEnvironment.Play(context);
        public FlowStepMetadata DescribeMetadata() => FlowPrepareEnvironment.SceneMetadata();
        public FlowArgumentValidationResult ValidateEffectiveArguments(FlowArgumentValidationRequest request) =>
            FlowPrepareEnvironment.ValidateSceneArguments(request, true);
        public override string Validate(string runId, string instanceId, string contextJson, string arguments) =>
            EditorStepOperations.ValidateScene(FlowPrepareEnvironment.SceneArgument(arguments, ReadInputsJson(contextJson)), true);
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            arguments = FlowPrepareEnvironment.SceneArgument(arguments, ReadInputsJson(contextJson));
            if (AcceptedExecution)
            {
                if (arguments != "" && EditorApplication.isPlayingOrWillChangePlaymode)
                    throw new FlowStepException("STEP_EDIT_MODE_REQUIRED", "A specific launch scene requires EditMode.");
                if (EditorApplication.isPlaying && EditorStepOperations.Stable) { SaveCheckpoint(runId, instanceId, "{\"requested\":true}"); return; }
                if (EditorApplication.isPlayingOrWillChangePlaymode)
                    throw new FlowStepException("STEP_MODE_TRANSITION_BUSY", "Another PlayMode transition is pending.");
                var state = new EditorModePhaseState { requested = true, scenePath = arguments, sceneGuid = EditorStepOperations.FreezeSceneGuid(arguments) };
                if (arguments != "" && EditorSceneManager.playModeStartScene != null && AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene) != arguments)
                    throw new FlowStepException("STEP_START_SCENE_CONFLICT", "The configured PlayMode startup scene conflicts with the accepted scene.");
                EditorStepOperations.FreezeScenePolicy(state, contextJson, true);
                SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(state));
                ProposePhase(runId, instanceId, arguments == "" ? "enter" : "launchScene",
                    arguments == "" ? "editor.mode.enterPlay" : "editor.mode.openLaunchScene", JsonUtility.ToJson(state)); return;
            }
            if (arguments != "" && EditorApplication.isPlayingOrWillChangePlaymode)
                throw new FlowStepException("STEP_EDIT_MODE_REQUIRED", "A specific launch scene requires EditMode.");
            if (EditorApplication.isPlaying && EditorStepOperations.Stable)
            { SaveCheckpoint(runId, instanceId, "{\"requested\":true}"); return; }
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                throw new FlowStepException("STEP_MODE_TRANSITION_BUSY", "Another PlayMode transition is pending.");
            if (arguments != "" && EditorSceneManager.playModeStartScene != null
                && AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene) != arguments)
                throw new FlowStepException("STEP_START_SCENE_CONFLICT", "The configured PlayMode startup scene conflicts with the requested scene.");
            var legacyState = new EditorModePhaseState();
            EditorStepOperations.FreezeScenePolicy(legacyState, contextJson, false);
            EditorStepOperations.Prepare(legacyState);
            if (arguments != "") EditorStepOperations.Open(arguments, legacyState);
            SaveCheckpoint(runId, instanceId, "{\"requested\":true}");
            EditorStepOperations.Mode(true);
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            var state = JsonUtility.FromJson<EditorModePhaseState>(phase.PayloadJson);
            EditorStepOperations.RequireSceneIdentity(state.scenePath, state.sceneGuid);
            if (phase.Operation == "editor.mode.openLaunchScene")
            {
                RequirePhase(phase, "editor.mode.openLaunchScene"); EditorStepOperations.Open(state.scenePath, state);
                state.sceneOpened = true; SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(state));
                ProposePhase(phase.RunId, phase.InstanceId, "enter", "editor.mode.enterPlay", JsonUtility.ToJson(state), predecessorTicketId: phase.TicketId); return;
            }
            if (phase.Operation == "editor.mode.cancelEnterPlay")
            {
                RequirePhase(phase, "editor.mode.cancelEnterPlay", FlowPhasePurpose.Cancellation);
                phase.AfterObservation(() => {
                    if (!EditorApplication.isPlaying && EditorApplication.isPlayingOrWillChangePlaymode) EditorStepOperations.Mode(false);
                }); return;
            }
            RequirePhase(phase, "editor.mode.enterPlay");
            phase.AfterObservation(() => {
                EditorStepOperations.RequireSceneIdentity(state.scenePath, state.sceneGuid);
                if (EditorApplication.isPlayingOrWillChangePlaymode)
                    throw new FlowStepException("STEP_MODE_TRANSITION_BUSY", "Mode changed before the accepted PlayMode request.");
                if (state.scenePath != "" && (!EditorStepOperations.IsOpen(state.scenePath)
                    || EditorSceneManager.playModeStartScene != null && AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene) != state.scenePath))
                    throw new FlowStepException("STEP_START_SCENE_CONFLICT", "The frozen launch scene is no longer the current launch target.");
                EditorStepOperations.Prepare(state); EditorStepOperations.Mode(true);
            });
        }
        public override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!IsRunning) return base.Poll(runId, instanceId, contextJson, arguments);
            return ResultJson(EditorApplication.isPlaying && EditorStepOperations.Stable ? "Succeeded" : "Running");
        }
        public override void Cancel(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!EditorApplication.isPlaying && EditorApplication.isPlayingOrWillChangePlaymode)
            {
                if (AcceptedExecution) { ProposePhase(runId, instanceId, "cancelEnter", "editor.mode.cancelEnterPlay",
                    JsonUtility.ToJson(EditorModePhaseState.Read(contextJson)), FlowPhasePurpose.Cancellation); return; }
                EditorStepOperations.Mode(false);
            }
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments) =>
            ResultJson(EditorStepOperations.Stable ? "Succeeded" : "Running");
        public override string Restore(string runId, string instanceId, string contextJson, string arguments) =>
            EditorStepOperations.Requested(contextJson) ? "{\"status\":\"Restored\"}" : "{\"status\":\"Unsupported\"}";
    }
}
