using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEditor;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.enter_edit_mode", Subtitle = "返回编辑模式", Description = "退出 PlayMode，可选择打开返回场景。", ArgumentsExample = "{}", TimeoutSeconds = 180)]
    public sealed class EnterEditModeStep : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider, IFlowPrepareStep, IFlowEffectiveArgumentValidator, IFlowFinalEditModeObservation
    {
        public bool MatchPrepareState(FlowPrepareContext context) => FlowPrepareEnvironment.Edit(context);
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
                var state = new EditorModePhaseState { requested = true, scenePath = arguments, sceneGuid = EditorStepOperations.FreezeSceneGuid(arguments) };
                EditorStepOperations.FreezeScenePolicy(state, contextJson, true);
                SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(state));
                ProposePhase(runId, instanceId, "exit", "editor.mode.exitPlay", JsonUtility.ToJson(state)); return;
            }
            SaveCheckpoint(runId, instanceId, "{\"requested\":true}");
            if (EditorApplication.isPlayingOrWillChangePlaymode) EditorStepOperations.Mode(false);
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            var state = JsonUtility.FromJson<EditorModePhaseState>(phase.PayloadJson);
            EditorStepOperations.RequireSceneIdentity(state.scenePath, state.sceneGuid);
            if (phase.Operation == "editor.mode.exitPlay")
            {
                RequirePhase(phase, "editor.mode.exitPlay");
                phase.AfterObservation(() => {
                    EditorStepOperations.RequireSceneIdentity(state.scenePath, state.sceneGuid);
                    if (EditorApplication.isPlayingOrWillChangePlaymode) EditorStepOperations.Mode(false);
                }); return;
            }
            RequirePhase(phase, "editor.mode.openReturnScene");
            EditorStepOperations.Open(state.scenePath, state); state.sceneOpened = true;
            SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(state));
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            var previous = continuation.PreviousPhase;
            if (EditorApplication.isPlaying || !EditorStepOperations.Stable) return;
            var state = EditorModePhaseState.Read(continuation.ContextJson);
            if (state.scenePath == "" || EditorStepOperations.IsOpen(state.scenePath) || state.returnRequested) return;
            if (previous == null || previous.Operation != "editor.mode.exitPlay")
                throw new FlowStepException("FLOW_PHASE_PREDECESSOR_MISMATCH", "Return-scene planning requires the original exit phase.");
            EditorStepOperations.RequireSceneIdentity(state.scenePath, state.sceneGuid);
            state.returnRequested = true; SaveCheckpoint(previous.RunId, previous.InstanceId, JsonUtility.ToJson(state));
            ProposePhase(previous.RunId, previous.InstanceId, "returnScene", "editor.mode.openReturnScene", JsonUtility.ToJson(state), predecessorTicketId: previous.TicketId);
        }
        public override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            arguments = FlowPrepareEnvironment.SceneArgument(arguments, ReadInputsJson(contextJson));
            if (EditorApplication.isPlaying || !EditorStepOperations.Stable)
                return ResultJson("Running");
            if (arguments != "" && !EditorStepOperations.IsOpen(arguments))
            {
                if (AcceptedExecution) return ResultJson("Running");
                var state = new EditorModePhaseState();
                EditorStepOperations.FreezeScenePolicy(state, contextJson, false);
                EditorStepOperations.Open(arguments, state);
            }
            return ResultJson("Succeeded");
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments) =>
            ResultJson(EditorStepOperations.Stable ? "Succeeded" : "Running");
        public void VerifyExit(string committedPayloadJson, out string compilationDiagnostic)
        {
            var snapshot = UStatusService.Snapshot;
            compilationDiagnostic = "STEP_EDITOR_COMPILE_FAILED cycle=" + snapshot.compileCycleId;
            var evidence = UPilotCompileService.Instance.BuildLastCompileErrorsPayload();
            if (!string.IsNullOrEmpty(snapshot.compileCycleId) && evidence?.unityCompileCycleId == snapshot.compileCycleId)
            {
                compilationDiagnostic += " errors=" + evidence.total;
                if (evidence.errors?.Count > 0)
                {
                    var first = evidence.errors[0];
                    string message = first.message ?? "";
                    compilationDiagnostic += $" {first.file}({first.line},{first.column}) " + message.Substring(0, System.Math.Min(512, message.Length));
                }
            }
            if ((UStatusService.Current != UStatus.EditModeCompileFailed && UStatusService.Current != UStatus.EditModePausedCompileFailed)
                || EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new FlowStepException("STEP_EDIT_MODE_EXIT_UNVERIFIED", "未确认 Unity 已返回 EditMode。");
            var state = JsonUtility.FromJson<EditorModePhaseState>(committedPayloadJson);
            if (state?.requested != true) throw new FlowStepException("STEP_EDIT_MODE_EXIT_UNVERIFIED", "退出回执缺少原模式切换请求。");
            EditorStepOperations.RequireSceneIdentity(state.scenePath, state.sceneGuid);
            if (!string.IsNullOrEmpty(state.scenePath) && !EditorStepOperations.IsOpen(state.scenePath))
                throw new FlowStepException("STEP_RETURN_SCENE_UNVERIFIED", "返回场景未就绪：" + state.scenePath);
        }
        public override string Restore(string runId, string instanceId, string contextJson, string arguments) =>
            EditorStepOperations.Requested(contextJson) ? "{\"status\":\"Restored\"}" : "{\"status\":\"Unsupported\"}";
    }
}
