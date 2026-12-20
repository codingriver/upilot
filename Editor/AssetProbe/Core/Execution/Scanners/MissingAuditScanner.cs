using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class MissingAuditScanner : AuditScanner
    {

        private enum Scope
        {
            CurrentScene,
            LoadedScenes,
            SelectedRoot,
            PrefabFolder,
            SelectedPrefab
        }

        private Scope m_scope = Scope.CurrentScene;
        private Transform m_root;
        private UnityEngine.Object m_prefab;
        private string m_folder = "Assets";
        private bool m_includeInactive = true;
        private bool m_checkImage = true;
        private bool m_checkSpriteRenderer = true;
        private bool m_checkCustomSprite = true;

        internal MissingAuditScanner(AuditRequest request, AuditResultSet result) : base(request, result)
        {
            m_folder = request.folder;
            m_includeInactive = request.includeInactive;
            m_checkImage = request.checkImage;
            m_checkSpriteRenderer = request.checkSpriteRenderer;
            m_checkCustomSprite = request.checkCustomSprite;
            m_prefab = ResolveTarget(request) as GameObject;
            m_root = ResolveRoot(request);
            m_scope = (Scope)Enum.Parse(typeof(Scope), request.scope);
        }
        internal override IEnumerable<AuditResultItem> Scan()
        {
            if (m_scope == Scope.PrefabFolder || m_scope == Scope.SelectedPrefab)
            {
                ProgressText = m_scope == Scope.SelectedPrefab
                    ? $"正在准备目标 Prefab：{AssetDatabase.GetAssetPath(m_prefab)}"
                    : $"正在收集 Prefab：{m_folder}";
                yield return YieldHeartbeat(ProgressText, 0f);
                List<string> prefabs = m_scope == Scope.SelectedPrefab
                    ? new List<string> { AssetDatabase.GetAssetPath(m_prefab) }
                    : Assets.FindAssetPaths(m_folder, "t:Prefab").ToList();
                yield return YieldHeartbeat($"已收集 {prefabs.Count} 个 Prefab", 0f);

                for (int i = 0; i < prefabs.Count; i++)
                {
                    if (IsCancellationRequested) yield break;
                    Progress = prefabs.Count == 0 ? 1f : (i + 1f) / prefabs.Count;
                    ProgressText = $"正在检查 Prefab {i + 1}/{prefabs.Count}";
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                    foreach (AuditResultItem item in ScanPrefab(prefabs[i])) yield return item;
                }
                yield break;
            }

            ProgressText = "正在收集场景对象";
            yield return YieldHeartbeat(ProgressText, 0f);
            List<GameObject> gameObjects = Assets.EnumerateSceneGameObjects(
                m_scope == Scope.SelectedRoot ? m_root : null,
                m_scope == Scope.LoadedScenes,
                m_includeInactive).ToList();
            yield return YieldHeartbeat($"已收集 {gameObjects.Count} 个场景对象", 0f);

            for (int i = 0; i < gameObjects.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                Progress = gameObjects.Count == 0 ? 1f : (i + 1f) / gameObjects.Count;
                ProgressText = $"正在检查场景对象 {i + 1}/{gameObjects.Count}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                foreach (AuditResultItem item in ScanGameObject(gameObjects[i], null)) yield return item;
            }
        }


        private IEnumerable<AuditResultItem> ScanPrefab(string prefabPath)
        {
            ProgressText = $"正在加载 Prefab：{prefabPath}";
            if (!PrefabAssetScope.TryOpen(prefabPath, ScanReport, out PrefabAssetScope scope))
            {
                yield break;
            }

            using (scope)
            {
                GameObject root = scope.Root;
                Transform[] transforms = root.GetComponentsInChildren<Transform>(m_includeInactive);
                for (int i = 0; i < transforms.Length; i++)
                {
                    if (IsCancellationRequested) yield break;
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查 Prefab 对象 {i + 1}/{transforms.Length}：{prefabPath}");
                    foreach (AuditResultItem item in ScanGameObject(transforms[i].gameObject, prefabPath)) yield return item;
                }
            }
        }


        private IEnumerable<AuditResultItem> ScanGameObject(GameObject gameObject, string prefabPath)
        {
            if (IsCancellationRequested) yield break;
            if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查对象：{AuditUtility.GetHierarchyPath(gameObject.transform)}");

            switch (Mode)
            {
                case AuditMode.MissingScript:
                    int missingCount = GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(gameObject);
                    if (missingCount > 0)
                    {
                        yield return CreateItem(gameObject, prefabPath, "Missing Script", "m_Script", missingCount,
                            $"发现 {missingCount} 个 Missing Script");
                    }
                    break;

                case AuditMode.MissingSprite:
                    if (m_checkImage)
                    {
                        Component[] images = gameObject.GetComponents<Component>().Where(component => UiProvider != null && UiProvider.IsImage(component)).ToArray();
                        for (int imageIndex = 0; imageIndex < images.Length; imageIndex++)
                        {
                            if (IsCancellationRequested) yield break;
                            Component image = images[imageIndex];
                            if (image != null && IsMissingProperty(image, "m_Sprite"))
                            {
                                yield return CreateItem(gameObject, prefabPath, "Missing Sprite", "m_Sprite", 1, "UIImage Sprite引用丢失", image);
                            }
                        }
                    }

                    if (m_checkSpriteRenderer)
                    {
                        SpriteRenderer[] spriteRenderers = gameObject.GetComponents<SpriteRenderer>();
                        for (int rendererIndex = 0; rendererIndex < spriteRenderers.Length; rendererIndex++)
                        {
                            if (IsCancellationRequested) yield break;
                            SpriteRenderer spriteRenderer = spriteRenderers[rendererIndex];
                            if (spriteRenderer != null && IsMissingProperty(spriteRenderer, "m_Sprite"))
                            {
                                yield return CreateItem(gameObject, prefabPath, "Missing Sprite", "m_Sprite", 1, "SpriteRenderer Sprite引用丢失", spriteRenderer);
                            }
                        }
                    }

                    if (m_checkCustomSprite)
                    {
                        Component[] spriteOwners = gameObject.GetComponents<Component>();
                        for (int componentIndex = 0; componentIndex < spriteOwners.Length; componentIndex++)
                        {
                            if (IsCancellationRequested) yield break;
                            if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查 Sprite 字段 {componentIndex + 1}/{spriteOwners.Length}：{gameObject.name}");
                            Component spriteOwner = spriteOwners[componentIndex];
                            if (spriteOwner == null || (UiProvider != null && UiProvider.IsImage(spriteOwner)) || spriteOwner is SpriteRenderer) continue;
                            foreach (SerializedReferenceInfo info in AuditScanUtility.FindMissingReferences(spriteOwner))
                            {
                                if (string.IsNullOrEmpty(info.ExpectedType) ||
                                    info.ExpectedType.IndexOf("Sprite", StringComparison.OrdinalIgnoreCase) < 0) continue;
                                yield return CreateItem(gameObject, prefabPath, "Missing Sprite", info.PropertyPath, 1,
                                    $"{spriteOwner.GetType().Name}.{info.PropertyPath} Sprite引用丢失", spriteOwner);
                            }
                        }
                    }
                    break;

                case AuditMode.MissingReference:
                    Component[] components = gameObject.GetComponents<Component>();
                    for (int componentIndex = 0; componentIndex < components.Length; componentIndex++)
                    {
                        if (IsCancellationRequested) yield break;
                        if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查引用 {componentIndex + 1}/{components.Length}：{gameObject.name}");
                        Component component = components[componentIndex];
                        if (component == null) continue;
                        foreach (SerializedReferenceInfo info in AuditScanUtility.FindMissingReferences(component))
                        {
                            if (info.PropertyPath == "m_Script") continue;
                            string expectedType = string.IsNullOrEmpty(info.ExpectedType) ? "未知类型" : info.ExpectedType;
                            yield return CreateItem(gameObject, prefabPath, "Missing引用", info.PropertyPath, 1,
                                $"{component.GetType().Name}.{info.PropertyPath} 引用丢失，预期 {expectedType}", component);
                        }
                    }
                    break;
            }
        }


        private static bool IsMissingProperty(UnityEngine.Object owner, string propertyPath)
        {
            SerializedObject serializedObject = new SerializedObject(owner);
            SerializedProperty property = serializedObject.FindProperty(propertyPath);
            return property != null && property.propertyType == SerializedPropertyType.ObjectReference &&
                   property.objectReferenceValue == null && property.objectReferenceInstanceIDValue != 0;
        }


        private static AuditResultItem CreateItem(GameObject gameObject, string prefabPath, string resultType,
            string propertyPath, int count, string detail, Component component = null)
        {
            bool prefab = !string.IsNullOrEmpty(prefabPath);
            var item = new AuditResultItem
            {
                Id = $"{prefabPath}|{gameObject.GetInstanceID()}|{resultType}|{propertyPath}",
                Status = AuditResultStatus.Error,
                ResultType = resultType,
                Name = prefab ? Path.GetFileName(prefabPath) : gameObject.scene.name,
                AssetPath = prefab ? prefabPath : string.Empty,
                ScenePath = prefab ? string.Empty : gameObject.scene.path,
                SceneName = prefab ? string.Empty : gameObject.scene.name,
                HierarchyPath = prefab
                    ? AuditUtility.GetAssetRelativeHierarchyPath(gameObject.transform)
                    : AuditUtility.GetAssetRelativeHierarchyPath(gameObject.transform),
                ComponentType = component != null ? component.GetType().Name : "MonoBehaviour",
                PropertyPath = propertyPath,
                Detail = detail,
                Count = count,
                IsMissing = true,
                Active = gameObject.activeInHierarchy,
                Object = prefab ? null : gameObject
            };
            if (!prefab) AuditUtility.FillStableIds(item, gameObject);
            else
            {
                try
                {
                    item.EditAssetPath = prefabPath;
                    item.EditObjectId = AssetOperationAssets.PrefabObjectId(component != null ? (UnityEngine.Object)component : gameObject, prefabPath);
                    item.CanEdit = prefabPath.StartsWith("Assets/", StringComparison.Ordinal);
                    item.EditWarning = item.CanEdit ? null : "Packages 资源不可作为写入目标。";
                }
                catch (Exception error) { item.CanEdit = false; item.EditWarning = error.Message; PackageDiagnostics.LogException("AssetProbe", error); }
            }
            return item;
        }
    }
}
