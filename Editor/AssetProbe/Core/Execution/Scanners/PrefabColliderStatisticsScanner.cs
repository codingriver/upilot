using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

using static Codingriver.AssetProbe.Editor.ColliderAssetTargets;
namespace Codingriver.AssetProbe.Editor
{
    internal sealed class PrefabColliderStatisticsScanner : AuditScanner
    {


        private UnityEngine.Object m_target;
        private Transform m_hierarchyRoot;
        private string m_folder;
        private AuditColliderScope m_scope = AuditColliderScope.PrefabFolder;
        private bool m_includeInactive = true;

        private int m_sourceCount { get => CurrentResult.ColliderSummary.sourceCount; set => CurrentResult.ColliderSummary.sourceCount = value; }
        private int m_sourceWithColliderCount { get => CurrentResult.ColliderSummary.sourceWithColliderCount; set => CurrentResult.ColliderSummary.sourceWithColliderCount = value; }
        private int m_colliderCount { get => CurrentResult.ColliderSummary.colliderCount; set => CurrentResult.ColliderSummary.colliderCount = value; }
        private int m_triggerOnCount { get => CurrentResult.ColliderSummary.triggerOnCount; set => CurrentResult.ColliderSummary.triggerOnCount = value; }
        private int m_triggerOffCount { get => CurrentResult.ColliderSummary.triggerOffCount; set => CurrentResult.ColliderSummary.triggerOffCount = value; }
        private int m_enabledColliderCount { get => CurrentResult.ColliderSummary.enabledColliderCount; set => CurrentResult.ColliderSummary.enabledColliderCount = value; }
        private int m_disabledColliderCount { get => CurrentResult.ColliderSummary.disabledColliderCount; set => CurrentResult.ColliderSummary.disabledColliderCount = value; }
        private int m_inactiveHierarchyCount { get => CurrentResult.ColliderSummary.inactiveHierarchyCount; set => CurrentResult.ColliderSummary.inactiveHierarchyCount = value; }
        private int m_rigidbodyCount { get => CurrentResult.ColliderSummary.rigidbodyCount; set => CurrentResult.ColliderSummary.rigidbodyCount = value; }
        private int m_boxColliderCount { get => CurrentResult.ColliderSummary.boxColliderCount; set => CurrentResult.ColliderSummary.boxColliderCount = value; }
        private int m_sphereColliderCount { get => CurrentResult.ColliderSummary.sphereColliderCount; set => CurrentResult.ColliderSummary.sphereColliderCount = value; }
        private int m_capsuleColliderCount { get => CurrentResult.ColliderSummary.capsuleColliderCount; set => CurrentResult.ColliderSummary.capsuleColliderCount = value; }
        private int m_meshColliderCount { get => CurrentResult.ColliderSummary.meshColliderCount; set => CurrentResult.ColliderSummary.meshColliderCount = value; }
        private int m_otherColliderCount { get => CurrentResult.ColliderSummary.otherColliderCount; set => CurrentResult.ColliderSummary.otherColliderCount = value; }

        internal PrefabColliderStatisticsScanner(AuditRequest request, AuditResultSet result) : base(request, result)
        {
            m_folder = request.folder;
            m_includeInactive = request.includeInactive;
            m_target = ResolveTarget(request);
            m_hierarchyRoot = ResolveRoot(request);
            m_scope = (AuditColliderScope)Enum.Parse(typeof(AuditColliderScope), request.scope);
        }
        internal override IEnumerable<AuditResultItem> Scan()
        {
            if (!IsPrefabScope)
            {
                foreach (AuditResultItem item in ScanSceneObjects())
                {
                    yield return item;
                }
                yield break;
            }

            ProgressText = m_scope == AuditColliderScope.SelectedPrefab
                ? $"正在准备目标 Prefab：{AssetDatabase.GetAssetPath(m_target)}"
                : $"正在收集 Prefab：{m_folder}";
            yield return YieldHeartbeat(ProgressText, 0f);

            UnityEngine.Object target = m_scope == AuditColliderScope.SelectedPrefab ? m_target : null;
            List<string> prefabs = Assets.FindPrefabPaths(target, m_folder).Distinct().ToList();
            m_sourceCount = prefabs.Count;
            yield return YieldHeartbeat($"已收集 {prefabs.Count} 个 Prefab", 0f);

            for (int i = 0; i < prefabs.Count; i++)
            {
                if (IsCancellationRequested) yield break;

                string prefabPath = prefabs[i];
                Progress = prefabs.Count == 0 ? 1f : (i + 1f) / prefabs.Count;
                ProgressText = $"正在统计 {i + 1}/{prefabs.Count}：{prefabPath}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();

                foreach (AuditResultItem item in ScanPrefab(prefabPath))
                {
                    yield return item;
                }
            }
        }


        private IEnumerable<AuditResultItem> ScanPrefab(string prefabPath)
        {
            var items = new List<AuditResultItem>();
            if (!TryCollectPrefabResults(prefabPath, items))
            {
                yield break;
            }

            for (int i = 0; i < items.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                yield return items[i];
            }
        }


        private bool TryCollectPrefabResults(string prefabPath, List<AuditResultItem> items)
        {
            if (!PrefabAssetAccess.TryLoadAsset(prefabPath, ScanReport, out GameObject root,
                    out bool isComplete) || !isComplete)
            {
                return false;
            }

            try
            {
                // 统计阶段只读加载 Prefab 资源，避免 LoadPrefabContents 创建隔离场景并触发组件初始化。
                // 真正的源资源修改仍在后续确认流程中使用 LoadPrefabContents。
                Collider[] colliders = root.GetComponentsInChildren<Collider>(m_includeInactive);
                Collider2D[] colliders2D = root.GetComponentsInChildren<Collider2D>(m_includeInactive);
                Rigidbody[] rigidbodies = root.GetComponentsInChildren<Rigidbody>(m_includeInactive);
                Rigidbody2D[] rigidbodies2D = root.GetComponentsInChildren<Rigidbody2D>(m_includeInactive);

                int prefabColliderCount = colliders.Length + colliders2D.Length;
                for (int i = 0; i < colliders.Length; i++)
                {
                    Collider collider = colliders[i];
                    items.Add(CreateItem(root, prefabPath, collider, collider.enabled, collider.isTrigger,
                        collider.attachedRigidbody != null, collider.sharedMaterial != null ? collider.sharedMaterial.name : "无"));
                }

                for (int i = 0; i < colliders2D.Length; i++)
                {
                    Collider2D collider = colliders2D[i];
                    items.Add(CreateItem(root, prefabPath, collider, collider.enabled, collider.isTrigger,
                        collider.attachedRigidbody != null, collider.sharedMaterial != null ? collider.sharedMaterial.name : "无"));
                }

                if (prefabColliderCount > 0) m_sourceWithColliderCount++;
                m_rigidbodyCount += rigidbodies.Length + rigidbodies2D.Length;
                for (int i = 0; i < colliders.Length; i++)
                {
                    Collider collider = colliders[i];
                    CountCollider(collider.GetType(), collider.enabled, collider.isTrigger,
                        collider.gameObject.activeInHierarchy);
                }
                for (int i = 0; i < colliders2D.Length; i++)
                {
                    Collider2D collider = colliders2D[i];
                    CountCollider(collider.GetType(), collider.enabled, collider.isTrigger,
                        collider.gameObject.activeInHierarchy);
                }
            }
            catch (Exception exception)
            {
                items.Clear();
                PrefabAssetAccess.RegisterScanIncomplete(ScanReport, prefabPath, string.Empty,
                    "Collider统计时发生异常：" + exception.Message, exception.ToString());
                return false;
            }

            return true;
        }


        private IEnumerable<AuditResultItem> ScanSceneObjects()
        {
            Transform selectedRoot = m_scope == AuditColliderScope.SelectedRoot
                ? m_hierarchyRoot
                : null;
            string scopeName = m_scope == AuditColliderScope.SelectedRoot
                ? "选中节点及子节点"
                : "当前场景";
            ProgressText = $"正在收集{scopeName}对象";
            yield return YieldHeartbeat(ProgressText, 0f);

            List<GameObject> gameObjects = Assets
                .EnumerateSceneGameObjects(selectedRoot, false, m_includeInactive)
                .Where(gameObject => gameObject != null &&
                                     (m_includeInactive || gameObject.activeInHierarchy))
                .ToList();
            m_sourceCount = gameObjects.Count;
            yield return YieldHeartbeat($"已收集 {gameObjects.Count} 个场景对象", 0f);

            for (int i = 0; i < gameObjects.Count; i++)
            {
                if (IsCancellationRequested) yield break;

                GameObject gameObject = gameObjects[i];
                Progress = gameObjects.Count == 0 ? 1f : (i + 1f) / gameObjects.Count;
                ProgressText = $"正在统计 {i + 1}/{gameObjects.Count}：" +
                               AuditUtility.GetAssetRelativeHierarchyPath(gameObject.transform);
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();

                Collider[] colliders = gameObject.GetComponents<Collider>();
                Collider2D[] colliders2D = gameObject.GetComponents<Collider2D>();
                if (colliders.Length + colliders2D.Length > 0) m_sourceWithColliderCount++;

                m_rigidbodyCount += gameObject.GetComponents<Rigidbody>().Length +
                                    gameObject.GetComponents<Rigidbody2D>().Length;
                for (int colliderIndex = 0; colliderIndex < colliders.Length; colliderIndex++)
                {
                    Collider collider = colliders[colliderIndex];
                    CountCollider(collider.GetType(), collider.enabled, collider.isTrigger,
                        gameObject.activeInHierarchy);
                    yield return CreateSceneItem(collider, collider.enabled, collider.isTrigger,
                        collider.attachedRigidbody != null,
                        collider.sharedMaterial != null ? collider.sharedMaterial.name : "无");
                }

                for (int colliderIndex = 0; colliderIndex < colliders2D.Length; colliderIndex++)
                {
                    Collider2D collider = colliders2D[colliderIndex];
                    CountCollider(collider.GetType(), collider.enabled, collider.isTrigger,
                        gameObject.activeInHierarchy);
                    yield return CreateSceneItem(collider, collider.enabled, collider.isTrigger,
                        collider.attachedRigidbody != null,
                        collider.sharedMaterial != null ? collider.sharedMaterial.name : "无");
                }
            }
        }


        private void CountCollider(Type colliderType, bool enabled, bool isTrigger, bool activeInHierarchy)
        {
            m_colliderCount++;
            if (isTrigger) m_triggerOnCount++;
            else m_triggerOffCount++;
            if (enabled) m_enabledColliderCount++;
            else m_disabledColliderCount++;
            if (!activeInHierarchy) m_inactiveHierarchyCount++;

            if (colliderType == typeof(BoxCollider) || colliderType == typeof(BoxCollider2D)) m_boxColliderCount++;
            else if (colliderType == typeof(SphereCollider) || colliderType == typeof(CircleCollider2D)) m_sphereColliderCount++;
            else if (colliderType == typeof(CapsuleCollider) || colliderType == typeof(CapsuleCollider2D)) m_capsuleColliderCount++;
            else if (colliderType == typeof(MeshCollider)) m_meshColliderCount++;
            else m_otherColliderCount++;
        }


        private static AuditResultItem CreateItem(GameObject prefabRoot, string prefabPath, Component collider, bool enabled,
            bool isTrigger, bool hasRigidbody, string materialName)
        {
            GameObject gameObject = collider.gameObject;
            string instanceHierarchyPath = AuditUtility.GetAssetRelativeHierarchyPath(gameObject.transform);
            string componentType = collider.GetType().Name;
            string layerName = LayerMask.LayerToName(gameObject.layer);
            var item = new AuditResultItem
            {
                Status = AuditResultStatus.Info,
                ResultType = "Collider",
                Name = Path.GetFileName(prefabPath),
                AssetPath = prefabPath,
                InstanceHierarchyPath = instanceHierarchyPath,
                ComponentType = componentType,
                PropertyPath = "isTrigger",
                Active = gameObject.activeInHierarchy,
                Enabled = enabled,
                IsTrigger = isTrigger,
                HasRigidbody = hasRigidbody,
                Layer = string.IsNullOrEmpty(layerName) ? gameObject.layer.ToString() : layerName,
                Tag = gameObject.tag,
                IsDirect = true
            };

            ResolveEditTarget(prefabRoot, prefabPath, collider, item);
            // AssetPath 表示本次扫描的 Prefab，因此物体路径必须与该资源配对。
            // Nested Prefab 的实际修改源及其内部路径由 EditAssetPath/EditHierarchyPath 单独保存。
            item.HierarchyPath = instanceHierarchyPath;
            item.Id = BuildEditTargetKey(item);
            item.Detail = $"Rigidbody={(hasRigidbody ? "有" : "无")}；Material={materialName}；" +
                          $"修改源={item.EditAssetPath}；扫描实例路径={instanceHierarchyPath}";
            return item;
        }


        private static AuditResultItem CreateSceneItem(Component collider, bool enabled,
            bool isTrigger, bool hasRigidbody, string materialName)
        {
            GameObject gameObject = collider.gameObject;
            Scene scene = gameObject.scene;
            string hierarchyPath = AuditUtility.GetAssetRelativeHierarchyPath(gameObject.transform);
            string componentType = collider.GetType().Name;
            int componentIndex = GetComponentIndex(gameObject, collider);
            string globalObjectId = GlobalObjectId.GetGlobalObjectIdSlow(gameObject).ToString();
            string layerName = LayerMask.LayerToName(gameObject.layer);
            return new AuditResultItem
            {
                Id = $"{globalObjectId}|{componentType}|{componentIndex}",
                Status = AuditResultStatus.Info,
                ResultType = "Collider",
                Name = scene.name,
                ScenePath = scene.path,
                SceneName = scene.name,
                HierarchyPath = hierarchyPath,
                InstanceHierarchyPath = hierarchyPath,
                ComponentType = componentType,
                ComponentIndex = componentIndex,
                PropertyPath = "isTrigger",
                Active = gameObject.activeInHierarchy,
                Enabled = enabled,
                IsTrigger = isTrigger,
                HasRigidbody = hasRigidbody,
                Layer = string.IsNullOrEmpty(layerName) ? gameObject.layer.ToString() : layerName,
                Tag = gameObject.tag,
                IsDirect = true,
                Object = gameObject,
                GlobalObjectId = globalObjectId,
                CanEdit = false,
                EditWarning = "场景与 Hierarchy 检查范围当前仅支持只读统计。",
                Detail = $"Rigidbody={(hasRigidbody ? "有" : "无")}；Material={materialName}；" +
                         $"场景={GetSceneDescription(scene)}"
            };
        }

        private bool IsPrefabScope => m_scope == AuditColliderScope.PrefabFolder || m_scope == AuditColliderScope.SelectedPrefab;
        private static string GetSceneDescription(Scene scene)
        {
            if (!scene.IsValid()) return "无有效场景";
            return string.IsNullOrEmpty(scene.path) ? scene.name : $"{scene.name} ({scene.path})";
        }

    }
}
