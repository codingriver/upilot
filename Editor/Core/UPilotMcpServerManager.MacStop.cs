// SPDX-License-Identifier: MIT
#if UNITY_EDITOR_OSX
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        [Serializable]
        private sealed class MacStopRequest
        {
            public string operationId, expectedServerInstanceId, expectedServerLifecycleId, projectPath;
            public long deadlineAtUtcMs;
        }

        private async Task ExecuteMacStopAsync(LifecycleLease lease, bool cleanup, LifecycleAction action)
        {
            var scope = GetCleanupStopScope();
            if (_stopAction?.operationId != lease.OperationId)
            {
                if (_stopAction?.dispatched == true && !_stopAction.completed)
                    throw new InvalidOperationException("原停止动作尚未确认，未重复派发。");
                var budget = CaptureLifecycleProbeBudget(lease);
                var launch = _launchState?.Snapshot();
                if (launch != null && (launch.spec == null || !SameProjectPath(launch.spec.projectPath, scope.ProjectPath) ||
                    launch.spec.httpPort != scope.HttpPort || launch.spec.wsPort != scope.WsPort))
                    throw new InvalidOperationException("macOS 受管启动回执与冻结端点不符。");
                if (_maintenanceExpectedProcessId > 0 && (launch == null || launch.servicePid != _maintenanceExpectedProcessId ||
                    launch.serviceCreatedAt != _maintenanceExpectedCreatedAt))
                    throw new InvalidOperationException("维护目标与受管进程的原始创建身份不符。");
                if (_frozenStopEndpoint?.inspectedOnly == true)
                {
                    var selected = _frozenStopEndpoint.selectedTargets;
                    if (launch == null || selected?.Length != 1 || selected[0]?.IsValid != true ||
                        selected[0].processId != launch.servicePid || selected[0].createdAtTicks != launch.serviceCreatedAt ||
                        !SameProjectPath(selected[0].entryPath, launch.spec.expectedEntry) ||
                        !launch.spec.serviceExecutablePaths.Any(path => SameProjectPath(path, selected[0].executablePath)))
                        throw new InvalidOperationException("macOS 仅可认证停止本 Editor 启动并核实身份的选中服务。");
                }
                var receipt = new StopActionReceipt {
                    macAuthenticatedStop = true, operationId = lease.OperationId, projectPath = scope.ProjectPath,
                    httpPort = scope.HttpPort, wsPort = scope.WsPort, cleanup = cleanup,
                    serverInstanceId = launch?.instanceId ?? "", serverLifecycleId = launch?.serverLifecycleId ?? ""
                };
                // Managed Mac Python and onedir execute the worker directly. Never silently
                // drop a second process identity if that launch contract changes.
                if (launch != null)
                {
                    if (launch.launcherPid <= 0 || launch.launcherCreatedAt <= 0 ||
                        (launch.servicePid != 0 && (launch.servicePid != launch.launcherPid ||
                        launch.serviceCreatedAt != launch.launcherCreatedAt)))
                        throw new InvalidOperationException("macOS 受管启动记录缺少一致的单 worker 身份。");
                    receipt.processIds = new[] { launch.launcherPid };
                    receipt.createdAtTicks = new[] { launch.launcherCreatedAt };
                }
                else if (_trackedProcessId.HasValue || _trackedProcess != null)
                    throw new InvalidOperationException("此 Editor 没有原服务的受管启动回执，请先退出该服务。");

                var needsRequest = await Task.Run(() => PrepareMacStop(receipt, launch, budget));
                if (_suspending || !CanDispatch(lease)) return;
                var token = needsRequest ? MacServerControlCredential.Get(launch.controlKey) : null;
                if (needsRequest && string.IsNullOrEmpty(token))
                    throw new InvalidOperationException("本 Editor 缺少原服务控制凭据，请先退出该服务。");
                var body = needsRequest ? Encoding.UTF8.GetBytes(JsonUtility.ToJson(new MacStopRequest {
                    operationId = receipt.operationId, expectedServerInstanceId = receipt.serverInstanceId,
                    expectedServerLifecycleId = receipt.serverLifecycleId, projectPath = launch.controlProjectPath,
                    deadlineAtUtcMs = budget.DiagnosticDeadlineUtcMs
                })) : null;
                if (!_machine.TryMarkDispatched(lease, action))
                    throw new InvalidOperationException("原停止已派发或结果未知。");
                receipt.dispatched = true;
                if (needsRequest) receipt.attempted = new[] { launch.servicePid };
                _stopAction = receipt;
                PersistLifecycle();
                if (needsRequest && !_suspending && CanDispatch(lease))
                {
                    // Persisted before the only transmission. HTTP acceptance is not exit evidence.
                    try { await MacServerStopControl.SendAsync(receipt.httpPort, body, token, budget); }
                    catch (Exception error) when (error is HttpRequestException || error is IOException ||
                        error is OperationCanceledException)
                    {
                        Logger.LifecycleFailure("mac_stop_ack_unknown",
                            "macOS 自停响应未知，继续观察原进程和端口。", error, scope: lease.OperationId);
                    }
                }
            }
            if (_suspending || !CanDispatch(lease)) return;
            var current = _stopAction;
            await ObserveMacStopAsync(current);
            if (_suspending || !CanDispatch(lease)) return;
            if (current.exited && current.portsReleased)
            {
                current.completed = true;
                PersistLifecycle();
                ReleaseProcessReceipts();
                _machine.Signal(lease, cleanup ? LifecycleSignal.CleanupCompleted : LifecycleSignal.StopCompleted);
                Logger.Lifecycle("server_stop_verified", $"operationId={lease.OperationId} cleanup={cleanup} processesExited=true portsReleased=true");
            }
            else _nextEffectAt = LifecycleNow + 250;
        }

        private static bool PrepareMacStop(StopActionReceipt receipt, ServerLaunchState launch, MonotonicProbeBudget budget)
        {
            budget.ThrowIfExpired("macOS 停止准备超过原期限。");
            var original = launch == null ? default : DarwinProcessEvidence.ReadCreationIdentity(launch.launcherPid);
            if (original.alive && original.createdAt == launch.launcherCreatedAt)
            {
                if (!launch.verified || launch.servicePid != original.pid || string.IsNullOrEmpty(launch.instanceId) ||
                    string.IsNullOrEmpty(launch.serverLifecycleId) || string.IsNullOrEmpty(launch.controlProjectPath) || string.IsNullOrEmpty(launch.controlKey))
                    throw new InvalidOperationException("原服务尚无已核实的受管实例身份，无法认证停机。");
                try
                {
                    var current = DarwinProcessEvidence.ReadIdentity(original.pid);
                    if (current.alive && current.createdAt == original.createdAt)
                    {
                        VerifyMacServerProcess(launch.spec, current, budget);
                        return true;
                    }
                }
                catch (Exception) when (OriginalMacProcessGone(original.pid, original.createdAt))
                {
                    // The worker exited during the compound path/argv/port read. No POST
                    // was sent; continue only with fresh exit and port-release evidence.
                }
            }
            if (!MacServerStopControl.EndpointsReleased(receipt.httpPort, receipt.wsPort))
                throw new InvalidOperationException("无法确认端口释放且无匹配的受管进程，未向该端点发送停止请求。");
            return false;
        }

        private static bool OriginalMacProcessGone(int pid, long createdAt)
        {
            var observation = DarwinProcessEvidence.ReadCreationIdentity(pid);
            return !observation.alive || observation.createdAt != createdAt;
        }

        private static void ValidateMacStopReceipt(StopActionReceipt receipt)
        {
            if (!receipt.macAuthenticatedStop || !receipt.dispatched || receipt.processIds == null || receipt.createdAtTicks == null ||
                receipt.processIds.Length != receipt.createdAtTicks.Length || receipt.processIds.Length > 1 ||
                receipt.processIds.Any(pid => pid <= 0) || receipt.createdAtTicks.Any(ticks => ticks <= 0) ||
                !EmptyArray(receipt.handles) || receipt.handlesTransferred ||
                (receipt.processIds.Length == 0 && (!string.IsNullOrEmpty(receipt.serverInstanceId) ||
                !string.IsNullOrEmpty(receipt.serverLifecycleId))) ||
                (!EmptyArray(receipt.attempted) && (receipt.attempted.Length != 1 || !receipt.attempted.SequenceEqual(receipt.processIds) ||
                string.IsNullOrEmpty(receipt.serverInstanceId) || string.IsNullOrEmpty(receipt.serverLifecycleId))))
                throw new InvalidOperationException("持久化的 macOS 停止回执身份不完整；未重放停止。");
        }

        private static async Task ObserveMacStopAsync(StopActionReceipt receipt)
        {
            ValidateMacStopReceipt(receipt);
            var observation = await Task.Run(() => {
                var exited = receipt.processIds.Length == 0 || OriginalMacProcessGone(receipt.processIds[0], receipt.createdAtTicks[0]);
                return (exited, released: MacServerStopControl.EndpointsReleased(receipt.httpPort, receipt.wsPort));
            });
            receipt.exited = observation.exited;
            receipt.portsReleased = observation.released;
        }

        private async Task ObserveRestoredMacStopAsync(LifecycleLease lease, StopActionReceipt receipt)
        {
            if (receipt.operationId != lease.OperationId || !SameProjectPath(receipt.projectPath, CurrentProjectRoot))
                throw new InvalidOperationException("恢复后的 macOS 停止回执与原操作不符。");
            var scope = GetCleanupStopScope();
            if (scope.HttpPort != receipt.httpPort || scope.WsPort != receipt.wsPort)
                throw new InvalidOperationException("恢复后的 macOS 停止端点与原操作不符。");
            await ObserveMacStopAsync(receipt);
            if (_suspending || !_machine.IsCurrent(lease) || !receipt.exited || !receipt.portsReleased) return;
            if (!_machine.AcknowledgeEffect(lease, receipt.operationId, receipt.cleanup ? LifecycleAction.Cleanup : LifecycleAction.Stop)) return;
            receipt.completed = true;
            ReleaseProcessReceipts();
            PersistLifecycle();
        }

    }
}
#endif
