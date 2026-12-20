using System;
using UnityEditor;
using UnityEngine;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot.Flow
{
    internal static class EditorStepOperations
    {
        internal static string SceneArgument(string json)
        {
            var root = FlowStepJsonCodec.ParseObject(json);
            var path = FlowSchemaApi.Property(root, "scenePath");
            if (path == null) return "";
            FlowStepJsonCodec.RequireType(path, "string");
            return path.Value;
        }
        internal static string ValidateScene(string path, bool optional)
        {
            if (optional && path == "") return "{\"ok\":true}";
            if (string.IsNullOrEmpty(path) || !(path.StartsWith("Assets/", StringComparison.Ordinal)
                    || path.StartsWith("Packages/", StringComparison.Ordinal) && UnityEditor.PackageManager.PackageInfo.FindForAssetPath(path) != null)
                || !path.EndsWith(".unity", StringComparison.Ordinal) || path.Contains("..") || path.Contains("\\")
                || AssetDatabase.LoadAssetAtPath<SceneAsset>(path) == null)
                return FlowStepJsonCodec.ValidationErrorJson("STEP_SCENE_INVALID", "Expected an existing Assets/ or registered Packages/ scene.");
            return "{\"ok\":true}";
        }
        [Serializable] private sealed class SceneSettings
        {
            public string unsavedScenePolicy = "block";
            public UPilotAutomationAuthorizationConfig agentAuthorization = new UPilotAutomationAuthorizationConfig();
        }
        internal static void FreezeScenePolicy(EditorModePhaseState state, string contextJson, bool accepted)
        {
            if (!accepted)
            {
                var current = UPilotUserPreferences.Current;
                state.unsavedScenePolicy = current.UnsavedScenePolicy;
                state.scenePolicyAuthorization = current.AgentAuthorization;
                return;
            }
            var settings = FlowStepJsonCodec.ParseObject(contextJson).Element("executionSettings");
            if (settings == null) return; // Historical acceptance retains block; never adopts today's policy.
            var captured = JsonUtility.FromJson<SceneSettings>(FlowStepJsonCodec.WriteJson(
                new System.Xml.Linq.XElement("root", settings.Attributes(), settings.Nodes())));
            state.unsavedScenePolicy = UPilotUserSettings.NormalizeUnsavedScenePolicyStrict(captured.unsavedScenePolicy);
            state.scenePolicyAuthorization = captured.agentAuthorization.Clone();
        }
        internal static void Prepare(EditorModePhaseState state)
        {
            var result = UPilotSceneService.PrepareForAutomation(state.unsavedScenePolicy, state.scenePolicyAuthorization);
            if (!result.prepared) throw new FlowStepException("STEP_SCENE_UNSAVED", "Save scene changes before running this plan.");
        }
        internal static bool Stable => FlowRuntimeState.CanContinueFlow();
        internal static void Open(string path, EditorModePhaseState state)
        {
            CheckOpen(path);
            Prepare(state);
            EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
        }
        internal static void CheckOpen(string path)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                throw new FlowStepException("STEP_EDIT_MODE_REQUIRED", "Opening a scene requires EditMode.");
            var validation = FlowStepJsonCodec.Validation(ValidateScene(path, false));
            if (!validation.ok) throw new FlowStepException("STEP_SCENE_INVALID", "Invalid scene path.");
        }
        internal static bool IsOpen(string path) => SceneManager.GetActiveScene().path == path
            && SceneManager.GetActiveScene().isLoaded;
        internal static bool Requested(string contextJson)
        {
            var root = FlowStepJsonCodec.ParseObject(FlowStepContextJson.Checkpoint(contextJson));
            var requested = root.Element("requested");
            return (string)requested?.Attribute("type") == "boolean" && requested.Value == "true";
        }
        internal static string FreezeSceneGuid(string path)
        {
            if (path == "") return "";
            var validation = FlowStepJsonCodec.Validation(ValidateScene(path, false));
            if (!validation.ok) throw new FlowStepException("STEP_SCENE_INVALID", "Invalid scene path.");
            var guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
            if (string.IsNullOrEmpty(guid)) throw new FlowStepException("STEP_SCENE_IDENTITY_UNKNOWN", "Scene GUID is unavailable.");
            return guid;
        }
        internal static void RequireSceneIdentity(string path, string guid)
        {
            if (FreezeSceneGuid(path) != guid || (path != "" && AssetDatabase.GUIDToAssetPath(guid) != path))
                throw new FlowStepException("STEP_SCENE_IDENTITY_CHANGED", "The accepted scene identity changed before dispatch.");
        }
        internal static void Mode(bool play)
        {
            UPilotPlayModeTransitions.RegisterIntent("upilot", play ? "play" : "edit",
                operationId: FlowStepServices.Current.CallbackOperationId, toolName: "automation.step");
            EditorApplication.isPlaying = play;
        }
    }
}
