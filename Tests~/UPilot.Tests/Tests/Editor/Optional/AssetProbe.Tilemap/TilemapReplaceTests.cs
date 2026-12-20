using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Codingriver.AssetProbe.Editor;
using CodingRiver.UPilot.AssetProbe;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.Tilemaps;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class TilemapReplaceTests
    {
        private static readonly Vector3Int First = new Vector3Int(1, -2, 0);
        private static readonly Vector3Int Second = new Vector3Int(2, -2, 0);
        private static readonly Vector3Int Untouched = new Vector3Int(3, -2, 0);
        private string folder, scenePath, objectId, lastTask;
        private Scene originalScene, fixtureScene, unsavedScene;
        private bool originalDirty, enabled, ownsFixture;
        private string originalPath;
        private int[] originalRoots;
        private Func<string> admission;
        private Func<string, string> documentAdmission;
        private Action<string, Exception> logger;
        private Tile a, b, c;
        private Tilemap tilemap;
        private double deadline;
        private Dictionary<string, byte[]> diskBefore;
        private Task pendingFile;

        [UnitySetUp] public IEnumerator SetUp()
        {
            ownsFixture = false;
            var observed = AuditPluginRuntime.Observe();
            Assert.That(observed.hasActiveWork || observed.holdsUnityResources || observed.cleanupPending, Is.False);
            deadline = EditorApplication.timeSinceStartup + 45;
            enabled = observed.enabled; admission = AuditPluginRuntime.AdmissionFailure;
            logger = SpriteReplaceService.FailureLogger; documentAdmission = SpriteReplaceService.DocumentAdmissionFailure;
            originalScene = SceneManager.GetActiveScene(); originalDirty = originalScene.isDirty; originalPath = originalScene.path;
            originalRoots = originalScene.GetRootGameObjects().Select(root => root.GetInstanceID()).OrderBy(id => id).ToArray();
            ownsFixture = true;
            AuditPluginRuntime.AdmissionFailure = null;
            SpriteReplaceService.FailureLogger = null; SpriteReplaceService.DocumentAdmissionFailure = null;
            AuditPluginRuntime.SetEnabled(true);
            folder = "Assets/__TilemapReplaceTests_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder));
            a = TileAsset("a"); b = TileAsset("b"); c = TileAsset("c");
            scenePath = folder + "/fixture.unity";
            Assert.That(AssetDatabase.CopyAsset("Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/AssetProbeEmpty.unity", scenePath), Is.True);
            fixtureScene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
            SceneManager.SetActiveScene(fixtureScene);
            tilemap = CreateTilemap();
            tilemap.SetTile(First, a); tilemap.SetTile(Second, b); tilemap.SetTile(Untouched, a);
            tilemap.SetTileFlags(First, TileFlags.None);
            tilemap.SetColor(First, new Color(.2f, .4f, .6f, .8f));
            tilemap.SetTransformMatrix(First, Matrix4x4.TRS(new Vector3(.1f, .2f, 0), Quaternion.Euler(0, 0, 15), new Vector3(.8f, 1.2f, 1)));
            tilemap.SetTileFlags(First, TileFlags.LockTransform);
            Assert.That(EditorSceneManager.SaveScene(fixtureScene, scenePath), Is.True);
            objectId = GlobalObjectId.GetGlobalObjectIdSlow(tilemap).ToString();
            Assert.That(AssetOperationAssets.ResolveSavedSceneObject(objectId), Is.SameAs(tilemap));
            // Touch the optional adapter type, without registering a second instance.
            Assert.That(new TilemapReplaceAdapter().Describe().id, Is.EqualTo("tilemap_replace"));
            yield return StableEditor();
            var read = ReadFixtureFiles(); yield return Await(read); diskBefore = read.GetAwaiter().GetResult();
        }

        [UnityTearDown] public IEnumerator TearDown()
        {
            if (!ownsFixture) yield break;
            if (!string.IsNullOrEmpty(lastTask)) AssetOperationService.Interrupt(lastTask, "test_cleanup");
            while ((AssetOperationService.Observe().hasActiveWork || pendingFile != null && !pendingFile.IsCompleted) && EditorApplication.timeSinceStartup < deadline) yield return null;
            bool released = !AssetOperationService.Observe().hasActiveWork && (pendingFile == null || pendingFile.IsCompleted);
            if (pendingFile != null && !pendingFile.IsCompleted)
                _ = pendingFile.ContinueWith(task => { var ignored = task.Exception; },
                    System.Threading.CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            try
            {
                if (released)
                {
                    if (tilemap) Undo.ClearUndo(tilemap);
                    if (unsavedScene.IsValid()) EditorSceneManager.ClosePreviewScene(unsavedScene);
                    if (fixtureScene.IsValid() && fixtureScene.isLoaded) EditorSceneManager.CloseScene(fixtureScene, true);
                    if (originalScene.IsValid() && originalScene.isLoaded) SceneManager.SetActiveScene(originalScene);
                    if (!string.IsNullOrEmpty(folder)) Assert.That(AssetDatabase.DeleteAsset(folder), Is.True);
                }
            }
            finally
            {
                AuditPluginRuntime.AdmissionFailure = admission;
                SpriteReplaceService.FailureLogger = logger;
                SpriteReplaceService.DocumentAdmissionFailure = documentAdmission;
                AuditPluginRuntime.SetEnabled(enabled);
                ownsFixture = false;
            }
            Assert.That(released, Is.True, "Original operation still owns resources; fixture scene/assets retained.");
            Assert.That(originalScene.path, Is.EqualTo(originalPath));
            Assert.That(originalScene.isDirty, Is.EqualTo(originalDirty));
            CollectionAssert.AreEqual(originalRoots, originalScene.GetRootGameObjects().Select(root => root.GetInstanceID()).OrderBy(id => id).ToArray());
        }

        [UnityTest] public IEnumerator SelectedCellsUseOriginalMappingsPreserveStateAndSupportUndoWithoutSaving()
        {
            Color color = tilemap.GetColor(First); Matrix4x4 transform = tilemap.GetTransformMatrix(First); TileFlags flags = tilemap.GetTileFlags(First);
            var preview = StartPreview(Parameters()); yield return Wait(); preview = AssetOperationService.Status(lastTask);
            Assert.That(preview.status, Is.EqualTo("completed"), preview.error);
            Assert.That(preview.resultCount, Is.EqualTo(2));
            Assert.That(fixtureScene.isDirty, Is.False, "Preview must not dirty the scene.");
            Assert.That(tilemap.GetTile(First), Is.SameAs(a)); Assert.That(tilemap.GetTile(Second), Is.SameAs(b));
            var previewFiles = ReadFixtureFiles(); yield return Await(previewFiles); RequireSameFiles(diskBefore, previewFiles.GetAwaiter().GetResult());
            StartApply(preview); yield return Wait();
            var result = AssetOperationService.Status(lastTask);
            Assert.That(result.status, Is.EqualTo("completed"), result.error);
            Assert.That(result.savedCount, Is.Zero); Assert.That(result.verifiedCount, Is.EqualTo(2));
            Assert.That(tilemap.GetTile(First), Is.SameAs(b)); Assert.That(tilemap.GetTile(Second), Is.SameAs(c));
            Assert.That(tilemap.GetTile(Untouched), Is.SameAs(a));
            Assert.That(tilemap.GetColor(First), Is.EqualTo(color)); Assert.That(tilemap.GetTransformMatrix(First), Is.EqualTo(transform));
            Assert.That(tilemap.GetTileFlags(First), Is.EqualTo(flags)); Assert.That(fixtureScene.isDirty, Is.True);
            var afterFiles = ReadFixtureFiles(); yield return Await(afterFiles); RequireSameFiles(diskBefore, afterFiles.GetAwaiter().GetResult());
            Assert.That(EditorUtility.IsDirty(a) || EditorUtility.IsDirty(b) || EditorUtility.IsDirty(c), Is.False);
            Undo.PerformUndo(); yield return null;
            Assert.That(tilemap.GetTile(First), Is.SameAs(a)); Assert.That(tilemap.GetTile(Second), Is.SameAs(b));
            Assert.That(tilemap.GetTile(Untouched), Is.SameAs(a));
            Assert.That(tilemap.GetColor(First), Is.EqualTo(color)); Assert.That(tilemap.GetTransformMatrix(First), Is.EqualTo(transform));
        }

        [UnityTest] public IEnumerator ExternalCellEditRejectsApplyBeforeAnyPlannedCellChanges()
        {
            StartPreview(Parameters()); yield return Wait(); var preview = AssetOperationService.Status(lastTask);
            Assert.That(preview.status, Is.EqualTo("completed"), preview.error);
            tilemap.SetTile(First, c);
            LogAssert.Expect(LogType.Exception, new Regex("tilemap_cell_changed"));
            StartApply(preview); yield return Wait();
            var result = AssetOperationService.Status(lastTask);
            Assert.That(result.status, Is.EqualTo("failed")); Assert.That(result.verifiedCount, Is.Zero);
            Assert.That(result.savedCount, Is.Zero); Assert.That(result.fileMayHaveChanged, Is.False);
            Assert.That(tilemap.GetTile(First), Is.SameAs(c)); Assert.That(tilemap.GetTile(Second), Is.SameAs(b));
            var read = ReadFixtureFiles(); yield return Await(read); RequireSameFiles(diskBefore, read.GetAwaiter().GetResult());
        }

        [UnityTest] public IEnumerator ExternalTileAssetEditRejectsApplyWithoutUndoingThatEdit()
        {
            StartPreview(Parameters()); yield return Wait(); var preview = AssetOperationService.Status(lastTask);
            Assert.That(preview.status, Is.EqualTo("completed"), preview.error);
            c.color = Color.magenta; EditorUtility.SetDirty(c); AssetDatabase.SaveAssetIfDirty(c); yield return StableEditor();
            LogAssert.Expect(LogType.Exception, new Regex("baseline_changed"));
            StartApply(preview); yield return Wait();
            var result = AssetOperationService.Status(lastTask);
            Assert.That(result.status, Is.EqualTo("failed")); Assert.That(result.verifiedCount, Is.Zero);
            Assert.That(c.color, Is.EqualTo(Color.magenta));
            Assert.That(tilemap.GetTile(First), Is.SameAs(a)); Assert.That(tilemap.GetTile(Second), Is.SameAs(b));
        }

        [UnityTest] public IEnumerator DuplicateCellsAndTargetsCannotProduceExecutablePlans()
        {
            var duplicateCell = Parameters(); duplicateCell.targets[0].cells = new[] { Cell(First), Cell(First) };
            LogAssert.Expect(LogType.Exception, new Regex("duplicate_tilemap_cell"));
            StartPreview(duplicateCell); yield return Wait(); RequireFailedPreview();
            var duplicateTarget = Parameters(); duplicateTarget.targets = new[] {
                new TilemapReplaceTarget { objectId = objectId, cells = new[] { Cell(First) } },
                new TilemapReplaceTarget { objectId = objectId, cells = new[] { Cell(Second) } } };
            LogAssert.Expect(LogType.Exception, new Regex("duplicate_tilemap_target"));
            StartPreview(duplicateTarget); yield return Wait(); RequireFailedPreview();
            Assert.That(tilemap.GetTile(First), Is.SameAs(a)); Assert.That(fixtureScene.isDirty, Is.False);
        }

        [UnityTest] public IEnumerator UnsavedSceneTargetIsRejected()
        {
            unsavedScene = EditorSceneManager.NewPreviewScene();
            var unsavedMap = CreateTilemap();
            SceneManager.MoveGameObjectToScene(unsavedMap.transform.root.gameObject, unsavedScene); unsavedMap.SetTile(First, a);
            var parameters = Parameters(); parameters.targets[0].objectId = GlobalObjectId.GetGlobalObjectIdSlow(unsavedMap).ToString();
            LogAssert.Expect(LogType.Exception, new Regex("saved_scene_object_required|scene_identity_invalid|tilemap_component_required"));
            StartPreview(parameters); yield return Wait(); RequireFailedPreview();
            Assert.That(unsavedScene.path, Is.Empty); Assert.That(unsavedMap.GetTile(First), Is.SameAs(a));
        }

        private void RequireFailedPreview()
        {
            var status = AssetOperationService.Status(lastTask);
            Assert.That(status.status, Is.EqualTo("failed")); Assert.That(status.token, Is.Null.Or.Empty);
            Assert.That(status.savedCount, Is.Zero); Assert.That(status.verifiedCount, Is.Zero);
        }
        private AssetOperationStatus StartPreview(TilemapReplaceParameters parameters)
        {
            var status = AssetOperationService.Preview(new AssetOperationRequest { requestId = Guid.NewGuid().ToString("N"), operationId = "tilemap_replace", parametersJson = JsonUtility.ToJson(parameters) });
            lastTask = status.operationTaskId; return status;
        }
        private void StartApply(AssetOperationStatus preview) => lastTask = AssetOperationService.Apply(new AssetOperationApplyRequest {
            requestId = Guid.NewGuid().ToString("N"), planId = preview.planId, token = preview.token }).operationTaskId;
        private TilemapReplaceParameters Parameters() => new TilemapReplaceParameters {
            targets = new[] { new TilemapReplaceTarget { objectId = objectId, cells = new[] { Cell(First), Cell(Second) } } },
            mappings = new[] { new AssetReferenceMapping { source = AssetOperationAssets.Reference(a), target = AssetOperationAssets.Reference(b) },
                new AssetReferenceMapping { source = AssetOperationAssets.Reference(b), target = AssetOperationAssets.Reference(c) } } };
        private static AssetTilemapCell Cell(Vector3Int cell) => new AssetTilemapCell { x = cell.x, y = cell.y, z = cell.z };
        private Tile TileAsset(string name)
        {
            var value = ScriptableObject.CreateInstance<Tile>(); value.name = name;
            AssetDatabase.CreateAsset(value, folder + "/" + name + ".asset"); AssetDatabase.SaveAssetIfDirty(value); return value;
        }
        private static Tilemap CreateTilemap()
        {
            var grid = new GameObject("Grid", typeof(Grid)); var child = new GameObject("Tilemap", typeof(Tilemap));
            child.transform.SetParent(grid.transform, false); return child.GetComponent<Tilemap>();
        }
        private Task<Dictionary<string, byte[]>> ReadFixtureFiles()
        {
            string[] paths = new[] { scenePath, folder + "/a.asset", folder + "/b.asset", folder + "/c.asset" }
                .SelectMany(path => new[] { Path.GetFullPath(path), Path.GetFullPath(path + ".meta") }).ToArray();
            var read = Task.Run(() => paths.ToDictionary(path => path, File.ReadAllBytes, StringComparer.Ordinal));
            pendingFile = read;
            return read;
        }
        private static void RequireSameFiles(Dictionary<string, byte[]> expected, Dictionary<string, byte[]> actual)
        {
            CollectionAssert.AreEquivalent(expected.Keys, actual.Keys);
            foreach (var pair in expected) CollectionAssert.AreEqual(pair.Value, actual[pair.Key], pair.Key);
        }
        private IEnumerator Await(Task task)
        {
            while (!task.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(task.IsCompleted, Is.True, "Original test deadline exceeded; file observation remains pending.");
            Assert.That(task.IsCanceled, Is.False, "Unexpected fixture file-read cancellation.");
            if (task.IsFaulted) throw task.Exception;
        }
        private IEnumerator Wait()
        {
            while (!AssetOperationService.Status(lastTask).terminal && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(AssetOperationService.Status(lastTask).terminal, Is.True, "Original test deadline exceeded.");
        }
        private IEnumerator StableEditor()
        {
            do { yield return null; } while ((EditorApplication.isUpdating || EditorApplication.isCompiling) && EditorApplication.timeSinceStartup < deadline);
            Assert.That(EditorApplication.isUpdating || EditorApplication.isCompiling, Is.False);
        }
    }
}
