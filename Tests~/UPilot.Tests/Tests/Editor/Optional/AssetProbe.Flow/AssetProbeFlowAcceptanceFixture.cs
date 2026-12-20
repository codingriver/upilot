using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Codingriver.AssetProbe.Editor;
using CodingRiver.UPilot.AssetProbe;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    /// <summary>Reflection-callable acceptance fixture only. Does not start, poll or cancel Flow; no Eval session ownership.</summary>
    public static class AssetProbeFlowAcceptanceFixture
    {
        private sealed class Owned
        {
            internal string Folder, FolderGuid;
            internal string[] Paths, Guids;
            internal SpriteAssetReference A, B;
            internal byte[] SameBytes, ZeroBytes, TextureAfterBytes;
        }
        [Serializable] public sealed class PlanInput { public string scenario, recipeId, parametersJson, planJson; }
        [Serializable] public sealed class Created { public string id, folder; public SpriteAssetReference source, target; public PlanInput[] plans; public string[] ownedPaths, ownedGuids; }
        [Serializable] private sealed class Inspection { public string id, scenario, path, actualSprite; public bool verified, bytesUnchanged, readWrite; }
        [Serializable] private sealed class NameProbe { public string id, folder, sourceMaterial, copiedMaterial, sourceMaterialName, copiedMaterialName,
            requestedRootName, persistentRootName, loadedRootName, prefabText; }
        private static readonly Dictionary<string, Owned> Owners = new Dictionary<string, Owned>(StringComparer.Ordinal);
        private static string Folder(string id)
        {
            if (id == null || id.Length != 32 || id.Any(c => !Uri.IsHexDigit(c))) throw new ArgumentException("Provide one unique 32-hex fixture ID; retain it for original inspection/cleanup.");
            return "Assets/__AssetProbeFlowAcceptance_" + id;
        }
        /// <summary>One-shot Unity behavior probe, retained under the same fixed-ID cleanup inventory. No product operation or Flow replay.</summary>
        public static string ProbeUnityNames(string id)
        {
            Create(id);
            var own = Owner(id); GameObject root = null, loaded = null; Scene scene = default; Exception failure = null;
            var result = new NameProbe { id = id, folder = own.Folder, requestedRootName = "Requested Different Root" };
            try
            {
                string sourcePath = own.Folder + "/source.mat", copyPath = own.Folder + "/copy.mat", prefabPath = own.Folder + "/named-output.prefab";
                AssetDatabase.CreateAsset(new Material(Shader.Find("Hidden/InternalErrorShader")), sourcePath);
                result.sourceMaterial = File.ReadAllText(sourcePath); result.sourceMaterialName = AssetDatabase.LoadAssetAtPath<Material>(sourcePath).name;
                if (!AssetDatabase.CopyAsset(sourcePath, copyPath)) throw new IOException("One-shot material copy probe failed.");
                result.copiedMaterial = File.ReadAllText(copyPath); result.copiedMaterialName = AssetDatabase.LoadAssetAtPath<Material>(copyPath).name;
                scene = EditorSceneManager.NewPreviewScene(); root = new GameObject(result.requestedRootName); SceneManager.MoveGameObjectToScene(root, scene);
                PrefabUtility.SaveAsPrefabAsset(root, prefabPath, out bool saved); if (!saved) throw new IOException("One-shot Prefab name probe failed.");
                result.persistentRootName = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).name;
                loaded = PrefabUtility.LoadPrefabContents(prefabPath); result.loadedRootName = loaded.name; result.prefabText = File.ReadAllText(prefabPath);
                return AssetExecutionJson.Write(result);
            }
            catch (Exception error) { failure = error; Debug.LogException(error); throw; }
            finally
            {
                var errors = new List<Exception>();
                try { if (loaded != null) PrefabUtility.UnloadPrefabContents(loaded); } catch (Exception error) { errors.Add(error); }
                try { if (root != null) UnityEngine.Object.DestroyImmediate(root); } catch (Exception error) { errors.Add(error); }
                try { if (scene.IsValid() && !EditorSceneManager.ClosePreviewScene(scene)) throw new InvalidOperationException("One-shot probe preview scene release failed."); } catch (Exception error) { errors.Add(error); }
                own.Paths = AssetDatabase.GetAllAssetPaths().Where(p => p.StartsWith(own.Folder + "/", StringComparison.Ordinal)).OrderBy(p => p, StringComparer.Ordinal).ToArray();
                own.Guids = own.Paths.Select(AssetDatabase.AssetPathToGUID).ToArray();
                if (errors.Count != 0) { if (failure != null) errors.Insert(0, failure); var error = new AggregateException("One-shot Unity name probe cleanup failed.", errors); Debug.LogException(error); throw error; }
            }
        }
        public static string Create(string id)
        {
            string folder = Folder(id);
            if (Owners.ContainsKey(id) || AssetDatabase.IsValidFolder(folder) || Directory.Exists(folder)) throw new InvalidOperationException("Fixture ID/path already exists; inspect the original, never recreate it.");
            if (FlowEditorModules.Current.ObserveActivity().busy || AuditPluginRuntime.Observe().hasActiveWork || EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("Fixture creation requires idle stable EditMode.");
            var own = new Owned { Folder = folder }; Owners.Add(id, own);
            Scene original = SceneManager.GetActiveScene(), fixture = default;
            bool originalDirty = original.isDirty;
            Exception creationFailure = null;
            int[] originalRoots = original.GetRootGameObjects().Select(o => o.GetInstanceID()).OrderBy(i => i).ToArray();
            try
            {
                own.FolderGuid = AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder));
                string scenePath = folder + "/fixture.unity";
                if (!AssetDatabase.CopyAsset("Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/AssetProbeEmpty.unity", scenePath)) throw new IOException("Owned fixture scene copy failed.");
                fixture = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive); SceneManager.SetActiveScene(fixture);
                var a = CreateSprite(folder + "/a.png", Color.red); var b = CreateSprite(folder + "/b.png", Color.blue);
                own.A = Reference(a); own.B = Reference(b);
                CreatePrefab(folder + "/normal.prefab", a); CreatePrefab(folder + "/same.prefab", a); CreatePrefab(folder + "/zero.prefab", b);
                own.SameBytes = File.ReadAllBytes(folder + "/same.prefab"); own.ZeroBytes = File.ReadAllBytes(folder + "/zero.prefab");
            }
            catch (Exception error) { creationFailure = error; Debug.LogException(error); throw; }
            finally
            {
                try
                {
                    if (original.IsValid() && original.isLoaded) SceneManager.SetActiveScene(original);
                    if (fixture.IsValid() && fixture.isLoaded && !EditorSceneManager.CloseScene(fixture, true)) throw new InvalidOperationException("Owned fixture scene close failed.");
                    own.Paths = AssetDatabase.GetAllAssetPaths().Where(p => p.StartsWith(folder + "/", StringComparison.Ordinal)).OrderBy(p => p, StringComparer.Ordinal).ToArray();
                    own.Guids = own.Paths.Select(AssetDatabase.AssetPathToGUID).ToArray();
                }
                catch (Exception cleanup)
                {
                    Debug.LogException(cleanup);
                    if (creationFailure != null) throw new AggregateException("Fixture creation and native cleanup failed.", creationFailure, cleanup);
                    throw;
                }
            }
            if (SceneManager.GetActiveScene() != original || original.isDirty != originalDirty ||
                !originalRoots.SequenceEqual(original.GetRootGameObjects().Select(o => o.GetInstanceID()).OrderBy(i => i)))
                throw new InvalidOperationException("Original active scene preservation is unverified; fixture retained.");
            PlanInput SpritePlan(string scenario, string prefab, SpriteAssetReference source, SpriteAssetReference target)
            {
                string input = AssetExecutionJson.Write(new AssetSpriteRecipeParameters { paths = new[] { folder + "/" + prefab }, recursive = false, source = source, target = target });
                return new PlanInput { scenario = scenario, recipeId = "sprite_replace_verify_report", parametersJson = input,
                    planJson = AssetProbeRecipes.BuildPlan("sprite_replace_verify_report", input) };
            }
            string textureInput = AssetExecutionJson.Write(new TextureImporterParameters { paths = new[] { folder + "/a.png" }, recursive = false,
                changes = new TextureImporterChanges { setReadWrite = true, readWrite = true }, platforms = Array.Empty<TexturePlatformChanges>() });
            return AssetExecutionJson.Write(new Created { id = id, folder = folder, source = own.A, target = own.B, ownedPaths = own.Paths, ownedGuids = own.Guids,
                plans = new[] { SpritePlan("normal", "normal.prefab", own.A, own.B), SpritePlan("same_source_no_op", "same.prefab", own.A, own.A),
                    SpritePlan("zero_match_no_op", "zero.prefab", own.A, own.B), new PlanInput { scenario = "texture", recipeId = "texture_import_verify_report",
                        parametersJson = textureInput, planJson = AssetProbeRecipes.BuildPlan("texture_import_verify_report", textureInput) },
                    new PlanInput { scenario = "texture_no_op", recipeId = "texture_import_verify_report", parametersJson = textureInput,
                        planJson = AssetProbeRecipes.BuildPlan("texture_import_verify_report", textureInput) } } });
        }
        public static string Inspect(string id, string scenario)
        {
            var own = Owner(id); var result = new Inspection { id = id, scenario = scenario };
            if (scenario == "texture" || scenario == "texture_no_op")
            {
                result.path = own.Folder + "/a.png";
                result.readWrite = ((TextureImporter)AssetImporter.GetAtPath(result.path)).isReadable;
                result.verified = result.readWrite && Reference(AssetDatabase.LoadAssetAtPath<Sprite>(result.path)).localFileId == own.A.localFileId;
                if (scenario == "texture") own.TextureAfterBytes = File.ReadAllBytes(result.path + ".meta");
                else
                {
                    result.bytesUnchanged = own.TextureAfterBytes != null && own.TextureAfterBytes.SequenceEqual(File.ReadAllBytes(result.path + ".meta"));
                    result.verified &= result.bytesUnchanged;
                }
            }
            else
            {
                string file = scenario == "normal" ? "normal.prefab" : scenario == "same_source_no_op" ? "same.prefab" : scenario == "zero_match_no_op" ? "zero.prefab" : throw new ArgumentException("Unknown acceptance scenario.");
                result.path = own.Folder + "/" + file;
                var reference = Reference(AssetDatabase.LoadAssetAtPath<GameObject>(result.path).GetComponent<SpriteRenderer>().sprite);
                result.actualSprite = reference.guid + ":" + reference.localFileId;
                var expected = scenario == "same_source_no_op" ? own.A : own.B;
                result.bytesUnchanged = scenario == "same_source_no_op" ? own.SameBytes.SequenceEqual(File.ReadAllBytes(result.path)) :
                    scenario == "zero_match_no_op" ? own.ZeroBytes.SequenceEqual(File.ReadAllBytes(result.path)) : false;
                result.verified = reference.guid == expected.guid && reference.localFileId == expected.localFileId && (scenario == "normal" || result.bytesUnchanged);
            }
            return AssetExecutionJson.Write(result);
        }
        public static string Cleanup(string id)
        {
            var own = Owner(id);
            if (FlowEditorModules.Current.ObserveActivity().busy || AuditPluginRuntime.Observe().hasActiveWork || EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("Wait for original operations/resources to terminate before fixture cleanup.");
            if (AssetDatabase.AssetPathToGUID(own.Folder) != own.FolderGuid) throw new InvalidOperationException("Owned folder identity changed; cleanup refused.");
            string[] actual = AssetDatabase.GetAllAssetPaths().Where(p => p.StartsWith(own.Folder + "/", StringComparison.Ordinal)).OrderBy(p => p, StringComparer.Ordinal).ToArray();
            if (!actual.SequenceEqual(own.Paths) || !actual.Select(AssetDatabase.AssetPathToGUID).SequenceEqual(own.Guids)) throw new InvalidOperationException("Owned fixture file set or GUIDs changed; cleanup refused.");
            var physical = Directory.GetFiles(own.Folder, "*", SearchOption.AllDirectories).Select(p => p.Replace('\\', '/')).OrderBy(p => p, StringComparer.Ordinal);
            var expected = own.Paths.SelectMany(p => new[] { p, p + ".meta" }).OrderBy(p => p, StringComparer.Ordinal);
            if (!physical.SequenceEqual(expected)) throw new InvalidOperationException("Unregistered files exist inside fixture; cleanup refused.");
            if (!AssetDatabase.DeleteAsset(own.Folder) || Directory.Exists(own.Folder) || File.Exists(own.Folder + ".meta")) throw new InvalidOperationException("Owned fixture deletion is unverified.");
            Owners.Remove(id); return "{\"verified\":true}";
        }
        private static Owned Owner(string id) { Folder(id); return Owners.TryGetValue(id, out var own) ? own : throw new InvalidOperationException("Original domain-local fixture owner unavailable; do not infer ownership from a path."); }
        private static SpriteAssetReference Reference(Sprite sprite)
        {
            if (sprite == null || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long fileId)) throw new InvalidOperationException("Fixture Sprite identity unavailable.");
            return new SpriteAssetReference { guid = guid, localFileId = fileId.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        }
        private static Sprite CreateSprite(string path, Color color)
        {
            var texture = new Texture2D(2, 2);
            try { texture.SetPixels(new[] { color, color, color, color }); texture.Apply(); File.WriteAllBytes(path, texture.EncodeToPNG()); }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path); importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single; importer.isReadable = false; importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Sprite>(path);
        }
        private static void CreatePrefab(string path, Sprite sprite)
        {
            var go = new GameObject(Path.GetFileNameWithoutExtension(path));
            try { go.AddComponent<SpriteRenderer>().sprite = sprite; PrefabUtility.SaveAsPrefabAsset(go, path, out bool saved); if (!saved) throw new IOException("Fixture Prefab save failed."); }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }
}
