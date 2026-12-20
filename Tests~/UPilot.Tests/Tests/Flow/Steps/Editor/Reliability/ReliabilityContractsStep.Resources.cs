#if UNITY_EDITOR && UPILOT
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot.Acceptance
{
    public sealed partial class ReliabilityContractsStep
    {
        [Serializable] private sealed class WorkspaceFacts { public string path, manifestJson; public bool acquired, released; }
        private static void CheckWorkspace()
        {
            // Isolated native-resource contract; real executor integration is a separate JSON Case.
            string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Application.dataPath), "Logs/UPilot/Workspaces/Tests/reliability-" + Guid.NewGuid().ToString("N")));
            var type = typeof(FlowExecutionService).Assembly.GetType("CodingRiver.UPilot.Flow.FlowUnityNativeResources", true);
            var native = (IFlowV2NativeResources)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null,
                new object[] { null, root, "owned-contract-editor" }, null);
            var worker = (IFlowV2NativeResourceWorker)native;
            foreach (string scenario in new[] { "normal", "partial-create", "verify-failed", "missing", "meta-only", "foreign-file", "wrong-marker" })
            {
                string payload = scenario == "partial-create"
                    ? "{\"files\":[{\"path\":\"parent\",\"content\":\"first\"},{\"path\":\"parent/child.txt\",\"content\":\"second\"}]}"
                    : "{\"files\":[{\"path\":\"owned.txt\",\"content\":\"expected\"}]}";
                long deadline = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 10000;
                var request = new FlowNativeResourceRequest("contract-" + scenario, "operation", "instance", "workspace", FlowNativeResourceKind.Workspace, payload, deadline);
                var observation = native.Prepare(request);
                var facts = JsonUtility.FromJson<WorkspaceFacts>(observation.FactsJson);
                Check(Path.GetFullPath(facts.path).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "test-owned workspace containment");
                void Guard() { Check(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < deadline, "original native deadline"); }
                FlowNativeResourceObservation Execute(FlowNativeResourceOperation operation) => worker.ExecuteFrozen(
                    new FlowCommittedResourcePhase(request, operation, "test-ticket", observation.FactsJson), Guard);
                string marker = Path.Combine(facts.path, ".flow-owner");
                if (scenario != "missing" && scenario != "meta-only")
                {
                    observation = Execute(FlowNativeResourceOperation.Acquire);
                    Check((observation.ErrorCode != "") == (scenario == "partial-create"), "creation failure classification");
                    if (scenario == "partial-create")
                        Check(!JsonUtility.FromJson<WorkspaceFacts>(observation.FactsJson).acquired && File.Exists(Path.Combine(facts.path, "parent")), "partial creation actually occurred");
                }
                if (scenario == "verify-failed")
                {
                    File.WriteAllText(Path.Combine(facts.path, "owned.txt"), "modified");
                    observation = Execute(FlowNativeResourceOperation.Verify);
                    Check(!observation.Verified && observation.NativeError.Message == "FLOW_WORKSPACE_READBACK_MISMATCH", "readback failure retained");
                }
                if (scenario == "normal")
                { observation = Execute(FlowNativeResourceOperation.Verify); Check(observation.Verified, "normal readback"); }
                if (scenario == "meta-only")
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(facts.path)); File.WriteAllText(facts.path + ".meta", "owned-test-meta");
                    var refused = Execute(FlowNativeResourceOperation.Release);
                    Check(!refused.Verified && File.ReadAllText(facts.path + ".meta") == "owned-test-meta", "orphan meta is not declared released");
                    File.Delete(facts.path + ".meta");
                }
                if (scenario == "foreign-file")
                {
                    string foreign = Path.Combine(facts.path, "foreign.txt"); File.WriteAllText(foreign, "test-owned foreign sentinel");
                    var refused = Execute(FlowNativeResourceOperation.Release);
                    Check(!refused.Verified && File.Exists(marker) && File.Exists(Path.Combine(facts.path, "owned.txt")), "foreign file prevents all deletion");
                    Check(File.ReadAllText(foreign) == "test-owned foreign sentinel", "foreign bytes retained"); File.Delete(foreign);
                }
                if (scenario == "wrong-marker")
                {
                    string original = File.ReadAllText(marker); File.WriteAllText(marker, "other-owner");
                    var refused = Execute(FlowNativeResourceOperation.Release);
                    Check(!refused.Verified && File.Exists(Path.Combine(facts.path, "owned.txt")), "marker mismatch prevents deletion");
                    Check(File.ReadAllText(marker) == "other-owner", "foreign marker retained"); File.WriteAllText(marker, original);
                }
                var released = Execute(FlowNativeResourceOperation.Release);
                Check(released.Verified && released.Terminal && string.IsNullOrEmpty(released.ErrorCode)
                    && JsonUtility.FromJson<WorkspaceFacts>(released.FactsJson).released, "release after " + scenario);
                Check(!Directory.Exists(facts.path) && !File.Exists(facts.path + ".meta"), "release verified on disk");
            }
            if (Directory.Exists(root))
            {
                Check(!Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Any(), "no remaining owned files");
                foreach (string directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(p => p.Length)) Directory.Delete(directory, false);
                Directory.Delete(root, false);
            }
        }

        private static ScenePreparationResultPayload PrepareScenes() => (ScenePreparationResultPayload)Invoke(
            typeof(UPilotSceneService).GetMethod("PrepareForAutomation", HiddenStatic), null, "ignore", null);
        private static ScenePreparationResultPayload ExpectSceneFailure()
        {
            try { PrepareScenes(); throw new Exception("Expected scene preparation failure"); }
            catch (InvalidOperationException error) when (error.GetType().Name == "ScenePreparationException")
            {
                var detail = (ErrorDetailPayload)Invoke(typeof(UPilotSceneService).GetMethod("CreatePreparationErrorDetail", HiddenStatic), null, error);
                Check(detail.stage == "scene_preparation" && !detail.runnerStartAttempted && detail.scenePreparation != null, "structured preparation error");
                Check(error.InnerException != null && !detail.scenePreparation.prepared, "original cause and failure retained");
                return detail.scenePreparation;
            }
        }
        private static void CheckScenes()
        {
            var baseline = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).ToArray();
            Check(baseline.Length > 0 && baseline.All(s => !s.isDirty && !string.IsNullOrEmpty(s.path)), "scene contract requires clean saved baseline");
            var roots = baseline.Select(s => s.GetRootGameObjects()).ToArray();
            var active = SceneManager.GetActiveScene();
            string folder = "Assets/__UPilotReliability_" + Guid.NewGuid().ToString("N");
            string a = folder + "/first.unity", b = folder + "/second.unity";
            string held = b + ".held~";
            Scene untitled = default;
            bool inject = false;
            void OnOpened(Scene scene, OpenSceneMode mode)
            { if (inject && scene.path == a) { inject = false; File.Move(b, held); } }
            Directory.CreateDirectory(folder);
            try
            {
                var first = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                Check(EditorSceneManager.SaveScene(first, a), "save first owned scene");
                var second = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                Check(EditorSceneManager.SaveScene(second, b), "save second owned scene");
                EditorSceneManager.MarkSceneDirty(first); EditorSceneManager.MarkSceneDirty(second);
                File.Move(b, held);
                var preflight = ExpectSceneFailure();
                Check(!preflight.sideEffectsMayHaveOccurred && preflight.items.All(i => i.action == ""), "all paths preflight before any discard");
                Check(first.IsValid() && second.IsValid() && first.isDirty && second.isDirty, "failed preflight preserves both original scenes");
                File.Move(held, b);
                var success = PrepareScenes();
                Check(success.prepared && success.items.Length == 2 && success.items.All(i => i.action == "reloadedFromDisk"), "named scenes reopen successfully");
                first = SceneManager.GetSceneByPath(a); second = SceneManager.GetSceneByPath(b);
                EditorSceneManager.MarkSceneDirty(first); EditorSceneManager.MarkSceneDirty(second);
                inject = true; EditorSceneManager.sceneOpened += OnOpened;
                var partial = ExpectSceneFailure();
                Check(partial.sideEffectsMayHaveOccurred && partial.items[0].action == "reloadedFromDisk" && partial.items[1].action == "closedWithoutSave", "per-scene partial progress survives reopen failure");
                EditorSceneManager.sceneOpened -= OnOpened;
                File.Move(held, b);
                untitled = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                EditorSceneManager.MarkSceneDirty(untitled);
                var unnamed = PrepareScenes();
                Check(unnamed.prepared && unnamed.items.Length == 1 && unnamed.items[0].scenePath == "" && unnamed.items[0].action == "closedWithoutSave", "untitled ignore semantics retained");
            }
            finally
            {
                EditorSceneManager.sceneOpened -= OnOpened;
                if (File.Exists(held) && !File.Exists(b)) File.Move(held, b);
                foreach (var scene in Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).ToArray())
                    if (scene.path.StartsWith(folder + "/", StringComparison.Ordinal) || scene == untitled && scene.IsValid()) EditorSceneManager.CloseScene(scene, true);
                if (SceneManager.GetActiveScene() != active) SceneManager.SetActiveScene(active);
                Check(SceneManager.GetActiveScene() == active, "restore original active scene");
                Check(AssetDatabase.DeleteAsset(folder), "delete only owned scene asset folder");
                Check(!Directory.Exists(folder) && !File.Exists(folder + ".meta"), "scene fixture disk cleanup");
                Check(SceneManager.sceneCount == baseline.Length, "original loaded scene count");
                for (int i = 0; i < baseline.Length; i++)
                    Check(baseline[i].IsValid() && !baseline[i].isDirty && baseline[i].GetRootGameObjects().SequenceEqual(roots[i]), "original scene/root/dirty identities retained");
            }
        }
    }
}
#endif
