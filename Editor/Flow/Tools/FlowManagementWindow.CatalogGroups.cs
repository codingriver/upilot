using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private const string SuiteGroupKeyPrefix = "suite-group:";
        private const string UngroupedSuites = "其他（未分组）";

        private bool ShowsCatalogGroups => _catalogMode == CatalogViewMode.Suites && string.IsNullOrWhiteSpace(_sourceSearch);
        private int SelectedCatalogGroupCount => ShowsCatalogGroups ? _catalogSelectedKeys.Count(IsSuiteGroupKey) : 0;
        internal static bool IsSuiteGroupKey(string key) => key?.StartsWith(SuiteGroupKeyPrefix, StringComparison.Ordinal) == true;

        internal void SetCatalogSearch(string search)
        {
            if (_sourceSearch == search) return;
            _sourceSearch = search;
            if (_catalogMode == CatalogViewMode.Suites && !ShowsCatalogGroups) ClearCatalogGroupSelection();
            Repaint();
        }

        private void ClearCatalogGroupSelection()
        {
            _suiteView = _suiteView?.WithoutSuiteGroupSelections();
            if (_catalogSelectedKeys.Any(IsSuiteGroupKey))
                SelectCatalogRows(_catalogSelectedKeys.Where(key => !IsSuiteGroupKey(key)).ToArray(), _catalogFocusedKey, inspectFocused: false);
        }

        private bool HasCaseSuiteGroup => _catalogMode == CatalogViewMode.Cases && !string.IsNullOrEmpty(CurrentCatalogView.suiteGroupScope);

        internal static string SuiteGroupKey(FlowSourceCatalogFile file) => SuiteGroupKeyPrefix + SuiteGroupName(file).ToUpperInvariant();
        private static string SuiteGroupName(FlowSourceCatalogFile file) => file.preview?.document?.suiteGroup
            ?? file.validation?.document?.suiteGroup ?? "";
        private static string SuiteGroupTitle(FlowSourceCatalogFile file) =>
            string.IsNullOrEmpty(SuiteGroupName(file)) ? UngroupedSuites : SuiteGroupName(file);

        internal static IEnumerable<IGrouping<string, FlowSourceCatalogFile>> GroupCatalogSuites(IEnumerable<FlowSourceCatalogFile> files) =>
            files.GroupBy(SuiteGroupKey, StringComparer.Ordinal)
                .OrderBy(group => group.Key == SuiteGroupKeyPrefix).ThenBy(group => group.Key, StringComparer.Ordinal);

        // Legacy checkbox membership kept for callers/tests; the catalog UI now runs the highlighted selection.
        private readonly HashSet<string> _checkedSuiteRows = new(StringComparer.Ordinal);
        private int _suiteTierScope;
        private bool TierFiltered => _catalogMode == CatalogViewMode.Suites && _suiteTierScope != 0;
        private bool InScope(CatalogTreeNode node) => (!TierFiltered || node.Tier >= _suiteTierScope)
            && (!HasCaseSuiteGroup || node.SuiteMember);

        internal void SetSuiteRowChecked(string key, bool value)
        {
            if (value) _checkedSuiteRows.Add(key); else _checkedSuiteRows.Remove(key);
            Repaint();
        }

        private IEnumerable<string> MatchingHighlightedRows()
        {
            if (_catalogMode != CatalogViewMode.Suites || _catalogSelectedKeys.Count == 0) yield break;
            foreach (var file in _sourceFiles.Where(CatalogVisibleInScope))
            {
                var root = CatalogTree(file);
                bool parent = _catalogSelectedKeys.Contains(root.Key) || ShowsCatalogGroups && _catalogSelectedKeys.Contains(SuiteGroupKey(file));
                foreach (var row in FilterCatalogChildrenInScope(file, root, _sourceSearch))
                    if (parent || _catalogSelectedKeys.Contains(row.Key)) yield return row.Key;
            }
        }

        internal void CheckHighlightedMatches() => _checkedSuiteRows.UnionWith(MatchingHighlightedRows());

        internal void UncheckHighlightedMatches()
        {
            var keys = MatchingHighlightedRows().ToArray();
            if (_checkedSuiteRows.RemoveWhere(key => keys.Contains(key)) > 0) Repaint();
        }

        internal void SetSuiteTierScope(int tier)
        {
            if (_catalogMode != CatalogViewMode.Suites || tier == _suiteTierScope) return;
            if (tier != 0 && tier != FlowSuiteSource.RegressionTier && tier != FlowSuiteSource.SmokeTier)
                throw new ArgumentOutOfRangeException(nameof(tier));
            _suiteTierScope = tier;
            ClearCatalogGroupSelection();
            var valid = CatalogKeysInScope();
            int removed = _checkedSuiteRows.RemoveWhere(key => !valid.Contains(key));
            _sourceCatalogNotice = removed == 0 ? "测试范围已切换。" : $"测试范围已切换，移除了 {removed} 个范围外的历史运行项。";
            RestoreCatalogViewFromScopeChange();
        }

        private void DrawSuiteTierScope()
        {
            string title = TierFiltered ? (_suiteTierScope == FlowSuiteSource.SmokeTier ? "冒烟" : "常规回归（含冒烟）") : "全量";
            string caption = title == "常规回归（含冒烟）" ? "常规回归" : title;
            string scopeText = "范围：" + caption;
            var label = new GUIContent("套件 · " + caption,
                "测试范围：" + (TierFiltered ? title : "全量（含未定级）") + "\n点击切换浏览视图或范围；不改变当前运行。");
            if (DrawCatalogDropdown(label, out var rect, GUILayout.MinWidth(0), GUILayout.MaxWidth(144)))
                CreateSuiteTierScopeMenu().ShowAsContext();
            ObserveAt("测试范围", title, rect);
            ObserveAt("范围下拉文案", scopeText, rect);
            ObserveAt("范围下拉显示", label.text, rect);
            ObserveAt("目录视图", _catalogMode + " / " + GUI.enabled, rect);
        }

        internal GenericMenu CreateSuiteTierScopeMenu()
        {
            var menu = new GenericMenu();
            AddCatalogViewItems(menu);
            void Option(string label, int tier) => menu.AddItem(new GUIContent(label), _suiteTierScope == tier, () => SetSuiteTierScope(tier));
            Option("全量（含未定级）", 0); Option("常规回归（含冒烟）", FlowSuiteSource.RegressionTier); Option("冒烟", FlowSuiteSource.SmokeTier);
            return menu;
        }

        private bool CatalogVisibleInScope(FlowSourceCatalogFile file) => CatalogVisible(file, _catalogMode)
            && (!TierFiltered || CatalogTree(file).Children.Any(InScope))
            && (!HasCaseSuiteGroup || SuiteGroupKey(file) == CurrentCatalogView.suiteGroupScope
                && CatalogTree(file).Children.Any(node => node.SuiteMember));

        private CatalogTreeNode[] CatalogChildrenInScope(CatalogTreeNode root) => HasCaseSuiteGroup || TierFiltered
            ? root.Children.Where(InScope).ToArray() : root.Children;

        private CatalogTreeNode[] FilterCatalogChildrenInScope(FlowSourceCatalogFile file, CatalogTreeNode root, string search)
        {
            var matches = FilterCatalogChildren(file, root, search, _catalogMode);
            return HasCaseSuiteGroup || TierFiltered ? matches.Where(InScope).ToArray() : matches;
        }

        private HashSet<string> CatalogKeysInScope()
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in _sourceFiles.Where(CatalogVisibleInScope))
            {
                var root = CatalogTree(file);
                keys.Add(root.Key);
                if (ShowsCatalogGroups) keys.Add(SuiteGroupKey(file));
                foreach (var child in CatalogChildrenInScope(root)) keys.Add(child.Key);
            }
            return keys;
        }

        internal void SetCaseSuiteGroupScope(string key)
        {
            if (_catalogMode != CatalogViewMode.Cases || key == CurrentCatalogView.suiteGroupScope) return;
            CurrentCatalogView.suiteGroupScope = key;
            RestoreCatalogViewFromScopeChange();
            _ = FlushSourceCacheAsync();
        }

        private void RestoreCatalogViewFromScopeChange()
        {
            var valid = CatalogKeysInScope();
            SelectCatalogRows(_catalogSelectedKeys.Where(valid.Contains).ToArray(), _catalogFocusedKey);
            if (!BatchDetailsOpen && _catalogFocusedKey == null && _detailContent == DetailContent.Definition) InspectCatalogItem(null);
            _catalogTreeView = null;
            Repaint();
        }

        private void DrawCaseSuiteScope(FlowSourceCatalogFile[] files)
        {
            string key = CurrentCatalogView.suiteGroupScope;
            var current = string.IsNullOrEmpty(key) ? null : files.FirstOrDefault(file => SuiteGroupKey(file) == key);
            string scope = string.IsNullOrEmpty(key) ? "全部用例"
                : current != null ? SuiteGroupTitle(current) : "分组不在清单";
            string title = "范围：" + scope;
            var label = new GUIContent("用例 · " + scope,
                title + "\n只显示该组套件引用的用例定义；运行仍使用 Case 默认参数。按套件参数运行请切到「套件视图」。"
                + "\n点击切换浏览视图或范围；不改变当前运行。");
            if (DrawCatalogDropdown(label, out var rect, GUILayout.MinWidth(0), GUILayout.MaxWidth(144)))
                CreateCaseSuiteScopeMenu(files).ShowAsContext();
            ObserveAt("套件分组范围", title, rect);
            ObserveAt("范围下拉文案", title, rect);
            ObserveAt("范围下拉显示", label.text, rect);
            ObserveAt("目录视图", _catalogMode + " / " + GUI.enabled, rect);
        }

        internal GenericMenu CreateCaseSuiteScopeMenu(FlowSourceCatalogFile[] files)
        {
            string key = CurrentCatalogView.suiteGroupScope;
            var menu = new GenericMenu();
            AddCatalogViewItems(menu);
            menu.AddItem(new GUIContent("全部用例"), string.IsNullOrEmpty(key), () => SetCaseSuiteGroupScope(null));
            foreach (var group in GroupCatalogSuites(files.Where(file => file.selection.Length > 0)))
                menu.AddItem(new GUIContent(SuiteGroupTitle(group.First())), group.Key == key, () => SetCaseSuiteGroupScope(group.Key));
            return menu;
        }
    }
}
