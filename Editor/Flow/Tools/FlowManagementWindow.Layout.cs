using System;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private const float DefaultCatalogFraction = .34f, DividerWidth = 6f, StatusHeight = 24f, StatusDiagnosticMargin = 2f;
        [SerializeField] private float _catalogFraction = DefaultCatalogFraction;
        private GUIStyle _statusIconStyle;
        private GUIStyle StatusIconStyle => _statusIconStyle ??= new GUIStyle(GUIStyle.none) { alignment = TextAnchor.MiddleCenter };
        private float _dividerGrabOffset;
        // The right pane shows exactly one detail view at a time; batch details replace the case detail instead of sharing it.
        private RightPaneMode _rightPaneMode, _batchReturnMode;

        internal enum RightPaneMode { Detail, Batch, Results, Responsibility }
        internal bool BatchDetailsOpen => _rightPaneMode == RightPaneMode.Batch;
        internal bool ShowingResults => _rightPaneMode == RightPaneMode.Results;
        internal bool ShowingResponsibility => _rightPaneMode == RightPaneMode.Responsibility;

        private void ShowRightPane(RightPaneMode mode)
        {
            if (mode == RightPaneMode.Batch && _guiBatchTiming.batch == null) return;
            if (mode == RightPaneMode.Batch && _rightPaneMode != RightPaneMode.Batch)
                _batchReturnMode = _rightPaneMode;
            _rightPaneMode = mode;
        }

        private void ShowDetailPane() => _rightPaneMode = RightPaneMode.Detail;

        private void CloseBatchDetails()
        {
            if (_rightPaneMode != RightPaneMode.Batch) return;
            var target = _batchReturnMode;
            if (target == RightPaneMode.Batch) target = RightPaneMode.Detail;
            if (target == RightPaneMode.Results && !CanViewResults(Latest)) target = RightPaneMode.Detail;
            _rightPaneMode = target;
        }

        private void DismissBatchDetails()
        {
            if (_rightPaneMode == RightPaneMode.Batch) _rightPaneMode = RightPaneMode.Detail;
        }

        private static float CatalogWidth(float width, float fraction)
        {
            float max = Mathf.Max(0, width - DividerWidth - Mathf.Min(350, width * .55f));
            return Mathf.Clamp(Mathf.Round(width * fraction), Mathf.Min(230, max), max);
        }

        private void DrawWorkspace(FlowExecutionService.CurrentSnapshot snapshot)
        {
            // Use the IMGUI content bounds, not the OS window (which includes docking/title chrome).
            var size = _monitorView.contentRect.size;
            if (!(size.x > 0 && size.y > 0)) size = position.size;
            float toolbarBottom = Mathf.Min(size.y, GlobalToolbarHeight);
            float top = toolbarBottom;
            float bottom = Mathf.Max(top, size.y - StatusHeight), height = bottom - top;
            float left = CatalogWidth(size.x, _catalogFraction);
            var gui = _sourceCatalogGui;
            DrawGlobalToolbar(new Rect(0, 0, size.x, toolbarBottom), snapshot);
            var divider = new Rect(left, top, DividerWidth, height);
            DrawWorkspaceDivider(divider, size.x);
            bool runPane = _runnerPane == RunnerPane.Run;
            GUILayout.BeginArea(new Rect(0, top, left, height));
            DrawRunnerPaneSwitch();
            if (!runPane)
            {
                DrawCatalogScanBar(gui);
                DrawCatalogTree(gui, snapshot, gui.Scanned && gui.ConfiguredRoot != gui.Root);
            }
            else if (_guiRunSession != null) DrawRunList();
            else GUILayout.Label("本窗口暂无运行实例。", EditorStyles.centeredGreyMiniLabel);
            GUILayout.EndArea();

            GUILayout.BeginArea(new Rect(divider.xMax, top, Mathf.Max(0, size.x - divider.xMax), height));
            DrawDetailHeader(snapshot, runPane);
            if (snapshot?.responsibility?.executionBlocked == true)
            {
                EditorGUILayout.HelpBox("无法开始运行：" + snapshot.responsibility.blockingReason, MessageType.Error);
                Observe("阻塞原因", snapshot.responsibility.blockingReason);
            }
            DrawExecutionNotice(snapshot);
            bool batchPane = BatchDetailsOpen && _guiBatchTiming.batch != null;
            if (ShowingResponsibility) DrawResponsibility(snapshot);
            else if (batchPane) DrawBatchDetails(_guiBatchTiming);
            else if (_guiResults != null) DrawResultOverview(_guiResults);
            else
            {
                if (IsExecutionPaused(snapshot)) EditorGUILayout.HelpBox(ExecutionPauseDetails(snapshot), MessageType.Warning);
                if (ResumePending(snapshot)) EditorGUILayout.HelpBox("已提交继续请求，正在等待执行器确认。", MessageType.Info);
                if (runPane && _guiRunSession == null && !CanInspectExecution(snapshot))
                    EditorGUILayout.HelpBox("本窗口没有可查看的运行记录。可在用例清单中选择测试项。", MessageType.Info);
                else DrawWorkspaceDetail(gui);
            }
            GUILayout.EndArea();
            DrawStatusBar(new Rect(0, bottom, size.x, size.y - bottom), snapshot);
        }

        private void DrawWorkspaceDivider(Rect rect, float width)
        {
            int id = GUIUtility.GetControlID("FlowRunner.Split".GetHashCode(), FocusType.Passive, rect);
            var evt = Event.current;
            EditorGUIUtility.AddCursorRect(rect, MouseCursor.ResizeHorizontal);
            switch (evt.GetTypeForControl(id))
            {
                case EventType.Repaint:
                    EditorGUI.DrawRect(rect, EditorGUIUtility.isProSkin ? new Color(.15f, .15f, .15f) : new Color(.72f, .72f, .72f));
                    EditorGUI.DrawRect(new Rect(rect.center.x, rect.y, 1, rect.height), EditorGUIUtility.isProSkin ? Color.gray : Color.white);
                    ObserveAt("工作区分割线", "", rect);
                    break;
                case EventType.MouseDown when evt.button == 0 && rect.Contains(evt.mousePosition):
                    if (evt.clickCount == 2) _catalogFraction = DefaultCatalogFraction;
                    else { GUIUtility.hotControl = id; _dividerGrabOffset = evt.mousePosition.x - rect.x; }
                    evt.Use(); Repaint(); break;
                case EventType.MouseDrag when GUIUtility.hotControl == id:
                    if (width > 0) _catalogFraction = CatalogWidth(width, (evt.mousePosition.x - _dividerGrabOffset) / width) / width;
                    evt.Use(); Repaint(); break;
                case EventType.MouseUp when GUIUtility.hotControl == id:
                    GUIUtility.hotControl = 0; evt.Use(); Repaint(); break;
            }
        }

        private static void DrawTabUnderline(Rect tab)
        {
            if (Event.current.type == EventType.Repaint)
                EditorGUI.DrawRect(new Rect(tab.x, tab.yMax - 2, tab.width, 2), EditorGUIUtility.isProSkin
                    ? new Color(.48f, .69f, .93f) : new Color(.18f, .40f, .69f));
        }

        private void DrawStatusBarIcon(Rect rect, string iconName, string tooltip, Action onClick,
            bool enabled, bool selected)
        {
            var icon = EditorGUIUtility.IconContent(iconName);
            var content = new GUIContent(icon.image, tooltip);
            using (new EditorGUI.DisabledScope(!enabled))
            {
                if (enabled) EditorGUIUtility.AddCursorRect(rect, MouseCursor.Link);
                if (GUI.Button(rect, content, StatusIconStyle)) onClick?.Invoke();
            }
            if (selected) DrawTabUnderline(rect);
        }

        private void DrawDetailHeader(FlowExecutionService.CurrentSnapshot snapshot, bool runPane)
        {
            using var bar = new EditorGUILayout.HorizontalScope(EditorStyles.toolbar);
            bool batchPane = BatchDetailsOpen && _guiBatchTiming.batch != null;
            string title = ShowingResponsibility ? "诊断中心"
                : batchPane ? "详情"
                : _guiResults != null ? "结果"
                : runPane ? "运行详情" : _guiDetailContent == DetailContent.Definition ? "用例详情" : "运行记录";
            GUILayout.Label(title, EditorStyles.boldLabel, GUILayout.MinWidth(0), GUILayout.ExpandWidth(true));
            Observe("详情标题", title);
            if (batchPane)
            {
                var view = _guiBatchTiming;
                if (view.current && view.batch != null && !view.batch.terminal
                    && GUILayout.Button("取消批次并清理", EditorStyles.toolbarButton, GUILayout.Width(120)))
                    FlowExecutionService.CancelRunnerSourceBatch(view.batch.batchId);
                if (GUILayout.Button(new GUIContent("收起", "收起批次详情，返回之前显示的右侧内容。"),
                    EditorStyles.toolbarButton, GUILayout.Width(48)))
                {
                    CloseBatchDetails();
                    Repaint();
                    GUIUtility.ExitGUI();
                }
                ObserveAt("批次收起按钮", "收起", GUILayoutUtility.GetLastRect());
            }
            else if (runPane && !ShowingResponsibility && _guiResults == null)
            {
                if (IsExecutionPaused(snapshot) && !ResumePending(snapshot) && GUILayout.Button("继续执行", EditorStyles.toolbarButton, GUILayout.Width(64))) ResumeExecution(snapshot);
                if (CanCancelExecution(snapshot) && snapshot.sourceBatch?.terminal != false && GUILayout.Button("取消本次运行并清理", EditorStyles.toolbarButton, GUILayout.Width(116))) CancelExecution(snapshot);
            }
        }

        private void DrawStatusBar(Rect bar, FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (Event.current.type == EventType.Repaint)
            {
                // The toolbar skin paints its fixed-height bottom border inside this taller footer.
                bool dark = EditorGUIUtility.isProSkin;
                EditorGUI.DrawRect(bar, dark ? new Color32(60, 60, 60, 255) : new Color32(203, 203, 203, 255));
                var topEdge = new Rect(bar.x, bar.y, bar.width, 1f / EditorGUIUtility.pixelsPerPoint);
                EditorGUI.DrawRect(topEdge, dark ? new Color32(74, 74, 74, 255) : new Color32(180, 180, 180, 255));
            }
            ObserveAt("底部状态栏", "", bar);
            var content = ExecutionStatusContent(snapshot);
            var batchTiming = _guiBatchTiming;
            if (KnownSnapshot(snapshot) && snapshot.responsibility?.executionBlocked != true)
            {
                if (batchTiming.preparing) content = new GUIContent("◌ 正在准备批次", content.tooltip);
                else if (batchTiming.current && batchTiming.batch?.reportOutcome == "Pending")
                    content = new GUIContent("◌ 正在写入并核验批次报告", "点击查看本次批次。");
                else if (batchTiming.timing.state == FlowRunTimingState.Frozen)
                    content = new GUIContent("◌ 批次状态待确认 · 截至最后一次观察", content.tooltip);
            }
            string label = DiagnosticCenterLabel(snapshot);
            const float statusIconSize = 20f, statusIconGap = 4f;
            float statusActionsWidth = statusIconSize * 2 + statusIconGap;
            var diagnostic = new Rect(bar.xMax - statusIconSize - StatusDiagnosticMargin,
                bar.y + (bar.height - statusIconSize) * .5f, statusIconSize, statusIconSize);
            var runDetails = new Rect(diagnostic.x - statusIconGap - statusIconSize,
                diagnostic.y, statusIconSize, statusIconSize);
            string batchText = BatchOverviewText(batchTiming);
            float maxBatch = Mathf.Max(0, bar.width - 5 - (statusActionsWidth + StatusDiagnosticMargin) - 160 - 8);
            float batchWidth = 0;
            if (batchText.Length > 0 && maxBatch > 1)
            {
                float desired = EditorStyles.miniLabel.CalcSize(new GUIContent(batchText)).x + 10;
                batchWidth = Mathf.Clamp(desired, Mathf.Min(120, maxBatch), Mathf.Min(340, maxBatch));
            }
            Rect batch = batchWidth > 5
                ? new Rect(runDetails.x - batchWidth, bar.y + 1, batchWidth - 4, bar.height - 2) : default;
            string catalogText = _runnerPane == RunnerPane.Catalog && _sourceCatalogGui.Scanned ? _guiCatalogMatchText : "";
            float catalogWidth = 0;
            if (catalogText.Length > 0 && bar.width >= 820)
            {
                float desired = EditorStyles.miniLabel.CalcSize(new GUIContent(catalogText)).x + 10;
                float max = Mathf.Max(0, bar.width - 5 - (statusActionsWidth + StatusDiagnosticMargin) - 160 - 8);
                catalogWidth = Mathf.Clamp(desired, Mathf.Min(160, max), Mathf.Min(300, max));
            }
            Rect catalog = catalogWidth > 5
                ? new Rect((batchWidth > 5 ? batch.x : runDetails.x) - catalogWidth, bar.y + 2, catalogWidth - 4, bar.height - 4) : default;
            float statusRight = batchWidth > 5 ? batch.x : runDetails.x;
            if (catalogWidth > 5) statusRight = Mathf.Min(statusRight, catalog.x);
            var status = new Rect(bar.x + 5, bar.y + 2, Mathf.Max(0, statusRight - bar.x - 9), bar.height - 4);
            bool canOpenRunDetails = CanInspectExecution(snapshot)
                || KnownSnapshot(snapshot) && !string.IsNullOrEmpty(snapshot.sourceBatch?.batchId);
            HandleNodeContext(status, () => CreateRuntimeContext(snapshot));
            GUI.Label(status, content, canOpenRunDetails ? EditorStyles.label : EditorStyles.miniLabel);
            ObserveAt("当前运行", content.text, status);
            if (catalogWidth > 5)
            {
                var catalogContent = new GUIContent(catalogText, _guiRunMatchedText
                    + (_guiCatalogSelectionCount > 0 ? "\n已高亮 " + _guiCatalogSelectionCount + " 项" : ""));
                FitLabel(catalogContent, EditorStyles.miniLabel, Mathf.Max(0, catalog.width - 4));
                GUI.Label(catalog, catalogContent, EditorStyles.miniLabel);
                ObserveAt("状态栏目录", catalogText, catalog);
            }
            if (batchWidth > 5) DrawBatchStatus(batch, batchTiming);
            DrawStatusBarIcon(runDetails,
                EditorGUIUtility.isProSkin ? "d_TextAsset Icon" : "TextAsset Icon",
                canOpenRunDetails ? "运行详情：查看当前运行/批次的步骤与结果。" : "暂无可查看的运行详情。",
                () => { ShowDetailPane(); InspectCurrentExecution(); }, canOpenRunDetails, false);
            ObserveAt("运行详情入口", canOpenRunDetails ? "可用" : "不可用", runDetails);
            string iconName = DiagnosticFaultCount(snapshot) > 0 ? "console.warnicon.sml" : "console.infoicon.sml";
            DrawStatusBarIcon(diagnostic, iconName, label + "：查看执行归属、故障和手动处置",
                ToggleDiagnosticCenter, true, ShowingResponsibility);
            ObserveAt("诊断中心入口", label, diagnostic);
        }
    }
}
