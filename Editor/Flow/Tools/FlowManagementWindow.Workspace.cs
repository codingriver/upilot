using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private DateTime _lastSourceScanAt;
        // 只持久化用户查看的位置；重载后由执行器提供新的运行状态和计划。
        [SerializeField] private string _inspectedRunId = "", _inspectedSuiteKey = "";
        [SerializeField] private string _inspectedCaseId = "", _selectedWorkspaceStep = "";
        [SerializeField] private Vector2 _detailScroll;
        [NonSerialized] private FlowExecutionService.CurrentSnapshot _detailObservation;
        private bool _guiPriorityExecution;
        private int _guiCatalogSelectionCount;
        private string _guiCatalogFocusedTitle;
        private string _guiDetailKey, _guiCaseId, _guiRunId, _guiSuiteKey, _guiSuiteNotice;
        internal enum ExecutionSlotKind { RunSelected, RunFiltered, Preparing, StopRun, StopBatch, Reset, Busy }
        private readonly struct ExecutionSlotView
        {
            internal readonly ExecutionSlotKind Kind;
            internal readonly string Label, Tooltip;
            internal readonly bool Enabled;
            internal ExecutionSlotView(ExecutionSlotKind kind, string label, string tooltip, bool enabled)
            {
                Kind = kind; Label = label; Tooltip = tooltip; Enabled = enabled;
            }
        }
        private ExecutionSlotView _guiExecutionSlot;
        private CatalogRunTarget[] _guiSelectedRunTargets = Array.Empty<CatalogRunTarget>();
        private CatalogRunTarget[] _guiFilteredRunTargets = Array.Empty<CatalogRunTarget>();
        private int? _guiSelectedRunCount, _guiFilteredRunCount, _guiHiddenRunCount;
        private string _guiRunBlockedReason = "", _guiFilteredRunBlockedReason = "";
        private string _guiRunSelectionText = "", _guiRunMatchedText = "", _guiCatalogMatchText = "";
        private bool _guiCatalogRootChanged;
        private FlowCase _displayedCase;
        private readonly Dictionary<string, string> _omittedPlanNodes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _attentionPublicGroups = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _displayedNodeSources = new(StringComparer.Ordinal);
        private readonly HashSet<string> _collapsedPlanGroups = new(StringComparer.Ordinal);
        private readonly HashSet<string> _expandedPrepareRules = new(StringComparer.Ordinal);
        private readonly HashSet<string> _expandedInputGroups = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _inputParameterCounts = new(StringComparer.Ordinal);
        private FlowAction[] _normalDisplayActions = Array.Empty<FlowAction>();
        private FlowAction[] _finallyDisplayActions = Array.Empty<FlowAction>();
        private Rect _hardResetButtonRect;
        private Vector2 _hardResetPointerPosition;

        internal bool ViewingExecution => _detailContent != DetailContent.Definition;
        internal string InspectedRunId => _inspectedRunId;
        internal string InspectedCatalogKey => _sourceDetailKey ?? "";

        internal void InspectCurrentExecution()
        {
            ShowDetailPane();
            var snapshot = Latest;
            if (_runnerPane == RunnerPane.Catalog) RememberCatalogView();
            _runnerPane = RunnerPane.Run; _followCurrent = true; ClearRunListFilters();
            if (InspectPriorityExecution(snapshot)) return;
            if (!CanInspectExecution(snapshot) && snapshot?.sourceBatch?.terminal != false) return;
            _sourceDetailKey = null;
            _inspectedSuiteKey = SuiteHistoryIdentity(snapshot?.suite);
            _inspectedRunId = CurrentCase(snapshot)?.runId ?? snapshot?.run?.runId ?? "";
            ++_detailSelectionGeneration;
            ResetDetailExpansion();
            if (CurrentCase(snapshot) is { } item) SelectExecution(snapshot, item);
            else _detailContent = DetailContent.Execution;
            Repaint();
        }

        internal void InspectCatalogItem(string key, string caseId = "", bool preferDefinition = false)
        {
            if (ShowingResults) ShowDetailPane();
            _followCurrent = false;
            _sourceDetailKey = key;
            _inspectedCaseId = caseId;
            _inspectedRunId = "";
            _inspectedSuiteKey = "";
            _pinnedExecution = null;
            _selectedLastRun = null;
            _detailContent = DetailContent.Definition;
            ++_detailSelectionGeneration;
            InvalidateHistory();
            ResetDetailExpansion();
            if (preferDefinition) RequestLastRunSelection(); // Load choices without replacing the definition the user just browsed.
            else SelectCatalogDefault();
            Repaint();
        }

        internal FlowStepSuiteCaseResult FindCatalogRun(FlowExecutionService.CurrentSnapshot snapshot,
            FlowSourceCatalogFile file, string caseId, string selectionId)
        {
            if (!KnownSnapshot(snapshot) || snapshot.suite == null || selectionId == null) return null;
            var matches = snapshot.suite.caseRuns.Where(item => {
                var origin = RuntimeOrigin(snapshot, item, file);
                return origin != null && SameSource(origin.sourcePath, file.sourcePath)
                    && origin.caseId == caseId && origin.selectionId == selectionId;
            }).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        internal void InspectCaseRun(FlowExecutionService.CurrentSnapshot snapshot, FlowStepSuiteCaseResult item)
        {
            ShowDetailPane();
            _followCurrent = false;
            _sourceDetailKey = null;
            ++_detailSelectionGeneration;
            ResetDetailExpansion();
            SelectExecution(snapshot, item);
            Repaint();
        }

        private static FlowStepSuiteCaseResult CurrentCase(FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (snapshot?.initialized != true || !string.IsNullOrEmpty(snapshot.error)) return null;
            var suite = snapshot.suite;
            if (suite?.caseRuns == null || suite.caseRuns.Length == 0) return null;
            if (suite.terminal)
            {
                for (int index = suite.caseRuns.Length - 1; index >= 0; index--)
                {
                    var item = suite.caseRuns[index];
                    if (!string.IsNullOrEmpty(item.runId) && (item.startedAtUtcMs > 0 || item.finishedAtUtcMs > 0)
                        && item.status != "NotRun" && item.status != "Skipped") return item;
                }
                return null;
            }
            return suite.caseRuns[Math.Min(Math.Max(0, suite.cursor), suite.caseRuns.Length - 1)];
        }

        private void AcceptWorkspaceSnapshot(FlowExecutionService.CurrentSnapshot snapshot)
        {
            _progressRevision++;
            if (!KnownSnapshot(snapshot))
            {
                if (HasConfirmedTerminalBatch(snapshot))
                {
                    AcceptRunSessionSnapshot(snapshot);
                    if (_runnerPane == RunnerPane.Run && _runSelectedKey != null) SelectRunListNode(_runSelectedKey, false);
                }
                return;
            }
            AcceptRunSessionSnapshot(snapshot);
            RememberLastRuns(snapshot);
            InspectPriorityExecution(snapshot);
            if (!_followCurrent && _runnerPane == RunnerPane.Run && _runUnavailableKey != null)
                SelectRunListNode(_runUnavailableKey, false);
            UpdatePinnedExecution(snapshot);
        }

        private static bool HasPriorityExecution(FlowExecutionService.CurrentSnapshot snapshot) =>
            KnownSnapshot(snapshot) && (snapshot.busy || snapshot.sourceBatch?.terminal == false);

        private bool InspectPriorityExecution(FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (!HasPriorityExecution(snapshot) || !_followCurrent || _runnerPane != RunnerPane.Run) return false;
            // Keep the case detail that was visible before the batch details opened; the batch view owns the right pane.
            if (BatchDetailsOpen) return true;
            var current = snapshot.requestPending ? null : CurrentCase(snapshot);
            var node = _runSession?.nodes.FirstOrDefault(row => !row.group && current != null
                    && row.caseInstanceId == current.caseInstanceId && row.suiteRunId == snapshot.suite?.suiteRunId)
                ?? _runSession?.nodes.FirstOrDefault(row => !row.group && (row.status == "Preparing" || row.status == "Executing"));
            if (node != null && node.key != _runSelectedKey) { _runSelectedKey = node.key; _revealRunSelection = true; }
            _runUnavailableKey = null;
            bool directRun = current == null && snapshot.suite == null && !snapshot.requestPending && snapshot.run != null;
            string runId = current?.runId ?? (directRun ? snapshot.run.runId : ""), suiteKey = current == null ? "" : SuiteHistoryIdentity(snapshot.suite);
            if (_detailContent != DetailContent.Execution || _inspectedRunId != runId || _inspectedSuiteKey != suiteKey
                || !string.IsNullOrEmpty(_sourceDetailKey))
            {
                ++_detailSelectionGeneration;
                _sourceDetailKey = null;
                ResetDetailExpansion();
                if (current != null) SelectExecution(snapshot, current);
                else if (directRun)
                {
                    InvalidateHistory(); _selectedLastRun = null; _detailContent = DetailContent.Execution;
                    _inspectedRunId = runId; _inspectedSuiteKey = ""; _pinnedExecution = snapshot;
                }
                else
                {
                    InvalidateHistory();
                    _detailContent = DetailContent.Execution;
                    _selectedLastRun = null;
                    _pinnedExecution = null;
                    _inspectedRunId = _inspectedSuiteKey = "";
                }
                Repaint();
            }
            return true;
        }

        private void CaptureWorkspaceGui()
        {
            _guiCatalogSelectionCount = _catalogSelectedKeys.Count;
            _guiCatalogFocusedTitle = _catalogFocusedTitle;
            _guiRuntimeOrigins = _runtimeOrigins;
            CaptureCatalogProgress(_gui, _sourceCatalogGui.Files);
            _guiPriorityExecution = HasPriorityExecution(_gui);
            _guiRunSession = _runSession;
            _guiLiveRunTiming = _guiPriorityExecution && _guiRunSession != null && RunSessionKey(_gui) == _guiRunSession.key;
            _guiBatchTiming = ProjectBatchTiming(_gui, _guiRunSession, _batchPreparationStartedAtUtcMs, _clearedRunSessionKey);
            if (BatchDetailsOpen && _guiBatchTiming.batch == null) DismissBatchDetails();
            // A live batch detail becomes the terminal result view once its sealed result is readable.
            else if (BatchDetailsOpen && CanViewResults(_gui)) ShowRightPane(RightPaneMode.Results);
            _guiResults = ShowingResults && CanViewResults(_gui) ? _results : null;
            var runNode = _runnerPane == RunnerPane.Run ? _guiRunSession?.nodes.FirstOrDefault(row => row.key == _runSelectedKey) : null;
            _guiRunSummaryNode = ShowRunNodeOverview(runNode) ? runNode : null;
            _guiDetailKey = _sourceDetailKey;
            _guiCaseId = _inspectedCaseId;
            _guiRunId = _inspectedRunId;
            _guiSuiteKey = _inspectedSuiteKey;
            _guiSuiteNotice = _suiteNotice;
            _guiDetailContent = _detailContent;
            _guiDetailTarget = DetailTarget;
            _guiPinnedExecution = _pinnedExecution;
            _guiDetailChoices = DetailChoices();
            _guiLastRun = _selectedLastRun;
            _guiLastRunNotice = _lastRunNotice;
            _guiLastRunLoading = _lastRunCancellation != null || _historyCancellation != null;
            _detailObservation = _guiPinnedExecution?.run?.runId == _guiRunId ? _guiPinnedExecution : null;
            CaptureExecutionSlot();
        }

        private void CaptureExecutionSlot()
        {
            var gui = _sourceCatalogGui;
            _guiCatalogRootChanged = _sourceScanned && _sourceScannedRoot != ReadCatalogRoot();
            _guiSelectedRunTargets = CaptureCurrentSelectionTargets();
            _guiSelectedRunCount = CatalogTargetCount(_guiSelectedRunTargets);
            _guiFilteredRunTargets = CaptureCatalogRunTargets(true, _sourceSearch);
            _guiFilteredRunCount = CatalogTargetCount(_guiFilteredRunTargets);
            _guiHiddenRunCount = CatalogHiddenRunCount(_guiSelectedRunTargets, _sourceSearch);
            _guiRunBlockedReason = RunSelectionBlockedReason(_gui, gui?.Busy == true, _guiCatalogRootChanged,
                _guiSelectedRunTargets.Length);
            _guiFilteredRunBlockedReason = RunSelectionBlockedReason(_gui, gui?.Busy == true, _guiCatalogRootChanged,
                _guiFilteredRunTargets.Length);
            _guiRunSelectionText = RunSelectionScopeText();
            int visibleSources = (gui?.Files ?? Array.Empty<FlowSourceCatalogFile>())
                .Count(file => CatalogMatchesView(file, _sourceSearch));
            string filteredCountText = _guiFilteredRunCount.HasValue
                ? _guiFilteredRunCount.Value + (_catalogMode == CatalogViewMode.Cases ? " 个用例" : " 个测试项")
                : "执行数量待确定";
            _guiRunMatchedText = "命中 " + visibleSources + " 个来源 · " + filteredCountText;
            _guiCatalogMatchText = _guiRunMatchedText
                + (_guiCatalogSelectionCount > 0 ? " · 已高亮 " + _guiCatalogSelectionCount : "");
            _guiExecutionSlot = BuildExecutionSlot(_gui);
        }

        private string RunSelectionScopeText()
        {
            string text = _guiSelectedRunCount.HasValue ? "已高亮 " + _guiSelectedRunCount.Value
                + (_catalogMode == CatalogViewMode.Cases ? " 个用例" : " 个执行项") : "高亮内容的执行数量待确定";
            if (!_guiHiddenRunCount.HasValue) text += "（含筛选隐藏内容，数量待确定）";
            else if (_guiHiddenRunCount.Value > 0) text += "（含筛选隐藏项 " + _guiHiddenRunCount.Value + "）";
            return text;
        }

        private string SelectedRunLabel() => _guiSelectedRunCount.HasValue && _guiSelectedRunCount.Value > 0
            ? "运行全部（" + _guiSelectedRunCount.Value + "）" : "运行全部";

        private string FilteredRunLabel() => "运行全部";

        private string SelectedRunTooltip() => _guiRunSelectionText
            + "。只运行当前高亮的测试项；Ctrl/Cmd、Shift 可多选。"
            + (_guiHiddenRunCount > 0 ? "\n筛选隐藏的高亮项仍会运行；点击后冻结当前选择。" : "\n点击后冻结当前选择。");

        private string FilteredRunTooltip() => _guiRunMatchedText
            + "。当前没有高亮项，运行确认的筛选范围；折叠不改变范围。";

        private ExecutionSlotView BuildExecutionSlot(FlowExecutionService.CurrentSnapshot snapshot)
        {
            bool known = KnownSnapshot(snapshot);
            bool resettable = CanHardReset(snapshot);
            bool requestPending = snapshot?.requestPending == true;
            var batch = known ? snapshot.sourceBatch : null;
            bool batchActive = batch != null && !batch.terminal && !string.IsNullOrEmpty(batch.batchId);
            bool busy = known && snapshot.busy;

            if (IsIdleExecutorFault(snapshot))
                return new ExecutionSlotView(ExecutionSlotKind.Reset, "重置执行器",
                    "重置本项目 Flow 执行器。已中止任务的业务清理不会补跑；需要确认。", true);
            if (_catalogRunPreparing)
                return new ExecutionSlotView(ExecutionSlotKind.Preparing, "准备中…",
                    "正在读取并校验运行目标；点击取消本次启动校验，尚未提交执行。", _sourceCatalogCts != null);
            if (requestPending && !resettable)
                return new ExecutionSlotView(ExecutionSlotKind.Preparing, "启动中…",
                    "已提交运行请求，正在等待执行器确认；当前没有可用的停止控制。", false);
            // An executor fault or pending reset still owns the recovery entry even when the snapshot is unreadable.
            if (!known && resettable)
                return new ExecutionSlotView(ExecutionSlotKind.StopRun, "停止",
                    "停止本项目全部 Flow，跳过业务清理；点击后需要确认。", true);
            if (batchActive)
                return batch.cancelRequested
                    ? new ExecutionSlotView(ExecutionSlotKind.StopBatch, "取消中…",
                        "批次已请求取消，正在完成当前测试项和清理。", false)
                    : new ExecutionSlotView(ExecutionSlotKind.StopBatch, "停止批次",
                        "停止调度剩余测试项；当前测试项完成清理，不强制中断已进入的同步代码。", true);
            if (busy)
            {
                bool canceling = snapshot.suite?.cancelRequested == true || snapshot.run?.cancelRequested == true;
                bool finalizing = snapshot.suite?.terminal == true || snapshot.run?.terminal == true
                    || snapshot.suite?.stage == "Finalizing" || snapshot.run?.stage == "Finalizing";
                if (canceling)
                    return new ExecutionSlotView(ExecutionSlotKind.StopRun, "取消中…",
                        "已请求取消，正在完成当前步骤和清理；请等待执行器确认。", false);
                if (finalizing)
                    return new ExecutionSlotView(ExecutionSlotKind.StopRun, "收尾中…",
                        "执行器正在完成清理或报告收尾；暂不提供新的停止控制。", false);
                if (CanCancelExecution(snapshot))
                {
                    bool paused = IsExecutionPaused(snapshot);
                    return new ExecutionSlotView(ExecutionSlotKind.StopRun, "停止",
                        paused ? "当前已暂停；取消当前运行并执行 Finally/Cleanup，不会继续执行后续步骤。"
                            : "请求取消当前运行并执行 Finally/Cleanup；不会强制中断已进入的同步 Unity 代码。", true);
                }
                if (resettable)
                    return new ExecutionSlotView(ExecutionSlotKind.StopRun, "停止",
                        "停止本项目全部 Flow，跳过业务清理；点击后需要确认。", true);
                return new ExecutionSlotView(ExecutionSlotKind.Busy, "运行中…",
                    "执行器忙碌，暂无可用的停止控制；可稍后刷新或打开执行菜单。", false);
            }

            bool hasSelected = _guiSelectedRunTargets.Length > 0;
            bool hasFiltered = _guiFilteredRunTargets.Length > 0;
            if (hasSelected || !hasFiltered)
                return new ExecutionSlotView(ExecutionSlotKind.RunSelected, SelectedRunLabel(),
                    string.IsNullOrEmpty(_guiRunBlockedReason) ? SelectedRunTooltip() : _guiRunBlockedReason,
                    string.IsNullOrEmpty(_guiRunBlockedReason));
            return new ExecutionSlotView(ExecutionSlotKind.RunFiltered, FilteredRunLabel(),
                string.IsNullOrEmpty(_guiFilteredRunBlockedReason) ? FilteredRunTooltip() : _guiFilteredRunBlockedReason,
                string.IsNullOrEmpty(_guiFilteredRunBlockedReason));
        }

        private void DrawCatalogScanBar(SourceCatalogGui gui)
        {
            string root = gui.ConfiguredRoot;
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            DrawScanDirectory(root, gui.Busy || gui.Restoring);
            bool hasTypes = gui.ScanJsonYaml || gui.ScanCSharp;
            using (new EditorGUI.DisabledScope((gui.Busy && !gui.Scanning) || (!hasTypes && !gui.Scanning) || _sourceOptionsSaving || _directoryPicking))
            {
                string scanLabel = gui.Scanning ? "停止扫描" : gui.SavingCache ? "保存中…" : gui.ScanOperation ? "读取中…" : "扫描用例";
                string scanTip = gui.Scanning ? "停止查找新文件；已发现的来源仍会完成读取并更新列表。"
                    : gui.ScanOperation ? "正在后台读取用例内容。" : ScanTooltip();
                if (GUILayout.Button(new GUIContent(scanLabel, scanTip),
                    EditorStyles.toolbarButton, GUILayout.Width(72)))
                {
                    if (gui.Scanning) StopSourceScan();
                    else _ = ScanFlowSourcesAsync(root);
                }
                Observe("扫描按钮", scanLabel + " / " + GUI.enabled);
            }
            using (new EditorGUI.DisabledScope(gui.Busy || _sourceOptionsSaving))
            {
                if (GUILayout.Button(new GUIContent("", "用例扫描类型、类型前缀和刷新"), EditorStyles.toolbarDropDown, GUILayout.Width(24)))
                    ShowSourceTypes();
                Observe("用例类型", "JSON/YAML=" + gui.ScanJsonYaml + "; C#=" + gui.ScanCSharp);
            }
            EditorGUILayout.EndHorizontal();
        }

        private void DrawWorkspaceDetail(SourceCatalogGui gui)
        {
            if (_guiCatalogSelectionCount > 1 && _runnerPane == RunnerPane.Catalog)
                GUILayout.Label("已选 " + _guiCatalogSelectionCount + " 项，当前查看：" + (_guiCatalogFocusedTitle ?? ""),
                    EditorStyles.wordWrappedMiniLabel, GUILayout.MinWidth(0), GUILayout.ExpandWidth(true));
            if (_guiRunSummaryNode != null) DrawRunNodeOverview(_guiRunSummaryNode);
            else
            {
                DrawDetailSelector();
                if (!string.IsNullOrEmpty(_guiSuiteNotice)) EditorGUILayout.HelpBox(_guiSuiteNotice, MessageType.Warning);
                if (_guiDetailContent == DetailContent.Record)
                {
                    bool loaded = _guiLastRun?.request != null && _guiHistory != null && _guiHistoryRequest?.key == _guiLastRun.request.key
                        && _guiHistoryRequest?.sha256 == _guiLastRun.request.sha256;
                    if (!loaded && !_guiHistoryUnavailable && _detailObservation != null) DrawExecutionDetail(_guiPinnedExecution);
                    else DrawLastRunDetail();
                }
                else if (_guiDetailContent == DetailContent.Execution && _guiPinnedExecution != null) DrawExecutionDetail(_guiPinnedExecution);
                else if (_guiDetailContent == DetailContent.Execution && !_guiPriorityExecution)
                    DrawUnavailableRecord("当前窗口没有这次运行可核验的步骤快照。");
                else DrawSourceDetail(gui);
            }
        }

        private void OnHardResetTooltip(TooltipEvent evt)
        {
            if (!_hardResetButtonRect.Contains(_hardResetPointerPosition)) return;
            // 在 Unity 请求显示 Tooltip 时读取一次，普通重绘和刷新不重新读取 Tooltip 状态。
            evt.tooltip = ReadHardResetTooltip();
            evt.rect = _monitorView.LocalToWorld(_hardResetButtonRect);
            evt.StopPropagation();
        }

        internal string ReadHardResetTooltip()
        {
            const string action = "硬重置本项目全部 Flow（包括 Runner、MCP 和待启动任务），不执行 Finally/Cleanup。已进入的同步 Unity 代码不能被抢占。";
            try
            {
                var current = ReadCurrent();
                var status = ExecutionStatusContent(current);
                return "Initialized: " + (current == null ? "未知" : current.initialized.ToString())
                    + "\nBusy: " + (current == null ? "未知" : current.busy.ToString())
                    + "\nError（Flow 测试框架的执行器状态错误）：" + (current == null ? "未知" : string.IsNullOrEmpty(current.error) ? "无" : current.error)
                    + "\nFlow 状态：" + status.text
                    + "\n\n" + action;
            }
            catch (Exception error)
            {
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner", "读取停止按钮状态", error);
                return "Initialized: 未知\nBusy: 未知\nError（Flow 测试框架的执行器状态错误）：未知"
                    + "\nFlow 状态：读取失败\n" + error.Message + "\n\n" + action;
            }
        }

        private string ScanTooltip() => ".flow.json / .flow.yaml / C# 声明\n最近扫描 "
            + (_lastSourceScanAt == default ? "尚未扫描" : _lastSourceScanAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture))
            + "\n" + (_sourceCatalogNotice ?? "") + "\nC# 扫描会构建一次展示计划；运行时才进行完整校验。";

        internal static bool CanInspectExecution(FlowExecutionService.CurrentSnapshot snapshot) =>
            KnownSnapshot(snapshot) && !snapshot.requestPending
            && (!string.IsNullOrEmpty(snapshot.suite?.suiteRunId) || !string.IsNullOrEmpty(snapshot.run?.runId));

        internal static bool HasCurrentExecution(FlowExecutionService.CurrentSnapshot snapshot) =>
            CanInspectExecution(snapshot) && snapshot.busy
            && !(snapshot.suite?.terminal ?? snapshot.run?.terminal ?? true);

        private static string ExecutionFailureDetails(FlowExecutorFailureSnapshot failure)
        {
            if (failure == null) return "";
            return "\n故障关联记录（不代表正在运行）："
                + "\nSuite：" + failure.suiteRunId + "\nOperation：" + failure.operationId
                + "\nCommit：" + failure.commitId + "\n存储阶段：" + failure.storagePhase
                + "\n原错误：" + failure.errorCode + "\n" + failure.detail;
        }

        internal static GUIContent ExecutionStatusContent(FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (snapshot == null || !snapshot.initialized && (string.IsNullOrEmpty(snapshot.error) || snapshot.error == "STEP_SERVICE_INITIALIZING"))
                return new GUIContent("◌ 正在读取状态…", "等待执行器提供当前状态；尚不能确认是否有任务运行。");
            if (!snapshot.initialized || !string.IsNullOrEmpty(snapshot.error))
                return new GUIContent(snapshot.error?.StartsWith("FLOW_", StringComparison.Ordinal) == true
                    || snapshot.error?.StartsWith("STEP_SERVICE_INITIALIZATION_FAILED", StringComparison.Ordinal) == true
                    ? "⚠ 执行器异常" : "⚠ 运行状态未知",
                    "运行全部已禁用：无法确认执行器是否可以接受新任务。\n" + snapshot.error
                    + ExecutionFailureDetails(snapshot.failure)
                    + "\n请检查 Console 中的原始错误及“诊断中心”。" + ResetGuidance(snapshot));
            if (snapshot.responsibility?.executionBlocked == true)
                return new GUIContent("执行受阻", snapshot.responsibility.blockingReason);
            if (snapshot.requestPending)
                return new GUIContent("◌ 正在处理运行请求", "Flow 正在进行启动检查或完成请求收尾，暂无可跟随的活动用例。");
            var suite = snapshot.suite;
            var run = snapshot.run;
            var batch = snapshot.sourceBatch;
            if (!string.IsNullOrEmpty(batch?.batchId) && !batch.terminal && (batch.cancelRequested || !HasCurrentExecution(snapshot)))
            {
                var counts = FlowProgressProjection.Batch(batch);
                string phase = batch.cancelRequested ? "取消并清理中" : "批次运行中";
                return new GUIContent(phase + " · 测试项 " + counts.finished + "/" + counts.total, "点击查看本次批次。\nBatch：" + batch.batchId);
            }
            if (!snapshot.busy && batch?.terminal == true && RunSessionKey(snapshot)?.Contains(":batch:", StringComparison.Ordinal) == true)
                return new GUIContent("执行器空闲 · 上次批次：" + OutcomeText(batch.status), "点击查看本次批次。\nBatch：" + batch.batchId);
            var current = CurrentCase(snapshot);
            string title = current == null ? DisplayTitle(snapshot.acceptedPlan?.Subtitle, snapshot.acceptedPlan?.Name ?? "Flow")
                : AcceptedCaseTitle(snapshot.acceptedPlan, current.caseId, current.rowId);
            int total = suite?.caseRuns.Length ?? run?.steps?.Count ?? 0;
            int done = suite == null ? run?.steps?.Count(row => row.stage == "Completed") ?? 0
                : suite.caseRuns.Count(item => item.finishedAtUtcMs > 0 || item.status == "Skipped");
            string progress = total > 0 ? (suite == null ? " · 步骤 " : " · 实例 ") + done + "/" + total : "";
            string identity = "\n用例：" + title + "\nRun：" + (suite?.suiteRunId ?? run?.runId)
                + "\nOperation：" + (suite?.operationId ?? run?.operationId);
            if (snapshot.busy)
            {
                if (!CanInspectExecution(snapshot))
                    return new GUIContent("◌ 执行器忙碌 · 暂无活动用例", "执行器尚未释放占用，未提供可跟随的活动任务；运行全部仍禁用。");
                bool finalizing = (suite?.terminal ?? run?.terminal ?? false)
                    || suite?.stage == "Finalizing" || run?.stage == "Finalizing";
                string status = finalizing ? "◌ 正在收尾"
                    : suite?.cancelRequested == true || run?.cancelRequested == true ? "◌ 取消并清理中"
                    : IsExecutionPaused(snapshot) ? IsFailurePause(snapshot) ? "⏸ 失败暂停" : "⏸ 已暂停" : "● 运行中";
                return new GUIContent(status + " · " + title + progress,
                    "点击跟随本次运行；进度统计已完成的运行实例（单独 Step 运行统计步骤）。" + identity
                    + (IsExecutionPaused(snapshot) ? "\n" + ExecutionPauseDetails(snapshot) : ""));
            }
            if (!(suite?.terminal ?? run?.terminal ?? false))
                return new GUIContent("○ 执行器空闲", "当前没有正在执行的 Flow 任务。" + (CanInspectExecution(snapshot) ? identity : ""));
            string outcome = (suite?.status ?? run?.status) switch {
                "Succeeded" => "通过", "SucceededWithWarnings" => "通过（有警告）", "Failed" => "失败",
                "Canceled" => "已取消", "TimedOut" => "已超时", "Aborted" => "已中止", _ => "已结束"
            };
            return new GUIContent("○ 执行器空闲 · 上次运行：" + outcome, "点击查看上次运行。\n结果：" + (suite?.status ?? run?.status) + identity);
        }

        private void DrawExecutionNotice(FlowExecutionService.CurrentSnapshot snapshot)
        {
            var content = ExecutionStatusContent(snapshot);
            if (!KnownSnapshot(snapshot))
            {
                bool failed = !string.IsNullOrEmpty(snapshot?.error) && snapshot.error != "STEP_SERVICE_INITIALIZING";
                EditorGUILayout.HelpBox(content.text + "\n" + content.tooltip, failed ? MessageType.Error : MessageType.Info);
                if (snapshot?.failure != null)
                    RevealButton("历史报告", string.IsNullOrEmpty(snapshot.failure.reportDirectory)
                        ? UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports, FlowProjectRoot) : snapshot.failure.reportDirectory);
            }
            else if (HasCurrentExecution(snapshot)) return;
            else if (snapshot.busy) EditorGUILayout.HelpBox(content.text + "\n" + content.tooltip, MessageType.Info);
            else return; // No notice control was drawn, so there is no layout rect to observe.
            Observe("执行状态提示", content.text);
        }

        private void ShowExecutionMenu(FlowExecutionService.CurrentSnapshot snapshot, Rect anchor, ToolbarReport report)
        {
            // Freeze all target identities before showing a menu; browsing never redirects task control.
            bool known = snapshot?.initialized == true && string.IsNullOrEmpty(snapshot.error);
            var suite = known ? snapshot.suite : null;
            var run = known ? snapshot.run : null;
            bool busy = known && snapshot.busy && !snapshot.requestPending;
            string runId = suite?.suiteRunId ?? run?.runId, operation = suite?.operationId ?? run?.operationId;
            var menu = new GenericMenu();
            if (IsExecutionPaused(snapshot) && !ResumePending(snapshot))
                menu.AddItem(new GUIContent("继续执行"), false, () => ResumeExecution(snapshot));
            else menu.AddDisabledItem(new GUIContent("继续执行"));
            if (CanCancelExecution(snapshot))
                menu.AddItem(new GUIContent("取消并清理"), false, () => CancelExecution(snapshot));
            else menu.AddDisabledItem(new GUIContent("取消并清理"));
            if (busy && suite != null && !suite.terminal)
                menu.AddItem(new GUIContent("强制停止整个任务（跳过清理）…"), false, () => ConfirmSuiteStop(suite));
            else if (known && CanStop(snapshot)) menu.AddItem(new GUIContent("强制停止整个任务（跳过清理）…"), false, () => ConfirmStop(run));
            else menu.AddDisabledItem(new GUIContent("强制停止整个任务（跳过清理）…"));
            menu.AddSeparator("");
            if (CanInspectExecution(snapshot))
                menu.AddItem(new GUIContent("复制运行标识"), false, () => EditorGUIUtility.systemCopyBuffer = runId + "\n" + operation);
            else menu.AddDisabledItem(new GUIContent("复制运行标识"));
            menu.AddSeparator("");
            menu.AddItem(new GUIContent(DiagnosticCenterLabel(snapshot), "查看执行归属、故障和手动处置"),
                ShowingResponsibility, ToggleDiagnosticCenter);
            menu.AddSeparator("");
            AddReportMenuItems(menu, report);
            menu.AddSeparator("");
            menu.AddItem(new GUIContent("流水日志"), false, () => FlowJournal.Open());
            menu.AddItem(new GUIContent("Flow 设置"), false, () => UPilotStatusWindow.OpenFlowSettings());
            ShowToolbarMenu(menu, anchor);
        }

        private void ConfirmSuiteStop(FlowStepSuiteRun suite)
        {
            string id = suite.suiteRunId, operation = suite.operationId, lifetime = suite.serviceLifecycleId;
            if (!ConfirmImmediateStop()) return;
            try { FlowExecutionService.StopCurrentSuiteImmediately(id, operation, lifetime); }
            catch (Exception error) { SuiteUiFailure(error); }
            Refresh(EditorApplication.timeSinceStartup);
        }

        internal static bool CatalogMatches(FlowSourceCatalogFile file, string search, CatalogViewMode mode = CatalogViewMode.Cases) =>
            CatalogSearchMatches(file, search, mode, BuildCatalogTree(file, mode).Children);

        private static bool CatalogSourceMatches(FlowSourceCatalogFile file, string search) => string.IsNullOrWhiteSpace(search)
            || (file.sourcePath + " " + (file.validation?.document?.name ?? file.preview?.document?.name)
                + " " + (file.preview?.document?.subtitle ?? file.validation?.document?.subtitle)
                + " " + file.csharpSource?.id + " " + file.csharpSource?.displayName)
                .Contains(search.Trim(), StringComparison.OrdinalIgnoreCase);

        private static bool CatalogItemMatches(CatalogTreeNode node, string search, CatalogViewMode mode) =>
            string.IsNullOrWhiteSpace(search) || (node.ListTitle + " " + node.Title + " " + node.CaseId + " "
                + (mode == CatalogViewMode.Suites ? node.SelectionId : "")).Contains(search.Trim(), StringComparison.OrdinalIgnoreCase);

        private static bool CatalogSearchMatches(FlowSourceCatalogFile file, string search, CatalogViewMode mode, CatalogTreeNode[] children) =>
            CatalogSourceMatches(file, search) || children.Any(node => CatalogItemMatches(node, search, mode));

        internal static CatalogTreeNode[] FilterCatalogChildren(FlowSourceCatalogFile file, CatalogTreeNode root,
            string search, CatalogViewMode mode) => CatalogSourceMatches(file, search) ? root.Children
                : root.Children.Where(node => CatalogItemMatches(node, search, mode)).ToArray();

        internal static string RunSelectionBlockedReason(FlowExecutionService.CurrentSnapshot snapshot,
            bool catalogBusy, bool rootChanged, int checkedCount, bool allowBusyPreflight = false)
        {
            if (catalogBusy) return "正在加载测试用例或准备运行，请等待完成。";
            if (rootChanged) return "用例根目录已变更，请重新扫描用例。";
            if (checkedCount == 0) return "请先选择要运行的测试用例。";
            if (!string.IsNullOrEmpty(snapshot?.error) && snapshot.error != "STEP_SERVICE_INITIALIZING")
                return "执行器异常，无法运行：" + snapshot.error
                    + "\n请检查 Console 中的原始错误及“诊断中心”。" + ResetGuidance(snapshot);
            if (snapshot?.initialized != true) return "正在初始化执行器，请等待完成。";
            if (snapshot.responsibility?.executionBlocked == true) return "执行器无法安全接纳新任务：" + snapshot.responsibility.blockingReason;
            if (!allowBusyPreflight && (snapshot.busy || snapshot.requestPending || snapshot.sourceBatch?.terminal == false)) return ExecutionStatusContent(snapshot).text + "；暂时无法启动新任务。";
            return "";
        }

        private GUIStyle _catalogSearchHintStyle;

        private static bool DrawCatalogDropdown(GUIContent label, out Rect rect, params GUILayoutOption[] layout)
        {
            var style = EditorStyles.toolbarDropDown;
            rect = GUILayoutUtility.GetRect(label, style, layout);
            // Measure with the native dropdown style so the text leaves room for its arrow.
            if (Event.current.type != EventType.Layout) FitLabel(label, style, rect.width);
            return GUI.Button(rect, label, style);
        }

        private void DrawCatalogTree(SourceCatalogGui gui, FlowExecutionService.CurrentSnapshot snapshot, bool rootChanged)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                SetCatalogSearch(EditorGUILayout.TextField(_sourceSearch, EditorStyles.toolbarSearchField, GUILayout.ExpandWidth(true)));
                Rect searchRect = GUILayoutUtility.GetLastRect();
                if (string.IsNullOrEmpty(_sourceSearch) && Event.current.type == EventType.Repaint)
                {
                    const string hint = "搜索当前清单…";
                    _catalogSearchHintStyle ??= new GUIStyle(EditorStyles.centeredGreyMiniLabel) { alignment = TextAnchor.MiddleLeft };
                    var hintRect = new Rect(searchRect.x + 18, searchRect.y, Mathf.Max(0, searchRect.width - 42), searchRect.height);
                    GUI.Label(hintRect, hint, _catalogSearchHintStyle);
                    ObserveAt("搜索占位", hint, hintRect);
                }
                ObserveAt("用例筛选", _sourceSearch, searchRect);
                if (_catalogMode == CatalogViewMode.Cases) DrawCaseSuiteScope(gui.Files);
                else DrawSuiteTierScope();
            }
            var visible = gui.Files.Where(file => CatalogMatchesView(file, _sourceSearch)).ToArray();
            if (rootChanged) EditorGUILayout.HelpBox("根目录已修改，请重新扫描。", MessageType.Warning);
            if (!string.IsNullOrEmpty(_directoryNotice)) EditorGUILayout.HelpBox(_directoryNotice, MessageType.Error);
            if (!gui.ScanJsonYaml && !gui.ScanCSharp) GUILayout.Label("请选择要加载的用例类型。", EditorStyles.wordWrappedMiniLabel);
            else if (gui.Scanned && (gui.ScanJsonYaml != _loadedJsonYaml || gui.ScanCSharp != _loadedCSharp))
                GUILayout.Label("类型选择已更改，下次扫描或刷新生效。", EditorStyles.wordWrappedMiniLabel);
            if (!string.IsNullOrEmpty(_sourceCacheNotice)) EditorGUILayout.HelpBox(_sourceCacheNotice, MessageType.Warning);
            if (!gui.Scanned && !gui.Restoring) EditorGUILayout.HelpBox("点击“扫描用例”发现测试。", MessageType.Info);
            if (!string.IsNullOrEmpty(gui.Progress))
                GUILayout.Label(_guiBatchTiming.preparing ? gui.Progress + " · " + _guiBatchTiming.timing.Label("总耗时") : gui.Progress,
                    EditorStyles.wordWrappedMiniLabel, GUILayout.MinWidth(0), GUILayout.ExpandWidth(true));
            if (gui.Diagnostics.Length > 0)
            {
                int rows = gui.Diagnostics.Length * 3;
                float height = Mathf.Clamp(rows * (EditorGUIUtility.singleLineHeight + EditorGUIUtility.standardVerticalSpacing) + 8, 40, 140);
                _sourceCatalogScroll = EditorGUILayout.BeginScrollView(_sourceCatalogScroll, GUILayout.Height(height));
                DrawCatalogDiagnostics(gui.Diagnostics);
                EditorGUILayout.EndScrollView();
            }
            _catalogTreeView ??= new CatalogNativeTree(this) { ScrollPosition = new Vector2(CurrentCatalogView.scrollX, CurrentCatalogView.scrollY) };
            _catalogTreeView.Synchronize(gui.Files.Where(CatalogVisibleInScope).ToArray(), _sourceSearch);
            Rect treeRect = GUILayoutUtility.GetRect(0, 10000, 60, 10000, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
            _catalogTreeView.OnGUI(treeRect);
            ObserveAt("目录树", _catalogTreeView.HasFocus().ToString(), treeRect);
            if (visible.Length == 0 && (gui.Restoring || gui.Scanned))
                GUI.Label(treeRect, gui.Restoring ? "正在恢复用例列表…"
                    : gui.Scanning ? "正在查找测试用例…"
                    : _catalogMode == CatalogViewMode.Cases ? "没有匹配的测试用例。"
                    : !string.IsNullOrWhiteSpace(_sourceSearch) ? "没有匹配的套件项。"
                    : gui.Files.Length > 0 ? "当前清单没有套件执行项。可打开右侧下拉切换到用例视图。"
                    : "没有匹配的套件项。", EditorStyles.wordWrappedMiniLabel);
        }

        internal GenericMenu CreateFilteredRunMenu(string root, CatalogRunTarget[] targets, int? count)
        {
            // Confirm the scope captured when the menu opened, not a later filter or the checked set.
            var run = ConfirmFilteredTargets(root, targets);
            string unit = _catalogMode == CatalogViewMode.Suites ? "测试项" : "用例";
            string label = count.HasValue ? $"确认运行这 {count.Value} 个{unit}" : "确认运行这些筛选结果";
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent(label), false, () => _ = run());
            return menu;
        }

        internal Func<System.Threading.Tasks.Task> ConfirmFilteredTargets(string root, CatalogRunTarget[] targets) => () =>
            this != null && root == ReadCatalogRoot() ? RunCapturedCatalogTargetsAsync(targets, true) : System.Threading.Tasks.Task.CompletedTask;

        private void ShowFilteredRunMenu(Rect anchor)
        {
            // Freeze the filtered scope when the menu opens; the click rechecks the root before submitting.
            var root = _sourceCatalogGui?.ConfiguredRoot ?? ReadCatalogRoot();
            var targets = CaptureCatalogRunTargets(true, _sourceSearch);
            ShowToolbarMenu(CreateFilteredRunMenu(root, targets, CatalogTargetCount(targets)), anchor);
        }

        private void CancelCatalogRunPreparation()
        {
            if (_sourceCatalogCts == null) return;
            _sourceCatalogCts.Cancel();
            _sourceCatalogNotice = "已请求取消启动校验；尚未提交执行。";
            Repaint();
        }

        private void CancelExecutionBatch(FlowExecutionService.CurrentSnapshot snapshot)
        {
            string batchId = snapshot?.sourceBatch?.batchId;
            if (string.IsNullOrEmpty(batchId)) return;
            try
            {
                var fresh = ReadCurrent();
                if (fresh?.sourceBatch?.batchId == batchId && fresh.sourceBatch.terminal == false)
                    FlowExecutionService.CancelRunnerSourceBatch(batchId);
            }
            catch (Exception error) { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner", "取消批次", error); }
            Refresh(EditorApplication.timeSinceStartup);
        }

        private static string ExecutionMenuTooltip(ExecutionSlotView view) => view.Kind switch {
            ExecutionSlotKind.RunSelected or ExecutionSlotKind.RunFiltered => "打开运行菜单：切换运行范围或重置执行器。",
            ExecutionSlotKind.Preparing => "取消启动校验或当前用例读取，并刷新运行状态。",
            ExecutionSlotKind.StopRun or ExecutionSlotKind.StopBatch => "继续执行、查看批次、强制停止、复制运行标识等。",
            ExecutionSlotKind.Reset => "刷新运行状态或打开流水日志。",
            _ => "打开执行菜单。"
        };

        private void ShowExecutionSlotMenu(FlowExecutionService.CurrentSnapshot snapshot, Rect anchor)
        {
            var view = _guiExecutionSlot.Label == null ? BuildExecutionSlot(snapshot) : _guiExecutionSlot;
            var menu = new GenericMenu();
            if (view.Kind is ExecutionSlotKind.RunSelected or ExecutionSlotKind.RunFiltered)
                AddRunMenuItems(menu, view, anchor);
            else AddExecutionControlItems(menu, snapshot, view);
            if (menu.GetItemCount() == 0) menu.AddDisabledItem(new GUIContent("暂无可用的执行操作"));
            ShowToolbarMenu(menu, anchor);
        }

        private void AddRunMenuItems(GenericMenu menu, ExecutionSlotView view, Rect anchor)
        {
            if (view.Kind == ExecutionSlotKind.RunSelected)
            {
                string label = FilteredRunLabel();
                if (_guiFilteredRunTargets.Length > 0 && string.IsNullOrEmpty(_guiFilteredRunBlockedReason))
                    menu.AddItem(new GUIContent(label, FilteredRunTooltip()), false, () => ShowFilteredRunMenu(anchor));
                else menu.AddDisabledItem(new GUIContent(label, string.IsNullOrEmpty(_guiFilteredRunBlockedReason)
                    ? "当前没有可运行的筛选结果。" : _guiFilteredRunBlockedReason));
            }
            else
            {
                string label = SelectedRunLabel();
                if (_guiSelectedRunTargets.Length > 0 && string.IsNullOrEmpty(_guiRunBlockedReason))
                    menu.AddItem(new GUIContent(label, SelectedRunTooltip()), false, () => _ = RunCatalogSelectionAsync());
                else menu.AddDisabledItem(new GUIContent(label, string.IsNullOrEmpty(_guiRunBlockedReason)
                    ? "请先在用例清单中高亮选择测试项。" : _guiRunBlockedReason));
            }
            if (_sourceCatalogGui?.Busy == true && _sourceCatalogCts != null && !_sourceCatalogGui.Scanning)
            {
                menu.AddSeparator("");
                menu.AddItem(new GUIContent("取消当前用例读取"), false, () => _sourceCatalogCts?.Cancel());
            }
            if (CanHardReset(_gui) && _gui?.busy != true && !IsIdleExecutorFault(_gui))
            {
                menu.AddSeparator("");
                AddHardResetMenuItem(menu, _gui, false);
            }
        }

        private void AddExecutionControlItems(GenericMenu menu, FlowExecutionService.CurrentSnapshot snapshot, ExecutionSlotView view)
        {
            bool known = KnownSnapshot(snapshot);
            bool paused = IsExecutionPaused(snapshot);
            if (view.Kind == ExecutionSlotKind.Reset)
            {
                menu.AddItem(new GUIContent("刷新运行状态"), false, () => Refresh(EditorApplication.timeSinceStartup));
                menu.AddItem(new GUIContent("流水日志"), false, FlowJournal.Open);
                return;
            }
            if (paused && !ResumePending(snapshot))
                menu.AddItem(new GUIContent("继续执行"), false, () => ResumeExecution(snapshot));
            else if (paused) menu.AddDisabledItem(new GUIContent("继续执行（已提交继续请求）"));
            if (view.Kind == ExecutionSlotKind.Preparing)
            {
                if (_catalogRunPreparing && _sourceCatalogCts != null)
                    menu.AddItem(new GUIContent("取消启动校验"), false, CancelCatalogRunPreparation);
                else if (_sourceCatalogGui?.Busy == true && _sourceCatalogCts != null && !_sourceCatalogGui.Scanning)
                    menu.AddItem(new GUIContent("取消当前用例读取"), false, () => _sourceCatalogCts?.Cancel());
                menu.AddItem(new GUIContent("刷新运行状态"), false, () => Refresh(EditorApplication.timeSinceStartup));
                return;
            }
            if (CanHardReset(snapshot))
            {
                if (menu.GetItemCount() > 0) menu.AddSeparator("");
                AddHardResetMenuItem(menu, snapshot, false);
                menu.AddSeparator("");
            }
            if (known && view.Kind != ExecutionSlotKind.StopBatch
                && (snapshot.suite != null && !snapshot.suite.terminal || CanStop(snapshot)))
                menu.AddItem(new GUIContent("强制停止整个任务（跳过清理）…"), false, () => {
                    if (snapshot.suite != null && !snapshot.suite.terminal) ConfirmSuiteStop(snapshot.suite);
                    else if (CanStop(snapshot)) ConfirmStop(snapshot.run);
                });
            else menu.AddDisabledItem(new GUIContent("强制停止整个任务（跳过清理）…"));
            if (CanInspectExecution(snapshot))
                menu.AddItem(new GUIContent("复制运行标识"), false, () => EditorGUIUtility.systemCopyBuffer =
                    (snapshot.suite?.suiteRunId ?? snapshot.run?.runId) + "\n"
                    + (snapshot.suite?.operationId ?? snapshot.run?.operationId));
            else if (!string.IsNullOrEmpty(snapshot?.sourceBatch?.batchId))
                menu.AddItem(new GUIContent("复制批次标识"), false, () => EditorGUIUtility.systemCopyBuffer = snapshot.sourceBatch.batchId);
            else menu.AddDisabledItem(new GUIContent("复制运行标识"));
        }

        private static async void LocateCSharpDefinition(FlowCSharpPlanSource source)
        {
            // Explicit navigation only. Never invoke the source's plan constructor.
            try
            {
                var scripts = AssetDatabase.FindAssets("t:MonoScript").Select(AssetDatabase.GUIDToAssetPath)
                    .Select(AssetDatabase.LoadAssetAtPath<MonoScript>)
                    .Where(script => script != null && script.GetClass()?.FullName == source.typeName).ToArray();
                if (scripts.Length == 1) { AssetDatabase.OpenAsset(scripts[0]); return; }
                // Static/partial source classes need not have a MonoScript whose GetClass() resolves.
                // Freeze the owning compiled assembly's source list, then read it off the Editor thread.
                var paths = UnityEditor.Compilation.CompilationPipeline.GetAssemblies()
                    .Where(assembly => assembly.name == source.assemblyName).SelectMany(assembly => assembly.sourceFiles).ToArray();
                var locations = await System.Threading.Tasks.Task.Run(() => FindCSharpDefinitions(source, paths));
                if (locations.Length == 1) OpenCatalogSource(locations[0].Path, locations[0].Line);
                else CodingRiver.UPilot.Logger.LogError("Flow", "[UPilot.Flow] 无法唯一定位 C# 定义：" + source.typeName + "." + source.methodName);
            }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); }
        }

        private static (string Path, int Line)[] FindCSharpDefinitions(FlowCSharpPlanSource source, string[] paths)
        {
            var result = new List<(string, int)>();
            string full = source.typeName.Replace('+', '.');
            int separator = full.LastIndexOf('.');
            string name = separator < 0 ? full : full.Substring(separator + 1);
            string declaration = @"\b(?:class|struct)\s+" + System.Text.RegularExpressions.Regex.Escape(name) + @"\b";
            string method = @"\b" + System.Text.RegularExpressions.Regex.Escape(source.methodName) + @"\s*\(";
            foreach (string path in paths)
            {
                var info = new System.IO.FileInfo(path);
                if (!info.Exists || info.Length > 4 * 1024 * 1024) continue;
                string text = System.IO.File.ReadAllText(path);
                var type = System.Text.RegularExpressions.Regex.Match(text, declaration);
                if (!type.Success) continue;
                var match = System.Text.RegularExpressions.Regex.Match(text.Substring(type.Index), method);
                if (match.Success) result.Add((path, text.Take(type.Index + match.Index).Count(character => character == '\n') + 1));
            }
            return result.ToArray();
        }

        private void DrawSourceDetail(SourceCatalogGui gui)
        {
            var file = gui.Files.FirstOrDefault(item => _guiDetailKey == item.sourcePath
                || (_guiDetailKey ?? "").StartsWith(item.sourcePath + "\n", StringComparison.Ordinal));
            if (file == null)
            {
                EditorGUILayout.HelpBox(gui.Restoring ? "正在恢复用例列表…"
                    : "在左侧选择用例可预览参数和步骤；高亮测试项后即可运行。", MessageType.Info);
                if (gui.Validation != null) DrawSourceValidationResult(gui.Validation);
                return;
            }
            var selection = file.selection.FirstOrDefault(row => SourceRowKey(file.sourcePath, CatalogSelectionId(row.selection)) == _guiDetailKey);
            string caseId = selection?.selection.caseId ?? _guiCaseId;
            var previewCase = file.preview?.cases.FirstOrDefault(item =>
                SourceRowKey(file.sourcePath, item.key) == _guiDetailKey || selection?.selection.caseKey == item.key);
            caseId = previewCase?.caseId ?? caseId;
            bool overview = _guiDetailKey == file.sourcePath;
            string caseTitle = DisplayTitle(previewCase?.subtitle ?? file.validation?.document?.cases?.FirstOrDefault(item => item.caseId == caseId)?.subtitle,
                previewCase?.title ?? caseId);
            string rowTitle = selection == null ? "" : DisplayTitle(selection.selection.subtitle, selection.selection.selectionId);
            string title = overview
                ? DisplayTitle(file.preview?.document?.subtitle ?? file.validation?.document?.subtitle,
                    file.csharpSource?.displayName ?? System.IO.Path.GetFileName(file.sourcePath))
                : caseTitle + (selection == null ? "" : " · " + rowTitle);
            GUILayout.Label(new GUIContent(title, caseId + " / " + selection?.selection.selectionId), EditorStyles.boldLabel);
            string status = file.validationPending ? "正在后台读取用例内容。"
                : file.csharpSource != null && file.preview == null ? "尚无 C# 展示内容；扫描或刷新后生成。"
                : file.csharpSource != null && file.preview.diagnostics.Any(item => item.severity == "error") ? "C# 展示生成失败；可查看错误并刷新重试。"
                : file.unvalidated ? ""
                : (selection?.ok ?? file.validation?.ok) == true ? "静态校验通过 · 源码计划预览" : "静态校验失败 · 源码计划预览";
            if (!string.IsNullOrEmpty(status))
                EditorGUILayout.HelpBox(status, file.validation?.ok == false && !file.unvalidated && !file.pending && !file.validationPending ? MessageType.Error : MessageType.Info);
            Observe("源码详情状态", status);
            if (overview)
            {
                int? count = CatalogTree(file).DefinitionCount;
                string summary = _catalogMode == CatalogViewMode.Cases
                    ? (count.HasValue ? count.Value + " 个用例定义" : "用例数量未知") + (file.preview?.conciseYaml == true ? " · 数据行在运行准备时展开" : " · 使用默认参数运行")
                    : (count.HasValue ? count.Value + " 个套件执行项" : "套件数量未知");
                EditorGUILayout.LabelField("文件概览", summary);
                Observe("文件概览", summary);
                EditorGUILayout.HelpBox("展开左侧文件并选择具体执行项，查看该项的输入与步骤。", MessageType.Info);
                DrawCatalogDiagnostics(file.preview?.diagnostics ?? file.validation?.diagnostics);
                return;
            }
            if (previewCase == null && string.IsNullOrEmpty(caseId))
            {
                EditorGUILayout.HelpBox("所选用例已不在当前展示快照中，请从左侧重新选择。", MessageType.Info);
                return;
            }
            DrawStepHeader();
            using var scroll = new EditorGUILayout.ScrollViewScope(_detailScroll, false, true);
            _detailScroll = scroll.scrollPosition;
            var plan = file.validation?.compiledPlan;
            if (plan != null && file.preview == null)
                foreach (var definition in plan.Cases.Where(item => item.CaseId == caseId))
                {
                    var compiledSelection = plan.Suite.Selection.FirstOrDefault(row => row.CaseId == definition.CaseId
                        && row.SelectionId == selection?.selection.selectionId);
                    DrawSourceInputs(definition.ParameterDefaultsJson, selection, compiledSelection?.InputsJson);
                    DrawCasePlan(definition, null, null, plan);
                }
            if (file.preview != null || file.unvalidated)
            {
                if (file.preview == null) GUILayout.Label("尚无展示内容，可点击刷新重新生成或读取。", EditorStyles.miniLabel);
                else
                {
                    var visibleSteps = file.preview.steps.Where(item => previewCase != null ? item.caseKey == previewCase.key
                        : item.caseId == caseId).ToArray();
                    var definition = file.preview.cases.FirstOrDefault(item => previewCase != null ? item.key == previewCase.key
                        : item.caseId == caseId);
                    DrawSourceInputs(definition?.parameterDefaultsJson, selection);
                    DrawPreviewStepGroups(file, visibleSteps);
                    DrawCatalogDiagnostics(file.preview.diagnostics);
                }
            }
            DrawCatalogDiagnostics(selection?.diagnostics ?? file.validation?.diagnostics);
            DrawCatalogDeferredChecks(selection?.deferredChecks ?? file.validation?.deferredChecks);
            if (gui.Validation != null) DrawSourceValidationResult(gui.Validation);
        }

        private static string PhaseTitle(string phase) => (phase ?? "").ToLowerInvariant() switch {
            "normal" => "主流程", "finally" => "收尾流程", "setup" => "前置准备", "teardown" => "收尾清理",
            _ => string.IsNullOrEmpty(phase) ? "未记录阶段" : phase
        };

        private const string PhaseStepCountTooltip = "此数量为阶段中的静态步骤数，不包含结构节点。条件、循环和简写 YAML 的实际执行实例在运行时确定；执行进度以本次运行记录为准。";

        private void DrawSourceInputs(string defaults, FlowSourceSelectionStatus selection, string merged = null)
        {
            var inputs = new List<(string label, string json, string empty, string summary)> {
                ("Case 默认输入", defaults, "无默认参数", "默认")
            };
            if (selection != null) inputs.Add(("Selection 覆盖输入", selection.selection.inputsJson, "无覆盖参数", "覆盖"));
            if (merged != null) inputs.Add(("合并后 Case 输入（静态）", merged, "无参数", "静态合并"));
            DrawInputParameters("source:" + _guiDetailKey, inputs.ToArray());
        }

        private int InputParameterCount(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return -1;
            if (_inputParameterCounts.TryGetValue(json, out int count)) return count;
            try { count = FlowStepJsonCodec.ParseObject(json).Elements().Count(); }
            catch (Exception error)
            {
                count = -1;
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Inputs", "读取展示快照中的输入参数数量", error);
            }
            _inputParameterCounts[json] = count;
            return count;
        }

        private void DrawInputParameters(string key, params (string label, string json, string empty, string summary)[] inputs)
        {
            // Only inspect cached presentation strings. Never resolve bindings or reread source/report files here.
            var counts = inputs.Select(input => InputParameterCount(input.json)).ToArray();
            bool empty = counts.All(count => count == 0);
            string summary = empty ? "无参数"
                : string.Join(" · ", inputs.Select((input, index) => input.summary + " "
                    + (counts[index] < 0 ? "未记录" : counts[index] + " 项")));
            if (!empty && inputs.Length == 1) summary = inputs[0].summary + " · "
                + (counts[0] < 0 ? "未记录" : counts[0] + " 项");
            Rect rect = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight);
            if (empty)
            {
                _expandedInputGroups.Remove(key);
                EditorGUI.LabelField(EditorGUI.IndentedRect(rect), "输入参数 · 无参数");
                ObserveAt("input-group:" + key, "输入参数 · 无参数", rect);
                return;
            }
            bool expanded = EditorGUI.Foldout(rect, _expandedInputGroups.Contains(key), "输入参数 · " + summary, true);
            if (expanded) _expandedInputGroups.Add(key); else _expandedInputGroups.Remove(key);
            ObserveAt("input-group:" + key, "输入参数 · " + summary, rect);
            if (!expanded) return;
            EditorGUI.indentLevel++;
            for (int index = 0; index < inputs.Length; index++)
            {
                var input = inputs[index];
                if (counts[index] == 0)
                {
                    EditorGUILayout.LabelField(input.label, input.empty);
                    Observe(input.label, input.empty);
                }
                else DrawValue(input.label, input.json);
            }
            EditorGUI.indentLevel--;
        }

        private const int PreviewIndentWidth = 28;
        private static Color32 PreviewGuideColor => EditorGUIUtility.isProSkin
            ? new Color32(103, 125, 141, 255) : new Color32(108, 124, 137, 255);

        private static float PreviewIndent(int depth, float available) =>
            Mathf.Min(Math.Min(depth, 16) * PreviewIndentWidth, Mathf.Max(0f, available));

        private bool DrawStepGroup(string key, string title, string tooltip = null, int depth = 0, bool treeIndent = false, bool pending = false)
        {
            Rect rect = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight);
            rect.xMin += treeIndent ? PreviewIndent(depth, rect.width - 48f) : Math.Min(depth, 16) * 14;
            bool expanded = EditorGUI.Foldout(rect, !_collapsedPlanGroups.Contains(key), new GUIContent(title, tooltip ?? title), true);
            if (expanded) _collapsedPlanGroups.Remove(key); else _collapsedPlanGroups.Add(key);
            if (pending)
            {
                var badge = rect;
                badge.xMin += EditorStyles.foldout.CalcSize(new GUIContent(title)).x + 3f;
                if (badge.width > 0) GUI.Label(badge, "[待判断]", EditorStyles.miniLabel);
            }
            ObserveAt("step-group:" + key, pending ? title + " [待判断]" : title, rect);
            ObserveAt("step-group-tooltip:" + key, tooltip ?? title, rect);
            return expanded;
        }

        private bool DrawPrepareRuleToggle(string key)
        {
            bool expanded = EditorGUILayout.Foldout(_expandedPrepareRules.Contains(key), "入口规则", true);
            if (expanded) _expandedPrepareRules.Add(key); else _expandedPrepareRules.Remove(key);
            Observe("prepare-rules:" + key, expanded.ToString());
            return expanded;
        }

        private static bool IsPreviewAction(FlowSourcePreviewStep step) => step.kind != "StepGroup"
            && (!string.IsNullOrEmpty(step.stepId) || step.kind == "Action" || string.IsNullOrEmpty(step.kind));

        private void DrawPreviewStepGroups(FlowSourceCatalogFile file, FlowSourcePreviewStep[] steps)
        {
            var phases = file.preview.conciseYaml
                ? new[] { "setup", "normal", "teardown" }.Where(phase => phase == "normal" || steps.Any(step => step.phase == phase))
                : new[] { "normal", "finally" }.AsEnumerable();
            foreach (string phase in phases)
            {
                var phaseSteps = steps.Where(step => step.phase == phase).ToArray();
                int count = phaseSteps.Count(IsPreviewAction);
                int groupCount = phaseSteps.Count(step => step.kind == "StepGroup");
                string title = PhaseTitle(phase);
                if (count > 0) title += " · " + count + " 个步骤";
                if (groupCount > 0) title += " · " + groupCount + " 个公共组";
                if (count == 0 && groupCount == 0) title += " · 无步骤";
                string phaseKey = "preview:" + _guiDetailKey + ":" + phase;
                string tooltip = groupCount == 0 ? PhaseStepCountTooltip
                    : PhaseStepCountTooltip + "\n公共组按引用次数统计。";
                if (!DrawStepGroup(phaseKey, title, tooltip)) continue;
                DrawNodes(phaseSteps, "", 0, Array.Empty<string>(), hidePhaseSequence: true);
            }

            void DrawNodes(FlowSourcePreviewStep[] nodes, string prefix, int baseDepth, string[] ancestors, bool hidePhaseSequence = false)
            {
                var guide = ancestors.Length > 0 ? new PublicGroupGuide(baseDepth - 1) : null;

                var root = nodes.FirstOrDefault();
                bool hideRootSequence = hidePhaseSequence && root?.kind == "Sequence" && root.depth == 0
                    && nodes.Count(step => step.depth == 0) == 1;
                var children = nodes.ToLookup(step => step.parentLocation ?? "", StringComparer.Ordinal);
                void DrawPreparation(FlowSourcePreviewStep sequence, string key)
                {
                    var candidates = children[sequence.location].Where(child => child.prepare == "true" || child.prepare == "check").ToArray();
                    if (candidates.Length == 0) return;
                    EditorGUILayout.LabelField("准备入口", "待判定（源码预览）");
                    Observe("prepare:" + prefix + sequence.location, "待判定（源码预览）");
                    if (DrawPrepareRuleToggle(key))
                        foreach (var candidate in candidates)
                        {
                            string rule = candidate.nodeId + " → " + (string.IsNullOrEmpty(candidate.onMatchStartAt)
                                ? candidate.prepare == "true" ? "下一步（默认入口）" : "未配置入口" : candidate.onMatchStartAt)
                                + (candidate.prepare == "check" ? " · 仅检查" : " · 可省略的准备步骤");
                            EditorGUILayout.LabelField(rule, EditorStyles.wordWrappedMiniLabel);
                            Observe("prepare-rule:" + prefix + candidate.location, rule);
                        }
                }
                int hiddenDepth = -1;
                var memberships = new Dictionary<string, PublicStepGroup[]>(StringComparer.Ordinal);
                foreach (var step in nodes)
                {
                    if (hiddenDepth >= 0 && step.depth > hiddenDepth) continue;
                    hiddenDepth = -1;
                    bool control = !IsPreviewAction(step);
                    memberships.TryGetValue(step.parentLocation ?? "", out var groups);
                    groups ??= Array.Empty<PublicStepGroup>();
                    bool publicSequence = step.kind == "Sequence" && IsPublicGroupSource(step.sourcePath)
                        && (groups.Length == 0 || groups.Last().sourcePath != step.sourcePath);
                    if (publicSequence) groups = groups.Concat(new[] { new PublicStepGroup {
                        nodeId = step.nodeId, sourcePath = step.sourcePath, previewLocation = step.location } }).ToArray();
                    memberships[step.location] = groups;
                    int publicDepth = groups.Count(group => group.previewLocation != step.location
                        && !(hideRootSequence && group.previewLocation == root.location));
                    int depth = Math.Max(0, step.depth - (hideRootSequence ? 1 : 0) - publicDepth) + baseDepth;
                    string location = prefix + step.location;
                    if (step.parentLocation != null && (step.location == step.parentLocation + ".else"
                        || step.location == step.parentLocation + ".else[0]")) DrawElseLabel(depth);
                    if (step.kind == "StepGroup")
                    {
                        var preview = DrawPublicGroupReference(step, location, depth, ancestors, guide);
                        if (preview != null)
                            DrawNodes(preview.Steps, location + "/", depth + 1, ancestors.Concat(new[] { preview.Path }).ToArray());
                        continue;
                    }
                    if (control)
                    {
                        string key = "preview:" + file.sourcePath + "\n" + location;
                        string label = step.kind switch { "Sequence" => "顺序组", "If" or "if" => "条件分支",
                            "BoundedLoop" or "repeat_while" => "循环", _ => step.kind };
                        if (!publicSequence && !(hideRootSequence && ReferenceEquals(root, step)) && !DrawStepGroup(key, label, step.nodeId + "\n" + step.location, depth, treeIndent: true))
                        { hiddenDepth = step.depth; continue; }
                        if (!publicSequence) DrawPreparation(step, key);
                        continue;
                    }
                    string state = step.kind == "if" ? "条件步骤" : step.kind == "repeat_while" ? "循环步骤" : ancestors.Length > 0 ? "组内步骤" : "用例内容";
                    DrawStepRow(location, step.title ?? step.stepId, state, PreviewDuration,
                        string.IsNullOrEmpty(step.timeout) ? "未配置" : step.timeout, subtitle: PreviewStepSubtitle(step.stepId),
                        suffix: PublicGroupSuffix(groups), previewDepth: depth, guide: guide);
                    if (_selectedWorkspaceStep != location) continue;
                    if (ancestors.Length > 0) DrawValue("公共组来源", ancestors[ancestors.Length - 1]);
                    DrawPublicGroupDetails(groups);
                    foreach (var group in groups)
                    {
                        var sequence = nodes.First(item => item.location == group.previewLocation);
                        DrawPreparation(sequence, "preview:" + file.sourcePath + "\n" + prefix + sequence.location);
                    }
                    DrawValue("Step ID", step.stepId);
                    DrawValue("Node ID", step.nodeId);
                    DrawValue("Instance ID", "尚未生成（由执行器在运行时分配）");
                    DrawValue("配置参数", step.arguments);
                    DrawValue("参数绑定", step.bindings);
                }

                guide?.Finish(this, prefix);
            }
        }

        private void DrawExecutionDetail(FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (!KnownSnapshot(snapshot)) return;
            if (_guiSuiteKey != SuiteHistoryIdentity(snapshot?.suite))
            { EditorGUILayout.HelpBox("所查看的运行已不在当前快照中；可选择新的运行或用例。", MessageType.Info); return; }
            var item = snapshot?.suite?.caseRuns.FirstOrDefault(row => row.runId == _guiRunId);
            string caseId = item?.caseId;
            GUILayout.Label(new GUIContent(AcceptedCaseTitle(snapshot.acceptedPlan, caseId, item?.rowId), caseId + " / " + item?.rowId), EditorStyles.boldLabel);
            bool completed = item?.finishedAtUtcMs > 0;
            if (completed && _guiDetailContent == DetailContent.Record)
            {
                EditorGUILayout.HelpBox(_guiLastRunLoading ? "正在核验本次运行报告；以下保留最后一次步骤快照。"
                    : _guiLastRunNotice == "" ? "报告详情暂不可用；以下保留最后一次步骤快照。" : _guiLastRunNotice, MessageType.Info);
            }
            if (!string.IsNullOrEmpty(item?.errorCode)) EditorGUILayout.HelpBox(item.errorCode + ": " + item.detail, MessageType.Error);
            var plan = snapshot?.acceptedPlan;
            var definition = plan?.Cases.FirstOrDefault(row => row.CaseId == caseId);
            if (!completed && !LiveDetailExecution)
            {
                string notice = ExecutionRevoked(snapshot, _gui)
                    ? "原执行资格已撤销；以下保留停止前最后一次快照，步骤计时已冻结。强制停止不会执行业务 Finally/Cleanup。"
                    : "此运行已无可确认的实时快照；以下保留最后一次观察，步骤计时已冻结，最终状态请以已核验报告为准。";
                EditorGUILayout.HelpBox(notice, MessageType.Warning);
                Observe("执行快照状态", ExecutionRevoked(snapshot, _gui) ? "已撤销" : "未确认");
            }
            if (LiveDetailExecution && _detailObservation?.run != null)
                DrawStepProgress(DescribeStepProgress(definition, _detailObservation.run, item));
            DrawStepHeader();
            using var scroll = new EditorGUILayout.ScrollViewScope(_detailScroll, false, true);
            _detailScroll = scroll.scrollPosition;
            if (definition != null)
            {
                var selection = plan.Suite.Selection.FirstOrDefault(row => row.CaseId == caseId && row.SelectionId == item?.rowId);
                if (selection != null) DrawInputParameters("run:" + _guiSuiteKey + ":" + _guiRunId,
                    ("Case 输入（已接受计划）", selection.InputsJson, "无参数", "本次运行输入"));
                DrawCasePlan(definition, _detailObservation, item, plan);
            }
            else if (_detailObservation?.run?.plan != null)
            {
                var acceptedCase = snapshot.suite.plan?.cases?.FirstOrDefault(row => row.caseInstanceId == item?.caseInstanceId
                    && row.caseId == caseId && row.rowId == item?.rowId);
                if (acceptedCase != null) DrawInputParameters("run:" + _guiSuiteKey + ":" + _guiRunId,
                    ("冻结 Case 输入", acceptedCase.parametersJson, "无参数", "本次运行输入"));
                DrawLegacySteps(_detailObservation.run);
            }
            else EditorGUILayout.HelpBox("尚无可确认的 Step 计划。", MessageType.Info);
            if (!completed && (_taskDetails = EditorGUILayout.Foldout(_taskDetails, "任务详情 / 报告", true)))
            {
                DrawIdentity("Run ID", _guiRunId);
                DrawIdentity("Operation ID", snapshot?.suite?.operationId);
                GUILayout.Label("业务 / 清理 / 报告：" + item?.businessOutcome + " / " + item?.cleanupOutcome + " / " + item?.reportOutcome,
                    EditorStyles.wordWrappedMiniLabel);
                if (_detailObservation?.run != null) DrawTaskDetails(_detailObservation.run);
                if (!completed && !string.IsNullOrEmpty(item?.reportDirectory)) RevealButton("Case 报告", item.reportDirectory);
            }
        }

        internal static IEnumerable<FlowAction> PlanActions(FlowNode node)
        {
            if (node == null) yield break;
            if (node is FlowAction action) { yield return action; yield break; }
            IEnumerable<FlowNode> children = node is FlowSequence sequence ? sequence.Children
                : node is FlowIf branch ? new[] { branch.Then, branch.Else }
                : node is FlowBoundedLoop loop ? new[] { loop.Probe, loop.Body } : Array.Empty<FlowNode>();
            foreach (var child in children)
                foreach (var nested in PlanActions(child)) yield return nested;
        }

        private void DrawCasePlan(FlowCase definition, FlowExecutionService.CurrentSnapshot observation, FlowStepSuiteCaseResult result, FlowPlan sourcePlan)
        {
            if (!ReferenceEquals(_displayedCase, definition))
            {
                _displayedCase = definition;
                _displayedNodeSources.Clear();
                if (!string.IsNullOrEmpty(sourcePlan?.SourceMapJson))
                {
                    var map = FlowStepJsonCodec.ParseObject(sourcePlan.SourceMapJson);
                    foreach (var field in map.Elements())
                    {
                        var path = FlowSchemaApi.Property(field, "sourcePath")?.Value;
                        if (path != null) _displayedNodeSources[FlowSchemaApi.Name(field)] = path;
                    }
                }
                _normalDisplayActions = PlanActions(definition.Normal).ToArray();
                _finallyDisplayActions = PlanActions(definition.Finally).ToArray();
                _displayedPublicGroups = PublicGroupMembership(definition, sourcePlan?.SourceMapJson);
            }
            if (LiveDetailExecution && observation?.run?.runId == result?.runId && observation.executionDeadlineUtcMs > 0)
                EditorGUILayout.LabelField("当前 Step 剩余", $"{Math.Max(0, observation.executionDeadlineUtcMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000d:0.0} 秒（含所属阶段上限）");
            CollectPlanOmissions(_omittedPlanNodes, definition, observation, result, sourcePlan?.Suite);
            CollectPublicGroupObservations(observation, result);
            DrawPlanPhase("Normal", definition.Normal, _normalDisplayActions, observation, result);
            DrawPlanPhase("Finally", definition.Finally, _finallyDisplayActions, observation, result);
        }

        private void CollectPublicGroupObservations(FlowExecutionService.CurrentSnapshot observation, FlowStepSuiteCaseResult result)
        {
            _attentionPublicGroups.Clear();
            _observedPublicGroups.Clear();
            var run = observation?.run;
            if (run?.steps == null || run.runId != result?.runId || observation.occurrences == null
                || _displayedPublicGroups.Count == 0) return;

            bool live = LiveDetailExecution;
            bool revoked = ExecutionRevoked(_guiPinnedExecution, _gui);
            long observedAt = live ? _guiNow : observation.observedAtUtcMs;
            foreach (var occurrence in observation.occurrences)
            {
                if (!_displayedPublicGroups.TryGetValue(occurrence.NodeId, out var groups) || groups.Length == 0) continue;
                int index = occurrence.RecordIndex;
                if (index < 0 || index >= run.steps.Count) continue;
                var record = run.steps[index];
                if (record?.instanceId != occurrence.InstanceId) continue;
                bool active = index == run.cursor && ActiveStepRecord(record);
                string state = active ? live ? "运行中" : revoked ? "已停止" : "未知"
                    : record.stage == "Pending" && record.cleanupState != "SkippedByImmediateStop" ? "未开始"
                    : PublicGroupStepState(record.outcome.ToString(), record.cleanupState, record.startedAtUtcMs);
                foreach (var group in groups)
                {
                    if (!_observedPublicGroups.TryGetValue(group.nodeId, out var aggregate))
                        _observedPublicGroups.Add(group.nodeId, aggregate = new PublicGroupObservation());
                    aggregate.Add(state, record.startedAtUtcMs, active ? observedAt : record.finishedAtUtcMs);
                    if ((live && active) || StepIcon(record) == ProgressIcon.Failed) _attentionPublicGroups.Add(group.nodeId);
                }
            }
        }

        private string PlanPublicGroupState(string nodeId, PublicGroupObservation aggregate,
            FlowExecutionService.CurrentSnapshot observation, FlowStepSuiteCaseResult result, bool omitted)
        {
            if (omitted) return "已省略";
            if (result == null) return "公共组";
            var control = observation?.control;
            bool active = control?.PredicateRunId == result.runId && control?.HasActiveNode(nodeId) == true;
            if (active || aggregate?.HasActiveStep == true)
            {
                if (LiveDetailExecution) return IsExecutionPaused(_gui) ? "已暂停" : "运行中";
                if (result.finishedAtUtcMs == 0) return ExecutionRevoked(_guiPinnedExecution, _gui) ? "已停止" : "未知";
            }
            string fallback = observation?.run == null ? "未知" : result.finishedAtUtcMs > 0 ? "未执行"
                : LiveDetailExecution ? "未开始" : "未知";
            return aggregate?.State(fallback) ?? fallback;
        }

        // Project the committed plan before drawing: collapsed groups have the same state as expanded groups.
        internal static void CollectPlanOmissions(Dictionary<string, string> omitted, FlowCase definition,
            FlowExecutionService.CurrentSnapshot observation, FlowStepSuiteCaseResult result, FlowSuite suite)
        {
            omitted.Clear();
            if (result == null) return;
            bool skipFinally = suite?.SkipsFinally(result.rowId) == true
                && suite.Selection.Any(row => row.SelectionId == result.rowId && row.CaseId == definition.CaseId);
            bool sameRun = !string.IsNullOrEmpty(result.runId) && observation?.run?.runId == result.runId;
            var control = sameRun && observation.control?.PredicateRunId == result.runId ? observation.control : null;
            if (!skipFinally && control == null) return;
            var instantiated = new HashSet<string>(sameRun && observation.occurrences != null
                ? observation.occurrences.Select(item => item.NodeId) : Enumerable.Empty<string>(), StringComparer.Ordinal);
            var choices = control?.PrepareSelections.ToDictionary(item => item.nodeId, item => item.selected);
            Visit(definition.Normal, null);
            Visit(definition.Finally, skipFinally ? "套件省略" : null);

            bool Visit(FlowNode node, string reason)
            {
                if (node == null) return false;
                bool allOmitted = reason != null;
                if (node is FlowSequence seq)
                {
                    bool matched = choices != null && choices.ContainsKey(seq.NodeId);
                    int entry = matched ? seq.PrepareEntry(choices[seq.NodeId]) : 0;
                    allOmitted = seq.Children.Count == 0 ? reason != null : true;
                    for (int i = 0; i < seq.Children.Count; i++)
                    {
                        var child = seq.Children[i];
                        string childReason = reason;
                        if (matched && child is FlowAction step && (step.Prepare == "check" || step.Prepare == "true" && i < entry))
                            childReason ??= "已省略";
                        if (!Visit(child, childReason)) allOmitted = false;
                    }
                }
                else if (node is FlowIf branch)
                {
                    bool? decision = control?.SinglePassDecision(node.NodeId);
                    bool thenOmitted = Visit(branch.Then, reason ?? (decision == false ? "分支未选" : null));
                    bool elseOmitted = Visit(branch.Else, reason ?? (decision == true ? "分支未选" : null));
                    allOmitted = thenOmitted && (branch.Else == null || elseOmitted);
                }
                else if (node is FlowBoundedLoop loop)
                {
                    bool probeOmitted = Visit(loop.Probe, reason);
                    bool bodyOmitted = Visit(loop.Body, reason);
                    allOmitted = (loop.Probe == null || probeOmitted) && bodyOmitted;
                }
                else if (instantiated.Contains(node.NodeId)) allOmitted = false;
                if (allOmitted) omitted.Add(node.NodeId, reason ?? "已省略");
                return allOmitted;
            }
        }

        private void DrawStepHeader()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            GUILayout.Label("Step", GUILayout.MinWidth(40), GUILayout.ExpandWidth(true));
            GUILayout.Label("状态", GUILayout.Width(88));
            GUILayout.Label("实际耗时", GUILayout.Width(68));
            GUILayout.Label("配置超时", GUILayout.Width(68));
            GUILayout.Space(GUI.skin.verticalScrollbar.fixedWidth + GUI.skin.verticalScrollbar.margin.left);
            EditorGUILayout.EndHorizontal();
            Observe("步骤表头", "Step / 状态 / 实际耗时 / 配置超时");
        }

        private void DrawPlanPhase(string phase, FlowNode node, FlowAction[] actions, FlowExecutionService.CurrentSnapshot observation, FlowStepSuiteCaseResult result)
        {
            string key = string.IsNullOrEmpty(_guiRunId) ? "plan::" + _displayedCase.CaseId + ":" + phase
                : RunPhaseKey(_guiRunId, _displayedCase.CaseId, phase);
            if (!DrawStepGroup(key, PhaseTitle(phase) + (actions.Length == 0 ? " · 无步骤" : " · " + actions.Length + " 个步骤"), PhaseStepCountTooltip)) return;
            DrawPlanNode(node, observation, result, phaseRoot: true);
        }

        private void DrawPlanNode(FlowNode node, FlowExecutionService.CurrentSnapshot observation, FlowStepSuiteCaseResult result, FlowSequence parent = null, bool phaseRoot = false,
            int depth = 0, PublicGroupGuide guide = null)
        {
            if (node == null) return;
            if (node is FlowSequence sequence)
            {
                bool isGroup = _displayedPublicGroups.TryGetValue(node.NodeId, out var groups)
                    && groups.Length > 0 && groups.Last().nodeId == node.NodeId;
                if (isGroup)
                {
                    string groupKey = PlanPublicGroupKey(_guiRunId, node.NodeId);
                    bool defaultExpanded = result == null || _attentionPublicGroups.Contains(node.NodeId);
                    bool omitted = _omittedPlanNodes.ContainsKey(node.NodeId);
                    _observedPublicGroups.TryGetValue(node.NodeId, out var aggregate);
                    string state = PlanPublicGroupState(node.NodeId, aggregate, observation, result, omitted);
                    if (!DrawRunPublicGroup(groupKey, groups.Last(), depth, guide, defaultExpanded,
                        state, aggregate, omitted, showBudget: result != null)) return;
                    var childGuide = new PublicGroupGuide(depth);
                    foreach (var child in sequence.Children)
                        DrawPlanNode(child, observation, result, sequence, depth: depth + 1, guide: childGuide);
                    childGuide.Finish(this, groupKey);
                    return;
                }

                string key = "plan:" + _guiRunId + ":" + node.NodeId;
                if (!phaseRoot && !DrawStepGroup(key, "顺序组", node.NodeId, depth, treeIndent: true)) return;
                DrawPrepareDetails(sequence, observation);
                int childDepth = phaseRoot ? depth : depth + 1;
                foreach (var child in sequence.Children)
                    DrawPlanNode(child, observation, result, sequence, depth: childDepth, guide: guide);
                return;
            }
            if (node is FlowAction action)
            {
                var occurrences = observation?.occurrences?.Where(item => item.NodeId == action.NodeId).ToArray()
                    ?? Array.Empty<FlowOccurrenceSnapshot>();
                if (occurrences.Length == 0)
                {
                    string state = result == null ? "计划预览" : observation == null ? "等待状态" : result.finishedAtUtcMs > 0 ? "未执行" : "未开始";
                    bool omitted = _omittedPlanNodes.TryGetValue(node.NodeId, out string reason);
                    if (omitted) state = reason;
                    var control = observation?.control;
                    var choice = parent == null || control == null || control.PredicateRunId != result?.runId ? null
                        : control.PrepareSelections.FirstOrDefault(item => item.nodeId == parent.NodeId);
                    if (choice != null && action.Prepare != "")
                    {
                        int index = parent.Children.ToList().IndexOf(action);
                        string check = index == choice.selected - 1 ? "命中" : choice.selected == 0 || index >= choice.selected ? "不匹配" : "未检查";
                        state = action.Prepare == "check" ? check : omitted ? "省略 / " + check : state;
                    }
                    DrawActionRow(action, null, state, action.NodeId, observation: observation, depth: depth, guide: guide, omitted: omitted);
                }
                else foreach (var occurrence in occurrences)
                {
                    var record = observation.run.steps.FirstOrDefault(row => row.instanceId == occurrence.InstanceId);
                    DrawActionRow(action, record, record == null ? "未知" : DetailStepState(record), occurrence.InstanceId,
                        occurrence.InstanceId, observation, depth, guide);
                }
                return;
            }
            if (node is FlowIf branch)
            {
                var control = observation?.control;
                bool pending = result != null && control != null && control.PredicateRunId == result.runId
                    && !control.HasEvaluatedPredicate(node.NodeId);
                string key = "plan:" + _guiRunId + ":" + node.NodeId;
                if (!DrawStepGroup(key, "条件分支", node.NodeId, depth, treeIndent: true, pending: pending)) return;
                var children = new PublicGroupGuide(depth);
                DrawPlanNode(branch.Then, observation, result, depth: depth + 1, guide: children);
                if (branch.Else != null)
                {
                    DrawElseLabel(depth + 1);
                    DrawPlanNode(branch.Else, observation, result, depth: depth + 1, guide: children);
                }
                children.Finish(this, key);
            }
            else if (node is FlowBoundedLoop loop && DrawStepGroup("plan:" + _guiRunId + ":" + node.NodeId,
                "循环 · 最多 " + loop.MaxIterations + " 次", node.NodeId, depth, treeIndent: true))
            {
                DrawPlanNode(loop.Probe, observation, result, depth: depth + 1, guide: guide);
                DrawPlanNode(loop.Body, observation, result, depth: depth + 1, guide: guide);
            }
        }

        private static void DrawElseLabel(int depth)
        {
            Rect rect = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight);
            rect.xMin += PreviewIndent(depth, rect.width - 48f);
            GUI.Label(rect, "否则", EditorStyles.miniLabel);
        }

        private void DrawActionDefinition(FlowAction action, string instanceId)
        {
            DrawValue("Node ID", action.NodeId);
            if (_displayedNodeSources.TryGetValue(action.NodeId, out string source)) DrawValue("来源", source);
            if (action.Prepare != "") DrawValue("Prepare", action.Prepare + " → " + action.OnMatchStartAt);
            DrawValue("Instance ID", instanceId ?? "无可确认实例（源码预览或运行记录未提供）");
            DrawValue("配置参数", action.ArgumentsJson);
            DrawValue("参数绑定", action.BindingsJson);
        }

        private void DrawActionRow(FlowAction action, FlowStepRecord record, string state, string id, string instanceId = null,
            FlowExecutionService.CurrentSnapshot observation = null, int depth = 0, PublicGroupGuide guide = null, bool omitted = false)
        {
            var duration = GUIContent.none;
            if (record?.startedAtUtcMs > 0) GetDetailStepTiming(record, out duration);
            _displayedPublicGroups.TryGetValue(action.NodeId, out var groups);
            if (groups?.Length > 0 && state.StartsWith("省略 / ", StringComparison.Ordinal)) state = "已省略";
            DrawStepRow(id, action.StepId, state, record?.startedAtUtcMs > 0 ? duration : PreviewDuration, action.TimeoutMs,
                DetailStepIcon(record), action.Subtitle, previewDepth: depth, guide: guide, omitted: omitted);
            if (_selectedWorkspaceStep != id) return;
            DrawPublicGroupDetails(groups, observation);
            DrawActionDefinition(action, instanceId);
            if (record != null)
            {
                DrawError("步骤错误", record.error);
                DrawStepEvidence(record.checkpointJson, record.inputsFrozen ? record.boundInputsJson : null,
                    record.inputsFrozen ? record.boundInputSourcesJson : null);
            }
        }

        private void DrawStepRow(string id, string name, string state, GUIContent elapsed, long timeoutMs, ProgressIcon icon = ProgressIcon.NotRun, string subtitle = "", string namePrefix = "", string suffix = "", int previewDepth = 0, PublicGroupGuide guide = null, bool omitted = false)
        {
            DrawStepRow(id, name, state, elapsed, (timeoutMs / 1000d).ToString("0.###", CultureInfo.InvariantCulture) + " s",
                timeoutMs.ToString(CultureInfo.InvariantCulture), icon, subtitle, namePrefix, suffix, previewDepth: previewDepth, guide: guide, omitted: omitted);
        }

        private bool DrawStepRow(string id, string name, string state, GUIContent elapsed, string timeout, string observedTimeout = null, ProgressIcon icon = ProgressIcon.NotRun, string subtitle = "", string namePrefix = "", string suffix = "", string publicGroupPath = null, bool groupExpanded = false,
            int previewDepth = 0, PublicGroupGuide guide = null, bool omitted = false, string stateTooltip = null, string timeoutTooltip = null)
        {
            bool publicGroup = publicGroupPath != null;
            bool hasSubtitle = !string.IsNullOrWhiteSpace(subtitle);
            string displayName = hasSubtitle ? namePrefix + subtitle.Trim() : name;
            _stepTitleStyle ??= new GUIStyle(EditorStyles.label) { clipping = TextClipping.Clip, wordWrap = false, richText = false };
            EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
            if (EditorGUI.indentLevel > 0) GUILayout.Space(Math.Min(EditorGUI.indentLevel, 16) * 14);
            Rect circle = GUILayoutUtility.GetRect(16, 18, GUILayout.Width(16));
            Rect titleRect = GUILayoutUtility.GetRect(40, EditorGUIUtility.singleLineHeight,
                GUILayout.MinWidth(40), GUILayout.ExpandWidth(true));
            // Move the name and icon within their cell so timing columns retain their width and position.
            float iconLeft = circle.x;
            float available = titleRect.width - 40f;
            float indent = PreviewIndent(previewDepth, available);
            circle.x += indent;
            titleRect.xMin += indent;
            if (!publicGroup) DrawProgressCircle(circle, icon, 0, state, omitted);
            string tooltip = publicGroup ? (publicGroupPath.Length > 0 ? publicGroupPath : "来源未记录，请刷新")
                : name + (hasSubtitle ? "\n" + subtitle : "") + suffix + "\n" + id;
            var line = new Rect(titleRect.x, titleRect.y, titleRect.width, EditorGUIUtility.singleLineHeight);
            if (publicGroup)
            {
                var toggle = new Rect(circle.x, line.y, circle.width, line.height);
                groupExpanded = EditorGUI.Foldout(toggle, groupExpanded, new GUIContent("", tooltip));
                if (GUI.Button(titleRect, new GUIContent("", tooltip), GUIStyle.none)) groupExpanded = !groupExpanded;
                ObserveAt("public-group-toggle:" + id, groupExpanded.ToString(), toggle);
                DrawPublicGroupIcon(new Rect(line.x, line.y, 16, line.height), omitted);
                line.xMin += 16;
            }
            else if (GUI.Button(titleRect, new GUIContent("", tooltip), GUIStyle.none))
                _selectedWorkspaceStep = _selectedWorkspaceStep == id ? "" : id;
            var titleStyle = _stepTitleStyle;
            if (omitted)
            {
                _omittedTitleStyle ??= new GUIStyle(_stepTitleStyle);
                _omittedTitleStyle.normal.textColor = OmittedRowColor;
                titleStyle = _omittedTitleStyle;
            }
            DrawPublicStepLabel(line, displayName, suffix, tooltip, titleStyle);
            string rowKind = publicGroup ? "public-group" : "step";
            ObserveAt(rowKind + "-icon:" + id, omitted ? "虚线" : "", circle);
            ObserveAt(rowKind + "-title:" + id, displayName + suffix, titleRect);
            ObserveAt(rowKind + "-tooltip:" + id, tooltip, titleRect);
            if (publicGroup) ObserveAt("public-group-reference:" + id, publicGroupPath, titleRect);
            GUILayout.Label(new GUIContent(state, stateTooltip ?? state), omitted ? titleStyle : GUI.skin.label, GUILayout.Width(88));
            Rect statusRect = GUILayoutUtility.GetLastRect();
            ObserveAt(rowKind + "-status:" + id, state, statusRect);
            GUILayout.Label(elapsed, GUILayout.Width(68));
            GUILayout.Label(new GUIContent(timeout, timeoutTooltip
                ?? (publicGroup ? "" : "Step 执行超时；不包含 Cleanup 或整个 Case 的预算。")), GUILayout.Width(68));
            EditorGUILayout.EndHorizontal();
            if (guide != null && Event.current.type == EventType.Repaint)
            {
                float guideX = iconLeft + PreviewIndent(guide.ParentDepth, available) + circle.width * .5f;
                float elbow = circle.x - guideX - 2f;
                if (elbow > 0f)
                {
                    Rect row = GUILayoutUtility.GetLastRect();
                    guide.Add(new Rect(guideX, row.yMin, 1f, row.height + 2f), circle.center.y + 1f);
                    EditorGUI.DrawRect(new Rect(guideX, circle.center.y, elbow, 1f), PreviewGuideColor);
                }
            }
            Observe(rowKind + ":" + id, displayName + suffix + " / " + state + " / " + elapsed.text + " / " + (observedTimeout ?? timeout));
            return groupExpanded;
        }

        private static void DrawStepLabel(Rect rect, string text, string tooltip, GUIStyle style)
        {
            string full = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            var content = new GUIContent(full, tooltip);
            FitLabel(content, style, rect.width);
            GUI.Label(rect, content, style);
        }

        private static void FitLabel(GUIContent content, GUIStyle style, float width)
        {
            string full = content.text;
            if (style.CalcSize(content).x > width)
            {
                int low = 0, high = full.Length;
                while (low < high)
                {
                    int length = (low + high + 1) / 2;
                    content.text = full.Substring(0, length) + "…";
                    if (style.CalcSize(content).x <= width) low = length;
                    else high = length - 1;
                }
                if (low > 0 && char.IsHighSurrogate(full[low - 1])) low--;
                content.text = full.Substring(0, low) + "…";
            }
        }

        private void DrawLegacySteps(FlowStepRun run)
        {
            for (int i = 0; i < run.plan.steps.Length; i++)
            {
                var item = run.plan.steps[i];
                var record = run.steps.FirstOrDefault(row => row.instanceId == item.instanceId);
                GetDetailStepTiming(record, out var duration);
                DrawStepRow(item.instanceId, item.stepId, record == null ? "未执行" : DetailStepState(record),
                    record?.startedAtUtcMs > 0 ? duration : new GUIContent("—"), (long)(item.timeoutSeconds * 1000), DetailStepIcon(record));
                if (_selectedWorkspaceStep == item.instanceId && record != null) DrawStepDetails(item, record);
            }
        }
    }
}
