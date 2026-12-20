using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// 资产审计页面的本机偏好存储。所有 Key 按项目和页面隔离，恢复目标时必须重新校验。
    /// </summary>
    internal static class AuditEditorPrefs
    {
        private const string Prefix = "AssetProbe.Page.v1.";
        private static readonly string ProjectId = CreateProjectId();

        public static string Scope(AuditMode mode)
        {
            return mode.ToString();
        }

        public static bool GetBool(string scope, string field, bool defaultValue)
        {
            return EditorPrefs.GetBool(GetKey(scope, field), defaultValue);
        }

        public static void SetBool(string scope, string field, bool value)
        {
            EditorPrefs.SetBool(GetKey(scope, field), value);
        }

        public static int GetInt(string scope, string field, int defaultValue, int minValue, int maxValue)
        {
            string key = GetKey(scope, field);
            if (!EditorPrefs.HasKey(key)) return Mathf.Clamp(defaultValue, minValue, maxValue);
            int value = EditorPrefs.GetInt(key, defaultValue);
            if (value >= minValue && value <= maxValue) return value;
            EditorPrefs.DeleteKey(key);
            return Mathf.Clamp(defaultValue, minValue, maxValue);
        }

        public static void SetInt(string scope, string field, int value, int minValue, int maxValue)
        {
            EditorPrefs.SetInt(GetKey(scope, field), Mathf.Clamp(value, minValue, maxValue));
        }

        public static T GetEnum<T>(string scope, string field, T defaultValue) where T : struct
        {
            string key = GetKey(scope, field);
            if (!EditorPrefs.HasKey(key)) return defaultValue;
            int value = EditorPrefs.GetInt(key, Convert.ToInt32(defaultValue));
            if (Enum.IsDefined(typeof(T), value)) return (T)Enum.ToObject(typeof(T), value);
            EditorPrefs.DeleteKey(key);
            return defaultValue;
        }

        public static void SetEnum<T>(string scope, string field, T value) where T : struct
        {
            EditorPrefs.SetInt(GetKey(scope, field), Convert.ToInt32(value));
        }

        public static string GetString(string scope, string field, string defaultValue = "")
        {
            return EditorPrefs.GetString(GetKey(scope, field), defaultValue ?? string.Empty);
        }

        public static void SetString(string scope, string field, string value)
        {
            EditorPrefs.SetString(GetKey(scope, field), value ?? string.Empty);
        }

        public static string GetFolder(string scope, string field, string defaultFolder)
        {
            string path = ResolvePath(scope, field, true);
            if (IsValidFolder(path)) return path;

            DeleteObjectKeys(scope, field);
            string normalizedDefault = NormalizePath(defaultFolder);
            return IsValidFolder(normalizedDefault) ? normalizedDefault : "Assets";
        }

        public static void SetFolder(string scope, string field, string folder)
        {
            string path = NormalizePath(folder);
            if (!IsValidFolder(path))
            {
                DeleteObjectKeys(scope, field);
                return;
            }

            SavePath(scope, field, path);
        }

        public static bool TryNormalizeFolder(string folder, out string normalizedFolder)
        {
            normalizedFolder = NormalizePath(folder);
            return IsValidFolder(normalizedFolder);
        }

        public static UnityEngine.Object GetProjectAsset(string scope, string field, Type requiredType,
            Func<UnityEngine.Object, string, bool> validator = null)
        {
            UnityEngine.Object target = ResolveObject(scope, field, requiredType);
            string path = target != null ? NormalizePath(AssetDatabase.GetAssetPath(target)) : string.Empty;
            bool valid = target != null && IsAllowedAssetPath(path) &&
                         (validator == null || validator(target, path));
            if (valid) return target;

            DeleteObjectKeys(scope, field);
            return null;
        }

        public static T GetProjectAsset<T>(string scope, string field,
            Func<T, string, bool> validator = null) where T : UnityEngine.Object
        {
            return GetProjectAsset(scope, field, typeof(T), (target, path) =>
            {
                T typedTarget = target as T;
                return typedTarget != null && (validator == null || validator(typedTarget, path));
            }) as T;
        }

        public static UnityEngine.Object GetPrefabOrFolder(string scope, string field)
        {
            return GetProjectAsset(scope, field, typeof(UnityEngine.Object), (target, path) =>
                IsValidFolder(path) || IsPrefabPath(path));
        }

        public static bool IsValidPrefabOrFolder(UnityEngine.Object target)
        {
            if (target == null) return true;
            string path = NormalizePath(AssetDatabase.GetAssetPath(target));
            return IsValidFolder(path) || IsPrefabPath(path);
        }

        public static bool IsValidPrefab(UnityEngine.Object target)
        {
            if (target == null) return false;
            string path = NormalizePath(AssetDatabase.GetAssetPath(target));
            return IsPrefabPath(path);
        }

        public static void SetPrefabOrFolder(string scope, string field, UnityEngine.Object target)
        {
            if (!IsValidPrefabOrFolder(target))
            {
                DeleteObjectKeys(scope, field);
                return;
            }

            SetProjectAsset(scope, field, target);
        }

        public static GameObject GetPrefab(string scope, string field)
        {
            return GetProjectAsset<GameObject>(scope, field, (_, path) => IsPrefabPath(path));
        }

        public static MonoScript GetMonoScript(string scope, string field)
        {
            return GetProjectAsset<MonoScript>(scope, field);
        }

        public static void SetProjectAsset(string scope, string field, UnityEngine.Object target)
        {
            if (target == null)
            {
                DeleteObjectKeys(scope, field);
                return;
            }

            string path = NormalizePath(AssetDatabase.GetAssetPath(target));
            if (!IsAllowedAssetPath(path))
            {
                DeleteObjectKeys(scope, field);
                return;
            }

            string globalId = GlobalObjectId.GetGlobalObjectIdSlow(target).ToString();
            EditorPrefs.SetString(GetKey(scope, field + ".GlobalId"), globalId);
            EditorPrefs.SetString(GetKey(scope, field + ".Name"), target.name ?? string.Empty);
            SavePath(scope, field, path);
        }

        public static Transform GetSceneTransform(string scope, string field)
        {
            string key = GetKey(scope, field + ".GlobalId");
            string value = EditorPrefs.GetString(key, string.Empty);
            if (!string.IsNullOrEmpty(value) && GlobalObjectId.TryParse(value, out GlobalObjectId globalId))
            {
                UnityEngine.Object target = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(globalId);
                Transform transform = target as Transform;
                if (transform == null && target is GameObject gameObject) transform = gameObject.transform;
                if (transform != null && !EditorUtility.IsPersistent(transform) && transform.gameObject.scene.IsValid())
                {
                    return transform;
                }
            }

            EditorPrefs.DeleteKey(key);
            return null;
        }

        public static void SetSceneTransform(string scope, string field, Transform transform)
        {
            string key = GetKey(scope, field + ".GlobalId");
            if (transform == null || EditorUtility.IsPersistent(transform) || !transform.gameObject.scene.IsValid())
            {
                EditorPrefs.DeleteKey(key);
                return;
            }

            EditorPrefs.SetString(key, GlobalObjectId.GetGlobalObjectIdSlow(transform).ToString());
        }

        public static UnityEngine.Object GetSceneObject(string scope, string field)
        {
            string key = GetKey(scope, field + ".GlobalId");
            string value = EditorPrefs.GetString(key, string.Empty);
            if (!string.IsNullOrEmpty(value) && GlobalObjectId.TryParse(value, out GlobalObjectId globalId))
            {
                UnityEngine.Object target = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(globalId);
                if (target is Component component && component.gameObject.scene.IsValid()) return target;
                if (target is GameObject gameObject && gameObject.scene.IsValid()) return target;
            }

            EditorPrefs.DeleteKey(key);
            return null;
        }

        public static void SetSceneObject(string scope, string field, UnityEngine.Object target)
        {
            string key = GetKey(scope, field + ".GlobalId");
            bool valid = target is Component component && component.gameObject.scene.IsValid() ||
                         target is GameObject gameObject && gameObject.scene.IsValid();
            if (!valid || EditorUtility.IsPersistent(target))
            {
                EditorPrefs.DeleteKey(key);
                return;
            }

            EditorPrefs.SetString(key, GlobalObjectId.GetGlobalObjectIdSlow(target).ToString());
        }

        private static UnityEngine.Object ResolveObject(string scope, string field, Type requiredType)
        {
            string globalIdValue = EditorPrefs.GetString(GetKey(scope, field + ".GlobalId"), string.Empty);
            if (!string.IsNullOrEmpty(globalIdValue) &&
                GlobalObjectId.TryParse(globalIdValue, out GlobalObjectId globalId))
            {
                UnityEngine.Object globalTarget = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(globalId);
                if (globalTarget != null && requiredType.IsInstanceOfType(globalTarget)) return globalTarget;
            }

            string path = ResolvePath(scope, field, false);
            if (!IsAllowedAssetPath(path)) return null;
            string objectName = EditorPrefs.GetString(GetKey(scope, field + ".Name"), string.Empty);
            UnityEngine.Object[] assets = AssetDatabase.LoadAllAssetsAtPath(path);
            UnityEngine.Object named = assets.FirstOrDefault(asset => asset != null &&
                requiredType.IsInstanceOfType(asset) && string.Equals(asset.name, objectName, StringComparison.Ordinal));
            if (named != null) return named;
            return AssetDatabase.LoadAssetAtPath(path, requiredType);
        }

        private static string ResolvePath(string scope, string field, bool folder)
        {
            string guid = EditorPrefs.GetString(GetKey(scope, field + ".Guid"), string.Empty);
            string path = string.IsNullOrEmpty(guid) ? string.Empty : NormalizePath(AssetDatabase.GUIDToAssetPath(guid));
            if (folder ? IsValidFolder(path) : IsAllowedAssetPath(path)) return path;
            return NormalizePath(EditorPrefs.GetString(GetKey(scope, field + ".Path"), string.Empty));
        }

        private static void SavePath(string scope, string field, string path)
        {
            EditorPrefs.SetString(GetKey(scope, field + ".Guid"), AssetDatabase.AssetPathToGUID(path));
            EditorPrefs.SetString(GetKey(scope, field + ".Path"), path);
        }

        private static void DeleteObjectKeys(string scope, string field)
        {
            EditorPrefs.DeleteKey(GetKey(scope, field + ".GlobalId"));
            EditorPrefs.DeleteKey(GetKey(scope, field + ".Guid"));
            EditorPrefs.DeleteKey(GetKey(scope, field + ".Path"));
            EditorPrefs.DeleteKey(GetKey(scope, field + ".Name"));
        }

        private static bool IsValidFolder(string path)
        {
            return IsAssetsPath(path) && AssetDatabase.IsValidFolder(path);
        }

        private static bool IsPrefabPath(string path)
        {
            return IsAllowedAssetPath(path) && path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) &&
                   AssetDatabase.LoadAssetAtPath<GameObject>(path) != null;
        }

        private static bool IsAllowedAssetPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (!IsAssetsPath(path) && !path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)) return false;
            return AssetDatabase.IsValidFolder(path) || AssetDatabase.LoadMainAssetAtPath(path) != null;
        }

        private static bool IsAssetsPath(string path)
        {
            return string.Equals(path, "Assets", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizePath(string path)
        {
            return string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim().Replace('\\', '/').TrimEnd('/');
        }

        private static string GetKey(string scope, string field)
        {
            return Prefix + ProjectId + "." + Sanitize(scope) + "." + Sanitize(field);
        }

        private static string CreateProjectId()
        {
            string projectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
            string normalized = projectRoot.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
            return Hash128.Compute(normalized).ToString();
        }

        private static string Sanitize(string value)
        {
            return string.IsNullOrEmpty(value) ? "Default" : value.Replace(' ', '_').Replace('/', '_').Replace('\\', '_');
        }
    }
}
