// -----------------------------------------------------------------------
// UPilot Editor - user-facing update center.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace CodingRiver.UPilot
{
    public sealed class UPilotUpdateWindow : EditorWindow
    {
        private UPilotReleaseManifest _manifest;
        private Action<string, MessageType> _externalNotice;
        private bool _isChecking;
        private bool _operationRunning;
        [SerializeField] private string _automaticOperationId = "";
        private bool _pendingUpdateAfterPlayModeExit;
        private bool _pendingUpdatePackage;
        private bool _pendingUpdateManagedServer;
        private bool _showDetails;
        private bool _sourceChannel;
        private UPilotUpdateOperationPhase _lastObservedOperationPhase = UPilotUpdateOperationPhase.None;
        private string _error = "";
        private string _notice = "";
        private MessageType _noticeType = MessageType.Info;
        private static bool _packageRevisionReflectionErrorLogged;
        private readonly UPilotUpdateWindowObservation _observation = new UPilotUpdateWindowObservation();
        private UPilotUpdateOperationStatus _operationSnapshot;
        private UPilotDownloadState _downloadSnapshot;
        private UPilotUpdateReloadGuardStatus _guardSnapshot;
        private LifecycleSnapshot _serviceSnapshot;
        private string _compileEvidenceNotice = "";
        private string _installedUpmVersion = "";
        private string _installedServerVersion = "";
        internal int SnapshotReadCount { get; private set; }
        private int _refreshIntervalMs;
        private CancellationTokenSource _checkCancellation;
        internal Func<UPilotGitHubOperationContext, CancellationToken, Task<UPilotReleaseManifest>> ManifestFetcherForTests;
        internal Func<bool> SourceChannelReaderForTests;
        internal Action<string, Rect> ObserveRepairButtonForTests;
        private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        internal static bool HasActiveManifestCheck => Resources.FindObjectsOfTypeAll<UPilotUpdateWindow>().Any(window => window._isChecking);

        internal static void OpenAutomaticUpdate(UPilotReleaseManifest manifest, string operationId)
        {
            var window = GetWindow<UPilotUpdateWindow>(true, "UPilot 更新中心", true);
            window.minSize = new Vector2(440, 360);
            window._automaticOperationId = operationId;
            window._manifest = manifest;
            window.ShowActiveUpdate();
            window.Show();
            window.Focus();
        }

        public static void Open(Action<string, MessageType> notice = null)
        {
            try
            {
                var window = GetWindow<UPilotUpdateWindow>(true, "UPilot 更新中心", true);
                window.minSize = new Vector2(440, 360);
                window._externalNotice = notice;
                window.Show();
                window.Focus();
                if (UPilotServerRuntimeService.IsSourceUpdateChannel())
                {
                    window.CheckForUpdates();
                }
                else if (window.HasActiveUpdate())
                {
                    window.ShowActiveUpdate();
                }
                else
                {
                    window.CheckForUpdates();
                }
            }
            catch (Exception ex)
            {
                ReportOpenError("打开 UPilot 更新中心失败", ex, notice);
            }
        }

        internal static bool OpenActiveUpdate(Action<string, MessageType> notice = null)
        {
            try
            {
                var window = GetWindow<UPilotUpdateWindow>(true, "UPilot 更新中心", true);
                window.minSize = new Vector2(440, 360);
                window._externalNotice = notice;
                window.Show();
                window.Focus();
                window.ShowActiveUpdate();
                return true;
            }
            catch (Exception ex)
            {
                ReportOpenError("打开 UPilot 更新进度失败", ex, notice);
                return false;
            }
        }

        private static void ReportOpenError(string message, Exception ex, Action<string, MessageType> notice)
        {
            var fullMessage = message + "：" + ex.Message;
            ReportUpdateWindowException(fullMessage, ex);
            try
            {
                notice?.Invoke(fullMessage, MessageType.Error);
            }
            catch (Exception noticeEx)
            {
                Logger.ReportFailure("UPDATE", "[UPilot] 更新错误通知失败：", noticeEx);
            }
        }

        private static void ReportUpdateWindowException(string context, Exception ex)
        {
            Logger.ReportFailure("UPDATE", "[UPilot] " + context, ex);
        }

        private static void DrawExceptionFallback(string context, Exception ex)
        {
            try
            {
                EditorGUILayout.HelpBox(context + "：" + ex.Message, MessageType.Error);
            }
            catch (Exception fallbackEx)
            {
                Logger.ReportFailure("UPDATE", "[UPilot] 更新中心错误提示绘制失败：" + fallbackEx.Message, fallbackEx);
            }
        }

        private void ShowActiveUpdate()
        {
            _isChecking = false;
            _error = "";
            _operationRunning = true;
            Repaint();
        }

        private void OnEnable()
        {
            _observation.Open(UPilotServiceLifetime.Id);
            ClearCurrentNotice();
            _refreshIntervalMs = UPilotTimingSettings.DebugWindowRefreshMs;
            _isChecking = false;
            _sourceChannel = UPilotServerRuntimeService.IsSourceUpdateChannel();
            EditorApplication.update += OnEditorUpdate;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            UPilotTimingSettings.Changed += OnTimingChanged;
            UPilotUpdateService.OperationStatusChanged += OnOperationChanged;
            UPilotGitHubConfiguration.OnChanged += OnGitHubConfigurationChanged;
            CaptureSnapshot(initialSnapshot: true);
        }

        private void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            UPilotTimingSettings.Changed -= OnTimingChanged;
            UPilotUpdateService.OperationStatusChanged -= OnOperationChanged;
            UPilotGitHubConfiguration.OnChanged -= OnGitHubConfigurationChanged;
            _observation.Close();
            CancelManifestCheck();
            ClearCurrentNotice();
            _isChecking = false;
            _pendingUpdateAfterPlayModeExit = false;
        }

        private void OnOperationChanged()
        {
            if (!_observation.Enabled) return;
            CaptureSnapshot();
            _observation.Dirty();
        }
        private void CancelManifestCheck()
        {
            var cancellation = _checkCancellation;
            _checkCancellation = null;
            cancellation?.Cancel();
            _isChecking = false;
        }
        private void OnGitHubConfigurationChanged()
        {
            if (!_observation.Enabled) return;
            // Invalidate only manifest observations; an admitted update/download keeps
            // its frozen credentials, lifecycle ticket and package handoff state.
            CancelManifestCheck();
            _observation.BeginCheck();
            _manifest = null;
            _error = "";
            _notice = "";
            _observation.Dirty();
            Repaint();
        }
        private void OnTimingChanged(string name)
        {
            if (name.Length == 0 || name == nameof(UPilotTimingSettings.DebugWindowRefreshMs))
            {
                _refreshIntervalMs = UPilotTimingSettings.DebugWindowRefreshMs;
                _observation.AdjustInterval(_refreshIntervalMs);
            }
        }
        private void OnPlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredEditMode && _pendingUpdateAfterPlayModeExit)
                TryStartPendingUpdateAfterPlayModeExit();
            _observation.Dirty();
        }
        private void CaptureSnapshot(bool initialSnapshot = false)
        {
            ++SnapshotReadCount;
            var operation = UPilotUpdateService.Instance.GetOperationStatus();
            _downloadSnapshot = UPilotServerRuntimeService.Instance.DownloadState;
            _guardSnapshot = UPilotUpdateService.GetReloadGuardStatus();
            _serviceSnapshot = UPilotMcpServerManager.Instance.LifecycleSnapshot;
            _compileEvidenceNotice = new UPilotCompileTaskView(
                UPilotCompileService.Instance.ReadCommittedObservation()).EvidenceNotice;
            _installedUpmVersion = UPilotServerRuntimeService.UpmVersion;
            _installedServerVersion = GetCurrentServerVersion(UPilotServerRuntimeService.Instance.GetConfiguredMode());
            ObserveOperationSnapshot(operation, initialSnapshot, Now);
        }

        internal void ObserveOperationSnapshot(UPilotUpdateOperationStatus status, bool initialSnapshot, long now)
        {
            _operationSnapshot = status;
            var previousGeneration = _observation.Generation;
            var previousOperation = _observation.ObservedOperation;
            _observation.ObserveOperation(status.OperationId, status.IsRunning);
            if (status.IsRunning || previousGeneration != _observation.Generation) CancelManifestCheck();
            if (status.IsRunning && previousOperation != status.OperationId) ClearCurrentNotice();
            if (initialSnapshot)
            {
                if (!status.IsRunning) _observation.DiscardCompletion(status.OperationId);
                return;
            }
            if (!_observation.TryConsumeTerminal(status)) return;

            _isChecking = false;
            _operationRunning = false;
            _error = "";
            _notice = BuildTerminalNotice(status);
            _noticeType = status.Outcome == UPilotUpdateOutcome.Cancelled ? MessageType.Info
                : status.Outcome == UPilotUpdateOutcome.Failed || status.Phase == UPilotUpdateOperationPhase.Failed
                    ? MessageType.Error : MessageType.Info;
            if (status.Outcome == UPilotUpdateOutcome.Succeeded && status.OperationId != _automaticOperationId)
                _observation.Schedule(status.OperationId, now, UPilotTimingSettings.UpdateCenterPostOperationDelaySeconds);
            Repaint();
        }

        private void OnEditorUpdate()
        {
            try
            {
                if (_observation.Lifetime != UPilotServiceLifetime.Id)
                {
                    _observation.Open(UPilotServiceLifetime.Id);
                    CancelManifestCheck();
                    ClearCurrentNotice();
                    CaptureSnapshot(initialSnapshot: true);
                }
                if (_observation.ConsumeDue(Now)) CheckForUpdates();
                if (!_observation.ShouldRead(Now, _refreshIntervalMs)) return;
                var previousService = _serviceSnapshot;
                var previousCompileNotice = _compileEvidenceNotice;
                CaptureSnapshot();
                var status = _operationSnapshot;
                var downloadRunning = _downloadSnapshot.IsRunning;
                var previousPhase = _lastObservedOperationPhase;
                var operationWasRunning = _operationRunning;
                _lastObservedOperationPhase = status.Phase;
                if (_operationRunning && !status.IsRunning && !downloadRunning)
                    _operationRunning = false;

                if (ShouldRefreshForOperationStatus(
                        previousPhase,
                        status.Phase,
                        operationWasRunning,
                        _operationRunning,
                        status.IsRunning,
                        downloadRunning) ||
                    previousService?.Sequence != _serviceSnapshot?.Sequence ||
                    previousService?.State != _serviceSnapshot?.State ||
                    previousCompileNotice != _compileEvidenceNotice)
                    Repaint();
            }
            catch (Exception ex)
            {
                OnDisable();
                ReportUpdateWindowException("UPilot 更新中心刷新回调失败：" + ex.Message, ex);
            }
        }

        private void OnGUI()
        {
            try
            {
                DrawUpdateWindowGui();
            }
            catch (Exception ex)
            {
                ReportUpdateWindowException("UPilot 更新中心绘制失败：" + ex.Message, ex);
                DrawExceptionFallback("UPilot 更新中心绘制失败", ex);
            }
        }

        private void DrawUpdateWindowGui()
        {
            EditorGUILayout.Space(8);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(10);
                EditorGUILayout.LabelField("UPilot 更新中心", EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(_isChecking || IsUpdateBusy()))
                {
                    if (GUILayout.Button("重新检查", EditorStyles.miniButton, GUILayout.Width(72)))
                        RecheckForUpdates();
                }
                GUILayout.Space(10);
            }

            EditorGUILayout.Space(4);
            using (new EditorGUILayout.VerticalScope(new GUIStyle { padding = new RectOffset(10, 10, 0, 6) }))
            {
                DrawCurrentNotice();
                if (!string.IsNullOrEmpty(_compileEvidenceNotice))
                    EditorGUILayout.HelpBox(_compileEvidenceNotice, MessageType.Warning);
                DrawReloadGuardNotice(_operationSnapshot);
                if (UPilotUpdateService.Instance.HasOccupancyRecovery)
                {
                    DrawOccupancyRecoveryContent();
                    DrawFooter();
                    return;
                }

                if (SourceChannelReaderForTests?.Invoke() ?? UPilotServerRuntimeService.IsSourceUpdateChannel())
                {
                    _isChecking = false;
                    _operationRunning = false;
                    _sourceChannel = true;
                    DrawSourceUpdateContent();
                    DrawFooter();
                    return;
                }

                if (HasActiveUpdate())
                {
                    _isChecking = false;
                    _error = "";
                    DrawActiveUpdateContent();
                    DrawFooter();
                    return;
                }

                if (_isChecking)
                {
                    DrawCurrentInstallationStatus();
                    EditorGUILayout.HelpBox("正在检查更新…", MessageType.Info);
                    DrawFooter();
                    return;
                }

                if (!string.IsNullOrEmpty(_error))
                {
                    DrawCurrentInstallationStatus();
                    DrawFooter();
                    return;
                }

                if (_sourceChannel)
                {
                    DrawSourceUpdateContent();
                    DrawFooter();
                    return;
                }

                if (_manifest == null)
                {
                    DrawCurrentInstallationStatus();
                    EditorGUILayout.HelpBox("尚未获取更新信息。", MessageType.Info);
                    DrawFooter();
                    return;
                }

                DrawUpdateContent();
                DrawFooter();
            }
        }

        private void DrawActiveUpdateContent()
        {
            var status = _operationSnapshot;
            var download = _downloadSnapshot;
            var label = download.IsRunning
                ? UPilotUpdateService.FormatDownloadProgressLabel(download)
                : string.IsNullOrWhiteSpace(status.Label) ? "正在准备更新" : status.Label;
            var detail = download.IsRunning
                ? UPilotUpdateService.FormatDownloadProgressDetail(download)
                : status.Message;
            var progress = download.IsRunning
                ? UPilotDownloadHelper.GetProgress(download)
                : UPilotUpdateService.EstimateOperationProgress(status.Phase);

            DrawInfoRow("更新状态", label);
            EditorGUILayout.Space(4);
            var rect = EditorGUILayout.GetControlRect(false, 18f);
            EditorGUI.ProgressBar(rect, progress, label);
            if (!string.IsNullOrWhiteSpace(detail))
                EditorGUILayout.LabelField(detail, EditorStyles.miniLabel);
            if (!string.IsNullOrWhiteSpace(download.WarningMessage))
                EditorGUILayout.HelpBox(download.WarningMessage, MessageType.Warning);

            var operationStatus = _operationSnapshot;
            if (!string.IsNullOrWhiteSpace(operationStatus.TargetUpmVersion) ||
                !string.IsNullOrWhiteSpace(operationStatus.TargetServerVersion))
            {
                EditorGUILayout.Space(6);
                if (!string.IsNullOrWhiteSpace(operationStatus.TargetUpmVersion))
                    DrawInfoRow("目标包", operationStatus.TargetUpmVersion);
                if (!string.IsNullOrWhiteSpace(operationStatus.TargetServerVersion))
                    DrawInfoRow("目标服务", operationStatus.TargetServerVersion);
            }

        }

        private void DrawOccupancyRecoveryContent()
        {
            var updateService = UPilotUpdateService.Instance;
            var scan = updateService.GetOccupancyRecoveryScan();
            EditorGUILayout.HelpBox(updateService.GetOccupancyRecoveryMessage(), MessageType.Error);
            EditorGUILayout.HelpBox(
                "以下仅为本次待替换文件的使用观测。Restart Manager 记录不代表已验证写入或替换被阻止。" +
                "\n可以查看文件使用记录后明确重试；是否阻止更新以实际文件替换结果为准。",
                MessageType.Info);

            EditorGUILayout.Space(6);
            DrawSectionTitle("本次检查的文件");
            if (scan == null)
            {
                EditorGUILayout.LabelField("尚无文件使用扫描结果，请刷新。", EditorStyles.wordWrappedMiniLabel);
            }
            else
            {
                if (scan.Resources.Count == 0)
                    EditorGUILayout.LabelField("本次没有待检查的替换文件。", EditorStyles.wordWrappedMiniLabel);
                foreach (var resource in scan.Resources)
                    EditorGUILayout.LabelField(resource, EditorStyles.wordWrappedMiniLabel);

                EditorGUILayout.Space(6);
                DrawSectionTitle("文件使用观测");
                if (!scan.IsComplete)
                    EditorGUILayout.HelpBox("文件使用扫描未完成，当前结果未知；请查看诊断并重新刷新。", MessageType.Warning);
                else if (scan.Processes.Count == 0)
                    EditorGUILayout.LabelField("本次扫描未发现这些文件的使用进程。", EditorStyles.wordWrappedMiniLabel);
                foreach (var process in scan.Processes)
                {
                    EditorGUILayout.LabelField(
                        $"{process.DisplayName}  PID {process.ProcessId}",
                        EditorStyles.miniBoldLabel);
                    EditorGUILayout.LabelField(
                        "入口：" + (string.IsNullOrWhiteSpace(process.ExecutablePath) ? "未知" : process.ExecutablePath),
                        EditorStyles.wordWrappedMiniLabel);
                    foreach (var resource in process.Resources)
                        EditorGUILayout.LabelField("Restart Manager 文件使用记录：" + resource,
                            EditorStyles.wordWrappedMiniLabel);
                }
                foreach (var diagnostic in scan.Diagnostics)
                    EditorGUILayout.HelpBox(diagnostic, scan.IsComplete ? MessageType.Info : MessageType.Warning);
            }

            EditorGUILayout.Space(12);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("刷新文件使用", GUILayout.Width(106), GUILayout.Height(34)))
                {
                    scan = updateService.GetOccupancyRecoveryScan(refresh: true);
                    _notice = scan == null || !scan.IsComplete
                        ? "文件使用情况仍未知，请查看诊断。"
                        : scan.Processes.Count == 0
                            ? "本次扫描未发现文件使用进程，可以重新尝试更新。"
                            : "仍有文件使用记录，可以明确重试；实际替换失败时会报告原因。";
                    _noticeType = scan != null && scan.IsComplete && scan.Processes.Count == 0
                        ? MessageType.Info : MessageType.Warning;
                }
                using (new EditorGUI.DisabledScope(scan == null || !scan.IsComplete))
                {
                    if (GUILayout.Button("重新尝试更新", GUILayout.Width(106), GUILayout.Height(34)))
                    {
                        _operationRunning = updateService.RetryUpdateAfterOccupancyCheck(out var message);
                        _notice = message;
                        _noticeType = _operationRunning ? MessageType.Info : MessageType.Warning;
                    }
                }
                if (GUILayout.Button("取消更新", GUILayout.Width(92), GUILayout.Height(34)))
                {
                    updateService.CancelOccupancyRecovery();
                    _operationRunning = false;
                    _notice = "已取消更新。";
                    _noticeType = MessageType.Info;
                }
                GUILayout.FlexibleSpace();
            }

        }

        private void DrawCurrentInstallationStatus()
        {
            DrawSectionTitle("当前安装状态");
            DrawInfoRow("当前包", string.IsNullOrWhiteSpace(_installedUpmVersion) ? "未知（尚无版本证据）" : _installedUpmVersion);
            DrawInfoRow("当前服务", string.IsNullOrWhiteSpace(_installedServerVersion) ? "未知（尚无版本证据）" : _installedServerVersion);
            DrawInfoRow("服务状态", BuildCurrentServiceState(_serviceSnapshot));
        }

        private void DrawSourceUpdateContent()
        {
            var runtime = UPilotServerRuntimeService.Instance;
            var package = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
            var currentUpm = UPilotServerRuntimeService.UpmVersion;
            var mode = runtime.GetConfiguredMode();
            var configured = mode == UPilotServerRuntimeMode.Python
                ? runtime.IsPythonRuntimeConfigured(out _) : runtime.IsStandaloneExeConfigured(out _);
            var runtimePath = mode == UPilotServerRuntimeMode.Python
                ? UPilotProjectConfig.Current.runtime?.pythonPath : UPilotProjectConfig.Current.runtime?.serverExePath;

            DrawSectionTitle("当前安装状态");
            DrawInfoRow("更新通道", "开发版（main/source）");
            EditorGUILayout.Space(4);
            EditorGUILayout.HelpBox(
                "当前安装来源是本地、嵌入或 main/source。开发版不下载自动管理 MCP 服务，也不执行远程版本比较；正式对外版本通过 v* tag 发布。",
                MessageType.Info);

            DrawSectionTitle("UPilot 包");
            DrawInfoRow("当前版本", currentUpm + BuildSourcePackageSuffix(package));
            DrawStatusAction("更新状态", "开发版不自动检查", null, null, false);

            DrawSeparator();
            DrawSectionTitle("MCP 服务");
            DrawInfoRow("服务状态", BuildCurrentServiceState(_serviceSnapshot));
            DrawInfoRow("运行方式", UPilotMainWindow.GetRuntimeSelectionModeLabel(mode));
            DrawInfoRow(mode == UPilotServerRuntimeMode.Python ? "Python" : "本地 EXE", configured ? runtimePath : "尚未配置");
            DrawStatusAction(
                "状态",
                configured ? "运行文件已配置；通信状态请查看主界面" : "请在高级设置 > 设置 > 项目设置 > 服务与连接中选择运行方式",
                null,
                null,
                false);
            if (GUILayout.Button("打开运行方式设置"))
                UPilotStatusWindow.OpenRuntimeSettings();

        }

        private void DrawUpdateContent()
        {
            var runtime = UPilotServerRuntimeService.Instance;
            var operationStatus = _operationSnapshot;
            var mode = runtime.GetConfiguredMode();
            var package = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
            var currentUpm = UPilotServerRuntimeService.UpmVersion;
            var managedRuntime = mode == UPilotServerRuntimeMode.StandaloneExe;
            var currentServer = managedRuntime ? GetCurrentServerVersion(mode) : currentUpm;
            var mainChannel = false;
            var localPackage = package != null &&
                               (package.source == PackageSource.Local || package.source == PackageSource.Embedded);
            var target = UPilotUpdateService.SelectUpdateTarget(_manifest, currentUpm, currentServer, managedRuntime, localPackage);
            var upmNeedsUpdate = target.Package;
            var serverVersionUnknown = target.ServerUnknown;
            var serverNeedsUpdate = target.Server && !target.ServerUnknown;
            var serverBlockedByPackage = target.ServerBlocked;
            var managedServerNeedsAction = target.Server;
            var includeManagedServerInPrimaryAction = target.IncludeServer;
            var primaryActionAvailable = target.HasAction;
            var primaryActionBlocked = managedServerNeedsAction && serverBlockedByPackage && !upmNeedsUpdate;
            var updateBusy = IsUpdateBusy() || operationStatus.IsRunning;

            DrawSectionTitle("当前安装状态");
            DrawInfoRow("更新通道", "正式版");
            EditorGUILayout.Space(4);

            var hasAction = primaryActionAvailable || primaryActionBlocked;
            if (localPackage && !managedRuntime)
            {
                EditorGUILayout.HelpBox("当前使用本地开发包，未执行远程版本比较", MessageType.Info);
            }
            else
            {
                var summary = hasAction
                    ? BuildSummary(
                        upmNeedsUpdate,
                        managedServerNeedsAction,
                        serverBlockedByPackage,
                        serverVersionUnknown)
                    : localPackage
                        ? "当前使用本地开发包，MCP 服务已是最新"
                        : "已是最新版本";
                EditorGUILayout.HelpBox(summary, BuildSummaryType(serverBlockedByPackage, serverVersionUnknown));
            }

            DrawSectionTitle("UPilot 包");
            if (localPackage)
            {
                DrawInfoRow("当前版本", currentUpm + "（本地开发）");
                DrawStatusAction("更新状态", "本地开发包，不自动检查", null, null, false);
            }
            else
            {
                DrawInfoRow("当前版本", BuildPackageVersion(currentUpm, package, mainChannel));
                DrawInfoRow("最新版本", BuildLatestPackageVersion(mainChannel));
                if (upmNeedsUpdate)
                {
                    DrawStatusAction(
                        "状态",
                        "有新版本可用",
                        null,
                        null,
                        false);
                }
                else
                {
                    DrawStatusAction("状态", "已是最新", null, null, false);
                }
            }

            DrawSeparator();
            DrawSectionTitle("MCP 服务");
            DrawInfoRow("运行方式", managedRuntime ? "自动管理（推荐）" : "本机 Python");
            DrawInfoRow("服务状态", BuildCurrentServiceState(_serviceSnapshot));

            if (!managedRuntime)
            {
                DrawInfoRow("服务来源", "当前 UPilot 包");
                DrawInfoRow("当前版本", currentUpm);
                DrawInfoRow("更新方式", "随 UPilot 包更新");
                DrawStatusAction("状态", "无需单独更新", null, null, false);
            }
            else
            {
                DrawInfoRow("当前版本", string.IsNullOrWhiteSpace(currentServer) ? "暂未获取" : currentServer);
                DrawInfoRow("最新版本", _manifest.ServerVersion);

                if (serverBlockedByPackage)
                {
                    DrawStatusAction("状态", BuildPackagePrerequisiteNotice(upmNeedsUpdate), null, null, false);
                }
                else if (serverNeedsUpdate)
                {
                    DrawStatusAction("状态", "有新版本可用", null, null, false);
                }
                else if (serverVersionUnknown)
                {
                    DrawStatusAction("状态", "暂无法确认当前版本", null, null, false);
                }
                else
                {
                    DrawStatusAction("状态", "已是最新", null, null, false);
                }
            }

            DrawPrimaryUpdateAction(
                upmNeedsUpdate,
                includeManagedServerInPrimaryAction,
                primaryActionBlocked,
                mainChannel,
                updateBusy);
            DrawDownloadProgress();
            EditorGUILayout.Space(3);
            _showDetails = EditorGUILayout.Foldout(_showDetails, "详细信息", true);
            if (_showDetails)
            {
                using (new EditorGUI.IndentLevelScope())
                {
                    DrawInfoRow("最低包版本", EmptyAsDash(_manifest.MinCompatibleUpm));
                    DrawInfoRow("最低服务版本", EmptyAsDash(_manifest.MinCompatibleServer));
                    DrawInfoRow("协议版本", EmptyAsDash(_manifest.ProtocolVersion));
                    DrawInfoRow("构建提交", ShortCommit(_manifest.CommitSha));
                    var serviceOperation = _serviceSnapshot?.Operation;
                    DrawInfoRow("服务操作", string.IsNullOrWhiteSpace(serviceOperation?.Id) ? "未知（无操作记录）" : serviceOperation.Id);
                    DrawInfoRow("服务证据", string.IsNullOrWhiteSpace(serviceOperation?.Reason) ? "未知（无操作证据）" : serviceOperation.Reason);
                    DrawCopyableAddressRow();
                }
            }
        }

        private void DrawDownloadProgress()
        {
            var state = _downloadSnapshot;
            if (!state.IsRunning)
                return;

            EditorGUILayout.Space(4);
            var rect = EditorGUILayout.GetControlRect(false, 18);
            var detail = UPilotUpdateService.FormatDownloadProgressDetail(state);
            EditorGUI.ProgressBar(rect, UPilotDownloadHelper.GetProgress(state), UPilotUpdateService.FormatDownloadProgressLabel(state));
            if (!string.IsNullOrWhiteSpace(detail))
                EditorGUILayout.LabelField(detail, EditorStyles.miniLabel);
            if (!string.IsNullOrWhiteSpace(state.WarningMessage))
                EditorGUILayout.HelpBox(state.WarningMessage, MessageType.Warning);
        }

        private void DrawFooter()
        {
            EditorGUILayout.Space(6);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("关闭", GUILayout.Width(72)))
                    Close();
            }
        }

        private void CheckForUpdates() => _ = CheckForUpdatesAsync();

        internal async Task CheckForUpdatesAsync()
        {
            if (!_observation.Enabled) return;
            if (_isChecking)
                return;
            var lifetime = UPilotServiceLifetime.Id;
            CaptureSnapshot();
            if (HasActiveUpdate())
            {
                _isChecking = false;
                _error = "";
                _operationRunning = true;
                Repaint();
                return;
            }

            ClearCurrentNotice();
            _observation.BeginCheck();

            UPilotGitHubOperationContext context = null;
            try
            {
                if (ManifestFetcherForTests != null || !UPilotServerRuntimeService.IsSourceUpdateChannel())
                    context = UPilotGitHubConfiguration.Capture();
            }
            catch (UPilotGitHubConfigurationException ex)
            {
                _manifest = null;
                _error = ex.Message;
                Repaint();
                return;
            }
            // Capture may synchronously notify a token change, so acquire the new
            // observation ticket and CTS only after that invalidation has finished.
            var ticket = _observation.Generation;
            _isChecking = true;
            var cancellation = new CancellationTokenSource();
            _checkCancellation = cancellation;
            _error = "";
            _notice = "";
            _sourceChannel = false;
            Repaint();
            try
            {
                var channel = UPilotServerRuntimeService.ResolveUpdateChannel();
                if (ManifestFetcherForTests == null && UPilotServerRuntimeService.IsSourceChannel(channel))
                {
                    Logger.LogDebug("UPDATE", $"[UPilot] CheckForUpdates channel={channel}, source mode uses local Python.");
                    _manifest = null;
                    _sourceChannel = true;
                    return;
                }

                var manifestUrl = UPilotServerRuntimeService.ResolveManifestUrl();
                Logger.Log("UPDATE", "[UPilot] 正在检查 Release 更新清单。");
                var fetch = ManifestFetcherForTests;
                var manifest = fetch != null
                    ? await fetch(context, cancellation.Token)
                    : await UPilotServerRuntimeService.Instance.FetchReleaseManifestAsync(manifestUrl, cancellation.Token, context);
                if (!IsCurrentManifestCheck(ticket, lifetime, cancellation, context)) return;
                _manifest = manifest;
            }
            catch (Exception ex)
            {
                if (!IsCurrentManifestCheck(ticket, lifetime, cancellation, context)) return;
                _manifest = null;
                _error = ex.Message;
                ReportUpdateWindowException("检查 UPilot 更新失败：" + ex.Message, ex);
            }
            finally
            {
                var isCurrent = IsCurrentManifestCheck(ticket, lifetime, cancellation, context);
                if (ReferenceEquals(_checkCancellation, cancellation)) _checkCancellation = null;
                if (isCurrent)
                {
                    _isChecking = false;
                    Repaint();
                }
                cancellation.Dispose();
            }
        }

        private bool IsCurrentManifestCheck(long ticket, string lifetime, CancellationTokenSource cancellation,
            UPilotGitHubOperationContext context) =>
            ReferenceEquals(_checkCancellation, cancellation) && !cancellation.IsCancellationRequested &&
            _observation.IsCurrent(ticket, UPilotServiceLifetime.Id) && lifetime == UPilotServiceLifetime.Id &&
            (context == null || context.IsCurrent);

        private void RecheckForUpdates()
        {
            CheckForUpdates();
        }

        internal static bool ShouldRefreshForOperationStatus(
            UPilotUpdateOperationPhase previousPhase,
            UPilotUpdateOperationPhase currentPhase,
            bool operationWasRunning,
            bool operationRunning,
            bool statusIsRunning,
            bool downloadRunning)
        {
            return previousPhase != currentPhase ||
                   operationWasRunning != operationRunning ||
                   operationRunning ||
                   statusIsRunning ||
                   downloadRunning;
        }

        private void UpdatePackage()
        {
            if (!PrepareUpdateInEditMode(updatePackage: true, updateManagedServer: false))
                return;
            StartObservedUpdate(UPilotUpdateService.Instance.UpdateUpmFromManifest, "UPilot 包更新启动失败");
        }

        private void UpdateManagedService()
        {
            if (!PrepareUpdateInEditMode(updatePackage: false, updateManagedServer: true))
                return;

            StartObservedUpdate(UPilotUpdateService.Instance.UpdateManagedServerAndRestart, "MCP 服务更新启动失败");
        }

        private void UpdateSelected(bool updatePackage, bool updateManagedServer)
        {
            if (!PrepareUpdateInEditMode(updatePackage, updateManagedServer))
                return;

            StartUpdateSelected(updatePackage, updateManagedServer);
        }

        private void StartUpdateSelected(bool updatePackage, bool updateManagedServer)
        {
            StartObservedUpdate(notice => UPilotUpdateService.Instance.UpdateFromManifest(
                updatePackage, updateManagedServer, notice), "UPilot 更新启动失败");
        }

        internal void StartObservedUpdate(Action<Action<string, MessageType>> start, string failureContext)
        {
            CancelManifestCheck();
            ClearCurrentNotice();
            var generation = _observation.BeginUpdate();
            var operationId = "";
            var starting = true;
            Action<string, MessageType> notice = (message, type) =>
            {
                // Update entry points commit their operation before their first await.
                // Bind synchronous notices during dispatch and later notices to that same ID.
                if (starting) operationId = _operationSnapshot.OperationId;
                HandleOperationNotice(message, type, generation, operationId);
            };
            try
            {
                _operationRunning = true;
                start(notice);
                operationId = _operationSnapshot.OperationId;
            }
            catch (Exception ex)
            {
                _operationRunning = false;
                _notice = failureContext + "：" + ex.Message;
                _noticeType = MessageType.Error;
                ReportUpdateWindowException(_notice, ex);
            }
            finally { starting = false; }
        }

        private bool PrepareUpdateInEditMode(bool updatePackage, bool updateManagedServer)
        {
            ClearCurrentNotice();
            _observation.BeginUpdate();
            if (!EditorApplication.isPlayingOrWillChangePlaymode)
                return true;

            var confirmed = EditorUtility.DisplayDialog(
                "退出 Play Mode 后更新？",
                "Unity 当前正在 Play Mode 或正在切换 Play Mode。UPilot 更新需要在 Edit Mode 下执行，将先退出 Play Mode，退出完成后自动开始更新。",
                "退出并更新",
                "取消");
            if (!confirmed)
            {
                _notice = "已取消更新：Unity 仍在 Play Mode。";
                _noticeType = MessageType.Info;
                return false;
            }

            _pendingUpdateAfterPlayModeExit = true;
            _pendingUpdatePackage = updatePackage;
            _pendingUpdateManagedServer = updateManagedServer;
            _operationRunning = true;
            _notice = "正在退出 Unity Play Mode，退出后开始更新…";
            _noticeType = MessageType.Warning;
            Logger.ReportWarning("UPDATE", "[UPilot] Unity is in Play Mode or changing Play Mode. Exiting Play Mode before starting update.");
            EditorApplication.isPlaying = false;
            Repaint();
            return false;
        }

        private void TryStartPendingUpdateAfterPlayModeExit()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                return;

            var updatePackage = _pendingUpdatePackage;
            var updateManagedServer = _pendingUpdateManagedServer;
            _pendingUpdateAfterPlayModeExit = false;
            _pendingUpdatePackage = false;
            _pendingUpdateManagedServer = false;
            Logger.Log("UPDATE", "[UPilot] Unity returned to Edit Mode. Starting pending update.");
            StartUpdateSelected(updatePackage, updateManagedServer);
        }

        private void ForwardExternalNotice(string message, MessageType type)
        {
            try
            {
                _externalNotice?.Invoke(message, type);
            }
            catch (Exception ex)
            {
                ReportUpdateWindowException("更新中心外部通知失败：" + ex.Message, ex);
            }
        }

        private void HandleOperationNotice(string message, MessageType type, long generation, string operationId)
        {
            ForwardExternalNotice(message, type);
            if (!_observation.IsNoticeCurrent(generation) || string.IsNullOrEmpty(operationId)) return;
            CaptureSnapshot();
            if (!_observation.IsNoticeCurrent(generation) || !_operationSnapshot.IsRunning ||
                _operationSnapshot.OperationId != operationId) return;
            _notice = message ?? "";
            _noticeType = type;
            Repaint();
        }

        private bool NeedsPackageUpdate(
            PackageInfo package,
            string currentVersion,
            bool mainChannel,
            bool localPackage)
        {
            if (localPackage)
                return false;
            if (!mainChannel)
                return UPilotServerRuntimeService.IsVersionNewer(_manifest.UpmVersion, currentVersion);

            var currentRevision = GetPackageRevision(package);
            if (string.IsNullOrWhiteSpace(currentRevision) || string.IsNullOrWhiteSpace(_manifest.CommitSha))
                return true;
            return !RevisionsMatch(currentRevision, _manifest.CommitSha);
        }

        private static string GetCurrentServerVersion(UPilotServerRuntimeMode mode)
        {
            var statusVersion = UPilotMcpServerManager.Instance.GetStatus().ServerVersion;
            if (!string.IsNullOrWhiteSpace(statusVersion))
                return statusVersion;

            if (mode == UPilotServerRuntimeMode.StandaloneExe)
                return UPilotProjectConfig.Current.runtime?.serverVersion ?? "";
            return UPilotServerRuntimeService.UpmVersion;
        }

        private string BuildPackageVersion(string version, PackageInfo package, bool mainChannel)
        {
            return version;
        }

        private static string BuildSourcePackageSuffix(PackageInfo package)
        {
            if (package == null)
                return "（source）";
            if (package.source == PackageSource.Local)
                return "（本地开发）";
            if (package.source == PackageSource.Embedded)
                return "（嵌入开发）";
            var revision = GetPackageRevision(package);
            return string.IsNullOrWhiteSpace(revision) ? "（source）" : " · " + ShortCommit(revision);
        }

        private string BuildLatestPackageVersion(bool mainChannel)
        {
            return _manifest.UpmVersion;
        }

        internal static string BuildSummary(
            bool packageUpdate,
            bool managedServerAction,
            bool serverBlocked,
            bool serverVersionUnknown)
        {
            if (serverBlocked)
                return packageUpdate ? "UPilot 包和 MCP 服务可更新，将先更新 UPilot 包"
                    : "MCP 服务更新需要更高版本的 UPilot 包";
            if (serverVersionUnknown)
                return packageUpdate ? "暂无法确认 MCP 服务版本，可随 UPilot 包安装最新服务"
                    : "暂无法确认 MCP 服务版本，可安装最新服务";
            if (packageUpdate && managedServerAction)
                return "UPilot 包和 MCP 服务都有新版本可更新";
            if (packageUpdate)
                return "UPilot 包有新版本可更新";
            return "MCP 服务有新版本可用";
        }

        internal static MessageType BuildSummaryType(bool serverBlocked, bool serverVersionUnknown) =>
            serverBlocked || serverVersionUnknown ? MessageType.Warning : MessageType.Info;

        internal static string BuildPackagePrerequisiteNotice(bool includesPackageUpdate) =>
            includesPackageUpdate ? "将先更新 UPilot 包" : "请先更新 UPilot 包";

        private void DrawPrimaryUpdateAction(
            bool updatePackage,
            bool updateManagedServer,
            bool blocked,
            bool mainChannel,
            bool busy)
        {
            if (!updatePackage && !updateManagedServer && !blocked)
                return;

            EditorGUILayout.Space(6);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                var label = BuildPrimaryUpdateLabel(updatePackage, updateManagedServer, mainChannel);
                var enabled = !busy && !blocked;
                var previous = GUI.backgroundColor;
                try
                {
                    GUI.backgroundColor = enabled
                        ? new Color(0.32f, 0.78f, 0.36f)
                        : new Color(0.45f, 0.45f, 0.45f);
                    using (new EditorGUI.DisabledScope(!enabled))
                    {
                        if (GUILayout.Button(label, GUILayout.Width(160), GUILayout.Height(36)))
                            UpdateSelected(updatePackage, updateManagedServer);
                    }
                }
                finally
                {
                    GUI.backgroundColor = previous;
                }
            }

            if (blocked)
                EditorGUILayout.HelpBox("当前 UPilot 包版本过低，请先更新 UPilot 包后再更新 MCP 服务。", MessageType.Warning);
        }

        private static string BuildPrimaryUpdateLabel(bool updatePackage, bool updateManagedServer, bool mainChannel)
        {
            if (updatePackage || updateManagedServer)
                return "更新";
            return "已是最新";
        }

        private void ClearCurrentNotice()
        {
            _notice = "";
            _error = "";
            _noticeType = MessageType.Info;
        }

        private void DrawCurrentNotice()
        {
            if (!ShouldDrawCurrentNotice()) return;
            var hasError = !string.IsNullOrWhiteSpace(_error);
            var message = hasError ? "检查更新失败：" + _error : _notice;
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.HelpBox(message, hasError ? MessageType.Error : _noticeType);
                if (GUILayout.Button("×", EditorStyles.miniButton, GUILayout.Width(22), GUILayout.Height(20)))
                    ClearCurrentNotice();
            }
        }

        internal bool ShouldDrawCurrentNotice() => !string.IsNullOrWhiteSpace(_error) ||
            (!string.IsNullOrWhiteSpace(_notice) &&
             (!_operationSnapshot.IsRunning || _noticeType != MessageType.Info));

        internal static string BuildTerminalNotice(UPilotUpdateOperationStatus status)
        {
            if (status.Outcome == UPilotUpdateOutcome.Cancelled)
                return string.IsNullOrWhiteSpace(status.Message) ? "更新已取消" : status.Message;
            if (status.Outcome == UPilotUpdateOutcome.Failed || status.Phase == UPilotUpdateOperationPhase.Failed)
                return (string.IsNullOrWhiteSpace(status.Message) ? "更新失败" : status.Message) +
                       "\n请查看 Console，手动重试；服务状态以当前状态为准。";
            if (!string.IsNullOrWhiteSpace(status.Message)) return status.Message;
            return status.Outcome == UPilotUpdateOutcome.Succeeded ? "更新成功" : "更新已结束";
        }

        internal static string BuildCurrentServiceState(LifecycleSnapshot snapshot)
        {
            if (snapshot == null || snapshot.State == LifecycleState.Restoring)
                return "未知（正在恢复服务状态）";
            if (snapshot.IsReady)
                return "服务就绪";
            switch (snapshot.State)
            {
                case LifecycleState.Offline: return "未连接";
                case LifecycleState.Preparing: return snapshot.Operation?.Kind == LifecycleOperationKind.Repair ? "正在检查修复条件" : "正在准备";
                case LifecycleState.Stopping: return "正在停止";
                case LifecycleState.Launching: return "正在启动";
                case LifecycleState.Connecting: return "正在连接";
                case LifecycleState.Authenticating: return "正在验证身份";
                case LifecycleState.Synchronizing: return "正在同步";
                case LifecycleState.ApplyingUpdate: return "正在应用更新";
                case LifecycleState.WaitingForReload: return "等待更新重载";
                case LifecycleState.VerifyingUpdate: return "正在验证更新";
                case LifecycleState.Repairing: return "正在修复服务环境";
                case LifecycleState.CleaningUp: return "正在清理失败操作";
                case LifecycleState.Faulted: return "服务异常";
                default: return "未知（缺少就绪完成证据）";
            }
        }

        private void DrawReloadGuardNotice(UPilotUpdateOperationStatus status)
        {
            var guardStatus = _guardSnapshot;
            var message = UPilotUpdateService.GetReloadGuardNotice(guardStatus, compact: false);
            if (!string.IsNullOrWhiteSpace(message))
            {
                EditorGUILayout.Space(4);
                EditorGUILayout.HelpBox(
                    message,
                    guardStatus.HasFailure ? MessageType.Error : MessageType.Warning);
            }

            if (!UPilotUpdateService.ShouldShowRepairUpdateStateButton(status, guardStatus))
                return;

            EditorGUILayout.Space(4);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                var label = UPilotUpdateService.GetRepairUpdateStateButtonLabel(status, guardStatus);
                if (GUILayout.Button(label,
                    GUILayout.Width(160f), GUILayout.Height(26f)))
                    RepairUpdateState();
                if (Event.current.type == EventType.Repaint)
                    ObserveRepairButtonForTests?.Invoke(label, GUILayoutUtility.GetLastRect());
            }
        }

        private void RepairUpdateState()
        {
            try
            {
                _operationRunning = false;
                _pendingUpdateAfterPlayModeExit = false;
                _pendingUpdatePackage = false;
                _pendingUpdateManagedServer = false;
                var message = UPilotUpdateService.Instance.RepairUpdateState();
                _notice = message;
                _noticeType = MessageType.Info;
                ForwardExternalNotice(message, MessageType.Info);
                Repaint();
            }
            catch (Exception ex)
            {
                _notice = "修复更新状态失败：" + ex.Message;
                _noticeType = MessageType.Error;
                ReportUpdateWindowException(_notice, ex);
            }
        }

        private bool IsUpdateBusy()
        {
            return _pendingUpdateAfterPlayModeExit || _operationRunning || HasActiveUpdate();
        }

        private bool HasActiveUpdate()
        {
            return _operationSnapshot.IsRunning || _downloadSnapshot?.IsRunning == true;
        }

        private void DrawCopyableAddressRow()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("更新地址", EditorStyles.miniLabel, GUILayout.Width(86));
                EditorGUILayout.LabelField("查看更新清单", EditorStyles.label);
                if (GUILayout.Button("复制地址", GUILayout.Width(88)))
                {
                    EditorGUIUtility.systemCopyBuffer = UPilotServerRuntimeService.ResolveManifestUrl();
                    _notice = "更新地址已复制";
                    _noticeType = MessageType.Info;
                }
            }
        }

        private static void DrawSectionTitle(string title)
        {
            EditorGUILayout.Space(8);
            EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
        }

        private static void DrawInfoRow(string label, string value)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(label, EditorStyles.miniLabel, GUILayout.Width(86));
                EditorGUILayout.SelectableLabel(value ?? "", EditorStyles.label, GUILayout.Height(EditorGUIUtility.singleLineHeight));
            }
        }

        private static void DrawStatusAction(
            string label,
            string value,
            string buttonLabel,
            Action action,
            bool enabled)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(label, EditorStyles.miniLabel, GUILayout.Width(86));
                EditorGUILayout.LabelField(value, EditorStyles.label);
                if (!string.IsNullOrWhiteSpace(buttonLabel))
                {
                    using (new EditorGUI.DisabledScope(!enabled))
                    {
                        var buttonWidth = buttonLabel.Length > 5 ? 112f : 88f;
                        if (GUILayout.Button(buttonLabel, GUILayout.Width(buttonWidth)))
                            action?.Invoke();
                    }
                }
            }
        }

        private static void DrawSeparator()
        {
            EditorGUILayout.Space(6);
            var rect = EditorGUILayout.GetControlRect(false, 1);
            EditorGUI.DrawRect(
                rect,
                EditorGUIUtility.isProSkin
                    ? new Color(1f, 1f, 1f, 0.1f)
                    : new Color(0f, 0f, 0f, 0.14f));
        }

        private static string GetPackageRevision(PackageInfo package)
        {
            if (package == null)
                return "";
            try
            {
                var git = package.GetType().GetProperty("git", BindingFlags.Instance | BindingFlags.Public)?.GetValue(package);
                return git?.GetType().GetProperty("hash", BindingFlags.Instance | BindingFlags.Public)?.GetValue(git) as string ?? "";
            }
            catch (Exception ex)
            {
                if (!_packageRevisionReflectionErrorLogged)
                {
                    _packageRevisionReflectionErrorLogged = true;
                    ReportUpdateWindowException("读取 UPilot 包 Git revision 失败：" + ex.Message, ex);
                }
                return "";
            }
        }

        private static bool RevisionsMatch(string left, string right)
        {
            return left.StartsWith(right, StringComparison.OrdinalIgnoreCase) ||
                   right.StartsWith(left, StringComparison.OrdinalIgnoreCase);
        }

        private static string ShortCommit(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "-";
            return value.Length <= 7 ? value : value.Substring(0, 7);
        }

        private static string EmptyAsDash(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? "-" : value;
        }
    }
}
