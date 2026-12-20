// -----------------------------------------------------------------------
// upilot Editor — simplified main-window state and actions.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    internal enum UPilotMainState
    {
        SetupRequired,
        Stopped,
        CheckingStatus,
        Starting,
        Restarting,
        Stopping,
        Updating,
        Ready,
        NeedsRepair,
    }

    internal readonly struct UPilotMainSnapshot
    {
        public UPilotMainSnapshot(
            UPilotMainState state,
            string title,
            string message,
            bool bridgeActive,
            bool mcpActive)
        {
            State = state;
            Title = title;
            Message = message;
            BridgeActive = bridgeActive;
            McpActive = mcpActive;
        }

        public UPilotMainState State { get; }
        public string Title { get; }
        public string Message { get; }
        public bool BridgeActive { get; }
        public bool McpActive { get; }
        public bool AnyServiceActive => BridgeActive || McpActive;
    }

    [InitializeOnLoad]
    internal static partial class UPilotQuickStart
    {

        private static Task<string> _repairTask;
        private static string _repairRequestId = "";
        private static int _deploymentNotificationPending;
        private static bool _explicitlyStopped;
        private static Action _afterRepairStart;
        private static string PendingAttemptKey => UPilotPreferences.ProjectKey("UPilot.DirectRepair.PendingAttempt");
        private static string PendingCauseKey => UPilotPreferences.ProjectKey("UPilot.DirectRepair.PendingCause");
        private static string AutoAttemptKey => UPilotPreferences.ProjectKey("UPilot.DirectRepair.Attempted");
        private static string FailureKey => UPilotPreferences.ProjectKey("UPilot.DirectRepair.Failure");

        private static string FailureDialogKey => UPilotPreferences.ProjectKey("UPilot.DirectRepair.Dialog");

        internal static bool IsRepairing => UPilotMcpServerManager.Instance.LifecycleSnapshot.Operation is LifecycleOperationSnapshot operation &&
            operation.Kind == LifecycleOperationKind.Repair && operation.Active;
        internal static bool IsExplicitlyStopped => _explicitlyStopped;
        internal static bool LastRepairSucceeded =>
            UPilotMcpServerManager.Instance.FindServiceRequest(_repairRequestId)?.Outcome == LifecycleOutcome.Succeeded;
        internal static void SuppressAutomaticRepairForMaintenance() => EditorPrefs.SetBool(AutoAttemptKey, true);
        internal static string DiagnosticDetails => UPilotDeploymentDiagnostics.Details;

        static UPilotQuickStart()
        {
            if (UPilotBridge.IsMainEditorProcess())
            {
                var loadedVersion = UPilotDeploymentDiagnostics.Version;
                UPilotMcpServerManager.Instance.StatusChanged += NotifyDeploymentChanged;
                EditorApplication.update += ProcessDeploymentNotification;
                EditorApplication.delayCall += () =>
                {
                    RecoverRepairObservation();
                    NotifyDeploymentChanged();
                };
            }
        }

        private static void RecoverRepairObservation()
        {
            RecoverConfiguredStartObservation();
            if (IsRepairing || (_configuredStartTask != null && !_configuredStartTask.IsCompleted)) return;
            var pending = SessionState.GetString(PendingAttemptKey, "");
            if (string.IsNullOrEmpty(pending)) return;
            var requestId = SessionState.GetString(PendingRequestKey, "");
            var manager = UPilotMcpServerManager.Instance;
            var receipt = string.IsNullOrEmpty(requestId) ? null : manager.FindServiceRequest(requestId);
            if (receipt?.Outcome == LifecycleOutcome.Running) return;
            if (receipt?.Outcome == LifecycleOutcome.Succeeded)
            {
                EditorPrefs.DeleteKey(FailureKey);
                EndRequestObservation(requestId);
                return;
            }
            if (receipt?.Outcome == LifecycleOutcome.Canceled || receipt?.Outcome == LifecycleOutcome.Superseded)
            {
                EndRequestObservation(requestId);
                return;
            }
            var message = receipt != null ? "原服务操作已结束：" + receipt.Outcome + "\n" + receipt.Reason :
                SessionState.GetBool(PendingDispatchKey, false)
                    ? "原服务请求接纳结果未知；仅观察原请求，没有重放服务命令。 requestId=" + requestId
                    : "重载中断了配套文件准备；未自动继续安装、启用或重启。可检查状态后重新点击“修复运行环境”。";
            ShowRepairFailureOnce(receipt?.OperationId ?? pending, message);
            if (receipt != null || !SessionState.GetBool(PendingDispatchKey, false))
            {
                if (string.IsNullOrEmpty(requestId)) SessionState.EraseString(PendingAttemptKey);
                else EndRequestObservation(requestId);
            }
        }

        // Called only for a new Unity process, never for Domain Reload or reconnect.
        internal static void ClearPriorEditorRecoveryFailures()
        {
            EditorPrefs.DeleteKey(FailureKey);
            EditorPrefs.DeleteKey(AutoAttemptKey);
            SessionState.EraseString(PendingAttemptKey);
            SessionState.EraseString(PendingCauseKey);
            SessionState.EraseString(PendingRequestKey);
            SessionState.EraseBool(PendingDispatchKey);
        }

        // Producers may run on workers; the Editor update observes pending notifications even while disconnected.
        internal static void NotifyDeploymentChanged()
        {
            Interlocked.Exchange(ref _deploymentNotificationPending, 1);
        }

        private static void ProcessDeploymentNotification()
        {
            if (Interlocked.Exchange(ref _deploymentNotificationPending, 0) == 0) return;
            RecoverRepairObservation();
            UPilotMcpServerManager.Instance.ObserveDeploymentChange();
            ObserveDeployment();
        }

        private static void ObserveDeployment()
        {
            if (!UPilotSetupState.IsCompleted) return;
            UPilotDeploymentDiagnostics.Observe(UPilotBridge.Instance.GetStatus(), UPilotMcpServerManager.Instance.GetStatus());
        }

        public static UPilotMainSnapshot Evaluate(
            BridgeStatus bridgeStatus, McpServerStatus mcpStatus, AgentMcpConfigStatus[] agentConfigs)
            => EvaluateServiceState(bridgeStatus, mcpStatus);

        // 部署一致性与通信状态分别展示；此摘要不改变修复状态、恢复验证或命令准入。
        internal static string BuildRepairMessage(BridgeStatus bridge, McpServerStatus server, string detail, long nowUtcMs = 0)
        {
            var now = nowUtcMs > 0 ? nowUtcMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var identityMatches = UPilotHealthAssessment.HasServiceIdentity(server);
            var cacheAllowanceMs = UPilotMcpServerManager.Instance.HealthCheckIntervalMs;
            var healthFresh = server.LastSuccessfulStatusAtUtcMs > 0 &&
                              Math.Max(0, now - server.LastSuccessfulStatusAtUtcMs) <= cacheAllowanceMs + 6000;
            var serverHealthy = server.IsRunning && server.HttpPortListening && server.WsPortListening &&
                                server.StatusQueryCompleted && server.IdentityAvailable &&
                                !server.DiagnosisPending && identityMatches &&
                                server.FailureKind == McpStatusFailureKind.None && string.IsNullOrEmpty(server.ErrorMessage);
            var serverText = "待确认";
            if (server.ProcessOwnership == McpProcessOwnership.Foreign)
                serverText = "身份不符";
            else if (server.FailureKind == McpStatusFailureKind.Confirmed ||
                     (!string.IsNullOrEmpty(server.ErrorMessage) && server.FailureKind != McpStatusFailureKind.Transient))
                serverText = "状态异常";
            else if (server.FailureKind == McpStatusFailureKind.Transient || server.DiagnosisPending || !server.StatusQueryCompleted)
                serverText = "待确认";
            else if (server.StatusQueryCompleted && !server.IsRunning)
                serverText = "未运行";
            else if (server.IsRunning && (!server.HttpPortListening || !server.WsPortListening))
                serverText = "监听异常";
            else if (serverHealthy)
                serverText = "正常";

            var bridgeConnected = bridge.IsStarted && bridge.IsWsOpen && bridge.IsAuthenticated &&
                                  string.IsNullOrEmpty(bridge.AuthenticationError) &&
                                  string.IsNullOrEmpty(bridge.AuthenticationErrorCode);
            var sameSession = !string.IsNullOrEmpty(bridge.SessionId) && bridge.SessionId == server.Identity?.bridge_session_id;
            var observationMatches = server.EditorObservationAvailable && server.EditorObservationObservedAtUtcMs > 0 &&
                                     sameSession && server.EditorObservationSessionId == bridge.SessionId;
            var observationAge = Math.Max(0, now - server.EditorObservationObservedAtUtcMs);
            var heartbeatTimeoutMs = UPilotBridge.Instance.HeartbeatTimeoutMs;
            var heartbeatFresh = observationMatches && server.EditorObservationHeartbeatAgeMs >= 0 &&
                                 server.EditorObservationHeartbeatAgeMs <= heartbeatTimeoutMs &&
                                 server.EditorObservationHeartbeatAgeMs + observationAge <= cacheAllowanceMs + heartbeatTimeoutMs;
            var pumpFresh = observationMatches && server.EditorObservationPumpAgeMs >= 0 &&
                            server.EditorObservationPumpAgeMs <= UPilotCacheConfig.DefaultContextStaleMs &&
                            server.EditorObservationPumpAgeMs + observationAge <= cacheAllowanceMs + UPilotCacheConfig.DefaultContextStaleMs;
            var bridgeText = !string.IsNullOrEmpty(bridge.AuthenticationError) || !string.IsNullOrEmpty(bridge.AuthenticationErrorCode)
                ? "认证失败" : !bridge.IsStarted ? "未启动" : !bridge.IsWsOpen ? "未连接" : !bridge.IsAuthenticated
                    ? "等待认证" : !serverHealthy || !sameSession ? "已连接（服务身份待确认）"
                        : heartbeatFresh ? "已连接（心跳新鲜）" : "已连接（心跳待确认）";

            var unityText = "待确认";
            if (serverHealthy && bridgeConnected && observationMatches && observationAge <= cacheAllowanceMs + UPilotCacheConfig.DefaultContextStaleMs)
            {
                if (server.EditorObservationReason == "unity_process_exited")
                    unityText = "进程已退出";
                else if (server.EditorObservationReason == "unity_process_identity_mismatch")
                    unityText = "身份不符";
                else if (UPilotHealthAssessment.Classify(bridge, server) == UPilotHealthDisposition.WaitingLifecycle)
                    unityText = UPilotHealthAssessment.LifecycleTitle(server.EditorObservationLifecyclePhase).Substring("Unity ".Length);
                else if (server.EditorObservationStatus == "waiting_editor")
                    unityText = "UPilot 观测待更新";
                else if (server.EditorObservationStatus == "responsive" && heartbeatFresh && pumpFresh &&
                         UPilotHealthAssessment.CanVerifyRecovery(bridge, server, now))
                    unityText = "响应正常";
            }
            return $"Server：{serverText}｜Bridge：{bridgeText}｜Unity：{unityText}\n\n{detail}";
        }

        internal static UPilotMainSnapshot EvaluateServiceState(
            BridgeStatus bridgeStatus, McpServerStatus mcpStatus, LifecycleSnapshot lifecycle = null)
            => ProjectServiceLifecycle(lifecycle ?? UPilotMcpServerManager.Instance.LifecycleSnapshot,
                bridgeStatus.IsStarted, mcpStatus.IsRunning);

        public static Task<string> ConfigureAndStart(bool codex, bool claudeCode, bool cursor)
        {
            return ConfigureAndStart(codex, claudeCode, cursor, openCode: false);
        }

        public static async Task<string> ConfigureAndStart(bool codex, bool claudeCode, bool cursor, bool openCode)
        {
            if (UPilotUpdateService.Instance.IsServiceStartBlocked)
                return UPilotUpdateService.ServiceStartBlockedMessage;

            UPilotBootstrap.SuppressPendingAutomaticStartForConfiguration();
            var enabledAgentClients = UPilotAgentSetup.DefaultSetupClients();
            UPilotAgentSetup.SetEnabledAgentClients(enabledAgentClients);

            if (!EnsureAvailablePortsWhenStopped())
                return "端口配置未完成，未启动服务。";

            var result = new StringBuilder();
            result.AppendLine(UPilotAgentSetup.WriteAgentRules(overwriteExisting: false));
            result.AppendLine(UPilotAgentSetup.RegistrationSummary(UPilotAgentSetup.SyncProjectClients()));

            UPilotAgentSetup.MarkAgentRulesHandledForCurrentProject();
            await UPilotSetupState.VerifyAndMarkCompletedAsync(UPilotSetupState.CaptureSelection(enabledAgentClients));
            UPilotBootstrap.IsEnabled = true;
            result.AppendLine(await StartConfiguredServiceAsync());
            return result.ToString().TrimEnd();
        }

        public static async void Start()
        {
            try
            {
                await StartConfiguredServiceAsync();
            }
            catch (OperationCanceledException) { }
            catch (Exception) { /* StartConfiguredServiceAsync already retained and logged the original failure. */ }
        }

        public static void Stop()
        {
            if (UPilotServiceMaintenance.IsActive) return;
            _explicitlyStopped = true;
            NotifyDeploymentChanged();
            UPilotPackageUpdateLifecycle.CancelDeferredRepairForUserStop();
            var manager = UPilotMcpServerManager.Instance;
            manager.StopServer();
            manager.InvalidateStatusCache();
        }

        public static Task<string> AutoRepairAsync(AgentMcpConfigStatus[] agentConfigs, Action afterStart = null)
        {
            if (UPilotServiceMaintenance.IsActive)
            {
                _repairRequestId = "";
                return Task.FromResult("AI service maintenance is active: " + UPilotServiceMaintenance.Current.maintenanceId);
            }
            if (afterStart != null) _afterRepairStart += afterStart;
            if (_repairTask != null && !_repairTask.IsCompleted) return _repairTask;
            return BeginRepair(null);
        }

        internal static bool CanSwitchRuntime => !IsRepairing && CanApplyRuntimeSelection;

        private static bool CanApplyRuntimeSelection => RuntimeSelectionBlockReason().Length == 0;

        // Readers project existing owners; this helper owns no service or update state.
        internal sealed class RuntimeSelectionChecks
        {
            internal Func<ServiceMaintenanceRecord> ReadMaintenance = () => UPilotServiceMaintenance.Current;
            internal Func<ServiceOperationSnapshot> ReadServiceOperation = () => UPilotMcpServerManager.Instance.CurrentServiceOperation;
            internal Func<bool> IsSourceChannel = UPilotServerRuntimeService.IsSourceUpdateChannel;
            internal Func<UPilotDownloadState> ReadDownload = () => UPilotServerRuntimeService.Instance.DownloadState;
            internal Func<UPilotDownloadState, UPilotUpdateOperationStatus> ReadUpdate =
                download => UPilotUpdateService.Instance.GetOperationStatus(download);
            internal Func<bool> IsPythonBusy = () => UPilotServerRuntimeService.Instance.PythonEnvironmentState.IsRunning;
            internal Func<bool> IsCompiling = () => EditorApplication.isCompiling;
            internal Func<bool> IsUpdating = () => EditorApplication.isUpdating;
        }

        internal static string RuntimeSelectionBlockReason(RuntimeSelectionChecks checks = null)
        {
            checks ??= new RuntimeSelectionChecks();
            var maintenance = checks.ReadMaintenance();
            if (maintenance?.Active == true)
                return "正在服务维护；维护操作 ID：" + DiagnosticOperationId(maintenance.maintenanceId) + "。";
            var operation = checks.ReadServiceOperation();
            if (operation?.Active == true)
                return "正在处理服务操作；operation ID：" + DiagnosticOperationId(operation.id) + "。";
            var source = checks.IsSourceChannel();
            var download = checks.ReadDownload();
            if (!source)
            {
                var update = checks.ReadUpdate(download);
                if (update.BlocksServiceStart || update.IsRunning)
                {
                    // DownloadingService can be a projection of an independent download.
                    // Its historical update ID does not establish ownership of that download.
                    if (download.IsRunning && update.Phase == UPilotUpdateOperationPhase.DownloadingService)
                        return DownloadPreparationBlockReason;
                    return FormatUpdatePreparationBlockReason(update);
                }
            }
            if (download.IsRunning) return DownloadPreparationBlockReason;
            if (checks.IsPythonBusy()) return "正在准备 Python 环境，未继续保存、准备或提交重启。";
            if (checks.IsCompiling()) return "Unity 正在编译，未继续保存、准备或提交重启。";
            if (checks.IsUpdating()) return "Unity 正在更新资源，未继续保存、准备或提交重启。";
            return "";
        }

        private const string DownloadPreparationBlockReason =
            "当前服务文件正在下载 Server，未提交服务启动或重启；请等待下载完成后重试。";

        private static string DiagnosticOperationId(string value) =>
            !string.IsNullOrEmpty(value) && value.Length <= 64 &&
            value.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c == '-' || c == '_')
                ? value : "未提供";

        internal static string GetUpdatePreparationBlockReason(bool serviceStartOnly = false)
        {
            if (UPilotServerRuntimeService.IsSourceUpdateChannel()) return "";
            var download = UPilotServerRuntimeService.Instance.DownloadState;
            var status = UPilotUpdateService.Instance.GetOperationStatus(download);
            if (!status.BlocksServiceStart && (serviceStartOnly || !status.IsRunning)) return "";
            return FormatUpdatePreparationBlockReason(status);
        }

        internal static string FormatUpdatePreparationBlockReason(UPilotUpdateOperationStatus status) =>
            status.Phase == UPilotUpdateOperationPhase.DownloadingService
            ? DownloadPreparationBlockReason
            : $"当前正在包更新，未提交服务启动或重启。阶段：{status.Phase}；" +
            $"更新操作 ID：{DiagnosticOperationId(status.OperationId)}。请等待更新完成，或在 UPilot → 更新中心点击“取消更新并解除保护”，" +
            "待包解析和脚本重载完成后再发起服务操作。";

        private static void ValidateRuntimeSelectionAvailability()
        {
            var reason = RuntimeSelectionBlockReason();
            if (reason.Length != 0) throw new InvalidOperationException(reason);
        }

        internal static Task<string> ApplyRuntimeAndRestartAsync(UPilotServerRuntimeMode mode, string path)
        {
            if (IsRepairing) throw new InvalidOperationException("UPilot 正在修复，请完成后再切换。");
            ValidateRuntimeSelectionAvailability();
            return BeginRepair(requestId => UPilotMcpServerManager.Instance.RepairWithRuntime(mode, path, requestId));
        }

        private static Task<string> BeginRepair(Func<string, LifecycleAdmission> request)
        {
            _explicitlyStopped = false;
            _repairTask = ObserveRepairAsync(request);
            NotifyDeploymentChanged();
            return _repairTask;
        }

        // UI request/observation only. The Manager owns all inspection, installation, Stop and Launch.
        private static async Task<string> ObserveRepairAsync(Func<string, LifecycleAdmission> request)
        {
            var requestId = "repair-" + Guid.NewGuid().ToString("N");
            _repairRequestId = requestId;
            var manager = UPilotMcpServerManager.Instance;
            var dispatchAttempted = false;
            var rejected = false;
            BeginRequestObservation(requestId);
            try
            {
                MarkRequestDispatchAttempted(requestId);
                dispatchAttempted = true;
                var admission = request == null ? manager.Repair(requestId) : request(requestId);
                if (!admission.Accepted)
                {
                    rejected = true;
                    throw new InvalidOperationException("修复请求未接纳：" + admission.Reason);
                }
                SessionState.SetString(PendingAttemptKey, admission.OperationId);
                await ObserveServiceRequestAsync(requestId, admission.OperationId, manager.FindServiceRequest);
                EditorPrefs.DeleteKey(FailureKey);
                EditorPrefs.DeleteKey(AutoAttemptKey);
                var callbacks = _afterRepairStart;
                _afterRepairStart = null;
                if (callbacks != null) foreach (Action callback in callbacks.GetInvocationList())
                    try { callback(); }
                    catch (Exception error) { Logger.ReportFailure("SETUP", "修复成功后的界面回调失败", error); }
                return "UPilot 修复完成，进程身份、认证和 bootstrap 回执均已验证。";
            }
            catch (Exception error)
            {
                var receipt = manager.FindServiceRequest(requestId);
                if (receipt?.Outcome == LifecycleOutcome.Canceled || receipt?.Outcome == LifecycleOutcome.Superseded)
                    return "本次修复已取消或被其他服务操作替代；未重新派发修复。";
                Logger.ReportFailure("SETUP", "UPilot 修复未完成 requestId=" + requestId,
                    error, scope: "repair|" + requestId, terminal: true);
                var failure = "修复未完成：" + error.Message + "\n原修复请求 ID：" + requestId;
                if (dispatchAttempted && !rejected && receipt == null)
                    failure += "\n接纳结果未确认；仅查询原请求，不重复派发。";
                var snapshot = manager.LifecycleSnapshot;
                ShowRepairFailureOnce(receipt?.OperationId ?? requestId, failure, preflightDiagnosis:
                    "请求：" + requestId + "\n操作：" + (receipt?.OperationId ?? "接纳未确认") +
                    "\n结果：" + (receipt?.Outcome.ToString() ?? "未知") +
                    (snapshot.Operation?.Id == receipt?.OperationId ? "\nFSM：" + snapshot.State : ""));
                return failure;
            }
            finally
            {
                _afterRepairStart = null;
                if (!dispatchAttempted || rejected || manager.FindServiceRequest(requestId) != null)
                    EndRequestObservation(requestId);
                NotifyDeploymentChanged();
            }
        }

        internal static void ShowRepairFailureOnce(string attemptId, string failure,
            Action<string> openSetup = null, Action<string, string> showDialog = null,
            UPilotServerRestartRecord diagnosticRecord = null, string preflightDiagnosis = null)
        {
            if (EditorPrefs.GetString(FailureDialogKey, "") == attemptId) return;
            EditorPrefs.SetString(FailureDialogKey, attemptId);
            EditorPrefs.SetString(FailureKey, failure);
            EditorPrefs.SetBool(AutoAttemptKey, true);
            var repair = UPilotMcpServerManager.Instance.GetOperationResult(attemptId);
            if (preflightDiagnosis == null && repair?.Request?.Kind == LifecycleOperationKind.Repair)
                preflightDiagnosis = "修复操作：" + repair.OperationId + "\n原请求：" + repair.Request.RequestId +
                    "\n结果：" + repair.Outcome + "\n原因：" + repair.Reason + "\n原单调期限：" + repair.DeadlineMs;
            var record = diagnosticRecord ?? UPilotServerRestartDiagnostics.Current;
            var diagnosis = record != null && record.operationId == attemptId
                ? UPilotRestartDiagnosticView.Full(record)
                : preflightDiagnosis ?? "失败时间：" + UPilotRestartDiagnosticView.Time(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) +
                  "\n尝试 ID：" + attemptId + "（尚无对应重启 operation ID）" +
                  "\n最后通过的验证门：未知；首个未通过的验证门：未知；status probe：未采集" +
                  "\n重启诊断记录与此次尝试不匹配；请打开高级设置核对 operation ID。";
            // Persist diagnostics before any optional display callback. Recovery stays in the current window.
            Logger.LogError("SERVICE", "[UPilot] 服务修复未完成\n" + failure + "\n\n" + diagnosis);
            showDialog?.Invoke("UPilot 修复未完成", failure + "\n\n" + diagnosis +
                "\n请在原窗口查看原因并明确重试；安装向导仅作为手动配置入口。" +
                "\n服务身份、Bridge 认证和 bootstrap 回执均验证通过后才算连接完成。" +
                "\n失败不会自动重放停启或被中断的任务。");
        }


        private static bool EnsureAvailablePortsWhenStopped()
        {
            try
            {
                var bridge = UPilotBridge.Instance;
                var status = UPilotMcpServerManager.Instance.GetStatus();
                if (status.ProcessOwnership == McpProcessOwnership.CurrentUPilot)
                    return UPilotPortRegistration.TrySyncCurrent();
                if (UPilotPortAllocator.IsPortAvailable(bridge.WsPort) &&
                    UPilotPortAllocator.IsPortAvailable(bridge.HttpPort) &&
                    bridge.WsPort != bridge.HttpPort)
                    return UPilotPortRegistration.TrySyncCurrent();

                var pair = UPilotPortAllocator.FindAvailablePair(bridge.WsPort, bridge.HttpPort);
                if (!EditorUtility.DisplayDialog("修改当前工程端口？",
                        $"当前端口不可绑定。将工程配置改为 WS {pair.wsPort} / HTTP {pair.httpPort}。",
                        "修改端口", "取消"))
                    return false;
                bridge.SetProjectEndpoints(UPilotBridge.DefaultWsHost, pair.wsPort, pair.httpPort);
                return true;
            }
            catch (Exception ex) { Logger.ReportFailure("SERVICE", "[UPilotPorts] 配置启动端口失败：", ex); return false; }
        }
    }
}
