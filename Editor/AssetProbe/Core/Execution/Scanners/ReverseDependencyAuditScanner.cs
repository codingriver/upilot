using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class ReverseDependencyAuditScanner : AuditScanner
    {

        private UnityEngine.Object m_target;
        private string m_folder = "Assets";
        private bool m_includePackages = false;
        private bool m_includeLoadedScenes = true;
        private int m_maxDepth;
        private DependencyScanStrategy m_scanStrategy = DependencyScanStrategy.Hybrid;
        private bool m_strategyOverridden;
        private DependencyGuidIndexBuildHandle m_progressIndexHandle;
        private bool m_progressIndexReady;
        private string m_progressFallbackContext;

        internal ReverseDependencyAuditScanner(AuditRequest request, AuditResultSet result) : base(request, result)
        {
            m_folder = request.folder;
            m_includePackages = request.includePackages;
            m_includeLoadedScenes = request.includeLoadedScenes;
            m_maxDepth = request.maxDepth;
            m_target = ResolveTarget(request);
            m_scanStrategy = (DependencyScanStrategy)Enum.Parse(typeof(DependencyScanStrategy), request.strategy);
        }
        internal override IEnumerable<AuditResultItem> Scan()
        {
            if (Mode == AuditMode.SpriteExactReference)
            {
                foreach (AuditResultItem item in ScanExactSprite()) yield return item;
                yield break;
            }

            if (m_scanStrategy != DependencyScanStrategy.UnityAssetDatabase)
            {
                DependencyGuidIndexBuildHandle handle = AcquireIndex(m_folder, m_includePackages);
                m_progressIndexHandle = handle;
                m_progressIndexReady = handle.IsCached;
                if (!handle.IsCached)
                {
                    yield return YieldHeartbeat($"正在构建 GUID 索引 0/{handle.TotalCount}", 0f);
                }
                while (!handle.Task.IsCompleted)
                {
                    if (IsCancellationRequested) yield break;
                    yield return YieldHeartbeat($"正在构建 GUID 索引 {handle.ProcessedCount}/{handle.TotalCount}",
                        handle.Progress * 0.35f);
                }

                if (handle.Task.IsFaulted)
                {
                    if (DependencyGuidIndexInvalidatedException.Contains(handle.Task.Exception) ||
                    handle.Task.Exception?.GetBaseException() is OperationCanceledException || !Request.indexSettings.FallbackToUnity)
                    {
                        throw handle.Task.Exception?.GetBaseException() ?? new InvalidOperationException("GUID 索引构建失败。");
                    }

                    SetDependencyScanMetadata(m_scanStrategy);
                    AddDependencyFallbackCount();
                    m_progressFallbackContext =
                        $"Unity完整依赖（{DependencyScanStrategyToolbar.GetDisplayName(m_scanStrategy)}回退）";
                }
                else
                {
                    DependencyGuidIndexSnapshot snapshot = handle.Task.Result;
                    DependencyGuidIndexService.EnsureCurrent(snapshot);
                    m_progressIndexReady = true;
                    SetDependencyScanMetadata(m_scanStrategy, snapshot.VersionId, snapshot.AssetCount, snapshot.ReferenceCount);
                    foreach (AuditResultItem item in ScanIndexedReverse(snapshot)) yield return item;
                    yield break;
                }
            }

            if (!CurrentResult.HasDependencyScanMetadata)
            {
                SetDependencyScanMetadata(m_scanStrategy);
            }

            string targetPath = AssetDatabase.GetAssetPath(m_target);
            ProgressText = $"正在收集候选资源：{m_folder}";
            yield return YieldHeartbeat(ProgressText, 0f);
            List<string> candidates = Assets.FindAssetPaths(m_folder).ToList();
            yield return YieldHeartbeat($"已收集 {candidates.Count} 个候选资源", 0f);
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < candidates.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                string candidate = candidates[i];
                Progress = candidates.Count == 0 ? 1f : (i + 1f) / candidates.Count;
                ProgressText = $"正在检查 {i + 1}/{candidates.Count}：{candidate}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                if (candidate == targetPath) continue;
                if (!m_includePackages && candidate.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)) continue;

                bool recursive = Mode != AuditMode.DirectReverseDependency;
                string[] dependencies = AssetDatabase.GetDependencies(candidate, recursive);
                if (!dependencies.Contains(targetPath)) continue;

                string chain = $"{candidate} → {targetPath}";
                int depth = recursive ? FindDependencyDepth(candidate, targetPath, out chain) : 1;
                if (depth <= 0) depth = 1;
                if (m_maxDepth > 0 && depth > m_maxDepth) continue;

                bool emittedDetail = false;
                if (depth == 1 && candidate.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (AuditResultItem detail in ScanPrefabReferenceDetails(candidate, m_target))
                    {
                        if (detail == null)
                        {
                            yield return null;
                            continue;
                        }

                        emittedDetail = true;
                        emitted.Add($"{candidate}|{detail.HierarchyPath}|{detail.PropertyPath}");
                        yield return detail;
                    }
                }

                if (emittedDetail) continue;
                string key = candidate;
                if (!emitted.Add(key)) continue;

                yield return new AuditResultItem
                {
                    Id = AssetDatabase.AssetPathToGUID(candidate),
                    Status = AuditResultStatus.Info,
                    ResultType = AuditUtility.GetTypeNameFromPath(candidate),
                    Name = Path.GetFileName(candidate),
                    AssetPath = candidate,
                    ScenePath = candidate.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ? candidate : string.Empty,
                    Depth = depth,
                    IsDirect = depth == 1,
                    DependencyPath = chain,
                    Detail = candidate.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)
                        ? "未打开场景，仅报告 Scene 资产"
                        : depth == 1 ? "直接被依赖" : "间接被依赖"
                };
            }

            if (m_includeLoadedScenes)
            {
                foreach (AuditResultItem item in ScanLoadedSceneReferences(m_target, emitted)) yield return item;
            }
        }


        private IEnumerable<AuditResultItem> ScanIndexedReverse(DependencyGuidIndexSnapshot snapshot)
        {
            DependencyGuidIndexService.EnsureCurrent(snapshot);
            string targetPath = AssetDatabase.GetAssetPath(m_target);
            var queue = new Queue<(string path, int depth, string chain)>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetPath };
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var validationCache = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            queue.Enqueue((targetPath, 0, targetPath));
            int processed = 0;

            while (queue.Count > 0)
            {
                if (IsCancellationRequested) yield break;
                DependencyGuidIndexService.EnsureCurrent(snapshot);
                (string current, int depth, string chain) = queue.Dequeue();
                if (m_maxDepth > 0 && depth >= m_maxDepth) continue;

                List<string> sources = GetIndexedReverseSources(current, snapshot, validationCache);
                for (int sourceIndex = 0; sourceIndex < sources.Count; sourceIndex++)
                {
                    if (IsCancellationRequested) yield break;
                    DependencyGuidIndexService.EnsureCurrent(snapshot);
                    string source = sources[sourceIndex];
                    if (!visited.Add(source)) continue;

                    int nextDepth = depth + 1;
                    string nextChain = $"{source} → {chain}";
                    if (Mode != AuditMode.DirectReverseDependency)
                    {
                        queue.Enqueue((source, nextDepth, nextChain));
                    }

                    processed++;
                    ProgressText = $"已发现 {processed} 个被依赖资源";
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat(ProgressText);

                    bool emittedDetail = false;
                    if (nextDepth == 1 && source.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (AuditResultItem detail in ScanPrefabReferenceDetails(source, m_target))
                        {
                            if (detail == null)
                            {
                                yield return null;
                                continue;
                            }

                            emittedDetail = true;
                            emitted.Add($"{source}|{detail.HierarchyPath}|{detail.PropertyPath}");
                            yield return detail;
                        }
                    }

                    if (emittedDetail || !emitted.Add(source)) continue;
                    yield return CreateReverseItem(source, nextDepth, nextChain);
                }

                if (Mode == AuditMode.DirectReverseDependency) break;
            }

            Progress = 1f;
            if (m_includeLoadedScenes)
            {
                foreach (AuditResultItem item in ScanLoadedSceneReferences(m_target, emitted)) yield return item;
            }
        }


        private List<string> GetIndexedReverseSources(string targetPath, DependencyGuidIndexSnapshot snapshot,
            Dictionary<string, HashSet<string>> validationCache)
        {
            DependencyGuidIndexService.EnsureCurrent(snapshot);
            string guid = AssetDatabase.AssetPathToGUID(targetPath);
            IReadOnlyList<string> indexedSources = snapshot.GetReverseSources(guid);
            var sources = new List<string>(indexedSources.Count);
            for (int i = 0; i < indexedSources.Count; i++)
            {
                string source = indexedSources[i];
                if (string.Equals(source, targetPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!m_includePackages && source.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)) continue;

                if (m_scanStrategy == DependencyScanStrategy.Hybrid)
                {
                    if (!validationCache.TryGetValue(source, out HashSet<string> dependencies))
                    {
                        dependencies = new HashSet<string>(AssetDatabase.GetDependencies(source, false),
                            StringComparer.OrdinalIgnoreCase);
                        validationCache[source] = dependencies;
                        AddDependencyValidationCount();
                    }
                    if (!dependencies.Contains(targetPath)) continue;
                }

                sources.Add(source);
            }

            DependencyGuidIndexService.EnsureCurrent(snapshot);
            sources.Sort(StringComparer.OrdinalIgnoreCase);
            return sources;
        }


        private static AuditResultItem CreateReverseItem(string source, int depth, string chain)
        {
            return new AuditResultItem
            {
                Id = AssetDatabase.AssetPathToGUID(source),
                Status = AuditResultStatus.Info,
                ResultType = AuditUtility.GetTypeNameFromPath(source),
                Name = Path.GetFileName(source),
                AssetPath = source,
                ScenePath = source.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ? source : string.Empty,
                Depth = depth,
                IsDirect = depth == 1,
                DependencyPath = chain,
                Detail = source.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)
                    ? "未打开场景，仅报告 Scene 资产"
                    : depth == 1 ? "直接被依赖" : "间接被依赖"
            };
        }


        private IEnumerable<AuditResultItem> ScanExactSprite()
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(m_target, out string guid, out long localId)) yield break;

            DependencyGuidIndexBuildHandle handle = AcquireIndex(m_folder, m_includePackages);
            m_progressIndexHandle = handle;
            m_progressIndexReady = handle.IsCached;
            if (!handle.IsCached)
            {
                yield return YieldHeartbeat($"正在构建 GUID 索引 0/{handle.TotalCount}", 0f);
            }
            while (!handle.Task.IsCompleted)
            {
                if (IsCancellationRequested) yield break;
                yield return YieldHeartbeat($"正在构建 GUID 索引 {handle.ProcessedCount}/{handle.TotalCount}",
                    handle.Progress * 0.35f);
            }

            if (handle.Task.IsCanceled) throw new OperationCanceledException("GUID 索引已取消。");
            if (handle.Task.IsFaulted && (DependencyGuidIndexInvalidatedException.Contains(handle.Task.Exception) ||
                handle.Task.Exception?.GetBaseException() is OperationCanceledException || !Request.indexSettings.FallbackToUnity))
                throw handle.Task.Exception.GetBaseException();
            bool indexedCandidates = !handle.Task.IsFaulted;
            DependencyGuidIndexSnapshot snapshot = null;
            List<string> candidates;
            if (indexedCandidates)
            {
                snapshot = handle.Task.Result;
                DependencyGuidIndexService.EnsureCurrent(snapshot);
                m_progressIndexReady = true;
                SetDependencyScanMetadata(DependencyScanStrategy.GuidIndex, snapshot.VersionId,
                    snapshot.AssetCount, snapshot.ReferenceCount);
                candidates = snapshot.GetExactReverseSources(guid, localId).ToList();
            }
            else
            {
                SetDependencyScanMetadata(DependencyScanStrategy.GuidIndex);
                AddDependencyFallbackCount();
                m_progressFallbackContext = "GUID快速索引（文本扫描回退）";
                candidates = Assets.FindAssetPaths(m_folder).ToList();
            }

            yield return YieldHeartbeat($"已收集 {candidates.Count} 个候选资源", indexedCandidates ? 0.35f : 0f);
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < candidates.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                if (snapshot != null) DependencyGuidIndexService.EnsureCurrent(snapshot);
                string candidate = candidates[i];
                Progress = candidates.Count == 0 ? 1f : (i + 1f) / candidates.Count;
                ProgressText = $"正在精确检查 {i + 1}/{candidates.Count}：{candidate}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                if (!indexedCandidates && !AuditScanUtility.SerializedFileContains(candidate, guid, localId)) continue;

                bool detailed = false;
                if (candidate.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (AuditResultItem item in ScanPrefabReferenceDetails(candidate, m_target))
                    {
                        if (item == null)
                        {
                            yield return null;
                            continue;
                        }

                        detailed = true;
                        emitted.Add($"{candidate}|{item.HierarchyPath}|{item.PropertyPath}");
                        item.Guid = guid;
                        item.LocalFileId = localId;
                        yield return item;
                    }
                }

                if (detailed) continue;
                emitted.Add(candidate);
                yield return new AuditResultItem
                {
                    Id = AssetDatabase.AssetPathToGUID(candidate),
                    Status = AuditResultStatus.Info,
                    ResultType = AuditUtility.GetTypeNameFromPath(candidate),
                    Name = Path.GetFileName(candidate),
                    AssetPath = candidate,
                    ScenePath = candidate.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ? candidate : string.Empty,
                    Guid = guid,
                    LocalFileId = localId,
                    IsDirect = true,
                    Depth = 1,
                    Detail = candidate.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)
                        ? "未打开场景，仅报告 Scene 资产"
                        : "GUID + localFileId 精确匹配"
                };
            }

            if (m_includeLoadedScenes)
            {
                foreach (AuditResultItem item in ScanLoadedSceneReferences(m_target, emitted))
                {
                    if (item == null)
                    {
                        yield return null;
                        continue;
                    }

                    item.Guid = guid;
                    item.LocalFileId = localId;
                    yield return item;
                }
            }
        }


        private IEnumerable<AuditResultItem> ScanPrefabReferenceDetails(string prefabPath, UnityEngine.Object target)
        {
            ProgressText = $"正在加载 Prefab：{prefabPath}";
            if (!PrefabAssetScope.TryOpen(prefabPath, ScanReport, out PrefabAssetScope scope))
            {
                yield break;
            }

            using (scope)
            {
                GameObject root = scope.Root;
                Component[] components = root.GetComponentsInChildren<Component>(true);
                for (int componentIndex = 0; componentIndex < components.Length; componentIndex++)
                {
                    if (IsCancellationRequested) yield break;
                    Component component = components[componentIndex];
                    if (component == null) continue;
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查 Prefab 引用 {componentIndex + 1}/{components.Length}：{prefabPath}");

                    foreach (SerializedReferenceInfo info in AuditScanUtility.FindObjectReferences(component, target))
                    {
                        yield return new AuditResultItem
                        {
                            Id = $"{prefabPath}|{component.GetInstanceID()}|{info.PropertyPath}",
                            Status = AuditResultStatus.Info,
                            ResultType = "Prefab",
                            Name = Path.GetFileName(prefabPath),
                            AssetPath = prefabPath,
                            HierarchyPath = AuditUtility.GetAssetRelativeHierarchyPath(component.transform),
                            ComponentType = component.GetType().Name,
                            PropertyPath = info.PropertyPath,
                            IsDirect = true,
                            Depth = 1,
                            Detail = "精确对象引用"
                        };
                    }
                }
            }
        }


        private IEnumerable<AuditResultItem> ScanLoadedSceneReferences(UnityEngine.Object target, HashSet<string> emitted)
        {
            foreach (Scene scene in Assets.AcceptedScenes())
            {
                if (IsCancellationRequested) yield break;
                if (!scene.IsValid() || !scene.isLoaded) continue;

                ProgressText = $"正在检查已加载场景：{scene.name}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                GameObject[] roots = scene.GetRootGameObjects();
                for (int rootIndex = 0; rootIndex < roots.Length; rootIndex++)
                {
                    if (IsCancellationRequested) yield break;
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查场景根节点 {rootIndex + 1}/{roots.Length}：{scene.name}");
                    Component[] components = roots[rootIndex].GetComponentsInChildren<Component>(true);
                    for (int componentIndex = 0; componentIndex < components.Length; componentIndex++)
                    {
                        if (IsCancellationRequested) yield break;
                        Component component = components[componentIndex];
                        if (component == null) continue;
                        if (ShouldYieldHeartbeat()) yield return YieldHeartbeat($"正在检查场景组件 {componentIndex + 1}/{components.Length}：{scene.name}");

                        foreach (SerializedReferenceInfo info in AuditScanUtility.FindObjectReferences(component, target))
                        {
                            string key = $"{scene.path}|{component.GetInstanceID()}|{info.PropertyPath}";
                            if (!emitted.Add(key)) continue;
                            var item = new AuditResultItem
                            {
                                Id = key,
                                Status = AuditResultStatus.Info,
                                ResultType = "Scene",
                                Name = scene.name,
                                SceneName = scene.name,
                                ScenePath = scene.path,
                                HierarchyPath = AuditUtility.GetAssetRelativeHierarchyPath(component.transform),
                                ComponentType = component.GetType().Name,
                                PropertyPath = info.PropertyPath,
                                IsDirect = true,
                                Depth = 1,
                                Detail = "已加载场景对象引用",
                                Object = component.gameObject
                            };
                            AuditUtility.FillStableIds(item, component.gameObject);
                            yield return item;
                        }
                    }
                }
            }
        }


        private static int FindDependencyDepth(string source, string target, out string chain)
        {
            var queue = new Queue<(string path, int depth, string chain)>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { source };
            queue.Enqueue((source, 0, source));

            while (queue.Count > 0)
            {
                (string current, int depth, string currentChain) = queue.Dequeue();
                string[] dependencies = AssetDatabase.GetDependencies(current, false);
                for (int i = 0; i < dependencies.Length; i++)
                {
                    string dependency = dependencies[i];
                    if (dependency == current || !visited.Add(dependency)) continue;
                    string nextChain = $"{currentChain} → {dependency}";
                    if (string.Equals(dependency, target, StringComparison.OrdinalIgnoreCase))
                    {
                        chain = nextChain;
                        return depth + 1;
                    }
                    queue.Enqueue((dependency, depth + 1, nextChain));
                }
            }

            chain = source;
            return -1;
        }
    }
}
