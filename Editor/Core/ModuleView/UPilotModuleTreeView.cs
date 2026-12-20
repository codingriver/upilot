// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;
#if UNITY_6000_2_OR_NEWER
using NativeTreeView = UnityEditor.IMGUI.Controls.TreeView<int>;
using NativeTreeItem = UnityEditor.IMGUI.Controls.TreeViewItem<int>;
using NativeTreeState = UnityEditor.IMGUI.Controls.TreeViewState<int>;
#else
using NativeTreeView = UnityEditor.IMGUI.Controls.TreeView;
using NativeTreeItem = UnityEditor.IMGUI.Controls.TreeViewItem;
using NativeTreeState = UnityEditor.IMGUI.Controls.TreeViewState;
#endif

namespace CodingRiver.UPilot
{
    internal sealed class UPilotModuleTreeView : NativeTreeView
    {
        private sealed class RowItem : NativeTreeItem { internal ModuleViewRow Row; }
        private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
        private readonly Dictionary<int, ModuleViewRow> _visibleRows = new();
        private int[] _expandedBeforeFilter;
        private ModuleViewSnapshot _snapshot;
        private string _query = "";
        private ModuleViewFilter _filter;

        internal UPilotModuleTreeView() : base(new NativeTreeState(), CreateHeader())
        {
            rowHeight = EditorGUIUtility.singleLineHeight + 4;
            showBorder = true;
            showAlternatingRowBackgrounds = true;
        }

        private static MultiColumnHeader CreateHeader() => new(new MultiColumnHeaderState(new[] {
            new MultiColumnHeaderState.Column { headerContent = new GUIContent("模块 / MCP 工具"),
                width = 320, minWidth = 210, autoResize = true, allowToggleVisibility = false, canSort = false },
            new MultiColumnHeaderState.Column { headerContent = new GUIContent("状态"),
                width = 138, minWidth = 110, allowToggleVisibility = false, canSort = false },
        }));

        internal ModuleViewRow Selected
        {
            get
            {
                var ids = GetSelection();
                return ids.Count > 0 && _visibleRows.TryGetValue(ids[0], out var row) ? row : null;
            }
        }

        internal static bool MatchesFilter(ModuleViewRow row, ModuleViewFilter filter) =>
            filter == ModuleViewFilter.All || row.Filter == filter;

        internal void Synchronize(ModuleViewSnapshot snapshot, string query, ModuleViewFilter filter)
        {
            query = query.Trim();
            if (ReferenceEquals(snapshot, _snapshot) && query == _query && filter == _filter && rootItem != null) return;
            bool wasSearching = _query.Length != 0;
            if (!wasSearching && query.Length != 0) _expandedBeforeFilter = GetExpanded().ToArray();
            _snapshot = snapshot; _query = query; _filter = filter;
            Reload();
            if (_query.Length != 0)
                SetExpanded(_visibleRows.Where(item => item.Value.McpName.Length == 0).Select(item => item.Key).ToArray());
            else if (wasSearching)
            {
                SetExpanded(_expandedBeforeFilter ?? Array.Empty<int>());
                _expandedBeforeFilter = null;
            }
        }

        protected override NativeTreeItem BuildRoot()
        {
            var root = new NativeTreeItem { id = 0, depth = -1, children = new List<NativeTreeItem>() };
            _visibleRows.Clear();
            if (_snapshot == null) return root;
            foreach (var module in _snapshot.Modules)
            {
                bool matches = module.Matches(_query);
                var children = module.Children.Where(tool => (matches || tool.Matches(_query)) &&
                    MatchesFilter(tool, _filter)).ToArray();
                if (children.Length == 0 && !(matches && MatchesFilter(module, _filter))) continue;
                var parent = CreateItem(module, 0, _snapshot.ToolCount.HasValue ? $"  ({module.Children.Count})" : "");
                root.AddChild(parent);
                foreach (var tool in children) parent.AddChild(CreateItem(tool, 1, ""));
            }
            return root;
        }

        private RowItem CreateItem(ModuleViewRow row, int depth, string suffix)
        {
            if (!_ids.TryGetValue(row.Key, out var id)) _ids.Add(row.Key, id = _ids.Count + 1);
            _visibleRows.Add(id, row);
            return new RowItem { id = id, depth = depth, displayName = row.Title + suffix, Row = row };
        }

        protected override bool CanMultiSelect(NativeTreeItem item) => false;

        protected override void RowGUI(RowGUIArgs args)
        {
            if (args.item is not RowItem item) return;
            for (int i = 0; i < args.GetNumVisibleColumns(); i++)
            {
                var rect = args.GetCellRect(i);
                var lineHeight = EditorGUIUtility.singleLineHeight;
                rect.y += (rect.height - lineHeight) * 0.5f;
                rect.height = lineHeight;
                if (args.GetColumn(i) == 0)
                {
                    rect.xMin += GetContentIndent(item);
                    var style = item.depth == 0 ? EditorStyles.boldLabel : EditorStyles.label;
                    EditorGUI.LabelField(rect, new GUIContent(item.displayName, item.Row.Tooltip), style);
                }
                else
                {
                    var style = args.selected ? EditorStyles.label : EditorStyles.miniLabel;
                    EditorGUI.LabelField(rect, new GUIContent(item.Row.Status, item.Row.Tooltip), style);
                }
            }
        }

        protected override void ContextClickedItem(int id)
        {
            if (!_visibleRows.TryGetValue(id, out var row) || row.McpName.Length == 0) return;
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("复制 MCP 名称"), false, () => EditorGUIUtility.systemCopyBuffer = row.McpName);
            menu.ShowAsContext();
        }
    }
}
