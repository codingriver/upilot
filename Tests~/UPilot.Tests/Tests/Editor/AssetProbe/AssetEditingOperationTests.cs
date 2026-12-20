using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
    public sealed class AssetEditingOperationTests
    {
        private string folder;
        private Scene original, owned;
        private bool originalDirty, enabled;
        private int[] originalRoots;
        private Func<string> admission;
        private Func<string, string> documents;
        private Action<string, Exception> logger;
        private Sprite a, b, c;
        private double deadline;
        [UnitySetUp]
        public IEnumerator SetUp()
        {
            Assert.That(AuditPluginRuntime.Observe().hasActiveWork, Is.False);
            enabled = AuditPluginRuntime.Observe().enabled; admission = AuditPluginRuntime.AdmissionFailure; documents = SpriteReplaceService.DocumentAdmissionFailure; logger = SpriteReplaceService.FailureLogger;
            AuditPluginRuntime.SetEnabled(true); AuditPluginRuntime.AdmissionFailure = () => null; SpriteReplaceService.DocumentAdmissionFailure = null; SpriteReplaceService.FailureLogger = null;
            original = SceneManager.GetActiveScene(); originalDirty = original.isDirty; originalRoots = original.GetRootGameObjects().Select(go => go.GetInstanceID()).OrderBy(id => id).ToArray();
            folder = "Assets/__AssetEditingTests_" + Guid.NewGuid().ToString("N"); AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder));
            string scenePath = folder + "/fixture.unity";
            Assert.That(AssetDatabase.CopyAsset("Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/AssetProbeEmpty.unity", scenePath), Is.True);
            owned = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive); SceneManager.SetActiveScene(owned);
            a = Sprite("a"); b = Sprite("b"); c = Sprite("c"); deadline = EditorApplication.timeSinceStartup + 60;
            do { yield return null; } while ((EditorApplication.isUpdating || EditorApplication.isCompiling) && EditorApplication.timeSinceStartup < deadline);
        }
        [UnityTearDown]
        public IEnumerator TearDown()
        {
            AssetOperationService.Interrupt("fixture_cleanup");
            while (AssetOperationService.Observe().hasActiveWork && EditorApplication.timeSinceStartup < deadline) yield return null;
            bool drained = !AssetOperationService.Observe().hasActiveWork;
            AuditPluginRuntime.AdmissionFailure = admission; SpriteReplaceService.DocumentAdmissionFailure = documents; SpriteReplaceService.FailureLogger = logger; AuditPluginRuntime.SetEnabled(enabled);
            SceneManager.SetActiveScene(original); if (owned.IsValid() && owned.isLoaded) EditorSceneManager.CloseScene(owned, true);
            AssetDatabase.DeleteAsset(folder);
            Assert.That(drained, Is.True, "Original task/resource termination was not verified.");
            Assert.That(original.isDirty, Is.EqualTo(originalDirty));
            CollectionAssert.AreEqual(originalRoots, original.GetRootGameObjects().Select(go => go.GetInstanceID()).OrderBy(id => id).ToArray());
        }
        private Sprite Sprite(string name)
        {
            string path = folder + "/" + name + ".png"; var texture = new Texture2D(2, 2);
            try { File.WriteAllBytes(path, texture.EncodeToPNG()); } finally { Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport); var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite; importer.spriteImportMode = SpriteImportMode.Single; importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Sprite>(path);
        }
        private string Prefab(string name, Action<GameObject> configure = null)
        {
            var go = new GameObject(name); string path = folder + "/" + name + ".prefab";
            try { configure?.Invoke(go); PrefabUtility.SaveAsPrefabAsset(go, path); } finally { Object.DestroyImmediate(go); }
            return path;
        }
        private AssetOperationStatus Preview(string operation, object parameters) => AssetOperationService.Preview(new AssetOperationRequest { requestId = Guid.NewGuid().ToString("N"), operationId = operation, parametersJson = AssetExecutionJson.Write(parameters) });
        private IEnumerator Wait(string id)
        {
            while (!AssetOperationService.Status(id).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
            var result = AssetOperationService.Status(id); Assert.That(result.terminal, Is.True); Assert.That(result.status, Is.EqualTo("completed"), result.error);
        }
        private IEnumerator Apply(string previewId)
        {
            var plan = AssetOperationService.Status(previewId);
            Assert.That(plan.token, Is.Not.Null.And.Not.Empty, plan.error);
            var run = AssetOperationService.Apply(new AssetOperationApplyRequest { requestId = Guid.NewGuid().ToString("N"), planId = plan.planId, token = plan.token });
            yield return Wait(run.operationTaskId);
        }
        private IEnumerator Rejected(string id, string reason)
        {
            while (!AssetOperationService.Status(id).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
            var status = AssetOperationService.Status(id);
            Assert.That(status.terminal, Is.True); Assert.That(status.status, Is.EqualTo("failed"), status.error);
            Assert.That(status.error, Does.Contain(reason)); Assert.That(status.savedCount, Is.Zero); Assert.That(status.fileMayHaveChanged, Is.False);
        }
        [UnityTest]
        public IEnumerator PrefabRootRenameIsRejectedWhileExplicitChildRenamePersists()
        {
            string path = Prefab("root-name", go => new GameObject("child-before").transform.SetParent(go.transform, false));
            byte[] before = File.ReadAllBytes(path);
            LogAssert.Expect(LogType.Exception, new Regex("(?s).*prefab_root_name_requires_asset_move.*"));
            var preview = Preview("prefab_fields", new PrefabFieldsParameters { paths = new[] { path }, changes = new ObjectFieldChanges { setName = true, name = "after" } });
            yield return Rejected(preview.operationTaskId, "prefab_root_name_requires_asset_move");
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
            var child = AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.GetChild(0).gameObject;
            string selectedId = path + "|" + AssetOperationAssets.PrefabObjectId(child, path) + "|m_Name";
            preview = Preview("prefab_fields", new PrefabFieldsParameters { paths = new[] { path }, selectedItemIds = new[] { selectedId }, changes = new ObjectFieldChanges { setName = true, name = "after" } });
            yield return Wait(preview.operationTaskId); yield return Apply(preview.operationTaskId);
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Assert.That(asset.name, Is.EqualTo("root-name")); Assert.That(asset.transform.GetChild(0).name, Is.EqualTo("after"));
        }
        [UnityTest]
        public IEnumerator PrefabFieldsAndExactCollider_PreserveOtherFieldsAndOnlyWriteAfterPreview()
        {
            string path = Prefab("plain", go => { go.AddComponent<BoxCollider>().isTrigger = true; go.AddComponent<SphereCollider>().isTrigger = true; go.AddComponent<SpriteRenderer>().sprite = a; });
            byte[] originalBytes = File.ReadAllBytes(path);
            var preview = Preview("prefab_fields", new PrefabFieldsParameters { paths = new[] { path }, changes = new ObjectFieldChanges { setLayer = true, layer = 2 } });
            yield return Wait(preview.operationTaskId); CollectionAssert.AreEqual(originalBytes, File.ReadAllBytes(path));
            yield return Apply(preview.operationTaskId);
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path); Assert.That(asset.layer, Is.EqualTo(2)); Assert.That(asset.GetComponent<SpriteRenderer>().sprite, Is.EqualTo(a));
            preview = Preview("collider_trigger_off", new ColliderTriggerOffParameters { paths = new[] { path }, fields = new[] { new AssetFieldTarget { assetPath = path, objectId = AssetOperationAssets.PrefabObjectId(asset.GetComponent<BoxCollider>(), path), propertyPath = "m_IsTrigger" } } });
            yield return Wait(preview.operationTaskId); yield return Apply(preview.operationTaskId);
            asset = AssetDatabase.LoadAssetAtPath<GameObject>(path); Assert.That(asset.GetComponent<BoxCollider>().isTrigger, Is.False); Assert.That(asset.GetComponent<SphereCollider>().isTrigger, Is.True);
        }
        [UnityTest]
        public IEnumerator ReferenceMappingsUseOriginalValuesExactlyOnce()
        {
            string path = Prefab("mapping", go => { foreach (var sprite in new[] { a, b }) { var child = new GameObject("same"); child.transform.SetParent(go.transform, false); child.AddComponent<SpriteRenderer>().sprite = sprite; } });
            var preview = Preview("reference_replace", new ReferenceReplaceParameters { paths = new[] { path }, mappings = new[] {
                new AssetReferenceMapping { source = AssetOperationAssets.Reference(a), target = AssetOperationAssets.Reference(b) }, new AssetReferenceMapping { source = AssetOperationAssets.Reference(b), target = AssetOperationAssets.Reference(c) } } });
            yield return Wait(preview.operationTaskId); yield return Apply(preview.operationTaskId);
            CollectionAssert.AreEquivalent(new[] { b, c }, AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponentsInChildren<SpriteRenderer>(true).Select(renderer => renderer.sprite).ToArray());
        }
        [UnityTest]
        public IEnumerator ExplicitMissingReferenceAssignsOnlySelectedCompatibleField()
        {
            string path = Prefab("missing", go => {
                go.AddComponent<SpriteRenderer>();
                var unselected = new GameObject("unselected"); unselected.transform.SetParent(go.transform, false); unselected.AddComponent<SpriteRenderer>();
            });
            var renderer = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<SpriteRenderer>();
            Vector2 originalSize = renderer.size;
            bool originalInitialization = new SerializedObject(renderer).FindProperty("m_WasSpriteAssigned").boolValue;
            var preview = Preview("missing_reference", new MissingReferenceParameters { paths = new[] { path }, assignments = new[] { new MissingReferenceAssignment { assetPath = path,
                objectId = AssetOperationAssets.PrefabObjectId(renderer, path), propertyPath = "m_Sprite", target = AssetOperationAssets.Reference(a) } } });
            yield return Wait(preview.operationTaskId);
            Assert.That(originalInitialization, Is.False, "Fixture must exercise the first non-null Sprite assignment.");
            var rows = AssetOperationService.Results(preview.operationTaskId).items;
            Assert.That(rows.Count, Is.EqualTo(1));
            Assert.That(rows[0].propertyPath, Is.EqualTo("m_Sprite"));
            Assert.That(rows[0].reason, Does.Contain("m_WasSpriteAssigned=false->true").And.Contain("m_Size preserved"));
            Assert.That(new SerializedObject(renderer).FindProperty("m_WasSpriteAssigned").boolValue, Is.False, "Preview must not initialize the renderer.");
            yield return Apply(preview.operationTaskId);
            renderer = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<SpriteRenderer>();
            Assert.That(renderer.sprite, Is.EqualTo(a)); Assert.That(renderer.size, Is.EqualTo(originalSize));
            Assert.That(new SerializedObject(renderer).FindProperty("m_WasSpriteAssigned").boolValue, Is.True);
            var untouched = renderer.transform.GetChild(0).GetComponent<SpriteRenderer>();
            Assert.That(untouched.sprite, Is.Null); Assert.That(untouched.size, Is.EqualTo(originalSize));
            Assert.That(new SerializedObject(untouched).FindProperty("m_WasSpriteAssigned").boolValue, Is.False);
        }
        [UnityTest]
        public IEnumerator TextureImporterChangesOnlyMaskAndPreservesSpriteIdentity()
        {
            string path = AssetDatabase.GetAssetPath(a); string reference = AssetOperationAssets.ReferenceKey(a);
            var originalImporter = (TextureImporter)AssetImporter.GetAtPath(path); bool mipmap = originalImporter.mipmapEnabled;
            var preview = Preview("texture_importer", new TextureImporterParameters { paths = new[] { path }, changes = new TextureImporterChanges { setReadWrite = true, readWrite = true, setMaxSize = true, maxSize = 32 } });
            yield return Wait(preview.operationTaskId); Assert.That(((TextureImporter)AssetImporter.GetAtPath(path)).isReadable, Is.False);
            yield return Apply(preview.operationTaskId);
            var actual = (TextureImporter)AssetImporter.GetAtPath(path); Assert.That(actual.isReadable, Is.True); Assert.That(actual.maxTextureSize, Is.EqualTo(32)); Assert.That(actual.mipmapEnabled, Is.EqualTo(mipmap));
            Assert.That(AssetOperationAssets.ReferenceKey(AssetDatabase.LoadAssetAtPath<Sprite>(path)), Is.EqualTo(reference));
        }
        [UnityTest]
        public IEnumerator ModelImporterChangesOnlyDeclaredFields()
        {
            string path = folder + "/triangle.obj";
            File.WriteAllText(path, "o triangle\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (ModelImporter)AssetImporter.GetAtPath(path);
            float scale = importer.globalScale; var normals = importer.importNormals; bool cameras = importer.importCameras;
            string[] meshIds = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Mesh>().Select(AssetOperationAssets.ReferenceKey).ToArray();
            Assert.That(meshIds, Is.Not.Empty);
            Assert.That(AssetDatabase.LoadAllAssetsAtPath(path).OfType<Material>(), Is.Not.Empty, "Fixture must exercise removal of generated material output.");
            byte[] before = File.ReadAllBytes(path + ".meta");
            var preview = Preview("model_importer", new ModelImporterParameters { paths = new[] { path },
                setReadWrite = true, readWrite = true, setMaterialImportMode = true, materialImportMode = "None", setImportAnimation = true, importAnimation = false });
            yield return Wait(preview.operationTaskId); CollectionAssert.AreEqual(before, File.ReadAllBytes(path + ".meta"));
            var plan = AssetOperationService.Status(preview.operationTaskId);
            var applied = AssetOperationService.Apply(new AssetOperationApplyRequest { requestId = Guid.NewGuid().ToString("N"), planId = plan.planId, token = plan.token });
            yield return Wait(applied.operationTaskId);
            importer = (ModelImporter)AssetImporter.GetAtPath(path);
            Assert.That(importer.isReadable, Is.True); Assert.That(importer.materialImportMode, Is.EqualTo(ModelImporterMaterialImportMode.None)); Assert.That(importer.importAnimation, Is.False);
            Assert.That(importer.globalScale, Is.EqualTo(scale)); Assert.That(importer.importNormals, Is.EqualTo(normals)); Assert.That(importer.importCameras, Is.EqualTo(cameras));
            CollectionAssert.AreEquivalent(meshIds, AssetDatabase.LoadAllAssetsAtPath(path).OfType<Mesh>().Select(AssetOperationAssets.ReferenceKey).ToArray());
            Assert.That(AssetDatabase.LoadAllAssetsAtPath(path).OfType<Material>(), Is.Empty);
            string evidence = AssetOperationService.Results(applied.operationTaskId).items.Single().reason;
            Assert.That(evidence, Does.Contain("subasset_identity_changed:").And.Contain("dependent_reference_safety_unknown").And.Contain("model_used_file_ids_before=").And.Contain("model_used_file_ids_after="));
        }
        [Test]
        public void ModelOutputIdentityContractRejectsUnrelatedOrUncorrelatedChanges()
        {
            const string guid = "0123456789abcdef0123456789abcdef";
            string mesh = guid + ":43:UnityEngine.Mesh", material = guid + ":21:UnityEngine.Material";
            const string before = "{\"ModelImporter\":{\"m_UsedFileIDs\":[43,21]}}";
            const string after = "{\"ModelImporter\":{\"m_UsedFileIDs\":[43]}}";
            var selected = new ModelImporterParameters { setMaterialImportMode = true, materialImportMode = "None" };
            Assert.That(ImporterOperationAdapter.VerifyModelOutputIdentities(selected, before, after, new[] { mesh, material }, new[] { mesh }), Does.Contain("model_used_file_ids_after=43"));
            Assert.That(Assert.Throws<InvalidOperationException>(() => ImporterOperationAdapter.VerifyModelOutputIdentities(selected,
                before, after, new[] { mesh, material }, new[] { guid + ":44:UnityEngine.Mesh" })).Message, Does.Contain("undeclared_model_output_identity_change"));
            Assert.That(Assert.Throws<InvalidOperationException>(() => ImporterOperationAdapter.VerifyModelOutputIdentities(selected,
                before, before, new[] { mesh, material }, new[] { mesh })).Message, Does.Contain("model_output_identity_table_delta"));
            Assert.That(Assert.Throws<InvalidOperationException>(() => ImporterOperationAdapter.VerifyModelOutputIdentities(new ModelImporterParameters { setReadWrite = true },
                before, after, new[] { mesh, material }, new[] { mesh })).Message, Does.Contain("undeclared_model_output_identity_change"));
        }
        [UnityTest]
        public IEnumerator TexturePlatformClearPreservesOtherPlatformAndGlobalSettings()
        {
            string path = AssetDatabase.GetAssetPath(a);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            var standalone = importer.GetPlatformTextureSettings("Standalone"); standalone.overridden = true; standalone.maxTextureSize = 64; importer.SetPlatformTextureSettings(standalone);
            var android = importer.GetPlatformTextureSettings("Android"); android.overridden = true; android.maxTextureSize = 128; importer.SetPlatformTextureSettings(android);
            importer.SaveAndReimport();
            importer = (TextureImporter)AssetImporter.GetAtPath(path);
            string androidBefore = JsonUtility.ToJson(importer.GetPlatformTextureSettings("Android"));
            int globalSize = importer.maxTextureSize; bool mipmap = importer.mipmapEnabled;
            string spriteId = AssetOperationAssets.ReferenceKey(AssetDatabase.LoadAssetAtPath<Sprite>(path));
            byte[] before = File.ReadAllBytes(path + ".meta");
            var preview = Preview("texture_platform_clear", new TexturePlatformClearParameters { paths = new[] { path }, platforms = new[] { "Standalone" } });
            yield return Wait(preview.operationTaskId); CollectionAssert.AreEqual(before, File.ReadAllBytes(path + ".meta"));
            yield return Apply(preview.operationTaskId);
            importer = (TextureImporter)AssetImporter.GetAtPath(path);
            Assert.That(importer.GetPlatformTextureSettings("Standalone").overridden, Is.False);
            Assert.That(JsonUtility.ToJson(importer.GetPlatformTextureSettings("Android")), Is.EqualTo(androidBefore));
            Assert.That(importer.maxTextureSize, Is.EqualTo(globalSize)); Assert.That(importer.mipmapEnabled, Is.EqualTo(mipmap));
            Assert.That(AssetOperationAssets.ReferenceKey(AssetDatabase.LoadAssetAtPath<Sprite>(path)), Is.EqualTo(spriteId));
        }
        [UnityTest]
        public IEnumerator MissingScriptCleanupPreviewsLostRecordAndRetainsValidComponents()
        {
            string path = Prefab("missing-script", go => { var renderer = go.AddComponent<SpriteRenderer>(); renderer.sprite = a; renderer.color = Color.cyan; });
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            string goFileId = GlobalObjectId.GetGlobalObjectIdSlow(asset).targetObjectId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            const string missingId = "987654321012345";
            string contents = File.ReadAllText(path);
            Assert.That(contents, Does.StartWith("%YAML"));
            var componentList = new Regex(@"(?m)^  m_Component:\r?$");
            Assert.That(componentList.Matches(contents).Count, Is.EqualTo(1));
            contents = componentList.Replace(contents, "$0\n  - component: {fileID: " + missingId + "}", 1);
            contents += "\n--- !u!114 &" + missingId + "\nMonoBehaviour:\n  m_ObjectHideFlags: 0\n  m_CorrespondingSourceObject: {fileID: 0}\n  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n  m_GameObject: {fileID: " + goFileId + "}\n  m_Enabled: 1\n  m_EditorHideFlags: 0\n  m_Script: {fileID: 11500000, guid: " + Guid.NewGuid().ToString("N") + ", type: 3}\n  m_Name: \n  m_EditorClassIdentifier: \n  lostFixtureValue: 42\n";
            File.WriteAllText(path, contents); AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Assert.That(GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(asset), Is.EqualTo(1));
            Assert.That(asset.GetComponents<Component>()[0], Is.TypeOf<Transform>(), "Unity moves Transform ahead of the first serialized missing slot.");
            string[] retained = asset.GetComponents<Component>().Where(component => component != null).Select(component => AssetOperationAssets.PrefabObjectId(component, path)).ToArray();
            byte[] before = File.ReadAllBytes(path);
            var preview = Preview("missing_script", new MissingScriptParameters { paths = new[] { path }, targets = new[] {
                new AssetObjectTarget { assetPath = path, objectId = AssetOperationAssets.PrefabObjectId(asset, path) } } });
            yield return Wait(preview.operationTaskId); CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
            var rows = AssetOperationService.Results(preview.operationTaskId).items;
            Assert.That(rows.Count, Is.EqualTo(1));
            Assert.That(rows[0].beforeJson, Does.StartWith("serializedSlot=0 fileID=" + missingId + "\n"));
            Assert.That(rows[0].beforeJson, Does.EndWith(contents.Substring(contents.LastIndexOf("--- !u!114 &" + missingId, StringComparison.Ordinal))));
            Assert.That(rows[0].beforeJson, Does.Contain("lostFixtureValue: 42").And.Not.Contain("\nTransform:"));
            yield return Apply(preview.operationTaskId);
            asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Assert.That(GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(asset), Is.Zero);
            CollectionAssert.AreEqual(retained, asset.GetComponents<Component>().Select(component => AssetOperationAssets.PrefabObjectId(component, path)).ToArray());
            Assert.That(asset.GetComponent<SpriteRenderer>().sprite, Is.EqualTo(a)); Assert.That(asset.GetComponent<SpriteRenderer>().color, Is.EqualTo(Color.cyan));
        }
        [UnityTest]
        public IEnumerator SceneFieldsRemainUnsavedUntilExplicitSceneSave()
        {
            var go = new GameObject("before"); go.AddComponent<SpriteRenderer>().sprite = a; EditorSceneManager.SaveScene(owned);
            byte[] originalBytes = File.ReadAllBytes(owned.path); string id = GlobalObjectId.GetGlobalObjectIdSlow(go).ToString();
            var preview = Preview("scene_fields", new SceneFieldsParameters { objectIds = new[] { id }, changes = new ObjectFieldChanges { setName = true, name = "after" } });
            yield return Wait(preview.operationTaskId); yield return Apply(preview.operationTaskId);
            Assert.That(go.name, Is.EqualTo("after")); Assert.That(owned.isDirty, Is.True); CollectionAssert.AreEqual(originalBytes, File.ReadAllBytes(owned.path));
            preview = Preview("scene_save", new SceneSaveParameters { scenePaths = new[] { owned.path } });
            yield return Wait(preview.operationTaskId); yield return Apply(preview.operationTaskId);
            Assert.That(owned.isDirty, Is.False); CollectionAssert.AreNotEqual(originalBytes, File.ReadAllBytes(owned.path));
        }
        [UnityTest]
        public IEnumerator SceneReferenceMappingsUseOriginalValuesAndPreserveDirtyStateUntilManualUndo()
        {
            var first = new GameObject("first").AddComponent<SpriteRenderer>(); first.sprite = a; first.color = Color.cyan;
            var second = new GameObject("second").AddComponent<SpriteRenderer>(); second.sprite = b;
            var child = new GameObject("not-selected-child").AddComponent<SpriteRenderer>(); child.transform.SetParent(second.transform, false); child.sprite = a;
            EditorSceneManager.SaveScene(owned); byte[] disk = File.ReadAllBytes(owned.path);
            first.transform.localPosition = new Vector3(2, 3, 4); EditorSceneManager.MarkSceneDirty(owned);
            var preview = Preview("scene_reference_replace", new SceneReferenceReplaceParameters { objectIds = new[] { GlobalObjectId.GetGlobalObjectIdSlow(first).ToString(), GlobalObjectId.GetGlobalObjectIdSlow(second.gameObject).ToString() },
                mappings = new[] { new AssetReferenceMapping { source = AssetOperationAssets.Reference(a), target = AssetOperationAssets.Reference(b) },
                    new AssetReferenceMapping { source = AssetOperationAssets.Reference(b), target = AssetOperationAssets.Reference(c) } } });
            yield return Wait(preview.operationTaskId);
            Assert.That(first.sprite, Is.EqualTo(a)); Assert.That(second.sprite, Is.EqualTo(b)); Assert.That(owned.isDirty, Is.True); CollectionAssert.AreEqual(disk, File.ReadAllBytes(owned.path));
            yield return Apply(preview.operationTaskId);
            Assert.That(first.sprite, Is.EqualTo(b)); Assert.That(second.sprite, Is.EqualTo(c)); Assert.That(child.sprite, Is.EqualTo(a));
            Assert.That(first.color, Is.EqualTo(Color.cyan)); Assert.That(first.transform.localPosition, Is.EqualTo(new Vector3(2, 3, 4)));
            Assert.That(owned.isDirty, Is.True); CollectionAssert.AreEqual(disk, File.ReadAllBytes(owned.path));
            Undo.FlushUndoRecordObjects(); Undo.PerformUndo(); yield return null;
            Assert.That(first.sprite, Is.EqualTo(a)); Assert.That(second.sprite, Is.EqualTo(b)); Assert.That(first.transform.localPosition, Is.EqualTo(new Vector3(2, 3, 4)));
            CollectionAssert.AreEqual(disk, File.ReadAllBytes(owned.path));
        }
        [UnityTest]
        public IEnumerator SceneReferenceReplacementRetainsExistingSameValuePrefabOverride()
        {
            string path = Prefab("scene-reference-base", go => go.AddComponent<SpriteRenderer>().sprite = a);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(path), owned);
            var renderer = instance.GetComponent<SpriteRenderer>(); renderer.sprite = b; renderer.color = Color.cyan; PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
            EditorSceneManager.SaveScene(owned); byte[] sceneBefore = File.ReadAllBytes(owned.path), prefabBefore = File.ReadAllBytes(path);
            var preview = Preview("scene_reference_replace", new SceneReferenceReplaceParameters { objectIds = new[] { GlobalObjectId.GetGlobalObjectIdSlow(renderer).ToString() },
                mappings = new[] { new AssetReferenceMapping { source = AssetOperationAssets.Reference(b), target = AssetOperationAssets.Reference(a) } } });
            yield return Wait(preview.operationTaskId); yield return Apply(preview.operationTaskId);
            Assert.That(renderer.sprite, Is.EqualTo(a)); Assert.That(renderer.color, Is.EqualTo(Color.cyan));
            Assert.That(new SerializedObject(renderer).FindProperty("m_Sprite").prefabOverride, Is.True);
            Assert.That(PrefabUtility.GetPropertyModifications(instance).Any(mod => mod.propertyPath.StartsWith("m_Color", StringComparison.Ordinal)), Is.True);
            Assert.That(owned.isDirty, Is.True); CollectionAssert.AreEqual(sceneBefore, File.ReadAllBytes(owned.path)); CollectionAssert.AreEqual(prefabBefore, File.ReadAllBytes(path));
            preview = Preview("scene_save", new SceneSaveParameters { scenePaths = new[] { owned.path } });
            yield return Wait(preview.operationTaskId); yield return Apply(preview.operationTaskId);
            Assert.That(owned.isDirty, Is.False); Assert.That(new SerializedObject(renderer).FindProperty("m_Sprite").prefabOverride, Is.True);
            CollectionAssert.AreEqual(prefabBefore, File.ReadAllBytes(path));
        }
        [UnityTest]
        public IEnumerator SceneMaterialReplacementHonorsExplicitArrayElement()
        {
            var shader = Shader.Find("Hidden/InternalErrorShader"); Assert.That(shader, Is.Not.Null);
            var firstMaterial = new Material(shader); var secondMaterial = new Material(shader); var thirdMaterial = new Material(shader);
            AssetDatabase.CreateAsset(firstMaterial, folder + "/first.mat"); AssetDatabase.CreateAsset(secondMaterial, folder + "/second.mat"); AssetDatabase.CreateAsset(thirdMaterial, folder + "/third.mat");
            var mesh = new Mesh { name = "two-submeshes" };
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up }; mesh.subMeshCount = 2;
            mesh.SetTriangles(new[] { 0, 1, 2 }, 0); mesh.SetTriangles(new[] { 0, 2, 1 }, 1);
            AssetDatabase.CreateAsset(mesh, folder + "/two-submeshes.asset");
            var target = new GameObject("materials"); target.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = target.AddComponent<MeshRenderer>(); renderer.sharedMaterials = new[] { firstMaterial, secondMaterial };
            renderer.transform.localScale = new Vector3(2, 3, 4);
            EditorSceneManager.SaveScene(owned); byte[] before = File.ReadAllBytes(owned.path);
            var preview = Preview("scene_reference_replace", new SceneReferenceReplaceParameters { objectIds = new[] { GlobalObjectId.GetGlobalObjectIdSlow(renderer).ToString() }, fieldAdapter = "material",
                propertyPaths = new[] { "m_Materials.Array.data[0]" }, mappings = new[] {
                    new AssetReferenceMapping { source = AssetOperationAssets.Reference(firstMaterial), target = AssetOperationAssets.Reference(secondMaterial) },
                    new AssetReferenceMapping { source = AssetOperationAssets.Reference(secondMaterial), target = AssetOperationAssets.Reference(thirdMaterial) } } });
            yield return Wait(preview.operationTaskId); yield return Apply(preview.operationTaskId);
            CollectionAssert.AreEqual(new[] { secondMaterial, secondMaterial }, renderer.sharedMaterials);
            Assert.That(target.GetComponent<MeshFilter>().sharedMesh, Is.EqualTo(mesh)); Assert.That(renderer.transform.localScale, Is.EqualTo(new Vector3(2, 3, 4)));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(owned.path));
        }
        [UnityTest]
        public IEnumerator SceneReferenceExternalFieldDriftRejectsBeforeAnyWrite()
        {
            var renderer = new GameObject("drift").AddComponent<SpriteRenderer>(); renderer.sprite = a;
            EditorSceneManager.SaveScene(owned); byte[] before = File.ReadAllBytes(owned.path);
            var preview = Preview("scene_reference_replace", new SceneReferenceReplaceParameters { objectIds = new[] { GlobalObjectId.GetGlobalObjectIdSlow(renderer).ToString() },
                mappings = new[] { new AssetReferenceMapping { source = AssetOperationAssets.Reference(a), target = AssetOperationAssets.Reference(b) } } });
            yield return Wait(preview.operationTaskId);
            renderer.color = Color.magenta; EditorSceneManager.MarkSceneDirty(owned);
            var plan = AssetOperationService.Status(preview.operationTaskId);
            LogAssert.Expect(LogType.Exception, new Regex("(?s).*baseline_changed: scene_fields.*"));
            var apply = AssetOperationService.Apply(new AssetOperationApplyRequest { requestId = Guid.NewGuid().ToString("N"), planId = plan.planId, token = plan.token });
            yield return Rejected(apply.operationTaskId, "baseline_changed: scene_fields");
            Assert.That(renderer.sprite, Is.EqualTo(a)); Assert.That(renderer.color, Is.EqualTo(Color.magenta)); CollectionAssert.AreEqual(before, File.ReadAllBytes(owned.path));
        }
        [UnityTest]
        public IEnumerator SceneReferenceDeletedTargetInvalidatesOriginalPlan()
        {
            var renderer = new GameObject("deleted-target").AddComponent<SpriteRenderer>(); renderer.sprite = a;
            EditorSceneManager.SaveScene(owned); byte[] before = File.ReadAllBytes(owned.path);
            var preview = Preview("scene_reference_replace", new SceneReferenceReplaceParameters { objectIds = new[] { GlobalObjectId.GetGlobalObjectIdSlow(renderer).ToString() },
                mappings = new[] { new AssetReferenceMapping { source = AssetOperationAssets.Reference(a), target = AssetOperationAssets.Reference(b) } } });
            yield return Wait(preview.operationTaskId); var plan = AssetOperationService.Status(preview.operationTaskId);
            Object.DestroyImmediate(renderer.gameObject);
            LogAssert.Expect(LogType.Exception, new Regex("(?s).*saved_scene_object_required.*"));
            var apply = AssetOperationService.Apply(new AssetOperationApplyRequest { requestId = Guid.NewGuid().ToString("N"), planId = plan.planId, token = plan.token });
            yield return Rejected(apply.operationTaskId, "saved_scene_object_required"); CollectionAssert.AreEqual(before, File.ReadAllBytes(owned.path));
        }
        [UnityTest]
        public IEnumerator SceneReferenceDocumentConflictAndUnknownExplicitFieldRejectBeforeWrite()
        {
            var renderer = new GameObject("document-target").AddComponent<SpriteRenderer>(); renderer.sprite = a;
            EditorSceneManager.SaveScene(owned);
            var request = new SceneReferenceReplaceParameters { objectIds = new[] { GlobalObjectId.GetGlobalObjectIdSlow(renderer).ToString() },
                mappings = new[] { new AssetReferenceMapping { source = AssetOperationAssets.Reference(a), target = AssetOperationAssets.Reference(b) } } };
            Func<string, string> previous = SpriteReplaceService.DocumentAdmissionFailure;
            try
            {
                SpriteReplaceService.DocumentAdmissionFailure = path => path == owned.path ? "scene_reference_document_busy" : null;
                LogAssert.Expect(LogType.Exception, new Regex("(?s).*scene_reference_document_busy.*"));
                var preview = Preview("scene_reference_replace", request); yield return Rejected(preview.operationTaskId, "scene_reference_document_busy");
                SpriteReplaceService.DocumentAdmissionFailure = previous;
                request.propertyPaths = new[] { "m_UnsupportedSprite" };
                LogAssert.Expect(LogType.Exception, new Regex("(?s).*explicit_field_not_covered.*"));
                preview = Preview("scene_reference_replace", request); yield return Rejected(preview.operationTaskId, "explicit_field_not_covered");
                request.propertyPaths = null;
                preview = Preview("scene_reference_replace", request); yield return Wait(preview.operationTaskId);
                SpriteReplaceService.DocumentAdmissionFailure = path => path == owned.path ? "scene_reference_document_busy" : null;
                var plan = AssetOperationService.Status(preview.operationTaskId);
                LogAssert.Expect(LogType.Exception, new Regex("(?s).*scene_reference_document_busy.*"));
                var apply = AssetOperationService.Apply(new AssetOperationApplyRequest { requestId = Guid.NewGuid().ToString("N"), planId = plan.planId, token = plan.token });
                yield return Rejected(apply.operationTaskId, "scene_reference_document_busy");
                Assert.That(renderer.sprite, Is.EqualTo(a)); Assert.That(owned.isDirty, Is.False);
            }
            finally { SpriteReplaceService.DocumentAdmissionFailure = previous; }
        }
        [UnityTest]
        public IEnumerator ComponentAddThenRemovePreservesOriginalComponents()
        {
            string path = Prefab("components", go => go.AddComponent<SpriteRenderer>().sprite = a);
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path); string goId = AssetOperationAssets.PrefabObjectId(asset, path);
            var preview = Preview("component_edit", new ComponentEditParameters { action = "add", componentType = typeof(BoxCollider).FullName,
                targets = new[] { new AssetObjectTarget { assetPath = path, objectId = goId } } });
            yield return Wait(preview.operationTaskId); yield return Apply(preview.operationTaskId);
            asset = AssetDatabase.LoadAssetAtPath<GameObject>(path); var component = asset.GetComponent<BoxCollider>(); Assert.That(component, Is.Not.Null);
            preview = Preview("component_edit", new ComponentEditParameters { action = "remove", componentType = typeof(BoxCollider).FullName,
                targets = new[] { new AssetObjectTarget { assetPath = path, objectId = AssetOperationAssets.PrefabObjectId(component, path) } } });
            yield return Wait(preview.operationTaskId); yield return Apply(preview.operationTaskId);
            asset = AssetDatabase.LoadAssetAtPath<GameObject>(path); Assert.That(asset.GetComponent<BoxCollider>(), Is.Null); Assert.That(asset.GetComponent<SpriteRenderer>().sprite, Is.EqualTo(a));
        }
        [UnityTest]
        public IEnumerator ReferencedComponentRemovalIsRejectedBeforeAnyWrite()
        {
            string path = Prefab("referenced", go =>
            {
                var body = go.AddComponent<Rigidbody>(); body.isKinematic = true;
                var child = new GameObject("joint"); child.transform.SetParent(go.transform, false);
                child.AddComponent<Rigidbody>().isKinematic = true; child.AddComponent<FixedJoint>().connectedBody = body;
            });
            byte[] before = File.ReadAllBytes(path);
            var body = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<Rigidbody>();
            LogAssert.Expect(LogType.Exception, new Regex("(?s).*component_is_referenced.*"));
            var preview = Preview("component_edit", new ComponentEditParameters { action = "remove", componentType = typeof(Rigidbody).FullName,
                targets = new[] { new AssetObjectTarget { assetPath = path, objectId = AssetOperationAssets.PrefabObjectId(body, path) } } });
            while (!AssetOperationService.Status(preview.operationTaskId).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
            var status = AssetOperationService.Status(preview.operationTaskId); Assert.That(status.status, Is.EqualTo("failed")); Assert.That(status.savedCount, Is.Zero);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        }
        [UnityTest]
        public IEnumerator ImplicitRequiredComponentAdditionAndLiveSceneDependencyRemovalAreRejected()
        {
            string path = Prefab("dependency-add");
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path); byte[] before = File.ReadAllBytes(path);
            LogAssert.Expect(LogType.Exception, new Regex("(?s).*implicit_required_component_addition.*"));
            var preview = Preview("component_edit", new ComponentEditParameters { action = "add", componentType = typeof(AssetProbeRequiredBodyFixture).FullName,
                targets = new[] { new AssetObjectTarget { assetPath = path, objectId = AssetOperationAssets.PrefabObjectId(asset, path) } } });
            yield return Rejected(preview.operationTaskId, "implicit_required_component_addition");
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponents<Component>().Length, Is.EqualTo(1));

            // The dependency rule is managed runtime metadata. This test package's runtime
            // MonoScript has no persistent asset path, so do not claim Prefab serialization.
            // Persist the actual removal target first; then add a real, intentionally unsaved
            // dependent component. Scene edits must respect that live dependency as well.
            var sceneObject = new GameObject("live-dependency-remove");
            var body = sceneObject.AddComponent<Rigidbody>(); body.isKinematic = true;
            EditorSceneManager.SaveScene(owned); path = owned.path; before = File.ReadAllBytes(path);
            string bodyId = GlobalObjectId.GetGlobalObjectIdSlow(body).ToString();
            Assert.That(AssetOperationAssets.ResolveSavedSceneObject(bodyId), Is.SameAs(body));
            var dependent = sceneObject.AddComponent<AssetProbeRequiredBodyFixture>(); dependent.fixtureSentinel = 37;
            EditorSceneManager.MarkSceneDirty(owned);
            Assert.That(sceneObject.GetComponents<Rigidbody>().Length, Is.EqualTo(1));
            Assert.That(dependent.GetComponent<Rigidbody>(), Is.SameAs(body));
            LogAssert.Expect(LogType.Exception, new Regex("(?s).*component_required_by.*"));
            preview = Preview("component_edit", new ComponentEditParameters { scope = "scene", action = "remove", componentType = typeof(Rigidbody).FullName,
                targets = new[] { new AssetObjectTarget { assetPath = path, objectId = bodyId } } });
            yield return Rejected(preview.operationTaskId, "component_required_by");
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
            Assert.That(sceneObject.GetComponents<Component>().Length, Is.EqualTo(3));
            Assert.That(sceneObject.GetComponent<Rigidbody>(), Is.SameAs(body)); Assert.That(sceneObject.GetComponent<AssetProbeRequiredBodyFixture>(), Is.SameAs(dependent));
            Assert.That(dependent.fixtureSentinel, Is.EqualTo(37)); Assert.That(owned.isDirty, Is.True);
        }
        [UnityTest]
        public IEnumerator SceneComponentDocumentConflictBlocksPreviewAndLaterWrite()
        {
            var go = new GameObject("component-document-target");
            EditorSceneManager.SaveScene(owned);
            string path = owned.path;
            var request = new ComponentEditParameters { scope = "scene", action = "add", componentType = typeof(BoxCollider).FullName,
                targets = new[] { new AssetObjectTarget { assetPath = path, objectId = GlobalObjectId.GetGlobalObjectIdSlow(go).ToString() } } };
            Func<string, string> previous = SpriteReplaceService.DocumentAdmissionFailure;
            Func<string, string> conflict = candidate => candidate == path ? "layout_document_busy: isolated component fixture" : null;
            try
            {
                SpriteReplaceService.DocumentAdmissionFailure = conflict;
                LogAssert.Expect(LogType.Exception, new Regex("(?s).*layout_document_busy.*"));
                var blocked = Preview("component_edit", request);
                while (!AssetOperationService.Status(blocked.operationTaskId).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(AssetOperationService.Status(blocked.operationTaskId).status, Is.EqualTo("failed"));
                Assert.That(go.GetComponent<BoxCollider>(), Is.Null);
                Assert.That(owned.isDirty, Is.False);

                SpriteReplaceService.DocumentAdmissionFailure = previous;
                var preview = Preview("component_edit", request);
                yield return Wait(preview.operationTaskId);
                var plan = AssetOperationService.Status(preview.operationTaskId);
                SpriteReplaceService.DocumentAdmissionFailure = conflict;
                LogAssert.Expect(LogType.Exception, new Regex("(?s).*layout_document_busy.*"));
                var apply = AssetOperationService.Apply(new AssetOperationApplyRequest { requestId = Guid.NewGuid().ToString("N"), planId = plan.planId, token = plan.token });
                while (!AssetOperationService.Status(apply.operationTaskId).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
                var status = AssetOperationService.Status(apply.operationTaskId);
                Assert.That(status.status, Is.EqualTo("failed"));
                Assert.That(status.fileMayHaveChanged, Is.False);
                Assert.That(go.GetComponent<BoxCollider>(), Is.Null);
                Assert.That(owned.isDirty, Is.False);
            }
            finally { SpriteReplaceService.DocumentAdmissionFailure = previous; }
        }
        [UnityTest]
        public IEnumerator PropertyOverrideRevertChangesOnlySelectedSpriteOverride()
        {
            string basePath = Prefab("base", go => go.AddComponent<SpriteRenderer>().sprite = a);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(basePath), owned);
            string path = folder + "/variant.prefab";
            try { var renderer = instance.GetComponent<SpriteRenderer>(); renderer.sprite = b; renderer.color = Color.cyan; PrefabUtility.RecordPrefabInstancePropertyModifications(renderer); PrefabUtility.SaveAsPrefabAsset(instance, path); }
            finally { Object.DestroyImmediate(instance); }
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path); string id = AssetOperationAssets.PrefabObjectId(asset.GetComponent<SpriteRenderer>(), path);
            var preview = Preview("prefab_override", new PrefabOverrideParameters { action = "revert", paths = new[] { path }, fields = new[] { new AssetFieldTarget { assetPath = path, objectId = id, propertyPath = "m_Sprite" } } });
            yield return Wait(preview.operationTaskId); yield return Apply(preview.operationTaskId);
            var saved = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<SpriteRenderer>(); Assert.That(saved.sprite, Is.EqualTo(a)); Assert.That(saved.color, Is.EqualTo(Color.cyan));
        }
        [UnityTest]
        public IEnumerator PropertyOverrideApplyWritesSourceAndRetainsUnselectedColorOverride()
        {
            string basePath = Prefab("apply-base", go => go.AddComponent<SpriteRenderer>().sprite = a);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(basePath), owned);
            string path = folder + "/apply-variant.prefab";
            try { var renderer = instance.GetComponent<SpriteRenderer>(); renderer.sprite = b; renderer.color = Color.cyan; PrefabUtility.RecordPrefabInstancePropertyModifications(renderer); PrefabUtility.SaveAsPrefabAsset(instance, path); }
            finally { Object.DestroyImmediate(instance); }
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            string id = AssetOperationAssets.PrefabObjectId(asset.GetComponent<SpriteRenderer>(), path);
            byte[] sourceBefore = File.ReadAllBytes(basePath), targetBefore = File.ReadAllBytes(path);
            var preview = Preview("prefab_override", new PrefabOverrideParameters { action = "apply", paths = new[] { basePath, path },
                fields = new[] { new AssetFieldTarget { assetPath = path, objectId = id, propertyPath = "m_Sprite" } } });
            yield return Wait(preview.operationTaskId);
            CollectionAssert.AreEqual(sourceBefore, File.ReadAllBytes(basePath)); CollectionAssert.AreEqual(targetBefore, File.ReadAllBytes(path));
            yield return Apply(preview.operationTaskId);
            var source = AssetDatabase.LoadAssetAtPath<GameObject>(basePath).GetComponent<SpriteRenderer>();
            var saved = AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponent<SpriteRenderer>();
            Assert.That(source.sprite, Is.EqualTo(b)); Assert.That(source.color, Is.EqualTo(Color.white));
            Assert.That(saved.sprite, Is.EqualTo(b)); Assert.That(saved.color, Is.EqualTo(Color.cyan));
            Assert.That(new SerializedObject(saved).FindProperty("m_Sprite").prefabOverride, Is.False);
            Assert.That(PrefabUtility.GetPropertyModifications(saved.gameObject).Any(modification => modification.propertyPath.StartsWith("m_Color", StringComparison.Ordinal)), Is.True);
        }
    }
}
