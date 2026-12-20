using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// 为“一个扫描来源 Prefab 产生多条结果”的页面提供通用汇总视图。
    /// 页面仍负责扫描规则和明细表现，本类只按来源 Prefab 汇总当前筛选结果。
    /// </summary>
    [Serializable]
    internal sealed class PrefabSummaryResultViewDefinition : AuditResultViewDefinition
    {
        [NonSerialized] private Dictionary<string, AuditResultItem> m_summaryItems =
            new Dictionary<string, AuditResultItem>(StringComparer.OrdinalIgnoreCase);

        private AuditMode m_mode;
        private AuditResultViewMode m_viewMode = AuditResultViewMode.Detail;
        private bool m_initialized;
        private bool m_prefabSummaryAvailable;
        private bool m_clearCheckedItemsAfterToolbarChange;
        private bool m_allowMixedPrefabSources;
        private string m_prefabSummaryLabel;
        private string m_summaryResultType;

        public PrefabSummaryResultViewDefinition(
            AuditMode mode,
            bool allowMixedPrefabSources = false,
            string prefabSummaryLabel = "Prefab视图",
            string summaryResultType = "Prefab视图")
        {
            m_mode = mode;
            m_allowMixedPrefabSources = allowMixedPrefabSources;
            m_prefabSummaryLabel = string.IsNullOrEmpty(prefabSummaryLabel)
                ? "Prefab视图"
                : prefabSummaryLabel;
            m_summaryResultType = string.IsNullOrEmpty(summaryResultType)
                ? "Prefab视图"
                : summaryResultType;
        }

        public override AuditResultViewMode ViewMode =>
            m_prefabSummaryAvailable ? m_viewMode : AuditResultViewMode.Detail;

        public override bool IsAggregateView =>
            ViewMode == AuditResultViewMode.PrefabSummary;

        public override bool ClearCheckedItemsOnSearchChange => IsAggregateView;

        public override bool ClearCheckedItemsAfterToolbarChange =>
            m_clearCheckedItemsAfterToolbarChange;

        public override string DisplayUnit => IsAggregateView ? "个 Prefab" : "项";

        public override void SetResult(AuditResultSet resultSet, bool resultChanged)
        {
            if (resultChanged)
            {
                GetSummaryItems().Clear();
            }

            IReadOnlyList<AuditResultItem> items = resultSet?.Items;
            m_prefabSummaryAvailable = items != null && items.Count > 0 &&
                                       (m_allowMixedPrefabSources
                                           ? items.Any(HasPrefabSource)
                                           : items.All(HasPrefabSource));

            if (m_initialized && !resultChanged) return;

            m_viewMode = resultSet != null && resultSet.ViewModeSpecified
                ? resultSet.ViewMode
                : AuditEditorPrefs.GetEnum(AuditEditorPrefs.Scope(m_mode),
                    "ResultViewMode", AuditResultViewMode.Detail);
            m_initialized = true;
        }

        public override bool TrySetViewMode(AuditResultViewMode viewMode)
        {
            if (viewMode != AuditResultViewMode.Detail &&
                viewMode != AuditResultViewMode.PrefabSummary)
            {
                return false;
            }

            if (viewMode == AuditResultViewMode.PrefabSummary && !m_prefabSummaryAvailable)
            {
                return false;
            }

            if (viewMode == m_viewMode) return true;

            m_viewMode = viewMode;
            AuditEditorPrefs.SetEnum(AuditEditorPrefs.Scope(m_mode),
                "ResultViewMode", m_viewMode);
            return true;
        }

        public override bool DrawToolbar(AuditResultSet resultSet, int filteredCount)
        {
            m_clearCheckedItemsAfterToolbarChange = false;
            if (!m_prefabSummaryAvailable) return false;

            EditorGUILayout.LabelField("视图", GUILayout.Width(30f));
            AuditResultViewMode newViewMode = (AuditResultViewMode)EditorGUILayout.Popup(
                (int)m_viewMode, new[] { "明细视图", m_prefabSummaryLabel },
                EditorStyles.toolbarPopup,
                GUILayout.Width(m_allowMixedPrefabSources ? 148f : 108f));
            if (newViewMode == m_viewMode) return false;

            if (!TrySetViewMode(newViewMode)) return false;
            m_clearCheckedItemsAfterToolbarChange = true;
            return true;
        }

        public override IEnumerable<AuditResultItem> BuildDisplayItems(
            IReadOnlyList<AuditResultItem> detailItems)
        {
            if (!IsAggregateView) return detailItems;

            return detailItems
                .Where(HasPrefabSource)
                .GroupBy(GetPrefabGroupKey, StringComparer.OrdinalIgnoreCase)
                .Select(group => GetOrUpdateSummaryItem(group.Key, group.ToList()));
        }

        public override IEnumerable<AuditResultItem> GetSnapshotSourceItems(
            IReadOnlyList<AuditResultItem> detailItems,
            IReadOnlyList<AuditResultItem> displayItems)
        {
            return IsAggregateView ? detailItems : displayItems;
        }

        public override IEnumerable<AuditResultItem> GetCheckedDetailItems(
            IReadOnlyList<AuditResultItem> checkedDisplayItems,
            IReadOnlyList<AuditResultItem> filteredDetailItems)
        {
            if (!IsAggregateView) return null;

            var checkedPrefabKeys = new HashSet<string>(
                checkedDisplayItems.Select(GetPrefabGroupKey),
                StringComparer.OrdinalIgnoreCase);
            return filteredDetailItems.Where(item =>
                checkedPrefabKeys.Contains(GetPrefabGroupKey(item)));
        }

        public override bool TryBuildColumns(ICollection<AuditResultColumnDefinition> columns)
        {
            if (!IsAggregateView) return false;

            columns.Add(Column("Prefab资源名", 0.44f, item => item.Name,
                BuildSummaryTooltip, AuditUtility.Ping));
            columns.Add(Column("命中数量", 0.14f, item => item.Count.ToString(),
                BuildSummaryTooltip));
            columns.Add(Column("问题概览", 0.42f, item => item.MatchedRule,
                BuildSummaryTooltip));
            return true;
        }

        public override bool TryBuildCsvContent(AuditResultSet resultSet, out string content)
        {
            if (resultSet.ViewMode != AuditResultViewMode.PrefabSummary)
            {
                content = null;
                return false;
            }

            var builder = new StringBuilder();
            builder.Append("Prefab资源名,Prefab路径,Prefab GUID,命中数量,最高级别,问题概览\r\n");
            for (int i = 0; i < resultSet.Items.Count; i++)
            {
                AuditResultItem item = resultSet.Items[i];
                builder.Append(AuditUtility.EscapeCsv(item.Name)).Append(',')
                    .Append(AuditUtility.EscapeCsv(item.AssetPath)).Append(',')
                    .Append(AuditUtility.EscapeCsv(item.Guid)).Append(',')
                    .Append(item.Count).Append(',')
                    .Append(AuditUtility.EscapeCsv(GetStatusText(item.Status))).Append(',')
                    .Append(AuditUtility.EscapeCsv(item.MatchedRule)).Append("\r\n");
            }

            content = builder.ToString();
            return true;
        }

        public override bool TryBuildTextBody(
            AuditResultSet resultSet,
            AuditTextExportMode exportMode,
            out string content)
        {
            if (resultSet.ViewMode != AuditResultViewMode.PrefabSummary)
            {
                content = null;
                return false;
            }

            var builder = new StringBuilder();
            if (exportMode == AuditTextExportMode.Detailed)
            {
                AppendDetailedText(builder, resultSet);
            }
            else
            {
                AppendBriefText(builder, resultSet);
            }

            content = builder.ToString();
            return true;
        }

        protected override void OnCloned()
        {
            m_summaryItems =
                new Dictionary<string, AuditResultItem>(StringComparer.OrdinalIgnoreCase);
        }

        private AuditResultItem GetOrUpdateSummaryItem(
            string key,
            IReadOnlyList<AuditResultItem> items)
        {
            AuditResultItem fresh = CreateSummaryItem(items);
            Dictionary<string, AuditResultItem> summaryItems = GetSummaryItems();
            if (!summaryItems.TryGetValue(key, out AuditResultItem existing))
            {
                summaryItems[key] = fresh;
                return fresh;
            }

            CopySummary(fresh, existing);
            return existing;
        }

        private Dictionary<string, AuditResultItem> GetSummaryItems()
        {
            if (m_summaryItems == null)
            {
                m_summaryItems =
                    new Dictionary<string, AuditResultItem>(StringComparer.OrdinalIgnoreCase);
            }

            return m_summaryItems;
        }

        private AuditResultItem CreateSummaryItem(IReadOnlyList<AuditResultItem> items)
        {
            AuditResultItem first = items.First(item => item != null);
            string assetPath = NormalizeAssetPath(first.AssetPath);
            List<AuditResultItem> validItems = items.Where(item => item != null).ToList();
            List<AuditCountEntry> typeCounts = items
                .Where(item => item != null)
                .GroupBy(item => string.IsNullOrEmpty(item.ResultType) ? "未分类" : item.ResultType)
                .Select(group => new AuditCountEntry
                {
                    Name = group.Key,
                    Count = group.Sum(item => Math.Max(1, item.Count))
                })
                .OrderByDescending(entry => entry.Count)
                .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var summary = new AuditResultItem
            {
                Id = "PrefabSummary|" + GetPrefabGroupKey(first),
                Status = GetHighestStatus(items),
                ResultType = m_summaryResultType,
                Name = Path.GetFileName(assetPath),
                AssetPath = assetPath,
                Guid = AssetDatabase.AssetPathToGUID(assetPath),
                Count = validItems
                    .Sum(item => Math.Max(1, item.Count)),
                ComponentCounts = typeCounts,
                IsDirect = validItems.Any(item => item.IsDirect),
                Depth = validItems.Where(item => item.Depth > 0)
                    .Select(item => item.Depth)
                    .DefaultIfEmpty(0)
                    .Min(),
                DependencyPath = BuildDependencyPathSummary(validItems)
            };
            summary.MatchedRule = BuildOverview(typeCounts);
            summary.Detail = BuildSummaryTooltip(summary, validItems);
            return summary;
        }

        private static void CopySummary(AuditResultItem source, AuditResultItem target)
        {
            target.Id = source.Id;
            target.Status = source.Status;
            target.ResultType = source.ResultType;
            target.Name = source.Name;
            target.AssetPath = source.AssetPath;
            target.Guid = source.Guid;
            target.Count = source.Count;
            target.ComponentCounts = source.ComponentCounts;
            target.MatchedRule = source.MatchedRule;
            target.Detail = source.Detail;
            target.IsDirect = source.IsDirect;
            target.Depth = source.Depth;
            target.DependencyPath = source.DependencyPath;
        }

        private static string BuildOverview(IReadOnlyList<AuditCountEntry> counts)
        {
            if (counts == null || counts.Count == 0) return "无分类";

            const int maxVisibleTypes = 3;
            string overview = string.Join("；", counts.Take(maxVisibleTypes)
                .Select(entry => $"{entry.Name} {entry.Count}"));
            if (counts.Count > maxVisibleTypes)
            {
                overview += $"；另有 {counts.Count - maxVisibleTypes} 类";
            }

            return overview;
        }

        private static string BuildSummaryTooltip(AuditResultItem item)
        {
            if (item == null) return string.Empty;
            if (!string.IsNullOrEmpty(item.Detail) &&
                !string.IsNullOrEmpty(item.Id) &&
                item.Id.StartsWith("PrefabSummary|", StringComparison.Ordinal))
            {
                return item.Detail;
            }

            return BuildSummaryTooltip(item, null);
        }

        private static string BuildSummaryTooltip(
            AuditResultItem item,
            IReadOnlyList<AuditResultItem> detailItems)
        {
            var lines = new List<string>
            {
                "Prefab路径：" + (item.AssetPath ?? string.Empty),
                "命中数量：" + item.Count,
                "最高级别：" + GetStatusText(item.Status),
                "问题统计："
            };
            if (item.ComponentCounts != null && item.ComponentCounts.Count > 0)
            {
                for (int i = 0; i < item.ComponentCounts.Count; i++)
                {
                    AuditCountEntry entry = item.ComponentCounts[i];
                    lines.Add($"• {entry.Name}：{entry.Count}");
                }
            }
            else
            {
                lines.Add("• 无分类");
            }

            if (detailItems != null && detailItems.Count > 0)
            {
                List<AuditResultItem> dependencyItems = detailItems
                    .Where(detail => detail.Depth > 0)
                    .ToList();
                if (dependencyItems.Count > 0)
                {
                    int directCount = dependencyItems.Count(detail => detail.IsDirect);
                    int indirectCount = dependencyItems.Count - directCount;
                    lines.Add($"依赖关系：直接 {directCount}，间接 {indirectCount}");

                    List<int> depths = dependencyItems.Where(detail => detail.Depth > 0)
                        .Select(detail => detail.Depth)
                        .ToList();
                    if (depths.Count > 0)
                    {
                        lines.Add(depths.Min() == depths.Max()
                            ? $"依赖深度：{depths.Min()}"
                            : $"依赖深度：{depths.Min()}～{depths.Max()}");
                    }
                }

                AppendEvidenceLines(lines, "依赖链", detailItems
                    .Select(detail => detail.DependencyPath)
                    .Where(value => !string.IsNullOrEmpty(value)));
                AppendEvidenceLines(lines, "物体路径", detailItems
                    .Select(AuditUtility.GetItemHierarchyPath)
                    .Where(value => !string.IsNullOrEmpty(value)));
                AppendEvidenceLines(lines, "组件/属性", detailItems
                    .Where(detail => !string.IsNullOrEmpty(detail.ComponentType))
                    .Select(detail => string.IsNullOrEmpty(detail.PropertyPath)
                        ? detail.ComponentType
                        : $"{detail.ComponentType}.{detail.PropertyPath}"));
            }

            return string.Join("\n", lines);
        }

        private static void AppendEvidenceLines(
            ICollection<string> lines,
            string title,
            IEnumerable<string> values)
        {
            List<string> distinctValues = values
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (distinctValues.Count == 0) return;

            const int maxVisible = 6;
            lines.Add(title + "：");
            for (int i = 0; i < Math.Min(maxVisible, distinctValues.Count); i++)
            {
                lines.Add("• " + distinctValues[i]);
            }
            if (distinctValues.Count > maxVisible)
            {
                lines.Add($"• 另有 {distinctValues.Count - maxVisible} 项，请查看详细导出");
            }
        }

        private static string BuildDependencyPathSummary(
            IEnumerable<AuditResultItem> items)
        {
            List<string> paths = items
                .Select(item => item.DependencyPath)
                .Where(path => !string.IsNullOrEmpty(path))
                .Distinct(StringComparer.Ordinal)
                .Take(6)
                .ToList();
            return string.Join(" || ", paths);
        }

        private static void AppendBriefText(StringBuilder builder, AuditResultSet resultSet)
        {
            for (int i = 0; i < resultSet.Items.Count; i++)
            {
                AuditResultItem item = resultSet.Items[i];
                builder.Append(i + 1).Append(". ")
                    .Append(item.AssetPath ?? item.Name ?? string.Empty)
                    .Append(" | 命中 ").Append(item.Count)
                    .Append(" | ").Append(item.MatchedRule ?? string.Empty)
                    .AppendLine();
            }
        }

        private static void AppendDetailedText(StringBuilder builder, AuditResultSet resultSet)
        {
            var detailsByPrefab =
                new Dictionary<string, List<AuditResultItem>>(StringComparer.OrdinalIgnoreCase);
            if (resultSet.TextDetailItems != null)
            {
                for (int i = 0; i < resultSet.TextDetailItems.Count; i++)
                {
                    AuditResultItem detail = resultSet.TextDetailItems[i];
                    if (detail == null || !HasPrefabSource(detail)) continue;
                    string key = GetPrefabGroupKey(detail);
                    if (!detailsByPrefab.TryGetValue(key, out List<AuditResultItem> details))
                    {
                        details = new List<AuditResultItem>();
                        detailsByPrefab[key] = details;
                    }
                    details.Add(detail);
                }
            }

            for (int i = 0; i < resultSet.Items.Count; i++)
            {
                AuditResultItem summary = resultSet.Items[i];
                builder.Append('[').Append(i + 1).AppendLine("]");
                AuditUtility.AppendTextField(builder, "Prefab资源名", summary.Name);
                AuditUtility.AppendTextField(builder, "Prefab路径", summary.AssetPath);
                AuditUtility.AppendTextField(builder, "命中数量", summary.Count.ToString());
                AuditUtility.AppendTextField(builder, "问题概览", summary.MatchedRule);

                string key = GetPrefabGroupKey(summary);
                if (detailsByPrefab.TryGetValue(key, out List<AuditResultItem> details))
                {
                    for (int detailIndex = 0; detailIndex < details.Count; detailIndex++)
                    {
                        AuditResultItem detail = details[detailIndex];
                        builder.Append("  - ")
                            .Append(detail.ResultType ?? string.Empty);
                        string hierarchyPath = AuditUtility.GetItemHierarchyPath(detail);
                        if (!string.IsNullOrEmpty(hierarchyPath))
                        {
                            builder.Append(" | 物体路径：").Append(hierarchyPath);
                        }
                        if (!string.IsNullOrEmpty(detail.ComponentType))
                        {
                            builder.Append(" | ").Append(detail.ComponentType);
                            if (!string.IsNullOrEmpty(detail.PropertyPath))
                            {
                                builder.Append('.').Append(detail.PropertyPath);
                            }
                        }
                        if (!string.IsNullOrEmpty(detail.DependencyPath))
                        {
                            builder.Append(" | 依赖链：").Append(detail.DependencyPath);
                        }
                        if (!string.IsNullOrEmpty(detail.Detail))
                        {
                            builder.Append(" | ").Append(detail.Detail);
                        }
                        builder.AppendLine();
                    }
                }

                builder.AppendLine();
            }
        }

        private static AuditResultStatus GetHighestStatus(IEnumerable<AuditResultItem> items)
        {
            AuditResultStatus status = AuditResultStatus.Info;
            foreach (AuditResultItem item in items)
            {
                if (item == null) continue;
                if (item.Status == AuditResultStatus.Error) return AuditResultStatus.Error;
                if (item.Status == AuditResultStatus.Warning) status = AuditResultStatus.Warning;
            }

            return status;
        }

        private static bool HasPrefabSource(AuditResultItem item)
        {
            string path = NormalizeAssetPath(item?.AssetPath);
            return path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetPrefabGroupKey(AuditResultItem item)
        {
            string assetPath = NormalizeAssetPath(item?.AssetPath);
            string guid = string.IsNullOrEmpty(assetPath)
                ? string.Empty
                : AssetDatabase.AssetPathToGUID(assetPath);
            return !string.IsNullOrEmpty(guid) ? guid : assetPath;
        }

        private static string NormalizeAssetPath(string path)
        {
            return string.IsNullOrWhiteSpace(path)
                ? string.Empty
                : path.Trim().Replace('\\', '/');
        }

        private static AuditResultColumnDefinition Column(
            string title,
            float weight,
            Func<AuditResultItem, string> getter,
            Func<AuditResultItem, string> tooltipGetter = null,
            Action<AuditResultItem> clickAction = null)
        {
            return new AuditResultColumnDefinition
            {
                Title = title,
                Weight = weight,
                Getter = getter,
                TooltipGetter = tooltipGetter,
                ClickAction = clickAction
            };
        }

        private static string GetStatusText(AuditResultStatus status)
        {
            switch (status)
            {
                case AuditResultStatus.Error: return "错误";
                case AuditResultStatus.Warning: return "警告";
                default: return "信息";
            }
        }
    }
}
