using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
#if UNITY_6000_2_OR_NEWER
using RunTreeView = UnityEditor.IMGUI.Controls.TreeView<int>;
using RunTreeItem = UnityEditor.IMGUI.Controls.TreeViewItem<int>;
using RunTreeState = UnityEditor.IMGUI.Controls.TreeViewState<int>;
#else
using RunTreeView = UnityEditor.IMGUI.Controls.TreeView;
using RunTreeItem = UnityEditor.IMGUI.Controls.TreeViewItem;
using RunTreeState = UnityEditor.IMGUI.Controls.TreeViewState;
#endif

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        internal enum RunnerPane { Catalog, Run }
        [SerializeField] private RunnerPane _runnerPane;
        [SerializeField] private bool _followCurrent = true;
        [SerializeField] private bool _runFailuresOnly;
        [SerializeField] private string _seenRunSessionKey, _runSelectedKey, _runSearch = "", _clearedRunSessionKey;
        [SerializeField] private RunTreeState _runTreeState = new();
        private RunNativeTree _runTree;
        private bool _revealRunSelection;
        private string _runUnavailableKey;
        private string[] _runRestoredExpanded;
        private int _runViewGeneration;
        private FlowRunListNode _guiRunSummaryNode;
        private bool _guiLiveRunTiming;
        internal RunnerPane CurrentRunnerPane => _runnerPane;
        internal bool FollowingRun => _followCurrent;
        internal FlowRunListSession RunListSession => _runSession;

        internal void SwitchRunnerPane(RunnerPane pane)
        {
            if (pane == _runnerPane) return;
            if (ShowingResults) ShowDetailPane();
            _runViewGeneration++;
            if (_runnerPane == RunnerPane.Catalog) RememberCatalogView();
            _runnerPane = pane;
            if (pane == RunnerPane.Catalog) { _followCurrent = false; RestoreCatalogView(!BatchDetailsOpen); }
            else if (_runSession == null) _followCurrent = false;
            else if (!BatchDetailsOpen && _runSelectedKey != null) SelectRunListNode(_runSelectedKey, false);
            else if (!BatchDetailsOpen && !_runFailuresOnly) LocateCurrentRun(false, false);
            Repaint();
            _ = SaveRunSessionViewAsync();
        }
        internal void SetRunFollow(bool follow)
        {
            _followCurrent = follow;
            _runViewGeneration++;
            if (follow) { _runnerPane = RunnerPane.Run; LocateCurrentRun(false); }
            Repaint();
        }
        internal void SetRunListFilters(string search, bool failuresOnly)
        {
            if (_runSearch == search && _runFailuresOnly == failuresOnly) return;
            _runSearch = search; _runFailuresOnly = failuresOnly;
            _followCurrent = false; _revealRunSelection = false; _runViewGeneration++;
            Repaint();
        }
        private void ClearRunListFilters() { _runSearch = ""; _runFailuresOnly = false; }
        internal void LocateCurrentRun(bool enableFollow = false, bool showDetail = true)
        {
            if (_runSession == null) return;
            if (showDetail) ShowDetailPane();
            _runnerPane = RunnerPane.Run; ClearRunListFilters();
            if (enableFollow) _followCurrent = true;
            var current = CurrentCase(Latest);
            var node = _runSession.nodes.FirstOrDefault(row => !row.group && !string.IsNullOrEmpty(current?.caseInstanceId)
                    && row.caseInstanceId == current.caseInstanceId && row.suiteRunId == Latest.suite?.suiteRunId)
                ?? _runSession.nodes.FirstOrDefault(row => !row.group && (row.status == "Preparing" || row.status == "Executing" || row.status == "Running"));
            if (node != null) SelectRunListNode(node.key, false);
            Repaint();
            _revealRunSelection = true;
        }
        internal void SelectRunListNode(string key, bool manual = true)
        {
            if (!manual && BatchDetailsOpen) return;
            var node = _runSession?.nodes.FirstOrDefault(row => row.key == key);
            if (node == null) return;
            if (manual) { ShowDetailPane(); _followCurrent = false; _runViewGeneration++; }
            bool changed = _runSelectedKey != key;
            _runSelectedKey = key;
            _runUnavailableKey = null;
            if (node.group) { Repaint(); return; }
            if (node.suiteRunId == null && !string.IsNullOrEmpty(node.runId) && Latest?.run?.runId == node.runId)
            {
                _sourceDetailKey = null; _selectedLastRun = null; InvalidateHistory();
                _detailContent = DetailContent.Execution; _inspectedRunId = node.runId;
                _inspectedSuiteKey = ""; _pinnedExecution = Latest;
                Repaint(); return;
            }
            var row = !string.IsNullOrEmpty(node.suiteRunId) && Latest?.suite?.suiteRunId == node.suiteRunId
                ? Latest.suite.caseRuns.FirstOrDefault(item => item.caseInstanceId == node.caseInstanceId) : null;
            if (row != null)
            {
                if (changed || _detailContent == DetailContent.Definition || _inspectedRunId != row.runId) SelectExecution(Latest, row);
            }
            else
            {
                var record = _runSession.records.FirstOrDefault(item => item.suite.suiteRunId == node.suiteRunId
                    && item.Result.caseInstanceId == node.caseInstanceId && item.Result.runId == node.runId);
                if (record != null && (changed || _selectedLastRun != record)) SelectRunRecord(record);
                else if (record == null) _runUnavailableKey = key;
            }
            Repaint();
        }
        private bool ShowRunNodeOverview(FlowRunListNode node) => node != null && (node.group
            || string.IsNullOrEmpty(node.runId) || _runUnavailableKey == node.key);

        // Only the current executor projection names this tab. A selected pane or a retained session is not a running task.
        internal static bool ShowRunningTab(FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (!KnownSnapshot(snapshot) || snapshot.requestPending || snapshot.responsibility?.executionBlocked == true) return false;
            var batch = snapshot.sourceBatch;
            if (batch?.terminal == false && batch.cancelRequested) return false;
            if (HasCurrentExecution(snapshot)) return CanCancelExecution(snapshot) && !IsExecutionPaused(snapshot);
            return batch?.terminal == false && !string.IsNullOrEmpty(batch.batchId) && batch.status == "Running";
        }

        private void DrawRunnerPaneSwitch()
        {
            string title = ShowRunningTab(_gui) ? "运行中" : "本次运行";
            using var bar = new EditorGUILayout.HorizontalScope(EditorStyles.toolbar);
            bool catalog = _runnerPane == RunnerPane.Catalog;
            bool pickCatalog = GUILayout.Toggle(catalog, "用例清单", EditorStyles.toolbarButton, GUILayout.Width(74));
            Rect catalogTab = GUILayoutUtility.GetLastRect();
            bool pickRun = GUILayout.Toggle(!catalog, title, EditorStyles.toolbarButton, GUILayout.Width(74));
            DrawTabUnderline(catalog ? catalogTab : GUILayoutUtility.GetLastRect());
            Observe("运行页签", title);
            ObserveAt("清单视图", _runnerPane.ToString(), bar.rect);
            if ((!catalog && pickCatalog) || (catalog && pickRun))
            {
                SwitchRunnerPane(catalog ? RunnerPane.Run : RunnerPane.Catalog);
                GUIUtility.ExitGUI();
            }
        }
        private void DrawRunList()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            bool live = RunSessionKey(_gui) == _guiRunSession?.key && HasPriorityExecution(_gui);
            if (live)
            {
                bool follow = GUILayout.Toggle(_followCurrent, "跟随运行", EditorStyles.toolbarButton);
                if (follow != _followCurrent) SetRunFollow(follow);
                if (GUILayout.Button(new GUIContent("定位当前", "清除运行筛选并定位当前项，不改变跟随开关。"), EditorStyles.toolbarButton)) LocateCurrentRun();
            }
            else
            {
                GUILayout.Label(_guiRunSession?.terminal == true ? "本次结果已保留" : "保留快照 · 当前状态待确认", EditorStyles.miniLabel);
                using (new EditorGUI.DisabledScope(!KnownSnapshot(_gui) || HasPriorityExecution(_gui)))
                    if (GUILayout.Button("清除显示记录", EditorStyles.toolbarButton)) ClearRunSession();
            }
            EditorGUILayout.EndHorizontal();
            Observe("跟随运行", _followCurrent.ToString());
            if (live) DrawCurrentRunBar();
            _runTree ??= new RunNativeTree(this, _runTreeState);
            _runTree.Synchronize(_guiRunSession?.nodes ?? Array.Empty<FlowRunListNode>(), _runSearch, _runFailuresOnly);
            using (new EditorGUILayout.HorizontalScope())
            {
                string search = EditorGUILayout.TextField(_runSearch, EditorStyles.toolbarSearchField, GUILayout.MinWidth(32), GUILayout.ExpandWidth(true));
                var label = new GUIContent("仅失败 " + _runTree.FailureCount, "本次运行中失败、超时或中止的测试项总数。可与搜索叠加，不含通过的预期负例。");
                bool failuresOnly = GUILayout.Toggle(_runFailuresOnly, label, EditorStyles.miniButton, GUILayout.ExpandWidth(false));
                Observe("仅失败", label.text);
                SetRunListFilters(search, failuresOnly);
            }
            if (_revealRunSelection) { _runTree.RevealSelected(); _revealRunSelection = false; }
            Rect rect = GUILayoutUtility.GetRect(0, 10000, 60, 10000, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
            _runTree.OnGUI(rect);
            if (_runFailuresOnly && _runTree.GetRows().Count == 0)
            {
                string empty = _runTree.FailureCount == 0 ? "本次运行暂无失败测试项。" : "没有与搜索匹配的失败测试项。";
                GUI.Label(rect, empty, EditorStyles.centeredGreyMiniLabel);
                ObserveAt("失败筛选空状态", empty, rect);
            }
            ObserveAt("运行清单树", _guiRunSession?.key, rect);
        }
        private static bool ActiveRunStatus(string status) => status == "Preparing" || status == "Prepared"
            || status == "Executing" || status == "Starting" || status == "Finalizing" || status == "Running";

        private FlowRunListNode CurrentRunNode()
        {
            if (_guiRunSession == null) return null;
            var current = CurrentCase(_gui);
            if (current != null && ActiveRunStatus(current.status))
            {
                var match = _guiRunSession.nodes.FirstOrDefault(row => !row.group
                    && row.caseInstanceId == current.caseInstanceId && row.suiteRunId == _gui.suite?.suiteRunId);
                if (match != null && ActiveRunStatus(match.status)) return match;
            }
            return _guiRunSession.nodes.FirstOrDefault(row => !row.group && ActiveRunStatus(row.status));
        }

        private void DrawCurrentRunBar()
        {
            var node = CurrentRunNode();
            if (node == null) return;
            string status = VisibleNodeStatus(node);
            var timing = VisibleNodeTiming(node);
            string elapsed = timing.Text + (timing.state == FlowRunTimingState.Frozen ? "*" : "");
            var icon = status == "Preparing" || status == "Executing" || status == "Starting" || status == "Finalizing"
                ? ProgressIcon.Running : ResultIcon(status);
            using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox))
            {
                Rect circle = GUILayoutUtility.GetRect(16, 18, GUILayout.Width(16));
                DrawProgressCircle(circle, icon, 0, status);
                GUILayout.Label("当前", EditorStyles.miniBoldLabel, GUILayout.Width(28));
                var label = new GUIContent(node.ListTitle,
                    node.title + "\n" + RunNodeStatus(status, node.expectedFailureMatched)
                    + (string.IsNullOrEmpty(node.sourcePath) ? "" : "\n" + node.sourcePath)
                    + "\n点击定位当前运行项。");
                if (GUILayout.Button(label, EditorStyles.label, GUILayout.MinWidth(0), GUILayout.ExpandWidth(true)))
                {
                    _revealRunSelection = true;
                    SelectRunListNode(node.key, false);
                }
                GUILayout.Label(new GUIContent(elapsed, timing.Label("测试项耗时")), EditorStyles.miniLabel, GUILayout.Width(52));
            }
            Observe("当前运行条目", node.ListTitle);
            Observe("当前运行条目状态", status);
        }

        private async void ClearRunSession()
        {
            if (!KnownSnapshot(Latest) || HasPriorityExecution(Latest)) return;
            ResetResultOverview();
            _runViewGeneration++;
            _clearedRunSessionKey = _runSession?.key;
            var marker = new FlowRunListSession { key = _clearedRunSessionKey, projectRoot = FlowProjectRoot, terminal = true, cleared = true };
            _runSession = _guiRunSession = null; _runTree = null; _runnerPane = RunnerPane.Catalog; _followCurrent = false;
            s_runSession = marker; s_runSessionStamp = RunSessionStamp(marker);
            RestoreCatalogView(true); Repaint();
            if (!RestoreCatalogOnOpen) return;
            try { await RunSessionCache.SaveAsync(marker); }
            catch (Exception error) { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Session", "清除运行清单显示缓存", error); }
        }
        private void DrawRunNodeOverview(FlowRunListNode node)
        {
            GUILayout.Label(node.title ?? "运行条目", EditorStyles.boldLabel);
            if (node.group)
            {
                var children = _guiRunSession.nodes.Where(row => row.parent == node.key).ToArray();
                EditorGUILayout.LabelField("本次执行范围", children.Length + " 个已知实例");
                EditorGUILayout.LabelField("已结束实例", RunGroupCount(children));
                EditorGUILayout.LabelField("结果", RunNodeStatus(VisibleNodeStatus(node), node.expectedFailureMatched));
                foreach (var child in children)
                    if (GUILayout.Button(child.title + " · " + RunNodeStatus(VisibleNodeStatus(child), child.expectedFailureMatched), EditorStyles.label)) SelectRunListNode(child.key);
            }
            else
            {
                EditorGUILayout.LabelField("状态", RunNodeStatus(VisibleNodeStatus(node), node.expectedFailureMatched));
                var source = _guiRunSession?.batch?.items?.FirstOrDefault(item => item.id == node.itemId);
                if (node.status == "Aborted" && source != null && node.result == null)
                    EditorGUILayout.HelpBox(source.detail + "\n清理" + VerificationText(source.cleanupOutcome) + " · 证据" + VerificationText(source.evidenceOutcome)
                        + "\n" + source.errorCode, MessageType.Warning);
                else EditorGUILayout.HelpBox(string.IsNullOrEmpty(node.runId) ? "尚无已启动的运行实例；动态内容在运行准备完成后显示。"
                    : "此实例的步骤快照或报告声明不可用，保留运行摘要。", MessageType.Info);
            }
            if (!string.IsNullOrEmpty(node.sourcePath)) EditorGUILayout.LabelField("来源", node.sourcePath, EditorStyles.wordWrappedMiniLabel);
            Observe("运行概览", node.title);
        }
        private string VisibleNodeStatus(FlowRunListNode node) =>
            _guiRunSession?.terminal == false && !HasPriorityExecution(_gui) && !RunNodeFinished(node.status) ? "PendingConfirmation" : node.status;

        private FlowRunTiming VisibleNodeTiming(FlowRunListNode node) =>
            node.timing.state == FlowRunTimingState.Running && !_guiLiveRunTiming ? node.timing.Freeze() : node.timing;

        internal static string RunNodeStatus(string status, bool expectedFailureMatched = false) => expectedFailureMatched && (status == "Succeeded" || status == "SucceededWithWarnings")
            ? "通过（符合预期）" : status switch {
            "Waiting" or "NotRun" => "等待执行", "Preparing" => "准备中", "Prepared" => "已准备",
            "Starting" => "正在接纳", "Executing" or "Running" => "运行中", "Finalizing" => "收尾中",
            "PendingConfirmation" => "状态待确认", "Unverified" => "结果未核验",
            _ => OutcomeText(status)
        };
        private static string RunGroupCount(FlowRunListNode[] children) => children.Any(row => row.pendingExpansion)
            ? "已生成 " + children.Count(row => !row.pendingExpansion) + "，总数待确定"
            : children.Count(row => RunNodeFinished(row.status)) + "/" + children.Length + " 实例";

        private sealed class RunNativeTree : RunTreeView
        {
            private readonly FlowManagementWindow _owner;
            private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
            private readonly Dictionary<int, FlowRunListNode> _nodes = new();
            private FlowRunListNode[] _rows = Array.Empty<FlowRunListNode>();
            private string _structure, _filter;
            private bool _sync, _failuresOnly;
            private HashSet<string> _failedKeys = new(StringComparer.Ordinal);
            internal int FailureCount => _failedKeys.Count;
            private GUIStyle _count;
            private readonly Dictionary<string, string> _groupCounts = new(StringComparer.Ordinal);
            internal RunNativeTree(FlowManagementWindow owner, RunTreeState state) : base(state)
            { _owner = owner; rowHeight = 23; showBorder = true; }
            internal void Synchronize(FlowRunListNode[] rows, string filter, bool failuresOnly)
            {
                bool filterChanged = _failuresOnly != failuresOnly;
                if (ReferenceEquals(_rows, rows) && _filter == filter && !filterChanged && rootItem != null)
                { SynchronizeSelection(); return; }
                if (!ReferenceEquals(_rows, rows))
                {
                    // Use each occurrence's effective outcome, never the raw error behind an expected pass.
                    var failed = new HashSet<string>(rows.Where(row => !row.group && ResultIcon(row.status) == ProgressIcon.Failed)
                        .Select(row => row.key), StringComparer.Ordinal);
                    filterChanged |= failuresOnly && !_failedKeys.SetEquals(failed);
                    _failedKeys = failed;
                    _groupCounts.Clear();
                    foreach (var group in rows.Where(row => row.parent != null).GroupBy(row => row.parent))
                        _groupCounts[group.Key] = RunGroupCount(group.ToArray());
                }
                _rows = rows; _filter = filter; _failuresOnly = failuresOnly;
                string structure = string.Join("|", rows.Select(row => row.key + ":" + row.parent + ":" + row.title + ":" + row.ListTitle
                    + ":" + row.caseId + ":" + row.selectionId));
                _sync = true;
                try
                {
                    if (rootItem == null || structure != _structure || filterChanged) { _structure = structure; Reload(); }
                    else foreach (var row in rows) if (_ids.TryGetValue(row.key, out int id)) _nodes[id] = row;
                    searchString = filter ?? "";
                    if (_owner._runRestoredExpanded != null)
                    {
                        SetExpanded(_owner._runRestoredExpanded.Where(_ids.ContainsKey).Select(key => _ids[key]).ToArray());
                        _owner._runRestoredExpanded = null;
                    }
                    SynchronizeSelection();
                }
                finally { _sync = false; }
            }
            private void SynchronizeSelection()
            {
                bool wasSync = _sync; _sync = true;
                try
                {
                    if (_owner._runSelectedKey != null && _ids.TryGetValue(_owner._runSelectedKey, out int selected)
                        && (GetSelection().Count != 1 || GetSelection()[0] != selected)) SetSelection(new[] { selected });
                }
                finally { _sync = wasSync; }
            }
            protected override RunTreeItem BuildRoot()
            {
                _nodes.Clear();
                var root = new RunTreeItem { id = 0, depth = -1, children = new List<RunTreeItem>() };
                var groups = new Dictionary<string, RunTreeItem>(StringComparer.Ordinal);
                foreach (var row in _rows)
                {
                    if (!_ids.TryGetValue(row.key, out int id)) _ids.Add(row.key, id = _ids.Count + 1);
                    _nodes[id] = row;
                    var item = new RunTreeItem { id = id, depth = row.parent == null ? 0 : 1, displayName = row.ListTitle };
                    if (row.parent != null && groups.TryGetValue(row.parent, out var parent)) parent.AddChild(item); else root.AddChild(item);
                    if (row.group) groups[row.key] = item;
                }
                return root;
            }
            protected override IList<RunTreeItem> BuildRows(RunTreeItem root)
            {
                var rows = new List<RunTreeItem>();
                bool Matches(RunTreeItem item) => string.IsNullOrWhiteSpace(_filter) || (item.displayName + " " + _nodes[item.id].title + " "
                    + _nodes[item.id].caseId + " " + _nodes[item.id].selectionId + " " + _nodes[item.id].sourcePath)
                    .Contains(_filter, StringComparison.OrdinalIgnoreCase);
                bool Eligible(RunTreeItem item) => !_failuresOnly || _failedKeys.Contains(_nodes[item.id].key);
                foreach (var parent in root.children)
                {
                    bool match = Matches(parent);
                    if (!_nodes[parent.id].group)
                    {
                        if (match && Eligible(parent)) rows.Add(parent);
                        continue;
                    }
                    var children = parent.children?.Where(child => Eligible(child) && (match || Matches(child))).ToArray() ?? Array.Empty<RunTreeItem>();
                    if (children.Length == 0 && (_failuresOnly || !match)) continue;
                    rows.Add(parent);
                    if (_failuresOnly || IsExpanded(parent.id) || !string.IsNullOrWhiteSpace(_filter)) rows.AddRange(children);
                }
                return rows;
            }
            protected override bool CanMultiSelect(RunTreeItem item) => false;
            internal string[] ExpandedKeys() => GetExpanded().Where(_nodes.ContainsKey).Select(id => _nodes[id].key).ToArray();
            protected override void SelectionChanged(IList<int> ids)
            { if (!_sync && ids.Count > 0 && _nodes.TryGetValue(ids[0], out var node)) _owner.SelectRunListNode(node.key); }
            protected override void SingleClickedItem(int id)
            {
                // TreeView does not raise SelectionChanged when the user clicks the already selected row.
                if ((_owner.ShowingResults || _owner.BatchDetailsOpen) && _nodes.TryGetValue(id, out var node)) _owner.SelectRunListNode(node.key);
            }
            internal void RevealSelected()
            {
                if (_owner._runSelectedKey == null || !_ids.TryGetValue(_owner._runSelectedKey, out int id)) return;
                var row = _nodes[id];
                if (row.parent != null && _ids.TryGetValue(row.parent, out int parent)) SetExpanded(parent, true);
                FrameItem(id);
            }
            protected override void RowGUI(RowGUIArgs args)
            {
                var node = _nodes[args.item.id];
                _owner.HandleNodeContext(args.rowRect, () => {
                    _owner.SelectRunListNode(node.key);
                    return _owner.CreateRunListContext(node);
                });
                float x = args.rowRect.x + GetContentIndent(args.item);
                _count ??= new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleRight };
                string status = _owner.VisibleNodeStatus(node);
                string count = node.group ? _groupCounts.GetValueOrDefault(node.key, "0/0 实例") : RunNodeStatus(status, node.expectedFailureMatched);
                var timing = _owner.VisibleNodeTiming(node);
                string elapsed = timing.Text + (timing.state == FlowRunTimingState.Frozen ? "*" : "");
                string timingHint = timing.Label(node.group ? "Suite 耗时" : "测试项耗时");
                float elapsedWidth = Mathf.Max(64, _count.CalcSize(new GUIContent(elapsed)).x + 10);
                var elapsedRect = new Rect(args.rowRect.xMax - elapsedWidth, args.rowRect.y, elapsedWidth - 4, args.rowRect.height);
                float countWidth = Mathf.Clamp(_count.CalcSize(new GUIContent(count)).x + 8, 60, Mathf.Max(60, (args.rowRect.width - elapsedWidth) * .65f));
                var countRect = new Rect(elapsedRect.x - countWidth, args.rowRect.y, countWidth - 4, args.rowRect.height);
                var icon = status == "Preparing" || status == "Executing" || status == "Starting" || status == "Finalizing" ? ProgressIcon.Running
                    : status == "Waiting" || status == "Prepared" ? ProgressIcon.NotRun : ResultIcon(status);
                DrawProgressCircle(new Rect(x, args.rowRect.y + 3, 16, 16), icon, 0, count);
                GUI.Label(new Rect(x + 18, args.rowRect.y, Mathf.Max(0, countRect.x - x - 20), args.rowRect.height),
                    new GUIContent(args.item.displayName, node.title + (string.IsNullOrEmpty(node.selectionId) ? "" : "\nSelection: " + node.selectionId)
                        + "\n" + node.sourcePath + "\n" + node.runId + "\n" + timingHint), EditorStyles.label);
                GUI.Label(countRect, count, _count);
                GUI.Label(elapsedRect, new GUIContent(elapsed, node.title + "\n" + timingHint), _count);
                _owner.ObserveAt("run-list-row:" + node.key, args.item.displayName + " / " + count, args.rowRect);
                _owner.ObserveAt("run-list-elapsed:" + node.key, timing.Label("耗时"), elapsedRect);
            }
        }
    }
}
