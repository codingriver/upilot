using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class HierarchyConventionAuditScanner : AuditScanner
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
        private GameObject m_prefab;
        private string m_prefabFolder = "Assets";
        private bool m_includeInactive = true;
        private string m_allowedLayers = string.Empty;
        private string m_allowedTags = string.Empty;
        private bool m_checkUnnamedLayer = true;
        private bool m_checkWhitespace = true;
        private bool m_checkDefaultNames = true;
        private bool m_checkDuplicateSiblings = true;
        private string m_defaultNames = "GameObject,Image,Text,Button,Panel";
        private string m_nameRegex = string.Empty;
        private Regex m_compiledNameRegex;

        internal HierarchyConventionAuditScanner(AuditRequest request, AuditResultSet result) : base(request, result)
        {
            m_prefabFolder = request.folder;
            m_includeInactive = request.includeInactive;
            m_allowedLayers = request.allowedLayers;
            m_allowedTags = request.allowedTags;
            m_checkUnnamedLayer = request.checkUnnamedLayer;
            m_checkWhitespace = request.checkWhitespace;
            m_checkDefaultNames = request.checkDefaultNames;
            m_checkDuplicateSiblings = request.checkDuplicateSiblings;
            m_defaultNames = request.defaultNames;
            m_nameRegex = request.nameRegex;
            m_prefab = ResolveTarget(request) as GameObject;
            m_root = ResolveRoot(request);
            m_scope = (Scope)Enum.Parse(typeof(Scope), request.scope);
            m_compiledNameRegex = CompileRegex(request.nameRegex);
        }
        internal override IEnumerable<AuditResultItem> Scan()
        {
            HashSet<string> allowedLayers = ParseSet(m_allowedLayers);
            HashSet<string> allowedTags = ParseSet(m_allowedTags);
            HashSet<string> defaultNames = ParseSet(m_defaultNames);

            if (m_scope == Scope.PrefabFolder || m_scope == Scope.SelectedPrefab)
            {
                ProgressText = m_scope == Scope.SelectedPrefab
                    ? $"正在准备目标 Prefab：{AssetDatabase.GetAssetPath(m_prefab)}"
                    : $"正在收集 Prefab：{m_prefabFolder}";
                yield return YieldHeartbeat(ProgressText, 0f);
                List<string> prefabs = Assets.FindPrefabPaths(
                        m_scope == Scope.SelectedPrefab ? m_prefab : null, m_prefabFolder)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                for (int i = 0; i < prefabs.Count; i++)
                {
                    if (IsCancellationRequested) yield break;
                    string prefabPath = prefabs[i];
                    ProgressText = $"正在加载 Prefab：{prefabPath}";
                    if (!PrefabAssetScope.TryOpen(prefabPath, ScanReport, out PrefabAssetScope scope))
                    {
                        continue;
                    }

                    using (scope)
                    {
                        GameObject root = scope.Root;
                        List<GameObject> objects = root.GetComponentsInChildren<Transform>(m_includeInactive)
                            .Select(transform => transform.gameObject).ToList();
                        foreach (AuditResultItem item in ScanObjects(objects, prefabPath, root.transform,
                                     allowedLayers, allowedTags, defaultNames))
                        {
                            yield return item;
                        }
                    }

                    Progress = prefabs.Count == 0 ? 1f : (i + 1f) / prefabs.Count;
                    ProgressText = $"正在检查 Prefab {i + 1}/{prefabs.Count}";
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                }
                yield break;
            }

            bool allLoaded = m_scope == Scope.LoadedScenes;
            Transform selectedRoot = m_scope == Scope.SelectedRoot ? m_root : null;
            ProgressText = "正在收集场景对象";
            yield return YieldHeartbeat(ProgressText, 0f);
            List<GameObject> sceneObjects = Assets.EnumerateSceneGameObjects(selectedRoot, allLoaded, m_includeInactive)
                .Distinct().ToList();
            foreach (AuditResultItem item in ScanObjects(sceneObjects, string.Empty, selectedRoot,
                         allowedLayers, allowedTags, defaultNames))
            {
                yield return item;
            }
        }


        private IEnumerable<AuditResultItem> ScanObjects(IReadOnlyList<GameObject> objects, string assetPath,
            Transform root, HashSet<string> allowedLayers, HashSet<string> allowedTags, HashSet<string> defaultNames)
        {
            for (int i = 0; i < objects.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                GameObject gameObject = objects[i];
                string layer = LayerMask.LayerToName(gameObject.layer);
                string layerValue = string.IsNullOrEmpty(layer) ? gameObject.layer.ToString() : layer;
                string tag = gameObject.tag;

                if (m_checkUnnamedLayer && string.IsNullOrEmpty(layer))
                {
                    yield return CreateItem(gameObject, assetPath, root, "未命名Layer", AuditResultStatus.Warning,
                        layerValue, tag, $"Layer {gameObject.layer} 没有名称");
                }
                if (allowedLayers.Count > 0 && !allowedLayers.Contains(layerValue))
                {
                    yield return CreateItem(gameObject, assetPath, root, "Layer不符合规范", AuditResultStatus.Warning,
                        layerValue, tag, $"Layer {layerValue} 不在允许列表中");
                }
                if (allowedTags.Count > 0 && !allowedTags.Contains(tag))
                {
                    yield return CreateItem(gameObject, assetPath, root, "Tag不符合规范", AuditResultStatus.Warning,
                        layerValue, tag, $"Tag {tag} 不在允许列表中");
                }
                if (m_checkWhitespace && !string.Equals(gameObject.name, gameObject.name.Trim(), StringComparison.Ordinal))
                {
                    yield return CreateItem(gameObject, assetPath, root, "名称空白", AuditResultStatus.Warning,
                        layerValue, tag, "名称包含前导或尾随空白");
                }
                if (m_checkDefaultNames && defaultNames.Contains(gameObject.name))
                {
                    yield return CreateItem(gameObject, assetPath, root, "默认名称", AuditResultStatus.Info,
                        layerValue, tag, $"名称仍为常见默认值：{gameObject.name}");
                }
                Match nameMatch = m_compiledNameRegex?.Match(gameObject.name);
                if (m_compiledNameRegex != null &&
                    (nameMatch == null || !nameMatch.Success || nameMatch.Index != 0 || nameMatch.Length != gameObject.name.Length))
                {
                    yield return CreateItem(gameObject, assetPath, root, "名称正则不匹配", AuditResultStatus.Warning,
                        layerValue, tag, $"名称不匹配正则：{m_nameRegex}");
                }

                Progress = objects.Count == 0 ? 1f : (i + 1f) / objects.Count;
                ProgressText = $"正在检查对象 {i + 1}/{objects.Count}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
            }

            if (!m_checkDuplicateSiblings) yield break;
            IEnumerable<IGrouping<string, GameObject>> duplicateGroups = objects
                .GroupBy(gameObject => GetParentKey(gameObject.transform, assetPath))
                .SelectMany(parentGroup => parentGroup.GroupBy(gameObject => gameObject.name, StringComparer.Ordinal))
                .Where(nameGroup => nameGroup.Count() > 1);
            foreach (IGrouping<string, GameObject> group in duplicateGroups)
            {
                GameObject first = group.First();
                string layer = LayerMask.LayerToName(first.layer);
                yield return CreateItem(first, assetPath, root, "同级重名", AuditResultStatus.Warning,
                    string.IsNullOrEmpty(layer) ? first.layer.ToString() : layer, first.tag,
                    $"同一父节点下存在 {group.Count()} 个名为 {first.name} 的对象", group.Count());
            }
        }


        private static AuditResultItem CreateItem(GameObject gameObject, string assetPath, Transform root,
            string resultType, AuditResultStatus status, string layer, string tag, string detail, int count = 1)
        {
            string relativePath = root != null
                ? GetRelativePath(gameObject.transform, root)
                : AuditUtility.GetAssetRelativeHierarchyPath(gameObject.transform);
            var item = new AuditResultItem
            {
                Id = $"{resultType}|{assetPath}|{relativePath}|{gameObject.GetInstanceID()}",
                Status = status,
                ResultType = resultType,
                Name = gameObject.name,
                AssetPath = assetPath,
                ScenePath = string.IsNullOrEmpty(assetPath) ? gameObject.scene.path : string.Empty,
                SceneName = string.IsNullOrEmpty(assetPath) ? gameObject.scene.name : string.Empty,
                HierarchyPath = string.IsNullOrEmpty(assetPath)
                    ? AuditUtility.GetAssetRelativeHierarchyPath(gameObject.transform)
                    : relativePath,
                Layer = layer,
                Tag = tag,
                Active = gameObject.activeInHierarchy,
                Count = count,
                Detail = detail,
                Object = string.IsNullOrEmpty(assetPath) ? gameObject : null
            };
            if (string.IsNullOrEmpty(assetPath))
            {
                AuditUtility.FillStableIds(item, gameObject);
                item.Id = $"{resultType}|{item.GlobalObjectId}";
            }
            return item;
        }


        private static HashSet<string> ParseSet(string value)
        {
            return new HashSet<string>((value ?? string.Empty)
                .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim()).Where(item => item.Length > 0), StringComparer.OrdinalIgnoreCase);
        }


        private static string GetParentKey(Transform transform, string assetPath)
        {
            string parentPath = transform.parent != null
                ? AuditUtility.GetAssetRelativeHierarchyPath(transform.parent)
                : "<root>";
            string sceneKey = string.IsNullOrEmpty(assetPath)
                ? transform.gameObject.scene.path + "|" + transform.gameObject.scene.name
                : string.Empty;
            return $"{assetPath}|{sceneKey}|{parentPath}";
        }


        private static string GetRelativePath(Transform transform, Transform root)
        {
            if (transform == null) return string.Empty;
            if (root == null) return AuditUtility.GetAssetRelativeHierarchyPath(transform);
            var names = new Stack<string>();
            Transform current = transform;
            while (current != null)
            {
                names.Push(current.name);
                if (current == root) break;
                current = current.parent;
            }
            return string.Join("/", names);
        }
    }
}
