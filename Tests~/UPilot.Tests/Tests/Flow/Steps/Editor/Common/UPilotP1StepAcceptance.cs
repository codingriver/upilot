#if UNITY_EDITOR && UPILOT
using System;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Acceptance
{
    // Only owns fixture inputs, persisted-content assertions and fixture cleanup.
    // All seven production operations are ordinary built-in Steps in p1-shared.job.json.
    public static class UPilotP1StepAcceptance
    {
        private const string Prefix = "CodingRiver.UPilot.Acceptance.P1.";
        internal static string Root(string token) => "Assets/UPilotTestWorkspace/p1-" + token;
        internal static string ScenePath(string token) => Root(token) + "/fixture.unity";
        internal static string PrefabPath(string token) => Root(token) + "/fixture.prefab";

        [Serializable] internal sealed class State
        {
            public string runId, token, rootGuid, sceneGuid, prefabGuid, originalScene, ownedScene;
            public ulong[] selection;
            public ulong activeSelection;
            public bool rootIntent;
        }

        internal static void ValidateToken(string token)
        {
            if (token == null || token.Length != 32 || token.Any(c => !Uri.IsHexDigit(c)))
                throw new FormatException("Expected one 32-character fixture token.");
        }
        private static void Save(State state) => SessionState.SetString(Prefix + state.token, JsonUtility.ToJson(state));
        private static State Read(string runId, string token, bool allowMissing = false)
        {
            ValidateToken(token);
            string json = SessionState.GetString(Prefix + token, "");
            if (json == "" && allowMissing) return null;
            var state = json == "" ? null : JsonUtility.FromJson<State>(json);
            if (state == null || state.runId != runId || state.token != token || string.IsNullOrEmpty(runId))
                throw new InvalidOperationException("The original P1 fixture ownership is unavailable.");
            return state;
        }
        private static Scene FindScene(string identity) => Enumerable.Range(0, SceneManager.sceneCount)
            .Select(SceneManager.GetSceneAt).FirstOrDefault(s => FlowTargetService.SceneId(s) == identity);
        private static void RestoreActive(State state)
        {
            var original = FindScene(state.originalScene);
            if (!original.IsValid() || !original.isLoaded)
                throw new InvalidOperationException("The original active scene is unavailable.");
            if (SceneManager.GetActiveScene() != original) SceneManager.SetActiveScene(original);
            if (SceneManager.GetActiveScene() != original)
                throw new InvalidOperationException("The original active scene could not be restored.");
        }
        internal static void Prepare(string runId, string token)
        {
            AcceptanceWorkspace.Ensure();
            ValidateToken(token);
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPaused
                || StageUtility.GetCurrentStageHandle() != StageUtility.GetMainStageHandle())
                throw new InvalidOperationException("P1 acceptance requires stable main-stage EditMode.");
            if (string.IsNullOrEmpty(runId) || SessionState.GetString(Prefix + token, "") != ""
                || !AssetDatabase.IsValidFolder("Assets/UPilotTestWorkspace")
                || AssetDatabase.LoadMainAssetAtPath(Root(token)) != null)
                throw new InvalidOperationException("P1 acceptance requires a fresh owned fixture path.");
            for (int i = 0; i < SceneManager.sceneCount; i++)
                if (string.IsNullOrEmpty(SceneManager.GetSceneAt(i).path))
                    throw new InvalidOperationException("The formal fixture requires named scenes; it never saves or replaces an untitled user scene.");
            var state = new State { runId = runId, token = token,
                originalScene = FlowTargetService.SceneId(SceneManager.GetActiveScene()),
                selection = Selection.objects.Select(UPilotEntityIds.ToWireId).ToArray(),
                activeSelection = UPilotEntityIds.ToWireId(Selection.activeObject), rootIntent = true };
            Save(state);
            state.rootGuid = AssetDatabase.CreateFolder("Assets/UPilotTestWorkspace", "p1-" + token);
            Save(state);
            if (string.IsNullOrEmpty(state.rootGuid) || AssetDatabase.GUIDToAssetPath(state.rootGuid) != Root(token))
                throw new InvalidOperationException("Fixture root creation was not confirmed.");
            var owned = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            state.ownedScene = FlowTargetService.SceneId(owned); Save(state);
            if (!EditorSceneManager.SaveScene(owned, ScenePath(token)))
                throw new InvalidOperationException("Fixture scene preparation failed.");
            state.sceneGuid = AssetDatabase.AssetPathToGUID(ScenePath(token)); Save(state);
            if (SceneManager.GetActiveScene() != owned) SceneManager.SetActiveScene(owned);
            if (SceneManager.GetActiveScene() != owned) throw new InvalidOperationException("The owned scene could not be activated.");
            var source = new GameObject("P1Prefab");
            try
            {
                SceneManager.MoveGameObjectToScene(source, owned);
                if (PrefabUtility.SaveAsPrefabAsset(source, PrefabPath(token)) == null)
                    throw new InvalidOperationException("Fixture prefab preparation failed.");
                state.prefabGuid = AssetDatabase.AssetPathToGUID(PrefabPath(token)); Save(state);
            }
            finally { if (source != null) Object.DestroyImmediate(source); }
            RestoreActive(state);
        }
        internal static string VerifySaved(string runId, string token)
        {
            var state = Read(runId, token);
            if (AssetDatabase.AssetPathToGUID(ScenePath(token)) != state.sceneGuid
                || AssetDatabase.AssetPathToGUID(PrefabPath(token)) != state.prefabGuid)
                throw new InvalidOperationException("Fixture asset identity changed.");
            // Reopen the actual saved asset in an isolated preview scene, not the live scene.
            var preview = EditorSceneManager.OpenPreviewScene(ScenePath(token));
            try
            {
                var roots = preview.GetRootGameObjects();
                var created = roots.SingleOrDefault(go => go.name == "P1Object");
                var prefab = roots.SingleOrDefault(go => PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go) == PrefabPath(token));
                if (roots.Length != 2 || created == null || created.GetComponents<BoxCollider>().Length != 1
                    || prefab == null || PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(prefab) != PrefabPath(token)
                    || !AssetDatabase.IsValidFolder(Root(token) + "/generated"))
                    throw new InvalidOperationException("The saved scene/folder content did not match the actual Step operations.");
                return JsonUtility.ToJson(new SavedEvidence { scenePath = ScenePath(token), sceneGuid = state.sceneGuid,
                    rootCount = roots.Length, colliderCount = created.GetComponents<BoxCollider>().Length,
                    prefabPath = PrefabPath(token), readFromSavedScene = true });
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(preview);
                if (preview.IsValid() && preview.isLoaded)
                    throw new InvalidOperationException("The saved-content preview scene remains open.");
            }
        }
        [Serializable] private sealed class SavedEvidence
        {
            public string scenePath, sceneGuid, prefabPath;
            public int rootCount, colliderCount;
            public bool readFromSavedScene;
        }
        internal static void Cleanup(string runId, string token)
        {
            var state = Read(runId, token, true); if (state == null) return;
            RestoreActive(state);
            var selected = state.selection.Select(id => UPilotEntityIds.ObjectFromWireId(id)).ToArray();
            var active = UPilotEntityIds.ObjectFromWireId(state.activeSelection);
            if (selected.Any(o => o == null) || state.activeSelection != 0 && active == null)
                throw new InvalidOperationException("An original selected object disappeared; restoration is unverified.");
            Selection.objects = selected; Selection.activeObject = active;
            if (!Selection.objects.Select(UPilotEntityIds.ToWireId).OrderBy(id => id).SequenceEqual(state.selection.OrderBy(id => id))
                || Selection.activeObject != active)
                throw new InvalidOperationException("Selection restoration was not verified.");
            if (!string.IsNullOrEmpty(state.ownedScene))
            {
                var owned = FindScene(state.ownedScene);
                if (owned.IsValid() && owned.isLoaded
                    && (owned.path != ScenePath(token) && owned.path != "" || !EditorSceneManager.CloseScene(owned, true)))
                    throw new InvalidOperationException("The original owned scene could not be released.");
            }
            if (state.rootIntent)
            {
                if (string.IsNullOrEmpty(state.rootGuid))
                    throw new InvalidOperationException("Fixture root creation has no identity receipt; cleanup is unknown.");
                string actual = AssetDatabase.GUIDToAssetPath(state.rootGuid);
                if (actual != Root(token) || !AssetDatabase.DeleteAsset(actual)
                    || AssetDatabase.IsValidFolder(actual) || AssetDatabase.LoadMainAssetAtPath(actual) != null
                    || System.IO.Directory.Exists(System.IO.Path.Combine(Application.dataPath, "..", actual))
                    || System.IO.File.Exists(System.IO.Path.Combine(Application.dataPath, "..", actual + ".meta")))
                    throw new InvalidOperationException("The owned fixture assets could not be verified as released.");
            }
            SessionState.EraseString(Prefix + token);
        }
    }

    public abstract class P1FixtureStep : AcceptanceCommittedStepBase
    {
        protected override string ValidateArgument(string runId, string instanceId, string contextJson, string arguments)
        {
            try { UPilotP1StepAcceptance.ValidateToken(arguments); return ValidationOk(); }
            catch (FormatException e) { return ValidationError("ACCEPTANCE_P1_ARGUMENT_INVALID", e.Message); }
        }
    }
    [FlowStep("acceptance.p1_prepare", Subtitle = "准备基础资源操作验收", Description = "为基础资源操作步骤准备属于本次运行的场景和预制体输入。")]
    public sealed class P1PrepareStep : P1FixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        { UPilotP1StepAcceptance.Prepare(runId, arguments); Succeed(); }
    }
    [FlowStep("acceptance.p1_saved_content", Subtitle = "验证资源保存内容", Description = "在预览场景中读取已保存场景，验证实际持久化内容。")]
    public sealed class P1SavedContentStep : P1FixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            WriteJsonArtifact(runId, instanceId, "p1-saved-content", "saved-content.json", UPilotP1StepAcceptance.VerifySaved(runId, arguments));
            Succeed();
        }
    }
    [FlowStep("acceptance.p1_cleanup", Subtitle = "清理基础资源操作验收", Description = "恢复原始场景和选择状态，并验证本次运行拥有的夹具资源已移除。")]
    public sealed class P1CleanupStep : P1FixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        { UPilotP1StepAcceptance.Cleanup(runId, arguments); Succeed(); }
    }
}
#endif
