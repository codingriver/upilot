#if UNITY_EDITOR && UPILOT
using System;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Acceptance
{
    // Owns only fixture setup, business assertions and explicit fixture cleanup.
    public static class UPilotP2P3StepAcceptance
    {
        private const string Prefix = "CodingRiver.UPilot.Acceptance.P2P3.";
        internal const string ShaderName = "Hidden/UPilot/SnapshotDepth";
        internal static string Root(string token) => "Assets/UPilotTestWorkspace/p2p3-" + token;
        private static string ScenePath(string token) => Root(token) + "/fixture.unity";
        private static string MaterialPath(string token) => Root(token) + "/created.mat";
        private static string PrefabPath(string token) => Root(token) + "/created.prefab";
        private static string Absolute(string path) => Path.GetFullPath(Path.Combine(Application.dataPath, "..", path));
        [Serializable] private sealed class State
        {
            public string runId, token, rootGuid, sceneGuid, ownedScene, originalActive, canaryGuid;
            public string[] originalScenes;
            public ulong[] selection;
            public ulong activeSelection;
        }
        [Serializable] private sealed class DirtyInventory { public DirtyItem[] assets; }
        [Serializable] private sealed class DirtyItem { public bool blocking; public string path, type; }
        [Serializable] private sealed class Evidence
        {
            public string rootPath, materialPath, materialGuid, prefabPath, prefabGuid, shaderPath;
            public ulong sourceId, duplicateId;
            public int rootCount, materialSlots;
            public bool rendererReferenceVerified, prefabReferenceVerified, originalStateRestored, fixtureRemoved;
        }
        // An unrelated dirty material inside the fixture proves that creating the target assets never saves the whole project.
        private static string CanaryPath(string token) => Root(token) + "/unsaved-canary.mat";
        private static Material RequireCanary(State state)
        {
            string path = CanaryPath(state.token);
            var canary = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (string.IsNullOrEmpty(state.canaryGuid) || GuidAt(path) != state.canaryGuid || canary == null)
                throw new InvalidOperationException("Scoped-save canary identity changed.");
            return canary;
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
                throw new InvalidOperationException("The original P2P3 fixture ownership is unavailable.");
            return state;
        }
        private static string[] SceneSnapshot() => Enumerable.Range(0, SceneManager.sceneCount)
            .Select(SceneManager.GetSceneAt)
            .Select(s => FlowTargetService.SceneId(s) + "|" + s.path + "|" + s.isLoaded + "|" + s.isDirty + "|" + s.rootCount).ToArray();
        private static Scene FindScene(string identity) => Enumerable.Range(0, SceneManager.sceneCount)
            .Select(SceneManager.GetSceneAt).FirstOrDefault(s => FlowTargetService.SceneId(s) == identity);
        internal static void Prepare(string runId, string token)
        {
            AcceptanceWorkspace.Ensure();
            ValidateToken(token);
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPaused
                || EditorApplication.isCompiling || EditorApplication.isUpdating
                || StageUtility.GetCurrentStageHandle() != StageUtility.GetMainStageHandle())
                throw new InvalidOperationException("P2P3 acceptance requires stable main-stage EditMode.");
            if (string.IsNullOrEmpty(runId) || SessionState.GetString(Prefix + token, "") != ""
                || !AssetDatabase.IsValidFolder("Assets/UPilotTestWorkspace")
                || Directory.Exists(Absolute(Root(token))) || File.Exists(Absolute(Root(token) + ".meta"))
                || AssetDatabase.LoadMainAssetAtPath(Root(token)) != null)
                throw new InvalidOperationException("P2P3 acceptance requires a fresh owned fixture path.");
            if (Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).Any(s => string.IsNullOrEmpty(s.path)))
                throw new InvalidOperationException("Formal acceptance requires named original scenes; it will not save or replace untitled user scenes.");
            var dirty = JsonUtility.FromJson<DirtyInventory>(UPilotP2StepAcceptance.InspectDirtyPersistentAssetsJson());
            if (dirty?.assets == null) throw new InvalidOperationException("Dirty-asset observation is unavailable.");
            var blocking = dirty.assets.Where(item => item.blocking).ToArray();
            if (blocking.Length != 0)
                throw new InvalidOperationException("Unrelated dirty assets block fixture preparation: "
                    + string.Join("; ", blocking.Take(12).Select(item => item.path + " (" + item.type + ")")));
            var shader = Shader.Find(ShaderName);
            if (shader == null || !AssetDatabase.GetAssetPath(shader).EndsWith("/UPilotSnapshotDepth.shader", StringComparison.Ordinal))
                throw new InvalidOperationException("The existing UPilot snapshot shader is unavailable.");
            var state = new State { runId = runId, token = token, originalScenes = SceneSnapshot(),
                originalActive = FlowTargetService.SceneId(SceneManager.GetActiveScene()),
                selection = Selection.objects.Select(UPilotEntityIds.ToWireId).ToArray(),
                activeSelection = UPilotEntityIds.ToWireId(Selection.activeObject) };
            Save(state);
            state.rootGuid = AssetDatabase.CreateFolder("Assets/UPilotTestWorkspace", "p2p3-" + token);
            Save(state);
            if (string.IsNullOrEmpty(state.rootGuid) || GuidAt(Root(token)) != state.rootGuid)
                throw new InvalidOperationException("The fixture directory identity was not confirmed.");
            var owned = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            state.ownedScene = FlowTargetService.SceneId(owned); Save(state);
            if (!EditorSceneManager.SaveScene(owned, ScenePath(token)))
                throw new InvalidOperationException("The owned fixture scene was not saved.");
            state.sceneGuid = GuidAt(ScenePath(token)); Save(state);
            var canary = new Material(shader);
            try
            {
                AssetDatabase.CreateAsset(canary, CanaryPath(token));
                state.canaryGuid = GuidAt(CanaryPath(token)); Save(state);
                AssetDatabase.SaveAssetIfDirty(canary);
                RequireCanary(state).renderQueue = 3107; EditorUtility.SetDirty(canary);
            }
            finally { if (canary != null && !EditorUtility.IsPersistent(canary)) Object.DestroyImmediate(canary); }
            RestoreActive(state);
        }
        private static void RestoreActive(State state)
        {
            var original = FindScene(state.originalActive);
            if (!original.IsValid() || !original.isLoaded) throw new InvalidOperationException("The original active scene is unavailable.");
            if (SceneManager.GetActiveScene() != original) SceneManager.SetActiveScene(original);
            if (SceneManager.GetActiveScene() != original) throw new InvalidOperationException("Active-scene restoration was not confirmed.");
        }
        internal static string Verify(string runId, string token)
        {
            var state = Read(runId, token);
            var canary = RequireCanary(state);
            if (!EditorUtility.IsDirty(canary) || canary.renderQueue != 3107)
                throw new InvalidOperationException("An unrelated pending material edit was lost or saved by a scoped resource Step.");
            var scene = FindScene(state.ownedScene);
            if (!scene.IsValid() || !scene.isLoaded || scene.path != ScenePath(token) || GuidAt(scene.path) != state.sceneGuid)
                throw new InvalidOperationException("The original owned scene identity changed.");
            var roots = scene.GetRootGameObjects();
            var source = roots.SingleOrDefault(o => o.name == "P2P3Source");
            var duplicate = roots.SingleOrDefault(o => o.name == "P2P3Modified");
            var material = AssetDatabase.LoadAssetAtPath<Material>(MaterialPath(token));
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath(token));
            if (roots.Length != 2 || source == null || duplicate == null || source == duplicate
                || duplicate.tag != "Untagged" || duplicate.layer != 2 || duplicate.isStatic
                || material == null || material.shader == null || material.shader.name != ShaderName
                || prefab == null || !File.Exists(Absolute(PrefabPath(token))))
                throw new InvalidOperationException("The eight built-in Step operations did not produce the expected owned objects and assets.");
            var renderer = duplicate.GetComponent<Renderer>();
            var prefabRenderer = prefab.GetComponent<Renderer>();
            if (renderer == null || renderer.sharedMaterials.Length != 1 || renderer.sharedMaterials[0] != material
                || prefabRenderer == null || prefabRenderer.sharedMaterials.Length != 1 || prefabRenderer.sharedMaterials[0] != material)
                throw new InvalidOperationException("Actual live and saved Prefab renderer references do not match the created material.");
            return JsonUtility.ToJson(new Evidence { rootPath = Root(token), materialPath = MaterialPath(token),
                materialGuid = GuidAt(MaterialPath(token)), prefabPath = PrefabPath(token), prefabGuid = GuidAt(PrefabPath(token)),
                shaderPath = AssetDatabase.GetAssetPath(material.shader), sourceId = UPilotEntityIds.ToWireId(source),
                duplicateId = UPilotEntityIds.ToWireId(duplicate), rootCount = roots.Length, materialSlots = renderer.sharedMaterials.Length,
                rendererReferenceVerified = true, prefabReferenceVerified = true });
        }
        internal static string Cleanup(string runId, string token)
        {
            var state = Read(runId, token, true);
            if (state == null) return "{\"fixtureNotDispatched\":true}";
            RestoreActive(state);
            var owned = FindScene(state.ownedScene);
            if (owned.IsValid() && owned.isLoaded)
            {
                if (owned.path != ScenePath(token) || GuidAt(owned.path) != state.sceneGuid || owned.rootCount != 0)
                    throw new InvalidOperationException("Built-in Finally has not released its exact objects or the owned scene identity changed.");
                if (!EditorSceneManager.CloseScene(owned, true))
                    throw new InvalidOperationException("The owned fixture scene could not be released.");
            }
            if (string.IsNullOrEmpty(state.rootGuid) || GuidAt(Root(token)) != state.rootGuid)
                throw new InvalidOperationException("Fixture root identity is unknown or changed.");
            if (!string.IsNullOrEmpty(state.canaryGuid))
            {
                RequireCanary(state);
                if (!AssetDatabase.DeleteAsset(CanaryPath(token))) throw new InvalidOperationException("Could not remove the original scoped-save canary.");
            }
            if (Directory.GetFileSystemEntries(Absolute(Root(token)))
                .Any(path => path != Absolute(ScenePath(token)) && path != Absolute(ScenePath(token) + ".meta")))
                throw new InvalidOperationException("Built-in Finally has not removed its owned assets; fixture cleanup will not replace it.");
            if (string.IsNullOrEmpty(state.sceneGuid) || GuidAt(ScenePath(token)) != state.sceneGuid
                || !AssetDatabase.DeleteAsset(ScenePath(token)) || File.Exists(Absolute(ScenePath(token)))
                || File.Exists(Absolute(ScenePath(token) + ".meta")))
                throw new InvalidOperationException("The owned fixture scene asset could not be verified as removed.");
            if (Directory.GetFileSystemEntries(Absolute(Root(token))).Length != 0
                || !AssetDatabase.DeleteAsset(Root(token)) || Directory.Exists(Absolute(Root(token)))
                || File.Exists(Absolute(Root(token) + ".meta")))
                throw new InvalidOperationException("The empty owned fixture directory could not be verified as removed.");
            var selected = state.selection.Select(UPilotEntityIds.ObjectFromWireId).ToArray();
            var active = UPilotEntityIds.ObjectFromWireId(state.activeSelection);
            if (selected.Any(o => o == null) || state.activeSelection != 0 && active == null)
                throw new InvalidOperationException("An original selected object disappeared.");
            Selection.objects = selected; Selection.activeObject = active;
            if (!SceneSnapshot().SequenceEqual(state.originalScenes)
                || FlowTargetService.SceneId(SceneManager.GetActiveScene()) != state.originalActive
                || !Selection.objects.Select(UPilotEntityIds.ToWireId).OrderBy(id => id).SequenceEqual(state.selection.OrderBy(id => id))
                || UPilotEntityIds.ToWireId(Selection.activeObject) != state.activeSelection)
                throw new InvalidOperationException("Original scene and selection restoration was not verified.");
            SessionState.EraseString(Prefix + token);
            return JsonUtility.ToJson(new Evidence { rootPath = Root(token), originalStateRestored = true, fixtureRemoved = true });
        }
        private static string GuidAt(string path) => AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
    }
    public abstract class P2P3FixtureStep : AcceptanceCommittedStepBase
    {
        protected override string ValidateArgument(string runId, string instanceId, string contextJson, string arguments)
        {
            try { UPilotP2P3StepAcceptance.ValidateToken(arguments); return ValidationOk(); }
            catch (FormatException e) { return ValidationError("ACCEPTANCE_P2P3_ARGUMENT_INVALID", e.Message); }
        }
    }
    [FlowStep("acceptance.p2p3_prepare", Subtitle = "准备资源操作与查询验收", Description = "仅为八个共享接口步骤准备自有空场景和目录。")]
    public sealed class P2P3PrepareStep : P2P3FixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        { UPilotP2P3StepAcceptance.Prepare(runId, arguments); Succeed(); }
    }
    [FlowStep("acceptance.p2p3_verify", Subtitle = "验证资源操作与查询结果", Description = "验证内置步骤产生的实际运行中及已保存的 Prefab 材质引用。")]
    public sealed class P2P3VerifyStep : P2P3FixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            WriteJsonArtifact(runId, instanceId, "p2p3-business-content", "business-content.json", UPilotP2P3StepAcceptance.Verify(runId, arguments));
            Succeed();
        }
    }
    [FlowStep("acceptance.p2p3_cleanup", Subtitle = "清理资源操作与查询验收", Description = "仅释放自有夹具输入，并验证原始场景和选择状态已恢复。")]
    public sealed class P2P3CleanupStep : P2P3FixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            WriteJsonArtifact(runId, instanceId, "p2p3-fixture-cleanup", "fixture-cleanup.json", UPilotP2P3StepAcceptance.Cleanup(runId, arguments));
            Succeed();
        }
    }
}
#endif
