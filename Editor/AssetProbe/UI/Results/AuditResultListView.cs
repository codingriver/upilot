using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public sealed class AuditResultListView
    {
        private const int PageSize = 200;
        private const float SelectionColumnWidth = 24f;
        private const string SearchControlName = "AssetProbe.ResultSearch";

        private readonly List<AuditResultItem> m_filteredDetailItems = new List<AuditResultItem>();
        private readonly List<AuditResultItem> m_filteredItems = new List<AuditResultItem>();
        private readonly List<AuditResultItem> m_pageItems = new List<AuditResultItem>();
        private readonly HashSet<AuditResultItem> m_checkedItems = new HashSet<AuditResultItem>();
        private readonly HashSet<AuditResultItem> m_selectedItems = new HashSet<AuditResultItem>();
        private readonly ReorderableList<AuditResultItem> m_list;
        private readonly List<AuditResultColumnDefinition> m_columns =
            new List<AuditResultColumnDefinition>();

        private AuditResultSet m_resultSet;
        private AuditResultViewDefinition m_viewDefinition;
        private string m_search = string.Empty;
        private string m_typeFilter = "全部";
        private AuditResultSort m_sort = AuditResultSort.Default;
        private string[] m_typeOptions = { "全部" };
        private int m_pageIndex;
        private AuditResultItem m_rangeSelectionAnchor;
        private AuditResultItem m_rowSelectionAnchor;
        private AuditResultItem m_primarySelectedItem;

        public AuditResultListView()
        {
            m_list = new ReorderableList<AuditResultItem>(m_pageItems, "审计结果", DrawElement)
                .SetOptions(ReorderableListOptions.AuditReadOnly);
            m_list.OnDrawHeader = DrawHeader;
            m_list.OnSelectionChanged = HandleRowSelection;
            m_list.OnDoubleClick = (_, item) => AuditUtility.Ping(item);
            m_list.OnContextClick = (_, item) => ShowRowContextMenu(item);
            m_list.CanHandleRowMouse = (rect, _, __) =>
                Event.current.mousePosition.x >= rect.x + SelectionColumnWidth;
        }

        public AuditResultItem SelectedItem => m_primarySelectedItem;

        public IReadOnlyList<AuditResultItem> SelectedItems => GetSelectedItemsInPageOrder();

        public IReadOnlyList<AuditResultItem> CheckedItems => GetCheckedItemsInDisplayOrder();

        public int TotalCount => m_filteredItems.Count;

        public int CheckedCount => m_checkedItems.Count;

        public int SelectedCount => m_selectedItems.Count;

        public AuditResultViewMode ViewMode =>
            m_viewDefinition?.ViewMode ?? AuditResultViewMode.Detail;

        public bool TrySetViewMode(AuditResultViewMode viewMode)
        {
            if (m_viewDefinition == null) return false;
            if (viewMode == m_viewDefinition.ViewMode) return true;
            if (!m_viewDefinition.TrySetViewMode(viewMode)) return false;

            m_pageIndex = 0;
            ClearSelection();
            ClearCheckedItems();
            RebuildColumns();
            RebuildPage();
            return true;
        }

        public void ClearSelection()
        {
            m_selectedItems.Clear();
            m_rowSelectionAnchor = null;
            m_primarySelectedItem = null;
            m_list.ClearSelection();
        }

        public void ClearCheckedItems()
        {
            m_checkedItems.Clear();
            m_rangeSelectionAnchor = null;
        }

        public AuditResultSet CreateFilteredResultSet()
        {
            if (m_resultSet == null) return null;

            AuditResultSet resultSet = m_resultSet.Clone();
            resultSet.ViewMode = ViewMode;
            resultSet.ViewModeSpecified = true;
            resultSet.ResultViewDefinition = m_viewDefinition?.Clone();
            resultSet.Items.Clear();
            for (int i = 0; i < m_filteredItems.Count; i++)
            {
                resultSet.Items.Add(m_filteredItems[i].Clone());
            }

            if (IsAggregateView())
            {
                resultSet.TextDetailItems = CloneItems(m_filteredDetailItems);
            }

            resultSet.RefreshStatistics();
            return resultSet;
        }

        public AuditResultSet CreateSnapshotResultSet()
        {
            if (m_resultSet == null) return null;

            AuditResultSet resultSet = m_resultSet.Clone();
            resultSet.ViewMode = ViewMode;
            resultSet.ViewModeSpecified = true;
            resultSet.ResultViewDefinition = m_viewDefinition?.Clone();
            resultSet.Items.Clear();
            IEnumerable<AuditResultItem> sourceItems = m_viewDefinition?.GetSnapshotSourceItems(
                m_filteredDetailItems, m_filteredItems) ?? m_filteredItems;
            foreach (AuditResultItem item in sourceItems)
            {
                resultSet.Items.Add(item.Clone());
            }

            if (IsAggregateView())
            {
                resultSet.TextDetailItems = CloneItems(m_filteredDetailItems);
            }

            resultSet.RefreshStatistics();
            return resultSet;
        }

        public AuditResultSet CreateCheckedResultSet()
        {
            if (m_resultSet == null || m_checkedItems.Count == 0) return null;

            AuditResultSet resultSet = m_resultSet.Clone();
            resultSet.ViewMode = ViewMode;
            resultSet.ViewModeSpecified = true;
            resultSet.ResultViewDefinition = m_viewDefinition?.Clone();
            resultSet.Items.Clear();
            IReadOnlyList<AuditResultItem> checkedItems = GetCheckedItemsInDisplayOrder();
            for (int i = 0; i < checkedItems.Count; i++)
            {
                resultSet.Items.Add(checkedItems[i].Clone());
            }

            IEnumerable<AuditResultItem> checkedDetailItems = m_viewDefinition?.GetCheckedDetailItems(
                checkedItems, m_filteredDetailItems);
            if (checkedDetailItems != null)
            {
                resultSet.TextDetailItems = CloneItems(checkedDetailItems);
            }

            resultSet.RefreshStatistics();
            return resultSet;
        }

        private static List<AuditResultItem> CloneItems(IEnumerable<AuditResultItem> items)
        {
            return items == null
                ? new List<AuditResultItem>()
                : items.Where(item => item != null).Select(item => item.Clone()).ToList();
        }

        public void SetResult(AuditResultSet resultSet)
        {
            bool resultChanged = !ReferenceEquals(m_resultSet, resultSet);
            m_resultSet = resultSet;
            if (resultChanged)
            {
                m_viewDefinition = resultSet?.ResultViewDefinition;
            }
            m_viewDefinition?.SetResult(resultSet, resultChanged);
            m_pageIndex = 0;
            if (resultChanged)
            {
                ClearSelection();
                ClearCheckedItems();
            }
            RebuildColumns();
            RebuildTypeOptions();
            RebuildPage();
        }

        public void DrawLayout(float height, bool allowOpenSnapshot, Action<AuditResultSet> openSnapshot)
        {
            DrawToolbar();
            HandleKeyboardSelection();

            float listHeight = Mathf.Max(120f, height - 90f);
            m_list.Set(listHeight).DoLayoutList();

            DrawPager();
            DrawSelectionSummary();
            DrawActions(allowOpenSnapshot, openSnapshot);
        }

        private void DrawToolbar()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            EditorGUILayout.LabelField("搜索", GUILayout.Width(32f));
            GUI.SetNextControlName(SearchControlName);
            string newSearch = EditorGUILayout.TextField(m_search, EditorStyles.toolbarSearchField, GUILayout.MinWidth(120f));
            if (!string.Equals(newSearch, m_search, StringComparison.Ordinal))
            {
                m_search = newSearch;
                m_pageIndex = 0;
                if (m_viewDefinition?.ClearCheckedItemsOnSearchChange == true) ClearCheckedItems();
                RebuildPage();
            }

            if (m_viewDefinition != null)
            {
                if (m_viewDefinition.DrawToolbar(m_resultSet, m_filteredItems.Count))
                {
                    m_pageIndex = 0;
                    if (m_viewDefinition.ClearCheckedItemsAfterToolbarChange) ClearCheckedItems();
                    RebuildColumns();
                    RebuildPage();
                }
            }

            if (m_viewDefinition?.ReplacesTypeFilter != true)
            {
                int typeIndex = Mathf.Max(0, Array.IndexOf(m_typeOptions, m_typeFilter));
                int newTypeIndex = EditorGUILayout.Popup(typeIndex, m_typeOptions, EditorStyles.toolbarPopup, GUILayout.Width(120f));
                string newType = m_typeOptions[Mathf.Clamp(newTypeIndex, 0, m_typeOptions.Length - 1)];
                if (!string.Equals(newType, m_typeFilter, StringComparison.Ordinal))
                {
                    m_typeFilter = newType;
                    m_pageIndex = 0;
                    if (IsAggregateView()) ClearCheckedItems();
                    RebuildPage();
                }
            }

            AuditResultSort newSort = (AuditResultSort)EditorGUILayout.EnumPopup(m_sort, EditorStyles.toolbarPopup, GUILayout.Width(90f));
            if (newSort != m_sort)
            {
                m_sort = newSort;
                RebuildPage();
            }
            EditorGUILayout.EndHorizontal();
        }

        private void DrawPager()
        {
            int pageCount = Mathf.Max(1, Mathf.CeilToInt(m_filteredItems.Count / (float)PageSize));
            m_pageIndex = Mathf.Clamp(m_pageIndex, 0, pageCount - 1);
            int start = m_filteredItems.Count == 0 ? 0 : m_pageIndex * PageSize + 1;
            int end = Mathf.Min((m_pageIndex + 1) * PageSize, m_filteredItems.Count);

            EditorGUILayout.BeginHorizontal();
            string unit = m_viewDefinition?.DisplayUnit ?? "项";
            EditorGUILayout.LabelField($"共 {m_filteredItems.Count} {unit}，当前 {start}-{end}", EditorStyles.miniLabel);
            GUILayout.FlexibleSpace();

            using (new EditorGUI.DisabledScope(m_pageIndex <= 0))
            {
                if (GUILayout.Button("上一页", GUILayout.Width(60f)))
                {
                    m_pageIndex--;
                    RebuildPage();
                }
            }

            EditorGUILayout.LabelField($"{m_pageIndex + 1}/{pageCount}", GUILayout.Width(48f));

            using (new EditorGUI.DisabledScope(m_pageIndex >= pageCount - 1))
            {
                if (GUILayout.Button("下一页", GUILayout.Width(60f)))
                {
                    m_pageIndex++;
                    RebuildPage();
                }
            }
            EditorGUILayout.EndHorizontal();
        }

        private void DrawSelectionSummary()
        {
            int visibleCheckedCount = m_filteredItems.Count(m_checkedItems.Contains);
            int hiddenCheckedCount = Mathf.Max(0, m_checkedItems.Count - visibleCheckedCount);

            EditorGUILayout.BeginHorizontal();
            var summaryContent = new GUIContent(
                $"已选中 {m_selectedItems.Count} 行；已勾选 {m_checkedItems.Count} 条，当前筛选可见 {visibleCheckedCount} 条，隐藏 {hiddenCheckedCount} 条",
                "普通点击选择单行；Ctrl/Cmd+点击增减选中行；Shift+点击连续选择；空格统一切换选中行的勾选状态。");
            EditorGUILayout.LabelField(summaryContent, EditorStyles.miniLabel);
            GUILayout.FlexibleSpace();
            if (EditorGUILayout.DropdownButton(new GUIContent("勾选"), FocusType.Passive, GUILayout.Width(64f)))
            {
                ShowSelectionMenu();
            }
            EditorGUILayout.EndHorizontal();
        }

        private void DrawActions(bool allowOpenSnapshot, Action<AuditResultSet> openSnapshot)
        {
            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(SelectedItem == null))
            {
                if (GUILayout.Button("定位", GUILayout.Width(70f)))
                {
                    AuditUtility.Ping(SelectedItem);
                }

                if (GUILayout.Button("复制定位", GUILayout.Width(80f)))
                {
                    EditorGUIUtility.systemCopyBuffer = AuditUtility.GetFullLocation(SelectedItem);
                }

                if (GUILayout.Button("复制详情", GUILayout.Width(80f)))
                {
                    EditorGUIUtility.systemCopyBuffer = SelectedItem.Detail ?? string.Empty;
                }
            }

            using (new EditorGUI.DisabledScope(m_checkedItems.Count == 0))
            {
                if (EditorGUILayout.DropdownButton(
                        new GUIContent($"批量操作 ({m_checkedItems.Count})"), FocusType.Passive,
                        GUILayout.Width(112f)))
                {
                    ShowBatchMenu(string.Empty);
                }
            }

            GUILayout.FlexibleSpace();
            if (allowOpenSnapshot)
            {
                using (new EditorGUI.DisabledScope(TotalCount == 0))
                {
                    if (GUILayout.Button("打开独立结果窗口", GUILayout.Width(130f)))
                    {
                        openSnapshot?.Invoke(CreateSnapshotResultSet());
                    }
                }
            }
            EditorGUILayout.EndHorizontal();
        }

        private void RebuildTypeOptions()
        {
            if (m_resultSet == null)
            {
                m_typeOptions = new[] { "全部" };
                m_typeFilter = "全部";
                return;
            }

            List<string> types = m_resultSet.Items
                .Select(item => item.ResultType)
                .Where(type => !string.IsNullOrEmpty(type))
                .Distinct()
                .OrderBy(type => type)
                .ToList();
            types.Insert(0, "全部");
            m_typeOptions = types.ToArray();
            if (!m_typeOptions.Contains(m_typeFilter)) m_typeFilter = "全部";
        }

        private void RebuildPage()
        {
            // 多行高亮只作用于当前页，重建页面后必须清除；勾选集合按结果对象保存，
            // 因此筛选、排序和翻页时保留，只有换一批扫描结果时才清空。
            ClearSelection();
            m_filteredDetailItems.Clear();
            m_filteredItems.Clear();
            m_pageItems.Clear();
            if (m_resultSet == null) return;

            IEnumerable<AuditResultItem> query = m_resultSet.Items;
            if (!string.IsNullOrWhiteSpace(m_search))
            {
                query = query.Where(item =>
                    (m_viewDefinition?.GetSearchText(item) ?? item.SearchText)
                    .IndexOf(m_search, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            if (m_viewDefinition?.ReplacesTypeFilter != true &&
                !string.Equals(m_typeFilter, "全部", StringComparison.Ordinal))
            {
                query = query.Where(item => string.Equals(item.ResultType, m_typeFilter, StringComparison.Ordinal));
            }

            if (m_viewDefinition != null) query = m_viewDefinition.Filter(query);

            m_filteredDetailItems.AddRange(query);
            IEnumerable<AuditResultItem> displayQuery =
                m_viewDefinition?.BuildDisplayItems(m_filteredDetailItems) ?? m_filteredDetailItems;
            m_filteredItems.AddRange(ApplySort(displayQuery));

            int pageCount = Mathf.Max(1, Mathf.CeilToInt(m_filteredItems.Count / (float)PageSize));
            m_pageIndex = Mathf.Clamp(m_pageIndex, 0, pageCount - 1);
            int offset = m_pageIndex * PageSize;
            int count = Mathf.Min(PageSize, Mathf.Max(0, m_filteredItems.Count - offset));
            if (count > 0)
            {
                m_pageItems.AddRange(m_filteredItems.GetRange(offset, count));
            }
        }

        private IEnumerable<AuditResultItem> ApplySort(IEnumerable<AuditResultItem> query)
        {
            switch (m_sort)
            {
                case AuditResultSort.Name:
                    return query.OrderBy(item => item.Name);
                case AuditResultSort.Type:
                    return query.OrderBy(item => item.ResultType).ThenBy(item => item.Name);
                case AuditResultSort.Path:
                    return query.OrderBy(AuditUtility.GetDisplayLocation);
                case AuditResultSort.Depth:
                    return query.OrderBy(item => item.Depth).ThenBy(item => item.Name);
                case AuditResultSort.Status:
                    return query.OrderByDescending(item => item.Status).ThenBy(item => item.Name);
                default:
                    return query;
            }
        }

        private void RebuildColumns()
        {
            m_columns.Clear();
            if (m_viewDefinition != null && m_viewDefinition.TryBuildColumns(m_columns))
            {
                return;
            }

            AuditMode mode = m_resultSet != null ? m_resultSet.Mode : AuditMode.DirectDependency;

            if (mode == AuditMode.DependencyHierarchy || mode == AuditMode.ReverseDependencyHierarchy)
            {
                AddColumn("深度", 0.08f, item => item.Depth.ToString());
                AddColumn("类型", 0.13f, item => item.ResultType);
                AddColumn("名称", 0.20f, item => Indent(item.Depth) + item.Name);
                AddColumn("资源/场景", 0.24f, AuditUtility.GetResourceDisplayName,
                    AuditUtility.GetResourcePath, AuditUtility.Ping);
                AddColumn("物体路径", 0.18f, item => item.HierarchyPath);
                AddColumn("依赖链路", 0.17f, item => item.DependencyPath,
                    item => item.DependencyPath);
                return;
            }

            if (mode == AuditMode.ComponentUsage)
            {
                AddColumn("组件", 0.16f, item => item.ComponentType);
                AddColumn("资源/场景", 0.18f, AuditUtility.GetResourceDisplayName,
                    AuditUtility.GetResourcePath, AuditUtility.Ping);
                AddColumn("物体路径", 0.34f, item => item.HierarchyPath);
                AddColumn("Active", 0.08f, item => item.Active ? "是" : "否");
                AddColumn("Enabled", 0.08f, item => item.Enabled ? "是" : "否");
                AddColumn("Layer/Tag", 0.16f, item => $"{item.Layer}/{item.Tag}");
                return;
            }

            if (mode == AuditMode.PrefabReference)
            {
                AddColumn("来源Prefab", 0.24f, AuditUtility.GetResourceDisplayName,
                    AuditUtility.GetResourcePath, AuditUtility.Ping);
                AddColumn("物体路径", 0.24f, item => item.HierarchyPath);
                AddColumn("组件/属性", 0.20f, item => JoinContext(item.ComponentType, item.PropertyPath));
                AddColumn("引用目标", 0.32f, item => item.DependencyPath);
                return;
            }

            if (mode == AuditMode.PrefabDependencyHealth)
            {
                AddColumn("问题", 0.22f, item => item.ResultType);
                AddColumn("Prefab", 0.24f, AuditUtility.GetResourceDisplayName,
                    AuditUtility.GetResourcePath, AuditUtility.Ping);
                AddColumn("数量", 0.09f, item => item.Count.ToString());
                AddColumn("依赖链路", 0.28f, item => item.DependencyPath,
                    item => item.DependencyPath);
                AddColumn("详情", 0.17f, item => item.Detail);
                return;
            }

            if (mode == AuditMode.MissingScript)
            {
                bool containsPrefab = m_resultSet != null &&
                                      m_resultSet.Items.Any(item => !string.IsNullOrEmpty(item.AssetPath));
                bool containsScene = m_resultSet != null &&
                                     m_resultSet.Items.Any(item => !string.IsNullOrEmpty(item.ScenePath) ||
                                                                  (!string.IsNullOrEmpty(item.SceneName) &&
                                                                   string.IsNullOrEmpty(item.AssetPath)));
                string resourceTitle = containsPrefab && !containsScene
                    ? "Prefab资源名"
                    : containsScene && !containsPrefab ? "场景名" : "资源名";

                AddColumn(resourceTitle, 0.32f, AuditUtility.GetResourceDisplayName,
                    AuditUtility.GetResourcePath, AuditUtility.Ping);
                AddColumn("物体路径", 0.34f, item => item.HierarchyPath);
                AddColumn("缺失数量", 0.12f, item => item.Count.ToString());
                AddColumn("详情", 0.22f, item => item.Detail);
                return;
            }

            if (mode == AuditMode.HierarchyConvention)
            {
                AddColumn("规则", 0.20f, item => item.ResultType);
                AddColumn("资源/场景", 0.24f, AuditUtility.GetResourceDisplayName,
                    AuditUtility.GetResourcePath, AuditUtility.Ping);
                AddColumn("物体路径", 0.26f, item => item.HierarchyPath);
                AddColumn("Layer/Tag", 0.16f, item => $"{item.Layer}/{item.Tag}");
                AddColumn("详情", 0.14f, item => item.Detail);
                return;
            }

            if (mode == AuditMode.UITextLocalization)
            {
                AddColumn("问题", 0.18f, item => item.ResultType);
                AddColumn("资源/场景", 0.24f, AuditUtility.GetResourceDisplayName,
                    AuditUtility.GetResourcePath, AuditUtility.Ping);
                AddColumn("物体路径", 0.25f, item => item.HierarchyPath);
                AddColumn("组件", 0.13f, item => item.ComponentType);
                AddColumn("文本", 0.20f, item => item.Detail);
                return;
            }

            if (mode == AuditMode.SceneObjectStatistics || mode == AuditMode.CurrentResultStatistics ||
                mode == AuditMode.SessionStatistics)
            {
                AddColumn("分类", 0.18f, item => item.ResultType);
                AddColumn("名称", 0.30f, item => item.Name);
                AddColumn("数量", 0.12f, item => item.Count.ToString());
                AddColumn("位置/时间", 0.20f, AuditUtility.GetDisplayLocation);
                AddColumn("详情", 0.20f, item => item.Detail);
                return;
            }

            AddColumn("资源/场景", 0.28f, AuditUtility.GetResourceDisplayName,
                AuditUtility.GetResourcePath, AuditUtility.Ping);
            AddColumn("物体路径", 0.24f, item => item.HierarchyPath);
            AddColumn("组件/属性", 0.20f, item => JoinContext(item.ComponentType, item.PropertyPath));
            AddColumn("详情", 0.28f, item => item.Detail);
        }

        private void AddColumn(string title, float weight, Func<AuditResultItem, string> getter,
            Func<AuditResultItem, string> tooltipGetter = null,
            Action<AuditResultItem> clickAction = null)
        {
            m_columns.Add(new AuditResultColumnDefinition
            {
                Title = title,
                Weight = weight,
                Getter = getter,
                TooltipGetter = tooltipGetter,
                ClickAction = clickAction
            });
        }

        private void DrawHeader(Rect rect)
        {
            Rect selectionRect = new Rect(rect.x, rect.y, SelectionColumnWidth, rect.height);
            DrawHeaderSelection(selectionRect);
            Rect columnsRect = new Rect(rect.x + SelectionColumnWidth, rect.y,
                Mathf.Max(0f, rect.width - SelectionColumnWidth), rect.height);
            DrawColumns(columnsRect, null, true);
        }

        private void DrawElement(Rect rect, int index, AuditResultItem item)
        {
            if (m_selectedItems.Contains(item))
            {
                Color selectionColor = EditorGUIUtility.isProSkin
                    ? new Color(0.16f, 0.40f, 0.67f, 0.78f)
                    : new Color(0.48f, 0.70f, 0.91f, 0.72f);
                EditorGUI.DrawRect(rect, selectionColor);
            }

            rect.y += 1f;
            rect.height = Mathf.Min(20f, rect.height - 2f);
            Rect selectionRect = new Rect(rect.x, rect.y, SelectionColumnWidth, rect.height);
            DrawItemSelection(selectionRect, item);
            Rect columnsRect = new Rect(rect.x + SelectionColumnWidth, rect.y,
                Mathf.Max(0f, rect.width - SelectionColumnWidth), rect.height);
            DrawColumns(columnsRect, item, false);
        }

        private void DrawHeaderSelection(Rect rect)
        {
            int checkedOnPage = m_pageItems.Count(m_checkedItems.Contains);
            bool allChecked = m_pageItems.Count > 0 && checkedOnPage == m_pageItems.Count;
            bool mixed = checkedOnPage > 0 && !allChecked;

            bool previousMixedValue = EditorGUI.showMixedValue;
            EditorGUI.showMixedValue = mixed;
            bool newValue = EditorGUI.Toggle(rect, allChecked);
            EditorGUI.showMixedValue = previousMixedValue;
            if (newValue == allChecked || m_pageItems.Count == 0) return;

            if (newValue)
            {
                CheckItems(m_pageItems);
            }
            else
            {
                UncheckItems(m_pageItems);
            }
        }

        private void DrawItemSelection(Rect rect, AuditResultItem item)
        {
            bool checkedValue = m_checkedItems.Contains(item);
            EventModifiers modifiers = Event.current.modifiers;
            bool newValue = EditorGUI.Toggle(rect, checkedValue);
            if (newValue == checkedValue) return;

            if ((modifiers & EventModifiers.Shift) != 0 && m_rangeSelectionAnchor != null)
            {
                SetCheckedRange(m_rangeSelectionAnchor, item, newValue);
            }
            else
            {
                SetChecked(item, newValue);
            }
            m_rangeSelectionAnchor = item;
        }

        private void DrawColumns(Rect rect, AuditResultItem item, bool header)
        {
            float x = rect.x;
            for (int i = 0; i < m_columns.Count; i++)
            {
                AuditResultColumnDefinition column = m_columns[i];
                float width = i == m_columns.Count - 1 ? rect.xMax - x : rect.width * column.Weight;
                Rect cell = new Rect(x + 2f, rect.y, Mathf.Max(0f, width - 4f), rect.height);
                string text = header ? column.Title : column.Getter(item) ?? string.Empty;
                string tooltip = header || column.TooltipGetter == null
                    ? text
                    : column.TooltipGetter(item) ?? string.Empty;
                GUIContent content = new GUIContent(text, tooltip);
                GUIStyle style = header
                    ? EditorStyles.miniBoldLabel
                    : column.ClickAction != null ? EditorStyles.linkLabel : EditorStyles.miniLabel;
                EditorGUI.LabelField(cell, content, style);

                if (!header && item != null)
                {
                    if (column.ClickAction != null)
                    {
                        EditorGUIUtility.AddCursorRect(cell, MouseCursor.Link);
                    }

                    Event currentEvent = Event.current;
                    if (currentEvent.type == EventType.MouseDown && cell.Contains(currentEvent.mousePosition))
                    {
                        if (currentEvent.button == 0 && currentEvent.clickCount == 1 && column.ClickAction != null)
                        {
                            column.ClickAction(item);
                            currentEvent.Use();
                        }
                    }
                }
                x += width;
            }
        }

        private void ShowRowContextMenu(AuditResultItem item)
        {
            if (item == null) return;

            var menu = new GenericMenu();
            if (AuditUtility.ResolveObject(item) != null)
            {
                menu.AddItem(new GUIContent("定位资源/场景"), false, () => AuditUtility.Ping(item));
            }
            else
            {
                menu.AddDisabledItem(new GUIContent("定位资源/场景"));
            }
            UnityEngine.Object resource = AssetWorkbenchNavigation.ResolveResultAsset(item);
            if (resource != null && AuditPluginRuntime.Observe().enabled)
            {
                menu.AddItem(new GUIContent("资源工作台/查看资源"), false,
                    () => AssetProbeWindow.OpenWorkbench(resource));
                menu.AddItem(new GUIContent("资源工作台/加入收藏"), false,
                    () => AssetWorkbenchNavigation.AddFavorite(resource));
                AssetWorkbenchNavigation.AddAuditMenuItems(menu, resource, AssetWorkbenchNavigation.Navigate);
            }
            menu.AddSeparator(string.Empty);
            menu.AddItem(new GUIContent("复制整行数据"), false,
                () => EditorGUIUtility.systemCopyBuffer = BuildRowCopyText(item));

            string resourcePath = AuditUtility.GetResourcePath(item);
            if (string.IsNullOrEmpty(resourcePath))
            {
                menu.AddDisabledItem(new GUIContent("复制资源/场景路径"));
            }
            else
            {
                menu.AddItem(new GUIContent("复制资源/场景路径"), false,
                    () => EditorGUIUtility.systemCopyBuffer = resourcePath);
            }

            if (string.IsNullOrEmpty(item.HierarchyPath))
            {
                menu.AddDisabledItem(new GUIContent("复制物体路径"));
            }
            else
            {
                menu.AddItem(new GUIContent("复制物体路径"), false,
                    () => EditorGUIUtility.systemCopyBuffer = item.HierarchyPath);
            }

            if (string.IsNullOrEmpty(item.Detail))
            {
                menu.AddDisabledItem(new GUIContent("复制详情"));
            }
            else
            {
                menu.AddItem(new GUIContent("复制详情"), false,
                    () => EditorGUIUtility.systemCopyBuffer = item.Detail);
            }

            if (string.IsNullOrEmpty(item.DependencyPath))
            {
                menu.AddDisabledItem(new GUIContent("复制依赖链路"));
            }
            else
            {
                menu.AddItem(new GUIContent("复制依赖链路"), false,
                    () => EditorGUIUtility.systemCopyBuffer = item.DependencyPath);
            }

            string componentContext = JoinContext(item.ComponentType, item.PropertyPath);
            if (string.IsNullOrEmpty(componentContext))
            {
                menu.AddDisabledItem(new GUIContent("复制组件/属性"));
            }
            else
            {
                menu.AddItem(new GUIContent("复制组件/属性"), false,
                    () => EditorGUIUtility.systemCopyBuffer = componentContext);
            }

            if (string.IsNullOrEmpty(AuditUtility.GetFullLocation(item)))
            {
                menu.AddDisabledItem(new GUIContent("复制完整定位信息"));
            }
            else
            {
                menu.AddItem(new GUIContent("复制完整定位信息"), false,
                    () => EditorGUIUtility.systemCopyBuffer = AuditUtility.GetFullLocation(item));
            }

            menu.AddSeparator(string.Empty);
            AddBatchMenuItems(menu, $"批量操作已勾选的 {m_checkedItems.Count} 条记录/");

            menu.ShowAsContext();
        }

        private string BuildRowCopyText(AuditResultItem item)
        {
            return string.Join("\t", m_columns.Select(column =>
                (column.Getter(item) ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ')));
        }

        private void ShowSelectionMenu()
        {
            var menu = new GenericMenu();
            AddMenuItem(menu, $"勾选已选中行（{m_selectedItems.Count} 条）", m_selectedItems.Count > 0,
                () => CheckItems(GetSelectedItemsInPageOrder()));
            AddMenuItem(menu, "取消勾选已选中行", m_selectedItems.Count > 0,
                () => UncheckItems(GetSelectedItemsInPageOrder()));
            menu.AddSeparator(string.Empty);
            AddMenuItem(menu, $"勾选当前页（{m_pageItems.Count} 条）", m_pageItems.Count > 0,
                () => CheckItems(m_pageItems));
            AddMenuItem(menu, $"勾选当前筛选结果（{m_filteredItems.Count} 条）", m_filteredItems.Count > 0,
                () => CheckItems(m_filteredItems));
            AddMenuItem(menu, "反选当前页勾选", m_pageItems.Count > 0, InvertCurrentPage);
            AddMenuItem(menu, "清空勾选", m_checkedItems.Count > 0, ClearCheckedItems);
            menu.ShowAsContext();
        }

        private void ShowBatchMenu(string prefix)
        {
            var menu = new GenericMenu();
            AddBatchMenuItems(menu, prefix);
            menu.ShowAsContext();
        }

        private void AddBatchMenuItems(GenericMenu menu, string prefix)
        {
            bool hasCheckedItems = m_checkedItems.Count > 0;
            AddMenuItem(menu, prefix + "复制整行", hasCheckedItems,
                () => CopyChecked(BuildRowCopyText));
            AddMenuItem(menu, prefix + "复制资源/场景路径", hasCheckedItems,
                () => CopyChecked(AuditUtility.GetResourcePath, true));
            AddMenuItem(menu, prefix + "复制物体路径", hasCheckedItems,
                () => CopyChecked(item => item.HierarchyPath));
            AddMenuItem(menu, prefix + "复制完整定位", hasCheckedItems,
                () => CopyChecked(AuditUtility.GetFullLocation, false, "\r\n\r\n"));
            AddMenuItem(menu, prefix + "加入资源收藏", hasCheckedItems && AuditPluginRuntime.Observe().enabled,
                AddCheckedToWorkbench);
            menu.AddSeparator(prefix);
            AddMenuItem(menu, prefix + "导出选中 CSV", hasCheckedItems, () => ExportChecked("csv"));
            AddMenuItem(menu, prefix + "导出选中 JSON", hasCheckedItems, () => ExportChecked("json"));
            AddMenuItem(menu, prefix + "导出选中 TXT/简要", hasCheckedItems,
                () => ExportCheckedText(AuditTextExportMode.Brief));
            AddMenuItem(menu, prefix + "导出选中 TXT/详细", hasCheckedItems,
                () => ExportCheckedText(AuditTextExportMode.Detailed));
            AddMenuItem(menu, prefix + "定位首项", hasCheckedItems, PingFirstCheckedItem);
            menu.AddSeparator(prefix);
            AddMenuItem(menu, prefix + "清空勾选", hasCheckedItems, ClearCheckedItems);
        }

        private void AddCheckedToWorkbench()
        {
            if (!AuditPluginRuntime.Observe().enabled) return;
            if (m_checkedItems.Count > 200)
            {
                PackageDiagnostics.Log("AssetProbe", LogType.Error, "[AssetProbe] 一次最多从 200 条结果加入收藏，请缩小勾选范围。");
                return;
            }
            var resources = m_checkedItems.Select(AssetWorkbenchNavigation.ResolveResultAsset)
                .Where(target => target != null).Distinct().Take(201).ToArray();
            if (resources.Length > 200)
            {
                PackageDiagnostics.Log("AssetProbe", LogType.Error, "[AssetProbe] 一次最多收藏 200 个资源，请缩小勾选范围。");
                return;
            }
            foreach (var resource in resources)
            {
                AssetWorkbenchNavigation.AddFavorite(resource);
                if (!string.IsNullOrEmpty(AssetWorkbenchStore.Shared.LastError)) break;
            }
        }

        private static void AddMenuItem(GenericMenu menu, string path, bool enabled, GenericMenu.MenuFunction action)
        {
            if (enabled)
            {
                menu.AddItem(new GUIContent(path), false, action);
            }
            else
            {
                menu.AddDisabledItem(new GUIContent(path));
            }
        }

        private void HandleKeyboardSelection()
        {
            Event currentEvent = Event.current;
            if (currentEvent.type != EventType.KeyDown ||
                EditorGUIUtility.editingTextField ||
                string.Equals(GUI.GetNameOfFocusedControl(), SearchControlName, StringComparison.Ordinal))
            {
                return;
            }

            bool actionKey = Application.platform == RuntimePlatform.OSXEditor
                ? currentEvent.command
                : currentEvent.control;
            if (actionKey && currentEvent.keyCode == KeyCode.A && m_filteredItems.Count > 0)
            {
                SelectAllCurrentPage();
                currentEvent.Use();
            }
            else if (currentEvent.keyCode == KeyCode.Space && m_selectedItems.Count > 0)
            {
                ToggleCheckedForSelectedRows();
                currentEvent.Use();
            }
            else if (currentEvent.keyCode == KeyCode.Escape && m_selectedItems.Count > 0)
            {
                ClearSelection();
                currentEvent.Use();
            }
            else if (currentEvent.keyCode == KeyCode.Escape && m_checkedItems.Count > 0)
            {
                ClearCheckedItems();
                currentEvent.Use();
            }
        }

        private void HandleRowSelection(int index, AuditResultItem item)
        {
            if (item == null) return;

            Event currentEvent = Event.current;
            bool actionKey = Application.platform == RuntimePlatform.OSXEditor
                ? currentEvent.command
                : currentEvent.control;
            bool shift = currentEvent.shift;

            if (currentEvent.button == 1)
            {
                if (!m_selectedItems.Contains(item))
                {
                    ReplaceRowSelection(index, item);
                }
                else
                {
                    SetPrimarySelectedItem(index, item);
                }
                return;
            }

            if (currentEvent.button != 0) return;

            if (shift && m_rowSelectionAnchor != null)
            {
                SelectRowRange(m_rowSelectionAnchor, item, actionKey);
                SetPrimarySelectedItem(index, item);
                return;
            }

            if (actionKey)
            {
                if (m_selectedItems.Contains(item))
                {
                    m_selectedItems.Remove(item);
                    SelectFirstRemainingRow();
                }
                else
                {
                    m_selectedItems.Add(item);
                    SetPrimarySelectedItem(index, item);
                }
                m_rowSelectionAnchor = item;
                return;
            }

            ReplaceRowSelection(index, item);
        }

        private void ReplaceRowSelection(int index, AuditResultItem item)
        {
            m_selectedItems.Clear();
            m_selectedItems.Add(item);
            m_rowSelectionAnchor = item;
            SetPrimarySelectedItem(index, item);
        }

        private void SetPrimarySelectedItem(int index, AuditResultItem item)
        {
            m_primarySelectedItem = item;
            m_list.SetSelectedIndex(index);
        }

        private void SelectFirstRemainingRow()
        {
            AuditResultItem first = m_pageItems.FirstOrDefault(m_selectedItems.Contains);
            m_primarySelectedItem = first;
            m_list.SetSelectedIndex(first == null ? -1 : m_pageItems.IndexOf(first));
        }

        private void SelectRowRange(AuditResultItem startItem, AuditResultItem endItem, bool additive)
        {
            int startIndex = m_pageItems.IndexOf(startItem);
            int endIndex = m_pageItems.IndexOf(endItem);
            if (startIndex < 0 || endIndex < 0)
            {
                ReplaceRowSelection(m_pageItems.IndexOf(endItem), endItem);
                return;
            }

            if (!additive) m_selectedItems.Clear();
            int min = Mathf.Min(startIndex, endIndex);
            int max = Mathf.Max(startIndex, endIndex);
            for (int i = min; i <= max; i++)
            {
                m_selectedItems.Add(m_pageItems[i]);
            }
        }

        private void SelectAllCurrentPage()
        {
            m_selectedItems.Clear();
            for (int i = 0; i < m_pageItems.Count; i++)
            {
                m_selectedItems.Add(m_pageItems[i]);
            }

            if (m_pageItems.Count > 0)
            {
                m_rowSelectionAnchor = m_pageItems[0];
                SetPrimarySelectedItem(0, m_pageItems[0]);
            }
        }

        private void ToggleCheckedForSelectedRows()
        {
            IReadOnlyList<AuditResultItem> selectedItems = GetSelectedItemsInPageOrder();
            bool shouldCheck = selectedItems.Any(item => !m_checkedItems.Contains(item));
            if (shouldCheck) CheckItems(selectedItems);
            else UncheckItems(selectedItems);
        }

        private IReadOnlyList<AuditResultItem> GetSelectedItemsInPageOrder()
        {
            if (m_selectedItems.Count == 0) return Array.Empty<AuditResultItem>();
            return m_pageItems.Where(m_selectedItems.Contains).ToList();
        }

        private void SetChecked(AuditResultItem item, bool value)
        {
            if (item == null) return;
            if (value) m_checkedItems.Add(item);
            else m_checkedItems.Remove(item);
        }

        private void SetCheckedRange(AuditResultItem startItem, AuditResultItem endItem, bool value)
        {
            int startIndex = m_filteredItems.IndexOf(startItem);
            int endIndex = m_filteredItems.IndexOf(endItem);
            if (startIndex < 0 || endIndex < 0)
            {
                SetChecked(endItem, value);
                return;
            }

            int min = Mathf.Min(startIndex, endIndex);
            int max = Mathf.Max(startIndex, endIndex);
            for (int i = min; i <= max; i++)
            {
                SetChecked(m_filteredItems[i], value);
            }
        }

        private void CheckItems(IEnumerable<AuditResultItem> items)
        {
            foreach (AuditResultItem item in items) SetChecked(item, true);
        }

        private void UncheckItems(IEnumerable<AuditResultItem> items)
        {
            foreach (AuditResultItem item in items) SetChecked(item, false);
        }

        private void InvertCurrentPage()
        {
            for (int i = 0; i < m_pageItems.Count; i++)
            {
                AuditResultItem item = m_pageItems[i];
                SetChecked(item, !m_checkedItems.Contains(item));
            }
        }

        private IReadOnlyList<AuditResultItem> GetCheckedItemsInDisplayOrder()
        {
            if (m_resultSet == null || m_checkedItems.Count == 0)
            {
                return Array.Empty<AuditResultItem>();
            }

            return m_filteredItems.Where(m_checkedItems.Contains).ToList();
        }

        private void CopyChecked(Func<AuditResultItem, string> getter, bool distinct = false,
            string separator = "\r\n")
        {
            IEnumerable<string> values = GetCheckedItemsInDisplayOrder()
                .Select(getter)
                .Where(value => !string.IsNullOrEmpty(value));
            if (distinct) values = values.Distinct(StringComparer.OrdinalIgnoreCase);
            EditorGUIUtility.systemCopyBuffer = string.Join(separator, values);
        }

        private void PingFirstCheckedItem()
        {
            AuditResultItem firstItem = GetCheckedItemsInDisplayOrder().FirstOrDefault();
            if (firstItem != null) AuditUtility.Ping(firstItem);
        }

        private void ExportChecked(string extension)
        {
            AuditResultSet exportResult = CreateCheckedResultSet();
            if (exportResult == null || exportResult.Items.Count == 0) return;

            string path = EditorUtility.SaveFilePanel("导出选中审计结果", ProjectRoot(),
                SafeFileName(exportResult.Title) + "_Selected", extension);
            if (string.IsNullOrEmpty(path)) return;

            if (string.Equals(extension, "csv", StringComparison.OrdinalIgnoreCase))
            {
                AuditUtility.ExportCsv(exportResult, path);
            }
            else
            {
                AuditUtility.ExportJson(exportResult, path);
            }
        }

        private void ExportCheckedText(AuditTextExportMode mode)
        {
            AuditResultSet exportResult = CreateCheckedResultSet();
            if (exportResult == null || exportResult.Items.Count == 0) return;

            string suffix = mode == AuditTextExportMode.Brief ? "_Brief" : "_Detailed";
            string path = EditorUtility.SaveFilePanel("导出选中审计结果", ProjectRoot(),
                SafeFileName(exportResult.Title) + "_Selected" + suffix, "txt");
            if (!string.IsNullOrEmpty(path)) AuditUtility.ExportText(exportResult, path, mode);
        }

        private static string ProjectRoot()
        {
            return Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
        }

        private static string SafeFileName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "AuditResult";
            foreach (char invalid in Path.GetInvalidFileNameChars()) value = value.Replace(invalid, '_');
            return value;
        }

        private static string JoinContext(string componentType, string propertyPath)
        {
            if (string.IsNullOrEmpty(componentType)) return propertyPath ?? string.Empty;
            if (string.IsNullOrEmpty(propertyPath)) return componentType;
            return $"{componentType}.{propertyPath}";
        }

        private bool IsAggregateView()
        {
            return m_viewDefinition?.IsAggregateView == true;
        }

        private static string StatusText(AuditResultStatus status)
        {
            switch (status)
            {
                case AuditResultStatus.Error: return "错误";
                case AuditResultStatus.Warning: return "警告";
                default: return "信息";
            }
        }

        private static string Indent(int depth)
        {
            return depth <= 0 ? string.Empty : new string(' ', Mathf.Min(depth, 10) * 2) + "└ ";
        }
    }
}
