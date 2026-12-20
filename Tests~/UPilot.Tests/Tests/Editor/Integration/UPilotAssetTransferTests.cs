// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotAssetTransferTests
    {
        private string _root;
        private string _rootGuid;
        private Task<AssetTransferBatchResultPayload> _pending;
        private bool _unfinished;

        [SetUp]
        public void SetUp()
        {
            _root = "Assets/UPilotAssetTransferTests_" + Guid.NewGuid().ToString("N");
            _rootGuid = AssetDatabase.CreateFolder("Assets", Path.GetFileName(_root));
            Assert.That(_rootGuid, Is.Not.Empty);
            _pending = null;
            _unfinished = false;
        }

        [UnitySetUp]
        public IEnumerator WaitForFreshEditorAdmission()
        {
            var context = UPilotBridge.Instance.GetEditorExecutionContext("tests.asset.transfer.setup");
            long previousUpdate = context.contextUpdatedAt;
            double deadline = EditorApplication.timeSinceStartup + 10;
            do
            {
                yield return null;
                context = UPilotBridge.Instance.GetEditorExecutionContext("tests.asset.transfer.setup");
                if (context.contextUpdatedAt <= previousUpdate || context.playModeState != "edit") continue;
                bool admitted = false;
                try { UPilotEditorAutomationService.RequireMutationAllowed(); admitted = true; }
                catch (InvalidOperationException ex) when (ex.Message == "STEP_EDITOR_NOT_READY") { }
                if (admitted) yield break;
            } while (EditorApplication.timeSinceStartup < deadline);
            Assert.Fail("Fresh EditMode admission unavailable: " + JsonUtility.ToJson(context));
        }

        [TearDown]
        public void TearDown()
        {
            bool failed = TestContext.CurrentContext.Result.Outcome.Status != NUnit.Framework.Interfaces.TestStatus.Passed;
            if (_pending != null && !_pending.IsCompleted || _unfinished)
            {
                TestContext.WriteLine("Transfer work termination is unverified; preserving fixture " + _root);
                if (_pending != null)
                    _ = _pending.ContinueWith(t => { var observed = t.Exception; },
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                if (!failed) Assert.Fail("Transfer work did not terminate within its original observation deadline.");
                return;
            }
            if (AssetDatabase.AssetPathToGUID(_root) != _rootGuid)
            {
                if (!failed) Assert.Fail("Fixture root identity changed; refusing to delete " + _root);
                return;
            }
            Assert.That(AssetDatabase.DeleteAsset(_root), Is.True, "Fixture cleanup was not confirmed: " + _root);
        }

        [Test]
        public async Task CopyFilesPreservesSourcesAndImporterSettingsAndRefreshesOnce()
        {
            string first = Text("first.txt"), second = Text("second.txt");
            var importer = AssetImporter.GetAtPath(first);
            importer.userData = "transfer-importer-setting";
            importer.SaveAndReimport();
            string firstGuid = GuidAt(first), secondGuid = GuidAt(second);
            byte[] firstMeta = File.ReadAllBytes(Absolute(first) + ".meta");
            int refreshes = 0, pauses = 0, resumes = 0;
            var result = await Run(new[] { Pair(first, PathAt("first-copy.txt")), Pair(second, PathAt("second-copy.txt")) }, false,
                new AssetTransferHooks
                {
                    Refresh = () => { refreshes++; AssetDatabase.Refresh(); },
                    DisallowAutoRefresh = () => { pauses++; AssetDatabase.DisallowAutoRefresh(); },
                    AllowAutoRefresh = () => { resumes++; AssetDatabase.AllowAutoRefresh(); }
                });

            AssertSuccess(result, 2);
            Assert.That(refreshes, Is.EqualTo(1));
            Assert.That(pauses, Is.EqualTo(1));
            Assert.That(resumes, Is.EqualTo(1));
            Assert.That(GuidAt(first), Is.EqualTo(firstGuid));
            Assert.That(GuidAt(second), Is.EqualTo(secondGuid));
            Assert.That(File.ReadAllBytes(Absolute(first) + ".meta"), Is.EqualTo(firstMeta));
            Assert.That(GuidAt(PathAt("first-copy.txt")), Is.Not.Empty.And.Not.EqualTo(firstGuid));
            Assert.That(GuidAt(PathAt("second-copy.txt")), Is.Not.Empty.And.Not.EqualTo(secondGuid));
            Assert.That(AssetImporter.GetAtPath(PathAt("first-copy.txt")).userData, Is.EqualTo("transfer-importer-setting"));
            Assert.That(File.ReadAllBytes(Absolute(PathAt("first-copy.txt"))), Is.EqualTo(File.ReadAllBytes(Absolute(first))));
            Assert.That(result.results.All(item => !item.guidPreserved), Is.True);
        }



































        private async Task<AssetTransferBatchResultPayload> Run(IReadOnlyList<AssetPathPairPayload> items, bool move,
            AssetTransferHooks hooks = null)
        {
            Task deadline = Task.Delay(TimeSpan.FromSeconds(15));
            await WaitForFreshProductionAdmission(deadline);
            _pending = UPilotAssetTransferService.TransferAsync(items, move, hooks: hooks);
            return await Observe(_pending, deadline);
        }

        private static async Task WaitForFreshProductionAdmission(Task deadline)
        {
            var context = UPilotBridge.Instance.GetEditorExecutionContext("tests.asset.transfer.pre_dispatch");
            long baseline = context.contextUpdatedAt;
            while (!deadline.IsCompleted)
            {
                // Fixture imports happened after UnitySetUp. Wait for a fresh authoritative Editor tick
                // before the one actual transfer dispatch; never retry or bypass that dispatch's admission.
                await Task.Yield();
                context = UPilotBridge.Instance.GetEditorExecutionContext("tests.asset.transfer.pre_dispatch");
                if (context.contextUpdatedAt <= baseline || context.playModeState != "edit") continue;
                try
                {
                    UPilotAssetTransferService.RequireReady();
                    return;
                }
                catch (InvalidOperationException ex) when (ex.Message == "STEP_EDITOR_NOT_READY") { }
            }
            Assert.Fail("Fresh production admission did not arrive within the original transfer deadline: " + JsonUtility.ToJson(context));
        }

        private async Task<AssetTransferBatchResultPayload> Observe(Task<AssetTransferBatchResultPayload> task, Task deadline)
        {
            await Task.WhenAny(task, deadline);
            if (!task.IsCompleted)
            {
                _unfinished = true;
                Assert.Fail("Transfer observation expired; work termination is unverified.");
            }
            try { return await task; }
            catch (OperationCanceledException)
            {
                Assert.Fail("Unexpected task cancellation escaped instead of the transfer result.");
                throw;
            }
        }

        private static void AssertSuccess(AssetTransferBatchResultPayload result, int count)
        {
            Assert.That(result.ok, Is.True, JsonUtility.ToJson(result));
            Assert.That(result.verified, Is.True);
            Assert.That(result.status, Is.EqualTo("completed"));
            Assert.That(result.refreshAttempted && result.refreshed, Is.True);
            Assert.That(result.results.Count, Is.EqualTo(count));
            Assert.That(result.succeeded, Is.EqualTo(count));
            Assert.That(result.failed, Is.Zero);
            Assert.That(result.skipped, Is.Zero);
            Assert.That(result.results.All(item => item.ok && item.verified && item.changed && item.status == "completed"), Is.True);
        }

        private string Text(string relative)
        {
            string path = PathAt(relative);
            File.WriteAllText(Absolute(path), "UPilot transfer fixture " + relative + "\n");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            Assert.That(GuidAt(path), Is.Not.Empty);
            return path;
        }

        private string Folder(string relative)
        {
            string path = PathAt(relative);
            string parent = path.Substring(0, path.LastIndexOf('/'));
            Assert.That(AssetDatabase.CreateFolder(parent, Path.GetFileName(path)), Is.Not.Empty);
            return path;
        }

        private static void CreateReferences(string folder, out string texturePath, out string materialPath, out string prefabPath)
        {
            texturePath = folder + "/texture.asset";
            materialPath = folder + "/material.mat";
            prefabPath = folder + "/prefab.prefab";
            var shader = Shader.Find("Unlit/Texture");
            Assert.That(shader, Is.Not.Null, "This fixture requires Unity's built-in Unlit/Texture shader.");
            var texture = new Texture2D(2, 2);
            AssetDatabase.CreateAsset(texture, texturePath);
            var material = new Material(shader) { mainTexture = texture };
            AssetDatabase.CreateAsset(material, materialPath);
            var gameObject = new GameObject("ReferenceFixture");
            try
            {
                gameObject.AddComponent<MeshRenderer>().sharedMaterial = material;
                Assert.That(PrefabUtility.SaveAsPrefabAsset(gameObject, prefabPath), Is.Not.Null);
            }
            finally { Object.DestroyImmediate(gameObject); }
            Assert.That(EditorUtility.IsDirty(texture), Is.False, "Texture fixture must be saved before transfer.");
            Assert.That(EditorUtility.IsDirty(material), Is.False, "Material fixture must be saved before transfer.");
        }

        private static void ExpectFailure(string pattern) => LogAssert.Expect(LogType.Exception, new Regex(pattern));
        private string PathAt(string relative) => _root + "/" + relative;
        private static string Absolute(string path) => Path.GetFullPath(Path.Combine(Application.dataPath, "..", path));
        private static string GuidAt(string path) => AssetDatabase.AssetPathToGUID(path);
        private static AssetPathPairPayload Pair(string source, string destination) => new AssetPathPairPayload
            { sourcePath = source, destinationPath = destination };
    }

    /// <summary>Real JSON wire-shape regressions; no asset fixtures, imports, or transfer execution.</summary>
    public sealed class UPilotAssetTransferWireTests
    {











    }
}
