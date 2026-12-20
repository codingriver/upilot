using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Codingriver.AssetProbe.Editor
{
    public readonly struct SerializedReferenceInfo
    {
        public readonly UnityEngine.Object Owner;
        public readonly string PropertyPath;
        public readonly string ExpectedType;
        public readonly UnityEngine.Object Value;

        public SerializedReferenceInfo(UnityEngine.Object owner, string propertyPath, string expectedType,
            UnityEngine.Object value = null)
        {
            Owner = owner;
            PropertyPath = propertyPath;
            ExpectedType = expectedType;
            Value = value;
        }
    }

    public static class AuditScanUtility
    {
        private static readonly HashSet<string> TextSerializedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".prefab", ".unity", ".asset", ".mat", ".anim", ".controller", ".overrideController",
            ".playable", ".spriteatlas", ".renderTexture", ".cubemap", ".mask"
        };

        public static IEnumerable<string> FindAssetPaths(string folder, string filter = "", AuditConfigTemplate frozenTemplate = null)
        {
            folder = NormalizeAssetFolder(folder);
            string[] guids = AssetDatabase.FindAssets(filter ?? string.Empty, new[] { folder });
            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (string.IsNullOrEmpty(path) || AssetDatabase.IsValidFolder(path)) continue;
                if (!AuditConfigStore.ShouldScanAssetPath(path, out _, frozenTemplate)) continue;
                yield return path;
            }
        }

        public static IEnumerable<string> FindPrefabPaths(UnityEngine.Object target, string folder, AuditConfigTemplate frozenTemplate = null)
        {
            string targetPath = target != null ? AssetDatabase.GetAssetPath(target) : string.Empty;
            if (!string.IsNullOrEmpty(targetPath) && targetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                yield return targetPath;
                yield break;
            }

            if (AssetDatabase.IsValidFolder(targetPath))
            {
                folder = targetPath;
            }

            foreach (string path in FindAssetPaths(folder, "t:Prefab", frozenTemplate))
            {
                yield return path;
            }
        }

        public static IEnumerable<GameObject> EnumerateSceneGameObjects(Transform selectedRoot, bool allLoadedScenes, bool includeInactive, AuditConfigTemplate frozenTemplate = null, IReadOnlyList<Scene> frozenScenes = null)
        {
            if (selectedRoot != null)
            {
                Transform[] transforms = selectedRoot.GetComponentsInChildren<Transform>(includeInactive);
                for (int i = 0; i < transforms.Length; i++)
                {
                    GameObject gameObject = transforms[i].gameObject;
                    if (!AuditConfigStore.ShouldScanGameObject(gameObject, out _, frozenTemplate)) continue;
                    yield return gameObject;
                }
                yield break;
            }

            int sceneCount = frozenScenes != null ? frozenScenes.Count : allLoadedScenes ? SceneManager.sceneCount : Mathf.Min(1, SceneManager.sceneCount);
            Scene activeScene = SceneManager.GetActiveScene();
            for (int i = 0; i < sceneCount; i++)
            {
                Scene scene = frozenScenes != null ? frozenScenes[i] : allLoadedScenes ? SceneManager.GetSceneAt(i) : activeScene;
                if (!scene.IsValid() || !scene.isLoaded) continue;
                GameObject[] roots = scene.GetRootGameObjects();
                for (int rootIndex = 0; rootIndex < roots.Length; rootIndex++)
                {
                    Transform[] transforms = roots[rootIndex].GetComponentsInChildren<Transform>(includeInactive);
                    for (int transformIndex = 0; transformIndex < transforms.Length; transformIndex++)
                    {
                        GameObject gameObject = transforms[transformIndex].gameObject;
                        if (!AuditConfigStore.ShouldScanGameObject(gameObject, out _, frozenTemplate)) continue;
                        yield return gameObject;
                    }
                }

                if (frozenScenes == null && !allLoadedScenes) yield break;
            }
        }

        public static IEnumerable<SerializedReferenceInfo> FindObjectReferences(GameObject root, UnityEngine.Object target, bool includeInactive)
        {
            if (root == null || target == null) yield break;
            Component[] components = root.GetComponentsInChildren<Component>(includeInactive);
            for (int i = 0; i < components.Length; i++)
            {
                Component component = components[i];
                if (component == null) continue;
                foreach (SerializedReferenceInfo info in FindObjectReferences(component, target)) yield return info;
            }
        }

        public static IEnumerable<SerializedReferenceInfo> FindObjectReferences(UnityEngine.Object owner, UnityEngine.Object target)
        {
            if (owner == null || target == null) yield break;

            SerializedObject serializedObject;
            try
            {
                serializedObject = new SerializedObject(owner);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("读取序列化组件失败。", exception);
            }

            SerializedProperty iterator = serializedObject.GetIterator();
            bool enterChildren = true;
            while (iterator.NextVisible(enterChildren))
            {
                enterChildren = true;
                if (iterator.propertyType != SerializedPropertyType.ObjectReference) continue;
                if (iterator.objectReferenceValue == target)
                {
                    yield return new SerializedReferenceInfo(owner, iterator.propertyPath, iterator.type,
                        iterator.objectReferenceValue);
                }
            }
        }

        public static IEnumerable<SerializedReferenceInfo> FindObjectReferences(UnityEngine.Object owner)
        {
            if (owner == null) yield break;

            SerializedObject serializedObject;
            try
            {
                serializedObject = new SerializedObject(owner);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("读取序列化组件失败。", exception);
            }

            SerializedProperty iterator = serializedObject.GetIterator();
            bool enterChildren = true;
            while (iterator.NextVisible(enterChildren))
            {
                enterChildren = true;
                if (iterator.propertyType != SerializedPropertyType.ObjectReference || iterator.propertyPath == "m_Script") continue;

                UnityEngine.Object value;
                try
                {
                    value = iterator.objectReferenceValue;
                }
                catch (Exception exception)
                {
                    throw new InvalidOperationException("读取序列化引用失败。", exception);
                }

                if (value == null) continue;
                yield return new SerializedReferenceInfo(owner, iterator.propertyPath, iterator.type, value);
            }
        }

        public static IEnumerable<SerializedReferenceInfo> FindMissingReferences(UnityEngine.Object owner)
        {
            if (owner == null) yield break;

            SerializedObject serializedObject;
            try
            {
                serializedObject = new SerializedObject(owner);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("读取序列化组件失败。", exception);
            }

            SerializedProperty iterator = serializedObject.GetIterator();
            bool enterChildren = true;
            while (iterator.NextVisible(enterChildren))
            {
                enterChildren = true;
                if (iterator.propertyType != SerializedPropertyType.ObjectReference) continue;
                if (iterator.objectReferenceValue == null && iterator.objectReferenceInstanceIDValue != 0)
                {
                    yield return new SerializedReferenceInfo(owner, iterator.propertyPath, iterator.type);
                }
            }
        }

        public static bool IsTextSerializedAsset(string assetPath)
        {
            return !string.IsNullOrEmpty(assetPath) && TextSerializedExtensions.Contains(Path.GetExtension(assetPath));
        }

        public static bool SerializedFileContains(string assetPath, string guid, long localFileId)
        {
            if (!IsTextSerializedAsset(assetPath) || string.IsNullOrEmpty(guid)) return false;
            string absolutePath = Path.Combine(Directory.GetParent(Application.dataPath)?.FullName ?? string.Empty, assetPath);
            if (!File.Exists(absolutePath)) return false;

            try
            {
                using (var reader = new StreamReader(absolutePath))
                {
                    string guidToken = $"guid: {guid}";
                    string fileIdToken = $"fileID: {localFileId}";
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.IndexOf(guidToken, StringComparison.Ordinal) >= 0 &&
                            line.IndexOf(fileIdToken, StringComparison.Ordinal) >= 0)
                        {
                            return true;
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                throw new IOException("读取资源引用文本失败：" + assetPath, exception);
            }
            return false;
        }

        public static int GetTransformDepth(Transform transform, Transform root = null)
        {
            int depth = 0;
            Transform current = root == null ? transform.parent : transform;
            while (current != null && current != root)
            {
                depth++;
                current = current.parent;
            }
            return depth;
        }

        public static string NormalizeAssetFolder(string folder)
        {
            return TryNormalizeAssetFolder(folder, out string normalizedFolder)
                ? normalizedFolder
                : "Assets";
        }

        /// <summary>
        /// 仅规范化合法的 Assets 目录形式，不把非法输入静默扩大为整个 Assets。
        /// </summary>
        public static bool TryNormalizeAssetFolder(string folder, out string normalizedFolder)
        {
            normalizedFolder = string.Empty;
            if (string.IsNullOrWhiteSpace(folder)) return false;

            string path = folder.Trim().Replace('\\', '/').TrimEnd('/');
            if (string.Equals(path, "Assets", StringComparison.OrdinalIgnoreCase))
            {
                normalizedFolder = "Assets";
                return true;
            }

            if (!path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)) return false;
            normalizedFolder = "Assets" + path.Substring("Assets".Length);
            return true;
        }

        public static bool ShouldIncludeAsset(string path, bool filterScripts, bool filterCode, bool includePackages, AuditConfigTemplate frozenTemplate = null)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (!includePackages && path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)) return false;
            if (!AuditConfigStore.ShouldScanAssetPath(path, out _, frozenTemplate)) return false;
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (filterScripts && (extension == ".cs" || extension == ".js" || extension == ".boo")) return false;
            if (filterCode && (extension == ".dll" || extension == ".asmdef" || extension == ".asmref" || extension == ".shader" || extension == ".compute")) return false;
            return true;
        }
    }
}
