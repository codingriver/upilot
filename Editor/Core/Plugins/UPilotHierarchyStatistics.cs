// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal sealed class HierarchyStatistics
    {
        internal int GameObjectCount { get; private set; }
        internal int ActiveGameObjectCount { get; private set; }
        internal int InactiveGameObjectCount { get; private set; }
        internal int ComponentCount { get; private set; }
        internal int MissingScriptCount { get; private set; }
        internal int MaxDepth { get; private set; }
        internal Dictionary<string, int> ComponentTypeCounts { get; } = new Dictionary<string, int>();

        internal void IncludeGameObject(bool activeInHierarchy, int depth)
        {
            GameObjectCount++;
            if (activeInHierarchy)
            {
                ActiveGameObjectCount++;
            }
            else
            {
                InactiveGameObjectCount++;
            }

            MaxDepth = Mathf.Max(MaxDepth, depth);
        }

        internal void IncludeComponent(Component component)
        {
            if (component == null)
            {
                return;
            }

            ComponentCount++;
            Type componentType = component.GetType();
            string typeName = string.IsNullOrEmpty(componentType.FullName)
                ? componentType.Name
                : componentType.FullName;
            IncrementComponentType(typeName, 1);
        }

        internal void IncludeMissingScripts(int count)
        {
            MissingScriptCount += count;
        }

        internal void Merge(HierarchyStatistics other)
        {
            GameObjectCount += other.GameObjectCount;
            ActiveGameObjectCount += other.ActiveGameObjectCount;
            InactiveGameObjectCount += other.InactiveGameObjectCount;
            ComponentCount += other.ComponentCount;
            MissingScriptCount += other.MissingScriptCount;
            MaxDepth = Mathf.Max(MaxDepth, other.MaxDepth);

            foreach (KeyValuePair<string, int> pair in other.ComponentTypeCounts)
            {
                IncrementComponentType(pair.Key, pair.Value);
            }
        }

        private void IncrementComponentType(string typeName, int count)
        {
            ComponentTypeCounts.TryGetValue(typeName, out int currentCount);
            ComponentTypeCounts[typeName] = currentCount + count;
        }
    }

    internal sealed class HierarchyStatisticsGroup
    {
        internal HierarchyStatisticsGroup(GameObject root, HierarchyStatistics statistics)
        {
            Root = root;
            Statistics = statistics;
        }

        internal GameObject Root { get; }
        internal HierarchyStatistics Statistics { get; }
    }

    internal sealed class HierarchyStatisticsReport
    {
        internal HierarchyStatisticsReport(
            int selectedObjectCount,
            int activeSelectedObjectCount,
            int selectedMaxDepth,
            IReadOnlyList<HierarchyStatisticsGroup> groups,
            HierarchyStatistics summary)
        {
            SelectedObjectCount = selectedObjectCount;
            ActiveSelectedObjectCount = activeSelectedObjectCount;
            SelectedMaxDepth = selectedMaxDepth;
            Groups = groups;
            Summary = summary;
        }

        internal int SelectedObjectCount { get; }
        internal int ActiveSelectedObjectCount { get; }
        internal int InactiveSelectedObjectCount => SelectedObjectCount - ActiveSelectedObjectCount;
        internal int SelectedMaxDepth { get; }
        internal int RootCount => Groups.Count;
        internal IReadOnlyList<HierarchyStatisticsGroup> Groups { get; }
        internal HierarchyStatistics Summary { get; }
    }

    /// <summary>
    /// 计算选中对象子树的结构统计。遍历采用显式栈，避免深层级导致调用栈溢出。
    /// </summary>
    internal static class HierarchyStatisticsCalculator
    {
        internal static HierarchyStatisticsReport Calculate(IReadOnlyList<GameObject> selectedObjects, UPilotHierarchyBudget budget = null)
        {
            budget = budget ?? new UPilotHierarchyBudget();
            List<GameObject> validSelection = HierarchySelectionUtility.FilterValidSceneObjects(selectedObjects, budget);
            // 直接选中的激活数量与子树统计分开计算，不能从统计根或子树汇总推导。
            int activeSelectedObjectCount = validSelection.Count(gameObject => gameObject.activeInHierarchy);
            var selectedIds = new HashSet<ulong>(validSelection.Select(gameObject => UPilotEntityIds.ToWireId(gameObject)));
            int selectedMaxDepth = 0;
            List<GameObject> roots = GetStatisticsRoots(validSelection, budget);
            var groups = new List<HierarchyStatisticsGroup>(roots.Count);
            var summary = new HierarchyStatistics();
            var componentBuffer = new List<Component>();

            foreach (GameObject root in roots)
            {
                if (!budget.CheckTime()) break;
                HierarchyStatistics statistics = CalculateSubtree(
                    root, selectedIds, budget, componentBuffer, out int subtreeSelectedMaxDepth);
                selectedMaxDepth = Mathf.Max(selectedMaxDepth, subtreeSelectedMaxDepth);
                groups.Add(new HierarchyStatisticsGroup(root, statistics));
                summary.Merge(statistics);
            }

            return new HierarchyStatisticsReport(
                validSelection.Count, activeSelectedObjectCount, selectedMaxDepth, groups, summary);
        }

        internal static List<GameObject> GetStatisticsRoots(IReadOnlyList<GameObject> selectedObjects, UPilotHierarchyBudget budget = null)
        {
            budget = budget ?? new UPilotHierarchyBudget();
            List<GameObject> validSelection = HierarchySelectionUtility.FilterValidSceneObjects(selectedObjects, budget);
            var selectedIds = new HashSet<ulong>(validSelection.Select(item => UPilotEntityIds.ToWireId(item)));
            var roots = new List<GameObject>(validSelection.Count);

            foreach (GameObject selectedObject in validSelection)
            {
                if (!budget.CheckTime()) break;
                bool hasSelectedAncestor = false;
                Transform ancestor = selectedObject.transform.parent;
                while (ancestor != null)
                {
                    if (!budget.CheckTime()) break;
                    if (selectedIds.Contains(UPilotEntityIds.ToWireId(ancestor.gameObject)))
                    {
                        hasSelectedAncestor = true;
                        break;
                    }

                    ancestor = ancestor.parent;
                }

                if (!hasSelectedAncestor)
                {
                    roots.Add(selectedObject);
                }
            }

            return roots;
        }

        private static HierarchyStatistics CalculateSubtree(
            GameObject root,
            HashSet<ulong> selectedIds,
            UPilotHierarchyBudget budget,
            List<Component> componentBuffer,
            out int selectedMaxDepth)
        {
            var statistics = new HierarchyStatistics();
            selectedMaxDepth = 0;
            foreach (var item in UPilotHierarchyTraversal.Visit(root, budget))
            {
                GameObject gameObject = item.Transform.gameObject;
                // 两种最大层级使用同一基准：统计根为第 1 层，中间未选中的节点也占层级。
                if (selectedIds.Contains(UPilotEntityIds.ToWireId(gameObject)))
                {
                    selectedMaxDepth = Mathf.Max(selectedMaxDepth, item.Depth);
                }

                statistics.IncludeGameObject(gameObject.activeInHierarchy, item.Depth);
                if (!budget.CheckTime()) break;
                statistics.IncludeMissingScripts(GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(gameObject));
                if (!budget.CheckTime()) break;

                componentBuffer.Clear();
                gameObject.GetComponents(componentBuffer);
                foreach (Component component in componentBuffer)
                {
                    if (!budget.CheckTime()) break;
                    statistics.IncludeComponent(component);
                }
            }

            return statistics;
        }
    }

    internal static class HierarchyStatisticsFormatter
    {
        internal static string FormatSummary(HierarchyStatisticsReport report, UPilotHierarchyBudget budget = null)
        {
            budget = budget ?? new UPilotHierarchyBudget();
            HierarchyStatistics statistics = report.Summary;
            var builder = new StringBuilder();
            builder.Append("统计汇总")
                .Append(" | 直接选中数：").Append(report.SelectedObjectCount)
                .Append(" （激活：").Append(report.ActiveSelectedObjectCount)
                .Append(" | 非激活：").Append(report.InactiveSelectedObjectCount)
                .Append(" | 最大层级：").Append(report.SelectedMaxDepth).Append('）')
                .Append(" | 物体总数（含子物体）：").Append(statistics.GameObjectCount)
                .Append(" （激活：").Append(statistics.ActiveGameObjectCount)
                .Append(" | 非激活：").Append(statistics.InactiveGameObjectCount)
                .Append(" | 最大层级：").Append(statistics.MaxDepth).Append('）')
                .Append(" | 丢失组件（脚本）：").Append(statistics.MissingScriptCount)
                .AppendLine();
            builder.AppendLine("统计根数量：" + report.RootCount);
            builder.AppendLine("有效组件数：" + statistics.ComponentCount);
            // Scalar counts already captured during traversal remain useful after its deadline.
            int localBytes = Encoding.UTF8.GetByteCount(builder.ToString());
            AppendComponentTypeCounts(builder, statistics, budget, ref localBytes);
            return builder.ToString().TrimEnd();
        }

        internal static string FormatGroup(HierarchyStatisticsGroup group, UPilotHierarchyBudget budget = null)
        {
            budget = budget ?? new UPilotHierarchyBudget();
            var builder = new StringBuilder();
            int localBytes = 0;
            if (!AppendBounded(builder, "统计分组" + Environment.NewLine, budget, ref localBytes)) return "";
            var path = HierarchyPathUtility.GetScenePath(group.Root, budget);
            if (!AppendBounded(builder, "根路径：" + path + Environment.NewLine, budget, ref localBytes)) return builder.ToString().TrimEnd();
            AppendStatistics(builder, group.Statistics, budget, ref localBytes);
            return builder.ToString().TrimEnd();
        }

        private static void AppendStatistics(StringBuilder builder, HierarchyStatistics statistics,
            UPilotHierarchyBudget budget, ref int localBytes)
        {
            var counts = "物体总数：" + statistics.GameObjectCount + Environment.NewLine
                + "激活物体：" + statistics.ActiveGameObjectCount + Environment.NewLine
                + "非激活物体：" + statistics.InactiveGameObjectCount + Environment.NewLine
                + "有效组件数：" + statistics.ComponentCount + Environment.NewLine
                + "丢失脚本数：" + statistics.MissingScriptCount + Environment.NewLine
                + "最大层级：" + statistics.MaxDepth + Environment.NewLine;
            if (AppendBounded(builder, counts, budget, ref localBytes))
                AppendComponentTypeCounts(builder, statistics, budget, ref localBytes);
        }

        private static void AppendComponentTypeCounts(StringBuilder builder, HierarchyStatistics statistics,
            UPilotHierarchyBudget budget, ref int localBytes)
        {
            if (!AppendBounded(builder, "组件类型分布：" + Environment.NewLine, budget, ref localBytes)) return;
            if (statistics.ComponentTypeCounts.Count == 0)
            {
                AppendBounded(builder, "  （无）", budget, ref localBytes);
                return;
            }
            bool first = true;
            foreach (KeyValuePair<string, int> pair in statistics.ComponentTypeCounts
                         .OrderByDescending(item => item.Value)
                         .ThenBy(item => item.Key, StringComparer.Ordinal))
            {
                if (!budget.CheckTime()) break;
                if (pair.Key.Length > budget.RemainingPayloadBytes - localBytes)
                {
                    budget.Truncate("text_budget");
                    break;
                }
                var line = (first ? "" : Environment.NewLine) + "  " + pair.Key + "：" + pair.Value;
                if (!AppendBounded(builder, line, budget, ref localBytes)) break;
                first = false;
            }
        }

        // Formatting uses a temporary builder. Only the caller's final Append consumes the shared bytes.
        private static bool AppendBounded(StringBuilder builder, string text, UPilotHierarchyBudget budget, ref int localBytes)
        {
            if (!budget.CheckTime()) return false;
            int remaining = budget.RemainingPayloadBytes - localBytes;
            if (text.Length > remaining)
            {
                budget.Truncate("text_budget");
                return false;
            }
            int bytes = Encoding.UTF8.GetByteCount(text);
            if (bytes > remaining)
            {
                budget.Truncate("text_budget");
                return false;
            }
            builder.Append(text);
            localBytes += bytes;
            return true;
        }
    }
}
