using System;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Current-run memory monitor. Sampling never advances execution.</summary>
    public sealed partial class FlowManagementWindow : EditorWindow
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileFlowRefresh = new("UPilot.UI.Flow.Refresh");
        private static readonly GUIContent PreviewDuration = new("—");
        private static readonly Vector2 MinimumWindowSize = new Vector2(640, 360);
        private System.Collections.Generic.IReadOnlyDictionary<string, string> _stepSubtitles;
        private GUIStyle _stepTitleStyle;

        internal string PreviewStepSubtitle(string stepId) => stepId != null && _stepSubtitles != null
            && _stepSubtitles.TryGetValue(stepId, out var subtitle) ? subtitle : "";

        internal static double RefreshIntervalSeconds => Math.Max(1d, UPilotTimingSettings.StepWindowRefreshMs / 1000d);
        internal Func<FlowExecutionService.CurrentSnapshot> ReadCurrent = FlowExecutionService.GetCurrentSnapshot;
        // Instance-local seams let isolated GUI tests use frozen snapshots without touching the executor.
        internal Action<string, string, Rect> ObserveGui;
        internal Func<bool> ConfirmImmediateStop = ConfirmImmediateStopDialog;
        internal Func<string, string, string, FlowExecutionService.StopReply> StopImmediately =
            FlowExecutionService.StopCurrentImmediately;
        private Vector2 _guiOrigin;
        [field: NonSerialized] internal FlowExecutionService.CurrentSnapshot Latest { get; private set; }
        internal Vector2 Scroll;
        [NonSerialized] private FlowExecutionService.CurrentSnapshot _gui;
        private string _observedKey = "", _notice = "", _guiNotice = "";
        [NonSerialized] private bool _guiInitialized;
        private double _lastRefreshAt;
        private long _guiNow;
        private bool _taskDetails;
        internal string SelectedKey { get; private set; } = "";
        private string _selectionRunKey = "";
        internal static string Recorded(string value) => string.IsNullOrEmpty(value) ? "未记录" : value;
        internal static FlowStepRun VisibleRun(FlowExecutionService.CurrentSnapshot snapshot) =>
            snapshot?.initialized == true && string.IsNullOrEmpty(snapshot.error) ? snapshot.run : null;
        internal void SelectStep(FlowStepRun run, string instanceId) => SelectedKey = Key(run) + ":" + instanceId;

        [MenuItem("UPilot/Flow Runner", false, 103)]
        public static void Open()
        {
            var window = UPilotWindowPlacement.Open<FlowManagementWindow>("Flow Runner", MinimumWindowSize, new Vector2(980, 600));
            try { UPilotDesktopFocus.Ensure(window, () => {
                if (window == null) throw new InvalidOperationException("FLOW_RUNNER_FOCUS_TARGET_LOST");
            }); }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); }
        }

        private void OnEnable()
        {
            LoadCatalogTypePrefixPreference(UPilotPreferences.FlowRunnerTypePrefixKey);
            _stepSubtitles = FlowStepDiscovery.ReadSubtitles();
            titleContent = new GUIContent("Flow Runner");
            minSize = MinimumWindowSize;
            EditorApplication.update -= SampleOnUpdate;
            EditorApplication.update += SampleOnUpdate;
            Refresh(EditorApplication.timeSinceStartup);
            _ = RestoreRunSessionAsync();
        }
        private void OnDisable()
        {
            _ = SaveRunSessionViewAsync();
            _ = FlushSourceCacheAsync();
            CancelSourceRestoreAndPreview();
            ClearPublicGroupPreviews();
            _sourceRestoreStarted = false;
            CancelSourceCatalogPresentation();
            CancelSourceValidationPresentation();
            EditorApplication.update -= SampleOnUpdate;
            InvalidateHistory();
            ClearLastRunView();
            _guiHistory = null;
            _guiHistoryRequest = null;
            _guiHistoryNotice = "";
            // Domain Reload 同样会禁用窗口；保留查看位置，重新启用后只重新读取执行快照。
            ClearRuntimeOriginCache();
            _displayedCase = null;
            _normalDisplayActions = _finallyDisplayActions = Array.Empty<FlowAction>();
            Latest = null;
            _gui = null;
            _observedKey = _notice = _guiNotice = "";
            _guiInitialized = false;
            SelectedKey = _selectionRunKey = "";
            Scroll = Vector2.zero;
            FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner");
            FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.Preview");
            FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.Cache");
            FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.Origins");
            FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.LastRun");
            ResetResultOverview();
            FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.Results");
            _toolbarFile = null;
            FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.ReportNavigation");
            // Never stop a task or detach the executor's framework resource release.
        }
        private IMGUIContainer _monitorView;
        public void CreateGUI()
        {
            rootVisualElement.Clear();
            _monitorView = new IMGUIContainer(DrawMonitor); _monitorView.style.flexGrow = 1; _monitorView.style.minHeight = 0;
            _hardResetButtonRect = default;
            _hardResetPointerPosition = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
            _monitorView.RegisterCallback<MouseEnterEvent>(evt => _hardResetPointerPosition = evt.localMousePosition, TrickleDown.TrickleDown);
            _monitorView.RegisterCallback<MouseMoveEvent>(evt => _hardResetPointerPosition = evt.localMousePosition, TrickleDown.TrickleDown);
            _monitorView.RegisterCallback<MouseLeaveEvent>(_ => _hardResetPointerPosition = new Vector2(float.NegativeInfinity, float.NegativeInfinity));
            _monitorView.RegisterCallback<TooltipEvent>(OnHardResetTooltip);
            rootVisualElement.Add(_monitorView);
            if (RestoreCatalogOnOpen && !_sourceRestoreStarted)
                _ = RestoreSourceCatalogAsync(UPilotFlowProjectSettings.instance.CaseRootDirectory);
        }
        internal static void OpenYaml()
        {
            Open();
            var window = GetWindow<FlowManagementWindow>();
            window.ShowFlowView(true);
        }
        private void ShowFlowView(bool cases)
        {
            if (!cases) InspectCurrentExecution();
            Repaint();
        }
        private void SampleOnUpdate()
        { RefreshIfDue(EditorApplication.timeSinceStartup); }
        internal void RefreshIfDue(double now)
        {
            // Sampling also discovers work started through MCP; report-file availability is checked off-thread.
            bool timingVisible = _batchPreparationStartedAtUtcMs > 0 || KnownSnapshot(Latest)
                && (BatchTimingActive(Latest.sourceBatch) || _runnerPane == RunnerPane.Run && (Latest.suite?.terminal == false || Latest.run?.terminal == false));
            if (now >= _lastRefreshAt + (timingVisible ? 1d : RefreshIntervalSeconds)) Refresh(now);
        }
        internal void Refresh(double now)
        {
            using var profile = ProfileFlowRefresh.Auto();
            _lastRefreshAt = now; // No catch-up burst after a blocked main thread.
            try { AcceptSnapshot(ReadCurrent()); }
            catch (Exception ex)
            {
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner", "读取运行状态", ex);
                AcceptSnapshot(new FlowExecutionService.CurrentSnapshot { error = ex.Message, hasResettableWork = Latest?.hasResettableWork == true });
            }
            Repaint();
        }
        private static string Key(FlowStepRun run) => run == null ? ""
            : run.serviceLifecycleId + ":" + run.operationId + ":" + run.runId;
        internal void AcceptSnapshot(FlowExecutionService.CurrentSnapshot snapshot)
        {
            PrepareRuntimeOrigins(snapshot);
            AcceptHistorySnapshot(snapshot);
            Latest = snapshot;
            ObserveManualSelectionFailure(snapshot?.sourceBatch);
            ObserveResumeCommand(snapshot);
            AcceptWorkspaceSnapshot(snapshot);
            _ = RefreshResultOverviewAsync(snapshot);
            _ = RefreshToolbarFileAsync(CurrentToolbarReport(snapshot, _clearedRunSessionKey));
            string selectionRun = Key(VisibleRun(snapshot));
            if (selectionRun != _selectionRunKey)
            {
                SelectedKey = "";
                _selectionRunKey = selectionRun;
            }
            if (snapshot?.initialized != true) return;
            var run = snapshot.run;
            string key = Key(run);
            if (snapshot.busy && !snapshot.requestPending && run != null)
            {
                if (key != _observedKey)
                {
                    Scroll = Vector2.zero;
                    _notice = "";
                    _observedKey = key;
                }
            }
            else if (run?.terminal == true && key == _observedKey && key != "")
            {
                _notice = "刚观察到的任务已结束：" + run.status;
                if (run.immediateStopRequestedAtUtcMs > 0) _notice += "（立即停止，未恢复业务环境）";
                if (!string.IsNullOrEmpty(run.resourceRecoveryError)) _notice += "\n资源释放未验证：" + run.resourceRecoveryError;
                _observedKey = "";
                Scroll = Vector2.zero;
            }
        }
        internal static bool CanHardReset(FlowExecutionService.CurrentSnapshot snapshot) => snapshot?.hasResettableWork == true;
        internal Func<FlowExecutionService.StopReply> ResetAllFlows = FlowExecutionService.HardResetAllFlows;
        internal void HardResetFlows()
        {
            try
            {
                var result = ResetAllFlows();
                _notice = !result.changed ? "当前没有需要停止的 Flow 任务。"
                    : result.status == "stopped" ? "已硬重置全部 Flow；业务 Finally/Cleanup 未执行。"
                    : "已撤销全部 Flow 执行；技术收尾未确认：" + string.Join("；", (result.technicalReleaseErrors ?? Array.Empty<FlowExecutionService.FlowResetResourceError>()).Select(item => item.stage + "：" + item.message)) + " " + result.executorError;
            }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); _notice = "Flow 重置未完成：" + error.Message; }
            Refresh(EditorApplication.timeSinceStartup);
        }
        internal static bool CanStop(FlowExecutionService.CurrentSnapshot snapshot) =>
            snapshot?.initialized == true && snapshot.busy && !snapshot.requestPending && snapshot.run != null && !snapshot.run.terminal;
        internal static string StepState(FlowStepRecord record)
        {
            if (record.cleanupState == "SkippedByImmediateStop")
                return record.startedAtUtcMs > 0 ? "已停止（清理未执行）" : "未执行";
            if (record.stage == "Pending") return "未开始";
            if (record.stage == "Executing") return "执行中／等待 Poll";
            if (record.stage == "Cleaning") return "业务清理中";
            if (record.stage == "ResourceCleaning") return "框架资源收尾中";
            if (record.stage != "Completed") return record.stage;
            return record.outcome switch
            {
                FlowStepStatus.Succeeded => "已成功",
                FlowStepStatus.SucceededWithWarnings => "已成功（有警告）",
                FlowStepStatus.Skipped => "已跳过",
                FlowStepStatus.Failed => "已失败",
                FlowStepStatus.Canceled => "已停止",
                FlowStepStatus.TimedOut => "已超时",
                _ => "结果未知",
            };
        }

        // Completed durations use recorded timestamps; active durations use the same GUI observation time.
        internal static void GetStepTiming(FlowStepRecord record, out GUIContent start, out GUIContent duration, long observedAtUtcMs, bool live = true)
        {
            long startMs = record?.startedAtUtcMs ?? 0;
            long endMs = record?.finishedAtUtcMs ?? 0;
            bool startKnown = TryTimestamp(startMs, out var startAt);
            // Never present a skipped/unstarted item's terminal marker as an execution end.
            bool endKnown = TryTimestamp(endMs, out var endAt) && startMs > 0;
            bool running = startKnown && endMs == 0
                && (record.stage == "Executing" || record.stage == "Cleaning" || record.stage == "ResourceCleaning")
                && TryTimestamp(observedAtUtcMs, out _) && observedAtUtcMs >= startMs;
            long durationEnd = running ? observedAtUtcMs : endMs;
            string elapsed = startKnown && (endKnown || running) && durationEnd >= startMs
                ? FormatStepDuration(durationEnd - startMs) : "未知";
            string tooltip = "开始：" + (startKnown ? FullTimestamp(startAt) : "未知")
                + "\n结束：" + (endKnown ? FullTimestamp(endAt) : "未知")
                + (running ? live ? "\n耗时（进行中）：" : "\n耗时（截至快照）：" : "\n耗时：") + elapsed
                + "\n时间为本地时间；结束为完成／被停止的记录时间。"
                + "\n耗时包含执行、等待 Poll、业务清理及该 Step 的资源收尾，不包含任务级报告收尾。"
                + "\n高级设置 → Flow → 采集性能明细开启后，可导出阶段、等待、回调和存储的 performance.csv。"
                + (live ? "\n执行／清理中按当前采样时间计算耗时，结束时间仍未确定；已结束项不以当前时间补算。"
                    : "\n保留快照仅计至最后一次观察时间；未记录的完成时间和最终结果保持未知，不表示步骤仍在运行。");
            start = new GUIContent(startKnown ? startAt.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) : "未知", tooltip);
            duration = new GUIContent(elapsed, tooltip);
        }

        private static string FormatStepDuration(long elapsedMs)
        {
            var span = TimeSpan.FromMilliseconds(elapsedMs);
            return span.TotalSeconds < 60
                ? span.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture) + " s"
                : span.TotalHours < 1
                    ? span.ToString(@"mm\:ss\.fff", CultureInfo.InvariantCulture)
                    : ((long)span.TotalHours).ToString("00", CultureInfo.InvariantCulture) + ":"
                        + span.ToString(@"mm\:ss\.fff", CultureInfo.InvariantCulture);
        }
        private static bool TryTimestamp(long milliseconds, out DateTimeOffset timestamp)
        {
            timestamp = default;
            if (milliseconds <= 0) return false;
            try { timestamp = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds); return true; }
            catch (ArgumentOutOfRangeException) { return false; }
        }
        private static string FullTimestamp(DateTimeOffset timestamp) =>
            timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);

        private void DrawMonitor()
        {
            if (Event.current.type == EventType.Repaint)
            {
                _guiOrigin = GUIUtility.GUIToScreenPoint(Vector2.zero);
                _hardResetButtonRect = default;
                ObserveGui?.Invoke(null, null, default);
            }
            if (!_guiInitialized || Event.current.type == EventType.Layout)
            {
                CaptureHistoryGui();
                CapturePublicGroupPreviewGui();
                _gui = Latest;
                _guiNotice = _notice;
                _guiNow = FlowJson.Now;
                CaptureCatalogGui();
                CaptureWorkspaceGui();
                _guiInitialized = true;
            }
            DrawWorkspace(_gui);
        }
        private void DrawError(string label, FlowStepError error) =>
            DrawValue(label, error == null ? "未记录" : error.code + "\n" + error.message + "\n" + error.diagnostic);
        private void DrawValue(string label, string value)
        {
            EditorGUILayout.LabelField(label, EditorStyles.boldLabel);
            string text = Recorded(value);
            EditorGUILayout.SelectableLabel(text, EditorStyles.textArea,
                GUILayout.MinHeight(EditorGUIUtility.singleLineHeight * 2));
            Observe(label, text);
        }
        private void DrawTaskDetails(FlowStepRun run)
        {
            EditorGUILayout.LabelField("状态／阶段", run.status + " / " + run.stage);
            EditorGUILayout.LabelField("终态／等待清理", run.terminal + " / " + run.cleanupPending);
            DrawError("首错", run.error);
            foreach (var error in run.secondaryErrors) DrawError("次错", error);
            DrawIdentity("清理结果", Recorded(run.cleanupOutcome));
            DrawIdentity("报告结果", Recorded(run.reportOutcome));
            DrawValue("未确认资源", ResourceText(run.unresolvedResources));
            DrawValue("资源错误", run.resourceRecoveryError);
            foreach (var artifact in run.artifacts ?? Array.Empty<FlowReportArtifact>()) DrawArtifactPath(artifact.path);
            foreach (var artifact in run.registeredArtifacts) DrawArtifactPath(artifact.path);
        }
        private void DrawArtifactPath(string path)
        {
            EditorGUILayout.BeginHorizontal();
            DrawIdentity("附件路径", path);
            if (GUILayout.Button("复制", GUILayout.Width(45))) EditorGUIUtility.systemCopyBuffer = path ?? "";
            Observe("复制:" + path, "复制");
            EditorGUILayout.EndHorizontal();
        }
        private static string TimestampText(long value) => TryTimestamp(value, out var at) ? FullTimestamp(at) : "未知";
        private void DrawStepDetails(FlowStepItem item, FlowStepRecord record)
        {
            DrawValue("原始参数", ArgumentsText(item.arguments));
            DrawError("步骤错误", record.error);
            DrawIdentity("Cleanup", Recorded(record.cleanupState));
            DrawValue("Cleanup 错误", record.cleanupRecoveryError);
            DrawIdentity("执行开始", TimestampText(record.startedAtUtcMs));
            DrawIdentity("清理开始", TimestampText(record.cleanupStartedAtUtcMs));
            DrawIdentity("完成时间", TimestampText(record.finishedAtUtcMs));
            DrawValue("运行计划时间值（秒）", "执行=" + item.timeoutSeconds.ToString(CultureInfo.InvariantCulture)
                + "；Cleanup=" + item.cleanupTimeoutSeconds.ToString(CultureInfo.InvariantCulture)
                + "；轮询=" + item.pollIntervalSeconds.ToString(CultureInfo.InvariantCulture) + "\n来源未记录");
            DrawStepEvidence(record.checkpointJson, record.inputsFrozen ? record.boundInputsJson : null,
                record.inputsFrozen ? record.boundInputSourcesJson : null);
        }
        internal static string ArgumentsText(string value) => value == null ? "未记录" : value.Length == 0 ? "\"\"（空字符串）" : value;
        internal static string ResourceText(string[] values) => values == null ? "未记录" : values.Length == 0 ? "0 项" : string.Join("\n", values);
        internal static string RunDuration(FlowStepRun run, long observedAt)
        {
            long end = run.terminal ? run.finishedAtUtcMs : observedAt;
            if (!TryTimestamp(run.startedAtUtcMs, out _) || !TryTimestamp(end, out _) || end < run.startedAtUtcMs) return "未知";
            var elapsed = TimeSpan.FromMilliseconds(end - run.startedAtUtcMs);
            return ((long)elapsed.TotalHours).ToString("00", CultureInfo.InvariantCulture) + ":" + elapsed.ToString(@"mm\:ss\.fff", CultureInfo.InvariantCulture);
        }
        private static void DrawStepIdentity(string value, GUIStyle style)
        {
            Rect rect = GUILayoutUtility.GetRect(0, EditorGUIUtility.singleLineHeight, GUILayout.ExpandWidth(true));
            string full = value ?? "";
            var content = new GUIContent(full, full);
            if (style.CalcSize(content).x > rect.width)
            {
                int low = 0, high = full.Length;
                while (low < high)
                {
                    int length = (low + high + 1) / 2;
                    content.text = full.Substring(0, length) + "…";
                    if (style.CalcSize(content).x <= rect.width) low = length;
                    else high = length - 1;
                }
                if (low > 0 && char.IsHighSurrogate(full[low - 1])) low--;
                content.text = full.Substring(0, low) + "…";
            }
            GUI.Label(rect, content, style);
        }
        private void DrawIdentity(string label, string value)
        {
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(100));
            EditorGUILayout.SelectableLabel(value ?? "", EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
            Observe(label, value ?? "");
            EditorGUILayout.EndHorizontal();
        }
        private void Observe(string label, string value)
        {
            if (ObserveGui == null || Event.current?.type != EventType.Repaint) return;
            ObserveAt(label, value, GUILayoutUtility.GetLastRect());
        }
        private void ObserveAt(string label, string value, Rect rect)
        {
            if (ObserveGui == null || Event.current.type != EventType.Repaint) return;
            rect.position = GUIUtility.GUIToScreenPoint(rect.position) - _guiOrigin;
            ObserveGui(label, value, rect);
        }
        private void DrawNotice(string value, MessageType type)
        {
            EditorGUILayout.HelpBox(value, type);
            Observe("状态提示", value);
        }
        private static bool ConfirmImmediateStopDialog() => EditorUtility.DisplayDialog("立即停止整个 Step 任务",
                "立即停止当前整个测试任务。停止后不再调用 Step 的 Cancel、Cleanup、Poll，也不再执行后续 Step 或 Finally。\n\n"
                + "已经发生的业务副作用不会回滚，PlayMode、场景和业务状态可能保留。框架将另行释放自己拥有的 Capture／Snapshot 资源。\n\n"
                + "不能强行中断已经进入的同步 Unity 代码或保证终止外部异步工作。",
                "立即停止", "返回");
        private void ConfirmStop(FlowStepRun run)
        {
            if (run == null) return;
            // Freeze strings before confirmation: even a mutable snapshot cannot redirect the action.
            string runId = run.runId, operationId = run.operationId, lifecycleId = run.serviceLifecycleId;
            if (!ConfirmImmediateStop()) return;
            try
            {
                // Use the confirmed identity, not whichever run appeared while the dialog was open.
                var result = StopImmediately(runId, operationId, lifecycleId);
                if (!result.changed) _notice = "任务已结束、正在结束或身份已变化；未停止其他任务。";
            }
            catch (Exception ex) { CodingRiver.UPilot.Logger.LogException(ex); _notice = "停止结果未确认，请刷新查看原任务：" + ex.Message; }
            Refresh(EditorApplication.timeSinceStartup);
        }
    }
}
