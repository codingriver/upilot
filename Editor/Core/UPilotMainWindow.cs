// -----------------------------------------------------------------------
// UPilot Editor - simple user-facing entry window.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMainWindow : EditorWindow
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileMainUpdate = new("UPilot.UI.Main.Update");
        private static readonly Unity.Profiling.ProfilerMarker ProfileMainOnGui = new("UPilot.UI.Main.OnGUI");
        private static readonly Unity.Profiling.ProfilerMarker ProfileMainSnapshot = new("UPilot.UI.Main.Snapshot.Refresh");

        private BridgeStatus _bridgeStatus;
        private McpServerStatus _mcpStatus;
        private string _stateMachineStatusText = "";
        private UStatusView _uStatusView;
        private UPilotCompileTaskView _compileTaskView;
        private AgentMcpConfigStatus[] _agentConfigs = Array.Empty<AgentMcpConfigStatus>();
        private AgentRuleConfigStatus[] _ruleConfigs = Array.Empty<AgentRuleConfigStatus>();
        private AgentSkillConfigStatus[] _skillConfigs = Array.Empty<AgentSkillConfigStatus>();
        private string _agentIntegrationProjectRoot;
        private volatile bool _agentConfigsDirty;
        private UPilotMainSnapshot _snapshot;
        private UPilotMainState _lastState;
        private double _stateChangedAt;
        private double _lastRepaint;

        private bool _agentAdviceNoticeShown;

        private string _notice = "";
        private MessageType _noticeType = MessageType.Info;
        private double _noticeUntil;
        private bool _updateStopInProgress;
        private bool _updateStopFailed;
        private bool _runtimeDetailsExpanded;
        private bool _repairInProgress;
        private bool _deploymentDetailsExpanded;
        private bool _statusRefreshInProgress;
        private string _expandedAgentClient = "";
        private Vector2 _mainScroll;

        private GUIStyle _cardStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _messageStyle;
        private GUIStyle _sectionTitleStyle;
        private GUIStyle _mcpEndpointAddressStyle;
        private GUIStyle _mcpEndpointButtonStyle;
        private bool _stylesInitialized;
        private int _stylesRevision;

        private const int CurrentStylesRevision = 5;
        internal const string McpPortLabel = "MCP 端口";
        private const string ProjectMcpRegistrationLabel = "项目 MCP 注册";
        internal const string UnityBridgePortLabel = "Unity Bridge 端口";
        internal const string McpEndpointTitle = "MCP 连接地址";
        internal const string McpEndpointHint = "AI 客户端连接 UPilot 时使用此 HTTP 地址";
        internal const string AiConnectionValidationMenuLabel = "验证 AI 连接状态";
        internal const string AiConnectionValidationPrompt =
            "请实际调用 UPilot 的 unity_mcp_status，打印所有输出。";
        internal const string AiConnectionValidationSuccessCriteria =
            "若返回 connected=true、serverReady=true，且 paths.unityProjectAbsolute 是当前工程，则说明连接正常。";
        internal const int McpEndpointAddressFontSize = 16;
        internal const int McpEndpointButtonFontSize = 13;
        internal const float McpEndpointControlHeight = 32f;
        internal const float McpEndpointButtonWidth = 104f;
        private static readonly Vector2 MinimumWindowSize = new Vector2(440, 400);

        [MenuItem("UPilot/打开 UPilot", false, 100)]
        public static void Open()
        {
            try
            {
                var window = UPilotWindowPlacement.Open<UPilotMainWindow>("UPilot", MinimumWindowSize);
                if (window._setupCompletionRunning) return;
                window.ClearSetupRuntimeContinuation();
                window._setupInspectionGeneration++;
                window._setupInitialized = false;
                window._mainView = UPilotMainView.Dashboard;
                window.Repaint();
            }
            catch (Exception ex)
            {
                ReportMainWindowException("打开 UPilot 主界面失败", ex);
            }
        }

        internal static void OpenAfterConfigurationInspection(UPilotSetupConfigurationKind kind)
        {
            var serviceReady = UPilotMcpServerManager.Instance.LifecycleSnapshot.IsReady;
            var view = InitialSetupView(kind, serviceReady);
            if (!view.HasValue) return;

            if (EditorWindow.HasOpenInstances<UPilotMainWindow>())
            {
                var existing = Resources.FindObjectsOfTypeAll<UPilotMainWindow>().FirstOrDefault();
                if (existing != null && existing._mainView == UPilotMainView.Dashboard &&
                    view == UPilotMainView.AutomaticFirstSetup)
                    existing.EnterSetupView(view.Value);
                return;
            }

            if (view == UPilotMainView.Dashboard)
            {
                Open();
                return;
            }

            var window = UPilotWindowPlacement.Open<UPilotMainWindow>("UPilot", MinimumWindowSize);
            window.EnterSetupView(view.Value);
        }

        public static void OpenSetup() => OpenSetupWindow(null);

        internal static void OpenPythonSetup(string interpreterPath)
        {
            try
            {
                var runtime = UPilotServerRuntimeService.Instance;
                if (runtime.DownloadState.IsRunning || runtime.PythonEnvironmentState.IsRunning)
                    return;
                var window = UPilotWindowPlacement.Open<UPilotMainWindow>("UPilot", MinimumWindowSize);
                if (window._setupCompletionRunning) return;
                window.InitializeSetupState();
                window._editingExistingConfiguration = true;
                window.RestoreSetupPythonEnvironment(interpreterPath);
                window.EnterSetupView();
                window._setupAdvanced = true;
                window.Focus();
            }
            catch (Exception ex)
            {
                ReportMainWindowException("打开 Python 开发环境设置失败", ex);
            }
        }

        internal static void OpenSetupForRecovery(string failure) => OpenSetupWindow(failure);

        private static void OpenSetupWindow(string failure)
        {
            try
            {
                var window = UPilotWindowPlacement.Open<UPilotMainWindow>("UPilot", MinimumWindowSize);
                if (failure == null)
                    window.EnterSetupView();
                else
                    window.EnterSetupRecovery(failure);
                window.Focus();
            }
            catch (Exception ex)
            {
                ReportMainWindowException("打开 UPilot 首次设置失败", ex);
            }
        }

        public static void OpenWithNotice(
            string message,
            MessageType type = MessageType.Warning,
            double durationSeconds = 12d)
        {
            try
            {
                var window = UPilotWindowPlacement.Open<UPilotMainWindow>("UPilot", MinimumWindowSize);
                if (window._setupCompletionRunning) return;
                window.ClearSetupRuntimeContinuation();
                window._mainView = UPilotMainView.Dashboard;
                window.ShowNoticeForDuration(message, type, durationSeconds);
                window.Focus();
            }
            catch (Exception ex)
            {
                ReportMainWindowException("打开 UPilot 主界面提示失败", ex);
            }
        }

        private void OnEnable()
        {
            EnableAgentConfigurationInspection();
            _agentIntegrationProjectRoot = UPilotProjectConfig.ProjectRoot;
            UPilotAgentSetup.AgentIntegrationsChanged -= OnAgentIntegrationsChanged;
            UPilotAgentSetup.AgentIntegrationsChanged += OnAgentIntegrationsChanged;
            try
            {
                minSize = MinimumWindowSize;
                if (UPilotServerRuntimeService.IsSourceUpdateChannel())
                    UPilotUpdateService.ResetSourceChannelState();
                _ = RefreshAgentConfigsAsync();
                RefreshSnapshot();
                if (_mainView == UPilotMainView.Dashboard)
                {
                    _pendingSetupStart = default;
                    if (!UPilotBootstrap.IsAdoptingExistingConfiguration)
                        RefreshConfigurationAssessment();
                }
                else
                {
                    EnterSetupView(_mainView);
                    ResumeSetupStart(UPilotMcpServerManager.Instance.LifecycleSnapshot);
                }
                ObserveUpdateServiceStop();
                if (UPilotPackageUpdateLifecycle.TryGetPendingPackageUpdateNotice(out var pendingUpdateNotice))
                    ShowNoticeForDuration(pendingUpdateNotice, MessageType.Warning, 12d);
            }
            catch (Exception ex)
            {
                ReportMainWindowException("UPilot 主界面初始化失败", ex);
                ShowExceptionNotice("UPilot 主界面初始化失败", ex);
            }
            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.update += OnEditorUpdate;
        }

        private void OnDisable()
        {
            UPilotQuickStart.ConfiguredStartRecovered -= RecoverSetupStart;
            if (_setupCompletionRunning) _setupWorkflow?.Cancel();
            _setupInspectionGeneration++;
            _setupInitialized = false;
            DisableAgentConfigurationInspection();
            UPilotAgentSetup.AgentIntegrationsChanged -= OnAgentIntegrationsChanged;
            EditorApplication.update -= OnEditorUpdate;
            try
            {
                ClearSetupRuntimeContinuation();
            }
            catch (Exception ex)
            {
                ReportMainWindowException("UPilot 主界面关闭处理失败", ex);
            }
        }

        private void OnEditorUpdate()
        {
            using var profile = ProfileMainUpdate.Auto();
            try
            {
                if (_agentConfigsDirty && !_setupCompletionRunning)
                {
                    _ = RefreshAgentConfigsAsync();
                }
                if (EditorApplication.timeSinceStartup - _lastRepaint < UPilotTimingSettings.MainWindowRefreshMs / 1000d)
                    return;

                _lastRepaint = EditorApplication.timeSinceStartup;
                Repaint();
            }
            catch (Exception ex)
            {
                EditorApplication.update -= OnEditorUpdate;
                ReportMainWindowException("UPilot 主界面刷新回调失败", ex);
            }
        }

        private void OnAgentIntegrationsChanged(string projectRoot)
        {
            if (string.Equals(_agentIntegrationProjectRoot, projectRoot, StringComparison.OrdinalIgnoreCase))
                _agentConfigsDirty = true;
        }

        private void OnGUI()
        {
            using var profile = ProfileMainOnGui.Auto();
            try
            {
                DrawMainWindowGui();
            }
            catch (Exception ex) when (!IsExitGUIException(ex))
            {
                ReportMainWindowException("UPilot 主界面绘制失败", ex);
                DrawExceptionFallback("UPilot 主界面绘制失败", ex, new Rect(Vector2.zero, position.size));
            }
        }

        private void DrawMainWindowGui()
        {
            InitializeStyles();
            if (_mainView == UPilotMainView.AutomaticFirstSetup && !_setupCompletionRunning)
                _mainView = ResolveAutomaticFirstSetup(Event.current.type, UPilotMcpServerManager.Instance.LifecycleSnapshot.IsReady);
            if (_mainView != UPilotMainView.Dashboard)
            {
                DrawSetupView();
                return;
            }

            if (Event.current.type == EventType.Layout)
            {
                RefreshSnapshot();
                ObserveUpdateServiceStop();
            }

            var displaySnapshot = GetDisplaySnapshot();
            _mainScroll = EditorGUILayout.BeginScrollView(
                _mainScroll,
                false,
                false,
                GUIStyle.none,
                GUI.skin.verticalScrollbar,
                GUI.skin.scrollView);
            try
            {
                DrawNotice(displaySnapshot.State);
                DrawReleaseUpdateReminder(displaySnapshot);
                DrawEditorObservationNotice(displaySnapshot);
                DrawCompileEvidenceNotice();
                EditorGUILayout.Space(4);
                DrawMainCard(displaySnapshot);
                EditorGUILayout.Space(4);
            }
            finally
            {
                EditorGUILayout.EndScrollView();
            }
        }

        private void InitializeStyles()
        {
            if (_stylesInitialized &&
                _stylesRevision == CurrentStylesRevision &&
                _cardStyle != null &&
                _titleStyle != null &&
                _messageStyle != null &&
                _sectionTitleStyle != null &&
                _mcpEndpointAddressStyle != null &&
                _mcpEndpointButtonStyle != null)
            {
                return;
            }
            _stylesInitialized = true;
            _stylesRevision = CurrentStylesRevision;

            _cardStyle = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(10, 10, 10, 10),
                margin = new RectOffset(8, 8, 1, 1),
            };
            _titleStyle = new GUIStyle(EditorStyles.boldLabel)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = 15,
                wordWrap = false,
            };
            _messageStyle = new GUIStyle(EditorStyles.label)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = 11,
                wordWrap = true,
                normal =
                {
                    textColor = EditorGUIUtility.isProSkin
                        ? new Color(0.76f, 0.76f, 0.76f)
                        : new Color(0.25f, 0.25f, 0.25f),
                },
            };
            _sectionTitleStyle = new GUIStyle(EditorStyles.boldLabel)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = 11,
            };
            _mcpEndpointAddressStyle = new GUIStyle(EditorStyles.textField)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = McpEndpointAddressFontSize,
                fontStyle = FontStyle.Bold,
                clipping = TextClipping.Clip,
                padding = new RectOffset(9, 9, 4, 4),
                fixedHeight = 0f,
                stretchHeight = true,
            };
            _mcpEndpointButtonStyle = new GUIStyle(GUI.skin.button)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = McpEndpointButtonFontSize,
                fontStyle = FontStyle.Bold,
                fixedHeight = 0f,
                stretchHeight = true,
            };
        }

        private void RefreshSnapshot()
        {
            using var profile = ProfileMainSnapshot.Auto();
            _bridgeStatus = UPilotBridge.Instance.GetStatus();
            _mcpStatus = UPilotMcpServerManager.Instance.GetStatus();
            _uStatusView = UStatusService.DetailedStatus;
            _stateMachineStatusText = $"FSM: {UPilotMcpServerManager.Instance.LifecycleSnapshot.State}\nUStatus：{_uStatusView.Summary}";
            _compileTaskView = new UPilotCompileTaskView(UPilotCompileService.Instance.ReadCommittedObservation());
            var next = UPilotQuickStart.Evaluate(_bridgeStatus, _mcpStatus, _agentConfigs);
            _stateMachineStatusText += "\n编译任务：" + _compileTaskView.Summary;
            if (next.State != _lastState)
            {
                _lastState = next.State;
                _stateChangedAt = EditorApplication.timeSinceStartup;
                if (next.State == UPilotMainState.NeedsRepair)
                    _runtimeDetailsExpanded = true;
            }
            _snapshot = next;
        }

        private async void RefreshRuntimeStatus()
        {
            if (_statusRefreshInProgress)
                return;

            _statusRefreshInProgress = true;
            Repaint();
            try
            {
                await UPilotMcpServerManager.Instance.GetFreshStatusAsync();
                if (this == null)
                    return;
                RefreshSnapshot();
                ShowNotice("运行状态已刷新");
            }
            catch (Exception ex)
            {
                ReportMainWindowException("刷新 UPilot 运行状态失败", ex);
                ShowExceptionNotice("刷新 UPilot 运行状态失败", ex);
            }
            finally
            {
                _statusRefreshInProgress = false;
                if (this != null)
                    Repaint();
            }
        }

        private UPilotMainSnapshot GetDisplaySnapshot() => _snapshot;

        private void ObserveUpdateServiceStop()
        {
            var update = UPilotUpdateService.Instance.GetOperationStatus();
            var stop = UPilotUpdateService.GetRecordedServiceStopOperation(update.OperationId);
            _updateStopInProgress = update.BlocksServiceStart && stop?.Active == true;
            _updateStopFailed = update.BlocksServiceStart && stop?.Active != true &&
                UPilotUpdateService.HasUnconfirmedOwnServiceStop(update.OperationId);
        }

        private string BuildUpdateSnapshotMessage(UPilotUpdateOperationStatus status)
        {
            if (_updateStopInProgress)
                return UPilotUpdateService.ForceStoppingServiceMessage;
            if (_updateStopFailed)
                return UPilotUpdateService.ForceStopFailedMessage;
            if (status.BlocksServiceStart)
                return UPilotUpdateService.ServicePausedForUpdateMessage;
            return string.IsNullOrWhiteSpace(status.Message)
                ? UPilotUpdateService.ServicePausedForUpdateMessage
                : status.Message;
        }

        private void DrawReleaseUpdateReminder(UPilotMainSnapshot snapshot)
        {
            if (snapshot.State == UPilotMainState.Updating)
                return;

            var status = UPilotUpdateService.Instance.GetLatestReleaseCheckStatus();
            if (!status.HasUpdate ||
                status.IsSuppressed ||
                string.IsNullOrWhiteSpace(status.LatestVersion))
            {
                return;
            }

            EditorGUILayout.Space(4);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUILayout.VerticalScope(GUILayout.MinWidth(160f)))
                    {
                        EditorGUILayout.LabelField("发现新版本 " + status.LatestVersion, EditorStyles.boldLabel);
                        if (!string.IsNullOrWhiteSpace(status.Message))
                            EditorGUILayout.LabelField(status.Message, _messageStyle);
                    }

                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("更新中心", GUILayout.Width(76f), GUILayout.Height(28f)))
                        UPilotUpdateWindow.Open(ShowNotice);

                    var skip = EditorGUILayout.ToggleLeft("本版本不再提醒", false, GUILayout.Width(126f));
                    if (skip)
                    {
                        UPilotUpdateService.Instance.SuppressLatestReleaseReminder(status.LatestVersion);
                        ShowNoticeForDuration("已跳过 " + status.LatestVersion + " 更新提醒", MessageType.Info, 3.5d);
                        Repaint();
                    }
                }
            }
        }

        internal static bool NeedsSetupPrompt(UPilotMainState serviceState, bool setupCompleted) =>
            !setupCompleted && (serviceState == UPilotMainState.Stopped || serviceState == UPilotMainState.SetupRequired);

        private void DrawMainCard(UPilotMainSnapshot snapshot)
        {
            using (new EditorGUILayout.VerticalScope(_cardStyle))
            {
                var needsSetup = NeedsSetupPrompt(snapshot.State, UPilotSetupState.IsCompleted);
                DrawStatusActionBar(snapshot, needsSetup);
                var updateProgressVisible = DrawUpdateProgressPanel();
                DrawPreparationTaskStatus(updateProgressVisible);
                DrawConfigurationNotice(snapshot.State, needsSetup);

                if (needsSetup)
                {
                    if (!UPilotBootstrap.IsAdoptingExistingConfiguration)
                    {
                        EditorGUILayout.Space(5);
                        DrawSetupControls();
                    }
                }
                else
                {
                    EditorGUILayout.Space(12);
                    DrawOperationsDashboard(snapshot);
                }

                DrawAdvancedEntry();
            }
        }

        private bool DrawUpdateProgressPanel()
        {
            var status = UPilotUpdateService.Instance.GetOperationStatus();
            if (!status.IsRunning)
                return false;

            var download = UPilotServerRuntimeService.Instance.DownloadState;
            var progress = download.IsRunning
                ? UPilotDownloadHelper.GetProgress(download)
                : UPilotUpdateService.EstimateOperationProgress(status.Phase);
            var label = download.IsRunning
                ? UPilotUpdateService.FormatDownloadProgressLabel(download)
                : string.IsNullOrWhiteSpace(status.Label) ? "正在更新" : status.Label;
            var detail = (_updateStopInProgress || _updateStopFailed)
                ? BuildUpdateSnapshotMessage(status)
                : download.IsRunning
                ? UPilotUpdateService.FormatDownloadProgressDetail(download)
                : status.Message;

            EditorGUILayout.Space(6);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                var rect = EditorGUILayout.GetControlRect(false, 18f);
                EditorGUI.ProgressBar(rect, progress, label);
                if (!string.IsNullOrWhiteSpace(detail))
                    EditorGUILayout.LabelField(detail, EditorStyles.miniLabel);
                if (!string.IsNullOrWhiteSpace(download.WarningMessage))
                    EditorGUILayout.HelpBox(download.WarningMessage, MessageType.Warning);

                var targetText = BuildUpdateTargetText(status);
                if (!string.IsNullOrWhiteSpace(targetText))
                    EditorGUILayout.LabelField(targetText, EditorStyles.miniLabel);

                var guardStatus = UPilotUpdateService.GetReloadGuardStatus();
                var guardMessage = UPilotUpdateService.GetReloadGuardNotice(guardStatus, compact: true);
                if (!string.IsNullOrWhiteSpace(guardMessage))
                    EditorGUILayout.HelpBox(
                        guardMessage,
                        guardStatus.HasFailure ? MessageType.Error : MessageType.Warning);

                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("查看更新详情", GUILayout.Width(108f), GUILayout.Height(24f)))
                        UPilotUpdateWindow.Open(ShowNotice);
                }
            }
            return true;
        }

        private static string BuildUpdateTargetText(UPilotUpdateOperationStatus status)
        {
            var hasUpm = !string.IsNullOrWhiteSpace(status.TargetUpmVersion);
            var hasServer = !string.IsNullOrWhiteSpace(status.TargetServerVersion);
            if (hasUpm && hasServer)
                return $"目标版本：UPilot {status.TargetUpmVersion} · MCP {status.TargetServerVersion}";
            if (hasUpm)
                return "目标版本：UPilot " + status.TargetUpmVersion;
            if (hasServer)
                return "目标版本：MCP " + status.TargetServerVersion;
            return "";
        }

        private void DrawSetupControls()
        {
            var existing = !UPilotSetupState.WasReset && UPilotSetupState.CurrentConfigurationAssessment?.Kind ==
                UPilotSetupConfigurationKind.ExistingConfiguration;
            DrawColoredButton(existing ? "查看已有配置" : "打开一键配置", SetupReadyColor, 48f, OpenSetupFromDashboard);
        }

        private void DrawCompileEvidenceNotice()
        {
            var message = _compileTaskView?.EvidenceNotice;
            if (!string.IsNullOrEmpty(message)) EditorGUILayout.HelpBox(message, MessageType.Warning);
        }

        private void DrawEditorObservationNotice(UPilotMainSnapshot snapshot)
        {
            if (!_mcpStatus.EditorObservationAvailable ||
                snapshot.State == UPilotMainState.Restarting ||
                snapshot.State == UPilotMainState.NeedsRepair ||
                snapshot.State == UPilotMainState.Stopping ||
                snapshot.State == UPilotMainState.Updating)
                return;

            var observationStatus = UPilotHealthAssessment.ObservationStatus(_bridgeStatus, _mcpStatus);
            if (observationStatus != "waiting_editor" && observationStatus != "unknown" && observationStatus != "waiting_lifecycle")
                return;

            var observed = FormatObservationTime(_mcpStatus.EditorObservationObservedAtUtcMs);
            if (observationStatus == "waiting_lifecycle")
            {
                var waitingMs = Math.Max(_mcpStatus.EditorObservationWaitingDurationMs,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _mcpStatus.EditorObservationLifecycleStartedAtUtcMs);
                EditorGUILayout.HelpBox(
                    UPilotHealthAssessment.LifecycleTitle(_mcpStatus.EditorObservationLifecyclePhase) +
                    $"，已等待 {FormatObservationDuration(waitingMs)}；正常生命周期等待不会触发自动修复或重启。\n" +
                    $"Health 诊断：{(_mcpStatus.HealthEndpointResponded ? "已响应" : "未响应（不影响就绪判定）")}；" +
                    $"Bridge 心跳年龄：{FormatObservationDuration(_mcpStatus.EditorObservationHeartbeatAgeMs)}；" +
                    $"UPilot 主线程观测年龄：{FormatObservationDuration(_mcpStatus.EditorObservationPumpAgeMs)}。",
                    MessageType.Info);
            }
            else if (observationStatus == "waiting_editor")
            {
                var waitingMs = _mcpStatus.EditorObservationWaitingDurationMs;
                if (_mcpStatus.EditorObservationWaitingSinceUtcMs > 0)
                    waitingMs = Math.Max(waitingMs,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _mcpStatus.EditorObservationWaitingSinceUtcMs);
                EditorGUILayout.HelpBox(
                    "UPilot 主线程观测暂未更新，正在每秒检查；不能据此认定 Unity 或游戏卡死，未执行自动重启。\n" +
                    $"已等待 {FormatObservationDuration(waitingMs)}；最近观察 {observed}。该间隔是 UPilot 回调观测间隔，不是游戏帧耗时。",
                    MessageType.Warning);
            }
            else
            {
                EditorGUILayout.HelpBox(
                    "Unity 响应状态暂无法确认，正在等待新的主线程与网络证据；未执行自动重启。\n" +
                    $"最近观察 {observed}。明确的认证、身份或连接错误仍按原状态处理。",
                    MessageType.Info);
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("打开 Server 日志", GUILayout.Width(116f)))
                    RevealServerLog();
            }
        }

        private static string FormatObservationDuration(long durationMs)
        {
            if (durationMs < 0) return "未知";
            var duration = TimeSpan.FromMilliseconds(durationMs);
            if (duration.TotalMinutes >= 1)
                return $"{(int)duration.TotalMinutes} 分 {duration.Seconds} 秒";
            return $"{duration.TotalSeconds:0.0} 秒";
        }

        private static string FormatObservationTime(long utcMs)
        {
            if (utcMs <= 0) return "未知";
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(utcMs).ToLocalTime().ToString("HH:mm:ss");
            }
            catch
            {
                return "未知";
            }
        }

        private void RevealServerLog()
        {
            var logPath = UPilotMcpServerManager.ServerLogPath;
            if (File.Exists(logPath))
                EditorUtility.RevealInFinder(logPath);
            else
                ShowNotice("Server 日志尚未生成", MessageType.Info);
        }

        private void DrawOperationsDashboard(UPilotMainSnapshot snapshot)
        {
            DrawWriteAccessBanner();
            EditorGUILayout.Space(8);
            DrawMcpEndpoint();
            EditorGUILayout.Space(8);
            using (new EditorGUI.DisabledScope(IsServiceTransitioning(snapshot.State)))
                DrawAgentConfigurationList();
            EditorGUILayout.Space(10);
            DrawRuntimeDetails(snapshot);
        }

        private void DrawStatusActionBar(UPilotMainSnapshot snapshot, bool needsSetup)
        {
            var preparationFailure = UPilotQuickStart.PreparationFailure;
            var diagnostics = BuildServiceDiagnosticDetails(snapshot, preparationFailure,
                _bridgeStatus.AuthenticationError, _mcpStatus.ErrorMessage);
            var hasFailure = snapshot.State == UPilotMainState.NeedsRepair ||
                !string.IsNullOrEmpty(preparationFailure) ||
                UPilotHealthAssessment.Classify(_bridgeStatus, _mcpStatus) == UPilotHealthDisposition.ConfirmedFailure;
            var message = BuildServiceStatusSummary(snapshot, hasFailure ? diagnostics : snapshot.Message, hasFailure);

            var messageHeight = Mathf.Max(18f, EditorStyles.wordWrappedLabel.CalcHeight(
                new GUIContent(message), Mathf.Max(180f, position.width - 52f)));
            var stateMachineHeight = Mathf.Max(18f, _messageStyle.CalcHeight(
                new GUIContent(_stateMachineStatusText), Mathf.Max(180f, position.width - 52f)));
            var rect = EditorGUILayout.GetControlRect(false, 40f + messageHeight + stateMachineHeight);
            DrawBandBackground(rect);

            const float horizontalPadding = 10f;
            const float buttonGap = 6f;
            var menuRect = new Rect(rect.xMax - horizontalPadding - 28f, rect.y + 6f, 28f, 24f);
            var actionWidth = 82f;
            if (snapshot.State == UPilotMainState.Updating)
                actionWidth = 116f;
            else if (snapshot.State == UPilotMainState.CheckingStatus)
                actionWidth = 102f;
            var actionRect = new Rect(menuRect.x - buttonGap - actionWidth, rect.y + 6f, actionWidth, 24f);
            var showAction = (snapshot.State != UPilotMainState.SetupRequired && snapshot.State != UPilotMainState.Ready) ||
                (hasFailure && !needsSetup);
            var titleRect = new Rect(rect.x + horizontalPadding, rect.y + 6f, 58f, 24f);
            var dotRect = new Rect(titleRect.xMax, titleRect.y, 14f, titleRect.height);
            var stateRect = new Rect(dotRect.xMax, titleRect.y,
                Mathf.Max(0f, (showAction ? actionRect.x : menuRect.x) - dotRect.xMax - buttonGap), titleRect.height);

            EditorGUI.LabelField(titleRect, "UPilot", _titleStyle);
            DrawRuntimeStatusDot(dotRect, GetStateColor(snapshot.State));
            EditorGUI.LabelField(stateRect, snapshot.State == UPilotMainState.Ready
                ? "服务已连接" : snapshot.Title, EditorStyles.boldLabel);

            if (showAction)
                DrawServiceAction(actionRect, snapshot, hasFailure, needsSetup);
            if (GUI.Button(menuRect, "⋮"))
                ShowMoreMenu(snapshot);

            var messageRect = new Rect(
                rect.x + horizontalPadding,
                rect.y + 32f,
                rect.width - horizontalPadding * 2f,
                messageHeight);
            EditorGUI.LabelField(messageRect, message, EditorStyles.wordWrappedLabel);
            var stateMachineRect = new Rect(messageRect.x, messageRect.yMax + 2f, messageRect.width, stateMachineHeight);
            EditorGUI.LabelField(stateMachineRect, _stateMachineStatusText, _messageStyle);
            if (hasFailure)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("检查服务设置", GUILayout.Width(116f)))
                        UPilotStatusWindow.OpenRuntimeSettings();
                }
            }
            if (hasFailure || snapshot.State == UPilotMainState.Restarting)
            {
                _deploymentDetailsExpanded = EditorGUILayout.Foldout(_deploymentDetailsExpanded, "状态诊断详情", true);
                if (_deploymentDetailsExpanded)
                {
                    EditorGUILayout.LabelField(diagnostics, EditorStyles.wordWrappedLabel);
                    var record = UPilotServerRestartDiagnostics.Current;
                    EditorGUILayout.LabelField(UPilotRestartDiagnosticView.Summary(record), EditorStyles.wordWrappedLabel);
                    UPilotRestartDiagnosticView.DrawGateTable(record);
                    EditorGUILayout.LabelField(UPilotRestartDiagnosticView.Identity(record), EditorStyles.wordWrappedLabel);
                }
            }
        }

        private void DrawServiceAction(Rect rect, UPilotMainSnapshot snapshot, bool hasFailure, bool needsSetup)
        {
            if (snapshot.State == UPilotMainState.Stopped && UPilotBootstrap.IsAdoptingExistingConfiguration)
            {
                using (new EditorGUI.DisabledScope(true))
                    GUI.Button(rect, "检查中…");
                return;
            }
            if (needsSetup)
            {
                if (GUI.Button(rect, "配置")) EnterSetupView();
                return;
            }
            if (_repairInProgress || UPilotQuickStart.IsRepairing)
            {
                using (new EditorGUI.DisabledScope(true))
                    GUI.Button(rect, "修复中…");
                return;
            }

            if (UPilotQuickStart.IsManualRestartInProgress)
            {
                using (new EditorGUI.DisabledScope(true))
                    GUI.Button(rect, "硬重启中…");
                return;
            }

            if (snapshot.State == UPilotMainState.Stopped && !hasFailure)
            {
                if (GUI.Button(rect, "启动"))
                    StartUPilot();
                return;
            }

            if (snapshot.State == UPilotMainState.CheckingStatus ||
                snapshot.State == UPilotMainState.Starting ||
                snapshot.State == UPilotMainState.Restarting ||
                snapshot.State == UPilotMainState.Stopping ||
                snapshot.State == UPilotMainState.Updating)
            {
                var label = snapshot.State switch
                {
                    UPilotMainState.CheckingStatus => "获取状态中…",
                    UPilotMainState.Restarting => "重启中…",
                    UPilotMainState.Stopping => "停止中…",
                    UPilotMainState.Updating => "等待更新完成",
                    _ => "启动中…",
                };
                using (new EditorGUI.DisabledScope(true))
                    GUI.Button(rect, label);
                return;
            }

            if (snapshot.State == UPilotMainState.Ready)
            {
                if (GUI.Button(rect, new GUIContent("硬重启", "重启 Server 和 Bridge，可能中断当前工程的在途任务。")))
                    RequestRestart();
            }
            else if (GUI.Button(rect, new GUIContent("一键修复", "端口冲突时自动更换并更新全部四种 Agent。外部手填地址需要自行更新。")))
                RepairUPilot();
        }

        private async void RequestRestart()
        {
            try
            {
                var restart = UPilotQuickStart.RestartAsync();
                if (!restart.IsCompleted) ShowNotice("UPilot 正在硬重启…");
                var message = await restart;
                if (this == null) return;
                ShowNotice(message);
            }
            catch (OperationCanceledException)
            {
                if (this != null) ShowNotice("硬重启已取消，请查看原服务操作。", MessageType.Info);
            }
            catch (Exception ex)
            {
                ReportMainWindowException("UPilot 硬重启失败", ex);
                if (this != null) ShowExceptionNotice("UPilot 硬重启失败", ex);
            }
        }

        private static bool IsServiceTransitioning(UPilotMainState state)
        {
            return state == UPilotMainState.CheckingStatus ||
                   state == UPilotMainState.Starting ||
                   state == UPilotMainState.Restarting ||
                   state == UPilotMainState.Stopping ||
                   state == UPilotMainState.Updating;
        }

        private void DrawMcpEndpoint()
        {
            var mcpUrl = UPilotAgentSetup.McpUrl;
            var sectionRect = EditorGUILayout.GetControlRect(false, 86f);
            var headerRect = new Rect(sectionRect.x, sectionRect.y, sectionRect.width, 30f);
            const float horizontalPadding = 10f;
            const float gap = 8f;
            DrawBandBackground(headerRect);
            DrawBandAccent(headerRect);

            var titleRect = new Rect(
                headerRect.x + 10f,
                headerRect.y + 3f,
                headerRect.width - 20f,
                24f);
            var hintRect = new Rect(
                sectionRect.x + horizontalPadding,
                sectionRect.y + 32f,
                sectionRect.width - horizontalPadding * 2f,
                18f);
            var buttonRect = new Rect(
                sectionRect.xMax - horizontalPadding - McpEndpointButtonWidth,
                sectionRect.y + 52f,
                McpEndpointButtonWidth,
                McpEndpointControlHeight);
            var fieldRect = new Rect(
                sectionRect.x + horizontalPadding,
                sectionRect.y + 52f,
                Mathf.Max(80f, buttonRect.x - sectionRect.x - horizontalPadding - gap),
                McpEndpointControlHeight);

            EditorGUI.LabelField(titleRect, McpEndpointTitle, _sectionTitleStyle);
            EditorGUI.LabelField(hintRect, McpEndpointHint, _messageStyle);
            EditorGUI.SelectableLabel(fieldRect, mcpUrl, _mcpEndpointAddressStyle);
            var copyClicked = GUI.Button(buttonRect, "复制地址", _mcpEndpointButtonStyle);
            if (copyClicked)
            {
                EditorGUIUtility.systemCopyBuffer = mcpUrl;
                ShowNotice("已复制 MCP 地址");
            }
        }

        private void DrawWriteAccessBanner()
        {
            var safety = UPilotProjectConfig.Current.safety;
            if (!ShouldShowWriteAccessBanner(safety))
                return;

            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    var icon = EditorGUIUtility.IconContent("console.warnicon.sml");
                    GUILayout.Label(icon, GUILayout.Width(24f), GUILayout.Height(24f));
                    using (new EditorGUILayout.VerticalScope())
                    {
                        EditorGUILayout.LabelField("需要授权", EditorStyles.boldLabel);
                        EditorGUILayout.LabelField(
                            "Agent 当前只能查看项目。允许授权后，才能修改脚本、资源和项目设置。",
                            _messageStyle);
                    }

                    GUILayout.Space(8f);
                    var change = UPilotWriteAccessUi.DrawActionButton(false, 88f, 28f);
                    if (change != UPilotWriteAccessChange.None)
                    {
                        // The verified project save logs the permission change.
                        RefreshSnapshot();
                        Repaint();
                    }
                }
            }
        }

        internal static bool ShouldShowWriteAccessBanner(UPilotSafetyConfig safety)
        {
            return safety?.writeAccessApproved != true;
        }

        private void DrawRuntimeDetails(UPilotMainSnapshot snapshot)
        {
            var headerRect = EditorGUILayout.GetControlRect(false, 28f);
            DrawBandBackground(headerRect);
            DrawBandAccent(headerRect);
            var foldoutRect = new Rect(headerRect.x + 8f, headerRect.y + 3f, headerRect.width - 16f, 22f);
            _runtimeDetailsExpanded = EditorGUI.Foldout(
                foldoutRect,
                _runtimeDetailsExpanded,
                "运行详情",
                true,
                EditorStyles.foldoutHeader);
            if (!_runtimeDetailsExpanded)
                return;

            var serverVersion = string.IsNullOrEmpty(_mcpStatus.ServerVersion) ? "未启动/旧版" : _mcpStatus.ServerVersion;
            var upmVersion = UPilotServerRuntimeService.UpmVersion;
            var runtime = UPilotServerRuntimeService.Instance;
            var bridge = UPilotBridge.Instance;
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                DrawRuntimeDetailRow("运行状态", snapshot.Title);
                DrawRuntimeDetailRow(McpPortLabel, bridge.HttpPort.ToString());
                DrawRuntimeDetailRow(UnityBridgePortLabel, bridge.WsPort.ToString());
                DrawRuntimeDetailRow("Unity Bridge 状态", GetBridgeStatusLabel(_bridgeStatus));
                var portsKnown = UPilotMcpServerManager.Instance.HasCurrentPortObservation(_mcpStatus);
                DrawRuntimeDetailRow("MCP HTTP 监听", GetListeningStateLabel(portsKnown, _mcpStatus.HttpPortListening));
                DrawRuntimeDetailRow("MCP WS 监听", GetListeningStateLabel(portsKnown, _mcpStatus.WsPortListening));
                DrawRuntimeDetailRow("进程归属", GetProcessOwnershipLabel(_mcpStatus.ProcessOwnership));
                DrawRuntimeDetailRow("进程 PID", _mcpStatus.ProcessId?.ToString() ?? "未识别");
                var launch = UPilotMcpServerManager.Instance.LaunchIdentity;
                if (launch != null)
                {
                    DrawRuntimeDetailRow("启动 PID（记录）", launch.launcherPid > 0 ? launch.launcherPid.ToString() : "未提供");
                }
                DrawRuntimeDetailRow("健康检查", GetHealthStatusLabel(_mcpStatus));
                if (_mcpStatus.EditorObservationAvailable)
                {
                    DrawRuntimeDetailRow("主线程观察", GetEditorObservationStatusLabel(_mcpStatus.EditorObservationStatus));
                    DrawRuntimeDetailRow("最近观察", FormatObservationTime(_mcpStatus.EditorObservationObservedAtUtcMs));
                    if (_mcpStatus.EditorObservationPumpAgeMs > 0)
                        DrawRuntimeDetailRow("主线程更新间隔", FormatObservationDuration(_mcpStatus.EditorObservationPumpAgeMs));
                    if (_mcpStatus.EditorObservationHeartbeatAgeMs > 0)
                        DrawRuntimeDetailRow("网络心跳年龄", FormatObservationDuration(_mcpStatus.EditorObservationHeartbeatAgeMs));
                    DrawRuntimeDetailRow("主线程队列深度", _mcpStatus.EditorObservationQueueDepth.ToString());
                    if (!string.IsNullOrWhiteSpace(_mcpStatus.EditorObservationLastCommandId))
                        DrawRuntimeDetailRow("最近出队命令", _mcpStatus.EditorObservationLastCommandId);
                }
                if (_mcpStatus.RecentEditorStall != null)
                {
                    var recent = _mcpStatus.RecentEditorStall;
                    var outcome = recent.outcome == "recovered" ? "已恢复" : "观察中断";
                    DrawRuntimeDetailRow("最近主线程停顿", outcome + "，持续 " + FormatObservationDuration(recent.duration_ms));
                    DrawRuntimeDetailRow("观察到的更新间隔", FormatObservationDuration(recent.observed_update_gap_ms));
                    DrawRuntimeDetailRow("停顿检查次数", recent.observation_count.ToString());
                }
                if (!string.IsNullOrWhiteSpace(_mcpStatus.ProcessOwnershipEvidence))
                    DrawRuntimeDetailRow("身份依据", _mcpStatus.ProcessOwnershipEvidence);
                if (_mcpStatus.DiagnosisPending)
                    DrawRuntimeDetailRow("确认进度", $"第 {_mcpStatus.ConsecutiveIdentityMisses} 次探测");
                EditorGUILayout.Space(3f);
                if (string.Equals(upmVersion, serverVersion, StringComparison.OrdinalIgnoreCase))
                {
                    DrawRuntimeDetailRow("版本", upmVersion);
                }
                else
                {
                    DrawRuntimeDetailRow("UPM 版本", upmVersion);
                    DrawRuntimeDetailRow("服务版本", serverVersion);
                }

                DrawRuntimeDetailRow("运行方式", GetRuntimeModeLabel(snapshot.State));
                DrawPythonRuntimeDetails(bridge);
                DrawRuntimeDetailRow("发布通道", UPilotServerRuntimeService.ResolveUpdateChannel());
                DrawManagedServerRuntimeDetails(runtime);

                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.FlexibleSpace();
                    using (new EditorGUI.DisabledScope(_statusRefreshInProgress))
                    {
                        var label = _statusRefreshInProgress ? "刷新中…" : "刷新状态";
                        if (GUILayout.Button(label, GUILayout.Width(76f), GUILayout.Height(22f)))
                            RefreshRuntimeStatus();
                    }
                }
            }
        }

        private static void DrawManagedServerRuntimeDetails(UPilotServerRuntimeService runtime)
        {
            runtime.GetConfiguredStandaloneRuntime(out var exePath, out var configuredVersion);
            var download = runtime.DownloadState;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                var cacheRoot = runtime.RuntimeCacheRoot;
                DrawRuntimeDetailRow("自动下载目录", string.IsNullOrWhiteSpace(cacheRoot) ? "当前系统用户目录不可用" : cacheRoot);
                if (!string.IsNullOrWhiteSpace(download.ErrorMessage))
                    DrawRuntimeDetailRow("最近安装失败", download.ErrorMessage);
                return;
            }

            DrawRuntimeDetailRow("已配置 EXE 版本", string.IsNullOrWhiteSpace(configuredVersion) ? "未知" : configuredVersion);
            var directory = Path.GetDirectoryName(exePath);
            DrawRuntimeDetailRow("EXE 下载目录", string.IsNullOrWhiteSpace(directory) ? exePath : directory);
            if (!string.IsNullOrWhiteSpace(download.Sha256))
                DrawRuntimeDetailRow("SHA256 状态", download.IsComplete ? "已验证" : "等待验证");
            if (!string.IsNullOrWhiteSpace(download.ErrorMessage))
                DrawRuntimeDetailRow("最近安装失败", download.ErrorMessage);
        }

        internal static string GetPythonRuntimeTooltip(UPilotRuntimeToolObservation python, bool ready)
        {
            if (python == null)
                return ready ? "当前 MCP Server 未提供 Python 信息。" : "暂无 Python 运行记录。";

            var status = ready ? "当前 MCP Server 正在使用此 Python。" : "上次运行使用的 Python。";
            var path = string.IsNullOrEmpty(python.baseInterpreterPath) ? "未提供" : python.baseInterpreterPath;
            var tooltip = status + "\n解释器路径：" + path;
            if (!string.IsNullOrEmpty(python.virtualEnvironment))
                tooltip += "\n虚拟环境：" + python.virtualEnvironment;
            return tooltip;
        }

        private static void DrawPythonRuntimeDetails(UPilotBridge bridge)
        {
            var python = bridge.ReadCurrentPythonRuntime(out var ready);
            if (!ready) python = UPilotRuntimeToolHistory.LastPython;
            DrawRuntimeToolDetailRow("Python", python?.version, ready && python != null, GetPythonRuntimeTooltip(python, ready));

            var uv = UPilotRuntimeToolHistory.LastUv;
            var activeUv = PythonEnvironmentService.ActiveUvExecutable;
            var uvInUse = !string.IsNullOrEmpty(activeUv);
            var uvVersion = uvInUse && !UPilotIdentityPaths.SamePath(uv?.path, activeUv) ? null : uv?.version;
            DrawRuntimeToolDetailRow("uv", uvVersion, uvInUse, GetUvRuntimeTooltip(uv, activeUv));
        }

        internal static string GetUvRuntimeTooltip(UPilotRuntimeToolObservation uv, string activeUv)
        {
            var uvInUse = !string.IsNullOrEmpty(activeUv);
            var uvTooltip = uvInUse ? "UPilot 正在使用 uv。\n当前可执行文件：" + activeUv : "UPilot 当前未使用 uv。";
            if (!uvInUse)
            {
                if (uv == null)
                    uvTooltip += "\n暂无检测记录。";
                else
                {
                    uvTooltip += string.IsNullOrEmpty(uv.path) ? "\n上次检测未发现 uv。"
                        : "\n可执行文件：" + uv.path + "\n" + GetPythonEnvironmentSourceLabel(uv.source);
                    uvTooltip += "\n检测时间：" +
                        DateTimeOffset.FromUnixTimeMilliseconds(uv.observedAtUtcMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                }
            }
            uvTooltip += "\n\n通过 uv 安装的 Python";
            if (uv?.uvPythonInstallations?.Length > 0)
            {
                foreach (var installation in uv.uvPythonInstallations)
                {
                    if (installation == null) continue;
                    var implementation = installation.implementation switch
                    {
                        "cpython" => "CPython",
                        "pypy" => "PyPy",
                        _ => installation.implementation
                    };
                    var architecture = installation.architecture switch
                    {
                        "x86_64" or "X64" => "x64",
                        "aarch64" or "Arm64" => "arm64",
                        _ => installation.architecture
                    };
                    var variant = string.IsNullOrEmpty(installation.variant) || installation.variant == "default"
                        ? "" : " · " + installation.variant;
                    var source = installation.upilotManaged ? "UPilot 受管目录" : "uv 用户目录";
                    uvTooltip += $"\n{implementation} {installation.version} · {architecture}{variant} · {source}\n{installation.path}";
                }
                if (!uv.uvPythonListComplete) uvTooltip += "\n部分安装尚未确认。";
            }
            else uvTooltip += uv?.uvPythonListComplete == true ? "：未发现" : "：尚无已确认的记录";
            return uvTooltip;
        }

        private static void DrawRuntimeToolDetailRow(string label, string version, bool inUse, string tooltip)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(label, EditorStyles.miniLabel, GUILayout.Width(120f));
                var dotRect = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight, GUILayout.Width(14f));
                var color = GetStateColor(inUse ? UPilotMainState.Ready : UPilotMainState.Stopped);
                DrawRuntimeStatusDot(dotRect, color, tooltip);
                EditorGUILayout.LabelField(string.IsNullOrEmpty(version) ? "—" : version, EditorStyles.label);
            }
        }

        private static void DrawRuntimeDetailRow(string label, string value)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(label, EditorStyles.miniLabel, GUILayout.Width(120f));
                EditorGUILayout.LabelField(value, EditorStyles.label);
            }
        }

        internal static string GetEditorObservationStatusLabel(string status)
        {
            return status switch
            {
                "responsive" => "响应正常",
                "waiting_editor" => "等待 Unity 主线程推进",
                "waiting_lifecycle" => "等待 Unity 生命周期完成",
                "unknown" => "暂无法确认",
                _ => "旧版或无观察信息",
            };
        }

        internal static string GetBridgeStatusLabel(BridgeStatus status)
        {
            if (status.IsAuthenticated)
                return "已连接";
            if (status.IsStarted)
                return "连接中";
            return "未启动";
        }

        internal static string GetProcessOwnershipLabel(McpProcessOwnership ownership)
        {
            if (ownership == McpProcessOwnership.CurrentUPilot)
                return "当前 UPilot";
            if (ownership == McpProcessOwnership.Foreign)
                return "其他程序";
            return "确认中";
        }

        internal static string GetListeningStateLabel(bool known, bool listening)
        {
            if (!known) return "未确认";
            return listening ? "正常" : "未检测到";
        }

        private static string GetHealthStatusLabel(McpServerStatus status)
        {
            if (status.HealthIdentifiesUPilot)
                return "UPilot 响应正常";
            if (status.HealthResponded)
                return "已响应，但身份不匹配";
            return "无响应";
        }

        private static string GetRuntimeModeLabel(UPilotMainState state)
        {
            if (state == UPilotMainState.Updating)
                return "正在更新";
            if (state == UPilotMainState.CheckingStatus)
                return "获取状态中";
            return UPilotServerRuntimeService.Instance.RuntimeModeLabel;
        }

        private void DrawAgentConfigurationList()
        {
            var toolbarRect = EditorGUILayout.GetControlRect(false, 30f);
            const float updateWidth = 96f;
            const float menuWidth = 24f;
            DrawBandBackground(toolbarRect);
            DrawBandAccent(toolbarRect);
            var menuRect = new Rect(toolbarRect.xMax - 6f - menuWidth, toolbarRect.y + 3f, menuWidth, 24f);
            var updateRect = new Rect(menuRect.x - updateWidth, toolbarRect.y + 3f, updateWidth, 24f);
            var titleRect = new Rect(toolbarRect.x + 10f, toolbarRect.y + 3f, Mathf.Max(70f, updateRect.x - toolbarRect.x - 16f), 24f);

            EditorGUI.LabelField(titleRect, "Agent", _sectionTitleStyle);

            using (new EditorGUI.DisabledScope(!AgentConfigurationResultsAvailable))
            {
                if (GUI.Button(updateRect, "更新全部"))
                    UpdateAllAgentIntegrations();
            }
            using (new EditorGUI.DisabledScope(AgentConfigurationPending))
            {
                if (GUI.Button(menuRect, "▾"))
                    ShowAgentBulkUpdateMenu();
            }

            DrawAgentIntegrationAdvice();

            var displayedAgents = AgentConfigurationResultsAvailable ? _agentConfigs :
                new[] { "Codex", "Claude Code", "Cursor", "OpenCode" }
                    .Select(client => new AgentMcpConfigStatus(client, "", false, false, false));
            foreach (var mcpStatus in displayedAgents)
            {
                DrawAgentConfigurationRow(
                    mcpStatus,
                    FindRuleStatus(mcpStatus.ClientName),
                    FindSkillStatus(mcpStatus.ClientName));
            }
        }

        private void ShowAgentBulkUpdateMenu()
        {
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("检查配置"), false, CheckAgentIntegrations);
            menu.ShowAsContext();
        }

        private async void CheckAgentIntegrations()
        {
            if (!await RefreshAgentConfigsAsync()) return;
            var affectedAgentCount = CountAgentsNeedingUpdate();
            if (affectedAgentCount == 0)
            {
                ShowNotice("全部 Agent 配置已完成");
                return;
            }

            var confirmationCount = CountAgentsWithCustomizedContent();
            ShowNotice(
                confirmationCount == affectedAgentCount
                    ? $"检查完成，有 {affectedAgentCount} 个 Agent 检测到本地修改，更新时将自动备份并同步"
                    : $"检查完成，有 {affectedAgentCount} 个 Agent 需要更新",
                MessageType.Warning);
        }

        private void DrawAgentIntegrationAdvice()
        {
            if (AgentConfigurationPending)
            {
                EditorGUILayout.LabelField("检查中 · MCP 配置、规则与 Skills…", _messageStyle);
                return;
            }
            if (!string.IsNullOrEmpty(_agentConfigurationFailure))
            {
                EditorGUILayout.HelpBox("配置失败：" + _agentConfigurationFailure + "\n可通过右侧菜单重新检查配置。", MessageType.Error);
                return;
            }
            var messageType = BuildAgentIntegrationAdvice(out var message);
            if (messageType == MessageType.Info)
            {
                EditorGUILayout.LabelField(message, _messageStyle);
                return;
            }

            var complete = _agentConfigs.Count(status => IsAgentIntegrationReady(status,
                FindRuleStatus(status.ClientName), FindSkillStatus(status.ClientName)));
            var failures = _agentConfigs.Where(status => HasAgentIntegrationError(status,
                FindRuleStatus(status.ClientName), FindSkillStatus(status.ClientName))).Select(status => status.ClientName).ToArray();
            var summary = $"Agent 配置完成 {complete}/{_agentConfigs.Length}";
            if (failures.Length > 0) summary += "，配置失败：" + string.Join("、", failures);
            EditorGUILayout.HelpBox(summary + "\n" + message, messageType);
        }

        private MessageType BuildAgentIntegrationAdvice(out string message)
        {
            AgentMcpConfigStatus? firstMcpIssue = null;
            AgentRuleConfigStatus? firstRuleIssue = null;
            AgentSkillConfigStatus? firstSkillIssue = null;
            var hasErrors = false;

            foreach (var status in _agentConfigs)
            {
                if (!NeedsMcpUpdate(status))
                    continue;

                firstMcpIssue ??= status;
                if (!string.IsNullOrEmpty(status.ErrorMessage))
                    hasErrors = true;
            }

            foreach (var status in _ruleConfigs)
            {
                if (!NeedsRuleUpdate(status))
                    continue;

                firstRuleIssue ??= status;
                if (status.State == AgentRuleConfigState.Error)
                    hasErrors = true;
            }

            foreach (var status in _skillConfigs)
            {
                if (!NeedsSkillUpdate(status))
                    continue;

                firstSkillIssue ??= status;
                if (status.State == AgentSkillConfigState.Error)
                    hasErrors = true;
            }

            var affectedAgentCount = CountAgentsNeedingUpdate();
            if (affectedAgentCount == 0)
            {
                message = "全部 Agent 配置已完成";
                return MessageType.Info;
            }

            if (hasErrors)
            {
                message = "请展开失败项查看原因，修复文件后点击「重新配置」。";
                return MessageType.Error;
            }

            if (affectedAgentCount == 1 && firstRuleIssue.HasValue)
            {
                var status = firstRuleIssue.Value;
                if (status.State == AgentRuleConfigState.Customized)
                {
                    message = $"{status.ClientName} 检测到本地修改\n" +
                              $"检测到 {status.ClientName} 的 UPilot Agent 规则有本地修改。" +
                              "更新时会自动备份并恢复当前模板的 managed block。";
                    return MessageType.Warning;
                }

                if (status.State == AgentRuleConfigState.Missing)
                {
                    message = $"{status.ClientName} 尚未同步 UPilot Agent 规则\n" +
                              "完成安装后即可使用最新的 Agent 配置。";
                    return MessageType.Warning;
                }

                message = $"{status.ClientName} 有新内容可用\n更新后可使用最新的 UPilot Agent 规则。";
                return MessageType.Warning;
            }

            if (affectedAgentCount == 1 && firstSkillIssue.HasValue)
            {
                var status = firstSkillIssue.Value;
                if (status.State == AgentSkillConfigState.Customized)
                {
                    message = $"{status.ClientName} Skill 检测到本地修改\n" +
                              "更新时会自动备份并按当前 UPilot 模板权威重建。";
                    return MessageType.Warning;
                }

                if (status.State == AgentSkillConfigState.Conflict)
                {
                    message = $"{status.ClientName} Skill 发现同名冲突\n" +
                              (string.IsNullOrEmpty(status.SkillConflictSummary)
                                  ? "请同步或移除内容不同的重复 Skill。"
                                  : status.SkillConflictSummary);
                    return MessageType.Error;
                }

                if (status.State == AgentSkillConfigState.Missing)
                {
                    message = $"{status.ClientName} 尚未安装 UPilot Skill\n安装后即可使用 Skill 提供的工作流与工具说明。";
                    return MessageType.Warning;
                }

                message = $"{status.ClientName} Skill 有新版本\n更新后可使用最新的 UPilot 工作流与工具说明。";
                return MessageType.Warning;
            }

            if (affectedAgentCount == 1 && firstMcpIssue.HasValue)
            {
                var status = firstMcpIssue.Value;
                message = !status.HasUPilotEntry
                    ? $"{status.ClientName} 尚未配置 UPilot MCP\n点击「更新全部」即可补齐。"
                    : !string.IsNullOrEmpty(status.ConfigurationIssue)
                    ? $"{status.ClientName} MCP 配置需要更新\n{status.ConfigurationIssue}。"
                    : $"{status.ClientName} 连接地址需要更新\n当前连接可能无法使用，处理后会同步到最新地址。";
                return MessageType.Warning;
            }

            message = $"有 {affectedAgentCount} 个 Agent 需要更新\n点击「更新全部」同步四种 Agent 的配置、规则和 Skills。";
            return MessageType.Warning;
        }

        private bool HasAgentIntegrationIssues()
        {
            return CountAgentsNeedingUpdate() > 0;
        }

        private int CountAgentsNeedingUpdate()
        {
            return CountAgentsNeedingUpdate(_agentConfigs, _ruleConfigs, _skillConfigs);
        }

        internal static int CountAgentsNeedingUpdate(
            AgentMcpConfigStatus[] mcpStatuses,
            AgentRuleConfigStatus[] ruleStatuses,
            AgentSkillConfigStatus[] skillStatuses)
        {
            var affectedAgentCount = 0;
            var rules = ruleStatuses ?? Array.Empty<AgentRuleConfigStatus>();
            var skills = skillStatuses ?? Array.Empty<AgentSkillConfigStatus>();
            foreach (var mcpStatus in mcpStatuses ?? Array.Empty<AgentMcpConfigStatus>())
            {
                var hasRuleStatus = false;
                var hasRuleIssue = false;
                foreach (var ruleStatus in rules)
                {
                    if (!string.Equals(ruleStatus.ClientName, mcpStatus.ClientName, StringComparison.Ordinal))
                        continue;
                    hasRuleStatus = true;
                    hasRuleIssue = NeedsRuleUpdate(ruleStatus);
                    break;
                }

                var hasSkillStatus = false;
                var hasSkillIssue = false;
                foreach (var skillStatus in skills)
                {
                    if (!string.Equals(skillStatus.ClientName, mcpStatus.ClientName, StringComparison.Ordinal))
                        continue;
                    hasSkillStatus = true;
                    hasSkillIssue = NeedsSkillUpdate(skillStatus);
                    break;
                }

                if (NeedsMcpUpdate(mcpStatus) ||
                    !hasRuleStatus || hasRuleIssue ||
                    !hasSkillStatus || hasSkillIssue)
                    affectedAgentCount++;
            }

            return affectedAgentCount;
        }

        private int CountAgentsWithCustomizedContent()
        {
            var affectedClients = new HashSet<string>(StringComparer.Ordinal);
            foreach (var status in _ruleConfigs)
            {
                if (status.HasLocalCustomization)
                    affectedClients.Add(status.ClientName);
            }

            foreach (var status in _skillConfigs)
            {
                if (status.HasLocalCustomization)
                    affectedClients.Add(status.ClientName);
            }

            return affectedClients.Count;
        }

        internal static bool NeedsMcpUpdate(AgentMcpConfigStatus status) => !status.IsConfigured;

        private static bool NeedsRuleUpdate(AgentRuleConfigStatus status)
        {
            return status.State != AgentRuleConfigState.Current;
        }

        private static bool NeedsSkillUpdate(AgentSkillConfigStatus status)
        {
            return !status.IsSatisfied;
        }

        private static string GetSkillIssueKey(AgentSkillConfigStatus status)
        {
            return string.IsNullOrEmpty(status.ConfigPath)
                ? status.ClientName
                : status.ConfigPath;
        }

        private static string GetRuleIssueKey(AgentRuleConfigStatus status)
        {
            var issuePaths = status.IssuePaths ?? Array.Empty<string>();
            if (issuePaths.Length > 0)
                return string.Join("|", issuePaths);
            return status.ClientName + "|" + status.ConfigPath;
        }

        private void DrawAgentConfigurationRow(
            AgentMcpConfigStatus mcpStatus,
            AgentRuleConfigStatus ruleStatus,
            AgentSkillConfigStatus skillStatus)
        {
            var expanded = string.Equals(_expandedAgentClient, mcpStatus.ClientName, StringComparison.Ordinal);
            var row = EditorGUILayout.GetControlRect(false, 30f);
            var foldoutRect = new Rect(row.x + 2f, row.y + 3f, Mathf.Max(100f, row.width - 110f), 24f);
            var nextExpanded = EditorGUI.Foldout(
                foldoutRect,
                expanded,
                mcpStatus.ClientName,
                true,
                EditorStyles.foldout);
            if (nextExpanded != expanded)
                _expandedAgentClient = nextExpanded ? mcpStatus.ClientName : "";

            var statusText = GetAgentConfigurationDisplayText(mcpStatus, ruleStatus, skillStatus);
            var statusReady = AgentConfigurationResultsAvailable && IsAgentIntegrationReady(mcpStatus, ruleStatus, skillStatus);
            var statusRect = new Rect(row.xMax - 96f, row.y, 96f, row.height);
            DrawStatusCell(
                statusRect,
                statusText,
                statusReady,
                AgentConfigurationResultsAvailable ? HasAgentIntegrationError(mcpStatus, ruleStatus, skillStatus) : !AgentConfigurationPending,
                AgentConfigurationPending);
            DrawTableSeparator();

            if (!nextExpanded)
                return;

            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                if (!AgentConfigurationResultsAvailable)
                {
                    foreach (var label in GetAgentDetailLabels())
                        DrawAgentDetailRow(label, AgentConfigurationStatusText,
                            AgentConfigurationPending ? AgentDetailState.Unavailable : AgentDetailState.Error,
                            "", null, AgentConfigurationPending ? "所有检查结束后统一更新" : _agentConfigurationFailure);
                    return;
                }
                DrawAgentDetailRow(
                    "Agent 规则",
                    GetRuleStateText(ruleStatus),
                    GetRuleDetailState(ruleStatus),
                    ruleStatus.State == AgentRuleConfigState.Missing ? "同步规则" : "更新规则",
                    () => UpdateAgentRuleConfig(ruleStatus),
                    BuildRuleTooltip(ruleStatus));
                DrawAgentDetailRow(
                    ProjectMcpRegistrationLabel,
                    GetCompactMcpState(mcpStatus),
                    GetMcpDetailState(mcpStatus),
                    "重新配置",
                    () => UpdateAgentMcpConfig(mcpStatus),
                    BuildMcpTooltip(mcpStatus, _mcpStatus));
                DrawAgentDetailRow(
                    "Skill 技能",
                    GetSkillStateText(skillStatus),
                    GetSkillDetailState(skillStatus),
                    skillStatus.IsApplicable
                        ? skillStatus.State == AgentSkillConfigState.Missing ? "安装 Skill" : "更新 Skill"
                        : "",
                    skillStatus.IsApplicable ? () => UpdateAgentSkillConfig(skillStatus) : (Action)null,
                    BuildSkillTooltip(skillStatus));
            }
        }

        internal static string[] GetAgentDetailLabels()
        {
            return new[] { "Agent 规则", ProjectMcpRegistrationLabel, "Skill 技能" };
        }

        private enum AgentDetailState
        {
            Ready,
            NeedsAttention,
            Error,
            Unavailable,
        }

        private static void DrawAgentDetailRow(
            string label,
            string value,
            AgentDetailState state,
            string actionLabel,
            Action action,
            string tooltip)
        {
            var row = EditorGUILayout.GetControlRect(false, 26f);
            const float labelWidth = 96f;
            const float dotWidth = 16f;
            const float actionWidth = 88f;
            const float gap = 6f;
            var labelRect = new Rect(row.x, row.y + 2f, labelWidth, 22f);
            var dotRect = new Rect(labelRect.xMax, row.y + 2f, dotWidth, 22f);
            var actionRect = new Rect(row.xMax - actionWidth, row.y + 2f, actionWidth, 22f);
            var valueRect = new Rect(
                dotRect.xMax,
                row.y + 2f,
                Mathf.Max(40f, actionRect.x - dotRect.xMax - gap),
                22f);

            var content = new GUIContent(label, tooltip);
            EditorGUI.LabelField(labelRect, content, EditorStyles.label);
            var previous = GUI.color;
            switch (state)
            {
                case AgentDetailState.Ready:
                    GUI.color = new Color(0.25f, 0.82f, 0.38f);
                    break;
                case AgentDetailState.Error:
                    GUI.color = new Color(0.95f, 0.30f, 0.25f);
                    break;
                case AgentDetailState.Unavailable:
                    GUI.color = EditorGUIUtility.isProSkin
                        ? new Color(0.55f, 0.55f, 0.55f)
                        : new Color(0.42f, 0.42f, 0.42f);
                    break;
                default:
                    GUI.color = new Color(1f, 0.65f, 0.15f);
                    break;
            }

            EditorGUI.LabelField(dotRect, new GUIContent("●", tooltip));
            GUI.color = previous;
            EditorGUI.LabelField(valueRect, new GUIContent(value, tooltip), EditorStyles.label);
            if (action == null || string.IsNullOrEmpty(actionLabel))
            {
                var centered = new GUIStyle(EditorStyles.label) { alignment = TextAnchor.MiddleCenter };
                EditorGUI.LabelField(actionRect, new GUIContent("—", tooltip), centered);
                return;
            }

            if (GUI.Button(actionRect, new GUIContent(actionLabel, tooltip)))
                action.Invoke();
        }

        internal static string GetAgentOverallStateText(
            AgentMcpConfigStatus mcpStatus,
            AgentRuleConfigStatus ruleStatus,
            AgentSkillConfigStatus skillStatus)
        {
            if (HasAgentIntegrationError(mcpStatus, ruleStatus, skillStatus)) return "配置失败";
            return IsAgentIntegrationReady(mcpStatus, ruleStatus, skillStatus) ? "已配置" : "待更新";
        }

        private static bool IsAgentIntegrationReady(
            AgentMcpConfigStatus mcpStatus,
            AgentRuleConfigStatus ruleStatus,
            AgentSkillConfigStatus skillStatus)
        {
            return mcpStatus.IsConfigured && ruleStatus.IsCurrent && skillStatus.IsSatisfied;
        }

        private static bool HasAgentIntegrationError(
            AgentMcpConfigStatus mcpStatus,
            AgentRuleConfigStatus ruleStatus,
            AgentSkillConfigStatus skillStatus)
        {
            return !string.IsNullOrEmpty(mcpStatus.ErrorMessage) ||
                   ruleStatus.State == AgentRuleConfigState.Error ||
                   skillStatus.State == AgentSkillConfigState.Error ||
                   skillStatus.State == AgentSkillConfigState.Conflict;
        }

        private static void DrawStatusCell(
            Rect rect,
            string value,
            bool ready,
            bool error = false,
            bool inactive = false)
        {
            var dotRect = new Rect(rect.x, rect.y, 14f, rect.height);
            var labelRect = new Rect(dotRect.xMax, rect.y, Mathf.Max(0f, rect.width - dotRect.width), rect.height);
            var previous = GUI.color;
            GUI.color = inactive
                ? EditorGUIUtility.isProSkin
                    ? new Color(0.55f, 0.55f, 0.55f)
                    : new Color(0.42f, 0.42f, 0.42f)
                : error
                ? new Color(0.95f, 0.30f, 0.25f)
                : ready
                    ? new Color(0.25f, 0.82f, 0.38f)
                    : new Color(1f, 0.65f, 0.15f);
            EditorGUI.LabelField(dotRect, "●");
            GUI.color = previous;
            EditorGUI.LabelField(labelRect, value);
        }

        private static void DrawTableSeparator()
        {
            var rect = EditorGUILayout.GetControlRect(false, 1f);
            var color = EditorGUIUtility.isProSkin
                ? new Color(1f, 1f, 1f, 0.08f)
                : new Color(0f, 0f, 0f, 0.12f);
            EditorGUI.DrawRect(rect, color);
        }

        private static void DrawBandBackground(Rect rect)
        {
            EditorGUI.DrawRect(
                rect,
                EditorGUIUtility.isProSkin
                    ? new Color(1f, 1f, 1f, 0.035f)
                    : new Color(0f, 0f, 0f, 0.045f));
        }

        private static void DrawBandAccent(Rect rect)
        {
            EditorGUI.DrawRect(
                new Rect(rect.x, rect.y, 3f, rect.height),
                EditorGUIUtility.isProSkin
                    ? new Color(0.28f, 0.58f, 0.92f, 0.85f)
                    : new Color(0.16f, 0.42f, 0.76f, 0.9f));
        }

        private AgentRuleConfigStatus FindRuleStatus(string clientName)
        {
            foreach (var status in _ruleConfigs)
            {
                if (status.ClientName == clientName)
                    return status;
            }

            return new AgentRuleConfigStatus(clientName, "", AgentRuleConfigState.Missing);
        }

        private AgentSkillConfigStatus FindSkillStatus(string clientName)
        {
            foreach (var status in _skillConfigs)
            {
                if (status.ClientName == clientName)
                    return status;
            }

            return new AgentSkillConfigStatus(
                clientName,
                "",
                AgentSkillConfigState.Error,
                "Skill 状态尚未加载");
        }

        private static string GetCompactMcpState(AgentMcpConfigStatus status) => status.StateText;

        private static string GetRuleStateText(AgentRuleConfigStatus status)
        {
            if (status.State == AgentRuleConfigState.Customized) return "本地修改";
            if (status.State == AgentRuleConfigState.UpdateAvailable) return "有新版本";
            return status.StateText;
        }

        private static string GetSkillStateText(AgentSkillConfigStatus status)
        {
            return status.StateText;
        }

        private static AgentDetailState GetMcpDetailState(AgentMcpConfigStatus status)
        {
            if (!string.IsNullOrEmpty(status.ErrorMessage)) return AgentDetailState.Error;
            return status.IsConfigured ? AgentDetailState.Ready : AgentDetailState.NeedsAttention;
        }

        private static AgentDetailState GetRuleDetailState(AgentRuleConfigStatus status)
        {
            if (status.State == AgentRuleConfigState.Error) return AgentDetailState.Error;
            return status.IsCurrent ? AgentDetailState.Ready : AgentDetailState.NeedsAttention;
        }

        private static AgentDetailState GetSkillDetailState(AgentSkillConfigStatus status)
        {
            if (status.State == AgentSkillConfigState.NotProvided) return AgentDetailState.Unavailable;
            if (status.State == AgentSkillConfigState.Error || status.State == AgentSkillConfigState.Conflict)
                return AgentDetailState.Error;
            return status.IsCurrent ? AgentDetailState.Ready : AgentDetailState.NeedsAttention;
        }

        internal static string BuildMcpTooltip(AgentMcpConfigStatus status)
        {
            return BuildMcpTooltip(status, default);
        }

        internal static string BuildMcpTooltip(
            AgentMcpConfigStatus status,
            McpServerStatus serverStatus)
        {
            var text = new System.Text.StringBuilder();
            text.Append("状态：").Append(GetCompactMcpState(status));
            AppendTooltipLine(text, "配置文件", status.ConfigPath);
            AppendTooltipLine(text, "当前 URL", status.ConfiguredUrl);
            AppendTooltipLine(text, "目标 URL", UPilotAgentSetup.McpUrl);
            AppendTooltipLine(text, "配置问题", status.ConfigurationIssue);
            if (serverStatus.ToolCountsKnown)
            {
                if (serverStatus.DetailedToolCountsKnown)
                {
                    AppendTooltipLine(text, "已注册 MCP 工具", serverStatus.RegisteredToolCount + " 个");
                    AppendTooltipLine(text, "当前可用", serverStatus.AvailableToolCount + " 个");
                    AppendTooltipLine(text, "当前可调用", serverStatus.CallableToolCount + " 个");
                }
                else
                {
                    AppendTooltipLine(text, "当前可用 MCP 工具", serverStatus.AvailableToolCount + " 个");
                    AppendTooltipLine(text, "工具计数说明", "当前 MCP Server 版本未区分注册数量和可调用数量");
                }

                if (serverStatus.ToolRegistryVersion > 0)
                    AppendTooltipLine(text, "工具注册表版本", serverStatus.ToolRegistryVersion.ToString());
                AppendTooltipLine(
                    text,
                    "主要工具分类",
                    FormatMcpCategorySummary(serverStatus.ToolCategorySummary, 8));
                AppendTooltipLine(
                    text,
                    "数量说明",
                    "可调用数量会受 Unity 连接、功能开关和写入授权影响");
            }
            else
            {
                AppendTooltipLine(text, "MCP 工具数量", "服务尚未提供；更新或重启 MCP Server 后刷新状态");
            }
            AppendTooltipLine(text, "错误", status.ErrorMessage);
            return text.ToString();
        }

        internal static string BuildRuleTooltip(AgentRuleConfigStatus status)
        {
            var text = new System.Text.StringBuilder();
            text.Append("状态：").Append(GetRuleStateText(status));
            var paths = status.ConfigPaths ?? Array.Empty<string>();
            for (var i = 0; i < paths.Length; i++)
                AppendTooltipLine(text, paths.Length == 1 ? "规则文件" : $"规则文件 {i + 1}", paths[i]);
            AppendTooltipLine(text, "模板源文件", status.SourcePath);
            AppendVersionTooltipLines(text, status.InstalledVersion, status.TargetVersion);
            AppendTooltipLine(text, "当前内容 SHA256", status.ContentHash);
            AppendTooltipLine(text, "目标内容 SHA256", status.ExpectedHash);
            AppendTooltipLine(text, "错误", status.ErrorMessage);
            return text.ToString();
        }

        internal static string BuildSkillTooltip(AgentSkillConfigStatus status)
        {
            var text = new System.Text.StringBuilder();
            text.Append("状态：").Append(GetSkillStateText(status));
            var roots = status.SkillRootPaths ?? Array.Empty<string>();
            if (roots.Length == 0)
            {
                AppendTooltipLine(text, "项目级 Skill 根目录", status.SkillRootPath);
            }
            else
            {
                for (var i = 0; i < roots.Length; i++)
                {
                    AppendTooltipLine(
                        text,
                        roots.Length == 1 ? "项目级 Skill 根目录" : $"Skill 发现目录 {i + 1}",
                        roots[i]);
                }
            }
            AppendTooltipLine(text, "项目级 Skill 数量", status.InstalledSkillCount + " 个");
            AppendTooltipLine(text, "已安装 Skill", FormatLimitedList(status.InstalledSkillNames, 8));
            AppendTooltipLine(text, "UPilot Skill 数量", status.UpilotSkillCount + " 个");
            var duplicatePaths = status.DuplicateSkillPaths ?? Array.Empty<string>();
            AppendTooltipLine(text, "同名 UPilot Skill 副本", duplicatePaths.Length + " 个");
            for (var i = 0; i < duplicatePaths.Length; i++)
                AppendTooltipLine(text, $"同名副本 {i + 1}", duplicatePaths[i]);
            AppendTooltipLine(text, "Skill 冲突", status.SkillConflictSummary);
            AppendTooltipLine(text, "安装目录", status.ConfigPath);
            AppendTooltipLine(text, "Skill 源目录", status.SourcePath);
            if (status.IsApplicable)
            {
                AppendTooltipLine(
                    text,
                    "Skill 当前版本",
                    status.InstalledVersion > 0 ? status.InstalledVersion.ToString() : "未检测到");
                AppendTooltipLine(
                    text,
                    "Skill 目标版本",
                    status.TargetVersion > 0 ? status.TargetVersion.ToString() : "未提供");
            }
            AppendTooltipLine(text, "能力覆盖", FormatLimitedList(status.CapabilityLabels, 10));
            AppendTooltipLine(text, "Skill 引用的 MCP 工具", status.AssociatedToolCount + " 个");
            AppendTooltipLine(text, "主要关联工具", FormatLimitedList(status.PrimaryToolNames, 10));
            AppendTooltipLine(text, "记录 SHA256", status.RecordedHash);
            AppendTooltipLine(text, "当前 SHA256", status.ContentHash);
            AppendTooltipLine(text, "说明", status.ApplicabilityExplanation);
            AppendTooltipLine(text, "错误", status.ErrorMessage);
            return text.ToString();
        }

        private static string FormatMcpCategorySummary(string summary, int maxItems)
        {
            if (string.IsNullOrWhiteSpace(summary))
                return "";
            var values = summary.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            var count = Math.Min(values.Length, Math.Max(1, maxItems));
            var result = new string[count];
            for (var i = 0; i < count; i++)
            {
                var pair = values[i].Split(new[] { ':' }, 2);
                var name = pair.Length > 0 ? GetMcpCategoryLabel(pair[0]) : values[i];
                result[i] = pair.Length == 2 ? name + " " + pair[1] : name;
            }

            var text = string.Join("、", result);
            if (values.Length > count)
                text += $"，另 {values.Length - count} 类";
            return text;
        }

        private static string GetMcpCategoryLabel(string category)
        {
            switch ((category ?? "").Trim().ToLowerInvariant())
            {
                case "asset": return "资源";
                case "editor": return "编辑器";
                case "flow": return "Flow";
                case "console": return "控制台";
                case "operation": return "长任务";
                case "scene": return "场景";
                case "test": return "测试";
                case "screenshot": return "截图";
                case "compile": return "编译";
                case "script": return "脚本";
                case "prefab": return "Prefab";
                case "gameobject": return "GameObject";
                case "component": return "组件";
                case "reflection": return "反射";
                case "package": return "包管理";
                case "material": return "材质";
                case "build": return "构建";
                default: return category;
            }
        }

        private static string FormatLimitedList(string[] values, int maxItems)
        {
            if (values == null || values.Length == 0)
                return "";
            var count = Math.Min(values.Length, Math.Max(1, maxItems));
            var displayed = new string[count];
            Array.Copy(values, displayed, count);
            var text = string.Join("、", displayed);
            if (values.Length > count)
                text += $"，另 {values.Length - count} 项";
            return text;
        }

        private static void AppendVersionTooltipLines(
            System.Text.StringBuilder text,
            int installedVersion,
            int targetVersion)
        {
            AppendTooltipLine(text, "当前版本", installedVersion > 0 ? installedVersion.ToString() : "未检测到");
            AppendTooltipLine(text, "目标版本", targetVersion > 0 ? targetVersion.ToString() : "未提供");
        }

        private static void AppendTooltipLine(System.Text.StringBuilder text, string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;
            text.Append('\n').Append(label).Append("：").Append(value);
        }

        private async void UpdateAgentMcpConfig(AgentMcpConfigStatus status)
        {
            try
            {
                var result = UPilotAgentSetup.WriteAgentMcpConfig(status.ClientName);
                Logger.Log("SETUP", $"[UPilot] {status.ClientName} MCP config:\n{result}");
                if (!await RefreshAgentConfigsAsync()) return;
                RefreshSnapshot();
                ShowNotice(status.ClientName + " 已配置，请重新加载客户端。");
            }
            catch (Exception ex)
            {
                ReportMainWindowException(status.ClientName + " MCP 配置更新失败", ex);
                ShowExceptionNotice(status.ClientName + " MCP 配置更新失败", ex);
            }
        }

        private async void UpdateAgentRuleConfig(AgentRuleConfigStatus status)
        {
            try
            {
                var result = UPilotAgentSetup.UpdateAgentRules(status.ClientName);
                Logger.Log("SETUP", $"[UPilot] {status.ClientName} rules:\n{result}");
                if (!await RefreshAgentConfigsAsync()) return;
                ShowNotice(BuildAgentIntegrationSuccessNotice(result, "Agent 规则已更新"));
            }
            catch (Exception ex)
            {
                ReportMainWindowException(status.ClientName + " 规则更新失败", ex);
                ShowExceptionNotice(status.ClientName + " 规则更新失败", ex);
            }
        }

        private async void UpdateAgentSkillConfig(AgentSkillConfigStatus status)
        {
            if (!status.IsApplicable)
                return;

            try
            {
                var result = UPilotAgentSetup.UpdateAgentSkill(status.ClientName, forceOverwrite: false);
                Logger.Log("SETUP", $"[UPilot] {status.ClientName} Skill:\n{result}");
                if (!await RefreshAgentConfigsAsync()) return;
                ShowNotice(BuildAgentIntegrationSuccessNotice(result, "Skill 已更新"));
            }
            catch (Exception ex)
            {
                ReportMainWindowException(status.ClientName + " Skill 更新失败", ex);
                ShowExceptionNotice(status.ClientName + " Skill 更新失败", ex);
            }
        }

        private async void UpdateAllAgentIntegrations()
        {
            try
            {
                var registrations = UPilotAgentSetup.SyncProjectClients();
                var result = UPilotAgentSetup.UpdateAllAgentRules(forceCodexSkillOverwrite: false);
                Logger.Log("SETUP", "[UPilot] Updated all Agent integrations:\n" + result);
                if (!await RefreshAgentConfigsAsync()) return;
                RefreshSnapshot();
                if (registrations.Any(status => !status.IsConfigured))
                {
                    ShowNotice(UPilotAgentSetup.RegistrationSummary(registrations), MessageType.Error);
                    return;
                }
                if (HasAgentIntegrationIssues())
                {
                    ShowNotice("部分 Agent 配置未通过复核，请展开查看。", MessageType.Warning);
                    return;
                }
                ShowNotice(BuildAgentIntegrationSuccessNotice(result, "全部 Agent 配置已完成，请重新加载客户端。"));
            }
            catch (Exception ex)
            {
                ReportMainWindowException("批量更新 Agent 配置失败", ex);
                ShowExceptionNotice("批量更新 Agent 配置失败", ex);
            }
        }

        private static string BuildAgentIntegrationSuccessNotice(string result, string fallback)
        {
            foreach (var line in (result ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                if (!line.StartsWith("Backed up ", StringComparison.Ordinal))
                    continue;
                var separator = line.LastIndexOf(" to ", StringComparison.Ordinal);
                if (separator >= 0 && separator + 4 < line.Length)
                    return "已备份并同步：" + line.Substring(separator + 4);
            }
            return fallback;
        }

        private static void DrawColoredButton(string label, Color color, float height, Action action)
        {
            var previous = GUI.backgroundColor;
            try
            {
                GUI.backgroundColor = color;
                if (GUILayout.Button(label, GUILayout.Height(height)))
                    action?.Invoke();
            }
            finally
            {
                GUI.backgroundColor = previous;
            }
        }

        private void OpenSetupFromDashboard()
        {
            try
            {
                EnterSetupView();
            }
            catch (Exception ex)
            {
                ReportMainWindowException("进入 UPilot 设置流程失败", ex);
                ShowExceptionNotice("进入 UPilot 设置流程失败", ex);
            }
        }

        private async void StartUPilot()
        {
            try
            {
                if (UPilotUpdateService.Instance.IsServiceStartBlocked)
                {
                    ShowNotice(UPilotUpdateService.ServiceStartBlockedMessage, MessageType.Warning);
                    return;
                }

                UPilotBootstrap.ClearAutomaticStartFailure();
                var message = await UPilotQuickStart.StartConfiguredServiceAsync();
                if (this == null) return;
                RefreshSnapshot();
                _stateChangedAt = EditorApplication.timeSinceStartup;
                ShowNotice(message);
            }
            catch (OperationCanceledException)
            {
                if (this != null) ShowNotice("启动已取消；请查看 Manager 原操作状态。", MessageType.Info);
            }
            catch (Exception ex)
            {
                ReportMainWindowException("启动 UPilot 失败", ex);
                ShowExceptionNotice("启动 UPilot 失败", ex);
            }
        }

        private async void RepairUPilot()
        {
            if (_repairInProgress)
                return;

            _repairInProgress = true;
            Repaint();
            try
            {
                if (await TryRepairPortConflictAsync()) return;
                var message = await UPilotQuickStart.AutoRepairAsync(_agentConfigs);
                if (this == null)
                    return;
                if (!await RefreshAgentConfigsAsync()) return;
                RefreshSnapshot();
                _stateChangedAt = EditorApplication.timeSinceStartup;
                if (!UPilotQuickStart.LastRepairSucceeded &&
                    string.Equals(message, UPilotQuickStart.PreparationFailure, StringComparison.Ordinal))
                    _notice = ""; // The failure is already shown once in the status card.
                else
                    ShowNotice(message, UPilotQuickStart.LastRepairSucceeded ? MessageType.Info : MessageType.Error);
            }
            catch (Exception ex)
            {
                ReportMainWindowException("自动修复 UPilot 失败", ex);
                ShowExceptionNotice("自动修复 UPilot 失败", ex);
            }
            finally
            {
                _repairInProgress = false;
                if (this != null)
                    Repaint();
            }
        }

        private void DrawAdvancedEntry()
        {
            EditorGUILayout.Space(12);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("高级设置", GUILayout.Width(104), GUILayout.Height(24)))
                    UPilotStatusWindow.Open();
                GUILayout.FlexibleSpace();
            }
        }

        private void ShowMoreMenu(UPilotMainSnapshot snapshot)
        {
            var menu = new GenericMenu();
            var transitioning = IsServiceTransitioning(snapshot.State);
            if (snapshot.State == UPilotMainState.NeedsRepair && !UPilotSetupState.WasReset)
            {
                var lifecycle = UPilotMcpServerManager.Instance.LifecycleSnapshot;
                if (lifecycle.State == Lifecycle.LifecycleState.Faulted && !lifecycle.HasPendingEffects &&
                    lifecycle.Operation?.Kind == Lifecycle.LifecycleOperationKind.Start)
                    menu.AddItem(new GUIContent("使用已保存配置启动"), false, StartUPilot);
            }
            if (!NeedsSetupPrompt(snapshot.State, UPilotSetupState.IsCompleted) && !transitioning &&
                !UPilotBootstrap.IsAdoptingExistingConfiguration && !UPilotQuickStart.IsManualRestartInProgress)
                menu.AddItem(new GUIContent("硬重启 UPilot"), false, RequestRestart);
            else
                menu.AddDisabledItem(new GUIContent("硬重启 UPilot"));

            menu.AddSeparator("");
            menu.AddItem(new GUIContent("更新中心…"), false, () =>
            {
                UPilotUpdateService.Instance.CheckForUpdates(ShowNotice);
            });
            menu.AddSeparator("");
            menu.AddItem(
                new GUIContent(AiConnectionValidationMenuLabel),
                false,
                ShowAiConnectionValidationHelp);
            menu.AddItem(new GUIContent("高级设置"), false, UPilotStatusWindow.Open);
            menu.ShowAsContext();
        }

        private void ShowAiConnectionValidationHelp()
        {
            UPilotScrollableDialog.ShowDialog(
                AiConnectionValidationMenuLabel,
                BuildAiConnectionValidationHelpMessage(UPilotProjectConfig.ProjectRoot),
                richText: false,
                copyText: AiConnectionValidationPrompt,
                copyButtonText: "复制验证指令",
                copiedButtonText: "已复制",
                closeButtonText: "关闭",
                windowSize: new Vector2(560f, 320f));
        }

        internal static string BuildAiConnectionValidationHelpMessage(string projectRoot)
        {
            return
                "界面“已就绪”仅表示本地服务正常，不代表 AI 已实际调用 UPilot。\n\n" +
                "在 AI 客户端发送：\n" +
                AiConnectionValidationPrompt + "\n\n" +
                "验证成功标准：\n" +
                AiConnectionValidationSuccessCriteria + "\n\n" +
                "期望工程：\n" + (projectRoot ?? string.Empty);
        }

        private void DrawNotice(UPilotMainState state)
        {
            if (string.IsNullOrEmpty(_notice)) return;
            if (EditorApplication.timeSinceStartup > _noticeUntil)
            {
                _notice = "";
                return;
            }

            if (state == UPilotMainState.Updating && _noticeType != MessageType.Error)
                return;

            EditorGUILayout.HelpBox(_notice, _noticeType);
        }

        private void ShowNotice(string message)
        {
            ShowNotice(message, MessageType.Info);
        }

        private void ShowNotice(string message, MessageType type)
        {
            ShowNoticeForDuration(message, type, 3.5d);
        }

        private void ShowNoticeForDuration(
            string message,
            MessageType type,
            double durationSeconds)
        {
            _notice = message;
            _noticeType = type;
            _noticeUntil = EditorApplication.timeSinceStartup + durationSeconds;
        }

        private void ShowExceptionNotice(string context, Exception ex)
        {
            try
            {
                ShowNoticeForDuration(context + "：" + ex.Message, MessageType.Error, 8d);
            }
            catch (Exception noticeEx)
            {
                Logger.ReportFailure("SETUP", "[UPilot] 主界面错误提示失败：" + noticeEx.Message, noticeEx);
            }
        }

        private static void ReportMainWindowException(string context, Exception ex)
        {
            Logger.ReportFailure("SETUP", "[UPilot] " + context + "：" + ex.Message, ex);
        }

        internal static bool IsExitGUIException(Exception ex)
        {
            // Unity also treats reflection-wrapped ExitGUIException as GUI control flow.
            while (ex is TargetInvocationException && ex.InnerException != null)
                ex = ex.InnerException;
            return ex is ExitGUIException;
        }

        internal static void DrawExceptionFallback(string context, Exception ex, Rect bounds)
        {
            try
            {
                // The failed draw may have left GUILayout incomplete. Never add layout
                // entries here: a Repaint has no matching fallback entries from Layout.
                if (Event.current.type != EventType.Repaint)
                    return;
                var rect = new Rect(bounds.x + 8f, bounds.y + 8f,
                    Mathf.Max(1f, bounds.width - 16f), Mathf.Min(80f, Mathf.Max(1f, bounds.height - 16f)));
                EditorGUI.HelpBox(rect, context + "：" + ex.Message, MessageType.Error);
            }
            catch (Exception fallbackEx) when (!IsExitGUIException(fallbackEx))
            {
                Logger.ReportFailure("SETUP", "[UPilot] 主界面错误提示绘制失败：" + fallbackEx.Message, fallbackEx);
            }
        }

        private static void DrawRuntimeStatusDot(Rect rect, Color color, string tooltip = null)
        {
            var previous = GUI.color;
            GUI.color = color;
            if (string.IsNullOrEmpty(tooltip))
                EditorGUI.LabelField(rect, "●");
            else
                EditorGUI.LabelField(rect, new GUIContent("●", tooltip));
            GUI.color = previous;
        }

        private static Color GetStateColor(UPilotMainState state)
        {
            if (state == UPilotMainState.Ready) return Color.green;
            if (state == UPilotMainState.CheckingStatus ||
                state == UPilotMainState.Starting ||
                state == UPilotMainState.Restarting ||
                state == UPilotMainState.Stopping ||
                state == UPilotMainState.Updating)
                return new Color(1f, 0.65f, 0.1f);
            if (state == UPilotMainState.NeedsRepair) return new Color(1f, 0.35f, 0.2f);
            return Color.gray;
        }

        private static string GetStateLabel(UPilotMainState state)
        {
            if (state == UPilotMainState.Ready) return "已就绪";
            if (state == UPilotMainState.CheckingStatus) return "获取状态中";
            if (state == UPilotMainState.Starting) return "启动中";
            if (state == UPilotMainState.Restarting) return "重启中";
            if (state == UPilotMainState.Stopping) return "停止中";
            if (state == UPilotMainState.Updating) return "更新中";
            if (state == UPilotMainState.NeedsRepair) return "需修复";
            if (state == UPilotMainState.SetupRequired) return "待配置";
            return "未连接";
        }
    }
}
