// SPDX-License-Identifier: MIT
using System;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;

namespace CodingRiver.UPilot
{
    internal static partial class UPilotQuickStart
    {
        private static Task<string> _configuredStartTask;
        private static Task<string> _manualRestartTask;
        internal static bool IsManualRestartInProgress => _manualRestartTask?.IsCompleted == false;
        private static string StartRequestKey => UPilotPreferences.ProjectKey("UPilot.ConfiguredStart.PendingRequest");
        private static string PendingRequestKey => UPilotPreferences.ProjectKey("UPilot.DirectRepair.PendingRequest");
        private static string PendingDispatchKey => UPilotPreferences.ProjectKey("UPilot.DirectRepair.DispatchAttempted");
        internal static string PreparationProgress
        {
            get
            {
                var snapshot = UPilotMcpServerManager.Instance.LifecycleSnapshot;
                return snapshot.Operation?.Kind == LifecycleOperationKind.Repair && snapshot.Operation.Active
                    ? ProjectServiceLifecycle(snapshot).Title : "";
            }
        }
        internal static string PreparationFailure => EditorPrefs.GetString(FailureKey, "");

        // A projection only: observations, configuration and installation tasks cannot advance this state.
        internal static UPilotMainSnapshot ProjectServiceLifecycle(LifecycleSnapshot snapshot,
            bool bridgeActive = false, bool serverActive = false)
        {
            var state = snapshot?.State ?? LifecycleState.Restoring;
            var operation = snapshot?.Operation;
            var reason = operation?.Reason ?? "";
            var correlation = operation == null ? "" : "\n操作：" + operation.Id;
            UPilotMainSnapshot View(UPilotMainState view, string title, string message) =>
                new UPilotMainSnapshot(view, title, message + "\nFSM：" + state + correlation, bridgeActive, serverActive);
            switch (state)
            {
                case LifecycleState.Restoring:
                    return View(UPilotMainState.CheckingStatus, "正在恢复服务记录", "正在核验原操作与副作用记录，尚未接纳新的服务操作。");
                case LifecycleState.WaitingForEditor:
                    return View(UPilotMainState.CheckingStatus, "等待编辑器恢复", snapshot.ResumeExistingAfterEditor
                        ? "编译或重载尚未结束；原服务事务及其总期限继续保留。"
                        : "编译或重载打断了连接；恢复后将以新请求和完整连接预算重新连接。");
                case LifecycleState.Preparing:
                    if (operation?.Kind == LifecycleOperationKind.Repair)
                        return View(UPilotMainState.CheckingStatus, "正在检查修复条件", "Manager 已接纳修复，正在验证原包、配置和停止条件。");
                    return View(operation?.Kind == LifecycleOperationKind.Restart ? UPilotMainState.Restarting : UPilotMainState.Starting,
                        "正在准备服务操作", "Manager 已接纳请求，正在冻结该操作的连接或启动参数。");
                case LifecycleState.Stopping:
                    return View(UPilotMainState.Stopping, "正在停止服务", "正在确认目标进程退出和端口释放。");
                case LifecycleState.Repairing:
                    var pendingRepair = Array.Exists(snapshot.Effects, effect => effect.OperationId == operation?.Id &&
                        effect.Action == LifecycleAction.RepairRuntime && !effect.Completed);
                    return View(UPilotMainState.CheckingStatus, "正在修复服务环境", pendingRepair
                        ? "修复动作已派发，正在等待原动作的验证结果；重载后结果未知时不会重复安装，原期限保持不变。"
                        : "停止已确认，正在准备并验证本次修复的 Server 文件和运行环境。");
                case LifecycleState.Launching:
                    return View(UPilotMainState.Starting, "正在启动进程", "Manager 按原操作派发一次启动。");
                case LifecycleState.Connecting:
                    return View(UPilotMainState.CheckingStatus, "正在连接 Bridge", "正在建立原操作的 Bridge 连接。");
                case LifecycleState.Authenticating:
                    return View(UPilotMainState.CheckingStatus, "正在验证身份", "正在验证项目身份和完整发布版本。");
                case LifecycleState.Synchronizing:
                    return View(UPilotMainState.CheckingStatus, "正在同步连接", "正在验证并持久化匹配的 bootstrap 回执。");
                case LifecycleState.ApplyingUpdate:
                    return View(UPilotMainState.CheckingStatus, "正在应用更新", "旧服务停止已确认，正在应用本次更新的目标文件或包。");
                case LifecycleState.WaitingForReload:
                    return View(UPilotMainState.CheckingStatus, "等待更新重载", "包更新已派发，正在等待新 Domain 加载目标包，保留原操作及期限。");
                case LifecycleState.VerifyingUpdate:
                    return View(UPilotMainState.CheckingStatus, "正在验证更新", "bootstrap 已完成，正在核实加载包与运行中 Server 的目标版本。");
                case LifecycleState.CleaningUp:
                    return View(UPilotMainState.Stopping, "正在清理失败操作", "正在核实授权进程退出与端口释放，原操作仍为失败。");
                case LifecycleState.Ready:
                    return snapshot.IsReady
                        ? View(UPilotMainState.Ready, "已就绪", "Manager 已确认当前连接的身份、认证和 bootstrap 回执。")
                        : View(UPilotMainState.CheckingStatus, "服务结果待确认", "权威快照缺少成功结果；不能认定已就绪。");
                case LifecycleState.Faulted:
                    return View(UPilotMainState.NeedsRepair, operation?.Outcome == LifecycleOutcome.TimedOut ? "服务操作超时" : "服务操作失败",
                        reason + (snapshot.HasPendingEffects
                            ? "\n原动作仍有未确认的副作用，新的修复不能绕过；请查看原操作回执和 Console 日志。"
                            : "\n可检查原因后点击“修复运行环境”；本次失败不会自动重放停启。"));
                case LifecycleState.Offline:
                    if (operation?.Kind == LifecycleOperationKind.Update && operation.Outcome == LifecycleOutcome.Succeeded)
                        return View(UPilotMainState.Stopped, "更新已完成，服务保持停止", "目标更新已核实；本次更新没有请求启动服务。");
                    if (operation?.Outcome == LifecycleOutcome.Canceled)
                        return View(UPilotMainState.Stopped, "服务操作已取消", reason + "\n当前未连接，进程是否退出需查看原动作证据。");
                    if (operation?.Outcome == LifecycleOutcome.Superseded)
                        return View(UPilotMainState.Stopped, "原操作已被替代", reason + "\n当前未连接，请查看接替操作的原回执。");
                    if (operation?.Outcome == LifecycleOutcome.Succeeded && operation.Kind == LifecycleOperationKind.Stop)
                        return View(UPilotMainState.Stopped, "UPilot 已停止", "Manager 已确认目标进程退出及端口释放。");
                    if (operation?.Outcome == LifecycleOutcome.Succeeded && operation.Kind == LifecycleOperationKind.Disconnect)
                        return View(UPilotMainState.Stopped, "连接已关闭", "本次仅断开连接，未派发 Server 停止。");
                    return View(UPilotMainState.Stopped, "当前未连接", "尚无已验证的连接；进程观测在诊断详情中展示。");
                default:
                    return View(UPilotMainState.CheckingStatus, "服务状态未知", "无法识别权威状态，未推断启动、停止或成功。");
            }
        }

        internal static Task<string> StartConfiguredServiceAsync(Action<string, string> onAccepted = null)
        {
            if (_configuredStartTask != null && !_configuredStartTask.IsCompleted) return _configuredStartTask;
            return _configuredStartTask = StartConfiguredServiceCoreAsync(onAccepted);
        }

        internal static Task<string> RestartAsync(bool emergency = false)
        {
            if (IsManualRestartInProgress) return _manualRestartTask;
            return _manualRestartTask = RestartCoreAsync(emergency);
        }

        private static async Task<string> RestartCoreAsync(bool emergency)
        {
            if (UPilotUpdateService.Instance.IsServiceStartBlocked)
                throw new InvalidOperationException(UPilotUpdateService.ServiceStartBlockedMessage);
            var updateBlockReason = GetUpdatePreparationBlockReason(serviceStartOnly: true);
            if (!string.IsNullOrEmpty(updateBlockReason)) throw new InvalidOperationException(updateBlockReason);
            if (UPilotServiceMaintenance.IsActive)
                throw new InvalidOperationException("当前服务维护尚未完成，请查看原请求结果。");
            try
            {
                if (emergency)
                {
                    var request = UPilotServiceMaintenance.HardStopFromSettings();
                    _explicitlyStopped = false;
                    while (true)
                    {
                        var record = UPilotServiceMaintenance.Current;
                        if (record?.maintenanceId != request.maintenanceId)
                            throw new InvalidOperationException("原硬重启回执不可用，请查看维护记录。");
                        if (record.status == "succeeded") break;
                        if (!record.Active)
                            throw new InvalidOperationException("硬重启未完成：" + record.error);
                        await Task.Delay(100);
                    }
                }
                else
                {
                    await RestartAndObserveAsync(UPilotMcpServerManager.Instance, () => _explicitlyStopped = false);
                }
                return "UPilot 硬重启完成，Server 和 Bridge 已就绪。";
            }
            finally { NotifyDeploymentChanged(); }
        }

        internal static async Task<LifecycleRequestReceipt> RestartAndObserveAsync(UPilotMcpServerManager manager,
            Action onAccepted = null, Func<Task> waitForChange = null)
        {
            var requestId = "manual-hard-restart-" + Guid.NewGuid().ToString("N");
            var admission = manager.Restart(requestId);
            if (!admission.Accepted)
                throw new InvalidOperationException("硬重启请求未接纳：" + admission.Reason);
            onAccepted?.Invoke();
            return await ObserveServiceRequestAsync(requestId, admission.OperationId, manager.FindServiceRequest,
                waitForChange: waitForChange);
        }

        private static async Task<string> StartConfiguredServiceCoreAsync(Action<string, string> onAccepted)
        {
            var manager = UPilotMcpServerManager.Instance;
            var requestId = "configured-start-" + Guid.NewGuid().ToString("N");
            var dispatchAttempted = false;
            var rejected = false;
            _explicitlyStopped = false;
            try
            {
                if (!UPilotSetupState.IsCompleted)
                    throw new InvalidOperationException("请先完成配置保存和验证。");
                var updateBlockReason = GetUpdatePreparationBlockReason(serviceStartOnly: true);
                if (!string.IsNullOrEmpty(updateBlockReason)) throw new InvalidOperationException(updateBlockReason);
                if (UPilotServiceMaintenance.IsActive)
                    throw new InvalidOperationException("当前服务维护尚未完成，未提交服务启动。");
                var context = manager.CapturePreparedServiceContext();
                BeginRequestObservation(requestId);
                await UPilotSetupState.VerifyServiceConfigurationAsync();
                if (_explicitlyStopped || UPilotServiceMaintenance.IsActive)
                    throw new OperationCanceledException("启动准备已取消或被维护替代，未提交服务命令。");
                updateBlockReason = GetUpdatePreparationBlockReason(serviceStartOnly: true);
                if (!string.IsNullOrEmpty(updateBlockReason)) throw new InvalidOperationException(updateBlockReason);
                manager.ValidatePreparedServiceContext(context);
                MarkRequestDispatchAttempted(requestId);
                dispatchAttempted = true;
                var admission = manager.Start(requestId);
                if (!admission.Accepted)
                {
                    rejected = true;
                    throw new InvalidOperationException("启动未接纳：" + admission.Reason);
                }
                SessionState.SetString(ObservationKey(requestId, "PendingAttempt"), admission.OperationId);
                onAccepted?.Invoke(requestId, admission.OperationId);
                await ObserveServiceRequestAsync(requestId, admission.OperationId, manager.FindServiceRequest);
                return "配置已保存，UPilot 服务已就绪。";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                Logger.ReportFailure("SETUP", "配置已保存，服务启动未完成 requestId=" + requestId,
                    error, scope: "configured-start|" + requestId, terminal: true);
                throw;
            }
            finally
            {
                if (!dispatchAttempted || rejected || manager.FindServiceRequest(requestId) != null)
                    EndRequestObservation(requestId);
                NotifyDeploymentChanged();
            }
        }

        // This observer never dispatches a command, changes a deadline or commits a lifecycle result.
        internal static async Task<LifecycleRequestReceipt> ObserveServiceRequestAsync(string requestId,
            string operationId, Func<string, LifecycleRequestReceipt> findRequest,
            Action<LifecycleRequestReceipt> progress = null, Func<Task> waitForChange = null)
        {
            while (true)
            {
                var receipt = findRequest(requestId);
                if (receipt?.Request?.RequestId != requestId || receipt.OperationId != operationId)
                    throw new InvalidOperationException("原服务请求回执不可用；没有重放服务命令。 requestId=" + requestId);
                progress?.Invoke(receipt);
                if (receipt.Outcome == LifecycleOutcome.Succeeded) return receipt;
                if (receipt.Outcome == LifecycleOutcome.Canceled)
                    throw new OperationCanceledException("原服务操作已取消：" + receipt.Reason);
                if (receipt.Outcome != LifecycleOutcome.Running)
                    throw new InvalidOperationException("原服务操作已结束：" + receipt.Outcome + "\n" + receipt.Reason);
                await (waitForChange == null ? Task.Delay(100) : waitForChange());
            }
        }

        private static void BeginRequestObservation(string requestId)
        {
            SessionState.SetString(ObservationKey(requestId, "PendingRequest"), requestId);
            SessionState.SetString(ObservationKey(requestId, "PendingAttempt"), requestId);
            SessionState.SetBool(ObservationKey(requestId, "DispatchAttempted"), false);
        }

        private static void MarkRequestDispatchAttempted(string requestId)
        {
            if (SessionState.GetString(ObservationKey(requestId, "PendingRequest"), "") != requestId)
                throw new InvalidOperationException("请求观察身份已变化，未提交服务命令。");
            SessionState.SetBool(ObservationKey(requestId, "DispatchAttempted"), true);
        }

        private static void EndRequestObservation(string requestId)
        {
            if (SessionState.GetString(ObservationKey(requestId, "PendingRequest"), "") != requestId) return;
            SessionState.EraseString(ObservationKey(requestId, "PendingRequest"));
            SessionState.EraseString(ObservationKey(requestId, "PendingAttempt"));
            SessionState.EraseString(ObservationKey(requestId, "PendingCause"));
            SessionState.EraseBool(ObservationKey(requestId, "DispatchAttempted"));
        }

        private static string ObservationKey(string requestId, string suffix) => UPilotPreferences.ProjectKey(
            (requestId.StartsWith("configured-start-", StringComparison.Ordinal) ? "UPilot.ConfiguredStart." : "UPilot.DirectRepair.") + suffix);

        internal static event Action<LifecycleSnapshot> ConfiguredStartRecovered;

        private static void RecoverConfiguredStartObservation()
        {
            if (_configuredStartTask != null && !_configuredStartTask.IsCompleted) return;
            var requestId = SessionState.GetString(StartRequestKey, "");
            if (string.IsNullOrEmpty(requestId) && ConfiguredStartRecovered == null) return;
            var snapshot = UPilotMcpServerManager.Instance.LifecycleSnapshot;
            if (snapshot.State == LifecycleState.Restoring) return;
            // A window can enable before or after the SessionState entry is consumed.
            try { ConfiguredStartRecovered?.Invoke(snapshot); }
            catch (Exception error) { Logger.ReportFailure("SETUP", "恢复配置窗口失败", error); }
            if (string.IsNullOrEmpty(requestId)) return;
            var receipt = Array.Find(snapshot.Requests, item => item.Request?.RequestId == requestId);
            if (receipt?.Outcome == LifecycleOutcome.Running) return;
            if (receipt == null || receipt.Outcome == LifecycleOutcome.Failed || receipt.Outcome == LifecycleOutcome.TimedOut)
                ShowRepairFailureOnce(receipt?.OperationId ?? requestId,
                    "配置完成标记已保留；原启动" + (receipt == null ? "结果未确认" : "失败：" + receipt.Reason) +
                    "。没有重新派发启动。 requestId=" + requestId);
            if (receipt != null || !SessionState.GetBool(ObservationKey(requestId, "DispatchAttempted"), false))
                EndRequestObservation(requestId);
        }
    }
}
