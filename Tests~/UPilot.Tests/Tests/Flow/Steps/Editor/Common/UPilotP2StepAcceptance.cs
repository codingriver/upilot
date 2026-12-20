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
    // Fixture setup and business evidence only; the job calls production asset Steps.
    public static class UPilotP2StepAcceptance
    {
        private const string Prefix = "CodingRiver.UPilot.Acceptance.P2.";
        private const int Queue = 2457;
        internal static string Root(string token) => "Assets/UPilotTestWorkspace/p2-" + token;
        private static string Source(string token) => Root(token) + "/source.mat";
        private static string Absolute(string path) => Path.GetFullPath(Path.Combine(Application.dataPath, "..", path));
        [Serializable] internal sealed class State
        {
            public string runId, token, rootGuid, sourceGuid, activeScene;
            public string[] scenes;
            public ulong[] selection;
            public ulong activeSelection;
        }
        [Serializable] private sealed class Evidence
        {
            public string rootPath, sourcePath, sourceGuid;
            public int renderQueue;
            public bool sceneAndSelectionUnchanged, fixtureRemoved;
        }
        [Serializable] private sealed class DirtyAssetInventory
        {
            public DirtyAsset[] assets;
        }
        [Serializable] private sealed class DirtyAsset
        {
            public string path, type, name, guid, hideFlags, openForEditMessage, importerType, reason;
            public ulong instanceId;
            public bool mainAsset, subAsset, openForEdit, native, foreign, importerDirty, blocking;
        }
        private static DirtyAsset[] ObserveDirtyPersistentAssets()
        {
            return Resources.FindObjectsOfTypeAll<Object>()
                .Where(o => EditorUtility.IsPersistent(o) && EditorUtility.IsDirty(o))
                .Select(o =>
                {
                    var path = AssetDatabase.GetAssetPath(o);
                    var editable = AssetDatabase.IsOpenForEdit(path, out var message, StatusQueryOptions.UseCachedIfPossible);
                    var item = new DirtyAsset { path = path, type = o.GetType().FullName, name = o.name,
                        instanceId = UPilotEntityIds.ToWireId(o),
                        guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets),
                        hideFlags = o.hideFlags.ToString(), mainAsset = AssetDatabase.IsMainAsset(o),
                        subAsset = AssetDatabase.IsSubAsset(o), openForEdit = editable, openForEditMessage = message,
                        native = AssetDatabase.IsNativeAsset(o), foreign = AssetDatabase.IsForeignAsset(o),
                        blocking = true, reason = "Dirty persistent asset requires explicit handling." };
                    if (path == "Library/unity default resources" || path == "Library/unity editor resources"
                        || path == "Resources/unity_builtin_extra")
                    {
                        item.blocking = false;
                        item.reason = "Unity built-in virtual resource; not a project asset saved by SaveAssets.";
                    }
                    else if (o.GetType() == typeof(Object) && string.IsNullOrEmpty(item.path) && string.IsNullOrEmpty(item.guid)
                        && !item.mainAsset && !item.subAsset && !item.native && !item.foreign)
                    {
                        // An opaque Unity placeholder with no AssetDatabase file is not a destination of
                        // Flow's scoped writes. Keep real dirty files, importers and unknown types blocking.
                        item.blocking = false;
                        item.reason = "No disk-backed asset identity; scoped transfer/creation never calls global SaveAssets.";
                    }
                    else if (item.type == "UnityEditor.SceneVisibilityState"
                        && o.GetType().Assembly == typeof(Editor).Assembly
                        && string.IsNullOrEmpty(item.path) && string.IsNullOrEmpty(item.guid)
                        && !item.mainAsset && !item.subAsset && !item.native && !item.foreign)
                    {
                        item.blocking = false;
                        item.reason = "Unity Editor scene visibility state without an AssetDatabase asset identity.";
                    }
                    else if (o is Shader && item.foreign && !item.native
                        && (path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal)))
                    {
                        var importer = AssetImporter.GetAtPath(path);
                        if (importer != null)
                        {
                            item.importerType = importer.GetType().FullName;
                            item.importerDirty = EditorUtility.IsDirty(importer);
                            if (!item.importerDirty)
                            {
                                item.blocking = false;
                                item.reason = "Imported Shader cache with a clean source importer; serialized import representation is in Library.";
                            }
                        }
                    }
                    return item;
                }).ToArray();
        }
        public static string InspectDirtyPersistentAssetsJson() =>
            JsonUtility.ToJson(new DirtyAssetInventory { assets = ObserveDirtyPersistentAssets() });
        internal static void ValidateToken(string token)
        {
            if (token == null || token.Length != 32 || token.Any(c => !Uri.IsHexDigit(c)))
                throw new FormatException("Expected one 32-character fixture token.");
        }
        private static void Save(State state) => SessionState.SetString(Prefix + state.token, JsonUtility.ToJson(state));
        private static State Read(string runId, string token)
        {
            ValidateToken(token);
            var json = SessionState.GetString(Prefix + token, "");
            if (json == "") return null;
            var state = JsonUtility.FromJson<State>(json);
            if (state == null || state.runId != runId || state.token != token || string.IsNullOrEmpty(runId))
                throw new InvalidOperationException("The original P2 fixture ownership is unavailable.");
            return state;
        }
        private static string[] SceneSnapshot() => Enumerable.Range(0, SceneManager.sceneCount)
            .Select(i => SceneManager.GetSceneAt(i))
            .Select(s => FlowTargetService.SceneId(s) + "|" + s.path + "|" + s.isLoaded + "|" + s.isDirty + "|" + s.rootCount).ToArray();
        private static void AssertUnchanged(State state)
        {
            if (!SceneSnapshot().SequenceEqual(state.scenes)
                || FlowTargetService.SceneId(SceneManager.GetActiveScene()) != state.activeScene
                || !Selection.objects.Select(UPilotEntityIds.ToWireId).OrderBy(id => id).SequenceEqual(state.selection.OrderBy(id => id))
                || UPilotEntityIds.ToWireId(Selection.activeObject) != state.activeSelection)
                throw new InvalidOperationException("P2 acceptance changed the original scene or selection state.");
        }
        private static string Report(State state, bool removed) => JsonUtility.ToJson(new Evidence {
            rootPath = Root(state.token), sourcePath = Source(state.token), sourceGuid = state.sourceGuid,
            renderQueue = Queue, sceneAndSelectionUnchanged = true, fixtureRemoved = removed });
        internal static string Prepare(string runId, string token)
        {
            AcceptanceWorkspace.Ensure();
            ValidateToken(token);
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPaused
                || EditorApplication.isCompiling || EditorApplication.isUpdating
                || StageUtility.GetCurrentStageHandle() != StageUtility.GetMainStageHandle())
                throw new InvalidOperationException("P2 acceptance requires stable main-stage EditMode.");
            if (string.IsNullOrEmpty(runId) || SessionState.GetString(Prefix + token, "") != ""
                || !AssetDatabase.IsValidFolder("Assets/UPilotTestWorkspace")
                || AssetDatabase.LoadMainAssetAtPath(Root(token)) != null || Directory.Exists(Absolute(Root(token)))
                || File.Exists(Absolute(Root(token) + ".meta")))
                throw new InvalidOperationException("P2 acceptance requires a fresh owned fixture path.");
            var dirty = ObserveDirtyPersistentAssets().Where(item => item.blocking).ToArray();
            if (dirty.Length != 0)
                throw new InvalidOperationException("Unrelated dirty file-backed or unidentified assets block this acceptance run: "
                    + string.Join("; ", dirty.Take(12).Select(item => item.path + " (" + item.type + ")"))
                    + (dirty.Length > 12 ? "; additional blocking assets: " + (dirty.Length - 12) : ""));
            var shader = Shader.Find("Hidden/InternalErrorShader");
            if (shader == null) throw new InvalidOperationException("The fixture shader is unavailable.");
            var state = new State { runId = runId, token = token, scenes = SceneSnapshot(),
                activeScene = FlowTargetService.SceneId(SceneManager.GetActiveScene()),
                selection = Selection.objects.Select(UPilotEntityIds.ToWireId).ToArray(),
                activeSelection = UPilotEntityIds.ToWireId(Selection.activeObject) };
            Save(state); // Ownership intent precedes the first write.
            state.rootGuid = AssetDatabase.CreateFolder("Assets/UPilotTestWorkspace", "p2-" + token);
            Save(state);
            if (string.IsNullOrEmpty(state.rootGuid) || AssetDatabase.GUIDToAssetPath(state.rootGuid) != Root(token))
                throw new InvalidOperationException("Fixture directory creation was not confirmed.");
            var material = new Material(shader) { name = "P2Source", renderQueue = Queue };
            try
            {
                AssetDatabase.CreateAsset(material, Source(token));
                state.sourceGuid = AssetDatabase.AssetPathToGUID(Source(token), AssetPathToGUIDOptions.OnlyExistingAssets);
                Save(state);
                AssetDatabase.SaveAssetIfDirty(material);
                if (string.IsNullOrEmpty(state.sourceGuid) || material.renderQueue != Queue
                    || new SerializedObject(material).FindProperty("m_CustomRenderQueue").intValue != Queue)
                    throw new InvalidOperationException("The source material content was not confirmed.");
            }
            finally { if (material != null && !EditorUtility.IsPersistent(material)) Object.DestroyImmediate(material); }
            AssertUnchanged(state);
            return Report(state, false);
        }
        internal static string Cleanup(string runId, string token)
        {
            var state = Read(runId, token);
            if (state == null) return "{\"fixtureNotDispatched\":true}";
            AssertUnchanged(state);
            if (string.IsNullOrEmpty(state.rootGuid)
                || AssetDatabase.AssetPathToGUID(Root(token), AssetPathToGUIDOptions.OnlyExistingAssets) != state.rootGuid)
                throw new InvalidOperationException("Fixture directory identity is unknown or changed.");
            var generated = Root(token) + "/generated";
            if (AssetDatabase.IsValidFolder(generated) || Directory.Exists(Absolute(generated)) || File.Exists(Absolute(generated + ".meta")))
                throw new InvalidOperationException("The built-in Finally Steps did not remove their owned assets; the fixture will not delete them.");
            var source = Source(token);
            var entries = Directory.GetFileSystemEntries(Absolute(Root(token)));
            if (entries.Any(path => path != Absolute(source) && path != Absolute(source + ".meta")))
                throw new InvalidOperationException("Unexpected fixture contents prevent cleanup.");
            if (string.IsNullOrEmpty(state.sourceGuid)
                || AssetDatabase.AssetPathToGUID(source, AssetPathToGUIDOptions.OnlyExistingAssets) != state.sourceGuid)
                throw new InvalidOperationException("Fixture source identity is unknown or changed.");
            if (!AssetDatabase.DeleteAsset(source) || File.Exists(Absolute(source)) || File.Exists(Absolute(source + ".meta")))
                throw new InvalidOperationException("The fixture source was not released.");
            if (Directory.GetFileSystemEntries(Absolute(Root(token))).Length != 0
                || !AssetDatabase.DeleteAsset(Root(token)) || Directory.Exists(Absolute(Root(token)))
                || File.Exists(Absolute(Root(token) + ".meta")))
                throw new InvalidOperationException("The empty fixture directory was not released.");
            AssertUnchanged(state);
            SessionState.EraseString(Prefix + token);
            return Report(state, true);
        }
    }
    public abstract class P2FixtureStep : AcceptanceCommittedStepBase
    {
        protected override string ValidateArgument(string runId, string instanceId, string contextJson, string arguments)
        {
            try { UPilotP2StepAcceptance.ValidateToken(arguments); return ValidationOk(); }
            catch (FormatException e) { return ValidationError("ACCEPTANCE_P2_ARGUMENT_INVALID", e.Message); }
        }
    }
    [FlowStep("acceptance.p2_prepare", Subtitle = "准备资源编辑验收", Description = "准备自有材质夹具，不改变场景或编辑器选择状态。")]
    public sealed class P2PrepareStep : P2FixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            WriteJsonArtifact(runId, instanceId, "p2-fixture-prepared", "fixture-prepared.json", UPilotP2StepAcceptance.Prepare(runId, arguments));
            Succeed();
        }
    }
    [FlowStep("acceptance.p2_cleanup", Subtitle = "清理资源编辑验收", Description = "验证内置步骤的资源清理，释放夹具输入，并确认场景和选择状态未变。")]
    public sealed class P2CleanupStep : P2FixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            WriteJsonArtifact(runId, instanceId, "p2-fixture-cleanup", "fixture-cleanup.json", UPilotP2StepAcceptance.Cleanup(runId, arguments));
            Succeed();
        }
    }
}
#endif
