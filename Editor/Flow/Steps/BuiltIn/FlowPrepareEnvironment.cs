using System;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot.Flow
{
    [InitializeOnLoad]
    internal static class FlowPrepareEnvironment
    {
        private const string LaunchKey = "UPilot.Flow.Prepare.LaunchScene";
        static FlowPrepareEnvironment()
        {
            EditorApplication.playModeStateChanged += state => {
                if (state == PlayModeStateChange.ExitingEditMode)
                    SessionState.SetString(LaunchKey, EditorSceneManager.playModeStartScene != null
                        ? AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene) : SceneManager.GetActiveScene().path);
                if (state == PlayModeStateChange.EnteredEditMode) SessionState.EraseString(LaunchKey);
            };
        }
        internal static FlowArgumentSchema SceneSchema => new FlowArgumentSchema().String("scenePath", "");
        internal static FlowStepMetadata SceneMetadata() => new() { argumentEncoding = "json",
            argumentSchema = SceneSchema.ToJson(), inputSchema = SceneSchema.ToJson(), supportsBoundInputs = true };
        internal static string SceneArgument(string arguments, string inputs) => FlowArgumentReader.Merge(arguments, inputs, SceneSchema).String("scenePath");
        internal static FlowArgumentValidationResult ValidateSceneArguments(FlowArgumentValidationRequest request, bool optional)
        {
            try
            {
                SceneSchema.Read(request.argumentsJson);
                string path = SceneArgument(request.argumentsJson, request.resolvedInputsJson);
                var deferred = request.unresolvedInputNames ?? Array.Empty<string>();
                if (deferred.Any(name => name != "scenePath")) throw new FormatException("Unknown scene binding.");
                if (request.schemaOnly || deferred.Length > 0) return new FlowArgumentValidationResult { ok = true, deferredFields = deferred };
                var result = FlowStepJsonCodec.Validation(EditorStepOperations.ValidateScene(path, optional));
                return new FlowArgumentValidationResult { ok = result.ok, diagnostics = result.ok ? Array.Empty<FlowDiagnostic>()
                    : new[] { new FlowDiagnostic { code = "STEP_SCENE_INVALID", argumentPath = "scenePath", message = "Expected an existing project scene.", stage = "argumentBusiness" } } };
            }
            catch (FormatException error) { return new FlowArgumentValidationResult { ok = false, exception = error,
                diagnostics = new[] { new FlowDiagnostic { code = "STEP_SCENE_INVALID", argumentPath = "scenePath", message = error.Message, stage = "argumentSchema" } } }; }
        }
        internal static bool Edit(FlowPrepareContext context)
        {
            string scene = context.Arguments.String("scenePath");
            return EditorStepOperations.Stable && !EditorApplication.isPlayingOrWillChangePlaymode
                && (scene == "" || SceneManager.sceneCount == 1 && EditorStepOperations.IsOpen(scene));
        }
        internal static bool Play(FlowPrepareContext context)
        {
            string scene = context.Arguments.String("scenePath");
            return EditorStepOperations.Stable && EditorApplication.isPlaying && !EditorApplication.isPaused
                && (scene == "" || SessionState.GetString(LaunchKey, "") == scene);
        }
    }
}
