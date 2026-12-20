// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using CodingRiver.UPilot.Rendering;
using CodingRiver.UPilot.Flow;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests
{
    public sealed class RenderingDiagnosticsTests
    {
        private Scene _scene;
        private GameObject _root;
        private Mesh _mesh;
        private Material _material;
        private Func<RenderingAuthorization, string> _admission;
        private Func<RenderingAuthorization, Action> _owner;
        private bool _enabled;
        private string _scan;
        private string _assetFolder;
        [SetUp] public void SetUp()
        {
            if (RenderingDiagnosticService.Observe().hasActiveWork) Assert.Ignore("An existing rendering owner is active; fixture does not cancel unrelated work.");
            _scan = null; _assetFolder = null;
            _enabled = RenderingDiagnosticService.Observe().enabled; _admission = RenderingDiagnosticService.AdmissionFailure; _owner = RenderingDiagnosticService.CaptureOwner;
            RenderingDiagnosticService.AdmissionFailure = _ => ""; RenderingDiagnosticService.CaptureOwner = null; RenderingDiagnosticService.SetEnabled(true);
            _scene = EditorSceneManager.NewPreviewScene(); _root = new GameObject("Rendering fixture"); SceneManager.MoveGameObjectToScene(_root, _scene);
            _mesh = RenderingSampleService.CreateMesh(false);
            _material = new Material(Shader.Find("Hidden/UPilot/RenderingDiagnostics/Sample")) { enableInstancing = true };
            _root.AddComponent<MeshFilter>().sharedMesh = _mesh; _root.AddComponent<MeshRenderer>().sharedMaterial = _material;
        }
        [TearDown] public void TearDown()
        {
            if (_scan != null) RenderingDiagnosticService.Cancel(_scan);
            if (_root != null) Object.DestroyImmediate(_root);
            if (_mesh != null) Object.DestroyImmediate(_mesh);
            if (_material != null) Object.DestroyImmediate(_material);
            if (_scene.IsValid()) EditorSceneManager.ClosePreviewScene(_scene);
            bool folderReleased = _assetFolder == null || !AssetDatabase.IsValidFolder(_assetFolder) || AssetDatabase.DeleteAsset(_assetFolder);
            RenderingDiagnosticService.SetEnabled(_enabled); RenderingDiagnosticService.AdmissionFailure = _admission; RenderingDiagnosticService.CaptureOwner = _owner;
            Assert.That(folderReleased, Is.True, "Owned temporary prefab fixture folder must be released.");
        }
        [Test] public void SampleTickReportsOperationAndIndependentCleanupFaultOnceEach()
        {
            const System.Reflection.BindingFlags internalInstance = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            const System.Reflection.BindingFlags internalStatic = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var service = typeof(RenderingSampleService);
            var active = service.GetField("_active", internalStatic);
            Assert.That(RenderingSampleService.HasActive, Is.False);
            var runType = service.GetNestedType("Run", System.Reflection.BindingFlags.NonPublic);
            var run = Activator.CreateInstance(runType, true);
            string id = Guid.NewGuid().ToString("D");
            var operation = new InvalidOperationException("sample execution " + id);
            var cleanup = new InvalidOperationException("sample release " + id);
            var delivered = new System.Collections.Generic.List<Exception>();
            var failures = new PackageOperationFailures((error, context) => delivered.Add(error));
            var status = new RenderingSampleStatus { requestId = id, ownership = new RenderingOwnershipReceipt() };
            void Set(string key, object value) => runType.GetField(key, internalInstance).SetValue(run, value);
            Set("request", new RenderingSampleRequest { requestId = id });
            Set("status", status); Set("failures", failures); Set("root", _root);
            Set("ownerGuard", (Action)(() => throw operation));
            Set("releaseGuard", (Action)(() => throw cleanup));
            const string receipt = "UPilot.Rendering.Sample.Active.v1";
            string previous = SessionState.GetString(receipt, "");
            try
            {
                active.SetValue(null, run);
                service.GetMethod("Tick", internalStatic).Invoke(null, null);
                Assert.That(delivered, Is.EqualTo(new[] { operation, cleanup }));
                Assert.That(failures.Original, Is.SameAs(operation));
                Assert.That(failures.Cleanup, Is.SameAs(cleanup));
                Assert.That(status.cleanup, Is.EqualTo("unverified"));
                Assert.That(status.remainingOwnedObjects, Is.Positive);
                service.GetMethod("Tick", internalStatic).Invoke(null, null);
                Assert.That(delivered.Count, Is.EqualTo(2));
            }
            finally
            {
                active.SetValue(null, null);
                if (previous == "") SessionState.EraseString(receipt); else SessionState.SetString(receipt, previous);
            }
        }

        [UnityTest] public IEnumerator ScanReportsItsOriginalFailureOnceWithoutStepPolling()
        {
            yield return null;
            var request = Request(); _scan = request.requestId;
            var original = new InvalidOperationException("scan owner revoked " + _scan);
            RenderingDiagnosticService.CaptureOwner = _ => () => throw original;
            var errors = new System.Collections.Generic.List<Exception>();
            var failures = new PackageOperationFailures((error, context) => errors.Add(error), message => Assert.Fail(message));
            RenderingDiagnosticService.Start(request, failures);
            var deadline = EditorApplication.timeSinceStartup + 10;
            while (!RenderingDiagnosticService.Status(_scan).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
            var status = RenderingDiagnosticService.Status(_scan);
            Assert.That(status.status, Is.EqualTo("failed"));
            Assert.That(status.cleanup, Is.EqualTo("verified"));
            Assert.That(errors, Is.EqualTo(new[] { original }));
            Assert.That(failures.WasReported(original), Is.True);
            Assert.That(original.StackTrace, Is.Not.Empty);
        }

        [Test] public void OverlayCleanupDeadlineReportsOneIndependentErrorAfterOwnerFault()
        {
            // A revoked lease no longer touches SceneView. Exercise its timer without leaving a live overlay behind.
            const System.Reflection.BindingFlags privateStatic = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var service = typeof(RenderingOverlayService);
            var leases = (IDictionary)service.GetField("Leases", privateStatic).GetValue(null);
            string id = Guid.NewGuid().ToString("D");
            var type = service.GetNestedType("Lease", System.Reflection.BindingFlags.NonPublic);
            var lease = Activator.CreateInstance(type, true);
            var status = new RenderingOverlayStatus { status = "awaitingOwnerCleanup", cleanup = "pending" };
            var errors = new System.Collections.Generic.List<string>();
            var failures = new PackageOperationFailures((error, context) => errors.Add(error.Message), errors.Add);
            failures.Record(new InvalidOperationException("revoked " + id), "Rendering");
            type.GetField("request", fields).SetValue(lease, new RenderingOverlayRequest { requestId = id, timeoutSeconds = 0 });
            type.GetField("status", fields).SetValue(lease, status);
            type.GetField("failures", fields).SetValue(lease, failures);
            type.GetField("ownerRevoked", fields).SetValue(lease, true);
            leases.Add(id, lease);
            try
            {
                var tick = service.GetMethod("Tick", privateStatic);
                tick.Invoke(null, null); tick.Invoke(null, null);
                Assert.That(status.terminal, Is.True);
                Assert.That(status.cleanup, Is.EqualTo("unverified"));
                Assert.That(errors.Count, Is.EqualTo(2));
                Assert.That(errors[1], Does.Contain(id).And.Contain("deadline"));
                Assert.That(failures.TerminalErrorReported, Is.True);
            }
            finally { leases.Remove(id); }
        }

        [Test] public void UnreadableMeshMetadataDoesNotCloneOrReadVertexArrays()
        {
            var filter = _root.GetComponent<MeshFilter>(); var renderer = _root.GetComponent<MeshRenderer>();
            _mesh.UploadMeshData(true); var fact = RenderingFacts.ReadMesh(_mesh); var rendererFact = RenderingFacts.ReadRenderer(renderer, null);
            Assert.That(fact.isReadable, Is.False); Assert.That(fact.vertexCount, Is.EqualTo(3)); Assert.That(fact.subMeshes[0].triangleCount, Is.EqualTo("1"));
            Assert.That(filter.sharedMesh, Is.SameAs(_mesh)); Assert.That(renderer.sharedMaterial, Is.SameAs(_material)); Assert.That(rendererFact.meshKey, Is.EqualTo(fact.identity.key));
            Assert.That(rendererFact.visibilityReasons, Does.Contain("cameraNotSelected"));
        }
        [Test] public void ExplicitCameraReasonsKeepLayerAndGeometricEvidenceSeparate()
        {
            var cameraObject = new GameObject("camera"); cameraObject.transform.SetParent(_root.transform); var camera = cameraObject.AddComponent<Camera>();
            camera.transform.position = new Vector3(0, 0, -10); camera.cullingMask = 0; _root.GetComponent<Renderer>().enabled = false;
            var fact = RenderingFacts.ReadRenderer(_root.GetComponent<Renderer>(), RenderingFacts.ReadCamera(camera));
            Assert.That(fact.visibilityReasons, Does.Contain("disabled")); Assert.That(fact.visibilityReasons, Does.Contain("layerExcluded"));
            Assert.That(fact.visibilityReasons, Does.Contain("intersectsFrustum")); Assert.That(fact.camera.identity.key, Is.EqualTo(RenderingFacts.Identity(camera).key));
        }
        [TestCase("zero")]
        [TestCase("singular")]
        [TestCase("nan")]
        [TestCase("infinity")]
        public void InvalidFrustumMatrixRemainsUnknown(string kind)
        {
            var matrix = Matrix4x4.identity;
            if (kind == "zero") matrix = Matrix4x4.zero;
            else if (kind == "singular") matrix.m11 = 0;
            else if (kind == "nan") matrix.m00 = float.NaN;
            else matrix.m23 = float.PositiveInfinity;
            Assert.That(RenderingFacts.ClassifyFrustum(matrix, new Bounds(Vector3.zero, Vector3.one)), Is.EqualTo("unknown"));
        }
        [Test] public void InvalidBoundsRemainUnknownAndValidOutsideBoundsStayDistinct()
        {
            Assert.That(RenderingFacts.ClassifyFrustum(Matrix4x4.identity, new Bounds(new Vector3(float.NaN, 0, 0), Vector3.one)), Is.EqualTo("unknown"));
            Assert.That(RenderingFacts.ClassifyFrustum(Matrix4x4.identity, new Bounds(Vector3.zero, new Vector3(-1, 1, 1))), Is.EqualTo("unknown"));
            Assert.That(RenderingFacts.ClassifyFrustum(Matrix4x4.identity, new Bounds(Vector3.one * 10, Vector3.one)), Is.EqualTo("outsideFrustum"));
        }
        [Test] public void AllProductionRenderingStepsDeclareActualNoFocusRequirements()
        {
            IFlowStepMetadataProvider[] steps = { new RenderingScanStep(), new RenderingAssertStep(), new RenderingSampleStep(), new RenderingOverlayStep(), new RenderingCompareStep(), new RenderingAssociateStep() };
            foreach (var step in steps)
            {
                var focus = step.DescribeMetadata().focus; Assert.That(focus, Is.Not.Null, step.GetType().Name);
                Assert.That(focus.osForeground, Is.EqualTo("notRequired")); Assert.That(focus.unityView, Is.EqualTo("notRequired")); Assert.That(focus.control, Is.EqualTo("notRequired"));
                Assert.That(focus.recoveryLimit, Is.Zero); Assert.That(focus.replayPolicy, Is.EqualTo("none"));
            }
        }
        [Test] public void PropertyBlockAndStaticMembershipExcludeInstancingCandidates()
        {
            var fact = RenderingFacts.ReadRenderer(_root.GetComponent<Renderer>(), null);
            Assert.That(RenderingRules.InstancingCandidateKey(fact), Is.Not.Empty);
            fact.hasPropertyBlock = true; Assert.That(RenderingRules.InstancingCandidateKey(fact), Is.Empty);
            fact.hasPropertyBlock = false; fact.isPartOfStaticBatch = true; Assert.That(RenderingRules.InstancingCandidateKey(fact), Is.Empty);
            fact.isPartOfStaticBatch = false; fact.rendererType = "UnityEngine.SkinnedMeshRenderer"; Assert.That(RenderingRules.InstancingCandidateKey(fact), Is.Empty);
        }
        [Test] public void UnknownConfigurationDoesNotBecomeDisabledFact()
        {
            var fact = RenderingFacts.ReadRenderer(_root.GetComponent<Renderer>(), null);
            var rules = RenderingRules.Evaluate(fact, "Built-in", true, "6000.3.0", false, false, false).ToArray();
            Assert.That(rules.Any(x => x.ruleId == "static-batching.configuration-unknown"), Is.True);
            Assert.That(rules.Any(x => x.ruleId.EndsWith("platform-disabled", StringComparison.Ordinal)), Is.False);
            Assert.That(RenderingRules.HasDynamicThreshold("custom", "6000.3.0"), Is.False);
        }
        [Test] public void PaginationRejectsCrossSnapshotAndChangedFilters()
        {
            var data = new RenderingSnapshot { snapshotId = Guid.NewGuid().ToString("D"), request = new RenderingScanRequest { requestId = Guid.NewGuid().ToString("D") }, status = new RenderingStatus { terminal = true, coverage = "complete" } };
            data.findings.Add(new RenderingFinding { objectKey = "a", reason = "match" }); data.findings.Add(new RenderingFinding { objectKey = "b", reason = "match" });
            var first = RenderingDiagnosticService.Page(data, new RenderingQuery { requestId = data.request.requestId, limit = 1 });
            Assert.That(first.hasMore, Is.True);
            var next = new RenderingQuery { requestId = data.request.requestId, offset = 1, limit = 1, expectedSnapshotId = first.snapshotId, queryKey = first.queryKey };
            Assert.That(RenderingDiagnosticService.Page(data, next).findings.Single().objectKey, Is.EqualTo("b"));
            next.objectKey = "b"; Assert.Throws<ArgumentException>(() => RenderingDiagnosticService.Page(data, next));
            next.objectKey = null; next.expectedSnapshotId = Guid.NewGuid().ToString("D"); Assert.Throws<ArgumentException>(() => RenderingDiagnosticService.Page(data, next));
        }
        [Test] public void StaleDomainCannotResolveReusedWireIdentity()
        { Assert.That(RenderingFacts.Resolve("", RenderingFacts.WireId(_root), "old-domain"), Is.Null); }
        [Test] public void DisplayNameChangeDoesNotRedirectOriginalIdentity()
        {
            var identity = RenderingFacts.Identity(_root); _root.name = "renamed fixture";
            Assert.That(RenderingFacts.ResolveIdentity(identity), Is.SameAs(_root));
            Object.DestroyImmediate(_root); Assert.That(RenderingFacts.ResolveIdentity(identity), Is.Null);
        }
        [Test] public void FlowRemainingBudgetClampsAndRejectsInsufficientOriginalTime()
        {
            var previous = RenderingDiagnosticService.RemainingOwnerMilliseconds;
            try
            {
                long remaining = 40000; RenderingDiagnosticService.RemainingOwnerMilliseconds = _ => remaining;
                var authorization = new RenderingAuthorization();
                Assert.That(RenderingDiagnosticService.ClampOwnerBudget(authorization, 120, 30), Is.EqualTo(40));
                remaining = 29999;
                Assert.Throws<InvalidOperationException>(() => RenderingDiagnosticService.ClampOwnerBudget(authorization, 120, 30));
            }
            finally { RenderingDiagnosticService.RemainingOwnerMilliseconds = previous; }
        }
        [Test] public void InvalidVersionAndBudgetAreRejectedBeforeAcceptance()
        {
            var request = Request(); request.schemaVersion = 2; Assert.Throws<ArgumentException>(() => RenderingDiagnosticService.Start(request));
            request.schemaVersion = 1; request.timeoutSeconds = 10; Assert.Throws<ArgumentOutOfRangeException>(() => RenderingDiagnosticService.Start(request));
            Assert.That(RenderingDiagnosticService.Observe().hasActiveWork, Is.False);
        }
        [TestCase(false)]
        [TestCase(true)]
        public void BackgroundPlaybackLeaseRestoresOriginalBaseline(bool baseline)
        {
            bool value = baseline; int writes = 0, guards = 0;
            var lease = new RenderingBackgroundPlaybackLease(() => value, next => { writes++; value = next; });
            lease.Acquire(() => guards++);
            Assert.That(value, Is.True); Assert.That(lease.OriginalValue, Is.EqualTo(baseline)); Assert.That(lease.RestoreVerified, Is.False);
            lease.Restore(() => guards++);
            Assert.That(value, Is.EqualTo(baseline)); Assert.That(lease.RestoreVerified, Is.True);
            Assert.That(writes, Is.EqualTo(baseline ? 0 : 2)); Assert.That(guards, Is.EqualTo(writes));
            lease.Restore(() => Assert.Fail("Verified release must not repeat mutation."));
        }
        [Test] public void BackgroundPlaybackRestoreRefusalRetainsUnverifiedEvidence()
        {
            bool value = false; int writes = 0;
            var lease = new RenderingBackgroundPlaybackLease(() => value, next => { writes++; value = next; });
            lease.Acquire(null);
            Assert.Throws<InvalidOperationException>(() => lease.Restore(() => throw new InvalidOperationException("Original cleanup authority expired.")));
            Assert.That(writes, Is.EqualTo(1)); Assert.That(value, Is.True); Assert.That(lease.RestoreVerified, Is.False);
        }
        [Test] public void BackgroundPlaybackRestoreReadbackMismatchCannotClaimRelease()
        {
            bool value = false;
            var lease = new RenderingBackgroundPlaybackLease(() => value, next => { if (next) value = true; });
            lease.Acquire(null);
            Assert.Throws<InvalidOperationException>(() => lease.Restore(null));
            Assert.That(value, Is.True); Assert.That(lease.RestoreVerified, Is.False);
        }
        [UnityTest] public IEnumerator BoundedScanPreservesBusinessReferencesAndFreezesResults()
        {
            yield return null; // settle fixture hierarchy notifications before freezing its scope
            var renderer = _root.GetComponent<Renderer>(); bool beforeEnabled = renderer.enabled, beforeActive = _root.activeSelf, beforeDirty = _scene.isDirty;
            var request = Request(); _scan = request.requestId; var accepted = RenderingDiagnosticService.Start(request);
            Assert.That(accepted.terminal, Is.False); double deadline = EditorApplication.timeSinceStartup + 10;
            while (!RenderingDiagnosticService.Status(_scan).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
            var status = RenderingDiagnosticService.Status(_scan); Assert.That(status.terminal, Is.True); Assert.That(status.status, Is.EqualTo("completed")); Assert.That(status.cleanup, Is.EqualTo("verified"));
            Assert.That(renderer.enabled, Is.EqualTo(beforeEnabled)); Assert.That(_root.activeSelf, Is.EqualTo(beforeActive)); Assert.That(_scene.isDirty, Is.EqualTo(beforeDirty));
            Assert.That(_root.GetComponent<MeshFilter>().sharedMesh, Is.SameAs(_mesh)); Assert.That(renderer.sharedMaterial, Is.SameAs(_material));
            var snapshot = RenderingDiagnosticService.Snapshot(_scan); Assert.That(snapshot.renderers.Count, Is.EqualTo(1));
            snapshot.renderers.Clear(); Assert.That(RenderingDiagnosticService.Snapshot(_scan).renderers.Count, Is.EqualTo(1));
            Assert.That(RenderingDiagnosticService.Start(request).terminal, Is.True);
            request.includeDisabled = false; Assert.Throws<InvalidOperationException>(() => RenderingDiagnosticService.Start(request));
        }
        [UnityTest] public IEnumerator AssetFolderKeepsVariantAndNestedOccurrenceIdentitySeparateFromSource()
        {
            string folderName = "UPilotRenderingIdentity_" + Guid.NewGuid().ToString("N");
            _assetFolder = "Assets/" + folderName;
            Assert.That(AssetDatabase.CreateFolder("Assets", folderName), Is.Not.Empty);
            var meshAsset = Object.Instantiate(_mesh); var materialAsset = Object.Instantiate(_material);
            AssetDatabase.CreateAsset(meshAsset, _assetFolder + "/mesh.asset");
            AssetDatabase.CreateAsset(materialAsset, _assetFolder + "/material.mat");
            _root.GetComponent<MeshFilter>().sharedMesh = meshAsset; _root.GetComponent<MeshRenderer>().sharedMaterial = materialAsset;
            string basePath = _assetFolder + "/base.prefab", variantPath = _assetFolder + "/variant.prefab", nestedPath = _assetFolder + "/nested.prefab";
            var baseAsset = PrefabUtility.SaveAsPrefabAsset(_root, basePath); Assert.That(baseAsset, Is.Not.Null);
            string baseRendererKey = RenderingFacts.Identity(baseAsset.GetComponent<Renderer>()).key;
            var variant = (GameObject)PrefabUtility.InstantiatePrefab(baseAsset, _scene);
            variant.GetComponent<Renderer>().enabled = false;
            PrefabUtility.RecordPrefabInstancePropertyModifications(variant.GetComponent<Renderer>());
            var variantAsset = PrefabUtility.SaveAsPrefabAsset(variant, variantPath);
            Assert.That(PrefabUtility.GetPrefabAssetType(variantAsset), Is.EqualTo(PrefabAssetType.Variant));
            var nested = new GameObject("Nested fixture"); SceneManager.MoveGameObjectToScene(nested, _scene);
            for (int index = 0; index < 2; index++)
            {
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(baseAsset, _scene);
                instance.transform.SetParent(nested.transform); instance.name = "Repeated source";
                instance.GetComponent<Renderer>().enabled = index == 0;
                PrefabUtility.RecordPrefabInstancePropertyModifications(instance.GetComponent<Renderer>());
            }
            Assert.That(PrefabUtility.SaveAsPrefabAsset(nested, nestedPath), Is.Not.Null);
            yield return null; // settle fixture asset/hierarchy notifications before freezing membership
            var request = new RenderingScanRequest { requestId = Guid.NewGuid().ToString("D"), scope = "AssetFolder", folder = _assetFolder, includeDisabled = true, maxCandidates = 100, timeoutSeconds = 60 };
            _scan = request.requestId; RenderingDiagnosticService.Start(request);
            double deadline = EditorApplication.timeSinceStartup + 15;
            while (!RenderingDiagnosticService.Status(_scan).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
            var status = RenderingDiagnosticService.Status(_scan);
            Assert.That(status.terminal, Is.True); Assert.That(status.status, Is.EqualTo("completed")); Assert.That(status.cleanup, Is.EqualTo("verified"));
            var facts = RenderingDiagnosticService.Snapshot(_scan).renderers;
            Assert.That(facts.Count, Is.EqualTo(4)); Assert.That(facts.Select(x => x.identity.key).Distinct().Count(), Is.EqualTo(4));
            Assert.That(facts.Single(x => x.identity.prefabAssetPath == basePath).enabled, Is.True);
            Assert.That(facts.Single(x => x.identity.prefabAssetPath == variantPath).enabled, Is.False);
            var nestedFacts = facts.Where(x => x.identity.prefabAssetPath == nestedPath).ToArray();
            Assert.That(nestedFacts.Length, Is.EqualTo(2)); Assert.That(nestedFacts.Count(x => x.enabled), Is.EqualTo(1));
            Assert.That(nestedFacts.Select(x => x.identity.prefabOccurrencePath).Distinct().Count(), Is.EqualTo(2));
            Assert.That(nestedFacts[0].identity.sourceObjectKey, Is.EqualTo(nestedFacts[1].identity.sourceObjectKey));
            foreach (var fact in facts)
            {
                Assert.That(fact.identity.prefabAssetGuid, Is.EqualTo(AssetDatabase.AssetPathToGUID(fact.identity.prefabAssetPath)));
                Assert.That(fact.identity.key, Does.StartWith("prefab-occurrence:" + fact.identity.prefabAssetGuid + ":"));
                if (fact.identity.prefabAssetPath == basePath)
                    Assert.That(fact.identity.sourceObjectKey, Is.Empty, "The base document's own renderer has no upstream prefab definition.");
                else
                    Assert.That(fact.identity.sourceObjectKey, Is.EqualTo(baseRendererKey), "Variant and nested occurrences must retain the exact shared base renderer provenance.");
                Assert.That(fact.identity.guid, Is.Null.Or.Empty); Assert.That(fact.identity.localFileId, Is.Null.Or.Empty);
                Assert.That(RenderingFacts.ResolveIdentity(fact.identity), Is.Null, "Historical occurrence must not locate its base source or a reused child position.");
            }
        }
        private RenderingScanRequest Request() => new() { requestId = Guid.NewGuid().ToString("D"), scope = "SelectedRoot", rootWireId = RenderingFacts.WireId(_root), domainId = RenderingFacts.DomainId, maxCandidates = 100 };
    }
}
