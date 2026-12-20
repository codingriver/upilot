using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public class UPilotPrefabPatchTests
    {
        private const string Folder = "Assets/UPilotPrefabPatchTests";
        private const string Path = Folder + "/Probe.prefab";

        [SetUp]
        public void SetUp()
        {
            AssetDatabase.CreateFolder("Assets", "UPilotPrefabPatchTests");
            var root = new GameObject("Probe");
            try
            {
                var child = new GameObject("Camera");
                child.transform.SetParent(root.transform);
                var camera = child.AddComponent<Camera>();
                camera.fieldOfView = 60;
                camera.nearClipPlane = 0.3f;
                // The retained smoke patches Camera fields; custom-script fixtures belonged to removed field-matrix tests.
                var saved = PrefabUtility.SaveAsPrefabAsset(root, Path, out bool success);
                Assert.That(success && saved != null, Is.True, "The initial prefab fixture must be saved successfully.");
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
        }

        [TearDown] public void TearDown() { AssetDatabase.DeleteAsset(Folder); }

        private static PrefabPatchPayload Request() => new()
        {
            assetPath = Path, hierarchyPath = "Camera", componentType = typeof(Camera).FullName,
            properties = new List<SerializedPropertyWrite> { new() { propertyPath = "field of view", value = "75" } },
        };

        [Test]
        public void DryRunDoesNotWriteAndApplyReloadsVerifiedFields()
        {
            var request = Request();
            var preview = UPilotPrefabPatchService.Patch(request);
            Assert.That(preview.error, Is.Empty);
            Assert.That(preview.sha256Before, Is.EqualTo(preview.sha256After));
            Assert.That(preview.changes[0].oldValue, Is.EqualTo("60"));
            request.dryRun = false;
            request.confirmToken = preview.confirmToken;
            var applied = UPilotPrefabPatchService.Patch(request);
            Assert.That(applied.error, Is.Empty);
            Assert.That(applied.applied && applied.persistenceVerified, Is.True);
            Assert.That(applied.metaSha256Before, Is.EqualTo(applied.metaSha256After));
            var root = PrefabUtility.LoadPrefabContents(Path);
            try
            {
                var camera = root.GetComponentInChildren<Camera>();
                Assert.That(camera.fieldOfView, Is.EqualTo(75));
                Assert.That(camera.nearClipPlane, Is.EqualTo(0.3f).Within(0.00001f));
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }

    }
}
