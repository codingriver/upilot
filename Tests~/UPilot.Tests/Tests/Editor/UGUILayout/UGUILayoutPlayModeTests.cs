// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.IO;
using System.Threading.Tasks;
using CodingRiver.UPilot.UGUILayout;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace CodingRiver.UPilot.Tests.UGUILayout
{
    public sealed class UGUILayoutPlayModeTests
    {
        [SerializeField] private string folder, scenePath, rootId, targetId, originalScenePath;
        [SerializeField] private bool optionsEnabled;
        [SerializeField] private EnterPlayModeOptions options;
        [SerializeField] private int originalSceneHandle;
        [SerializeField] private double deadline;
        [SerializeField] private bool settingsCaptured;
        [UnitySetUp] public IEnumerator SetUp()
        {
            settingsCaptured = false; folder = scenePath = null;
            Assert.That(EditorApplication.isPlaying, Is.False); Assert.That(UGUILayoutRuntime.Busy, Is.False);
            optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled; options = EditorSettings.enterPlayModeOptions;
            settingsCaptured = true;
            EditorSettings.enterPlayModeOptionsEnabled = false;
            var original = SceneManager.GetActiveScene(); originalSceneHandle = original.handle; originalScenePath = original.path;
            folder = "Assets/__UPilotUGUIPlayMode_" + Guid.NewGuid().ToString("N"); AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder)); scenePath = folder + "/fixture.unity";
            // UTF may own an unsaved bootstrap scene. Open a named owned copy, as the
            // existing AssetProbe fixture does; never save or close that other scene.
            const string emptyScene = "Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/AssetProbeEmpty.unity";
            Assert.That(AssetDatabase.CopyAsset(emptyScene, scenePath), Is.True, "Could not create the test-owned scene.");
            AssetDatabase.ImportAsset(scenePath, ImportAssetOptions.ForceSynchronousImport);
            var scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive); SceneManager.SetActiveScene(scene);
            var root = new GameObject("Owned persistent UI", typeof(RectTransform), typeof(Canvas)); root.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace; ((RectTransform)root.transform).sizeDelta = new Vector2(400, 300);
            var child = new GameObject("Source image", typeof(RectTransform), typeof(Image)); child.transform.SetParent(root.transform, false); ((RectTransform)child.transform).sizeDelta = new Vector2(100, 40);
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True); rootId = UGUILayoutIdentity.Id(root.transform); targetId = UGUILayoutIdentity.Id(child.transform);
            Assert.That(GlobalObjectId.TryParse(rootId, out var identity), Is.True);
            Assert.That(identity.assetGUID.ToString(), Is.Not.EqualTo("00000000000000000000000000000000"));
            deadline = EditorApplication.timeSinceStartup + 120;
            while (EditorApplication.isUpdating || EditorApplication.isCompiling) { Assert.That(EditorApplication.timeSinceStartup, Is.LessThan(deadline)); yield return null; }
            yield return Await(WithRuntime(() => Task.FromResult(UGUILayoutRuntime.PrepareRuntimeBaseline(rootId))));
        }
        [UnityTest] public IEnumerator ExplicitCaptureSurvivesDomainReloadAndAppliesOnlyAfterReview()
        {
            yield return new EnterPlayMode();
            Assert.That(EditorApplication.isPlaying, Is.True);
            var target = UGUILayoutIdentity.Rect(targetId); target.localPosition += new Vector3(31, 7, 0);
            var created = new GameObject("Runtime-created image", typeof(RectTransform), typeof(Image)); created.transform.SetParent(UGUILayoutIdentity.Rect(rootId), false); ((RectTransform)created.transform).sizeDelta = new Vector2(30, 20);
            yield return Await(WithRuntime(() => Task.FromResult(UGUILayoutRuntime.CaptureRuntimePatch(rootId))));
            Assert.That(UGUILayoutRuntime.RuntimePatchStatus().status, Is.EqualTo("captured"));
            yield return new ExitPlayMode();
            Assert.That(EditorApplication.isPlaying, Is.False);
            Assert.That(UGUILayoutIdentity.Rect(targetId).localPosition.x, Is.EqualTo(0), "Exiting play must not auto-apply captured data.");
            Assert.That(UGUILayoutRuntime.RuntimePatchStatus().status, Is.EqualTo("ready_for_review"));
            yield return Await(WithRuntime(async () => {
                var plan = await UGUILayoutRuntime.PreviewAsync(new LayoutRequest { operation = "runtime.apply" });
                return await UGUILayoutRuntime.ApplyAsync(new LayoutApplyRequest { requestId = Guid.NewGuid().ToString("D"), planId = plan.planId, token = plan.token });
            }));
            Assert.That(UGUILayoutIdentity.Rect(targetId).localPosition.x, Is.EqualTo(31).Within(.01));
            Assert.That(UGUILayoutIdentity.Rect(rootId).Find("Runtime-created image"), Is.Not.Null);
            Assert.That(UGUILayoutRuntime.RuntimePatchStatus().status, Is.EqualTo("applied"));
        }
        private static async Task<T> WithRuntime<T>(Func<Task<T>> operation)
        {
            // Unit-test host injection only; PNG acceptance uses the real authorized Flow owner.
            var admission = UGUILayoutRuntime.AdmissionFailure; var observation = UGUILayoutRuntime.RuntimeObservationAllowed; var owner = UGUILayoutRuntime.CaptureOwnerGuard; bool enabled = UGUILayoutRuntime.Enabled;
            UGUILayoutRuntime.AdmissionFailure = () => ""; UGUILayoutRuntime.RuntimeObservationAllowed = () => true; UGUILayoutRuntime.CaptureOwnerGuard = null; UGUILayoutRuntime.SetEnabled(true);
            try { return await operation(); }
            finally { UGUILayoutRuntime.SetEnabled(enabled); UGUILayoutRuntime.AdmissionFailure = admission; UGUILayoutRuntime.RuntimeObservationAllowed = observation; UGUILayoutRuntime.CaptureOwnerGuard = owner; }
        }
        private IEnumerator Await(Task task)
        {
            while (!task.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(task.IsCompleted, Is.True, "Original task exceeded fixed fixture deadline.");
            if (task.IsFaulted) throw task.Exception.GetBaseException(); Assert.That(task.IsCanceled, Is.False);
        }
        [UnityTearDown] public IEnumerator TearDown()
        {
            try { if (settingsCaptured && EditorApplication.isPlaying) yield return new ExitPlayMode(); }
            finally
            {
                if (settingsCaptured)
                {
                    Safe(() => EditorSettings.enterPlayModeOptions = options); Safe(() => EditorSettings.enterPlayModeOptionsEnabled = optionsEnabled); settingsCaptured = false;
                }
                if (!EditorApplication.isPlaying)
                {
                    Safe(() => { var scene = SceneManager.GetSceneByPath(scenePath ?? ""); if (scene.IsValid() && scene.isLoaded) EditorSceneManager.CloseScene(scene, true); });
                    Safe(() => {
                        Scene original = default; for (int i = 0; i < SceneManager.sceneCount; i++) { var candidate = SceneManager.GetSceneAt(i); if (candidate.handle == originalSceneHandle) { original = candidate; break; } }
                        if (!original.IsValid() && !string.IsNullOrEmpty(originalScenePath)) original = SceneManager.GetSceneByPath(originalScenePath);
                        if (original.IsValid() && original.isLoaded) SceneManager.SetActiveScene(original);
                    });
                    if (!string.IsNullOrEmpty(folder) && folder.StartsWith("Assets/__UPilotUGUIPlayMode_", StringComparison.Ordinal)) Safe(() => AssetDatabase.DeleteAsset(folder));
                }
                else Debug.LogError("UGUI fixture PlayMode exit remains unverified; owned scene/assets retained at " + folder);
            }
        }
        private static void Safe(Action action) { try { action(); } catch (Exception error) { Debug.LogException(new InvalidOperationException("UGUI PlayMode fixture cleanup failed; original test failure is retained.", error)); } }
    }
}
