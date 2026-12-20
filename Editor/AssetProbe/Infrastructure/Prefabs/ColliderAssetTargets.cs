using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
namespace Codingriver.AssetProbe.Editor
{
    internal static class ColliderAssetTargets
    {
        internal static void ResolveEditTarget(GameObject prefabRoot, string prefabPath, Component collider,
            AuditResultItem item)
        {
            item.ComponentIndex = GetComponentIndex(collider.gameObject, collider); // display only
            try
            {
                var owner = (Component)PrefabPropertyOperations.Owner(collider, prefabPath, "m_IsTrigger", out bool isOverride);
                item.EditAssetPath = AssetDatabase.GetAssetPath(owner);
                item.EditObjectId = AssetOperationAssets.PrefabObjectId(owner, item.EditAssetPath);
                item.EditHierarchyPath = AuditUtility.GetAssetRelativeHierarchyPath(owner.transform);
                item.IsNestedPrefab = item.EditAssetPath != prefabPath;
                item.HasIsTriggerOverride = isOverride;
                item.CanEdit = item.EditAssetPath.StartsWith("Assets/", StringComparison.Ordinal);
                item.EditWarning = item.CanEdit ? null : "Packages 资源不可作为写入目标。";
            }
            catch (Exception error)
            {
                PackageDiagnostics.LogException("AssetProbe", error);
                DisableEdit(item, "无法取得稳定源字段身份：" + error.Message);
            }
        }

        internal static string BuildEditTargetKey(AuditResultItem item)
        {
            if (item == null) return string.Empty;
            return $"{item.EditAssetPath}|{item.EditObjectId}|m_IsTrigger";
        }

        internal static void DisableEdit(AuditResultItem item, string warning)
        {
            item.CanEdit = false;
            item.EditWarning = warning;
        }

        internal static bool HasIsTriggerOverride(Component collider)
        {
            var serializedObject = new SerializedObject(collider);
            SerializedProperty property = serializedObject.FindProperty("m_IsTrigger");
            return property == null || property.prefabOverride;
        }

        internal static int GetComponentIndex(GameObject gameObject, Component component)
        {
            Component[] components = gameObject.GetComponents(component.GetType());
            return Array.IndexOf(components, component);
        }

        internal static Component FindComponent(GameObject gameObject, string componentType, int componentIndex)
        {
            Component[] components = gameObject.GetComponents<Component>()
                .Where(component => component != null &&
                                    string.Equals(component.GetType().Name, componentType, StringComparison.Ordinal))
                .ToArray();
            return componentIndex >= 0 && componentIndex < components.Length ? components[componentIndex] : null;
        }

        internal static bool IsUniqueHierarchyPath(Transform root, Transform target)
        {
            if (root == null || target == null) return false;
            string path = AuditUtility.GetAssetRelativeHierarchyPath(target);
            return FindUniqueTransform(root, path) == target;
        }

        internal static Transform FindUniqueTransform(Transform root, string hierarchyPath)
        {
            if (root == null || string.IsNullOrEmpty(hierarchyPath)) return null;

            string[] segments = hierarchyPath.Split('/');
            int segmentIndex = string.Equals(segments[0], root.name, StringComparison.Ordinal) ? 1 : 0;
            Transform current = root;
            for (; segmentIndex < segments.Length; segmentIndex++)
            {
                Transform match = null;
                int matchCount = 0;
                for (int i = 0; i < current.childCount; i++)
                {
                    Transform child = current.GetChild(i);
                    if (!string.Equals(child.name, segments[segmentIndex], StringComparison.Ordinal)) continue;
                    match = child;
                    matchCount++;
                }

                if (matchCount != 1) return null;
                current = match;
            }

            return current;
        }

        internal static bool IsValidPrefabPath(string path)
        {
            return !string.IsNullOrEmpty(path) &&
                   path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) &&
                   AssetDatabase.LoadAssetAtPath<GameObject>(path) != null;
        }

    }
}
