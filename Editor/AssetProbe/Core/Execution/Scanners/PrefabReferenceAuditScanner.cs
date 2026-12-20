using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class PrefabReferenceAuditScanner : AuditScanner
    {

        private UnityEngine.Object m_target;
        private string m_folder = "Assets";
        private AuditPrefabScope m_scope = AuditPrefabScope.PrefabFolder;

        internal PrefabReferenceAuditScanner(AuditRequest request, AuditResultSet result) : base(request, result)
        {
            m_folder = request.folder;
            m_target = ResolveTarget(request);
            m_scope = (AuditPrefabScope)Enum.Parse(typeof(AuditPrefabScope), request.scope);
        }
        internal override IEnumerable<AuditResultItem> Scan()
        {
            ProgressText = m_scope == AuditPrefabScope.SelectedPrefab
                ? $"正在准备目标 Prefab：{AssetDatabase.GetAssetPath(m_target)}"
                : $"正在收集 Prefab：{m_folder}";
            yield return YieldHeartbeat(ProgressText, 0f);
            UnityEngine.Object target = m_scope == AuditPrefabScope.SelectedPrefab ? m_target : null;
            List<string> prefabs = Assets.FindPrefabPaths(target, m_folder)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            yield return YieldHeartbeat($"已收集 {prefabs.Count} 个 Prefab", 0f);

            for (int i = 0; i < prefabs.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                string prefabPath = prefabs[i];
                Progress = prefabs.Count == 0 ? 1f : (i + 1f) / prefabs.Count;
                ProgressText = $"正在检查 Prefab 引用 {i + 1}/{prefabs.Count}：{prefabPath}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();

                foreach (AuditResultItem item in ScanPrefab(prefabPath))
                {
                    yield return item;
                }
            }
        }


        private IEnumerable<AuditResultItem> ScanPrefab(string prefabPath)
        {
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            GameObject prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            if (prefabAsset != null && PrefabUtility.GetPrefabAssetType(prefabAsset) == PrefabAssetType.Variant)
            {
                GameObject source = PrefabUtility.GetCorrespondingObjectFromSource(prefabAsset);
                string sourcePath = AssetDatabase.GetAssetPath(source);
                if (!string.IsNullOrEmpty(sourcePath))
                {
                    yield return CreateRelationshipItem(prefabPath, source, sourcePath, "Prefab Variant", string.Empty,
                        string.Empty, 0, "Variant 基础 Prefab");
                }
            }

            ProgressText = $"正在加载 Prefab：{prefabPath}";
            if (!PrefabAssetScope.TryOpen(prefabPath, ScanReport, out PrefabAssetScope scope))
            {
                yield break;
            }

            using (scope)
            {
                GameObject root = scope.Root;
                Transform[] transforms = root.GetComponentsInChildren<Transform>(true);
                for (int transformIndex = 0; transformIndex < transforms.Length; transformIndex++)
                {
                    if (IsCancellationRequested) yield break;
                    Transform transform = transforms[transformIndex];
                    if (transform != root.transform && PrefabUtility.IsAnyPrefabInstanceRoot(transform.gameObject))
                    {
                        GameObject source = PrefabUtility.GetCorrespondingObjectFromSource(transform.gameObject);
                        string targetPath = AssetDatabase.GetAssetPath(source);
                        if (!string.IsNullOrEmpty(targetPath) &&
                            !string.Equals(targetPath, prefabPath, StringComparison.OrdinalIgnoreCase))
                        {
                            int depth = AuditScanUtility.GetTransformDepth(transform, root.transform);
                            string type = depth <= 1 ? "嵌套Prefab" : "子级Prefab实例";
                            string hierarchy = AuditUtility.GetAssetRelativeHierarchyPath(transform);
                            string key = $"{type}|{prefabPath}|{hierarchy}|{targetPath}";
                            if (emitted.Add(key))
                            {
                                yield return CreateRelationshipItem(prefabPath, source, targetPath, type, hierarchy,
                                    "Prefab Instance", depth, "Prefab 实例关系");
                            }
                        }
                    }

                    Component[] components = transform.GetComponents<Component>();
                    for (int componentIndex = 0; componentIndex < components.Length; componentIndex++)
                    {
                        Component owner = components[componentIndex];
                        if (owner == null) continue;
                        foreach (SerializedReferenceInfo info in AuditScanUtility.FindObjectReferences(owner))
                        {
                            UnityEngine.Object target = info.Value;
                            if (!(target is GameObject) && !(target is Component)) continue;

                            string targetPath = AssetDatabase.GetAssetPath(target);
                            if (string.IsNullOrEmpty(targetPath) ||
                                !targetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(targetPath, prefabPath, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            string hierarchy = AuditUtility.GetAssetRelativeHierarchyPath(transform);
                            string stableTargetId = GetStableTargetId(target, targetPath, out string guid, out long localFileId);
                            string type = target is Component ? "Prefab组件引用" : "Prefab对象引用";
                            string key = $"{type}|{prefabPath}|{hierarchy}|{owner.GetType().FullName}|{info.PropertyPath}|{stableTargetId}";
                            if (!emitted.Add(key)) continue;

                            yield return new AuditResultItem
                            {
                                Id = key,
                                Status = AuditResultStatus.Info,
                                ResultType = type,
                                Name = Path.GetFileNameWithoutExtension(targetPath),
                                AssetPath = prefabPath,
                                HierarchyPath = hierarchy,
                                ComponentType = owner.GetType().FullName,
                                PropertyPath = info.PropertyPath,
                                DependencyPath = targetPath,
                                Guid = guid,
                                LocalFileId = localFileId,
                                Depth = AuditScanUtility.GetTransformDepth(transform, root.transform),
                                IsDirect = true,
                                Detail = $"字段类型 {info.ExpectedType}，引用 {target.name}",
                                Object = EditorUtility.IsPersistent(target) ? target : null
                            };
                        }
                    }

                    if (ShouldYieldHeartbeat())
                    {
                        yield return YieldHeartbeat($"正在检查 Prefab 对象 {transformIndex + 1}/{transforms.Length}：{prefabPath}");
                    }
                }
            }
        }


        private static AuditResultItem CreateRelationshipItem(string prefabPath, UnityEngine.Object target,
            string targetPath, string resultType, string hierarchy, string propertyPath, int depth, string detail)
        {
            string stableTargetId = GetStableTargetId(target, targetPath, out string guid, out long localFileId);
            return new AuditResultItem
            {
                Id = $"{resultType}|{prefabPath}|{hierarchy}|{stableTargetId}",
                Status = AuditResultStatus.Info,
                ResultType = resultType,
                Name = Path.GetFileNameWithoutExtension(targetPath),
                AssetPath = prefabPath,
                HierarchyPath = hierarchy,
                ComponentType = "GameObject",
                PropertyPath = propertyPath,
                DependencyPath = targetPath,
                Guid = guid,
                LocalFileId = localFileId,
                Depth = depth,
                IsDirect = true,
                Detail = detail,
                Object = EditorUtility.IsPersistent(target) ? target : null
            };
        }


        private static string GetStableTargetId(UnityEngine.Object target, string targetPath,
            out string guid, out long localFileId)
        {
            guid = string.Empty;
            localFileId = 0;
            return target != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target, out guid, out localFileId)
                ? $"{guid}:{localFileId}"
                : targetPath;
        }
    }
}
