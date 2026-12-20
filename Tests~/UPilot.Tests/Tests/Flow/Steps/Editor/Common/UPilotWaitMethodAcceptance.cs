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
    // A fixture-owned business gate, not an executor: never starts, polls, cancels or advances a Run.
    public static class UPilotWaitMethodAcceptance
    {
        private const string Prefix = "CodingRiver.UPilot.Acceptance.WaitMethod.";
        private const int InitialQueue = 2100, ReleasedQueue = 2101;
        private static string _armedToken;
        private static string Root(string token) => "Assets/UPilotTestWorkspace/wait-method-" + token;
        private static string ScenePath(string token) => Root(token) + "/fixture.unity";
        private static string MaterialPath(string token) => Root(token) + "/fixture.mat";
        private static string Absolute(string path) => Path.GetFullPath(Path.Combine(Application.dataPath, "..", path));
        [Serializable] private sealed class OriginalScene
        { public string path; public bool loaded, active, dirty; public int rootCount; }
        [Serializable] private sealed class Gate
        {
            public string waitId, kind, targetId, mode, startedCheckpoint, runningCheckpoint, failure;
            public bool autoRelease, started, runningBeforeRelease, held, closed;
            public int releases;
        }
        [Serializable] private sealed class State
        {
            public string runId, token, rootGuid, sceneGuid, materialGuid, activeSelection;
            public string[] selection;
            public OriginalScene[] originals;
            public Gate[] gates = Array.Empty<Gate>();
            public int armCalls, echoCalls, verifyCalls;
            public bool originalStateRestored, fixtureRemoved, gateUnsubscribed;
        }
        [Serializable] private sealed class StatusEnvelope { public FlowStepRun domain; }
        [Serializable] private sealed class Observation { public bool matched; public long observedAtUtcMs; }

        internal static void ValidateToken(string token)
        {
            if (token == null || token.Length != 32 || token.Any(c => !Uri.IsHexDigit(c)))
                throw new FormatException("Expected one 32-character fixture token.");
        }
        private static string GuidAt(string path) => AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
        private static void Save(State state) => SessionState.SetString(Prefix + state.token, JsonUtility.ToJson(state));
        private static State Read(string token, bool allowMissing = false)
        {
            ValidateToken(token);
            string json = SessionState.GetString(Prefix + token, "");
            if (json == "" && allowMissing) return null;
            var state = json == "" ? null : JsonUtility.FromJson<State>(json);
            if (state == null || state.token != token || string.IsNullOrEmpty(state.runId))
                throw new InvalidOperationException("The original wait/method fixture ownership is unavailable.");
            return state;
        }
        private static Scene[] Scenes() => Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).ToArray();
        private static string GlobalId(Object obj)
        {
            if (obj == null) return "";
            var id = GlobalObjectId.GetGlobalObjectIdSlow(obj);
            if (GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id) != obj)
                throw new InvalidOperationException("Original selection has no stable saved identity for explicit mode transitions.");
            return id.ToString();
        }
        private static Object ResolveGlobal(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            if (!GlobalObjectId.TryParse(text, out var id)) throw new InvalidOperationException("Invalid original selection identity.");
            var obj = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id);
            if (obj == null) throw new InvalidOperationException("An original selected object disappeared.");
            return obj;
        }
        private static string Mode() => EditorApplication.isPlaying ? EditorApplication.isPaused ? "paused" : "play" : "edit";
        private static Scene OwnedScene(State state)
        {
            if (GuidAt(ScenePath(state.token)) != state.sceneGuid)
                throw new InvalidOperationException("Fixture scene asset identity changed.");
            var candidates = Scenes().Where(s => s.path == ScenePath(state.token) && s.isLoaded).ToArray();
            if (candidates.Length != 1) throw new InvalidOperationException("The original owned scene is not uniquely loaded.");
            return candidates[0];
        }
        private static BoxCollider OwnedCollider(State state)
        {
            var roots = OwnedScene(state).GetRootGameObjects();
            if (roots.Length != 1 || roots[0].name != "WaitTarget")
                throw new InvalidOperationException("Owned fixture object layout changed.");
            var colliders = roots[0].GetComponents<BoxCollider>();
            if (colliders.Length != 1) throw new InvalidOperationException("Owned fixture collider is not unique.");
            return colliders[0];
        }
        private static Material OwnedMaterial(State state)
        {
            if (GuidAt(MaterialPath(state.token)) != state.materialGuid)
                throw new InvalidOperationException("Fixture material asset identity changed.");
            var material = AssetDatabase.LoadAssetAtPath<Material>(MaterialPath(state.token));
            if (material == null) throw new InvalidOperationException("Owned fixture material is unavailable.");
            return material;
        }

        public static void Prepare(string runId, string token)
        {
            AcceptanceWorkspace.Ensure();
            ValidateToken(token);
            if (string.IsNullOrEmpty(runId) || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPaused
                || EditorApplication.isCompiling || EditorApplication.isUpdating
                || StageUtility.GetCurrentStageHandle() != StageUtility.GetMainStageHandle())
                throw new InvalidOperationException("Fixture preparation requires stable main-stage EditMode.");
            if (SessionState.GetString(Prefix + token, "") != "" || _armedToken != null
                || Directory.Exists(Absolute(Root(token))) || File.Exists(Absolute(Root(token) + ".meta"))
                || AssetDatabase.LoadMainAssetAtPath(Root(token)) != null)
                throw new InvalidOperationException("Fixture preparation requires a fresh owned path and no existing gate.");
            var scenes = Scenes();
            if (scenes.Any(s => string.IsNullOrEmpty(s.path) || s.isDirty))
                throw new InvalidOperationException("Original scenes must be named and clean; the fixture never saves user scenes.");
            // Only owned scene/material are saved; original scenes remain protected above, without a global SaveAssets boundary.
            var shader = Shader.Find("Hidden/UPilot/SnapshotDepth");
            if (shader == null) throw new InvalidOperationException("Existing package fixture shader is unavailable.");
            var state = new State { runId = runId, token = token,
                originals = scenes.Select(s => new OriginalScene { path = s.path, loaded = s.isLoaded,
                    active = s == SceneManager.GetActiveScene(), dirty = s.isDirty, rootCount = s.rootCount }).ToArray(),
                selection = Selection.objects.Select(GlobalId).ToArray(), activeSelection = GlobalId(Selection.activeObject) };
            Save(state);
            state.rootGuid = AssetDatabase.CreateFolder(AcceptanceWorkspace.Root, "wait-method-" + token); Save(state);
            if (string.IsNullOrEmpty(state.rootGuid) || GuidAt(Root(token)) != state.rootGuid)
                throw new InvalidOperationException("Fixture directory creation was not confirmed.");
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            if (SceneManager.GetActiveScene() != scene) SceneManager.SetActiveScene(scene);
            if (SceneManager.GetActiveScene() != scene)
                throw new InvalidOperationException("Owned fixture scene activation was not confirmed.");
            var target = new GameObject("WaitTarget"); SceneManager.MoveGameObjectToScene(target, scene);
            target.AddComponent<BoxCollider>().enabled = false;
            if (!EditorSceneManager.SaveScene(scene, ScenePath(token))) throw new InvalidOperationException("Fixture scene save failed.");
            state.sceneGuid = GuidAt(ScenePath(token)); Save(state);
            var material = new Material(shader) { name = "WaitFixture", renderQueue = InitialQueue };
            try
            {
                AssetDatabase.CreateAsset(material, MaterialPath(token));
                state.materialGuid = GuidAt(MaterialPath(token)); Save(state);
                AssetDatabase.SaveAssetIfDirty(material);
            }
            finally { if (material != null && !EditorUtility.IsPersistent(material)) Object.DestroyImmediate(material); }
            RestoreActive(state);
        }

        public static string ArmChange(string token, string waitId, string kind, bool autoRelease)
        {
            var state = Read(token);
            if (string.IsNullOrWhiteSpace(waitId) || (kind != "component" && kind != "asset") || _armedToken != null
                || state.gates.Any(g => g.waitId == waitId))
                throw new InvalidOperationException("A unique fixture gate is required.");
            Object target = kind == "component" ? (Object)OwnedCollider(state) : OwnedMaterial(state);
            if (kind == "component" && ((BoxCollider)target).enabled
                || kind == "asset" && ((Material)target).renderQueue != InitialQueue)
                throw new InvalidOperationException("The controlled condition must be false before arming.");
            var gate = new Gate { waitId = waitId, kind = kind, autoRelease = autoRelease, held = true,
                targetId = UPilotEntityIds.ToWireId(target).ToString(), mode = Mode() };
            state.gates = state.gates.Concat(new[] { gate }).ToArray(); state.armCalls++; Save(state);
            _armedToken = token;
            EditorApplication.update += ObserveGate;
            return "armed";
        }
        private static void Detach()
        {
            EditorApplication.update -= ObserveGate;
            _armedToken = null;
        }
        private static void ObserveGate()
        {
            string token = _armedToken;
            if (token == null) { Detach(); return; }
            State state = null; Gate gate = null;
            try
            {
                state = Read(token); gate = state.gates.Last();
                var envelope = JsonUtility.FromJson<StatusEnvelope>(FlowExecutionService.StateJson(state.runId));
                var run = envelope?.domain;
                if (run == null || run.runId != state.runId) throw new InvalidOperationException("Original Run identity is unavailable.");
                if (run.terminal || run.cancelRequested || run.finallyFailureAtUtcMs != 0)
                { gate.closed = true; Save(state); Detach(); return; }
                string occurrence = FlowAcceptancePlans.Instance(run.runId, run.operationId, gate.waitId, allowUndispatched: true);
                if (occurrence == null) return;
                var record = run.steps.Single(s => s.instanceId == occurrence);
                if (record.stage == "Pending") return;
                if (record.stage != "Executing" || record.outcome != FlowStepStatus.Running)
                { gate.closed = true; Save(state); Detach(); return; }
                var observation = JsonUtility.FromJson<Observation>(record.checkpointJson);
                if (observation == null || observation.observedAtUtcMs <= 0 || observation.matched) return;
                if (!gate.started)
                {
                    gate.started = true; gate.startedCheckpoint = record.checkpointJson; Save(state);
                    return; // Keep the gate held through the first observed incomplete operation.
                }
                if (!gate.autoRelease) return;
                if (Mode() != gate.mode) throw new InvalidOperationException("Fixture gate crossed an unplanned mode boundary.");
                Object target = gate.kind == "component" ? (Object)OwnedCollider(state) : OwnedMaterial(state);
                if (UPilotEntityIds.ToWireId(target).ToString() != gate.targetId)
                    throw new InvalidOperationException("The armed target identity changed; no replacement receives the change.");
                gate.runningBeforeRelease = true; gate.runningCheckpoint = record.checkpointJson;
                gate.held = false; gate.releases++; Save(state); // Intent before the one controlled business mutation.
                Detach();
                if (gate.kind == "component") ((BoxCollider)target).enabled = true;
                else ((Material)target).renderQueue = ReleasedQueue;
                gate.closed = true; Save(state);
            }
            catch (Exception ex)
            {
                Detach();
                if (state != null && gate != null) { gate.failure = ex.ToString(); gate.closed = true; Save(state); }
                Debug.LogException(ex);
            }
        }
        public static string Echo(string token, int number, string expectedMode)
        {
            var state = Read(token); state.echoCalls++; Save(state);
            if (Mode() != expectedMode) throw new InvalidOperationException("The explicit plan mode was not observed.");
            return expectedMode + ":" + number;
        }
        public static int Verify(string token)
        {
            var state = Read(token); state.verifyCalls++; Save(state);
            if (state.armCalls != 2 || state.echoCalls != 1 || state.verifyCalls != 1 || state.gates.Length != 2
                || state.gates.Any(g => !g.started || !g.runningBeforeRelease || !g.closed || g.held || g.releases != 1 || !string.IsNullOrEmpty(g.failure))
                || !OwnedCollider(state).enabled || OwnedMaterial(state).renderQueue != ReleasedQueue || _armedToken != null)
                throw new InvalidOperationException("Started/held/released evidence or actual controlled changes were not verified.");
            return state.gates.Sum(g => g.releases);
        }
        // Read-only Finally witness: an unrelated setup error must not satisfy either negative row.
        public static bool VerifyNegative(string token, string kind)
        {
            var state = Read(token);
            if (kind == "return-mismatch") return state.echoCalls == 1 && state.armCalls == 0;
            if (kind != "timeout" || state.echoCalls != 1 || state.gates.Length != 1) return false;
            var gate = state.gates[0];
            return !gate.autoRelease && gate.started && gate.held && gate.releases == 0 && string.IsNullOrEmpty(gate.failure);
        }

        public static string Inspect(string token) => JsonUtility.ToJson(Read(token));

        private static void RestoreActive(State state)
        {
            string path = state.originals.Single(s => s.active).path;
            var original = Scenes().SingleOrDefault(s => s.path == path);
            if (!original.IsValid() || !original.isLoaded) throw new InvalidOperationException("Original active scene is unavailable.");
            if (SceneManager.GetActiveScene() != original) SceneManager.SetActiveScene(original);
            if (SceneManager.GetActiveScene() != original) throw new InvalidOperationException("Original active scene restoration was not confirmed.");
        }
        public static string Cleanup(string runId, string token)
        {
            var state = Read(token, true);
            if (state == null) return "{\"fixtureNotDispatched\":true}";
            if (state.runId != runId) throw new InvalidOperationException("Cleanup belongs to a different Run.");
            if (_armedToken == token) Detach();
            foreach (var gate in state.gates) gate.closed = true;
            state.gateUnsubscribed = _armedToken == null; Save(state);
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPaused)
                throw new InvalidOperationException("Cleanup requires the explicit enter_edit_mode Finally Step to complete.");
            RestoreActive(state);
            var owned = OwnedScene(state);
            if (!EditorSceneManager.CloseScene(owned, true)) throw new InvalidOperationException("Owned fixture scene was not released.");
            if (string.IsNullOrEmpty(state.rootGuid) || GuidAt(Root(token)) != state.rootGuid)
                throw new InvalidOperationException("Fixture root identity is unknown or changed.");
            var allowed = new[] { ScenePath(token), ScenePath(token) + ".meta", MaterialPath(token), MaterialPath(token) + ".meta" }
                .Select(Absolute).ToArray();
            if (Directory.GetFileSystemEntries(Absolute(Root(token))).Any(path => !allowed.Contains(path)))
                throw new InvalidOperationException("Unexpected fixture files prevent deletion.");
            if (GuidAt(MaterialPath(token)) != state.materialGuid || !AssetDatabase.DeleteAsset(MaterialPath(token))
                || GuidAt(ScenePath(token)) != state.sceneGuid || !AssetDatabase.DeleteAsset(ScenePath(token))
                || Directory.GetFileSystemEntries(Absolute(Root(token))).Length != 0
                || !AssetDatabase.DeleteAsset(Root(token)) || Directory.Exists(Absolute(Root(token))) || File.Exists(Absolute(Root(token) + ".meta")))
                throw new InvalidOperationException("Exact owned asset release was not verified.");
            Selection.objects = state.selection.Select(ResolveGlobal).ToArray();
            Selection.activeObject = ResolveGlobal(state.activeSelection);
            var current = Scenes();
            if (current.Length != state.originals.Length || state.originals.Any(before =>
                !current.Any(after => after.path == before.path && after.isLoaded == before.loaded && after.isDirty == before.dirty
                    && after.rootCount == before.rootCount && (SceneManager.GetActiveScene() == after) == before.active))
                || !Selection.objects.Select(GlobalId).OrderBy(x => x).SequenceEqual(state.selection.OrderBy(x => x))
                || GlobalId(Selection.activeObject) != state.activeSelection)
                throw new InvalidOperationException("Original scene/selection restoration was not verified.");
            state.originalStateRestored = true; state.fixtureRemoved = true;
            string evidence = JsonUtility.ToJson(state); SessionState.EraseString(Prefix + token);
            return evidence;
        }
    }
    public abstract class WaitMethodFixtureStep : AcceptanceCommittedStepBase
    {
        protected override string ValidateArgument(string runId, string instanceId, string contextJson, string arguments)
        {
            try { UPilotWaitMethodAcceptance.ValidateToken(arguments); return ValidationOk(); }
            catch (FormatException ex) { return ValidationError("ACCEPTANCE_WAIT_METHOD_ARGUMENT_INVALID", ex.Message); }
        }
    }
    [FlowStep("acceptance.wait_method_prepare", Subtitle = "准备方法调用与等待验收", Description = "仅准备等待与方法调用验收所拥有的输入，以及精确的状态恢复证据。")]
    public sealed class WaitMethodPrepareStep : WaitMethodFixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        { UPilotWaitMethodAcceptance.Prepare(runId, arguments); Succeed(); }
    }
    [FlowStep("acceptance.wait_method_cleanup", Subtitle = "清理方法调用与等待验收", Description = "关闭夹具等待门、释放精确归属的输入，并验证原始场景和选择状态。")]
    public sealed class WaitMethodCleanupStep : WaitMethodFixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            WriteJsonArtifact(runId, instanceId, "wait-method-fixture", "wait-method-fixture.json", UPilotWaitMethodAcceptance.Cleanup(runId, arguments));
            Succeed();
        }
    }
}
#endif
