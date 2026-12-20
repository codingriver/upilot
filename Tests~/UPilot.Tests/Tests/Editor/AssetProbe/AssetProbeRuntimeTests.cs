using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Codingriver.AssetProbe.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class AssetProbeRuntimeTests
    {
        private string folder, prefabPath, spritePath, addedScenePath;
        private Scene originalScene, fixtureScene;
        private bool originalSceneDirty;
        private string originalScenePath;
        private int[] originalRootIds;
        private GameObject sceneRoot;
        private Func<string> previousAdmission;
        private bool previousEnabled;
        private ManualResetEventSlim workerGate;
        private double workerObservationDeadline;

        private sealed class UnreadableTextProvider : IAuditUiProvider
        {
            public bool IsImage(Component component) => false;
            public bool IsText(Component component) => component is Transform;
            public bool TryReadText(Component component, out string text) { text = null; return false; }
        }

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            workerObservationDeadline = 0;
            Assert.That(AuditPluginRuntime.Observe().hasActiveWork, Is.False, "Fixture must not replace existing work.");
            previousAdmission = AuditPluginRuntime.AdmissionFailure;
            previousEnabled = AuditPluginRuntime.Observe().enabled;
            AuditPluginRuntime.AdmissionFailure = () => null;
            AuditPluginRuntime.SetEnabled(true);
            folder = "Assets/__UPilotAssetProbeTests_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder));
            spritePath = folder + "/sprite.png";
            var texture = new Texture2D(2, 2);
            try { File.WriteAllBytes(spritePath, texture.EncodeToPNG()); }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(spritePath, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(spritePath);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.SaveAndReimport();
            originalScene = SceneManager.GetActiveScene();
            originalSceneDirty = originalScene.isDirty;
            originalScenePath = originalScene.path;
            originalRootIds = originalScene.GetRootGameObjects().Select(root => root.GetInstanceID()).OrderBy(id => id).ToArray();
            // Open a named owned copy, as FlowPackageSourceTests does. UTF's untitled scene stays untouched.
            string fixtureScenePath = folder + "/fixture.unity";
            addedScenePath = folder + "/added.unity";
            CopyEmptyScene(fixtureScenePath);
            CopyEmptyScene(addedScenePath); // Import before scan acceptance so the scope test changes only loaded scenes.
            fixtureScene = EditorSceneManager.OpenScene(fixtureScenePath, OpenSceneMode.Additive);
            SceneManager.SetActiveScene(fixtureScene);
            sceneRoot = new GameObject("GameObject");
            sceneRoot.AddComponent<Rigidbody>().isKinematic = true;
            sceneRoot.AddComponent<BoxCollider>().isTrigger = true;
            sceneRoot.AddComponent<SphereCollider>().isTrigger = true;
            sceneRoot.AddComponent<SpriteRenderer>().sprite = AssetDatabase.LoadAssetAtPath<Sprite>(spritePath);
            prefabPath = folder + "/fixture.prefab";
            PrefabUtility.SaveAsPrefabAsset(sceneRoot, prefabPath);
            EditorSceneManager.SaveScene(fixtureScene, folder + "/fixture.unity");
            double deadline = EditorApplication.timeSinceStartup + 15;
            do { yield return null; }
            while ((EditorApplication.isCompiling || EditorApplication.isUpdating) && EditorApplication.timeSinceStartup < deadline);
            Assert.That(EditorApplication.isCompiling || EditorApplication.isUpdating, Is.False);
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            DependencyGuidIndexService.BeforeSourceRead = null;
            workerGate?.Set();
            AuditPluginRuntime.Interrupt("fixture_cleanup");
            DependencyGuidIndexService.CancelAll();
            double deadline = workerObservationDeadline > 0 ? workerObservationDeadline : EditorApplication.timeSinceStartup + 10;
            while ((DependencyGuidIndexService.HasPendingWork || AuditPluginRuntime.Observe().hasActiveWork) &&
                   EditorApplication.timeSinceStartup < deadline) yield return null;
            bool drained = !DependencyGuidIndexService.HasPendingWork && !AuditPluginRuntime.Observe().hasActiveWork;
            AuditPluginRuntime.AdmissionFailure = previousAdmission;
            AuditPluginRuntime.SetEnabled(previousEnabled);
            if (drained) { workerGate?.Dispose(); workerGate = null; }
            if (originalScene.IsValid() && originalScene.isLoaded) SceneManager.SetActiveScene(originalScene);
            if (fixtureScene.IsValid() && fixtureScene.isLoaded) EditorSceneManager.CloseScene(fixtureScene, true);
            if (!string.IsNullOrEmpty(folder)) AssetDatabase.DeleteAsset(folder);
            if (originalRootIds != null && originalScene.IsValid() && originalScene.isLoaded)
            {
                Assert.That(originalScene.path, Is.EqualTo(originalScenePath), "Original scene path changed.");
                Assert.That(originalScene.isDirty, Is.EqualTo(originalSceneDirty), "Original scene dirty state changed.");
                CollectionAssert.AreEqual(originalRootIds,
                    originalScene.GetRootGameObjects().Select(root => root.GetInstanceID()).OrderBy(id => id).ToArray(),
                    "Original scene roots changed.");
            }
            Assert.That(drained, Is.True, "Fixture cleanup expired; actual work/resource termination remains unverified.");
        }

        private static void CopyEmptyScene(string path)
        {
            const string source = "Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/AssetProbeEmpty.unity";
            Assert.That(AssetDatabase.CopyAsset(source, path), Is.True, "Could not create named test-owned scene: " + path);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
        }

        private AuditRequest Request(AuditMode mode = AuditMode.PrefabColliderStatistics)
        {
            return new AuditRequest
            {
                scanId = Guid.NewGuid().ToString("D"), mode = mode.ToString(), scope = "SelectedPrefab",
                folder = folder, targetAssetPath = prefabPath, strategy = "UnityAssetDatabase",
                includeLoadedScenes = false, componentType = typeof(Transform).FullName
            };
        }

        private static IEnumerator WaitForTerminal(string id, double deadline)
        {
            while (!AuditPluginRuntime.Status(id).terminal && EditorApplication.timeSinceStartup < deadline)
                yield return null;
            Assert.That(AuditPluginRuntime.Status(id).terminal, Is.True, "Original scan did not reach a terminal state.");
        }

        [UnityTest]
        public IEnumerator CleanupReportsKnownRootsInternalSetsAndDynamicCoverage()
        {
            string candidates = folder + "/Candidates";
            AssetDatabase.CreateFolder(folder, "Candidates");
            string texture = candidates + "/internal.png";
            Assert.That(AssetDatabase.CopyAsset(spritePath, texture), Is.True);
            string internalPrefab = candidates + "/internal.prefab";
            var instance = new GameObject("Cleanup fixture");
            try
            {
                SceneManager.MoveGameObjectToScene(instance, fixtureScene);
                instance.AddComponent<SpriteRenderer>().sprite = AssetDatabase.LoadAssetAtPath<Sprite>(texture);
                PrefabUtility.SaveAsPrefabAsset(instance, internalPrefab);
            }
            finally { UnityEngine.Object.DestroyImmediate(instance); }
            string dynamicAsset = candidates + "/dynamic.prefab";
            Assert.That(AssetDatabase.CopyAsset(internalPrefab, dynamicAsset), Is.True);
            string externalTexture = candidates + "/external.png";
            Assert.That(AssetDatabase.CopyAsset(spritePath, externalTexture), Is.True);
            var externalRenderer = sceneRoot.GetComponent<SpriteRenderer>();
            externalRenderer.sprite = AssetDatabase.LoadAssetAtPath<Sprite>(externalTexture);
            PrefabUtility.SaveAsPrefabAsset(sceneRoot, prefabPath);
            string keptAsset = candidates + "/kept.png";
            Assert.That(AssetDatabase.CopyAsset(spritePath, keptAsset), Is.True);
            string standalone = candidates + "/unused.png";
            Assert.That(AssetDatabase.CopyAsset(spritePath, standalone), Is.True);
            var request = Request(AuditMode.CleanupCandidates);
            request.scope = "AssetFolder";
            request.folder = candidates;
            request.keepPaths = new[] { AssetDatabase.AssetPathToGUID(keptAsset) };
            request.reviewPaths = new[] { dynamicAsset };
            AuditPluginRuntime.Start(request);
            yield return WaitForTerminal(request.scanId, EditorApplication.timeSinceStartup + request.timeoutSeconds);
            var page = AuditPluginRuntime.Results(request.scanId);
            Assert.That(page.status, Is.EqualTo("completed"));
            Assert.That(page.coverage, Is.EqualTo("partial"));
            var rows = page.items.ToDictionary(row => row.AssetPath);
            Assert.That(rows[internalPrefab].ResultType, Is.EqualTo("CleanupCandidate"));
            Assert.That(rows[texture].ResultType, Is.EqualTo("NeedsReview"));
            Assert.That(rows[texture].DependencyPath, Does.Contain(dynamicAsset));
            Assert.That(rows[externalTexture].ResultType, Is.EqualTo("NeedsReview"));
            Assert.That(rows[externalTexture].DependencyPath, Does.Contain(prefabPath));
            Assert.That(rows[keptAsset].ResultType, Is.EqualTo("Retained"));
            Assert.That(rows[standalone].ResultType, Is.EqualTo("CleanupCandidate"));
            Assert.That(rows[standalone].Guid, Is.EqualTo(AssetDatabase.AssetPathToGUID(standalone)));
            Assert.That(rows[standalone].FileSizeBytes, Is.EqualTo(new FileInfo(standalone).Length));
        }



        [UnityTest]
        public IEnumerator AuditModesRunWithoutOpeningAWindow()
        {
            int windowCount = Resources.FindObjectsOfTypeAll<AssetProbeWindow>().Length;
            var modes = Enum.GetValues(typeof(AuditMode)).Cast<AuditMode>().Where(mode =>
                mode != AuditMode.CurrentResultStatistics && mode != AuditMode.SessionStatistics && mode != AuditMode.AuditConfiguration).ToArray();
            Assert.That(modes.Length, Is.EqualTo(22));
            double deadline = EditorApplication.timeSinceStartup + 45;
            foreach (var mode in modes)
            {
                AuditRequest request = Request(mode);
                if ((int)mode <= 6 || mode == AuditMode.PrefabDependencyHealth) request.scope = "PrefabFolder";
                if (mode == AuditMode.CleanupCandidates) request.scope = "AssetFolder";
                if (mode == AuditMode.SpriteExactReference)
                {
                    request.targetAssetPath = spritePath;
                    request.targetLocalFileId = AuditRequestIdentity.LocalId(AssetDatabase.LoadAssetAtPath<Sprite>(spritePath));
                }
                if (mode == AuditMode.SceneObjectReference || mode == AuditMode.SceneObjectStatistics)
                {
                    request.scope = "CurrentScene";
                    request.targetAssetPath = null;
                    request.targetGlobalObjectId = AuditRequestIdentity.GlobalId(sceneRoot);
                }
                var accepted = AuditPluginRuntime.Start(request);
                yield return WaitForTerminal(accepted.scanId, deadline);
                var status = AuditPluginRuntime.Status(accepted.scanId);
                Assert.That(status.status, Is.EqualTo("completed"), mode + ": " + status.reason);
                Assert.That(status.cleanupState, Is.EqualTo("verified"), mode.ToString());
                bool missingUguiCoverage = !status.uguiAvailable && (mode == AuditMode.UITextLocalization ||
                    mode == AuditMode.MissingSprite && request.checkImage);
                Assert.That(status.coverage, Is.EqualTo(missingUguiCoverage || mode == AuditMode.CleanupCandidates ? "partial" : "complete_within_declared_scope"), mode.ToString());
            }
            Assert.That(Resources.FindObjectsOfTypeAll<AssetProbeWindow>().Length, Is.EqualTo(windowCount));
        }

        [UnityTest]
        public IEnumerator MissingUiProviderRemainsExplicitPartialAfterProviderAppears()
        {
            IAuditUiProvider saved = AuditUiAccess.Provider;
            int warnings = 0;
            Application.LogCallback observer = (message, stack, type) =>
            {
                if (type == LogType.Warning && message.Contains("ugui_provider_unavailable")) warnings++;
            };
            Application.logMessageReceived += observer;
            try
            {
                foreach (AuditMode mode in new[] { AuditMode.MissingSprite, AuditMode.UITextLocalization })
                {
                    AuditUiAccess.Provider = null;
                    var accepted = AuditPluginRuntime.Start(Request(mode));
                    AuditUiAccess.Provider = saved ?? new UnreadableTextProvider();
                    yield return WaitForTerminal(accepted.scanId, EditorApplication.timeSinceStartup + 10);
                    var status = AuditPluginRuntime.Status(accepted.scanId);
                    Assert.That(status.status, Is.EqualTo("completed"));
                    Assert.That(status.coverage, Is.EqualTo("partial"));
                    Assert.That(status.uguiAvailable, Is.False);
                    CollectionAssert.AreEqual(new[] { "ugui_provider_unavailable" }, status.coverageGaps);
                }
                Assert.That(warnings, Is.EqualTo(2), "One warning per accepted run, not per object or poll.");
            }
            finally { AuditUiAccess.Provider = saved; Application.logMessageReceived -= observer; }
        }

        [UnityTest]
        public IEnumerator MissingAuditRowsPrefillExactFieldWithoutStartingAWrite()
        {
            string lost = folder + "/lost.png", missing = folder + "/missing.prefab";
            Assert.That(AssetDatabase.CopyAsset(spritePath, lost), Is.True);
            Assert.That(AssetDatabase.CopyAsset(prefabPath, missing), Is.True);
            var loaded = PrefabUtility.LoadPrefabContents(missing);
            try
            {
                loaded.GetComponent<SpriteRenderer>().sprite = AssetDatabase.LoadAssetAtPath<Sprite>(lost);
                PrefabUtility.SaveAsPrefabAsset(loaded, missing, out bool saved); Assert.That(saved, Is.True);
            }
            finally { PrefabUtility.UnloadPrefabContents(loaded); }
            Assert.That(AssetDatabase.DeleteAsset(lost), Is.True);
            AssetDatabase.ImportAsset(missing, ImportAssetOptions.ForceSynchronousImport);
            var request = Request(AuditMode.MissingSprite); request.targetAssetPath = missing; request.checkImage = false;
            var accepted = AuditPluginRuntime.Start(request);
            yield return WaitForTerminal(accepted.scanId, EditorApplication.timeSinceStartup + 15);
            Assert.That(AuditPluginRuntime.Status(accepted.scanId).status, Is.EqualTo("completed"));
            var row = AuditPluginRuntime.NativeResult(accepted.scanId).Items.Single(item => item.PropertyPath == "m_Sprite");
            var expected = AssetOperationAssets.PrefabObjectId(AssetDatabase.LoadAssetAtPath<GameObject>(missing).GetComponent<SpriteRenderer>(), missing);
            Assert.That(row.EditObjectId, Is.EqualTo(expected));
            byte[] bytes = File.ReadAllBytes(missing);
            var parameters = AssetAuditRepairNavigation.MissingReferences(new[] { row }, AssetDatabase.LoadAssetAtPath<Sprite>(spritePath));
            Assert.That(parameters.assignments.Single().objectId, Is.EqualTo(expected));
            Assert.That(parameters.assignments.Single().propertyPath, Is.EqualTo("m_Sprite"));
            CollectionAssert.AreEqual(new[] { missing }, parameters.paths);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(missing));
            Assert.That(AssetOperationService.Observe().hasActiveWork, Is.False);
        }

        [UnityTest]
        public IEnumerator VariantAuditProducesExplicitPropertyNavigationWithoutExpandingSourceScope()
        {
            string variant = folder + "/variant.prefab";
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath), fixtureScene);
            try
            {
                var renderer = instance.GetComponent<SpriteRenderer>(); renderer.color = Color.red;
                PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
                PrefabUtility.SaveAsPrefabAsset(instance, variant, out bool saved); Assert.That(saved, Is.True);
            }
            finally { UnityEngine.Object.DestroyImmediate(instance); }
            var request = Request(AuditMode.PrefabOverride); request.targetAssetPath = variant;
            var accepted = AuditPluginRuntime.Start(request);
            yield return WaitForTerminal(accepted.scanId, EditorApplication.timeSinceStartup + 15);
            Assert.That(AuditPluginRuntime.Status(accepted.scanId).status, Is.EqualTo("completed"));
            var row = AuditPluginRuntime.NativeResult(accepted.scanId).Items.Single(item => item.PropertyPath == "m_Color");
            var expected = AssetOperationAssets.PrefabObjectId(AssetDatabase.LoadAssetAtPath<GameObject>(variant).GetComponent<SpriteRenderer>(), variant);
            Assert.That(row.EditObjectId, Is.EqualTo(expected));
            foreach (string action in new[] { "apply", "revert" })
            {
                var parameters = AssetAuditRepairNavigation.Overrides(new[] { row }, action);
                CollectionAssert.AreEqual(new[] { variant }, parameters.paths, "Navigation must not silently authorize source writes.");
                Assert.That(parameters.fields.Single().objectId, Is.EqualTo(expected));
                Assert.That(parameters.fields.Single().propertyPath, Is.EqualTo("m_Color"));
                Assert.That(parameters.action, Is.EqualTo(action));
            }
            Assert.That(AssetOperationService.Observe().hasActiveWork, Is.False);
            Assert.Throws<ArgumentException>(() => AssetAuditRepairNavigation.Overrides(new[] { new AuditResultItem { AssetPath = variant } }, "revert"));
        }

        [UnityTest]
        public IEnumerator FrozenProviderWithUnreadableTextDoesNotClaimCompleteCoverage()
        {
            IAuditUiProvider saved = AuditUiAccess.Provider;
            try
            {
                AuditUiAccess.Provider = new UnreadableTextProvider();
                var accepted = AuditPluginRuntime.Start(Request(AuditMode.UITextLocalization));
                AuditUiAccess.Provider = null;
                yield return WaitForTerminal(accepted.scanId, EditorApplication.timeSinceStartup + 10);
                var status = AuditPluginRuntime.Status(accepted.scanId);
                Assert.That(status.status, Is.EqualTo("completed"));
                Assert.That(status.uguiAvailable, Is.True);
                Assert.That(status.coverage, Is.EqualTo("partial"));
                CollectionAssert.AreEqual(new[] { "text_property_unavailable:UnityEngine.Transform" }, status.coverageGaps);
            }
            finally { AuditUiAccess.Provider = saved; }
        }

        [UnityTest]
        public IEnumerator CurrentSceneIdentityIsFrozenBeforeFirstTick()
        {
            var request = Request();
            request.scope = "CurrentScene";
            request.targetAssetPath = null;
            var accepted = AuditPluginRuntime.Start(request);
            SceneManager.SetActiveScene(originalScene);
            yield return WaitForTerminal(accepted.scanId, EditorApplication.timeSinceStartup + 10);
            var status = AuditPluginRuntime.Status(accepted.scanId);
            Assert.That(status.status, Is.EqualTo("completed"), status.reason);
            var result = AuditPluginRuntime.Results(accepted.scanId);
            Assert.That(result.items.Count, Is.EqualTo(2));
            Assert.That(result.items.All(item => item.ScenePath == fixtureScene.path), Is.True);
            var frozen = JsonUtility.FromJson<AuditRequest>(status.requestJson);
            Assert.That(frozen.acceptedScenes.Count, Is.EqualTo(1));
            Assert.That(frozen.acceptedScenes[0].handle, Is.EqualTo((int)fixtureScene.handle));
        }

        [UnityTest]
        public IEnumerator LoadedSceneSetDoesNotExpandAfterAcceptance()
        {
            var request = Request(AuditMode.ComponentUsage);
            request.scope = "LoadedScenes";
            request.targetAssetPath = null;
            var accepted = AuditPluginRuntime.Start(request);
            Scene added = EditorSceneManager.OpenScene(addedScenePath, OpenSceneMode.Additive);
            string unexpectedName = "UnacceptedScope_" + Guid.NewGuid().ToString("N");
            var unexpected = new GameObject(unexpectedName);
            SceneManager.MoveGameObjectToScene(unexpected, added);
            try
            {
                yield return WaitForTerminal(accepted.scanId, EditorApplication.timeSinceStartup + 10);
                var status = AuditPluginRuntime.Status(accepted.scanId);
                Assert.That(status.status, Is.EqualTo("completed"), status.reason);
                var frozen = JsonUtility.FromJson<AuditRequest>(status.requestJson);
                Assert.That(frozen.acceptedScenes.Any(scene => scene.handle == added.handle), Is.False);
                Assert.That(AuditPluginRuntime.NativeResult(accepted.scanId).Items.Any(item =>
                    (item.HierarchyPath ?? "").Contains(unexpectedName)), Is.False);
            }
            finally { EditorSceneManager.CloseScene(added, true); }
        }

        [UnityTest]
        public IEnumerator ClosingAcceptedSceneInvalidatesOriginalRun()
        {
            var request = Request();
            request.scope = "CurrentScene";
            request.targetAssetPath = null;
            var accepted = AuditPluginRuntime.Start(request);
            EditorSceneManager.CloseScene(fixtureScene, true);
            yield return WaitForTerminal(accepted.scanId, EditorApplication.timeSinceStartup + 10);
            var status = AuditPluginRuntime.Status(accepted.scanId);
            Assert.That(status.status, Is.EqualTo("interrupted"));
            Assert.That(status.coverage, Is.EqualTo("invalidated"));
            Assert.That(status.resultCount, Is.Zero);
        }

        [UnityTest]
        public IEnumerator AcceptanceFreezesInputsAndRetainsDistinctRigidbodyCount()
        {
            var request = Request();
            request.rules.Name = "Frozen rules";
            var accepted = AuditPluginRuntime.Start(request);
            request.folder = "Assets/does-not-exist";
            request.rules.Name = "Mutated caller";
            request.rules.IgnoreRules.Add(new AuditConfigRule { Pattern = "*", MatchType = AuditRuleMatchType.Wildcard });
            yield return WaitForTerminal(accepted.scanId, EditorApplication.timeSinceStartup + 10);
            var status = AuditPluginRuntime.Status(accepted.scanId);
            Assert.That(status.status, Is.EqualTo("completed"));
            Assert.That(status.resultCount, Is.EqualTo(2));
            Assert.That(status.rulesJson, Does.Contain("Frozen rules").And.Not.Contain("Mutated caller"));
            var native = AuditPluginRuntime.NativeResult(accepted.scanId);
            Assert.That(native.PageId, Is.EqualTo(AuditPageId.Prefab));
            Assert.That(native.ColliderSummary.rigidbodyCount, Is.EqualTo(1));
            Assert.That(native.ColliderSummary.colliderCount, Is.EqualTo(2));
            Assert.That(native.Clone().ColliderSummary.rigidbodyCount, Is.EqualTo(1));
        }

        [Test]
        public void DisabledHostBusyAndConcurrentRequestsAreRefused()
        {
            AuditPluginRuntime.SetEnabled(false);
            Assert.Throws<InvalidOperationException>(() => AuditPluginRuntime.Start(Request()));
            AuditPluginRuntime.SetEnabled(true);
            AuditPluginRuntime.AdmissionFailure = () => "host_busy";
            Assert.That(Assert.Throws<InvalidOperationException>(() => AuditPluginRuntime.Start(Request())).Message, Is.EqualTo("host_busy"));
            AuditPluginRuntime.AdmissionFailure = () => null;
            var accepted = AuditPluginRuntime.Start(Request());
            Assert.Throws<InvalidOperationException>(() => AuditPluginRuntime.Start(Request()));
            Assert.That(AuditPluginRuntime.Cancel(accepted.scanId).status, Is.EqualTo("cancelled"));
            Assert.That(AuditPluginRuntime.Status(accepted.scanId).coverage, Is.EqualTo("partial"));
        }

        [UnityTest]
        public IEnumerator IndexCancellationActuallyInterruptsSuspendedProductionRead()
        {
            workerGate = new ManualResetEventSlim(false);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int mainThread = Thread.CurrentThread.ManagedThreadId;
            DependencyGuidIndexService.BeforeSourceRead = token =>
            {
                if (Thread.CurrentThread.ManagedThreadId == mainThread) throw new InvalidOperationException("Worker ran on main thread.");
                started.TrySetResult(true);
                workerGate.Wait(token); // Worker-only gate; cancellation has no main-thread continuation dependency.
            };
            double deadline = EditorApplication.timeSinceStartup + 10;
            var request = Request(AuditMode.DirectReverseDependency);
            request.scope = "PrefabFolder";
            request.strategy = "GuidIndex";
            var accepted = AuditPluginRuntime.Start(request);
            try
            {
                while (!started.Task.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(started.Task.IsCompleted, Is.True);
                Assert.That(AuditPluginRuntime.Status(accepted.scanId).terminal, Is.False);
                Assert.That(DependencyGuidIndexService.HasPendingWork, Is.True);
                DependencyGuidIndexService.OpenWindowSession();
                DependencyGuidIndexService.CloseWindowSession();
                Assert.That(AuditPluginRuntime.Status(accepted.scanId).terminal, Is.False, "Closing GUI must not own MCP work.");
                AuditPluginRuntime.Cancel(accepted.scanId);
                yield return WaitForTerminal(accepted.scanId, deadline);
                Assert.That(AuditPluginRuntime.Status(accepted.scanId).status, Is.EqualTo("cancelled"));
                Assert.That(AuditPluginRuntime.Status(accepted.scanId).cleanupState, Is.EqualTo("verified"));
                Assert.That(DependencyGuidIndexService.HasPendingWork, Is.False);
            }
            finally { DependencyGuidIndexService.BeforeSourceRead = null; workerGate.Set(); DependencyGuidIndexService.CancelAll(); }
        }

        [UnityTest]
        public IEnumerator IndexSourceInvalidationInterruptsOriginalRunWithoutFallback()
        {
            workerGate = new ManualResetEventSlim(false);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            DependencyGuidIndexService.BeforeSourceRead = token =>
            {
                started.TrySetResult(true);
                workerGate.Wait(token); // Production worker only; no reverse dependency on the Unity thread.
                throw new DependencyGuidIndexInvalidatedException();
            };
            double deadline = EditorApplication.timeSinceStartup + 10;
            workerObservationDeadline = deadline; // The fixture must not restart this test's cleanup observation budget.
            var request = Request(AuditMode.DirectReverseDependency);
            request.scope = "PrefabFolder";
            request.strategy = "GuidIndex";
            request.indexSettings.FallbackToUnity = true;
            request.indexSettings.MaxWorkerCount = 1;
            var accepted = AuditPluginRuntime.Start(request);
            try
            {
                while (!started.Task.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(started.Task.IsCompleted, Is.True);
                Assert.That(AuditPluginRuntime.Status(accepted.scanId).terminal, Is.False);
                Assert.That(DependencyGuidIndexService.HasPendingWork, Is.True);
                LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("\\[AssetProbe\\] source_changed："));
                workerGate.Set();
                yield return WaitForTerminal(accepted.scanId, deadline);
                var status = AuditPluginRuntime.Status(accepted.scanId);
                Assert.That(status.scanId, Is.EqualTo(accepted.scanId));
                Assert.That(status.status, Is.EqualTo("interrupted"));
                Assert.That(status.coverage, Is.EqualTo("invalidated"));
                Assert.That(status.reason, Is.EqualTo("source_changed"));
                Assert.That(status.fallbackCount, Is.Zero);
                Assert.That(status.timeoutSeconds, Is.EqualTo(accepted.timeoutSeconds));
                Assert.That(status.cleanupState, Is.EqualTo("verified"));
            }
            finally { DependencyGuidIndexService.BeforeSourceRead = null; workerGate.Set(); DependencyGuidIndexService.CancelAll(); }
        }

        [UnityTest]
        public IEnumerator DomainExitPublishesInterruptedSnapshotBeforeUncooperativeWorkerDrains()
        {
            workerGate = new ManualResetEventSlim(false);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            DependencyGuidIndexService.BeforeSourceRead = token =>
            {
                started.TrySetResult(true);
                if (!workerGate.Wait(TimeSpan.FromSeconds(8))) token.ThrowIfCancellationRequested();
            };
            double deadline = EditorApplication.timeSinceStartup + 10;
            var request = Request(AuditMode.DirectReverseDependency);
            request.strategy = "GuidIndex";
            request.scope = "PrefabFolder";
            AuditRunStatus notification = null;
            Action<AuditRunStatus> observer = value => notification = value;
            AuditPluginRuntime.Completed += observer;
            var accepted = AuditPluginRuntime.Start(request);
            try
            {
                while (!started.Task.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(started.Task.IsCompleted, Is.True);
                Assert.That(AuditPluginRuntime.Status(accepted.scanId).terminal, Is.False);
                AuditPluginRuntime.InterruptForDomainExit("domain_reload");
                Assert.That(notification, Is.Not.Null);
                Assert.That(notification.scanId, Is.EqualTo(accepted.scanId));
                Assert.That(notification.status, Is.EqualTo("interrupted"));
                Assert.That(notification.cleanupState, Is.EqualTo("unverified"));
                Assert.That(AuditPluginRuntime.Observe().hasActiveWork, Is.True);
                workerGate.Set();
                while (AuditPluginRuntime.Observe().hasActiveWork && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(AuditPluginRuntime.Observe().hasActiveWork, Is.False);
            }
            finally
            {
                AuditPluginRuntime.Completed -= observer;
                DependencyGuidIndexService.BeforeSourceRead = null;
                workerGate.Set();
                DependencyGuidIndexService.CancelAll();
            }
        }

        [UnityTest]
        public IEnumerator ColliderWriteSavesOnlySelectedPrefab()
        {
            string materialPath = folder + "/unrelated.mat";
            var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
            AssetDatabase.CreateAsset(material, materialPath);
            byte[] originalBytes = File.ReadAllBytes(materialPath);
            material.name = "unsaved unrelated draft";
            EditorUtility.SetDirty(material);
            yield return null;
            var accepted = AuditPluginRuntime.Start(Request());
            yield return WaitForTerminal(accepted.scanId, EditorApplication.timeSinceStartup + 10);
            var item = AuditPluginRuntime.NativeResult(accepted.scanId).Items.First(value => value.ComponentType == "BoxCollider");
            var preview = PrefabColliderStatisticsPage.StartTriggerOffPreview(new[] { item }, out _);
            double deadline = EditorApplication.timeSinceStartup + 20;
            while (!AssetOperationService.Status(preview.operationTaskId).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
            preview = AssetOperationService.Status(preview.operationTaskId);
            Assert.That(preview.status, Is.EqualTo("completed"), preview.error);
            var write = AssetOperationService.Apply(new AssetOperationApplyRequest { requestId = Guid.NewGuid().ToString("N"), planId = preview.planId, token = preview.token });
            while (!AssetOperationService.Status(write.operationTaskId).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(AssetOperationService.Status(write.operationTaskId).status, Is.EqualTo("completed"), AssetOperationService.Status(write.operationTaskId).error);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).GetComponent<BoxCollider>().isTrigger, Is.False);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).GetComponent<SphereCollider>().isTrigger, Is.True);
            CollectionAssert.AreEqual(originalBytes, File.ReadAllBytes(materialPath));
            Assert.That(EditorUtility.IsDirty(material), Is.True, "Unrelated draft must remain unsaved.");
        }
    }
}
