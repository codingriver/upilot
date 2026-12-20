// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CodingRiver.UPilot.UGUILayout;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests.UGUILayout
{
    public sealed class UGUILayoutDocumentTests
    {
        private string folder, prefabPath;
        private Scene scene;
        private Func<string> admission;
        private Func<Action> owner;
        private bool enabled;
        private PrefabStage stage;
        private bool oldAutoSave;
        private double deadline;
        private bool stateCaptured, autoSaveCaptured;
        private readonly List<string> documentIds = new List<string>(), metadataGuids = new List<string>(), backups = new List<string>();
        private readonly List<string> temporaryImages = new List<string>();
        private static PropertyInfo AutoSave => typeof(PrefabStage).GetProperty("autoSave", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        [SetUp] public void SetUp()
        {
            stateCaptured = autoSaveCaptured = false; folder = prefabPath = null; scene = default; stage = null;
            Assert.That(PrefabStageUtility.GetCurrentPrefabStage(), Is.Null, "Do not replace a user's open Prefab Stage.");
            Assert.That(UGUILayoutRuntime.Busy, Is.False);
            deadline = EditorApplication.timeSinceStartup + 120;
            admission = UGUILayoutRuntime.AdmissionFailure; owner = UGUILayoutRuntime.CaptureOwnerGuard; enabled = UGUILayoutRuntime.Enabled;
            stateCaptured = true;
            UGUILayoutRuntime.AdmissionFailure = () => ""; UGUILayoutRuntime.CaptureOwnerGuard = null; UGUILayoutRuntime.SetEnabled(true);
            folder = "Assets/__UPilotUGUIDocuments_" + Guid.NewGuid().ToString("N"); AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder)); prefabPath = folder + "/source.prefab";
            scene = EditorSceneManager.NewPreviewScene();
            var go = new GameObject("UI", typeof(RectTransform), typeof(Canvas)); SceneManager.MoveGameObjectToScene(go, scene); go.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            var child = new GameObject("Child", typeof(RectTransform)); child.transform.SetParent(go.transform, false); ((RectTransform)child.transform).sizeDelta = new Vector2(100, 40);
            Assert.That(PrefabUtility.SaveAsPrefabAsset(go, prefabPath), Is.Not.Null); Object.DestroyImmediate(go);
        }
        [UnityTearDown] public IEnumerator TearDown()
        {
            if (!stateCaptured && string.IsNullOrEmpty(folder) && stage == null && !scene.IsValid()) yield break;
            var failures = new List<Exception>(); bool canDelete = false;
            try
            {
                if (stateCaptured) foreach (var id in documentIds)
                {
                    var preview = UGUILayoutRuntime.PreviewAsync(new LayoutRequest { operation = "document.close", parameters = new LayoutParameters { documentId = id } });
                    while (!preview.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
                    if (!preview.IsCompleted || preview.IsCanceled || preview.IsFaulted) { failures.Add(preview.Exception?.GetBaseException() ?? new TimeoutException("Document close preview did not terminate.")); continue; }
                    var close = UGUILayoutRuntime.ApplyAsync(Apply(preview.Result));
                    while (!close.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
                    if (!close.IsCompleted || close.IsCanceled || close.IsFaulted) failures.Add(close.Exception?.GetBaseException() ?? new TimeoutException("Document close did not terminate."));
                }
            }
            finally
            {
                canDelete = !UGUILayoutRuntime.Busy;
                if (stateCaptured)
                {
                    Safe(() => UGUILayoutRuntime.SetEnabled(false), failures);
                    UGUILayoutRuntime.AdmissionFailure = admission; UGUILayoutRuntime.CaptureOwnerGuard = owner;
                    Safe(() => UGUILayoutRuntime.SetEnabled(enabled), failures); stateCaptured = false;
                }
                if (stage != null && ReferenceEquals(PrefabStageUtility.GetCurrentPrefabStage(), stage))
                {
                    if (autoSaveCaptured) Safe(() => AutoSave.SetValue(stage, oldAutoSave), failures);
                    if (canDelete) { Safe(() => stage.ClearDirtiness(), failures); Safe(StageUtility.GoToMainStage, failures); }
                }
                if (canDelete && scene.IsValid()) Safe(() => EditorSceneManager.ClosePreviewScene(scene), failures);
                if (canDelete && !string.IsNullOrEmpty(folder) && folder.StartsWith("Assets/__UPilotUGUIDocuments_", StringComparison.Ordinal)) Safe(() => AssetDatabase.DeleteAsset(folder), failures);
                documentIds.Clear();
            }
            if (!canDelete) failures.Add(new InvalidOperationException("Owned UGUI work is still active; fixture assets retained at " + folder));
            string project = Path.GetFullPath(Path.Combine(Application.dataPath, "..")); string key;
            using (var sha = System.Security.Cryptography.SHA256.Create()) key = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(project))).Replace("-", "").ToLowerInvariant();
            if (canDelete) foreach (string guid in metadataGuids) Safe(() => EditorPrefs.DeleteKey("UPilot.UGUILayout.Local." + key + "." + guid), failures);
            var metadataSnapshot = metadataGuids.ToArray(); var imageSnapshot = temporaryImages.ToArray(); var backupSnapshot = backups.ToArray();
            var cleanup = !canDelete ? Task.CompletedTask : Task.Run(() => {
                foreach (string guid in metadataSnapshot) { string path = Path.Combine(project, ".upilot/plugins/ugui-layout/documents", guid + ".json"); if (File.Exists(path)) File.Delete(path); }
                foreach (string path in imageSnapshot) if (File.Exists(path)) File.Delete(path);
                string allowed = Path.GetFullPath(Path.Combine(project, ".upilot/backups/ugui-layout")) + Path.DirectorySeparatorChar;
                foreach (string path in backupSnapshot) if (!string.IsNullOrEmpty(path) && Path.GetFullPath(path).StartsWith(allowed, StringComparison.OrdinalIgnoreCase) && File.Exists(path)) File.Delete(path);
            });
            while (!cleanup.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
            if (!cleanup.IsCompleted || cleanup.IsCanceled || cleanup.IsFaulted) failures.Add(cleanup.Exception?.GetBaseException() ?? new TimeoutException("Fixture file cleanup remains unverified."));
            if (cleanup.IsCompleted) { metadataGuids.Clear(); backups.Clear(); temporaryImages.Clear(); }
            foreach (var failure in failures) Debug.LogException(new InvalidOperationException("UGUI document fixture cleanup failed; original test failure is retained.", failure));
        }
        private static void Safe(Action action, List<Exception> failures) { try { action(); } catch (Exception error) { failures.Add(error); } }
        private void Open()
        {
            stage = PrefabStageUtility.OpenPrefab(prefabPath); Assert.That(stage, Is.Not.Null); Assert.That(AutoSave, Is.Not.Null); Assert.That(AutoSave.GetSetMethod(true), Is.Not.Null);
            oldAutoSave = (bool)AutoSave.GetValue(stage); autoSaveCaptured = true; AutoSave.SetValue(stage, false);
        }
        private static LayoutApplyRequest Apply(LayoutPlanView plan) => new LayoutApplyRequest { requestId = Guid.NewGuid().ToString("D"), planId = plan.planId, token = plan.token };
        private IEnumerator Await(Task task)
        {
            while (!task.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(task.IsCompleted, Is.True, "Original task exceeded its observation budget.");
            if (task.IsFaulted) throw task.Exception.GetBaseException(); Assert.That(task.IsCanceled, Is.False);
        }

        private static Func<string, string> AssetProbeDocumentGuard()
        {
            Type adapter = null;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                adapter = assembly.GetType("CodingRiver.UPilot.AssetProbeLayoutAdapter", false);
                if (adapter != null) break;
            }
            if (adapter == null) Assert.Ignore("Optional AssetProbe/UGUILayout integration is not compiled in this configuration.");
            var method = adapter.GetMethod("DocumentAdmissionFailure", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null);
            return (Func<string, string>)Delegate.CreateDelegate(typeof(Func<string, string>), method);
        }

        [UnityTest] public IEnumerator AssetProbeDocumentGuardBlocksLiveStageAndReleasesClosedDocumentWithoutSaving()
        {
            var guard = AssetProbeDocumentGuard();
            Open(); var root = stage.prefabContentsRoot.GetComponent<RectTransform>();
            var document = UGUILayoutRuntime.AttachDocument(root); documentIds.Add(document.documentId);
            var child = root.GetChild(0); child.localPosition = new Vector3(57, 0, 0); EditorSceneManager.MarkSceneDirty(stage.scene);
            string documentBefore = JsonUtility.ToJson(UGUILayoutRuntime.QueryDocuments(limit: 500));
            for (int repeat = 0; repeat < 2; repeat++)
            {
                Assert.That(guard(prefabPath), Does.Contain(prefabPath));
                Assert.That(guard(folder + "/unrelated.prefab"), Is.Null);
            }
            Assert.That(JsonUtility.ToJson(UGUILayoutRuntime.QueryDocuments(limit: 500)), Is.EqualTo(documentBefore));
            Assert.That(PrefabStageUtility.GetCurrentPrefabStage(), Is.SameAs(stage));
            Assert.That(stage.scene.isDirty, Is.True); Assert.That(child.localPosition.x, Is.EqualTo(57));
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).transform.GetChild(0).localPosition.x, Is.Zero);
            var preview = UGUILayoutRuntime.PreviewAsync(new LayoutRequest { operation = "document.close", parameters = new LayoutParameters { documentId = document.documentId } });
            yield return Await(preview);
            var close = UGUILayoutRuntime.ApplyAsync(Apply(preview.Result)); yield return Await(close);
            Assert.That(close.Result.status, Is.EqualTo("completed"), close.Result.message); documentIds.Remove(document.documentId);
            Assert.That(guard(prefabPath), Is.Null, "Only the layout document guard is released; native Stage admission remains a separate check.");
            Assert.That(PrefabStageUtility.GetCurrentPrefabStage(), Is.SameAs(stage));
            Assert.That(stage.scene.isDirty, Is.True); Assert.That(child.localPosition.x, Is.EqualTo(57));
        }

        [Test] public void AssetProbeDocumentGuardDoesNotBlockPersistentAssetOrDestroyedDocumentRoot()
        {
            var guard = AssetProbeDocumentGuard();
            var persistent = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).GetComponent<RectTransform>();
            var assetDocument = UGUILayoutRuntime.AttachDocument(persistent); documentIds.Add(assetDocument.documentId);
            Assert.That(EditorUtility.IsPersistent(UGUILayoutIdentity.Resolve(assetDocument.rootId)), Is.True);
            Assert.That(guard(prefabPath), Is.Null);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(persistent.gameObject, scene);
            var liveDocument = UGUILayoutRuntime.AttachDocument(instance.GetComponent<RectTransform>()); documentIds.Add(liveDocument.documentId);
            Assert.That(guard(prefabPath), Does.Contain(prefabPath));
            Object.DestroyImmediate(instance);
            Assert.That(UGUILayoutIdentity.Resolve(liveDocument.rootId), Is.Null);
            Assert.That(guard(prefabPath), Is.Null, "Stale document metadata is not a live editing owner.");
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath), Is.Not.Null);
        }

        [TestCase(false)] [TestCase(true)]
        public void AssetProbeDocumentGuardBlocksSavedSceneForPlainAndPrefabLayoutRoots(bool prefabInstance)
        {
            var guard = AssetProbeDocumentGuard();
            string scenePath = folder + "/layout.unity";
            Assert.That(AssetDatabase.CopyAsset("Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/AssetProbeEmpty.unity", scenePath), Is.True);
            var original = SceneManager.GetActiveScene(); bool originalDirty = original.isDirty;
            Scene owned = default;
            try
            {
                owned = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
                GameObject root;
                if (prefabInstance) root = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath), owned);
                else { root = new GameObject("Scene layout", typeof(RectTransform)); SceneManager.MoveGameObjectToScene(root, owned); }
                Assert.That(EditorSceneManager.SaveScene(owned), Is.True);
                var document = UGUILayoutRuntime.AttachDocument(root.GetComponent<RectTransform>()); documentIds.Add(document.documentId);
                Assert.That(document.assetPath, Is.EqualTo(prefabInstance ? prefabPath : ""), "Scene ownership cannot be determined from document.assetPath alone.");
                root.transform.localPosition = new Vector3(29, 0, 0); EditorSceneManager.MarkSceneDirty(owned);
                Assert.That(guard(scenePath), Does.Contain(scenePath));
                Assert.That(guard(folder + "/unrelated.unity"), Is.Null);
                Assert.That(root.transform.localPosition.x, Is.EqualTo(29)); Assert.That(owned.isDirty, Is.True);
                Assert.That(original.isDirty, Is.EqualTo(originalDirty));
            }
            finally
            {
                if (owned.IsValid() && owned.isLoaded) EditorSceneManager.CloseScene(owned, true);
                if (original.IsValid() && original.isLoaded) SceneManager.SetActiveScene(original);
            }
            Assert.That(guard(scenePath), Is.Null, "A closed scene leaves no live document owner.");
        }

        [UnityTest] public IEnumerator AutoSavePolicyRejectsEditOnlyAndObservesNativeSave()
        {
            Open(); AutoSave.SetValue(stage, true); var rect = (RectTransform)stage.prefabContentsRoot.transform.GetChild(0);
            LogAssert.Expect(LogType.Exception, new Regex("UGUI_PREFAB_AUTOSAVE"));
            var rejected = UGUILayoutRuntime.PreviewAsync(new LayoutRequest { operation = "move", targets = new[] { UGUILayoutIdentity.Id(rect) }, parameters = new LayoutParameters { x = 5, persistencePolicy = "editOnly" } });
            Assert.That(rejected.IsCompleted, Is.True); Assert.That(rejected.IsFaulted, Is.True); StringAssert.Contains("UGUI_PREFAB_AUTOSAVE", rejected.Exception.GetBaseException().Message);
            bool saved = false; Action<GameObject> observe = value => { if (value == stage.prefabContentsRoot) saved = true; }; PrefabStage.prefabSaved += observe;
            try
            {
                var preview = UGUILayoutRuntime.PreviewAsync(new LayoutRequest { operation = "move", targets = new[] { UGUILayoutIdentity.Id(rect) }, parameters = new LayoutParameters { x = 19, persistencePolicy = "respectStage" } }); yield return Await(preview);
                var apply = UGUILayoutRuntime.ApplyAsync(Apply(preview.Result)); yield return Await(apply); Assert.That(apply.Result.edited, Is.EqualTo("verified")); Assert.That(apply.Result.saved, Is.EqualTo("unverified"));
                double saveDeadline = Math.Min(deadline, EditorApplication.timeSinceStartup + 15); while (!saved && EditorApplication.timeSinceStartup < saveDeadline) yield return null;
                Assert.That(saved, Is.True, "Native Auto Save receipt was not observed.");
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).transform.GetChild(0).localPosition.x, Is.EqualTo(19).Within(.01));
            }
            finally { PrefabStage.prefabSaved -= observe; }
        }
        [Test] public async Task ExplicitSaveReadsBackChangedPrefabAndRetainsBackup()
        {
            Open(); var rect = (RectTransform)stage.prefabContentsRoot.transform.GetChild(0); var document = UGUILayoutRuntime.AttachDocument(stage.prefabContentsRoot.GetComponent<RectTransform>()); documentIds.Add(document.documentId);
            var edit = await UGUILayoutRuntime.PreviewAsync(new LayoutRequest { operation = "move", targets = new[] { UGUILayoutIdentity.Id(rect) }, parameters = new LayoutParameters { x = 23, persistencePolicy = "editOnly" } }); await UGUILayoutRuntime.ApplyAsync(Apply(edit));
            var save = await UGUILayoutRuntime.PreviewAsync(new LayoutRequest { operation = "document.save", parameters = new LayoutParameters { documentId = document.documentId, persistencePolicy = "editOnly" } });
            var result = await UGUILayoutRuntime.ApplyAsync(Apply(save)); Assert.That(result.status, Is.EqualTo("completed"), result.message); metadataGuids.Add(result.objects[0]); backups.Add(result.objects[2]);
            Assert.That(result.saved, Is.EqualTo("verified")); Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).transform.GetChild(0).localPosition.x, Is.EqualTo(23).Within(.01));
            Assert.That(await Task.Run(() => File.Exists(result.objects[2])), Is.True);
        }
        [Test] public async Task SaveAsDistinguishesPlainPrefabAndVariantWithoutUnpackingSource()
        {
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath), scene);
            var document = UGUILayoutRuntime.AttachDocument(instance.GetComponent<RectTransform>()); documentIds.Add(document.documentId);
            foreach (string kind in new[] { "prefab", "variant" })
            {
                string path = folder + "/" + kind + ".prefab";
                var plan = await UGUILayoutRuntime.PreviewAsync(new LayoutRequest { operation = "document.saveAs", parameters = new LayoutParameters { documentId = document.documentId, assetPath = path, saveMode = kind } });
                var result = await UGUILayoutRuntime.ApplyAsync(Apply(plan)); Assert.That(result.status, Is.EqualTo("completed"), result.message); metadataGuids.Add(result.objects[0]);
                Assert.That(result.saved, Is.EqualTo("verified")); Assert.That(PrefabUtility.GetPrefabAssetType(AssetDatabase.LoadAssetAtPath<GameObject>(path)), Is.EqualTo(kind == "variant" ? PrefabAssetType.Variant : PrefabAssetType.Regular));
                Assert.That(PrefabUtility.IsPartOfPrefabInstance(instance), Is.True);
            }
        }
        [Test] public async Task ReferenceFitAndNativeSizePreservePixelDimensions()
        {
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath), scene);
            var root = instance.GetComponent<RectTransform>(); root.sizeDelta = new Vector2(800, 600);
            var document = UGUILayoutRuntime.AttachDocument(root); documentIds.Add(document.documentId); metadataGuids.Add(document.assetGuid);
            var texture = new Texture2D(80, 40, TextureFormat.RGBA32, false); byte[] png;
            try { png = texture.EncodeToPNG(); } finally { Object.DestroyImmediate(texture); }
            string source = Path.Combine(Path.GetTempPath(), "upilot-ugui-reference-" + Guid.NewGuid().ToString("N") + ".png"); temporaryImages.Add(source); await Task.Run(() => File.WriteAllBytes(source, png));
            var add = await UGUILayoutRuntime.PreviewAsync(new LayoutRequest { operation = "reference.add", parameters = new LayoutParameters { documentId = document.documentId, assetPath = source, nativeSize = true } });
            var added = await UGUILayoutRuntime.ApplyAsync(Apply(add)); Assert.That(added.status, Is.EqualTo("completed"), added.message); string id = added.objects[0];
            var fit = await UGUILayoutRuntime.PreviewAsync(new LayoutRequest { operation = "reference.update", parameters = new LayoutParameters { documentId = document.documentId, referenceImageId = id, mode = "fit" } }); await UGUILayoutRuntime.ApplyAsync(Apply(fit));
            var reference = UGUILayoutRuntime.QueryReferences(document.documentId).references[0]; Assert.That(reference.width, Is.EqualTo(800).Within(.01)); Assert.That(reference.height, Is.EqualTo(400).Within(.01)); Assert.That(reference.pixelWidth, Is.EqualTo(80)); Assert.That(reference.pixelHeight, Is.EqualTo(40));
            var native = await UGUILayoutRuntime.PreviewAsync(new LayoutRequest { operation = "reference.update", parameters = new LayoutParameters { documentId = document.documentId, referenceImageId = id, nativeSize = true } }); await UGUILayoutRuntime.ApplyAsync(Apply(native));
            reference = UGUILayoutRuntime.QueryReferences(document.documentId).references[0]; Assert.That(reference.width, Is.EqualTo(80)); Assert.That(reference.height, Is.EqualTo(40));
        }
        [Test] public void StageIdentityResolvesCurrentObjectButNeverRebindsReopenedStage()
        {
            Open(); var child = (RectTransform)stage.prefabContentsRoot.transform.GetChild(0); string first = UGUILayoutIdentity.Id(child);
            Assert.That(UGUILayoutIdentity.Rect(first), Is.SameAs(child)); Assert.That(UGUILayoutIdentity.Id(child), Is.EqualTo(first));
            AutoSave.SetValue(stage, oldAutoSave); stage.ClearDirtiness(); StageUtility.GoToMainStage(); stage = null;
            Open(); var replacement = (RectTransform)stage.prefabContentsRoot.transform.GetChild(0);
            Assert.That(UGUILayoutIdentity.Resolve(first), Is.Null); Assert.That(UGUILayoutIdentity.Id(replacement), Is.Not.EqualTo(first));
        }
        [Test] public async Task OpenSameDirtyPrefabWithDiscardRecreatesSavedContents()
        {
            Open(); var child = (RectTransform)stage.prefabContentsRoot.transform.GetChild(0); string originalId = UGUILayoutIdentity.Id(child);
            child.localPosition = new Vector3(88, 0, 0); EditorSceneManager.MarkSceneDirty(stage.scene);
            var plan = await UGUILayoutRuntime.PreviewAsync(new LayoutRequest { operation = "document.open", parameters = new LayoutParameters { assetPath = prefabPath, unsavedPolicy = "discard" } });
            var result = await UGUILayoutRuntime.ApplyAsync(Apply(plan)); stage = PrefabStageUtility.GetCurrentPrefabStage();
            Assert.That(result.status, Is.EqualTo("completed"), result.message); documentIds.Add(result.objects[0]);
            Assert.That(stage.prefabContentsRoot.transform.GetChild(0).localPosition.x, Is.EqualTo(0).Within(.01));
            Assert.That(UGUILayoutIdentity.Resolve(originalId), Is.Null);
        }
    }
}
