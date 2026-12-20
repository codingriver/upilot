using System;
using System.Collections.Generic;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// 结果列表列定义。公共列表只负责绘制，不识别具体审计业务。
    /// </summary>
    public sealed class AuditResultColumnDefinition
    {
        public string Title;
        public float Weight;
        public Func<AuditResultItem, string> Getter;
        public Func<AuditResultItem, string> TooltipGetter;
        public Action<AuditResultItem> ClickAction;
    }

    /// <summary>
    /// 子页面可选的结果视图扩展点，用于提供业务筛选、汇总和列定义。
    /// </summary>
    [Serializable]
    public abstract class AuditResultViewDefinition
    {
        public virtual AuditResultViewMode ViewMode => AuditResultViewMode.Detail;

        public virtual bool ReplacesTypeFilter => false;

        public virtual bool IsAggregateView => false;

        public virtual bool ClearCheckedItemsOnSearchChange => false;

        public virtual bool ClearCheckedItemsAfterToolbarChange => false;

        public virtual string DisplayUnit => "项";

        public virtual void SetResult(AuditResultSet resultSet, bool resultChanged)
        {
        }

        public virtual bool TrySetViewMode(AuditResultViewMode viewMode)
        {
            return false;
        }

        /// <summary>
        /// 绘制子页面自己的结果工具栏控件；返回 true 表示筛选或视图发生变化。
        /// </summary>
        public virtual bool DrawToolbar(AuditResultSet resultSet, int filteredCount)
        {
            return false;
        }

        public virtual string GetSearchText(AuditResultItem item)
        {
            return item?.SearchText ?? string.Empty;
        }

        public virtual IEnumerable<AuditResultItem> Filter(IEnumerable<AuditResultItem> items)
        {
            return items;
        }

        public virtual IEnumerable<AuditResultItem> BuildDisplayItems(
            IReadOnlyList<AuditResultItem> detailItems)
        {
            return detailItems;
        }

        public virtual IEnumerable<AuditResultItem> GetSnapshotSourceItems(
            IReadOnlyList<AuditResultItem> detailItems,
            IReadOnlyList<AuditResultItem> displayItems)
        {
            return displayItems;
        }

        public virtual IEnumerable<AuditResultItem> GetCheckedDetailItems(
            IReadOnlyList<AuditResultItem> checkedDisplayItems,
            IReadOnlyList<AuditResultItem> filteredDetailItems)
        {
            return null;
        }

        public virtual bool TryBuildColumns(ICollection<AuditResultColumnDefinition> columns)
        {
            return false;
        }

        public virtual bool TryBuildCsvContent(
            AuditResultSet resultSet,
            out string content)
        {
            content = null;
            return false;
        }

        public virtual bool TryBuildTextBody(
            AuditResultSet resultSet,
            AuditTextExportMode exportMode,
            out string content)
        {
            content = null;
            return false;
        }

        public AuditResultViewDefinition Clone()
        {
            AuditResultViewDefinition clone = (AuditResultViewDefinition)MemberwiseClone();
            clone.OnCloned();
            return clone;
        }

        protected virtual void OnCloned()
        {
        }
    }
}
