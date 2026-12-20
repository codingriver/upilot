using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// Prefab 只读访问入口，统一路径校验、加载失败、Missing Nested Prefab 和日志记录。
    /// </summary>
    internal static class PrefabAssetAccess
    {
        public static bool TryLoadAsset(string prefabPath, AuditScanReport report, out GameObject root,
            out bool isComplete)
        {
            root = null;
            isComplete = false;
            if (!TryValidatePath(prefabPath, report)) return false;

            try
            {
                root = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                if (root == null)
                {
                    RegisterLoadFailure(report, prefabPath, "AssetDatabase 无法加载 Prefab 资源。");
                    return false;
                }

                isComplete = RegisterLoadResult(prefabPath, root, report);
                return true;
            }
            catch (Exception exception)
            {
                RegisterLoadFailure(report, prefabPath, exception.Message, exception.ToString());
                return false;
            }
        }

        internal static bool TryValidatePath(string prefabPath, AuditScanReport report)
        {
            string normalizedPath = (prefabPath ?? string.Empty).Replace('\\', '/').Trim();
            bool inUnityAssetRange =
                normalizedPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(normalizedPath) ||
                !normalizedPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) ||
                !inUnityAssetRange)
            {
                const string reason = "路径为空、不是 .prefab，或不在 Assets/Packages 范围内。";
                report?.RegisterSkipped(prefabPath, reason);
                PackageDiagnostics.Log("AssetProbe", LogType.Error, "[AssetProbe] Prefab加载失败：" + (prefabPath ?? string.Empty) + "；" + reason);
                return false;
            }

            return true;
        }

        internal static bool RegisterLoadResult(string prefabPath, GameObject root, AuditScanReport report)
        {
            if (!TryFindMissingNestedPrefabs(root, out List<MissingNestedPrefabInfo> missingItems,
                    out Exception traversalException))
            {
                RegisterScanIncomplete(report, prefabPath, string.Empty,
                    "检查 Nested Prefab 状态时发生异常。", traversalException?.ToString());
                return false;
            }

            if (missingItems.Count == 0)
            {
                report?.RegisterVerifiedLoad(prefabPath);
                return true;
            }

            for (int i = 0; i < missingItems.Count; i++)
            {
                MissingNestedPrefabInfo item = missingItems[i];
                string reason = "缺失 Nested Prefab";
                string detail = string.IsNullOrEmpty(item.ObjectPath)
                    ? reason
                    : reason + "；物体路径：" + item.ObjectPath;
                report?.RegisterIncomplete(prefabPath, item.ObjectPath, reason, detail,
                    AuditScanFailureType.MissingNestedPrefab);
                PackageDiagnostics.Log("AssetProbe", LogType.Error, "[AssetProbe] Prefab统计不完整：" + prefabPath + "；" + detail);
            }

            return false;
        }

        internal static void RegisterLoadFailure(AuditScanReport report, string prefabPath, string reason,
            string detail = null)
        {
            string message = string.IsNullOrEmpty(reason) ? "未知加载错误。" : reason;
            report?.RegisterLoadFailure(prefabPath, message, detail);
            PackageDiagnostics.Log("AssetProbe", LogType.Error, "[AssetProbe] Prefab加载失败：" + (prefabPath ?? string.Empty) + "；" + message);
        }

        internal static void RegisterScanIncomplete(AuditScanReport report, string prefabPath, string objectPath,
            string reason, string detail = null,
            AuditScanFailureType failureType = AuditScanFailureType.PrefabScanIncomplete)
        {
            string message = string.IsNullOrEmpty(reason) ? "未知统计错误。" : reason;
            report?.RegisterIncomplete(prefabPath, objectPath, message, detail, failureType);
            PackageDiagnostics.Log("AssetProbe", LogType.Error, "[AssetProbe] Prefab统计不完整：" + (prefabPath ?? string.Empty) + "；" + message);
        }

        private static bool TryFindMissingNestedPrefabs(GameObject root,
            out List<MissingNestedPrefabInfo> results, out Exception traversalException)
        {
            results = new List<MissingNestedPrefabInfo>();
            traversalException = null;
            if (root == null) return true;

            Transform[] transforms;
            try
            {
                transforms = root.GetComponentsInChildren<Transform>(true);
            }
            catch (Exception exception)
            {
                traversalException = exception;
                return false;
            }

            for (int i = 0; i < transforms.Length; i++)
            {
                Transform transform = transforms[i];
                if (transform == null || transform == root.transform) continue;

                try
                {
                    if (PrefabUtility.GetPrefabInstanceStatus(transform.gameObject) !=
                        PrefabInstanceStatus.MissingAsset)
                    {
                        continue;
                    }
                }
                catch (Exception exception)
                {
                    traversalException = exception;
                    return false;
                }

                results.Add(new MissingNestedPrefabInfo
                {
                    ObjectPath = BuildHierarchyPath(transform),
                    Detail = transform.name
                });
            }

            return true;
        }

        private static string BuildHierarchyPath(Transform transform)
        {
            if (transform == null) return string.Empty;
            var names = new Stack<string>();
            Transform current = transform;
            while (current != null)
            {
                names.Push(current.name);
                current = current.parent;
            }
            return string.Join("/", names);
        }

        private sealed class MissingNestedPrefabInfo
        {
            public string ObjectPath;
            public string Detail;
        }
    }

    /// <summary>
    /// LoadPrefabContents 的可释放作用域，确保所有退出路径都会释放 Prefab 内容场景。
    /// </summary>
    internal sealed class PrefabAssetScope : IDisposable
    {
        private readonly string m_prefabPath;
        private readonly AuditScanReport m_report;
        private GameObject m_root;

        private PrefabAssetScope(string prefabPath, GameObject root, AuditScanReport report, bool isComplete)
        {
            m_prefabPath = prefabPath;
            m_root = root;
            m_report = report;
            IsComplete = isComplete;
        }

        public GameObject Root => m_root;

        public bool IsComplete { get; }

        public static bool TryOpen(string prefabPath, AuditScanReport report, out PrefabAssetScope scope)
        {
            scope = null;
            if (!PrefabAssetAccess.TryValidatePath(prefabPath, report)) return false;

            GameObject root = null;
            try
            {
                root = PrefabUtility.LoadPrefabContents(prefabPath);
                if (root == null)
                {
                    PrefabAssetAccess.RegisterLoadFailure(report, prefabPath,
                        "PrefabUtility.LoadPrefabContents 返回空对象。");
                    return false;
                }

                bool isComplete = PrefabAssetAccess.RegisterLoadResult(prefabPath, root, report);
                scope = new PrefabAssetScope(prefabPath, root, report, isComplete);
                return true;
            }
            catch (Exception exception)
            {
                if (root != null)
                {
                    try
                    {
                        PrefabUtility.UnloadPrefabContents(root);
                    }
                    catch (Exception cleanupException)
                    {
                        report?.RegisterUnloadFailure(prefabPath, cleanupException.Message, cleanupException.ToString());
                        PackageDiagnostics.LogException("AssetProbe", new InvalidOperationException("[AssetProbe] 加载失败后的 Prefab 释放仍未验证：" + prefabPath, cleanupException));
                    }
                }

                PrefabAssetAccess.RegisterLoadFailure(report, prefabPath, exception.Message, exception.ToString());
                return false;
            }
        }

        public void Dispose()
        {
            if (m_root == null) return;
            GameObject root = m_root;
            m_root = null;
            try
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
            catch (Exception exception)
            {
                m_report?.RegisterUnloadFailure(m_prefabPath, exception.Message, exception.ToString());
                PackageDiagnostics.LogException("AssetProbe", new InvalidOperationException("[AssetProbe] Prefab释放失败：" + m_prefabPath, exception));
            }
        }
    }
}
