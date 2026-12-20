using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Codingriver.AssetProbe.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class SpriteReplaceServiceTests
    {
        private string folder;
        private Sprite source, target;
        private Scene originalScene, fixtureScene;
        private string originalPath;
        private bool originalDirty, enabled;
        private int[] originalRoots;
        private Func<string> admission;
        private Action<string, Exception> logger;
        private Func<string, string> documentAdmission;
        private TaskCompletionSource<bool> release;
        private double deadline;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            Assert.That(AuditPluginRuntime.Observe().hasActiveWork, Is.False);
            enabled = AuditPluginRuntime.Observe().enabled;
            admission = AuditPluginRuntime.AdmissionFailure;
            logger = SpriteReplaceService.FailureLogger;
            documentAdmission = SpriteReplaceService.DocumentAdmissionFailure;
            AuditPluginRuntime.AdmissionFailure = () => null;
            SpriteReplaceService.FailureLogger = null;
            SpriteReplaceService.DocumentAdmissionFailure = null;
            AuditPluginRuntime.SetEnabled(true);
            originalScene = SceneManager.GetActiveScene();
            originalPath = originalScene.path;
            originalDirty = originalScene.isDirty;
            originalRoots = originalScene.GetRootGameObjects().Select(value => value.GetInstanceID()).OrderBy(value => value).ToArray();
            folder = "Assets/__SpriteReplaceTests_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder));
            string scenePath = folder + "/fixture.unity";
            Assert.That(AssetDatabase.CopyAsset("Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/AssetProbeEmpty.unity", scenePath), Is.True);
            fixtureScene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
            SceneManager.SetActiveScene(fixtureScene);
            source = CreateSprite("source");
            target = CreateSprite("target");
            deadline = EditorApplication.timeSinceStartup + 45;
            do { yield return null; } while ((EditorApplication.isUpdating || EditorApplication.isCompiling) && EditorApplication.timeSinceStartup < deadline);
            Assert.That(EditorApplication.isUpdating || EditorApplication.isCompiling, Is.False);
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            SpriteReplaceService.BeforeHashAsync = null;
            SpriteReplaceService.BeforeSave = null;
            SpriteReplaceService.BeforeVerification = null;
            SpriteReplaceService.SavePrefabOverride = null;
            release?.TrySetResult(true);
            SpriteReplaceService.Interrupt("fixture_cleanup");
            while (SpriteReplaceService.Observe().hasActiveWork && EditorApplication.timeSinceStartup < deadline) yield return null;
            bool drained = !SpriteReplaceService.Observe().hasActiveWork;
            AuditPluginRuntime.AdmissionFailure = admission;
            SpriteReplaceService.FailureLogger = logger;
            SpriteReplaceService.DocumentAdmissionFailure = documentAdmission;
            AuditPluginRuntime.SetEnabled(enabled);
            if (originalScene.IsValid() && originalScene.isLoaded) SceneManager.SetActiveScene(originalScene);
            if (fixtureScene.IsValid() && fixtureScene.isLoaded) EditorSceneManager.CloseScene(fixtureScene, true);
            if (!string.IsNullOrEmpty(folder)) AssetDatabase.DeleteAsset(folder);
            Assert.That(drained, Is.True, "Original operation failed to release its owned resources within the test deadline.");
            Assert.That(originalScene.path, Is.EqualTo(originalPath));
            Assert.That(originalScene.isDirty, Is.EqualTo(originalDirty));
            CollectionAssert.AreEqual(originalRoots, originalScene.GetRootGameObjects().Select(value => value.GetInstanceID()).OrderBy(value => value).ToArray());
        }

        private Sprite CreateSprite(string name)
        {
            string path = folder + "/" + name + ".png";
            var texture = new Texture2D(2, 2);
            try { File.WriteAllBytes(path, texture.EncodeToPNG()); }
            finally { Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Sprite>(path);
        }

        private string Prefab(string name)
        {
            var root = new GameObject(name);
            root.AddComponent<SpriteRenderer>().sprite = source;
            root.GetComponent<SpriteRenderer>().color = Color.magenta;
            root.transform.localPosition = new Vector3(2, 3, 4);
            string path = folder + "/" + name + ".prefab";
            try { PrefabUtility.SaveAsPrefabAsset(root, path); }
            finally { Object.DestroyImmediate(root); }
            return path;
        }

        private static SpriteAssetReference Reference(Sprite sprite)
        {
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long id);
            return new SpriteAssetReference { guid = guid, localFileId = id.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        }

        private SpriteReplaceRequest Request(params string[] paths) => new SpriteReplaceRequest
        { requestId = Guid.NewGuid().ToString("N"), paths = paths, source = Reference(source), target = Reference(target), includeImage = false };

        private IEnumerator Terminal(string id)
        {
            while (!SpriteReplaceService.Status(id).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(SpriteReplaceService.Status(id).terminal, Is.True, "Original task did not complete under its observation deadline.");
        }

        private AssetOperationStatus Apply(AssetOperationStatus preview) => SpriteReplaceService.Apply(new SpriteReplaceApplyRequest
        { requestId = Guid.NewGuid().ToString("N"), planId = preview.planId, token = preview.token });

        [UnityTest]
        public IEnumerator FlowSpritePreviewFaultReachesFrozenOwnerOnce()
        {
            string path = Prefab("flow-failure");
            var marker = new IOException("sprite preview " + path);
            var delivered = new List<Exception>();
            var failures = new PackageOperationFailures((error, operation) => delivered.Add(error));
            bool afterAdmission = false;
            var authorization = new AssetOperationAuthorization {
                ownerId = "flow:test", parentScope = "test", failures = failures, remainingSeconds = () => 60,
                admissionGuard = () => { }, businessGuard = () => { if (afterAdmission) throw marker; }, releaseGuard = () => { }
            };
            var accepted = SpriteReplaceService.Preview(Request(path), authorization);
            afterAdmission = true;
            yield return Terminal(accepted.operationTaskId);
            Assert.That(SpriteReplaceService.Status(accepted.operationTaskId).status, Is.EqualTo("failed"));
            Assert.That(failures.Original, Is.SameAs(marker));
            Assert.That(delivered, Is.EqualTo(new[] { marker }));
            Assert.That(SpriteReplaceService.Observe().hasActiveWork, Is.False);
            LogAssert.NoUnexpectedReceived();
        }

        [UnityTest]
        public IEnumerator PreviewIsReadOnly_ApplyChangesOnlySprite_ConsumesPlan()
        {
            string path = Prefab("plain");
            byte[] before = File.ReadAllBytes(path);
            DateTime timestamp = File.GetLastWriteTimeUtc(path);
            var preview = SpriteReplaceService.Preview(Request(path));
            yield return Terminal(preview.operationTaskId);
            preview = SpriteReplaceService.Status(preview.operationTaskId);
            Assert.That(preview.status, Is.EqualTo("completed"), preview.error);
            Assert.That(preview.selectedCount, Is.EqualTo(1));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
            Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(timestamp));
            Assert.That(EditorUtility.IsDirty(AssetDatabase.LoadAssetAtPath<GameObject>(path)), Is.False);
            var apply = Apply(preview);
            yield return Terminal(apply.operationTaskId);
            var status = SpriteReplaceService.Status(apply.operationTaskId);
            Assert.That(status.status, Is.EqualTo("completed"), status.error);
            Assert.That(status.savedCount, Is.EqualTo(1));
            Assert.That(status.verifiedCount, Is.EqualTo(1));
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Assert.That(asset.GetComponent<SpriteRenderer>().sprite, Is.EqualTo(target));
            Assert.That(asset.GetComponent<SpriteRenderer>().color, Is.EqualTo(Color.magenta));
            Assert.That(asset.transform.localPosition, Is.EqualTo(new Vector3(2, 3, 4)));
            Assert.Throws<InvalidOperationException>(() => Apply(preview));
        }

        [UnityTest]
        public IEnumerator NewSelectionPreview_ExcludesDirectRows_WithoutMutatingOldPlan()
        {
            string first = Prefab("a"), second = Prefab("b");
            var request = Request(first, second);
            var preview = SpriteReplaceService.Preview(request);
            yield return Terminal(preview.operationTaskId);
            var rows = SpriteReplaceService.Results(preview.operationTaskId).items;
            Assert.That(rows.Count, Is.EqualTo(2));
            request.requestId = Guid.NewGuid().ToString("N");
            request.selectedItemIds = new[] { rows.Single(row => row.assetPath == first).itemId };
            var newPreview = SpriteReplaceService.Preview(request);
            yield return Terminal(newPreview.operationTaskId);
            newPreview = SpriteReplaceService.Status(newPreview.operationTaskId);
            Assert.That(newPreview.selectedCount, Is.EqualTo(1));
            Assert.That(newPreview.planId, Is.Not.EqualTo(SpriteReplaceService.Status(preview.operationTaskId).planId));
            var apply = Apply(newPreview);
            yield return Terminal(apply.operationTaskId);
            Assert.That(SpriteReplaceService.Status(apply.operationTaskId).status, Is.EqualTo("completed"));
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(first).GetComponent<SpriteRenderer>().sprite, Is.EqualTo(target));
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(second).GetComponent<SpriteRenderer>().sprite, Is.EqualTo(source));
        }

        [UnityTest]
        public IEnumerator NestedRepeatedInstancesAndVariant_PropagateFromOneSource()
        {
            string basePath = Prefab("base");
            var baseAsset = AssetDatabase.LoadAssetAtPath<GameObject>(basePath);
            var parent = new GameObject("outer");
            string nestedPath = folder + "/outer.prefab";
            try
            {
                for (int index = 0; index < 2; index++)
                {
                    var nested = (GameObject)PrefabUtility.InstantiatePrefab(baseAsset, fixtureScene);
                    nested.transform.SetParent(parent.transform, false);
                }
                PrefabUtility.SaveAsPrefabAsset(parent, nestedPath);
            }
            finally { Object.DestroyImmediate(parent); }
            var variant = (GameObject)PrefabUtility.InstantiatePrefab(baseAsset, fixtureScene);
            string variantPath = folder + "/variant.prefab";
            try { PrefabUtility.SaveAsPrefabAsset(variant, variantPath); }
            finally { Object.DestroyImmediate(variant); }
            var preview = SpriteReplaceService.Preview(Request(nestedPath, variantPath, basePath));
            yield return Terminal(preview.operationTaskId);
            preview = SpriteReplaceService.Status(preview.operationTaskId);
            Assert.That(preview.status, Is.EqualTo("completed"), preview.error);
            Assert.That(preview.directCount, Is.EqualTo(1));
            Assert.That(preview.inheritedCount, Is.EqualTo(3));
            Assert.That(SpriteReplaceService.Results(preview.operationTaskId).items.Select(row => row.itemId).Distinct().Count(), Is.EqualTo(4));
            var apply = Apply(preview);
            yield return Terminal(apply.operationTaskId);
            var status = SpriteReplaceService.Status(apply.operationTaskId);
            Assert.That(status.status, Is.EqualTo("completed"), status.error);
            Assert.That(status.savedCount, Is.EqualTo(1));
            foreach (string path in new[] { basePath, nestedPath, variantPath })
                foreach (var renderer in AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponentsInChildren<SpriteRenderer>(true))
                    Assert.That(renderer.sprite, Is.EqualTo(target));
        }

        [UnityTest]
        public IEnumerator SourceOutsideScope_BlocksApplyWithoutCreatingOverride()
        {
            string basePath = Prefab("base");
            var variant = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(basePath), fixtureScene);
            string path = folder + "/variant.prefab";
            try { PrefabUtility.SaveAsPrefabAsset(variant, path); }
            finally { Object.DestroyImmediate(variant); }
            byte[] original = File.ReadAllBytes(path);
            var preview = SpriteReplaceService.Preview(Request(path));
            yield return Terminal(preview.operationTaskId);
            preview = SpriteReplaceService.Status(preview.operationTaskId);
            Assert.That(preview.blockedCount, Is.EqualTo(1), preview.error);
            Assert.That(preview.token, Is.Null.Or.Empty);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
            Assert.Throws<InvalidOperationException>(() => Apply(preview));
        }

        [UnityTest]
        public IEnumerator ExistingVariantOverride_IsPreservedWhenReplacementEqualsBase()
        {
            string basePath = Prefab("base");
            GameObject contents = PrefabUtility.LoadPrefabContents(basePath);
            try { contents.GetComponent<SpriteRenderer>().sprite = target; PrefabUtility.SaveAsPrefabAsset(contents, basePath); }
            finally { PrefabUtility.UnloadPrefabContents(contents); }
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(basePath), fixtureScene);
            string variantPath = folder + "/variant.prefab";
            try
            {
                var renderer = instance.GetComponent<SpriteRenderer>();
                renderer.sprite = source;
                PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
                PrefabUtility.SaveAsPrefabAsset(instance, variantPath);
            }
            finally { Object.DestroyImmediate(instance); }
            Assert.That(new SerializedObject(AssetDatabase.LoadAssetAtPath<GameObject>(variantPath).GetComponent<SpriteRenderer>()).FindProperty("m_Sprite").prefabOverride, Is.True);
            var preview = SpriteReplaceService.Preview(Request(variantPath));
            yield return Terminal(preview.operationTaskId);
            preview = SpriteReplaceService.Status(preview.operationTaskId);
            Assert.That(preview.status, Is.EqualTo("completed"), preview.error);
            Assert.That(preview.directCount, Is.EqualTo(1));
            Assert.That(SpriteReplaceService.Results(preview.operationTaskId).items.Single().existingOverride, Is.True);
            var apply = Apply(preview);
            yield return Terminal(apply.operationTaskId);
            var status = SpriteReplaceService.Status(apply.operationTaskId);
            Assert.That(status.status, Is.EqualTo("completed"), status.error);
            var saved = AssetDatabase.LoadAssetAtPath<GameObject>(variantPath).GetComponent<SpriteRenderer>();
            Assert.That(saved.sprite, Is.EqualTo(target));
            Assert.That(new SerializedObject(saved).FindProperty("m_Sprite").prefabOverride, Is.True,
                "Same-value explicit override is not an instruction to revert.");
        }

        [UnityTest]
        public IEnumerator ImageReplacement_PreservesRectColorMaterialAndImageType()
        {
            Type imageType = AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType("UnityEngine.UI.Image", false)).FirstOrDefault(type => type != null);
            if (imageType == null || AuditUiAccess.Provider == null) Assert.Ignore("Optional UGUI provider is absent; this test does not claim Image coverage.");
            var root = new GameObject("image", typeof(RectTransform));
            string path = folder + "/image.prefab";
            try
            {
                var rect = root.GetComponent<RectTransform>();
                rect.anchorMin = new Vector2(0.2f, 0.3f);
                rect.anchorMax = new Vector2(0.7f, 0.9f);
                rect.sizeDelta = new Vector2(65, 103);
                var image = root.AddComponent(imageType);
                var serialized = new SerializedObject(image);
                serialized.FindProperty("m_Sprite").objectReferenceValue = source;
                serialized.FindProperty("m_Color").colorValue = Color.cyan;
                serialized.FindProperty("m_Type").intValue = 1;
                serialized.FindProperty("m_PreserveAspect").boolValue = true;
                serialized.ApplyModifiedPropertiesWithoutUndo();
                PrefabUtility.SaveAsPrefabAsset(root, path);
            }
            finally { Object.DestroyImmediate(root); }
            var before = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Object material = new SerializedObject(before.GetComponent(imageType)).FindProperty("m_Material").objectReferenceValue;
            var request = Request(path);
            request.includeImage = true;
            request.includeSpriteRenderer = false;
            var preview = SpriteReplaceService.Preview(request);
            yield return Terminal(preview.operationTaskId);
            preview = SpriteReplaceService.Status(preview.operationTaskId);
            Assert.That(preview.status, Is.EqualTo("completed"), preview.error);
            var apply = Apply(preview);
            yield return Terminal(apply.operationTaskId);
            Assert.That(SpriteReplaceService.Status(apply.operationTaskId).status, Is.EqualTo("completed"), SpriteReplaceService.Status(apply.operationTaskId).error);
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            var saved = new SerializedObject(asset.GetComponent(imageType));
            Assert.That(saved.FindProperty("m_Sprite").objectReferenceValue, Is.EqualTo(target));
            Assert.That(saved.FindProperty("m_Color").colorValue, Is.EqualTo(Color.cyan));
            Assert.That(saved.FindProperty("m_Type").intValue, Is.EqualTo(1));
            Assert.That(saved.FindProperty("m_PreserveAspect").boolValue, Is.True);
            Assert.That(saved.FindProperty("m_Material").objectReferenceValue, Is.EqualTo(material));
            Assert.That(asset.GetComponent<RectTransform>().anchorMin, Is.EqualTo(new Vector2(0.2f, 0.3f)));
            Assert.That(asset.GetComponent<RectTransform>().anchorMax, Is.EqualTo(new Vector2(0.7f, 0.9f)));
            Assert.That(asset.GetComponent<RectTransform>().sizeDelta, Is.EqualTo(new Vector2(65, 103)));
        }

        [UnityTest]
        public IEnumerator MultipleSpriteSubresources_UseFileId_AndIncludeInactiveByDefault()
        {
            string texturePath = folder + "/multiple.png";
            var texture = new Texture2D(4, 2);
            try { File.WriteAllBytes(texturePath, texture.EncodeToPNG()); }
            finally { Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(texturePath, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(texturePath);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Multiple;
#pragma warning disable 618
            importer.spritesheet = new[]
            {
                new SpriteMetaData { name = "left", rect = new Rect(0, 0, 2, 2), pivot = Vector2.one * 0.5f },
                new SpriteMetaData { name = "right", rect = new Rect(2, 0, 2, 2), pivot = Vector2.one * 0.5f }
            };
#pragma warning restore 618
            importer.SaveAndReimport();
            var sprites = AssetDatabase.LoadAllAssetsAtPath(texturePath).OfType<Sprite>().OrderBy(sprite => sprite.name).ToArray();
            Assert.That(sprites.Length, Is.EqualTo(2));
            source = sprites[0];
            Assert.That(Reference(source).guid, Is.EqualTo(Reference(sprites[1]).guid));
            Assert.That(Reference(source).localFileId, Is.Not.EqualTo(Reference(sprites[1]).localFileId));
            var root = new GameObject("root");
            string path = folder + "/subresources.prefab";
            try
            {
                for (int index = 0; index < 2; index++)
                {
                    var child = new GameObject("same-name");
                    child.transform.SetParent(root.transform, false);
                    child.AddComponent<SpriteRenderer>().sprite = sprites[index];
                    child.SetActive(index != 0);
                }
                PrefabUtility.SaveAsPrefabAsset(root, path);
            }
            finally { Object.DestroyImmediate(root); }
            var preview = SpriteReplaceService.Preview(Request(path));
            yield return Terminal(preview.operationTaskId);
            preview = SpriteReplaceService.Status(preview.operationTaskId);
            Assert.That(preview.directCount, Is.EqualTo(1), preview.error);
            var apply = Apply(preview);
            yield return Terminal(apply.operationTaskId);
            Assert.That(SpriteReplaceService.Status(apply.operationTaskId).status, Is.EqualTo("completed"), SpriteReplaceService.Status(apply.operationTaskId).error);
            var values = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponentsInChildren<SpriteRenderer>(true).Select(renderer => renderer.sprite).ToArray();
            CollectionAssert.AreEquivalent(new[] { target, sprites[1] }, values);
        }

        [Test]
        public void SameSourceAndTarget_ReturnsNoOpWithoutSaveOrPlan()
        {
            string path = Prefab("plain");
            byte[] before = File.ReadAllBytes(path);
            var request = Request(path);
            request.target = Reference(source);
            var result = SpriteReplaceService.Preview(request);
            Assert.That(result.terminal, Is.True);
            Assert.That(result.status, Is.EqualTo("no_op"));
            Assert.That(result.token, Is.Null.Or.Empty);
            Assert.That(result.savedCount, Is.Zero);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        }

        [UnityTest]
        public IEnumerator ExternalEditInvalidatesPlanBeforeAnySave()
        {
            string path = Prefab("plain");
            var preview = SpriteReplaceService.Preview(Request(path));
            yield return Terminal(preview.operationTaskId);
            preview = SpriteReplaceService.Status(preview.operationTaskId);
            File.AppendAllText(path, "\n# external edit\n");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            int saves = 0;
            SpriteReplaceService.BeforeSave = _ => saves++;
            LogAssert.Expect(LogType.Exception, new Regex("(?s).*baseline_changed.*"));
            var apply = Apply(preview);
            yield return Terminal(apply.operationTaskId);
            Assert.That(SpriteReplaceService.Status(apply.operationTaskId).status, Is.EqualTo("failed"));
            Assert.That(saves, Is.Zero);
        }

        [UnityTest]
        public IEnumerator ReadOnlyTarget_CanPreviewButCannotApply()
        {
            string path = Prefab("readonly");
            FileAttributes attributes = File.GetAttributes(path);
            File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
            try
            {
                var preview = SpriteReplaceService.Preview(Request(path));
                yield return Terminal(preview.operationTaskId);
                preview = SpriteReplaceService.Status(preview.operationTaskId);
                Assert.That(preview.status, Is.EqualTo("completed"), preview.error);
                Assert.That(preview.selectedCount, Is.EqualTo(1));
                LogAssert.Expect(LogType.Exception, new Regex("(?s).*asset_read_only.*"));
                var apply = Apply(preview);
                yield return Terminal(apply.operationTaskId);
                var status = SpriteReplaceService.Status(apply.operationTaskId);
                Assert.That(status.status, Is.EqualTo("failed"));
                Assert.That(status.savedCount, Is.Zero);
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<SpriteRenderer>().sprite, Is.EqualTo(source));
            }
            finally { File.SetAttributes(path, attributes); }
        }

        [UnityTest]
        public IEnumerator ExternalEditDuringPreparedWrite_IsRejectedAtFinalSaveBoundary()
        {
            string path = Prefab("plain");
            var preview = SpriteReplaceService.Preview(Request(path));
            yield return Terminal(preview.operationTaskId);
            preview = SpriteReplaceService.Status(preview.operationTaskId);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0, saves = 0;
            SpriteReplaceService.BeforeHashAsync = () =>
            {
                if (System.Threading.Interlocked.Increment(ref reads) != 3) return Task.CompletedTask;
                started.TrySetResult(true);
                return release.Task;
            };
            SpriteReplaceService.BeforeSave = _ => saves++;
            var apply = Apply(preview);
            try
            {
                while (!started.Task.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(started.Task.IsCompleted, Is.True, "Final pre-save read must really suspend.");
                Assert.That(SpriteReplaceService.Status(apply.operationTaskId).terminal, Is.False);
                Assert.That(SpriteReplaceService.Observe().holdsUnityResources, Is.True, "Owned in-memory edits exist before final pre-save validation.");
                File.AppendAllText(path, "\n# external write while task owns loaded prefab contents\n");
                LogAssert.Expect(LogType.Exception, new Regex("(?s).*baseline_changed.*"));
            }
            finally { release.TrySetResult(true); }
            yield return Terminal(apply.operationTaskId);
            Assert.That(SpriteReplaceService.Status(apply.operationTaskId).status, Is.EqualTo("failed"));
            Assert.That(saves, Is.Zero);
        }

        [UnityTest]
        public IEnumerator SaveThrowsAfterEffect_StopsWithoutReadbackOrNextSave_NewPreviewIsIndependent()
        {
            string first = Prefab("a"), second = Prefab("b");
            var preview = SpriteReplaceService.Preview(Request(first, second));
            yield return Terminal(preview.operationTaskId);
            preview = SpriteReplaceService.Status(preview.operationTaskId);
            int saves = 0, verifications = 0;
            SpriteReplaceService.SavePrefabOverride = (root, path) =>
            {
                saves++;
                PrefabUtility.SaveAsPrefabAsset(root, path);
                throw new IOException("controlled_save_failure_after_effect");
            };
            SpriteReplaceService.BeforeVerification = _ => verifications++;
            LogAssert.Expect(LogType.Exception, new Regex("(?s).*controlled_save_failure_after_effect.*"));
            var apply = Apply(preview);
            yield return Terminal(apply.operationTaskId);
            var status = SpriteReplaceService.Status(apply.operationTaskId);
            Assert.That(status.status, Is.EqualTo("failed"));
            Assert.That(status.fileMayHaveChanged, Is.True);
            Assert.That(saves, Is.EqualTo(1));
            Assert.That(verifications, Is.Zero, "Failure must not trigger investigative readback.");
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(second).GetComponent<SpriteRenderer>().sprite, Is.EqualTo(source));
            SpriteReplaceService.SavePrefabOverride = null;
            SpriteReplaceService.BeforeVerification = null;
            var fresh = SpriteReplaceService.Preview(Request(first, second));
            yield return Terminal(fresh.operationTaskId);
            fresh = SpriteReplaceService.Status(fresh.operationTaskId);
            Assert.That(fresh.status, Is.EqualTo("completed"), fresh.error);
            Assert.That(fresh.directCount, Is.EqualTo(1), "Fresh preview must read current assets, not failed execution state.");
        }

        [UnityTest]
        public IEnumerator SuspendedRead_CancelRetainsOwnerUntilWorkerEnds_AndRejectsGuiWrite()
        {
            string path = Prefab("plain");
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SpriteReplaceService.BeforeHashAsync = () => { started.TrySetResult(true); return release.Task; };
            var preview = SpriteReplaceService.Preview(Request(path));
            try
            {
                while (!started.Task.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(started.Task.IsCompleted, Is.True);
                Assert.That(SpriteReplaceService.Status(preview.operationTaskId).terminal, Is.False);
                Assert.That(AuditPluginRuntime.BeginGuiWrite(out _), Is.False);
                Assert.Throws<InvalidOperationException>(() => SpriteReplaceService.Preview(Request(path)));
                SpriteReplaceService.Cancel(preview.operationTaskId);
                yield return null;
                Assert.That(SpriteReplaceService.Status(preview.operationTaskId).terminal, Is.False, "The actual read worker is still suspended.");
                Assert.That(SpriteReplaceService.Observe().hasActiveWork, Is.True);
            }
            finally { release.TrySetResult(true); }
            yield return Terminal(preview.operationTaskId);
            Assert.That(SpriteReplaceService.Status(preview.operationTaskId).status, Is.EqualTo("cancelled"));
            Assert.That(SpriteReplaceService.Observe().hasActiveWork, Is.False);
        }
    }
}
