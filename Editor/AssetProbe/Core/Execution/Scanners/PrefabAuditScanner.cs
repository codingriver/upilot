using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class PrefabAuditScanner : AuditScanner
    {

        private UnityEngine.Object m_target;
        private string m_folder = "Assets";
        private AuditPrefabScope m_scope = AuditPrefabScope.PrefabFolder;
        private bool m_includePropertyOverrides = true;
        private bool m_includeAddedComponents = true;
        private bool m_includeRemovedComponents = true;
        private bool m_includeAddedObjects = true;
        private bool m_includeAnimator = true;

        internal PrefabAuditScanner(AuditRequest request, AuditResultSet result) : base(request, result)
        {
            m_folder = request.folder;
            m_includePropertyOverrides = request.includePropertyOverrides;
            m_includeAddedComponents = request.includeAddedComponents;
            m_includeRemovedComponents = request.includeRemovedComponents;
            m_includeAddedObjects = request.includeAddedObjects;
            m_includeAnimator = request.includeAnimator;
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
            List<string> prefabs = Assets.FindPrefabPaths(target, m_folder).Distinct().ToList();
            yield return YieldHeartbeat($"已收集 {prefabs.Count} 个 Prefab", 0f);
            for (int i = 0; i < prefabs.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                string prefabPath = prefabs[i];
                Progress = prefabs.Count == 0 ? 1f : (i + 1f) / prefabs.Count;
                ProgressText = $"正在检查 {i + 1}/{prefabs.Count}：{prefabPath}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();

                switch (Mode)
                {
                    case AuditMode.PrefabNested:
                        foreach (AuditResultItem item in ScanNested(prefabPath)) yield return item;
                        break;
                    case AuditMode.PrefabVariant:
                        foreach (AuditResultItem item in ScanVariant(prefabPath)) yield return item;
                        break;
                    case AuditMode.PrefabOverride:
                        foreach (AuditResultItem item in ScanOverrides(prefabPath)) yield return item;
                        break;
                }
            }
        }


        private IEnumerable<AuditResultItem> ScanNested(string prefabPath)
        {
            ProgressText = $"正在加载 Prefab：{prefabPath}";
            if (!PrefabAssetScope.TryOpen(prefabPath, ScanReport, out PrefabAssetScope scope))
            {
                yield break;
            }

            using (scope)
            {
                GameObject root = scope.Root;
                Transform[] transforms = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < transforms.Length; i++)
                {
                    if (IsCancellationRequested) yield break;
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查嵌套 Prefab {i + 1}/{transforms.Length}：{prefabPath}");
                    GameObject gameObject = transforms[i].gameObject;
                    if (gameObject == root || !PrefabUtility.IsAnyPrefabInstanceRoot(gameObject)) continue;
                    GameObject source = PrefabUtility.GetCorrespondingObjectFromSource(gameObject);
                    string sourcePath = AssetDatabase.GetAssetPath(source);
                    if (string.IsNullOrEmpty(sourcePath)) continue;

                    yield return new AuditResultItem
                    {
                        Id = $"{prefabPath}|{AuditUtility.GetAssetRelativeHierarchyPath(transforms[i])}|{sourcePath}",
                        Status = AuditResultStatus.Info,
                        ResultType = "嵌套Prefab",
                        Name = Path.GetFileName(prefabPath),
                        AssetPath = prefabPath,
                        HierarchyPath = AuditUtility.GetAssetRelativeHierarchyPath(transforms[i]),
                        Detail = $"嵌套 {sourcePath}",
                        DependencyPath = sourcePath,
                        Depth = AuditScanUtility.GetTransformDepth(transforms[i], root.transform),
                        IsDirect = transforms[i].parent == root.transform
                    };
                }
            }
        }


        private static IEnumerable<AuditResultItem> ScanVariant(string prefabPath)
        {
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            if (prefab == null || PrefabUtility.GetPrefabAssetType(prefab) != PrefabAssetType.Variant) yield break;

            var chain = new List<string> { prefabPath };
            GameObject current = prefab;
            int depth = 0;
            while (current != null && PrefabUtility.GetPrefabAssetType(current) == PrefabAssetType.Variant)
            {
                GameObject source = PrefabUtility.GetCorrespondingObjectFromSource(current);
                string sourcePath = AssetDatabase.GetAssetPath(source);
                if (string.IsNullOrEmpty(sourcePath) || chain.Contains(sourcePath)) break;
                chain.Add(sourcePath);
                current = source;
                depth++;
            }

            string basePath = chain.Count > 1 ? chain[1] : string.Empty;
            yield return new AuditResultItem
            {
                Id = AssetDatabase.AssetPathToGUID(prefabPath),
                Status = AuditResultStatus.Info,
                ResultType = "Prefab Variant",
                Name = Path.GetFileName(prefabPath),
                AssetPath = prefabPath,
                Detail = $"Base：{basePath}",
                DependencyPath = string.Join(" → ", chain),
                Depth = depth,
                IsDirect = true
            };
        }


        private IEnumerable<AuditResultItem> ScanOverrides(string prefabPath)
        {
            var seenProperties = new HashSet<string>(StringComparer.Ordinal);
            ProgressText = $"正在加载 Prefab：{prefabPath}";
            if (!PrefabAssetScope.TryOpen(prefabPath, ScanReport, out PrefabAssetScope scope))
            {
                yield break;
            }

            using (scope)
            {
                GameObject root = scope.Root;
                Transform[] transforms = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < transforms.Length; i++)
                {
                    if (IsCancellationRequested) yield break;
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查覆盖 {i + 1}/{transforms.Length}：{prefabPath}");
                    GameObject instanceRoot = transforms[i].gameObject;
                    if (!PrefabUtility.IsAnyPrefabInstanceRoot(instanceRoot)) continue;
                    string objectPath = AuditUtility.GetAssetRelativeHierarchyPath(transforms[i]);

                    if (m_includePropertyOverrides)
                    {
                        List<ObjectOverride> overrides = PrefabUtility.GetObjectOverrides(instanceRoot, true);
                        for (int overrideIndex = 0; overrideIndex < overrides.Count; overrideIndex++)
                        {
                            if (IsCancellationRequested) yield break;
                            if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查属性覆盖 {overrideIndex + 1}/{overrides.Count}：{prefabPath}");
                            UnityEngine.Object instanceObject = overrides[overrideIndex].instanceObject;
                            if (!m_includeAnimator && instanceObject is Animator) continue;
                            if (instanceObject == null) continue;
                            using (var serialized = new SerializedObject(instanceObject))
                            {
                                var property = serialized.GetIterator();
                                bool descend = true;
                                while (property.Next(descend))
                                {
                                    descend = property.propertyType == SerializedPropertyType.Generic || property.propertyType == SerializedPropertyType.ManagedReference;
                                    if (!property.prefabOverride || descend) continue;
                                    var item = CreateOverrideItem(prefabPath, objectPath, "属性覆盖", instanceObject.GetType().Name,
                                        instanceObject.name + "." + property.propertyPath);
                                    item.PropertyPath = property.propertyPath;
                                    item.Id += "|" + property.propertyPath;
                                    try
                                    {
                                        item.EditAssetPath = prefabPath;
                                        item.EditObjectId = AssetOperationAssets.PrefabObjectId(instanceObject, prefabPath);
                                        item.Id = prefabPath + "|" + item.EditObjectId + "|" + property.propertyPath;
                                        var owner = instanceObject as GameObject ?? (instanceObject as Component)?.gameObject;
                                        if (owner != null) item.HierarchyPath = AuditUtility.GetAssetRelativeHierarchyPath(owner.transform);
                                        item.CanEdit = prefabPath.StartsWith("Assets/", StringComparison.Ordinal) && property.propertyPath != "m_Script";
                                    }
                                    catch (Exception error) { item.EditWarning = error.Message; PackageDiagnostics.LogException("AssetProbe", error); }
                                    if (seenProperties.Add(item.Id)) yield return item;
                                }
                            }
                        }
                    }

                    if (m_includeAddedComponents)
                    {
                        List<AddedComponent> addedComponents = PrefabUtility.GetAddedComponents(instanceRoot);
                        for (int addedIndex = 0; addedIndex < addedComponents.Count; addedIndex++)
                        {
                            if (IsCancellationRequested) yield break;
                            if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查添加组件 {addedIndex + 1}/{addedComponents.Count}：{prefabPath}");
                            Component component = addedComponents[addedIndex].instanceComponent;
                            if (!m_includeAnimator && component is Animator) continue;
                            yield return CreateOverrideItem(prefabPath, objectPath, "添加组件", component?.GetType().Name,
                                component != null ? component.name : "未知组件");
                        }
                    }

                    if (m_includeRemovedComponents)
                    {
                        List<RemovedComponent> removedComponents = PrefabUtility.GetRemovedComponents(instanceRoot);
                        for (int removedIndex = 0; removedIndex < removedComponents.Count; removedIndex++)
                        {
                            if (IsCancellationRequested) yield break;
                            if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查删除组件 {removedIndex + 1}/{removedComponents.Count}：{prefabPath}");
                            Component component = removedComponents[removedIndex].assetComponent;
                            if (!m_includeAnimator && component is Animator) continue;
                            yield return CreateOverrideItem(prefabPath, objectPath, "删除组件", component?.GetType().Name,
                                component != null ? component.name : "未知组件");
                        }
                    }

                    if (m_includeAddedObjects)
                    {
                        List<AddedGameObject> addedObjects = PrefabUtility.GetAddedGameObjects(instanceRoot);
                        for (int addedIndex = 0; addedIndex < addedObjects.Count; addedIndex++)
                        {
                            if (IsCancellationRequested) yield break;
                            if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查添加对象 {addedIndex + 1}/{addedObjects.Count}：{prefabPath}");
                            GameObject addedObject = addedObjects[addedIndex].instanceGameObject;
                            yield return CreateOverrideItem(prefabPath, objectPath, "添加对象", "GameObject",
                                addedObject != null ? addedObject.name : "未知对象");
                        }
                    }
                }
            }
        }


        private static AuditResultItem CreateOverrideItem(string prefabPath, string objectPath, string type, string componentType, string detail)
        {
            return new AuditResultItem
            {
                Id = $"{prefabPath}|{objectPath}|{type}|{componentType}|{detail}",
                Status = AuditResultStatus.Warning,
                ResultType = type,
                Name = Path.GetFileName(prefabPath),
                AssetPath = prefabPath,
                HierarchyPath = objectPath,
                ComponentType = componentType,
                Detail = detail,
                IsDirect = true
            };
        }
    }
}
