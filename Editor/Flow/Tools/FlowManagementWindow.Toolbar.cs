using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        internal Action<GenericMenu, Rect> ShowToolbarMenu = (menu, anchor) => menu.DropDown(anchor);

        private const int GlobalToolbarFontSize = 12;
        // Geometry is based on the 12 pt toolbar; Unity handles display DPI separately.
        private const float GlobalToolbarScale = GlobalToolbarFontSize / 12f;
        private static int ToolbarPoints(float basePoints) => Mathf.CeilToInt(basePoints * GlobalToolbarScale);
        private static int ExecutionPrimaryWidth => ToolbarPoints(144);
        private static int ExecutionMenuWidth => ToolbarPoints(22);
        private static int GlobalToolbarHeight => ToolbarPoints(EditorStyles.toolbar.fixedHeight > 0
            ? EditorStyles.toolbar.fixedHeight : EditorGUIUtility.singleLineHeight + 2);

        private static readonly Color RunAccent = new Color32(47, 125, 79, 255);
        private static readonly Color StopAccent = new Color32(168, 62, 62, 255);
        private static readonly Color PreparingAccent = new Color32(154, 116, 36, 255);
        private static readonly Color MutedAccent = new Color32(74, 74, 74, 255);

        private static Color ExecutionAccent(ExecutionSlotKind kind, bool enabled)
        {
            if (!enabled) return EditorGUIUtility.isProSkin ? MutedAccent : new Color32(180, 180, 180, 255);
            return kind switch {
                ExecutionSlotKind.RunSelected or ExecutionSlotKind.RunFiltered => EditorGUIUtility.isProSkin
                    ? RunAccent : new Color32(43, 120, 60, 255),
                ExecutionSlotKind.StopRun or ExecutionSlotKind.StopBatch or ExecutionSlotKind.Reset => StopAccent,
                ExecutionSlotKind.Preparing => PreparingAccent,
                _ => MutedAccent
            };
        }

        private GUIStyle _nativeToolbarButton, _largeToolbarButton, _largeToolbarMenu;
        internal GUIStyle GlobalToolbarButtonStyle
        {
            get
            {
                var source = EditorStyles.toolbarButton;
                if (_nativeToolbarButton == source && _largeToolbarButton != null) return _largeToolbarButton;
                _nativeToolbarButton = source;
                _largeToolbarButton = new GUIStyle(source) {
                    fontSize = GlobalToolbarFontSize, fixedHeight = 0, fixedWidth = 0,
                    alignment = TextAnchor.MiddleCenter, padding = new RectOffset(), contentOffset = Vector2.zero
                };
                _largeToolbarMenu = new GUIStyle(_largeToolbarButton) { padding = new RectOffset(0, ToolbarPoints(12), 0, 0) };
                return _largeToolbarButton;
            }
        }

        private void DrawGlobalToolbar(Rect bar, FlowExecutionService.CurrentSnapshot snapshot)
        {
            // Paint the bottom edge at the actual row height, not at the native toolbar height.
            bool dark = EditorGUIUtility.isProSkin;
            if (Event.current.type == EventType.Repaint)
                EditorGUI.DrawRect(bar, dark ? new Color32(60, 60, 60, 255) : new Color32(203, 203, 203, 255));
            var button = GlobalToolbarButtonStyle;
            ObserveAt("全局工具栏", "", bar);
            var execution = new Rect(bar.x + ToolbarPoints(4), bar.y, ExecutionPrimaryWidth, bar.height);
            var executionMenu = new Rect(execution.xMax, bar.y, ExecutionMenuWidth, bar.height);
            DrawExecutionControl(execution, executionMenu, snapshot);
            var results = new Rect(executionMenu.xMax, bar.y, ToolbarPoints(82), bar.height);
            bool liveDetail = HasPriorityExecution(snapshot) || _guiBatchTiming.preparing
                || _guiBatchTiming.batch != null && !CanViewResults(snapshot);
            string overviewLabel = liveDetail ? "详情" : "结果";
            using (new EditorGUI.DisabledScope(!CanOpenBatchOverview(snapshot)))
            {
                string hint = liveDetail ? "在右侧查看当前运行详情。"
                    : CanViewResults(snapshot) ? "在右侧查看本次运行结果。" : "暂无可查看的批次结果。";
                if (GUI.Button(results, new GUIContent(overviewLabel, hint), button))
                {
                    OpenBatchOverview();
                    GUIUtility.ExitGUI();
                }
                ObserveAt("查看结果", GUI.enabled.ToString(), results);
                ObserveAt("结果入口标签", overviewLabel, results);
            }
            var report = CurrentToolbarReport(snapshot, _clearedRunSessionKey);
            var more = new Rect(results.xMax, bar.y, ToolbarPoints(51), bar.height);
            if (GUI.Button(more, "更多", _largeToolbarMenu)) ShowExecutionMenu(snapshot, more, report);
            ObserveAt("全局更多", "", more);
            ObserveAt("报告可用", CanOpenToolbarReport(report).ToString(), more);
            var batchArea = new Rect(more.xMax + ToolbarPoints(8), bar.y + 1,
                Mathf.Max(0, bar.xMax - more.xMax - ToolbarPoints(10)), bar.height - 2);
            DrawBatchToolbar(batchArea, _guiBatchTiming);
            if (Event.current.type == EventType.Repaint)
            {
                using (new Handles.DrawingScope(button.normal.textColor))
                    DrawToolbarArrow(more.xMax - ToolbarPoints(9), more.center.y);
                float edge = 1f / EditorGUIUtility.pixelsPerPoint;
                EditorGUI.DrawRect(new Rect(bar.x, bar.yMax - edge, bar.width, edge),
                    dark ? new Color32(35, 35, 35, 255) : new Color32(153, 153, 153, 255));
            }
        }

        private static void DrawToolbarArrow(float centerX, float centerY)
        {
            float halfWidth = ToolbarPoints(8) * .5f, height = ToolbarPoints(4);
            float top = centerY - height * .5f;
            Handles.DrawAAConvexPolygon(new Vector3(centerX - halfWidth, top), new Vector3(centerX + halfWidth, top),
                new Vector3(centerX, top + height));
        }

        private GUIStyle _executionTextStyle, _executionBadgeStyle;
        private bool _executionPrimaryPressed, _executionMenuPressed;
        private GUIStyle ExecutionTextStyle => _executionTextStyle ??= new GUIStyle(EditorStyles.boldLabel) {
            fontSize = GlobalToolbarFontSize, alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip,
            padding = new RectOffset(), margin = new RectOffset(),
            normal = { textColor = Color.white }, hover = { textColor = Color.white }, active = { textColor = Color.white }
        };

        private GUIStyle ExecutionBadgeStyle => _executionBadgeStyle ??= new GUIStyle(EditorStyles.miniBoldLabel) {
            fontSize = Mathf.Max(9, ToolbarPoints(9)), alignment = TextAnchor.MiddleCenter, clipping = TextClipping.Clip,
            padding = new RectOffset(), margin = new RectOffset(), normal = { textColor = Color.white }
        };

        internal static void SplitRunBadge(string label, out string text, out string badge)
        {
            text = label ?? ""; badge = null;
            int open = text.LastIndexOf('（'), close = text.LastIndexOf('）');
            if (open <= 0 || close != text.Length - 1 || close <= open + 1) return;
            badge = text.Substring(open + 1, close - open - 1);
            text = text.Substring(0, open);
        }

        private void DrawExecutionText(Rect rect, ExecutionSlotView view, bool enabled)
        {
            string label = view.Label ?? "", badge = null;
            if (view.Kind is ExecutionSlotKind.RunSelected or ExecutionSlotKind.RunFiltered)
                SplitRunBadge(label, out label, out badge);
            float badgeWidth = string.IsNullOrEmpty(badge) ? 0
                : badge.Length <= 2 ? ToolbarPoints(14)
                : Mathf.Min(ToolbarPoints(30), ExecutionBadgeStyle.CalcSize(new GUIContent(badge)).x + ToolbarPoints(8));
            float left = rect.x + ToolbarPoints(22);
            float right = rect.xMax - ToolbarPoints(7) - (badgeWidth > 0 ? badgeWidth + ToolbarPoints(4) : 0);
            var style = ExecutionTextStyle;
            var content = new GUIContent(label, view.Tooltip);
            FitLabel(content, style, Mathf.Max(0, right - left));
            var previous = GUI.contentColor;
            GUI.contentColor = enabled ? Color.white : new Color(1f, 1f, 1f, .55f);
            GUI.Label(new Rect(left, rect.y, Mathf.Max(0, right - left), rect.height), content, style);
            if (badgeWidth > 0)
            {
                if (badge.Length <= 2)
                {
                    var center = new Vector2(rect.xMax - ToolbarPoints(6) - badgeWidth * .5f, rect.center.y);
                    using (new Handles.DrawingScope(new Color(1f, 1f, 1f, .22f)))
                        Handles.DrawSolidDisc(center, Vector3.forward, badgeWidth * .5f);
                    GUI.Label(new Rect(center.x - badgeWidth * .5f, center.y - badgeWidth * .5f, badgeWidth, badgeWidth),
                        new GUIContent(badge, view.Tooltip), ExecutionBadgeStyle);
                }
                else
                {
                    var badgeRect = new Rect(rect.xMax - badgeWidth - ToolbarPoints(6),
                        rect.center.y - ToolbarPoints(7), badgeWidth, ToolbarPoints(14));
                    EditorGUI.DrawRect(badgeRect, new Color(1f, 1f, 1f, .18f));
                    GUI.Label(badgeRect, new GUIContent(badge, view.Tooltip), ExecutionBadgeStyle);
                }
            }
            GUI.contentColor = previous;
        }

        private void DrawExecutionBackground(Rect primary, Rect menu, Color accent, bool enabled,
            bool hoverPrimary, bool hoverMenu)
        {
            if (Event.current.type != EventType.Repaint) return;
            Color Tone(Color color, bool hover, bool pressed)
            {
                if (!enabled) return color;
                return pressed && hover ? Color.Lerp(color, Color.black, .18f)
                    : hover ? Color.Lerp(color, Color.white, .10f) : color;
            }
            EditorGUI.DrawRect(primary, Tone(accent, hoverPrimary, _executionPrimaryPressed));
            EditorGUI.DrawRect(menu, Tone(accent, hoverMenu, _executionMenuPressed));
            var edge = EditorGUIUtility.isProSkin ? new Color(1f, 1f, 1f, .20f) : new Color(0f, 0f, 0f, .18f);
            var total = new Rect(primary.x, primary.y, menu.xMax - primary.x, primary.height);
            EditorGUI.DrawRect(new Rect(total.x, total.y, total.width, 1), edge);
            EditorGUI.DrawRect(new Rect(total.x, total.yMax - 1, total.width, 1), edge);
            EditorGUI.DrawRect(new Rect(total.x, total.y, 1, total.height), edge);
            EditorGUI.DrawRect(new Rect(total.xMax - 1, total.y, 1, total.height), edge);
            EditorGUI.DrawRect(new Rect(menu.x, menu.y + ToolbarPoints(3), 1, menu.height - ToolbarPoints(6)),
                new Color(1f, 1f, 1f, .28f));
        }

        private void DrawExecutionControl(Rect primary, Rect menu, FlowExecutionService.CurrentSnapshot snapshot)
        {
            var view = _guiExecutionSlot.Label == null ? BuildExecutionSlot(snapshot) : _guiExecutionSlot;
            var accent = ExecutionAccent(view.Kind, view.Enabled);
            var mouse = Event.current.mousePosition;
            if (Event.current.type == EventType.MouseDown)
            {
                _executionPrimaryPressed = primary.Contains(mouse);
                _executionMenuPressed = menu.Contains(mouse);
            }
            else if (Event.current.type == EventType.MouseUp || Event.current.type == EventType.MouseLeaveWindow)
                _executionPrimaryPressed = _executionMenuPressed = false;
            bool hoverPrimary = primary.Contains(mouse), hoverMenu = menu.Contains(mouse);
            DrawExecutionBackground(primary, menu, accent, view.Enabled, hoverPrimary, hoverMenu);
            using (new EditorGUI.DisabledScope(!view.Enabled))
            {
                if (GUI.Button(primary, new GUIContent("", view.Tooltip), GUIStyle.none))
                    OnExecutionPrimary(view.Kind, snapshot, primary);
            }
            if (GUI.Button(menu, new GUIContent("", ExecutionMenuTooltip(view)), GUIStyle.none))
                ShowExecutionSlotMenu(snapshot, menu);
            ObserveAt("执行主按钮", view.Kind + " / " + view.Enabled, primary);
            if (view.Kind is ExecutionSlotKind.RunSelected or ExecutionSlotKind.RunFiltered)
            {
                ObserveAt("运行所选", SelectedRunLabel() + " / " + string.IsNullOrEmpty(_guiRunBlockedReason), primary);
                ObserveAt("运行全部", FilteredRunLabel() + " / " + string.IsNullOrEmpty(_guiFilteredRunBlockedReason), primary);
            }
            else ObserveAt("停止按钮", view.Enabled.ToString(), primary);
            ObserveAt("执行菜单", view.Kind + " / True", menu);
            if (Event.current.type == EventType.Repaint)
            {
                DrawExecutionIcon(primary, view, view.Enabled);
                DrawExecutionText(primary, view, view.Enabled);
                using (new Handles.DrawingScope(view.Enabled ? Color.white : new Color(1f, 1f, 1f, .5f)))
                    DrawToolbarArrow(menu.center.x, menu.center.y);
                if (view.Kind == ExecutionSlotKind.Reset)
                {
                    var screen = primary;
                    screen.position = GUIUtility.GUIToScreenPoint(screen.position) - _guiOrigin;
                    _hardResetButtonRect = screen;
                }
            }
        }

        private static void DrawExecutionIcon(Rect rect, ExecutionSlotView view, bool enabled)
        {
            int size = ToolbarPoints(10);
            var icon = new Rect(rect.x + ToolbarPoints(7), Mathf.Floor(rect.center.y - size * .5f), size, size);
            var color = enabled ? Color.white : new Color(1f, 1f, 1f, .5f);
            switch (view.Kind)
            {
                case ExecutionSlotKind.RunSelected:
                case ExecutionSlotKind.RunFiltered:
                    using (new Handles.DrawingScope(color))
                        Handles.DrawAAConvexPolygon(new Vector3(icon.x, icon.y, 0), new Vector3(icon.x, icon.yMax, 0),
                            new Vector3(icon.xMax, icon.center.y, 0));
                    break;
                case ExecutionSlotKind.StopRun:
                case ExecutionSlotKind.StopBatch:
                case ExecutionSlotKind.Reset:
                    EditorGUI.DrawRect(icon, color);
                    break;
                case ExecutionSlotKind.Preparing:
                    using (new Handles.DrawingScope(color))
                        Handles.DrawWireDisc(icon.center, Vector3.forward, size * .4f);
                    break;
                case ExecutionSlotKind.Busy:
                    using (new Handles.DrawingScope(color))
                        Handles.DrawSolidDisc(icon.center, Vector3.forward, size * .25f);
                    break;
            }
        }

        private void OnExecutionPrimary(ExecutionSlotKind kind, FlowExecutionService.CurrentSnapshot snapshot, Rect anchor)
        {
            switch (kind)
            {
                case ExecutionSlotKind.RunSelected:
                    _ = RunCatalogSelectionAsync();
                    Repaint();
                    break;
                case ExecutionSlotKind.RunFiltered:
                    ShowFilteredRunMenu(anchor);
                    break;
                case ExecutionSlotKind.Preparing:
                    if (_catalogRunPreparing) CancelCatalogRunPreparation();
                    break;
                case ExecutionSlotKind.StopRun:
                    if (CanCancelExecution(snapshot)) CancelExecution(snapshot);
                    else ShowHardResetMenu(anchor, snapshot, false);
                    break;
                case ExecutionSlotKind.StopBatch:
                    CancelExecutionBatch(snapshot);
                    break;
                case ExecutionSlotKind.Reset:
                    ShowHardResetMenu(anchor, snapshot, true);
                    break;
            }
        }

        internal readonly struct ToolbarReport
        {
            internal readonly string Scope, DirectoryPath, FilePath;
            internal readonly FlowReportArtifact Export;
            internal bool HasDeclaredFile => !string.IsNullOrWhiteSpace(FilePath);
            internal bool SameFile(ToolbarReport other) => string.Equals(FilePath, other.FilePath, HistoryPathComparison)
                && string.Equals(DirectoryPath, other.DirectoryPath, HistoryPathComparison);
            internal ToolbarReport(string scope, string directory, string file, FlowReportArtifact export)
            { Scope = scope; DirectoryPath = directory; FilePath = file; Export = export; }
        }

        // Only the current submission can own this button. A selected Case, filtered row or old report is not a fallback.
        internal static ToolbarReport CurrentToolbarReport(FlowExecutionService.CurrentSnapshot snapshot, string clearedSession = null)
        {
            string key = RunSessionKey(snapshot);
            if (key == null || key == clearedSession) return default;
            if (key.Contains(":batch:", StringComparison.Ordinal))
            {
                var batch = snapshot.sourceBatch;
                if (snapshot.requestPending && batch.terminal) return default;
                string file = batch.terminal && batch.reportOutcome == "Written" ? batch.reportPath : null;
                var record = batch.reportSummary;
                if (string.IsNullOrEmpty(file) || record?.referenceVersion != 1 || record.recordType != "batchResult"
                    || record.executionCommit != batch.batchId || !string.Equals(record.path, file, HistoryPathComparison)) record = null;
                return new ToolbarReport("本次运行 · 整个批次", batch.outputDirectory, file, record);
            }
            if (snapshot.requestPending) return default;
            var suite = snapshot.suite;
            if (!string.IsNullOrEmpty(suite?.suiteRunId))
            {
                var record = SuiteExportReference(suite);
                if (string.IsNullOrEmpty(record?.path)) record = null;
                var summary = suite.terminal && suite.reportOutcome == "Written" ? record ?? suite.artifacts?.FirstOrDefault(a =>
                    a?.kind == "suiteSummary" && a.referenceVersion == 0) : null;
                return new ToolbarReport("本次运行 · 整个套件", suite.reportDirectory, summary?.path, record);
            }
            var run = snapshot.run;
            if (string.IsNullOrEmpty(run?.runId)) return default;
            var legacy = run.terminal && run.reportOutcome == "Written" ? run.artifacts?.FirstOrDefault(a => a?.kind == "summary"
                && (a.referenceVersion == 0 || a.runId == run.runId)) : null;
            return new ToolbarReport("本次运行", run.reportDirectory, legacy?.path, null);
        }

        internal enum ReportCommand { Open, Latest, CopyPath, Export, AllRuns }

        private sealed class ToolbarFileCheck
        {
            internal ToolbarReport report;
            internal bool pending, exists;
        }
        private ToolbarFileCheck _toolbarFile;
        internal Func<ToolbarReport, ReportCommand, Task<(string path, bool file)>> ResolveToolbarReport = (report, command) => {
            string project = FlowProjectRoot; // Capture the Unity project on the main thread before filesystem work.
            return Task.Run(() => FindReportLocation(project, report, command));
        };
        internal bool CanOpenToolbarReport(ToolbarReport report) => _toolbarFile?.exists == true && _toolbarFile.report.SameFile(report);

        // Sample one declared file at the existing refresh cadence, never during layout/repaint. Unknown starts disabled.
        internal async Task RefreshToolbarFileAsync(ToolbarReport report)
        {
            if (!report.HasDeclaredFile) { _toolbarFile = null; return; }
            if (_toolbarFile == null || !_toolbarFile.report.SameFile(report)) _toolbarFile = new ToolbarFileCheck { report = report };
            var check = _toolbarFile;
            if (check.pending) return;
            check.pending = true;
            bool previous = check.exists;
            try { check.exists = (await ResolveToolbarReport(report, ReportCommand.Open)).file; }
            catch (Exception error)
            {
                check.exists = false;
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.ReportNavigation", "检查本次报告：" + report.FilePath, error);
            }
            finally
            {
                check.pending = false;
                if (this != null && check == _toolbarFile && previous != check.exists) Repaint();
            }
        }

        private void AddReportMenuItems(GenericMenu menu, ToolbarReport report)
        {
            void Item(string text, bool available, ReportCommand command)
            {
                var label = new GUIContent(text);
                if (available) menu.AddItem(label, false, () => _ = ExecuteReportCommand(report, command));
                else menu.AddDisabledItem(label);
            }
            menu.AddDisabledItem(new GUIContent("报告"));
            bool available = CanOpenToolbarReport(report);
            Item("打开报告", available, ReportCommand.Open);
            Item("打开最近一份报告", true, ReportCommand.Latest);
            menu.AddDisabledItem(new GUIContent(report.Scope ?? "暂无本次运行报告"));
            Item("复制报告文件路径", available, ReportCommand.CopyPath);
            Item("导出可读报告（Markdown）…", available && report.Export != null, ReportCommand.Export);
            Item("打开所有运行目录", true, ReportCommand.AllRuns);
        }

        private static readonly string[] ReportFileExtensions = { ".json", ".jsonl", ".txt", ".md" };

        // Worker-only resolution. Recheck the frozen target on every click; only Latest may fall back.
        internal static (string path, bool file) FindReportLocation(string project, ToolbarReport report, ReportCommand command)
        {
            string Checked(string value)
            {
                if (string.IsNullOrWhiteSpace(value)) return null;
                string path = ContainedHistoryPath(project, value);
                UPilotOutputRetention.RequireSafePath(path);
                return path;
            }
            if (command == ReportCommand.AllRuns)
            {
                string all = Checked(UPilotOutputPaths.FlowReports);
                return (Directory.Exists(all) ? all : null, false);
            }
            string directory = null, file = null;
            try
            {
                directory = Checked(report.DirectoryPath); file = Checked(report.FilePath);
                if (file != null && directory != null && !UPilotOutputRetention.IsInside(file, directory))
                    throw new InvalidDataException("报告文件不在本次运行的目录内。");
                if (file != null && !ReportFileExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException("只能打开文本格式的 Flow 报告。");
            }
            catch (Exception error) when (command == ReportCommand.Latest)
            {
                // Discard an unsafe current target without disabling independent, project-scoped history navigation.
                directory = file = null;
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.ReportNavigation", "最近报告查找已排除无效的本次报告路径", error);
            }
            if (command == ReportCommand.Latest)
                return FlowRunnerRecentReports.Locate(project, Checked(UPilotOutputPaths.FlowReports), directory, file);
            return File.Exists(file) ? (file, true) : (null, false);
        }

        internal Action<string, bool> OpenToolbarLocation = (path, file) => {
            // Native Flow reports are JSONL, which often has no shell association. Use Unity's text editor for it.
            if (file && Path.GetExtension(path).Equals(".jsonl", StringComparison.OrdinalIgnoreCase)
                && UnityEditorInternal.InternalEditorUtility.OpenFileAtLineExternal(path, 1)) return;
            EditorUtility.OpenWithDefaultApp(path);
        };
        internal async Task ExecuteReportCommand(ToolbarReport report, ReportCommand command)
        {
            try
            {
                var location = await ResolveToolbarReport(report, command);
                if (this == null) return;
                if (location.path == null)
                {
                    if (command != ReportCommand.AllRuns && _toolbarFile?.report.SameFile(report) == true) { _toolbarFile = null; Repaint(); }
                    ShowNotification(new GUIContent(command == ReportCommand.AllRuns ? "尚未找到运行目录。" : "本次报告尚未生成或已移除。"));
                    return;
                }
                switch (command)
                {
                    case ReportCommand.CopyPath: EditorGUIUtility.systemCopyBuffer = location.path; break;
                    case ReportCommand.Export: if (report.Export != null) FlowReportExportWindow.Open(report.Export); break;
                    default:
                        OpenToolbarLocation(location.path, location.file);
                        if (command == ReportCommand.Latest && !location.file)
                            ShowNotification(new GUIContent("暂无已完成的报告，已打开报告目录。"));
                        break;
                }
            }
            catch (Exception error)
            {
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.ReportNavigation", "访问运行报告：" + command, error);
                if (this != null) ShowNotification(new GUIContent("无法访问运行报告，请查看 Console。"));
            }
        }
    }
}
