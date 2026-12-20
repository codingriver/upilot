using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class PrefabDependencyHealthScanner : AuditScanner
    {

        private string m_folder = "Assets";
        private int m_highFanIn = 10;
        private int m_highFanOut = 10;
        private bool m_reportRoots;
        private bool m_reportLeaves;
        private bool m_reportIsolated = true;

        internal PrefabDependencyHealthScanner(AuditRequest request, AuditResultSet result) : base(request, result)
        {
            m_folder = request.folder;
            m_highFanIn = request.highFanIn;
            m_highFanOut = request.highFanOut;
            m_reportRoots = request.reportRoots;
            m_reportLeaves = request.reportLeaves;
            m_reportIsolated = request.reportIsolated;
        }
        internal override IEnumerable<AuditResultItem> Scan()
        {
            ProgressText = $"正在收集 Prefab：{m_folder}";
            yield return YieldHeartbeat(ProgressText, 0f);
            List<string> prefabs = Assets.FindAssetPaths(m_folder, "t:Prefab")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var scope = new HashSet<string>(prefabs, StringComparer.OrdinalIgnoreCase);
            var graph = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < prefabs.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                string source = prefabs[i];
                var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string[] directDependencies = AssetDatabase.GetDependencies(source, false);
                for (int dependencyIndex = 0; dependencyIndex < directDependencies.Length; dependencyIndex++)
                {
                    string dependency = directDependencies[dependencyIndex];
                    if (string.Equals(dependency, source, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!dependency.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) continue;
                    if (scope.Contains(dependency)) dependencies.Add(dependency);
                }
                graph[source] = dependencies;

                Progress = prefabs.Count == 0 ? 0.6f : (i + 1f) / prefabs.Count * 0.6f;
                ProgressText = $"正在建立依赖图 {i + 1}/{prefabs.Count}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
            }

            PrefabDependencyGraphAnalysis analysis = null;
            foreach (bool heartbeat in PrefabDependencyGraphAnalyzer.AnalyzeIncrementally(graph, value => analysis = value))
            {
                if (IsCancellationRequested) yield break;
                yield return YieldHeartbeat("正在分析 Prefab 依赖图", 0.6f);
            }
            for (int cycleIndex = 0; cycleIndex < analysis.Cycles.Count; cycleIndex++)
            {
                List<string> cycle = analysis.Cycles[cycleIndex];
                cycle.Sort(StringComparer.OrdinalIgnoreCase);
                string chain = string.Join(" ↔ ", cycle.Select(Path.GetFileNameWithoutExtension));
                yield return CreateItem(cycle[0], AuditResultStatus.Error, "循环依赖", cycle.Count,
                    chain,
                    $"发现 {cycle.Count} 个 Prefab 构成强连通依赖环");
            }

            for (int i = 0; i < prefabs.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                string path = prefabs[i];
                int fanIn = analysis.Incoming[path];
                int fanOut = analysis.Graph[path].Count;
                bool isolated = fanIn == 0 && fanOut == 0;

                if (fanIn >= m_highFanIn)
                {
                    yield return CreateItem(path, AuditResultStatus.Warning, "高扇入", fanIn, string.Empty,
                        $"目录内有 {fanIn} 个 Prefab 直接依赖该 Prefab");
                }
                if (fanOut >= m_highFanOut)
                {
                    yield return CreateItem(path, AuditResultStatus.Warning, "高扇出", fanOut,
                        string.Join(" → ", analysis.Graph[path]
                            .OrderBy(dependency => dependency, StringComparer.OrdinalIgnoreCase)
                            .Select(Path.GetFileNameWithoutExtension)),
                        $"直接依赖 {fanOut} 个目录内 Prefab");
                }
                if (isolated && m_reportIsolated)
                {
                    yield return CreateItem(path, AuditResultStatus.Warning, "孤立节点", 0, string.Empty,
                        "目录内没有 Prefab 依赖它，它也不依赖其他 Prefab");
                }
                else
                {
                    if (m_reportRoots && fanIn == 0)
                    {
                        yield return CreateItem(path, AuditResultStatus.Info, "根节点", fanOut, string.Empty,
                            $"入度 0，出度 {fanOut}");
                    }
                    if (m_reportLeaves && fanOut == 0)
                    {
                        yield return CreateItem(path, AuditResultStatus.Info, "叶子节点", fanIn, string.Empty,
                            $"入度 {fanIn}，出度 0");
                    }
                }

                Progress = prefabs.Count == 0 ? 1f : 0.6f + (i + 1f) / prefabs.Count * 0.4f;
                ProgressText = $"正在评估依赖图 {i + 1}/{prefabs.Count}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
            }
        }


        private static AuditResultItem CreateItem(string path, AuditResultStatus status, string resultType,
            int count, string dependencyPath, string detail)
        {
            return new AuditResultItem
            {
                Id = $"{resultType}|{path}|{dependencyPath}",
                Status = status,
                ResultType = resultType,
                Name = Path.GetFileNameWithoutExtension(path),
                AssetPath = path,
                DependencyPath = dependencyPath,
                Count = count,
                Detail = detail
            };
        }
    }
}
