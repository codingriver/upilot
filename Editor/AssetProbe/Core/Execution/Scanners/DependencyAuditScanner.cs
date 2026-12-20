using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class DependencyAuditScanner : AuditScanner
    {

        private UnityEngine.Object m_target;
        private bool m_filterScripts = true;
        private bool m_filterCode = true;
        private bool m_includePackages = false;
        private int m_maxDepth;
        private DependencyScanStrategy m_scanStrategy = DependencyScanStrategy.Hybrid;
        private bool m_strategyOverridden;
        private DependencyGuidIndexBuildHandle m_progressIndexHandle;
        private bool m_progressIndexReady;
        private string m_progressFallbackContext;

        internal DependencyAuditScanner(AuditRequest request, AuditResultSet result) : base(request, result)
        {
            m_includePackages = request.includePackages;
            m_filterScripts = request.filterScripts;
            m_filterCode = request.filterCode;
            m_maxDepth = request.maxDepth;
            m_target = ResolveTarget(request);
            m_scanStrategy = (DependencyScanStrategy)Enum.Parse(typeof(DependencyScanStrategy), request.strategy);
        }
        internal override IEnumerable<AuditResultItem> Scan()
        {
            string targetPath = AssetDatabase.GetAssetPath(m_target);
            ScanReport.RegisterCandidate(targetPath);
            if (m_scanStrategy == DependencyScanStrategy.UnityAssetDatabase)
            {
                SetDependencyScanMetadata(m_scanStrategy);
                foreach (AuditResultItem item in ScanGraph(targetPath, null)) yield return item;
                yield break;
            }

            DependencyGuidIndexBuildHandle handle = AcquireIndex("Assets", m_includePackages);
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
                foreach (AuditResultItem item in ScanGraph(targetPath, null)) yield return item;
                yield break;
            }

            DependencyGuidIndexSnapshot snapshot = handle.Task.Result;
            DependencyGuidIndexService.EnsureCurrent(snapshot);
            m_progressIndexReady = true;
            SetDependencyScanMetadata(m_scanStrategy, snapshot.VersionId, snapshot.AssetCount, snapshot.ReferenceCount);
            foreach (AuditResultItem item in ScanGraph(targetPath, snapshot)) yield return item;
        }


        private IEnumerable<AuditResultItem> ScanGraph(string targetPath, DependencyGuidIndexSnapshot snapshot)
        {
            if (snapshot != null) DependencyGuidIndexService.EnsureCurrent(snapshot);
            ProgressText = $"正在检查 {targetPath}";
            yield return YieldHeartbeat(ProgressText, snapshot == null ? 0f : 0.35f);

            if (Mode == AuditMode.DirectDependency)
            {
                List<string> dependencies = GetDirectDependencies(targetPath, snapshot);
                for (int i = 0; i < dependencies.Count; i++)
                {
                    if (IsCancellationRequested) yield break;
                    if (snapshot != null) DependencyGuidIndexService.EnsureCurrent(snapshot);
                    string dependency = dependencies[i];
                    Progress = dependencies.Count == 0 ? 1f : Mathf.Lerp(snapshot == null ? 0f : 0.35f, 1f, (i + 1f) / dependencies.Count);
                    ProgressText = $"正在检查直接依赖 {i + 1}/{dependencies.Count}";
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                    if (dependency == targetPath || !AuditScanUtility.ShouldIncludeAsset(dependency, m_filterScripts, m_filterCode, m_includePackages, Request.rules)) continue;
                    yield return CreateItem(dependency, 1, true, $"{targetPath} → {dependency}");
                }
                yield break;
            }

            var queue = new Queue<(string path, int depth, string chain)>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetPath };
            queue.Enqueue((targetPath, 0, targetPath));
            int processed = 0;

            while (queue.Count > 0)
            {
                if (IsCancellationRequested) yield break;
                if (snapshot != null) DependencyGuidIndexService.EnsureCurrent(snapshot);
                (string current, int depth, string chain) = queue.Dequeue();
                if (m_maxDepth > 0 && depth >= m_maxDepth) continue;

                ProgressText = $"正在展开依赖：{current}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                List<string> dependencies = GetDirectDependencies(current, snapshot);
                for (int i = 0; i < dependencies.Count; i++)
                {
                    if (IsCancellationRequested) yield break;
                    string dependency = dependencies[i];
                    if (dependency == current || !visited.Add(dependency)) continue;

                    int nextDepth = depth + 1;
                    string nextChain = $"{chain} → {dependency}";
                    queue.Enqueue((dependency, nextDepth, nextChain));
                    processed++;
                    ProgressText = $"已发现 {processed} 个依赖";
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();

                    if (!AuditScanUtility.ShouldIncludeAsset(dependency, m_filterScripts, m_filterCode, m_includePackages, Request.rules)) continue;
                    yield return CreateItem(dependency, nextDepth, nextDepth == 1, nextChain);
                }
            }

            Progress = 1f;
        }


        private List<string> GetDirectDependencies(string assetPath, DependencyGuidIndexSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return AssetDatabase.GetDependencies(assetPath, false)
                    .Where(path => !string.Equals(path, assetPath, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            DependencyGuidIndexService.EnsureCurrent(snapshot);

            var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<DependencyReferenceKey> references = snapshot.GetDirectReferences(assetPath);
            for (int i = 0; i < references.Count; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(references[i].Guid);
                if (!string.IsNullOrEmpty(path) && !string.Equals(path, assetPath, StringComparison.OrdinalIgnoreCase))
                {
                    dependencies.Add(path);
                }
            }

            bool sourceTextIndexed = snapshot.TryGetEntry(assetPath, out DependencyGuidIndexEntry entry) &&
                                     entry.SourceTextIndexed;
            bool useUnity = m_scanStrategy == DependencyScanStrategy.Hybrid ||
                            (!sourceTextIndexed && Request.indexSettings.FallbackToUnity);
            if (useUnity)
            {
                string[] unityDependencies = AssetDatabase.GetDependencies(assetPath, false);
                if (m_scanStrategy == DependencyScanStrategy.Hybrid) AddDependencyValidationCount();
                else AddDependencyFallbackCount();
                for (int i = 0; i < unityDependencies.Length; i++)
                {
                    if (!string.Equals(unityDependencies[i], assetPath, StringComparison.OrdinalIgnoreCase))
                    {
                        dependencies.Add(unityDependencies[i]);
                    }
                }
            }

            DependencyGuidIndexService.EnsureCurrent(snapshot);
            return dependencies.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        }


        private static AuditResultItem CreateItem(string path, int depth, bool isDirect, string chain)
        {
            return new AuditResultItem
            {
                Id = AssetDatabase.AssetPathToGUID(path),
                Status = AuditResultStatus.Info,
                ResultType = AuditUtility.GetTypeNameFromPath(path),
                Name = Path.GetFileName(path),
                AssetPath = path,
                Depth = depth,
                IsDirect = isDirect,
                DependencyPath = chain,
                Detail = $"{(isDirect ? "直接依赖" : "间接依赖")}，大小 {AuditUtility.GetFileSizeDescription(path)}"
            };
        }
    }
}
