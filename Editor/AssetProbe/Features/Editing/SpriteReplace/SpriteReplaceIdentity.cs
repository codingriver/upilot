using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    internal static class SpriteReplaceIdentity
    {
        internal const string Field = "m_Sprite";
        private static string identityPath;
        private static int persistentRootId;
        private static Dictionary<string, Object> persistentObjects;

        internal static void ClearLoadedIdentity()
        {
            identityPath = null;
            persistentRootId = 0;
            persistentObjects = null;
        }

        private static string FileIdentity(Object value)
        {
            GlobalObjectId id = GlobalObjectId.GetGlobalObjectIdSlow(value);
            // Unity's loaded prefab-instance ID is (source object ID, prefab instance ID).
            // The corresponding serialized object file ID is their XOR. Persistent prefab objects
            // already expose that file ID with targetPrefabId=0. Both factors are retained in this
            // canonicalization, so two instances of one nested source do not collapse.
            return id.targetObjectId == 0 ? null : (id.targetObjectId ^ id.targetPrefabId).ToString(CultureInfo.InvariantCulture);
        }

        internal static Sprite Resolve(SpriteAssetReference reference)
        {
            if (reference == null || string.IsNullOrEmpty(reference.guid) || reference.guid.Length != 32 ||
                !reference.guid.All(Uri.IsHexDigit) || !long.TryParse(reference.localFileId, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out long id) || id == 0)
                throw new ArgumentException("Sprite 必须提供有效 GUID 和非零 64 位 localFileId 字符串。");
            string path = AssetDatabase.GUIDToAssetPath(reference.guid);
            var matches = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().Where(sprite =>
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long fileId) &&
                string.Equals(guid, reference.guid, StringComparison.OrdinalIgnoreCase) && fileId == id).ToArray();
            if (matches.Length != 1) throw new InvalidOperationException("sprite_identity_unresolved: " + reference.guid + ":" + reference.localFileId);
            return matches[0];
        }

        internal static bool Matches(Object value, SpriteAssetReference reference) => value is Sprite &&
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string guid, out long id) &&
            guid == reference.guid && id.ToString(CultureInfo.InvariantCulture) == reference.localFileId;

        internal static Object Persistent(Object value, string path)
        {
            if (value == null) return null;
            if (EditorUtility.IsPersistent(value) && AssetDatabase.GetAssetPath(value) == path) return value;
            Object mapped = PrefabUtility.GetCorrespondingObjectFromSourceAtPath(value, path);
            if (mapped != null && EditorUtility.IsPersistent(mapped) && AssetDatabase.GetAssetPath(mapped) == path) return mapped;
            // LoadPrefabContents is an isolated preview scene, not a connected prefab instance.
            // Its GlobalObjectId identifierType/scene GUID differ, but the serialized file ID and
            // nested prefab instance ID identify the original asset object without names or indices.
            string localIdentity = FileIdentity(value);
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (identityPath != path || persistentObjects == null || persistentRootId != asset.GetInstanceID())
            {
                persistentObjects = new Dictionary<string, Object>(StringComparer.Ordinal);
                identityPath = path;
                persistentRootId = asset.GetInstanceID();
                foreach (var transform in asset.GetComponentsInChildren<Transform>(true))
                {
                    AddPersistent(transform.gameObject);
                    foreach (var component in transform.GetComponents<Component>()) if (component != null) AddPersistent(component);
                }
            }
            if (localIdentity != null && persistentObjects.TryGetValue(localIdentity, out mapped) && mapped.GetType() == value.GetType()) return mapped;
            throw new InvalidOperationException("identity_ambiguous: 无法按文件身份映射 Prefab 对象 " + path + " / " + value.name +
                " loaded=" + GlobalObjectId.GetGlobalObjectIdSlow(value) + " persistentCandidates=" + string.Join(",", persistentObjects.Keys.Take(8)));
        }

        private static void AddPersistent(Object value)
        {
            string id = FileIdentity(value);
            if (id == null || persistentObjects.ContainsKey(id)) throw new InvalidOperationException("identity_ambiguous: Prefab 文件身份不唯一 " + identityPath);
            persistentObjects.Add(id, value);
        }

        internal static string Key(Object value, string path)
        {
            var persistent = Persistent(value, path);
            GlobalObjectId id = GlobalObjectId.GetGlobalObjectIdSlow(persistent);
            if (id.targetObjectId == 0) throw new InvalidOperationException("identity_ambiguous: " + path);
            return id.ToString();
        }

        internal static string ItemId(string path, string key) => path + "|" + key + "|" + Field;

        internal static Component Owner(Component component, string path, out bool isOverride)
        {
            var current = Persistent(component, path) as Component;
            var seen = new HashSet<int>();
            while (current != null && seen.Add(current.GetInstanceID()))
            {
                var property = new SerializedObject(current).FindProperty(Field);
                if (property == null) throw new InvalidOperationException("unsupported_field: " + path);
                isOverride = property.prefabOverride;
                if (isOverride) return current;
                var source = PrefabUtility.GetCorrespondingObjectFromSource(current);
                if (source == null || source == current) return current;
                current = source;
            }
            throw new InvalidOperationException("identity_ambiguous: Prefab 来源存在循环 " + path);
        }

        internal static void RequireClean(string path)
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.assetPath == path) throw new InvalidOperationException("dirty_document: Prefab Stage 已打开 " + path);
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (asset == null || PrefabUtility.GetPrefabAssetType(asset) == PrefabAssetType.Model)
                throw new InvalidOperationException("unsupported_prefab: " + path);
            foreach (var transform in asset.GetComponentsInChildren<Transform>(true))
            {
                if (EditorUtility.IsDirty(transform.gameObject)) throw new InvalidOperationException("dirty_document: " + path);
                foreach (var component in transform.GetComponents<Component>())
                    if (component != null && EditorUtility.IsDirty(component)) throw new InvalidOperationException("dirty_document: " + path);
            }
            string failure = SpriteReplaceService.DocumentAdmissionFailure?.Invoke(path);
            if (!string.IsNullOrEmpty(failure)) throw new InvalidOperationException(failure);
        }

        internal static string DisplayPath(Transform transform)
        {
            var parts = new List<string>();
            for (var current = transform; current != null; current = current.parent) parts.Add(current.name);
            parts.Reverse();
            return string.Join("/", parts);
        }

        // Stable object references replace transient instance IDs in content hashes.
        // Unity's linkage bookkeeping is checked separately by component identity and override ownership.
        internal static string Fingerprint(Object value, string path, bool omitSprite)
        {
            var text = new StringBuilder();
            var iterator = new SerializedObject(value).GetIterator();
            bool enterChildren = true;
            while (iterator.Next(enterChildren))
            {
                // Containers own traversable children; typed leaves (especially PPtr references)
                // are encoded once. PPtr.m_FileID is an Editor instance ID, not asset identity.
                enterChildren = iterator.propertyType == SerializedPropertyType.Generic || iterator.propertyType == SerializedPropertyType.ManagedReference;
                string propertyPath = iterator.propertyPath;
                if (propertyPath == "m_CorrespondingSourceObject" || propertyPath == "m_PrefabInstance" ||
                    propertyPath == "m_PrefabAsset" || omitSprite && propertyPath == Field) { enterChildren = false; continue; }
                if (iterator.propertyType == SerializedPropertyType.Generic) continue;
                text.Append(propertyPath).Append('=').Append(iterator.propertyType).Append(':');
                if (iterator.propertyType == SerializedPropertyType.ObjectReference)
                {
                    var reference = iterator.objectReferenceValue;
                    if (reference != null)
                    {
                        if (EditorUtility.IsPersistent(reference)) text.Append(GlobalObjectId.GetGlobalObjectIdSlow(reference));
                        else if (reference is Component || reference is GameObject) text.Append(Key(reference, path));
                        else throw new InvalidOperationException("identity_ambiguous: 非持久引用 " + path + "/" + propertyPath);
                    }
                    else text.Append(iterator.objectReferenceInstanceIDValue == 0 ? "null" : "missing");
                }
                else text.Append(AssetSerializedValues.ReadLeaf(iterator));
                text.Append('\n');
            }
            return text.ToString();
        }

        internal static Dictionary<string, string> Snapshot(GameObject root, string path, HashSet<string> edited)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var transform in root.GetComponentsInChildren<Transform>(true))
            {
                string gameObjectKey = Key(transform.gameObject, path);
                result.Add(gameObjectKey, Fingerprint(transform.gameObject, path, false));
                foreach (var component in transform.GetComponents<Component>())
                {
                    if (component == null) throw new InvalidOperationException("missing_script: " + path);
                    string key = Key(component, path);
                    result.Add(key, component.GetType().AssemblyQualifiedName + "\n" + Fingerprint(component, path, edited.Contains(key)));
                }
            }
            return result;
        }
    }
}
