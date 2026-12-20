using CodingRiver.UPilot.Flow;
using System.Globalization;
using UnityEditor;
using System;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    internal sealed class SceneSetActiveCheckpoint
    {
        public string scenePath;
        public bool intent, confirmed;
        public SceneInfoPayload before, observed;
    }

    [Serializable] internal sealed class SceneSetActivePhaseIntent
    {
        public string sceneGuid, sceneHandle, evidenceJson;
    }

    [FlowStep("upilot.scene_set_active", Subtitle = "设置活动场景", Description = "激活一次已加载场景，并回读验证活动场景。")]
    public sealed class SceneSetActiveStep : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        private static string Parse(string arguments) => FlowCapabilityJson.String(
            FlowCapabilityJson.Object(arguments, "scenePath"), "scenePath", required: true);

        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (FormatException ex) { return ValidationError("STEP_SCENE_ARGUMENT_INVALID", ex.Message); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            string path = Parse(arguments);
            UPilotEditorAutomationService.RequireMutationAllowed();
            var evidence = new SceneSetActiveCheckpoint { scenePath = path, intent = true,
                before = UPilotSceneService.BuildSceneInfo(SceneManager.GetActiveScene()) };
            if (AcceptedExecution)
            {
                var target = SceneManager.GetSceneByPath(path);
                if (!target.IsValid() || !target.isLoaded) throw new FlowStepException("STEP_SCENE_NOT_LOADED", "The exact scene is not loaded.");
                var intent = new SceneSetActivePhaseIntent { sceneGuid = EditorStepOperations.FreezeSceneGuid(path),
                    sceneHandle = Convert.ToString((object)target.handle, CultureInfo.InvariantCulture), evidenceJson = JsonUtility.ToJson(evidence) };
                SaveCheckpoint(runId, instanceId, intent.evidenceJson);
                ProposePhase(runId, instanceId, "activeScene", "editor.scene.setActive", JsonUtility.ToJson(intent)); return;
            }
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            try { evidence.observed = UPilotSceneService.SetActiveScene(path); }
            catch (Exception ex) { throw new FlowStepException("STEP_SCENE_SET_ACTIVE_FAILED", "Scene activation failed.", ex); }
            evidence.confirmed = evidence.observed.isLoaded && evidence.observed.isActive
                && string.Equals(evidence.observed.scenePath, path, StringComparison.Ordinal);
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            if (!evidence.confirmed)
                throw new FlowStepException("STEP_SCENE_SET_ACTIVE_FAILED", "Active-scene readback did not match the requested scene.");
            Succeed();
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "editor.scene.setActive");
            var intent = JsonUtility.FromJson<SceneSetActivePhaseIntent>(phase.PayloadJson);
            var evidence = JsonUtility.FromJson<SceneSetActiveCheckpoint>(intent.evidenceJson);
            EditorStepOperations.RequireSceneIdentity(evidence.scenePath, intent.sceneGuid);
            var target = SceneManager.GetSceneByPath(evidence.scenePath);
            if (!target.IsValid() || !target.isLoaded || Convert.ToString((object)target.handle, CultureInfo.InvariantCulture) != intent.sceneHandle)
                throw new FlowStepException("STEP_SCENE_IDENTITY_CHANGED", "The original loaded scene no longer exists.");
            UPilotEditorAutomationService.RequireMutationAllowed();
            evidence.observed = UPilotSceneService.SetActiveScene(evidence.scenePath);
            evidence.confirmed = evidence.observed.isLoaded && evidence.observed.isActive && evidence.observed.scenePath == evidence.scenePath;
            SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(evidence));
            if (!evidence.confirmed) throw new FlowStepException("STEP_SCENE_SET_ACTIVE_FAILED", "Frozen active-scene readback did not match.");
            Succeed();
        }
        public FlowStepMetadata DescribeMetadata() => new FlowStepMetadata
        {
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"scenePath\":{\"type\":\"string\"}},\"required\":[\"scenePath\"],\"additionalProperties\":false}",
            allowedModes = new[] { "edit", "play", "pause" },
            requirements = new[] { "authoritativeEditor", "writeAccess" }, resourceClaims = new[] { "activeScene" },
            completionKind = "observedResult", recoverySupport = "unsupported",
            inputSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
        };
    }
}
