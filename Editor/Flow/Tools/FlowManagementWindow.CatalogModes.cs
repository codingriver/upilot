using System;
using System.Linq;
using System.Runtime.Serialization;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    [Serializable, DataContract]
    internal sealed class FlowCatalogViewState
    {
        [DataMember] public string search = "", focusedKey, suiteGroupScope;
        [DataMember] public string[] selectedKeys = Array.Empty<string>();
        [DataMember] public string[] expandedKeys = Array.Empty<string>();
        [DataMember] public string[] collapsedKeys = Array.Empty<string>();
        [DataMember] public float scrollX, scrollY;

        internal FlowCatalogViewState WithoutSuiteGroupSelections()
        {
            if (selectedKeys?.Any(FlowManagementWindow.IsSuiteGroupKey) != true) return this;
            // Captured view objects may still be in the asynchronous cache write queue.
            var copy = (FlowCatalogViewState)MemberwiseClone();
            copy.selectedKeys = selectedKeys.Where(key => !FlowManagementWindow.IsSuiteGroupKey(key)).ToArray();
            if (FlowManagementWindow.IsSuiteGroupKey(focusedKey)) copy.focusedKey = null;
            return copy;
        }
    }

    public sealed partial class FlowManagementWindow
    {
        internal enum CatalogViewMode { Cases, Suites }
        [SerializeField] private CatalogViewMode _catalogMode = CatalogViewMode.Suites;
        [SerializeField] private FlowCatalogViewState _caseView = new(), _suiteView = new();
        // Local submission progress only; execution ownership remains in the Flow executor.
        private bool _catalogRunPreparing;
        internal CatalogViewMode CatalogMode => _catalogMode;

        internal static bool CanSwitchCatalogView(FlowExecutionService.CurrentSnapshot snapshot, bool preparing = false) =>
            true; // Browsing cached definitions is independent of execution admission.

        internal bool SwitchCatalogView(CatalogViewMode mode)
        {
            if (mode != CatalogViewMode.Cases && mode != CatalogViewMode.Suites) return false;
            if (mode == _catalogMode) return true;
            RememberCatalogView();
            _followCurrent = false;
            _catalogMode = mode;
            RestoreCatalogView(true);
            _ = FlushSourceCacheAsync();
            return true;
        }

        private FlowCatalogViewState CurrentCatalogView => _catalogMode == CatalogViewMode.Cases
            ? _caseView ??= new() : _suiteView ??= new();

        private void RememberCatalogView()
        {
            var scroll = _catalogTreeView?.ScrollPosition ?? new Vector2(CurrentCatalogView.scrollX, CurrentCatalogView.scrollY);
            var view = new FlowCatalogViewState {
                search = _sourceSearch, focusedKey = _catalogFocusedKey,
                suiteGroupScope = _catalogMode == CatalogViewMode.Cases ? CurrentCatalogView.suiteGroupScope : null,
                selectedKeys = _catalogSelectedKeys.Where(IsSourceViewKey).ToArray(),
                expandedKeys = _sourceExpanded.Where(IsSourceViewKey).ToArray(),
                collapsedKeys = _sourceCollapsed.Where(IsSourceViewKey).ToArray(), scrollX = scroll.x, scrollY = scroll.y
            };
            if (_catalogMode == CatalogViewMode.Cases) _caseView = view; else _suiteView = view;
        }

        private void RestoreCatalogView(bool inspect)
        {
            var view = CurrentCatalogView;
            _catalogTrees.Clear(); _catalogTreeView = null; _progressRevision++;
            _sourceSearch = view.search ?? "";
            _sourceCollapsed.Clear(); _sourceExpanded.Clear();
            _sourceCollapsed.UnionWith(view.collapsedKeys ?? Array.Empty<string>());
            _sourceExpanded.UnionWith(view.expandedKeys ?? Array.Empty<string>());
            var valid = CatalogKeysInScope();
            SelectCatalogRows((view.selectedKeys ?? Array.Empty<string>()).Where(valid.Contains), view.focusedKey, inspectFocused: inspect);
            if (inspect && !BatchDetailsOpen && _catalogFocusedKey == null) InspectCatalogItem(null);
            Repaint();
        }

        private void RestoreCatalogViews(FlowSourceCatalogCache.Snapshot snapshot, bool inspect)
        {
            if (snapshot.schemaVersion >= 3)
            {
                _caseView = snapshot.caseView ?? new(); _suiteView = snapshot.suiteView ?? new();
                _catalogMode = snapshot.catalogMode == (int)CatalogViewMode.Suites ? CatalogViewMode.Suites : CatalogViewMode.Cases;
            }
            else
            {
                FlowCatalogViewState Legacy(CatalogViewMode mode)
                {
                    var keys = _sourceFiles.Where(file => CatalogVisible(file, mode))
                        .SelectMany(file => CatalogNodes(BuildCatalogTree(file, mode))).Select(node => node.Key).ToHashSet(StringComparer.Ordinal);
                    return new FlowCatalogViewState {
                        selectedKeys = (snapshot.selectedKeys ?? Array.Empty<string>()).Where(keys.Contains).ToArray(),
                        focusedKey = snapshot.focusedKey != null && keys.Contains(snapshot.focusedKey) ? snapshot.focusedKey : null,
                        expandedKeys = snapshot.expandedKeys ?? Array.Empty<string>(), collapsedKeys = snapshot.collapsedKeys ?? Array.Empty<string>()
                    };
                }
                _caseView = Legacy(CatalogViewMode.Cases); _suiteView = Legacy(CatalogViewMode.Suites);
                _catalogMode = _caseView.focusedKey == null && _suiteView.focusedKey != null ? CatalogViewMode.Suites : CatalogViewMode.Cases;
            }
            RestoreCatalogView(inspect);
        }

        internal static bool CatalogVisible(FlowSourceCatalogFile file, CatalogViewMode mode) =>
            mode == CatalogViewMode.Cases || file.preview?.conciseYaml != true &&
            (file.selection.Length > 0 || file.validationPending || file.preview == null
                || file.preview.diagnostics.Any(item => item.severity == "error"));

        private bool CatalogMatchesView(FlowSourceCatalogFile file, string search) => CatalogVisibleInScope(file)
            && CatalogSearchMatches(file, search, _catalogMode, CatalogChildrenInScope(CatalogTree(file)));

        private static readonly GUIContent SuitesViewItem = new("套件视图（执行项与参数）", "切换到已加载的套件清单；不改变当前运行。");
        private static readonly GUIContent CasesViewItem = new("用例视图（定义，默认参数）", "切换到已加载的用例定义清单；不改变当前运行。");

        private void AddCatalogViewItems(GenericMenu menu)
        {
            menu.AddItem(SuitesViewItem, _catalogMode == CatalogViewMode.Suites, () => SwitchCatalogView(CatalogViewMode.Suites));
            menu.AddItem(CasesViewItem, _catalogMode == CatalogViewMode.Cases, () => SwitchCatalogView(CatalogViewMode.Cases));
            menu.AddSeparator("");
        }
    }
}
