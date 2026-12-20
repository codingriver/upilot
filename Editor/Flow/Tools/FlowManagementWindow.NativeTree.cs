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

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private CatalogNativeTree _catalogTreeView;

        // Unity owns mouse/keyboard selection, range anchors, focus, folding and scrolling.
        private sealed class CatalogNativeTree : NativeTreeView
        {
            private readonly FlowManagementWindow _owner;
            private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
            private readonly Dictionary<int, CatalogItem> _items = new();
            private readonly HashSet<string> _matchingKeys = new(StringComparer.Ordinal);
            private readonly Dictionary<int, int> _matchingCounts = new();
            private FlowSourceCatalogFile[] _files = Array.Empty<FlowSourceCatalogFile>();
            private string _filter;
            private bool _synchronizing;
            private GUIStyle _countStyle;
            internal Vector2 ScrollPosition { get => state.scrollPos; set => state.scrollPos = value; }

            private sealed class CatalogItem : NativeTreeItem
            {
                internal FlowSourceCatalogFile File;
                internal CatalogTreeNode Node;
            }

            internal CatalogNativeTree(FlowManagementWindow owner) : base(new NativeTreeState())
            { _owner = owner; rowHeight = 21; showBorder = true; }

            internal void Synchronize(FlowSourceCatalogFile[] files, string filter)
            {
                _synchronizing = true;
                try
                {
                    filter = filter?.Trim() ?? "";
                    bool changed = !_files.SequenceEqual(files) || _filter != filter || rootItem == null;
                    if (changed)
                    {
                        _files = files; _filter = filter;
                        Reload();
                    }
                    if (_filter.Length == 0 || changed)
                    {
                        var expanded = _items.Values.Where(item => item.hasChildren && (_filter.Length > 0
                            ? _matchingKeys.Contains(item.Node.Key) : _owner.IsCatalogExpanded(item.Node.Key, item.Node.DefaultExpanded)))
                            .Select(item => item.id).ToArray();
                        if (!GetExpanded().OrderBy(id => id).SequenceEqual(expanded.OrderBy(id => id))) SetExpanded(expanded);
                    }
                    var selected = _items.Values.Where(item => _owner._catalogSelectedKeys.Contains(item.Node.Key)).Select(item => item.id).ToArray();
                    if (!GetSelection().OrderBy(id => id).SequenceEqual(selected.OrderBy(id => id))) SetSelection(selected);
                }
                finally { _synchronizing = false; }
            }

            protected override NativeTreeItem BuildRoot()
            {
                _items.Clear();
                var root = new NativeTreeItem { id = 0, depth = -1, children = new List<NativeTreeItem>() };
                if (_owner.ShowsCatalogGroups)
                    foreach (var group in GroupCatalogSuites(_files))
                    {
                        var groupItem = BuildItem(null, new CatalogTreeNode { Key = group.Key, Title = SuiteGroupTitle(group.First()) }, 0);
                        root.AddChild(groupItem);
                        foreach (var file in group) groupItem.AddChild(BuildItem(file, _owner.CatalogTree(file), 1));
                    }
                else
                    foreach (var file in _files) root.AddChild(BuildItem(file, _owner.CatalogTree(file), 0));
                return root;
            }

            private CatalogItem BuildItem(FlowSourceCatalogFile file, CatalogTreeNode node, int depth)
            {
                if (!_ids.TryGetValue(node.Key, out int id)) _ids.Add(node.Key, id = _ids.Count + 1);
                var item = new CatalogItem { id = id, depth = depth, displayName = node.ListTitle, File = file, Node = node };
                _items.Add(id, item);
                foreach (var child in _owner.CatalogChildrenInScope(node)) item.AddChild(BuildItem(file, child, depth + 1));
                return item;
            }

            protected override IList<NativeTreeItem> BuildRows(NativeTreeItem root)
            {
                var rows = new List<NativeTreeItem>();
                _matchingKeys.Clear(); _matchingCounts.Clear();
                void MatchSource(CatalogItem source, string filter)
                {
                    var children = _owner.FilterCatalogChildrenInScope(source.File, source.Node, filter);
                    if (!CatalogSourceMatches(source.File, filter) && children.Length == 0) return;
                    _matchingKeys.Add(source.Node.Key);
                    foreach (var child in children) _matchingKeys.Add(child.Key);
                    _matchingCounts[source.id] = children.Length;
                }
                void AddMatching(CatalogItem item)
                {
                    if (!_matchingKeys.Contains(item.Node.Key)) return;
                    rows.Add(item);
                    if (item.hasChildren && IsExpanded(item.id))
                        foreach (CatalogItem child in item.children) AddMatching(child);
                }
                foreach (CatalogItem item in root.children)
                {
                    if (item.File != null) MatchSource(item, _filter);
                    else
                    {
                        foreach (CatalogItem source in item.children) MatchSource(source, _filter);
                        int hitCount = item.children.Count(child => _matchingKeys.Contains(((CatalogItem)child).Node.Key));
                        if (hitCount > 0) _matchingKeys.Add(item.Node.Key);
                        _matchingCounts[item.id] = hitCount;
                    }
                    AddMatching(item);
                }
                return rows;
            }

            protected override bool CanMultiSelect(NativeTreeItem item) => item is CatalogItem;

            private static bool ExtendingSelection => Event.current != null && (Event.current.shift || EditorGUI.actionKey);

            protected override void SelectionChanged(IList<int> selectedIds)
            {
                if (_synchronizing) return;
                // Filtering alone retains selection; an ordinary selection replaces it, including hidden rows.
                var hidden = _items.Values.Where(item => ExtendingSelection && !_matchingKeys.Contains(item.Node.Key)
                    && _owner._catalogSelectedKeys.Contains(item.Node.Key)).Select(item => item.Node.Key);
                var explicitKeys = selectedIds.Where(_items.ContainsKey).Select(id => _items[id].Node.Key).ToArray();
                var keys = explicitKeys.Concat(hidden).Distinct().ToArray();
                string focus = _items.TryGetValue(state.lastClickedID, out var clicked) && keys.Contains(clicked.Node.Key)
                    ? clicked.Node.Key : explicitKeys.LastOrDefault();
                _owner.SelectCatalogRows(keys, focus, userSelection: true);
            }

            protected override void SingleClickedItem(int id)
            {
                // Native TreeView can omit SelectionChanged when the visible row was already selected.
                if (!ExtendingSelection && _items.TryGetValue(id, out var single))
                {
                    SetSelection(new[] { id });
                    _owner.SelectCatalogRows(new[] { single.Node.Key }, single.Node.Key, userSelection: true);
                    return;
                }
                if (_items.TryGetValue(id, out var item) && _owner._catalogSelectedKeys.Contains(item.Node.Key)
                    && _owner._catalogFocusedKey != item.Node.Key)
                    _owner.SelectCatalogRows(_owner.CatalogSelectedKeys, item.Node.Key, userSelection: true);
            }

            protected override void ExpandedStateChanged()
            {
                if (_synchronizing || !string.IsNullOrEmpty(_filter)) return;
                foreach (var item in _items.Values.Where(item => item.hasChildren))
                    _owner.SetCatalogExpanded(item.Node.Key, IsExpanded(item.id));
            }

            protected override void RowGUI(RowGUIArgs args)
            {
                var item = (CatalogItem)args.item;
                var current = Event.current;
                if (item.File == null)
                {
                    if ((current.type == EventType.MouseDown && current.button == 1 || current.type == EventType.ContextClick)
                        && args.rowRect.Contains(current.mousePosition))
                    {
                        if (!_owner._catalogSelectedKeys.Contains(item.Node.Key))
                        {
                            SetSelection(new[] { item.id });
                            _owner.SelectCatalogRows(new[] { item.Node.Key }, item.Node.Key, userSelection: true);
                        }
                        try { _owner.OpenNodeContext(_owner.CreateCatalogSelectionContext(_owner._gui)); }
                        catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); }
                        current.Use();
                        return;
                    }
                    float left = args.rowRect.x + GetContentIndent(item);
                    string title = item.Node.Title + " · " + _matchingCounts[item.id] + " 个套件";
                    var groupLabel = new GUIContent(title, "点击高亮运行范围；Ctrl/Cmd 可多选或取消。");
                    GUI.Label(new Rect(left, args.rowRect.y, args.rowRect.xMax - left, args.rowRect.height), groupLabel, EditorStyles.boldLabel);
                    _owner.ObserveAt("catalog-group:" + item.Node.Key, title, args.rowRect);
                    _owner.ObserveAt("catalog-foldout:" + item.Node.Key, IsExpanded(item.id).ToString(),
                        new Rect(args.rowRect.x + GetFoldoutIndent(item), args.rowRect.y, 14, args.rowRect.height));
                    return;
                }
                if ((current.type == EventType.MouseDown && current.button == 1 || current.type == EventType.ContextClick)
                    && args.rowRect.Contains(current.mousePosition))
                {
                    if (!_owner._catalogSelectedKeys.Contains(item.Node.Key))
                    {
                        SetSelection(new[] { item.id });
                        _owner.SelectCatalogRows(new[] { item.Node.Key }, item.Node.Key, userSelection: true);
                    }
                    try { _owner.OpenNodeContext(_owner.CreateCatalogSelectionContext(_owner._gui)); }
                    catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); }
                    current.Use();
                }
                _owner._catalogProgress.TryGetValue(item.Node.Key, out var progress);
                _countStyle ??= new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleRight };
                string countText = progress?.CountText ?? "";
                if (item.Node.SelectionLeaf && _owner._catalogMode == CatalogViewMode.Cases)
                    countText = progress?.Total > 0 ? (progress.Scope == "上次记录" ? "上次 " : "本次 ") + progress.Completed + "/" + progress.Total : "";
                else if (!item.Node.SelectionLeaf && (_filter.Length > 0 || _owner.HasCaseSuiteGroup || _owner.TierFiltered) && item.Node.Children.Length > 0)
                    countText = "命中 " + _matchingCounts[item.id] + "/" + item.Node.Children.Length;
                if (item.Node.SelectionLeaf && _owner._catalogMode == CatalogViewMode.Suites)
                    countText = FlowSuiteSource.TierLabel(item.Node.Tier) + (countText.Length == 0 ? "" : " · " + countText);
                var count = new GUIContent(countText, progress?.Tooltip ?? "");
                float countWidth = countText.Length == 0 ? 0 : Mathf.Clamp(_countStyle.CalcSize(count).x + 8, 40, Mathf.Max(40, args.rowRect.width * .55f));
                var countRect = new Rect(args.rowRect.xMax - countWidth - 4, args.rowRect.y, countWidth, args.rowRect.height);
                float contentX = args.rowRect.x + GetContentIndent(item);
                var circle = new Rect(contentX, args.rowRect.y + 2, 16, 16);
                DrawProgressCircle(circle, progress?.Icon ?? ProgressIcon.NotRun, progress?.Fraction ?? 0, progress?.Tooltip ?? "尚无运行记录");
                var label = new Rect(contentX + 18, args.rowRect.y, Mathf.Max(0, countRect.x - contentX - 20), args.rowRect.height);
                string rowTitle = !_owner._showCatalogTypePrefix && item.Node.TypePrefix != null
                    ? item.displayName.Substring(item.Node.TypePrefix.Length) : item.displayName;
                DrawSearchLabel(label, new GUIContent(rowTitle, item.Node.Title + "\n" + item.File.sourcePath
                    + "\nCase: " + item.Node.CaseId + (item.Node.SelectionId == null ? "" : "\nSelection: " + item.Node.SelectionId)
                    + "\n" + progress?.Tooltip), _filter);
                GUI.Label(countRect, count, _countStyle);
                _owner.ObserveAt("catalog-progress:" + item.Node.Key, progress?.Icon + " / " + countText, countRect);
                _owner.ObserveAt("catalog-row:" + item.Node.Key, rowTitle, args.rowRect);
                if (item.hasChildren)
                    _owner.ObserveAt("catalog-foldout:" + item.Node.Key, IsExpanded(item.id).ToString(),
                        new Rect(args.rowRect.x + GetFoldoutIndent(item), args.rowRect.y, 14, args.rowRect.height));
            }

            private static void DrawSearchLabel(Rect rect, GUIContent content, string search)
            {
                if (!string.IsNullOrEmpty(search) && Event.current.type == EventType.Repaint)
                {
                    var style = EditorStyles.label;
                    for (int index = content.text.IndexOf(search, StringComparison.OrdinalIgnoreCase); index >= 0;
                        index = content.text.IndexOf(search, index + search.Length, StringComparison.OrdinalIgnoreCase))
                    {
                        float left = rect.x + style.padding.left + style.CalcSize(new GUIContent(content.text.Substring(0, index))).x - style.padding.horizontal;
                        float width = style.CalcSize(new GUIContent(content.text.Substring(index, search.Length))).x - style.padding.horizontal;
                        float right = Mathf.Min(rect.xMax, left + width);
                        if (right > left) EditorGUI.DrawRect(new Rect(left, rect.y + 1, right - left, rect.height - 2), new Color(1f, .7f, .1f, .28f));
                    }
                }
                GUI.Label(rect, content, EditorStyles.label);
            }
        }

        internal NodeContext CreateCatalogSelectionContext(FlowExecutionService.CurrentSnapshot snapshot)
        {
            var selected = _sourceFiles.Where(file => CatalogVisible(file, _catalogMode)).SelectMany(file => CatalogNodes(CatalogTree(file))
                .Where(node => _catalogSelectedKeys.Contains(node.Key)).Select(node => (file, node))).ToArray();
            var hasGroups = SelectedCatalogGroupCount != 0;
            if (!hasGroups && selected.Length == 1)
            {
                var (file, node) = selected[0];
                var singleContext = CreateCatalogContext(file, node.Key == file.sourcePath ? "" : node.CaseId,
                    node.Key == file.sourcePath ? null : node.SelectionId, snapshot);
                if (_catalogMode == CatalogViewMode.Suites && !TierFiltered && node.Key == file.sourcePath)
                {
                    var wholeSuiteTargets = new[] { CaptureCatalogTarget(file, node.Children, true) };
                    singleContext.wholeSuiteTargets = wholeSuiteTargets;
                    singleContext.runWholeSuiteBlockedReason = RunSelectionBlockedReason(snapshot, CatalogBusy,
                        _sourceScanned && _sourceScannedRoot != ReadCatalogRoot(), 1, allowBusyPreflight: true);
                    singleContext.runWholeSuite = () => {
                        if (this != null && CatalogRunAdmissionOpen(wholeSuiteTargets)) _ = RunCapturedCatalogTargetsAsync(wholeSuiteTargets);
                    };
                }
                AttachCatalogSelectionActions(singleContext, snapshot);
                return singleContext;
            }
            var targets = CaptureHighlightedCatalogRunTargets();
            var sources = (hasGroups ? targets.Select(target => target.File) : selected.Select(item => item.file)).Distinct().ToArray();
            var context = new NodeContext {
                path = string.Join("\n", hasGroups ? sources.Select(file => file.sourcePath)
                    : selected.Select(item => item.node.Key == item.file.sourcePath ? item.file.sourcePath
                        : CatalogNodePath(item.file.sourcePath, item.node.CaseId, item.node.SelectionId))),
                sources = sources,
                caseIds = JoinDistinct(selected.Select(item => item.node.CaseId)),
                selectionIds = JoinDistinct(targets.SelectMany(target => (IEnumerable<string>)target.SelectionIds
                    ?? target.File.selection.Select(item => item.selection.selectionId)))
            };
            AttachCatalogSelectionActions(context, snapshot);
            if (!KnownSnapshot(snapshot) || snapshot.suite == null) return context;
            var rows = snapshot.suite.caseRuns.Where(row => targets.Any(target => {
                var origin = RuntimeOrigin(snapshot, row, target.File);
                return origin != null && SameSource(origin.sourcePath, target.File.sourcePath)
                    && (target.SelectionIds == null || target.SelectionIds.Contains(origin.selectionId)
                        || target.DefaultCaseIds?.Any(id => id == origin.caseId && origin.selectionId == FlowExecutionService.RunnerDefaultSelectionId(
                            id, target.File.selection.Select(item => item.selection.selectionId))) == true);
            })).ToArray();
            context.resultJson = ResultClipboardJson(context.path, snapshot, rows, rows.Length > 0 && rows.Length == snapshot.suite.caseRuns.Length);
            SetResultCopyDetails(context, rows);
            return context;
        }

        private void AttachCatalogSelectionActions(NodeContext context, FlowExecutionService.CurrentSnapshot snapshot)
        {
            context.selectedCount = _catalogSelectedKeys.Count;
            var targets = CaptureCurrentSelectionTargets();
            int? count = CatalogTargetCount(targets);
            context.runSelectedLabel = "运行全部" + (count.HasValue && count.Value > 0 ? "（" + count.Value + "）" : "");
            context.runSelectedBlockedReason = RunSelectionBlockedReason(snapshot, CatalogBusy,
                _sourceScanned && _sourceScannedRoot != ReadCatalogRoot(), targets.Length);
            context.runSelected = () => {
                if (this != null && CatalogRunAdmissionOpen(targets)) _ = RunCapturedCatalogTargetsAsync(targets);
            };
        }

        private bool CatalogRunAdmissionOpen(CatalogRunTarget[] targets) => !_catalogRunPreparing
            && string.IsNullOrEmpty(RunSelectionBlockedReason(ReadCurrent(), CatalogBusy,
                _sourceScanned && _sourceScannedRoot != ReadCatalogRoot(), targets.Length));
    }
}
