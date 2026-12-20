using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class SceneAuditScanner : AuditScanner
    {

        private enum Scope
        {
            CurrentScene,
            LoadedScenes,
            SelectedRoot,
            PrefabFolder,
            SelectedPrefab
        }

        private UnityEngine.Object m_target;
        private Transform m_root;
        private GameObject m_prefab;
        private Scope m_scope = Scope.CurrentScene;
        private string m_prefabFolder = "Assets";
        private bool m_includeInactive = true;
        private bool m_includeDisabled = true;
        private MonoScript m_componentScript;
        private string m_componentName = string.Empty;
        private Type m_componentType;

        internal SceneAuditScanner(AuditRequest request, AuditResultSet result) : base(request, result)
        {
            m_prefabFolder = request.folder;
            m_includeInactive = request.includeInactive;
            m_includeDisabled = request.includeDisabled;
            m_target = ResolveTarget(request);
            m_prefab = ResolveTarget(request) as GameObject;
            m_root = ResolveRoot(request);
            m_scope = (Scope)Enum.Parse(typeof(Scope), request.scope);
            m_componentType = ResolveComponent(request.componentType);
        }
        internal override IEnumerable<AuditResultItem> Scan()
        {
            switch (Mode)
            {
                case AuditMode.SceneObjectReference:
                    foreach (AuditResultItem item in ScanObjectReferences()) yield return item;
                    break;
                case AuditMode.ComponentUsage:
                    foreach (AuditResultItem item in ScanComponentUsage()) yield return item;
                    break;
                case AuditMode.SceneObjectStatistics:
                    foreach (AuditResultItem item in ScanStatistics()) yield return item;
                    break;
            }
        }


        private IEnumerable<AuditResultItem> ScanObjectReferences()
        {
            UnityEngine.Object target = m_target is Component component ? component : m_target;
            ProgressText = "正在收集场景对象";
            yield return YieldHeartbeat(ProgressText, 0f);
            List<GameObject> objects = GetSceneObjects().ToList();
            yield return YieldHeartbeat($"已收集 {objects.Count} 个场景对象", 0f);
            for (int i = 0; i < objects.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                Progress = objects.Count == 0 ? 1f : (i + 1f) / objects.Count;
                ProgressText = $"正在检查场景对象 {i + 1}/{objects.Count}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                Component[] components = objects[i].GetComponents<Component>();
                for (int componentIndex = 0; componentIndex < components.Length; componentIndex++)
                {
                    if (IsCancellationRequested) yield break;
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查对象引用 {componentIndex + 1}/{components.Length}：{objects[i].name}");
                    Component owner = components[componentIndex];
                    if (owner == null) continue;
                    foreach (SerializedReferenceInfo info in AuditScanUtility.FindObjectReferences(owner, target))
                    {
                        var item = new AuditResultItem
                        {
                            Id = $"{objects[i].GetInstanceID()}|{owner.GetType().FullName}|{info.PropertyPath}",
                            Status = AuditResultStatus.Info,
                            ResultType = "Scene引用",
                            Name = objects[i].scene.name,
                            SceneName = objects[i].scene.name,
                            ScenePath = objects[i].scene.path,
                            HierarchyPath = AuditUtility.GetAssetRelativeHierarchyPath(objects[i].transform),
                            ComponentType = owner.GetType().Name,
                            PropertyPath = info.PropertyPath,
                            Detail = $"引用 {m_target.name}",
                            Object = objects[i],
                            IsDirect = true
                        };
                        AuditUtility.FillStableIds(item, objects[i]);
                        yield return item;
                    }
                }
            }
        }


        private IEnumerable<AuditResultItem> ScanComponentUsage()
        {
            if (m_scope == Scope.PrefabFolder || m_scope == Scope.SelectedPrefab)
            {
                ProgressText = m_scope == Scope.SelectedPrefab
                    ? $"正在准备目标 Prefab：{AssetDatabase.GetAssetPath(m_prefab)}"
                    : $"正在收集 Prefab：{m_prefabFolder}";
                yield return YieldHeartbeat(ProgressText, 0f);
                List<string> prefabs = Assets.FindPrefabPaths(
                        m_scope == Scope.SelectedPrefab ? m_prefab : null, m_prefabFolder).ToList();
                yield return YieldHeartbeat($"已收集 {prefabs.Count} 个 Prefab", 0f);
                for (int i = 0; i < prefabs.Count; i++)
                {
                    if (IsCancellationRequested) yield break;
                    Progress = prefabs.Count == 0 ? 1f : (i + 1f) / prefabs.Count;
                    ProgressText = $"正在检查 Prefab {i + 1}/{prefabs.Count}";
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                    string prefabPath = prefabs[i];
                    ProgressText = $"正在加载 Prefab：{prefabPath}";
                    if (!PrefabAssetScope.TryOpen(prefabPath, ScanReport, out PrefabAssetScope scope))
                    {
                        continue;
                    }

                    using (scope)
                    {
                        GameObject root = scope.Root;
                        Component[] components = root.GetComponentsInChildren(m_componentType, m_includeInactive);
                        for (int componentIndex = 0; componentIndex < components.Length; componentIndex++)
                        {
                            if (IsCancellationRequested) yield break;
                            if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查 Prefab 组件 {componentIndex + 1}/{components.Length}：{prefabPath}");
                            if (!m_includeDisabled && components[componentIndex] is Behaviour behaviour && !behaviour.enabled) continue;
                            yield return CreateComponentUsageItem(components[componentIndex], prefabPath, true);
                        }
                    }
                }
                yield break;
            }

            ProgressText = "正在收集场景对象";
            yield return YieldHeartbeat(ProgressText, 0f);
            List<GameObject> objects = GetSceneObjects().ToList();
            yield return YieldHeartbeat($"已收集 {objects.Count} 个场景对象", 0f);
            for (int i = 0; i < objects.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                Progress = objects.Count == 0 ? 1f : (i + 1f) / objects.Count;
                ProgressText = $"正在统计组件 {i + 1}/{objects.Count}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                Component[] components = objects[i].GetComponents(m_componentType);
                for (int componentIndex = 0; componentIndex < components.Length; componentIndex++)
                {
                    if (IsCancellationRequested) yield break;
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查场景组件 {componentIndex + 1}/{components.Length}：{objects[i].name}");
                    if (!m_includeDisabled && components[componentIndex] is Behaviour behaviour && !behaviour.enabled) continue;
                    yield return CreateComponentUsageItem(components[componentIndex], objects[i].scene.path, false);
                }
            }
        }


        private IEnumerable<AuditResultItem> ScanStatistics()
        {
            ProgressText = "正在收集场景对象";
            yield return YieldHeartbeat(ProgressText, 0f);
            List<GameObject> objects = GetSceneObjects().Distinct().ToList();
            yield return YieldHeartbeat($"已收集 {objects.Count} 个场景对象", 0f);
            var componentCounts = new Dictionary<string, int>();
            var layerCounts = new Dictionary<string, int>();
            var tagCounts = new Dictionary<string, int>();
            var materialCounts = new Dictionary<string, int>();
            int active = 0;
            int inactive = 0;
            int rendererCount = 0;
            int maxDepth = 0;

            for (int i = 0; i < objects.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                GameObject gameObject = objects[i];
                Progress = objects.Count == 0 ? 1f : (i + 1f) / objects.Count;
                ProgressText = $"正在统计对象 {i + 1}/{objects.Count}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                if (gameObject.activeInHierarchy) active++;
                else inactive++;

                string layer = LayerMask.LayerToName(gameObject.layer);
                Increment(layerCounts, string.IsNullOrEmpty(layer) ? gameObject.layer.ToString() : layer);
                Increment(tagCounts, gameObject.tag);
                maxDepth = Mathf.Max(maxDepth, AuditScanUtility.GetTransformDepth(gameObject.transform));

                Component[] components = gameObject.GetComponents<Component>();
                for (int componentIndex = 0; componentIndex < components.Length; componentIndex++)
                {
                    if (IsCancellationRequested) yield break;
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在统计组件 {componentIndex + 1}/{components.Length}：{gameObject.name}");
                    Component component = components[componentIndex];
                    if (component == null) continue;
                    Increment(componentCounts, component.GetType().FullName);
                    if (component is Renderer renderer)
                    {
                        rendererCount++;
                        Material[] materials = renderer.sharedMaterials;
                        for (int materialIndex = 0; materialIndex < materials.Length; materialIndex++)
                        {
                            if (materials[materialIndex] != null) Increment(materialCounts, materials[materialIndex].name);
                        }
                    }
                }
            }

            yield return CreateStatItem("对象", "GameObject总数", objects.Count, $"激活 {active}，未激活 {inactive}");
            yield return CreateStatItem("对象", "激活对象", active, objects.Count == 0 ? "0%" : $"{active * 100f / objects.Count:F1}%");
            yield return CreateStatItem("对象", "未激活对象", inactive, objects.Count == 0 ? "0%" : $"{inactive * 100f / objects.Count:F1}%");
            yield return CreateStatItem("对象", "最大Hierarchy深度", maxDepth, string.Empty);
            yield return CreateStatItem("Renderer", "Renderer总数", rendererCount, string.Empty);
            yield return CreateStatItem("Material", "材质引用总数", materialCounts.Sum(pair => pair.Value), $"唯一材质 {materialCounts.Count}");
            foreach (KeyValuePair<string, int> pair in layerCounts.OrderByDescending(pair => pair.Value))
            {
                if (IsCancellationRequested) yield break;
                yield return CreateStatItem("Layer", pair.Key, pair.Value, string.Empty);
            }
            foreach (KeyValuePair<string, int> pair in tagCounts.OrderByDescending(pair => pair.Value))
            {
                if (IsCancellationRequested) yield break;
                yield return CreateStatItem("Tag", pair.Key, pair.Value, string.Empty);
            }
            foreach (KeyValuePair<string, int> pair in componentCounts.OrderByDescending(pair => pair.Value))
            {
                if (IsCancellationRequested) yield break;
                yield return CreateStatItem("组件", pair.Key, pair.Value, string.Empty);
            }
            foreach (KeyValuePair<string, int> pair in materialCounts.OrderByDescending(pair => pair.Value))
            {
                if (IsCancellationRequested) yield break;
                yield return CreateStatItem("Material", pair.Key, pair.Value, string.Empty);
            }
        }


        private IEnumerable<GameObject> GetSceneObjects()
        {
            bool allLoaded = m_scope == Scope.LoadedScenes;
            Transform root = m_scope == Scope.SelectedRoot ? m_root : null;
            return Assets.EnumerateSceneGameObjects(root, allLoaded, m_includeInactive);
        }


        private AuditResultItem CreateComponentUsageItem(Component component, string assetOrScenePath, bool prefab)
        {
            bool enabled = !(component is Behaviour behaviour) || behaviour.enabled;
            GameObject gameObject = component.gameObject;
            var item = new AuditResultItem
            {
                Id = $"{assetOrScenePath}|{AuditUtility.GetAssetRelativeHierarchyPath(gameObject.transform)}|{component.GetType().FullName}",
                Status = AuditResultStatus.Info,
                ResultType = component.GetType().Name,
                Name = prefab ? Path.GetFileName(assetOrScenePath) : gameObject.scene.name,
                AssetPath = prefab ? assetOrScenePath : string.Empty,
                ScenePath = prefab ? string.Empty : assetOrScenePath,
                SceneName = prefab ? string.Empty : gameObject.scene.name,
                HierarchyPath = prefab
                    ? AuditUtility.GetAssetRelativeHierarchyPath(gameObject.transform)
                    : AuditUtility.GetAssetRelativeHierarchyPath(gameObject.transform),
                ComponentType = component.GetType().FullName,
                Active = gameObject.activeInHierarchy,
                Enabled = enabled,
                Layer = LayerMask.LayerToName(gameObject.layer),
                Tag = gameObject.tag,
                Detail = prefab ? "Prefab组件" : "Scene组件",
                Object = prefab ? null : gameObject
            };
            if (!prefab) AuditUtility.FillStableIds(item, gameObject);
            return item;
        }


        private static void Increment(Dictionary<string, int> dictionary, string key)
        {
            key = string.IsNullOrEmpty(key) ? "未命名" : key;
            dictionary.TryGetValue(key, out int count);
            dictionary[key] = count + 1;
        }


        private static AuditResultItem CreateStatItem(string category, string name, int count, string detail)
        {
            return new AuditResultItem
            {
                Id = $"{category}|{name}",
                Status = AuditResultStatus.Info,
                ResultType = category,
                Name = name,
                Count = count,
                Detail = detail
            };
        }
    }
}
