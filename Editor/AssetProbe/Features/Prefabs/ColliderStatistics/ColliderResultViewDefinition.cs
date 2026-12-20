using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// Prefab Collider 统计页专用的筛选、汇总和结果列定义。
    /// </summary>
    [Serializable]
    public sealed class ColliderResultViewDefinition : AuditResultViewDefinition
    {
        private enum TriggerFilter
        {
            All,
            On,
            Off
        }

        private enum ComponentStateFilter
        {
            All,
            Enabled,
            Disabled
        }

        private enum HierarchyStateFilter
        {
            All,
            Active,
            Inactive
        }

        [NonSerialized] private Dictionary<string, AuditResultItem> m_prefabSummaryItems =
            new Dictionary<string, AuditResultItem>(StringComparer.OrdinalIgnoreCase);

        private TriggerFilter m_triggerFilter = TriggerFilter.All;
        private ComponentStateFilter m_componentStateFilter = ComponentStateFilter.All;
        private HierarchyStateFilter m_hierarchyStateFilter = HierarchyStateFilter.All;
        private AuditResultViewMode m_viewMode = AuditResultViewMode.Detail;
        [SerializeField] private bool m_supportsPrefabSummary = true;
        private bool m_initialized;
        private bool m_clearCheckedItemsAfterToolbarChange;

        public override AuditResultViewMode ViewMode => m_viewMode;

        public override bool ReplacesTypeFilter => true;

        public override bool IsAggregateView => m_viewMode == AuditResultViewMode.PrefabSummary;

        public override bool ClearCheckedItemsOnSearchChange => IsAggregateView;

        public override bool ClearCheckedItemsAfterToolbarChange =>
            m_clearCheckedItemsAfterToolbarChange;

        public override string DisplayUnit => IsAggregateView ? "个 Prefab" : "项";

        internal void SetSupportsPrefabSummary(bool supportsPrefabSummary)
        {
            m_supportsPrefabSummary = supportsPrefabSummary;
            if (!m_supportsPrefabSummary)
            {
                m_viewMode = AuditResultViewMode.Detail;
            }
        }

        public override void SetResult(AuditResultSet resultSet, bool resultChanged)
        {
            if (resultChanged)
            {
                GetPrefabSummaryItems().Clear();
            }

            if (m_initialized && !resultChanged) return;

            m_viewMode = resultSet != null && resultSet.ViewModeSpecified
                ? resultSet.ViewMode
                : AuditEditorPrefs.GetEnum(AuditEditorPrefs.Scope(AuditMode.PrefabColliderStatistics),
                    "ResultViewMode", AuditResultViewMode.Detail);
            if (!m_supportsPrefabSummary)
            {
                m_viewMode = AuditResultViewMode.Detail;
            }
            m_initialized = true;
        }

        public override bool TrySetViewMode(AuditResultViewMode viewMode)
        {
            if (viewMode != AuditResultViewMode.Detail &&
                viewMode != AuditResultViewMode.PrefabSummary)
            {
                return false;
            }
            if (viewMode == AuditResultViewMode.PrefabSummary && !m_supportsPrefabSummary)
            {
                return false;
            }

            if (viewMode == m_viewMode) return true;

            m_viewMode = viewMode;
            AuditEditorPrefs.SetEnum(AuditEditorPrefs.Scope(AuditMode.PrefabColliderStatistics),
                "ResultViewMode", m_viewMode);
            return true;
        }

        public override bool DrawToolbar(AuditResultSet resultSet, int filteredCount)
        {
            bool changed = false;
            bool viewChanged = false;

            if (m_supportsPrefabSummary)
            {
                EditorGUILayout.LabelField("视图", GUILayout.Width(30f));
                AuditResultViewMode newViewMode = (AuditResultViewMode)EditorGUILayout.Popup(
                    (int)m_viewMode, new[] { "明细", "Prefab视图" }, EditorStyles.toolbarPopup,
                    GUILayout.Width(88f));
                if (newViewMode != m_viewMode)
                {
                    TrySetViewMode(newViewMode);
                    changed = true;
                    viewChanged = true;
                }
            }
            else
            {
                EditorGUILayout.LabelField("视图：明细", EditorStyles.miniLabel, GUILayout.Width(62f));
            }

            EditorGUILayout.LabelField("Is Trigger", GUILayout.Width(58f));
            TriggerFilter newTriggerFilter = (TriggerFilter)EditorGUILayout.Popup(
                (int)m_triggerFilter, new[] { "全部", "On", "Off" }, EditorStyles.toolbarPopup,
                GUILayout.Width(55f));

            EditorGUILayout.LabelField("组件", GUILayout.Width(30f));
            ComponentStateFilter newComponentStateFilter =
                (ComponentStateFilter)EditorGUILayout.Popup((int)m_componentStateFilter,
                    new[] { "全部", "启用", "禁用" }, EditorStyles.toolbarPopup, GUILayout.Width(56f));

            EditorGUILayout.LabelField("层级", GUILayout.Width(30f));
            HierarchyStateFilter newHierarchyStateFilter =
                (HierarchyStateFilter)EditorGUILayout.Popup((int)m_hierarchyStateFilter,
                    new[] { "全部", "激活", "禁用" }, EditorStyles.toolbarPopup, GUILayout.Width(56f));

            bool filtersChanged = newTriggerFilter != m_triggerFilter ||
                                  newComponentStateFilter != m_componentStateFilter ||
                                  newHierarchyStateFilter != m_hierarchyStateFilter;
            if (filtersChanged)
            {
                m_triggerFilter = newTriggerFilter;
                m_componentStateFilter = newComponentStateFilter;
                m_hierarchyStateFilter = newHierarchyStateFilter;
                changed = true;
            }

            m_clearCheckedItemsAfterToolbarChange = viewChanged ||
                                                    (filtersChanged && IsAggregateView);
            int totalCount = resultSet != null ? resultSet.Items.Count : 0;
            EditorGUILayout.LabelField($"显示 {filteredCount}/{totalCount}", EditorStyles.miniLabel,
                GUILayout.Width(82f));
            return changed;
        }

        public override string GetSearchText(AuditResultItem item)
        {
            if (item == null) return string.Empty;
            string triggerText = string.Equals(item.ResultType, "Collider", StringComparison.Ordinal)
                ? item.IsTrigger ? "Is Trigger On" : "Is Trigger Off"
                : string.Empty;
            return item.SearchText + "|" + triggerText;
        }

        public override IEnumerable<AuditResultItem> Filter(IEnumerable<AuditResultItem> items)
        {
            IEnumerable<AuditResultItem> query = items;
            switch (m_triggerFilter)
            {
                case TriggerFilter.On:
                    query = query.Where(item => item.IsTrigger);
                    break;
                case TriggerFilter.Off:
                    query = query.Where(item => !item.IsTrigger);
                    break;
            }

            switch (m_componentStateFilter)
            {
                case ComponentStateFilter.Enabled:
                    query = query.Where(item => item.Enabled);
                    break;
                case ComponentStateFilter.Disabled:
                    query = query.Where(item => !item.Enabled);
                    break;
            }

            switch (m_hierarchyStateFilter)
            {
                case HierarchyStateFilter.Active:
                    query = query.Where(item => item.Active);
                    break;
                case HierarchyStateFilter.Inactive:
                    query = query.Where(item => !item.Active);
                    break;
            }

            return query;
        }

        public override IEnumerable<AuditResultItem> BuildDisplayItems(
            IReadOnlyList<AuditResultItem> detailItems)
        {
            if (!IsAggregateView) return detailItems;

            return detailItems
                .GroupBy(GetPrefabGroupKey, StringComparer.OrdinalIgnoreCase)
                .Select(group => GetOrUpdatePrefabSummaryItem(group.Key, group.ToList()));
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
                checkedDisplayItems.Select(GetPrefabGroupKey), StringComparer.OrdinalIgnoreCase);
            return filteredDetailItems.Where(item => checkedPrefabKeys.Contains(GetPrefabGroupKey(item)));
        }

        public override bool TryBuildColumns(ICollection<AuditResultColumnDefinition> columns)
        {
            if (IsAggregateView)
            {
                columns.Add(Column("Prefab", 0.40f, item => item.Name, BuildPrefabSummaryTooltip,
                    AuditUtility.Ping));
                columns.Add(Column("Is Trigger", 0.20f,
                    item => $"On {item.TriggerOnCount} / Off {item.TriggerOffCount}"));
                columns.Add(Column("组件状态", 0.20f,
                    item => $"启用 {item.EnabledCount} / 禁用 {item.DisabledCount}"));
                columns.Add(Column("层级状态", 0.20f,
                    item => $"激活 {item.ActiveCount} / 禁用 {item.InactiveCount}"));
                return true;
            }

            columns.Add(Column("来源", 0.20f, AuditUtility.GetResourceDisplayName,
                AuditUtility.GetResourcePath,
                AuditUtility.Ping));
            columns.Add(Column("物体路径", 0.24f, item => item.HierarchyPath,
                GetColliderHierarchyTooltip));
            columns.Add(Column("Collider", 0.13f, item => item.ComponentType));
            columns.Add(Column("Is Trigger", 0.10f, item => item.IsTrigger ? "On" : "Off"));
            columns.Add(Column("组件状态", 0.09f, item => item.Enabled ? "启用" : "禁用"));
            columns.Add(Column("层级状态", 0.09f, item => item.Active ? "激活" : "禁用"));
            columns.Add(Column("Layer", 0.07f, item => item.Layer));
            columns.Add(Column("详情", 0.08f, item => item.Detail));
            return true;
        }

        public override bool TryBuildCsvContent(
            AuditResultSet resultSet,
            out string content)
        {
            if (resultSet.ViewMode != AuditResultViewMode.PrefabSummary)
            {
                content = AuditUtility.BuildDefaultCsvContent(resultSet, item =>
                    item != null &&
                    string.Equals(item.ResultType, "Collider", StringComparison.Ordinal)
                        ? item.IsTrigger ? "On" : "Off"
                        : string.Empty);
                return true;
            }

            var builder = new StringBuilder();
            builder.Append("Prefab名称,Prefab路径,Prefab GUID,匹配Collider数,Trigger On数,Trigger Off数,组件启用数,组件禁用数,层级激活数,层级禁用数,有Rigidbody数,无Rigidbody数,Collider类型统计\r\n");
            for (int i = 0; i < resultSet.Items.Count; i++)
            {
                AuditResultItem item = resultSet.Items[i];
                string componentCounts = item.ComponentCounts == null
                    ? string.Empty
                    : string.Join("；", item.ComponentCounts.Select(entry =>
                        $"{entry.Name}:{entry.Count}"));
                builder.Append(AuditUtility.EscapeCsv(item.Name)).Append(',')
                    .Append(AuditUtility.EscapeCsv(item.AssetPath)).Append(',')
                    .Append(AuditUtility.EscapeCsv(item.Guid)).Append(',')
                    .Append(item.Count).Append(',')
                    .Append(item.TriggerOnCount).Append(',')
                    .Append(item.TriggerOffCount).Append(',')
                    .Append(item.EnabledCount).Append(',')
                    .Append(item.DisabledCount).Append(',')
                    .Append(item.ActiveCount).Append(',')
                    .Append(item.InactiveCount).Append(',')
                    .Append(item.RigidbodyCount).Append(',')
                    .Append(item.NoRigidbodyCount).Append(',')
                    .Append(AuditUtility.EscapeCsv(componentCounts)).Append("\r\n");
            }

            content = builder.ToString();
            return true;
        }

        public override bool TryBuildTextBody(
            AuditResultSet resultSet,
            AuditTextExportMode exportMode,
            out string content)
        {
            var builder = new StringBuilder();
            if (resultSet.ViewMode == AuditResultViewMode.PrefabSummary)
            {
                if (exportMode == AuditTextExportMode.Detailed)
                {
                    AppendPrefabSummaryDetailedText(builder, resultSet);
                }
                else
                {
                    AppendPrefabSummaryBriefText(builder, resultSet);
                }
            }
            else if (exportMode == AuditTextExportMode.Detailed)
            {
                for (int i = 0; i < resultSet.Items.Count; i++)
                {
                    AppendColliderAuditItemBlock(builder, resultSet.Items[i], i + 1);
                }
            }
            else
            {
                for (int i = 0; i < resultSet.Items.Count; i++)
                {
                    AuditUtility.AppendAuditItemBriefLine(
                        builder, resultSet.Items[i], i + 1);
                }
            }

            content = builder.ToString();
            return true;
        }

        private AuditResultItem GetOrUpdatePrefabSummaryItem(string key,
            IReadOnlyList<AuditResultItem> items)
        {
            AuditResultItem fresh = CreatePrefabSummaryItem(items);
            Dictionary<string, AuditResultItem> prefabSummaryItems = GetPrefabSummaryItems();
            if (!prefabSummaryItems.TryGetValue(key, out AuditResultItem existing))
            {
                prefabSummaryItems[key] = fresh;
                return fresh;
            }

            CopyPrefabSummary(fresh, existing);
            return existing;
        }

        protected override void OnCloned()
        {
            m_prefabSummaryItems =
                new Dictionary<string, AuditResultItem>(StringComparer.OrdinalIgnoreCase);
        }

        private Dictionary<string, AuditResultItem> GetPrefabSummaryItems()
        {
            if (m_prefabSummaryItems == null)
            {
                m_prefabSummaryItems =
                    new Dictionary<string, AuditResultItem>(StringComparer.OrdinalIgnoreCase);
            }
            return m_prefabSummaryItems;
        }

        private static void CopyPrefabSummary(AuditResultItem source, AuditResultItem target)
        {
            target.Id = source.Id;
            target.Status = source.Status;
            target.ResultType = source.ResultType;
            target.Name = source.Name;
            target.AssetPath = source.AssetPath;
            target.Guid = source.Guid;
            target.Count = source.Count;
            target.TriggerOnCount = source.TriggerOnCount;
            target.TriggerOffCount = source.TriggerOffCount;
            target.EnabledCount = source.EnabledCount;
            target.DisabledCount = source.DisabledCount;
            target.ActiveCount = source.ActiveCount;
            target.InactiveCount = source.InactiveCount;
            target.RigidbodyCount = source.RigidbodyCount;
            target.NoRigidbodyCount = source.NoRigidbodyCount;
            target.ComponentCounts = source.ComponentCounts;
            target.Detail = source.Detail;
        }

        private static string GetPrefabGroupKey(AuditResultItem item)
        {
            if (item == null) return string.Empty;
            string guid = string.IsNullOrEmpty(item.Guid)
                ? AssetDatabase.AssetPathToGUID(item.AssetPath)
                : item.Guid;
            return !string.IsNullOrEmpty(guid) ? guid : item.AssetPath ?? string.Empty;
        }

        private static AuditResultItem CreatePrefabSummaryItem(IReadOnlyList<AuditResultItem> items)
        {
            AuditResultItem first = items[0];
            List<AuditResultItem> colliderItems = items
                .Where(item => item != null &&
                               string.Equals(item.ResultType, "Collider", StringComparison.Ordinal))
                .ToList();
            var summary = new AuditResultItem
            {
                Id = "PrefabSummary|" + GetPrefabGroupKey(first),
                Status = AuditResultStatus.Info,
                ResultType = "Prefab汇总",
                Name = first.Name,
                AssetPath = first.AssetPath,
                Guid = string.IsNullOrEmpty(first.Guid)
                    ? AssetDatabase.AssetPathToGUID(first.AssetPath)
                    : first.Guid,
                Count = colliderItems.Count,
                TriggerOnCount = colliderItems.Count(item => item.IsTrigger),
                TriggerOffCount = colliderItems.Count(item => !item.IsTrigger),
                EnabledCount = colliderItems.Count(item => item.Enabled),
                DisabledCount = colliderItems.Count(item => !item.Enabled),
                ActiveCount = colliderItems.Count(item => item.Active),
                InactiveCount = colliderItems.Count(item => !item.Active),
                RigidbodyCount = colliderItems.Count(item => item.HasRigidbody),
                NoRigidbodyCount = colliderItems.Count(item => !item.HasRigidbody),
                IsDirect = true
            };
            summary.ComponentCounts = colliderItems
                .GroupBy(item => string.IsNullOrEmpty(item.ComponentType) ? "未知" : item.ComponentType)
                .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                .Select(group => new AuditCountEntry { Name = group.Key, Count = group.Count() })
                .ToList();
            summary.Detail = BuildPrefabSummaryTooltip(summary);
            return summary;
        }

        private static void AppendPrefabSummaryBriefText(
            StringBuilder builder,
            AuditResultSet resultSet)
        {
            for (int i = 0; i < resultSet.Items.Count; i++)
            {
                AuditResultItem item = resultSet.Items[i];
                builder.Append(i + 1).Append(". ")
                    .Append(item.AssetPath ?? item.Name ?? string.Empty)
                    .Append(" | Collider ").Append(item.Count)
                    .Append(" | Trigger On ").Append(item.TriggerOnCount)
                    .Append(" / Off ").Append(item.TriggerOffCount)
                    .Append(" | 类型：").Append(BuildComponentCountText(item))
                    .AppendLine();
            }
        }

        private static void AppendPrefabSummaryDetailedText(
            StringBuilder builder,
            AuditResultSet resultSet)
        {
            var detailsByPrefab =
                new Dictionary<string, List<AuditResultItem>>(StringComparer.OrdinalIgnoreCase);
            if (resultSet.TextDetailItems != null)
            {
                for (int i = 0; i < resultSet.TextDetailItems.Count; i++)
                {
                    AuditResultItem detail = resultSet.TextDetailItems[i];
                    if (detail == null ||
                        !string.Equals(detail.ResultType, "Collider", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string key = GetPrefabGroupKey(detail);
                    if (!detailsByPrefab.TryGetValue(key, out List<AuditResultItem> details))
                    {
                        details = new List<AuditResultItem>();
                        detailsByPrefab.Add(key, details);
                    }
                    details.Add(detail);
                }
            }

            for (int i = 0; i < resultSet.Items.Count; i++)
            {
                AuditResultItem summary = resultSet.Items[i];
                builder.Append('[')
                    .Append(summary.AssetPath ?? summary.Name ?? string.Empty)
                    .AppendLine("]");
                builder.Append("Collider总数：").AppendLine(summary.Count.ToString());
                builder.Append("Trigger：On ").Append(summary.TriggerOnCount)
                    .Append(" / Off ").AppendLine(summary.TriggerOffCount.ToString());
                builder.Append("组件状态：启用 ").Append(summary.EnabledCount)
                    .Append(" / 禁用 ").AppendLine(summary.DisabledCount.ToString());
                builder.Append("层级状态：激活 ").Append(summary.ActiveCount)
                    .Append(" / 禁用 ").AppendLine(summary.InactiveCount.ToString());
                builder.Append("Rigidbody：有 ").Append(summary.RigidbodyCount)
                    .Append(" / 无 ").AppendLine(summary.NoRigidbodyCount.ToString());
                builder.Append("Collider类型：").AppendLine(BuildComponentCountText(summary));

                string key = GetPrefabGroupKey(summary);
                if (detailsByPrefab.TryGetValue(key, out List<AuditResultItem> details))
                {
                    for (int detailIndex = 0; detailIndex < details.Count; detailIndex++)
                    {
                        AppendColliderTextDetail(builder, details[detailIndex], detailIndex + 1);
                    }
                }
                else
                {
                    builder.AppendLine("物体明细：当前结果未保留物体路径数据");
                }

                builder.AppendLine(new string('-', 72));
                builder.AppendLine();
            }
        }

        private static void AppendColliderAuditItemBlock(
            StringBuilder builder,
            AuditResultItem item,
            int index)
        {
            if (item == null) return;

            builder.Append('[').Append(index).AppendLine("]");
            AuditUtility.AppendTextField(builder, "类型", item.ResultType);
            AuditUtility.AppendTextField(builder, "名称", item.Name);
            AuditUtility.AppendTextField(builder, "资源路径", AuditUtility.GetResourcePath(item));
            AuditUtility.AppendTextField(
                builder, "物体路径", AuditUtility.GetItemHierarchyPath(item));
            AuditUtility.AppendTextField(builder, "组件", item.ComponentType);
            AuditUtility.AppendTextField(builder, "属性", item.PropertyPath);
            AuditUtility.AppendTextField(builder, "Layer", item.Layer);
            AuditUtility.AppendTextField(builder, "Tag", item.Tag);
            AuditUtility.AppendTextField(builder, "Active", item.Active ? "是" : "否");
            AuditUtility.AppendTextField(builder, "Enabled", item.Enabled ? "是" : "否");
            if (string.Equals(item.ResultType, "Collider", StringComparison.Ordinal))
            {
                AuditUtility.AppendTextField(
                    builder, "Is Trigger", item.IsTrigger ? "On" : "Off");
            }
            AuditUtility.AppendTextField(builder, "详情", item.Detail);
            builder.AppendLine();
        }

        private static void AppendColliderTextDetail(
            StringBuilder builder,
            AuditResultItem item,
            int index)
        {
            builder.Append("  - Collider ").Append(index).AppendLine();
            AuditUtility.AppendTextField(
                builder, "物体路径", AuditUtility.GetItemHierarchyPath(item), "    ");
            AuditUtility.AppendTextField(builder, "Collider", item.ComponentType, "    ");
            AuditUtility.AppendTextField(
                builder, "Is Trigger", item.IsTrigger ? "On" : "Off", "    ");
            AuditUtility.AppendTextField(
                builder, "Enabled", item.Enabled ? "是" : "否", "    ");
            AuditUtility.AppendTextField(
                builder, "Active", item.Active ? "是" : "否", "    ");
            AuditUtility.AppendTextField(builder, "Layer", item.Layer, "    ");
            AuditUtility.AppendTextField(
                builder, "Rigidbody", item.HasRigidbody ? "有" : "无", "    ");
        }

        private static string BuildComponentCountText(AuditResultItem item)
        {
            if (item == null || item.ComponentCounts == null || item.ComponentCounts.Count == 0)
            {
                return "无";
            }

            return string.Join("，", item.ComponentCounts.Select(entry =>
                (entry.Name ?? "未知") + " " + entry.Count));
        }

        private static AuditResultColumnDefinition Column(string title, float weight,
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

        private static string GetColliderHierarchyTooltip(AuditResultItem item)
        {
            if (item == null) return string.Empty;

            string tooltip = string.IsNullOrEmpty(item.HierarchyPath)
                ? string.Empty
                : "扫描物体路径：" + item.HierarchyPath;
            bool hasDifferentEditAsset = !string.IsNullOrEmpty(item.EditAssetPath) &&
                                         !string.Equals(item.EditAssetPath, item.AssetPath,
                                             StringComparison.OrdinalIgnoreCase);
            bool hasDifferentEditHierarchy = !string.IsNullOrEmpty(item.EditHierarchyPath) &&
                                             !string.Equals(item.EditHierarchyPath, item.HierarchyPath,
                                                 StringComparison.Ordinal);
            if (hasDifferentEditAsset)
            {
                tooltip += "\n修改源资源：" + item.EditAssetPath;
            }
            if (hasDifferentEditAsset || hasDifferentEditHierarchy)
            {
                tooltip += "\n源物体路径：" + item.EditHierarchyPath;
            }
            return tooltip;
        }

        private static string BuildPrefabSummaryTooltip(AuditResultItem item)
        {
            if (item == null) return string.Empty;

            var lines = new List<string>
            {
                "Prefab路径：" + (item.AssetPath ?? string.Empty),
                $"Collider总数：{item.Count}",
                $"Is Trigger：On {item.TriggerOnCount} / Off {item.TriggerOffCount}",
                $"组件状态：启用 {item.EnabledCount} / 禁用 {item.DisabledCount}",
                $"层级状态：激活 {item.ActiveCount} / 禁用 {item.InactiveCount}",
                $"Rigidbody：有 {item.RigidbodyCount} / 无 {item.NoRigidbodyCount}"
            };
            if (item.ComponentCounts != null && item.ComponentCounts.Count > 0)
            {
                lines.Add("Collider类型：");
                for (int i = 0; i < item.ComponentCounts.Count; i++)
                {
                    AuditCountEntry entry = item.ComponentCounts[i];
                    lines.Add($"• {entry.Name}：{entry.Count}");
                }
            }
            return string.Join("\n", lines);
        }
    }
}
