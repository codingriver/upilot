using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    public static class AssetOperationAssets
    {
        public static Object Resolve(AssetObjectReference reference)
        {
            if (reference == null || string.IsNullOrEmpty(reference.guid) || reference.guid.Length != 32 || !reference.guid.All(Uri.IsHexDigit) ||
                !long.TryParse(reference.localFileId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long id) || id == 0)
                throw new ArgumentException("asset_identity_invalid: GUID + 64-bit localFileId string required.");
            string path = AssetDatabase.GUIDToAssetPath(reference.guid);
            var matches = AssetDatabase.LoadAllAssetsAtPath(path).Where(value => value != null &&
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string guid, out long fileId) &&
                string.Equals(guid, reference.guid, StringComparison.OrdinalIgnoreCase) && fileId == id).ToArray();
            if (matches.Length != 1) throw new InvalidOperationException("asset_identity_unresolved: " + reference.guid + ":" + reference.localFileId);
            return matches[0];
        }
        public static AssetObjectReference Reference(Object value)
        {
            if (value == null) return null;
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string guid, out long id) || id == 0) throw new InvalidOperationException("asset_identity_unresolved: " + value.name);
            return new AssetObjectReference { guid = guid, localFileId = id.ToString(CultureInfo.InvariantCulture) };
        }
        public static string ReferenceKey(Object value)
        {
            var reference = Reference(value);
            return reference == null ? "null" : reference.guid + ":" + reference.localFileId;
        }
        public static string PrefabObjectId(Object value, string path) => SpriteReplaceIdentity.Key(value, path);
        public static Object PersistentPrefabObject(Object value, string path) => SpriteReplaceIdentity.Persistent(value, path);
        public static void ClearPrefabIdentity() => SpriteReplaceIdentity.ClearLoadedIdentity();
        public static Object FindPrefabObject(GameObject root, string path, string objectId)
        {
            Object match = null;
            foreach (var transform in root.GetComponentsInChildren<Transform>(true))
            {
                foreach (var value in new Object[] { transform.gameObject }.Concat(transform.GetComponents<Component>().Where(component => component != null)))
                    if (PrefabObjectId(value, path) == objectId)
                    { if (match != null) throw new InvalidOperationException("identity_ambiguous: " + objectId); match = value; }
            }
            return match ?? throw new InvalidOperationException("object_not_found: " + objectId);
        }
        public static Object ResolveSavedSceneObject(string objectId)
        {
            if (!GlobalObjectId.TryParse(objectId, out var id)) throw new ArgumentException("scene_identity_invalid: " + objectId);
            var value = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id);
            var go = value as GameObject ?? (value as Component)?.gameObject;
            if (go == null || EditorUtility.IsPersistent(go) || !go.scene.IsValid() || !go.scene.isLoaded || string.IsNullOrEmpty(go.scene.path) || PrefabStageUtility.GetPrefabStage(go) != null)
                throw new InvalidOperationException("saved_scene_object_required: " + objectId);
            if (GlobalObjectId.GetGlobalObjectIdSlow(value).ToString() != objectId) throw new InvalidOperationException("scene_identity_changed: " + objectId);
            return value;
        }
        public static string[] Expand(string[] paths, bool recursive, Func<string, bool> include)
        {
            if (paths == null || paths.Length == 0 || paths.Length > 20000) throw new ArgumentException("paths must contain explicit Assets targets.");
            var result = new HashSet<string>(StringComparer.Ordinal);
            foreach (string path in paths)
            {
                RequireAssetPath(path);
                if (AssetDatabase.IsValidFolder(path))
                {
                    foreach (string guid in AssetDatabase.FindAssets("", new[] { path }))
                    {
                        string candidate = AssetDatabase.GUIDToAssetPath(guid);
                        if (!AssetDatabase.IsValidFolder(candidate) && (recursive || Path.GetDirectoryName(candidate)?.Replace('\\', '/') == path) && include(candidate)) result.Add(candidate);
                    }
                }
                else
                {
                    if (AssetDatabase.LoadMainAssetAtPath(path) == null || !include(path)) throw new ArgumentException("unsupported_target: " + path);
                    result.Add(path);
                }
            }
            if (result.Count > 20000) throw new InvalidOperationException("scope_incomplete: 超过 20000 个资产。");
            return result.OrderBy(value => value, StringComparer.Ordinal).ToArray();
        }
        public static void RequireAssetPath(string path)
        {
            if (string.IsNullOrEmpty(path) || !(path == "Assets" || path.StartsWith("Assets/", StringComparison.Ordinal)) || path.Contains('\\') || path.Contains(':') ||
                path.Split('/').Any(part => part.Length == 0 || part == "." || part == "..")) throw new ArgumentException("scope_invalid: " + path);
        }
        public static void RequireClean(string path)
        {
            RequireAssetPath(path);
            if (path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) { SpriteReplaceIdentity.RequireClean(path); return; }
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                if (asset != null && EditorUtility.IsDirty(asset)) throw new InvalidOperationException("dirty_document: " + path);
            string failure = SpriteReplaceService.DocumentAdmissionFailure?.Invoke(path);
            if (!string.IsNullOrEmpty(failure)) throw new InvalidOperationException(failure);
        }
        public static void RequireWritable(string path)
        {
            RequireAssetPath(path);
            if (!AssetDatabase.IsOpenForEdit(path, StatusQueryOptions.UseCachedIfPossible)) throw new InvalidOperationException("asset_read_only: " + path);
        }
        public static Task<Dictionary<string, string>> HashAsync(IEnumerable<string> assetPaths, bool includeMeta = true, IEnumerable<string> writablePaths = null)
        {
            string project = Path.GetDirectoryName(Application.dataPath);
            string[] paths = (includeMeta ? assetPaths.SelectMany(path => new[] { path, path + ".meta" }) : assetPaths).Distinct(StringComparer.Ordinal).ToArray();
            var writable = new HashSet<string>(writablePaths ?? Array.Empty<string>(), StringComparer.Ordinal);
            var physical = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string path in paths)
            {
                string full = Path.GetFullPath(Path.Combine(project, path));
                if (path.StartsWith("Packages/", StringComparison.Ordinal))
                {
                    var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(path);
                    if (package != null) full = Path.Combine(package.resolvedPath, path.Substring(("Packages/" + package.name + "/").Length));
                }
                physical.Add(path, full);
            }
            return Task.Run(() =>
            {
                var result = new Dictionary<string, string>(StringComparer.Ordinal);
                using (var hash = SHA256.Create())
                    foreach (var pair in physical)
                    {
                        if (!File.Exists(pair.Value)) throw new IOException("baseline_unreadable: " + pair.Key);
                        if (writable.Contains(pair.Key) && (File.GetAttributes(pair.Value) & FileAttributes.ReadOnly) != 0) throw new IOException("asset_read_only: " + pair.Key);
                        using (var stream = new FileStream(pair.Value, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            result.Add(pair.Key, BitConverter.ToString(hash.ComputeHash(stream)));
                    }
                return result;
            });
        }
        public static void RequireSame(IReadOnlyDictionary<string, string> baseline, IReadOnlyDictionary<string, string> observed)
        {
            foreach (var pair in baseline) if (!observed.TryGetValue(pair.Key, out string value) || value != pair.Value) throw new InvalidOperationException("baseline_changed: " + pair.Key);
        }
    }
}
