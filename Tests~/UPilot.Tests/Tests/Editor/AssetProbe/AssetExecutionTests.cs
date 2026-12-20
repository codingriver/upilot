using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Codingriver.AssetProbe.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.U2D;
using UnityEngine;
using UnityEngine.U2D;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class AssetExecutionTests
    {
        [Serializable] public sealed class NumericParameters { public float single = 2; public double wide; public int count = 3; }
        [Serializable] public sealed class NullParameters { public string text; public string[] values; public NullChild child; public NullChild[] children; }
        [Serializable] public sealed class NullChild { public string[] values = new[] { "default" }; }
        [Test] public void TypedJsonPreservesExplicitNullAndOmittedDefaultsAcrossNestedArrays()
        {
            var original = new NullParameters { children = new[] { null, new NullChild { values = null } } };
            string json = AssetExecutionJson.Write(original);
            var result = (NullParameters)AssetExecutionJson.Read(json, typeof(NullParameters));
            Assert.That(result.text, Is.Null); Assert.That(result.values, Is.Null); Assert.That(result.child, Is.Null);
            Assert.That(result.children[0], Is.Null); Assert.That(result.children[1].values, Is.Null);
            Assert.That(AssetExecutionJson.Read<NullChild>("{}").values, Is.EqualTo(new[] { "default" }));
            Assert.That(AssetExecutionJson.Read<NullChild>("{\"values\":[]}").values, Is.Empty);
            var selection = AssetExecutionJson.Read<SpriteReplaceRequest>(AssetExecutionJson.Write(new SpriteReplaceRequest()));
            Assert.That(selection.selectedItemIds, Is.Null);
        }
        [Test] public void TypedJsonRejectsUnknownDuplicateWrongTypeAndFloatOverflow()
        {
            Assert.Throws<ArgumentException>(() => AssetExecutionJson.Read<NumericParameters>("{\"extra\":1}"));
            Assert.Throws<ArgumentException>(() => AssetExecutionJson.Read<NumericParameters>("{\"count\":1,\"count\":2}"));
            Assert.Throws<ArgumentException>(() => AssetExecutionJson.Read<NumericParameters>("{\"count\":\"2\"}"));
            Assert.Throws<ArgumentException>(() => AssetExecutionJson.Read<NumericParameters>("{\"single\":1e300}"));
            var valid = AssetExecutionJson.Read<NumericParameters>("{\"wide\":1e300}");
            Assert.That(valid.single, Is.EqualTo(2)); Assert.That(valid.count, Is.EqualTo(3)); Assert.That(valid.wide, Is.EqualTo(1e300));
        }

        private string folder, task;
        private bool enabled;
        private double deadline, cleanupDeadline;
        private Func<string> admission;
        private Action<string, Exception> logger;
        private ControlledAction controlled;
        private Func<AssetEditorTransitionEvidence> editorEvidence;
        [UnitySetUp] public IEnumerator SetUp()
        {
            Assert.That(AuditPluginRuntime.Observe().hasActiveWork, Is.False);
            enabled = AuditPluginRuntime.Observe().enabled; admission = AuditPluginRuntime.AdmissionFailure; logger = SpriteReplaceService.FailureLogger;
            editorEvidence = AssetEditorTransitionEvidenceAccess.Read;
            AuditPluginRuntime.AdmissionFailure = () => null; SpriteReplaceService.FailureLogger = null; AuditPluginRuntime.SetEnabled(true);
            folder = "Assets/__AssetExecution_" + Guid.NewGuid().ToString("N"); AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder));
            cleanupDeadline = EditorApplication.timeSinceStartup + 60;
            deadline = cleanupDeadline - 10; // Freeze one total budget with ten seconds reserved for stopping/releasing owned work.
            while ((EditorApplication.isUpdating || EditorApplication.isCompiling) && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(EditorApplication.isUpdating || EditorApplication.isCompiling, Is.False);
        }
        [UnityTearDown] public IEnumerator TearDown()
        {
            controlled?.Gate.TrySetResult(true);
            if (task != null) AssetOperationService.Interrupt(task, "fixture_cleanup");
            while (AssetOperationService.Observe().hasActiveWork && EditorApplication.timeSinceStartup < cleanupDeadline) yield return null;
            bool drained = !AssetOperationService.Observe().hasActiveWork;
            AuditPluginRuntime.AdmissionFailure = admission; SpriteReplaceService.FailureLogger = logger; AuditPluginRuntime.SetEnabled(enabled);
            AssetEditorTransitionEvidenceAccess.Read = editorEvidence;
            if (drained && folder != null) Assert.That(AssetDatabase.DeleteAsset(folder), Is.True);
            Assert.That(drained, Is.True, "Original worker/resource remains owned; fixture files retained.");
            task = null; controlled = null;
        }
        private AssetOperationStatus Preview(string id, object parameters)
        {
            var value = AssetOperationService.Preview(new AssetOperationRequest { requestId = Guid.NewGuid().ToString("N"), operationId = id, parametersJson = AssetExecutionJson.Write(parameters) });
            task = value.operationTaskId; return value;
        }
        private IEnumerator Wait()
        {
            while ((!AssetOperationService.Status(task).terminal || AssetOperationService.Status(task).cleanupPending) && EditorApplication.timeSinceStartup < deadline) yield return null;
            var observed = AssetOperationService.Status(task);
            Assert.That(observed.terminal && !observed.cleanupPending, Is.True, "Original operation observation budget exhausted: " + AssetExecutionJson.Write(observed));
        }
        private AssetOperationStatus Result() => AssetOperationService.Status(task);
        private void Apply()
        {
            var preview = Result(); Assert.That(preview.status, Is.EqualTo("completed"), preview.error);
            task = AssetOperationService.Apply(new AssetOperationApplyRequest { requestId = Guid.NewGuid().ToString("N"), planId = preview.planId, token = preview.token }).operationTaskId;
        }
        private string Material(string name)
        {
            string path = folder + "/" + name + ".mat";
            AssetDatabase.CreateAsset(new Material(Shader.Find("Hidden/InternalErrorShader")), path); return path;
        }
        [Test] public void NoOpReceiptRequiresOriginalParentAndMatchingFrozenInputs()
        {
            string path = folder + "/sprite.asset"; var texture = new Texture2D(2, 2); AssetDatabase.CreateAsset(texture, path);
            var sprite = Sprite.Create(texture, new Rect(0, 0, 2, 2), Vector2.zero); AssetDatabase.AddObjectToAsset(sprite, path); AssetDatabase.SaveAssetIfDirty(sprite);
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long fileId);
            var reference = new SpriteAssetReference { guid = guid, localFileId = fileId.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            var authorization = new AssetOperationAuthorization { parentScope = "test-parent-original", ownerId = "test-no-op",
                admissionGuard = () => { }, businessGuard = () => { }, releaseGuard = () => { }, remainingSeconds = () => 30 };
            var original = SpriteReplaceService.Preview(new SpriteReplaceRequest { requestId = Guid.NewGuid().ToString("N"), paths = new[] { folder }, source = reference, target = reference }, authorization);
            Assert.That(original.status, Is.EqualTo("no_op"));
            Assert.That(SpriteReplaceService.RequireNoOpPreview(original.operationTaskId, authorization.parentScope, new[] { folder }, reference, reference).status, Is.EqualTo("no_op"));
            Assert.Throws<InvalidOperationException>(() => SpriteReplaceService.RequireNoOpPreview(original.operationTaskId, "different-parent", new[] { folder }, reference, reference));
            Assert.Throws<InvalidOperationException>(() => SpriteReplaceService.RequireNoOpPreview(original.operationTaskId, authorization.parentScope, new[] { folder + "/other" }, reference, reference));
            Assert.Throws<InvalidOperationException>(() => SpriteReplaceService.RequireNoOpPreview(original.operationTaskId, authorization.parentScope, new[] { folder }, reference,
                new SpriteAssetReference { guid = guid, localFileId = (fileId + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) }));
        }
        [UnityTest] public IEnumerator CreationReadbackUsesRegisteredTemplateAndDoesNotOverwrite()
        {
            string path = folder + "/created.mat";
            var request = new AssetCreateParameters { templateId = "material", templateVersion = "1", assetPath = path,
                parametersJson = "{\"shaderName\":\"Hidden/InternalErrorShader\"}" };
            Preview("asset_create", request); yield return Wait(); Assert.That(File.Exists(path), Is.False);
            Apply(); yield return Wait(); Assert.That(Result().status, Is.EqualTo("completed"), Result().error);
            Assert.That(AssetDatabase.LoadAssetAtPath<Material>(path).shader.name, Is.EqualTo("Hidden/InternalErrorShader"));
            LogAssert.Expect(LogType.Exception, new Regex("destination_exists"));
            Preview("asset_create", request); yield return Wait(); Assert.That(Result().status, Is.EqualTo("failed"));
        }
        [UnityTest] public IEnumerator CopyVerifiesFreshGuidContentTypeAndOriginalReferences()
        {
            string source = Material("source"), target = folder + "/copy.mat"; string guid = AssetDatabase.AssetPathToGUID(source);
            Preview("asset_copy", new AssetCopyParameters { mappings = new[] { new AssetPathMapping { sourceGuid = guid, targetPath = target } } });
            yield return Wait(); Apply(); yield return Wait(); Assert.That(Result().status, Is.EqualTo("completed"), Result().error);
            Assert.That(AssetDatabase.AssetPathToGUID(target), Is.Not.EqualTo(guid));
            CollectionAssert.AreEqual(File.ReadAllBytes(source), File.ReadAllBytes(target));
            string sourceMeta = File.ReadAllText(source + ".meta"), targetMeta = File.ReadAllText(target + ".meta");
            Assert.That(targetMeta, Is.EqualTo(sourceMeta.Replace("guid: " + guid, "guid: " + AssetDatabase.AssetPathToGUID(target))));
            Assert.That(AssetDatabase.LoadAssetAtPath<Material>(target).shader, Is.EqualTo(AssetDatabase.LoadAssetAtPath<Material>(source).shader));
        }
        [UnityTest] public IEnumerator EmptyPrefabCreationPreservesActiveSceneAndReleasesPreviewScene()
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene(); bool dirty = scene.isDirty;
            var roots = scene.GetRootGameObjects().Select(o => o.GetInstanceID()).OrderBy(i => i).ToArray();
            int scenes = UnityEditor.SceneManagement.EditorSceneManager.previewSceneCount;
            string path = folder + "/Owned Root.prefab";
            Preview("asset_create", new AssetCreateParameters { templateId = "prefab.empty", templateVersion = "1", assetPath = path, parametersJson = "{\"name\":\"Owned Root\"}" });
            yield return Wait(); Apply(); yield return Wait(); Assert.That(Result().status, Is.EqualTo("completed"), Result().error);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(path).name, Is.EqualTo("Owned Root"));
            Assert.That(UnityEngine.SceneManagement.SceneManager.GetActiveScene(), Is.EqualTo(scene)); Assert.That(scene.isDirty, Is.EqualTo(dirty));
            CollectionAssert.AreEqual(roots, scene.GetRootGameObjects().Select(o => o.GetInstanceID()).OrderBy(i => i).ToArray());
            Assert.That(UnityEditor.SceneManagement.EditorSceneManager.previewSceneCount, Is.EqualTo(scenes));
        }
        [UnityTest] public IEnumerator EmptyPrefabRejectsMismatchedExplicitRootNameBeforeSave()
        {
            string path = folder + "/file-name.prefab";
            LogAssert.Expect(LogType.Exception, new Regex("prefab_root_name_mismatch"));
            Preview("asset_create", new AssetCreateParameters { templateId = "prefab.empty", templateVersion = "1", assetPath = path, parametersJson = "{\"name\":\"Different Root\"}" });
            yield return Wait(); Assert.That(Result().status, Is.EqualTo("failed")); Assert.That(Result().savedCount, Is.Zero);
            Assert.That(Result().token, Is.Null.Or.Empty); Assert.That(File.Exists(path), Is.False);
        }
        [UnityTest] public IEnumerator ReimportRetainsGuidAndPublishesCurrentSubassetEvidence()
        {
            string path = Material("import"), guid = AssetDatabase.AssetPathToGUID(path);
            Preview("asset_reimport", new AssetReimportParameters { assetGuids = new[] { guid } }); yield return Wait();
            Apply(); yield return Wait(); Assert.That(Result().status, Is.EqualTo("completed"), Result().error);
            Assert.That(Result().savedCount, Is.EqualTo(1)); Assert.That(Result().verifiedCount, Is.EqualTo(1));
            Assert.That(AssetDatabase.AssetPathToGUID(path), Is.EqualTo(guid));
            var row = AssetOperationService.Results(task).items.Single(); Assert.That(row.afterJson, Does.Contain(guid)); Assert.That(row.afterJson, Does.Contain("UnityEngine.Material"));
        }
        [UnityTest] public IEnumerator TextureNoOpReceiptBindsParentOperationAndFrozenParametersWithoutImport()
        {
            string path = folder + "/unchanged.png"; var texture = new Texture2D(2, 2);
            try { File.WriteAllBytes(path, texture.EncodeToPNG()); } finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path); bool actual = importer.isReadable;
            var parameters = new TextureImporterParameters { paths = new[] { path }, recursive = false, changes = new TextureImporterChanges { setReadWrite = true, readWrite = actual }, platforms = Array.Empty<TexturePlatformChanges>() };
            string frozen = AssetExecutionJson.Write(parameters); byte[] before = File.ReadAllBytes(path + ".meta");
            var authorization = new AssetOperationAuthorization { parentScope = "texture-original-parent", ownerId = "test-texture-no-op",
                admissionGuard = () => { }, businessGuard = () => { }, releaseGuard = () => { }, remainingSeconds = () => 30 };
            task = AssetOperationService.Preview(new AssetOperationRequest { requestId = Guid.NewGuid().ToString("N"), operationId = "texture_importer", parametersJson = frozen }, authorization).operationTaskId;
            yield return Wait(); Assert.That(Result().status, Is.EqualTo("no_op"), Result().error); Assert.That(Result().token, Is.Null.Or.Empty); Assert.That(Result().savedCount, Is.Zero);
            Assert.That(AssetOperationService.RequireNoOpPreview(task, authorization.parentScope, "texture_importer", frozen).status, Is.EqualTo("no_op"));
            Assert.Throws<InvalidOperationException>(() => AssetOperationService.RequireNoOpPreview(task, "wrong-parent", "texture_importer", frozen));
            Assert.Throws<InvalidOperationException>(() => AssetOperationService.RequireNoOpPreview(task, authorization.parentScope, "model_importer", frozen));
            parameters.changes.readWrite = !actual;
            Assert.Throws<InvalidOperationException>(() => AssetOperationService.RequireNoOpPreview(task, authorization.parentScope, "texture_importer", AssetExecutionJson.Write(parameters)));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path + ".meta"));
        }
        [Serializable] public sealed class FixtureCreationParameters { public int amount; public string title; public AssetObjectReference material; }
        private sealed class FixtureCreationTemplate : AssetCreationTemplate<FixtureCreationParameters>
        {
            internal readonly string Id = "tests.scriptable_object." + Guid.NewGuid().ToString("N");
            public override AssetCreationTemplateInfo Describe() => new AssetCreationTemplateInfo { id = Id, version = "1", label = "Internal SO creation test",
                extension = ".asset", assetType = typeof(AssetExecutionFixtureData).FullName, parameterSchema = AssetExecutionJson.Schema<FixtureCreationParameters>() };
            protected override void Validate(FixtureCreationParameters p)
            { if (p.amount < 0 || string.IsNullOrWhiteSpace(p.title) || !(AssetOperationAssets.Resolve(p.material) is UnityEngine.Material)) throw new ArgumentException("Invalid internal fixture parameters."); }
            protected override UnityEngine.Object Create(FixtureCreationParameters p)
            {
                var data = ScriptableObject.CreateInstance<AssetExecutionFixtureData>();
                data.amount = p.amount; data.title = p.title; data.material = (UnityEngine.Material)AssetOperationAssets.Resolve(p.material); return data;
            }
            protected override void Verify(UnityEngine.Object value, FixtureCreationParameters p)
            {
                var data = value as AssetExecutionFixtureData;
                if (data == null || data.amount != p.amount || data.title != p.title || data.material != AssetOperationAssets.Resolve(p.material))
                    throw new InvalidOperationException("Internal ScriptableObject creation fields/reference mismatch.");
            }
        }
        [UnityTest] public IEnumerator RegisteredScriptableObjectTemplateCreatesExactFieldsAndPersistentReference()
        {
            string materialPath = Material("so-reference"); var material = AssetDatabase.LoadAssetAtPath<UnityEngine.Material>(materialPath);
            string path = folder + "/configured.asset";
            var template = new FixtureCreationTemplate(); AssetCreationTemplates.Register(template);
            var parameters = new FixtureCreationParameters { amount = 137, title = "精确模板字段", material = AssetOperationAssets.Reference(material) };
            Preview("asset_create", new AssetCreateParameters { templateId = template.Id, templateVersion = "1", assetPath = path, parametersJson = AssetExecutionJson.Write(parameters) });
            yield return Wait(); Assert.That(File.Exists(path), Is.False);
            Apply(); yield return Wait(); Assert.That(Result().status, Is.EqualTo("completed"), Result().error);
            string guid = AssetDatabase.AssetPathToGUID(path); Assert.That(guid, Has.Length.EqualTo(32));
            var created = AssetDatabase.LoadAssetAtPath<AssetExecutionFixtureData>(path);
            Assert.That(created, Is.Not.Null); Assert.That(created.amount, Is.EqualTo(137)); Assert.That(created.title, Is.EqualTo("精确模板字段"));
            Assert.That(created.material, Is.EqualTo(material)); Assert.That(EditorUtility.IsPersistent(created.material), Is.True);
            Assert.That(AssetDatabase.GetDependencies(path, false), Does.Contain(materialPath));
            Assert.That(Result().savedCount, Is.EqualTo(1)); Assert.That(Result().verifiedCount, Is.EqualTo(1));
        }
        [UnityTest] public IEnumerator AtlasPackActuallyProducesSelectedSpriteAndTargetEvidence()
        {
            BuildTarget target = EditorUserBuildSettings.activeBuildTarget;
            Assert.That(BuildPipeline.IsBuildTargetSupported(BuildPipeline.GetBuildTargetGroup(target), target), Is.True, "Active target support must be installed for real pack acceptance.");
            string spritePath = folder + "/atlas-source.png", atlasPath = folder + "/owned.spriteatlas";
            var texture = new Texture2D(2, 2);
            try { texture.SetPixels(new[] { Color.red, Color.red, Color.red, Color.red }); texture.Apply(); File.WriteAllBytes(spritePath, texture.EncodeToPNG()); }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(spritePath, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(spritePath); importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single; importer.textureCompression = TextureImporterCompression.Uncompressed; importer.mipmapEnabled = false; importer.SaveAndReimport();
            var source = AssetDatabase.LoadAssetAtPath<Sprite>(spritePath); Assert.That(source, Is.Not.Null);
            var atlas = new SpriteAtlas(); atlas.Add(new UnityEngine.Object[] { source }); AssetDatabase.CreateAsset(atlas, atlasPath);
            AssetDatabase.SaveAssetIfDirty(atlas); string guid = AssetDatabase.AssetPathToGUID(atlasPath); byte[] before = File.ReadAllBytes(atlasPath);
            Preview("atlas_pack", new AssetAtlasPackParameters { atlasGuids = new[] { guid }, buildTarget = target.ToString() });
            yield return Wait(); CollectionAssert.AreEqual(before, File.ReadAllBytes(atlasPath));
            Apply(); yield return Wait(); Assert.That(Result().status, Is.EqualTo("completed"), Result().error);
            atlas = AssetDatabase.LoadAssetAtPath<SpriteAtlas>(atlasPath);
            Assert.That(atlas.spriteCount, Is.EqualTo(1)); Assert.That(atlas.CanBindTo(source), Is.True);
            Sprite packed = null;
            try
            {
                packed = atlas.GetSprite(source.name); Assert.That(packed, Is.Not.Null);
                Assert.That(packed.rect.width, Is.EqualTo(2)); Assert.That(packed.rect.height, Is.EqualTo(2)); Assert.That(packed.texture, Is.Not.Null);
            }
            finally { if (packed != null) UnityEngine.Object.DestroyImmediate(packed); }
            Assert.That(AssetDatabase.AssetPathToGUID(atlasPath), Is.EqualTo(guid));
            var row = AssetOperationService.Results(task).items.Single(); Assert.That(row.afterJson, Does.Contain(target.ToString()));
            Assert.That(row.afterJson, Does.Contain(guid)); Assert.That(row.afterJson, Does.Contain("\"spriteCount\":1"));
            Assert.That(Result().savedCount, Is.EqualTo(1)); Assert.That(Result().verifiedCount, Is.EqualTo(1));
        }
        [UnityTest] public IEnumerator SourceDriftStopsBeforeAnyCopiedOutput()
        {
            string source = Material("drift"), target = folder + "/output.mat";
            Preview("asset_copy", new AssetCopyParameters { mappings = new[] { new AssetPathMapping { sourceGuid = AssetDatabase.AssetPathToGUID(source), targetPath = target } } });
            yield return Wait(); var material = AssetDatabase.LoadAssetAtPath<Material>(source); material.renderQueue = 3100; EditorUtility.SetDirty(material); AssetDatabase.SaveAssetIfDirty(material);
            LogAssert.Expect(LogType.Exception, new Regex("source_changed")); Apply(); yield return Wait();
            Assert.That(Result().status, Is.EqualTo("failed")); Assert.That(Result().savedCount, Is.Zero); Assert.That(File.Exists(target), Is.False);
        }
        [UnityTest] public IEnumerator MoveCycleUsesDeclaredTemporaryPathsAndPreservesGuids()
        {
            string a = Material("a"), b = Material("b"), ga = AssetDatabase.AssetPathToGUID(a), gb = AssetDatabase.AssetPathToGUID(b);
            Preview("asset_move", new AssetMoveParameters { mappings = new[] { new AssetPathMapping { sourceGuid = ga, targetPath = b }, new AssetPathMapping { sourceGuid = gb, targetPath = a } } });
            yield return Wait(); Assert.That(AssetOperationService.Results(task).items.All(row => row.afterJson.Contains("_UPilotMove_")), Is.True);
            Apply(); yield return Wait(); Assert.That(Result().status, Is.EqualTo("completed"), Result().error);
            Assert.That(AssetDatabase.GUIDToAssetPath(ga), Is.EqualTo(b)); Assert.That(AssetDatabase.GUIDToAssetPath(gb), Is.EqualTo(a));
        }
        [UnityTest] public IEnumerator DestinationDriftStopsBeforeCopyAndRetainsExistingOutput()
        {
            string source = Material("a"), target = folder + "/b.mat";
            Preview("asset_copy", new AssetCopyParameters { mappings = new[] { new AssetPathMapping { sourceGuid = AssetDatabase.AssetPathToGUID(source), targetPath = target } } });
            yield return Wait(); Material("b"); string existing = AssetDatabase.AssetPathToGUID(target);
            LogAssert.Expect(LogType.Exception, new Regex("destination_exists")); Apply(); yield return Wait();
            Assert.That(Result().status, Is.EqualTo("failed")); Assert.That(Result().savedCount, Is.Zero);
            Assert.That(AssetDatabase.AssetPathToGUID(target), Is.EqualTo(existing));
        }
        [UnityTest] public IEnumerator DeleteBlocksExternalReferencesButAllowsSelectedInternalReferences()
        {
            string texturePath = folder + "/texture.asset"; AssetDatabase.CreateAsset(new Texture2D(1, 1), texturePath);
            string materialPath = Material("reference"); var material = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
            // The built-in error shader has no required texture property: a known dependency is instead an AnimationClip object-reference key.
            string clipPath = folder + "/reference.anim"; var clip = new AnimationClip(); AssetDatabase.CreateAsset(clip, clipPath);
            AnimationUtility.SetObjectReferenceCurve(clip, new EditorCurveBinding { path = "", type = typeof(SpriteRenderer), propertyName = "m_Sprite" },
                new[] { new ObjectReferenceKeyframe { time = 0, value = AssetDatabase.LoadAssetAtPath<Texture2D>(texturePath) } });
            AssetDatabase.SaveAssetIfDirty(clip);
            string textureGuid = AssetDatabase.AssetPathToGUID(texturePath);
            Preview("asset_delete", new AssetDeleteParameters { assetGuids = new[] { textureGuid } }); yield return Wait();
            Assert.That(AssetOperationService.Results(task).items.Single().kind, Is.EqualTo("blocked"));
            Assert.That(Result().token, Is.Null.Or.Empty);
            Preview("asset_delete", new AssetDeleteParameters { assetGuids = new[] { textureGuid, AssetDatabase.AssetPathToGUID(clipPath) } }); yield return Wait();
            Apply(); yield return Wait(); Assert.That(Result().status, Is.EqualTo("completed"), Result().error);
            Assert.That(File.Exists(texturePath) || File.Exists(clipPath), Is.False); Assert.That(File.Exists(materialPath), Is.True);
            Assert.That(File.Exists(texturePath + ".meta") || File.Exists(clipPath + ".meta"), Is.False);
            Assert.That(AssetDatabase.AssetPathToGUID(texturePath, AssetPathToGUIDOptions.OnlyExistingAssets), Is.Empty);
            Assert.That(AssetDatabase.AssetPathToGUID(clipPath, AssetPathToGUIDOptions.OnlyExistingAssets), Is.Empty);
            Assert.That(Result().verifiedCount, Is.EqualTo(2));
        }

        [Serializable] public sealed class EmptyParameters { }
        private sealed class ControlledAction : AssetProjectAction<EmptyParameters>
        {
            internal readonly string Id = "tests.execution." + Guid.NewGuid().ToString("N");
            internal readonly TaskCompletionSource<bool> Started = new TaskCompletionSource<bool>();
            internal readonly TaskCompletionSource<bool> Gate = new TaskCompletionSource<bool>();
            internal int Calls, Continued, Verifications, Releases; internal bool Suspend, Fail, HoldEditorLocks, ReloadLocked, RefreshSuppressed;
            internal int Budget = 30; internal string Effect = "Test memory counters only", Mode = "EditMode";
            internal bool LocksHeld => ReloadLocked || RefreshSuppressed;
            public override AssetProjectActionInfo Describe() => new AssetProjectActionInfo { id = Id, version = "1", label = Id,
                parameterSchema = "{\"type\":\"object\"}", inputScope = "test memory", outputScope = "test counters", cancellation = "original gate", supportsPreview = false,
                modes = new[] { Mode }, executionTimeoutSeconds = Budget, effects = Effect, knownIndirectEffects = "None", outputs = "Test counters",
                triggersImport = false, triggersCompilation = false, callsExternal = false };
            protected override void Validate(EmptyParameters p) { }
            protected override IEnumerator Preview(AssetOperationContext c, EmptyParameters p) { yield break; }
            protected override IEnumerator Execute(AssetOperationContext c, EmptyParameters p)
            {
                Calls++;
                try
                {
                    if (HoldEditorLocks)
                    {
                        c.ObserveResources(() => LocksHeld);
                        EditorApplication.LockReloadAssemblies(); ReloadLocked = true;
                        AssetDatabase.DisallowAutoRefresh(); RefreshSuppressed = true;
                    }
                    Started.TrySetResult(true);
                    if (Suspend) { c.WaitFor(Gate.Task); yield return null; }
                    if (Fail) throw new InvalidOperationException("controlled_action_failure");
                    Continued++;
                }
                finally
                {
                    if (RefreshSuppressed) c.ReleaseOwned(() => { AssetDatabase.AllowAutoRefresh(); RefreshSuppressed = false; });
                    if (ReloadLocked) c.ReleaseOwned(() => { EditorApplication.UnlockReloadAssemblies(); ReloadLocked = false; });
                    if (HoldEditorLocks && !LocksHeld) Releases++;
                }
            }
            protected override IEnumerator Verify(AssetOperationContext c, EmptyParameters p) { Verifications++; yield break; }
        }
        private void RegisterAction(bool suspend = false, bool fail = false)
        {
            controlled = new ControlledAction { Suspend = suspend, Fail = fail }; AssetProjectActions.Register(controlled);
            Preview("project_action", new AssetProjectActionParameters { actionId = controlled.Id, actionVersion = "1", parametersJson = "{}" });
        }
        [UnityTest] public IEnumerator RegisteredActionExecutesAndVerifiesOnceWithHonestPreflight()
        {
            RegisterAction(); yield return Wait(); Assert.That(controlled.Calls, Is.Zero);
            Assert.That(AssetOperationService.Results(task).items.Single(row => row.selected).status, Is.EqualTo("preflight_only"));
            Apply(); yield return Wait(); Assert.That(Result().status, Is.EqualTo("completed"), Result().error);
            Assert.That(controlled.Calls, Is.EqualTo(1)); Assert.That(controlled.Verifications, Is.EqualTo(1));
        }
        [UnityTest] public IEnumerator FailedActionStopsBeforeVerificationAndDoesNotReplay()
        {
            RegisterAction(fail: true); yield return Wait(); LogAssert.Expect(LogType.Exception, new Regex("controlled_action_failure"));
            Apply(); yield return Wait(); Assert.That(Result().status, Is.EqualTo("failed"));
            Assert.That(controlled.Calls, Is.EqualTo(1)); Assert.That(controlled.Verifications, Is.Zero);
            yield return null; Assert.That(controlled.Calls, Is.EqualTo(1));
        }
        [UnityTest] public IEnumerator RegisteredActionUsesFrozenDeclarationAndOriginalBudget()
        {
            RegisterAction(suspend: true); yield return Wait();
            var declared = AssetProjectActions.Catalog().Single(info => info.id == controlled.Id); declared.effects = "mutated catalog copy";
            Assert.That(AssetProjectActions.Catalog().Single(info => info.id == controlled.Id).effects, Is.EqualTo(controlled.Effect));
            Assert.That(AssetOperationService.Catalog().operations.Single(info => info.id == "project_action").previewKind, Is.EqualTo("per_registered_action"));
            Apply();
            try
            {
                while (!controlled.Started.Task.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(controlled.Started.Task.IsCompleted, Is.True); Assert.That(Result().timeoutSeconds, Is.EqualTo(30));
                controlled.Gate.TrySetResult(true); yield return Wait(); Assert.That(Result().timeoutSeconds, Is.EqualTo(30));
            }
            finally { controlled.Gate.TrySetResult(true); }
        }
        [UnityTest] public IEnumerator RegisteredActionDeclarationDriftStopsBeforeExecution()
        {
            RegisterAction(); yield return Wait(); controlled.Effect = "Changed effects after preview";
            LogAssert.Expect(LogType.Exception, new Regex("project_action_declaration_changed")); Apply(); yield return Wait();
            Assert.That(Result().status, Is.EqualTo("failed")); Assert.That(controlled.Calls, Is.Zero); Assert.That(controlled.Verifications, Is.Zero);
        }
        [Test] public void RegisteredActionRejectsMissingBudgetAndUnsupportedMode()
        {
            var invalid = new ControlledAction { Budget = 0 };
            Assert.Throws<ArgumentException>(() => AssetProjectActions.Register(invalid));
            Assert.Throws<ArgumentException>(() => AssetProjectActions.Register(new ControlledAction { Mode = "PlayMode" }));
        }
        private sealed class TransitionProbeAdapter : IAssetOperationAdapter
        {
            internal readonly string Id = "tests.transition." + Guid.NewGuid().ToString("N");
            internal bool Began; internal int Verified;
            public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = Id, available = true, kind = "execute" };
            public IEnumerator Preview(AssetOperationContext c, string json)
            { c.AddItem(new AssetOperationItem { itemId = Id, kind = "effect" }); c.CompletePreview(Id); yield break; }
            public IEnumerator Execute(AssetOperationContext c, object plan)
            {
                c.BeginOwnedEditorTransition(); Began = true;
                var waiting = c.WaitForOwnedEditorTransition(); while (waiting.MoveNext()) yield return waiting.Current;
                c.EndOwnedEditorTransition(); Verified++; c.MarkVerified(); c.MarkEffectsVerified();
            }
        }
        [UnityTest] public IEnumerator FlowPreviewRetainsTheExactExceptionInsteadOfLoggingItTwice()
        {
            var adapter = new TransitionProbeAdapter();
            AssetOperationService.Register(adapter);
            var marker = new InvalidOperationException("controlled Flow operation failure");
            bool failAfterAdmission = false;
            var delivered = new System.Collections.Generic.List<Exception>();
            var failures = new PackageOperationFailures((error, operation) => delivered.Add(error));
            var authorization = new AssetOperationAuthorization {
                ownerId = "flow:test", parentScope = "test", failures = failures, remainingSeconds = () => 60,
                admissionGuard = () => { }, businessGuard = () => { if (failAfterAdmission) throw marker; }, releaseGuard = () => { }
            };
            var preview = AssetOperationService.Preview(new AssetOperationRequest {
                requestId = Guid.NewGuid().ToString("N"), operationId = adapter.Id, parametersJson = "{}"
            }, authorization);
            failAfterAdmission = true;
            task = preview.operationTaskId;
            yield return Wait();
            Assert.That(Result().status, Is.EqualTo("failed"));
            Assert.That(Result().error, Does.Contain(marker.Message));
            Assert.That(delivered, Is.EqualTo(new[] { marker }));
            Assert.That(failures.Original, Is.SameAs(marker));
            Assert.That(failures.Original.StackTrace, Does.Contain("Tick"));
            LogAssert.NoUnexpectedReceived();
        }

        private static AssetEditorTransitionEvidence Evidence(long sequence, string cycle = "before", string evidenceCycle = "before", bool compiling = false, int errors = 0) =>
            new AssetEditorTransitionEvidence(true, sequence, 1, "test-domain", !compiling, false, compiling, false, false,
                cycle, evidenceCycle, "compile-" + evidenceCycle, !compiling, !compiling, !compiling, errors, "");
        [UnityTest] public IEnumerator ImportCompletionRequiresNewAuthoritySampleAfterNativeReturn()
        {
            var current = Evidence(1); AssetEditorTransitionEvidenceAccess.Read = () => current;
            var adapter = new TransitionProbeAdapter(); AssetOperationService.Register(adapter); Preview(adapter.Id, new EmptyParameters()); yield return Wait(); Apply();
            while (!adapter.Began && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(adapter.Began, Is.True); yield return null; Assert.That(Result().terminal, Is.False); Assert.That(adapter.Verified, Is.Zero);
            current = Evidence(2); yield return Wait(); Assert.That(Result().status, Is.EqualTo("completed"), Result().error); Assert.That(adapter.Verified, Is.EqualTo(1));
        }
        [UnityTest] public IEnumerator NewCompileRequiresMatchingVerifiedEvidenceAndStopsOnActualErrors()
        {
            var current = Evidence(1); AssetEditorTransitionEvidenceAccess.Read = () => current;
            var adapter = new TransitionProbeAdapter(); AssetOperationService.Register(adapter); Preview(adapter.Id, new EmptyParameters()); yield return Wait(); Apply();
            while (!adapter.Began && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(adapter.Began, Is.True);
            current = Evidence(2, "new-cycle", "before", compiling: true); yield return null;
            current = Evidence(3, "new-cycle", "before"); yield return null;
            Assert.That(Result().terminal, Is.False); Assert.That(adapter.Verified, Is.Zero);
            LogAssert.Expect(LogType.Exception, new Regex("authoritative_compile_verification_failed"));
            current = Evidence(4, "new-cycle", "new-cycle", errors: 1); yield return Wait();
            Assert.That(Result().status, Is.EqualTo("failed")); Assert.That(adapter.Verified, Is.Zero);
        }
        [UnityTest] public IEnumerator CancellationRetainsOriginalPendingGateAndSkipsLaterBusiness()
        {
            RegisterAction(suspend: true); yield return Wait(); Apply();
            try
            {
                while (!controlled.Started.Task.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(controlled.Started.Task.IsCompleted, Is.True); Assert.That(controlled.Gate.Task.IsCompleted, Is.False);
                Assert.That(Result().terminal, Is.False); AssetOperationService.Cancel(task);
                yield return null; Assert.That(AssetOperationService.Observe().hasActiveWork, Is.True); Assert.That(Result().terminal, Is.False);
                controlled.Gate.TrySetResult(true); yield return Wait(); Assert.That(Result().status, Is.EqualTo("cancelled"));
                Assert.That(controlled.Continued, Is.Zero); Assert.That(controlled.Verifications, Is.Zero); Assert.That(controlled.Calls, Is.EqualTo(1));
            }
            finally { controlled.Gate.TrySetResult(true); }
        }
        [UnityTest] public IEnumerator EditorQuitInterruptWaitsForOriginalWorkerBeforeReleasingEditorLocks()
        {
            RegisterAction(suspend: true); controlled.HoldEditorLocks = true; yield return Wait(); Apply();
            try
            {
                while (!controlled.Started.Task.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(controlled.Started.Task.IsCompleted, Is.True); Assert.That(controlled.Gate.Task.IsCompleted, Is.False);
                Assert.That(controlled.LocksHeld, Is.True); Assert.That(AssetOperationService.Observe().holdsUnityResources, Is.True);
                string originalTask = task; double budget = Result().timeoutSeconds;
                LogAssert.Expect(LogType.Exception, new Regex("pending_work_unfinished; resource_release_unknown; exit=editor_quit"));
                AssetOperationService.Interrupt("editor_quit"); AssetOperationService.Interrupt("editor_quit");
                yield return null;
                Assert.That(Result().status, Is.EqualTo("stopping")); Assert.That(Result().terminal, Is.False); Assert.That(Result().cleanupPending, Is.True);
                Assert.That(Result().operationTaskId, Is.EqualTo(originalTask)); Assert.That(Result().timeoutSeconds, Is.EqualTo(budget));
                Assert.That(controlled.LocksHeld, Is.True); Assert.That(controlled.Releases, Is.Zero); Assert.That(controlled.Gate.Task.IsCompleted, Is.False);
                controlled.Gate.TrySetResult(true); yield return Wait();
                Assert.That(Result().status, Is.EqualTo("interrupted")); Assert.That(Result().error, Is.EqualTo("editor_quit"));
                Assert.That(controlled.Calls, Is.EqualTo(1)); Assert.That(controlled.Continued, Is.Zero); Assert.That(controlled.Verifications, Is.Zero);
                Assert.That(controlled.Releases, Is.EqualTo(1)); Assert.That(controlled.LocksHeld, Is.False);
                Assert.That(AssetOperationService.Observe().hasActiveWork, Is.False);
            }
            finally { controlled.Gate.TrySetResult(true); }
        }
        [UnityTest] public IEnumerator BuiltinSdkValidatorProducesActualReadOnlyEvidence()
        {
            string path = Material("inspect"); byte[] before = File.ReadAllBytes(path);
            Preview("project_action", new AssetProjectActionParameters { actionId = "builtin.verify_subasset_identities", actionVersion = "1",
                parametersJson = AssetExecutionJson.Write(new AssetVerificationParameters { paths = new[] { path } }) });
            yield return Wait(); Apply(); yield return Wait(); Assert.That(Result().status, Is.EqualTo("completed"), Result().error);
            Assert.That(AssetOperationService.Results(task).items.Any(row => row.assetPath == path && row.status == "verified"), Is.True);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        }
    }
}
