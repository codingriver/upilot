// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        // Cancellation resources of the current executor, never an independently writable phase.
        private CancellationTokenSource _repairCancellation;
        private string _repairExecutorOperationId;
        internal Func<Task> RepairConfigurationVerificationOverride;
        internal Action<LifecycleRepairSpec, string> RepairContextValidationOverride;
        internal Func<LifecycleRepairSpec, Action, CancellationToken, Task> RepairRuntimePreparationOverride;

        public LifecycleAdmission Repair(string requestId = null) => RequestRepair(requestId, "", "");

        internal LifecycleAdmission RepairWithRuntime(UPilotServerRuntimeMode mode, string path, string requestId)
        {
            if (mode != UPilotServerRuntimeMode.Python && mode != UPilotServerRuntimeMode.StandaloneExe)
                throw new ArgumentOutOfRangeException(nameof(mode));
            return RequestRepair(requestId, mode == UPilotServerRuntimeMode.Python ? "python" : "exe", (path ?? "").Trim());
        }

        private LifecycleAdmission RequestRepair(string requestId, string selectedMode, string selectedPath)
        {
            EnsureInitialServiceRecovery();
            var original = FindServiceRequest(requestId);
            if (original != null)
            {
                if (original.Request.Kind != LifecycleOperationKind.Repair || original.Request.Repair?.SelectedMode != selectedMode ||
                    original.Request.Repair.SelectedPath != selectedPath)
                    throw new InvalidOperationException("修复请求身份与原接纳参数冲突。");
                return RequestLifecycle(LifecycleOperationKind.Repair, original.Request.Origin, requestId,
                    original.Request.TimeoutMs, repair: original.Request.Repair);
            }
            // Capture inputs only. The accepted Preparing state performs inspection under the owner deadline.
            var spec = new LifecycleRepairSpec {
                PackageContext = UPilotServerRuntimeService.ReadBridgePackageContext(),
                PackageVersion = UPilotServerRuntimeService.ReadBridgePackageVersion(),
                RuntimeContext = JsonUtility.ToJson(UPilotProjectConfig.Current.runtime),
                SelectedMode = selectedMode, SelectedPath = selectedPath, HttpPort = HttpPort, WsPort = WsPort
            };
            return RequestLifecycle(LifecycleOperationKind.Repair, LifecycleOrigin.User, requestId, repair: spec);
        }

        private void ValidateRepairContext(LifecycleLease lease, LifecycleRepairSpec spec, string runtimeContext)
        {
            if (_suspending || !CanDispatch(lease))
                throw new OperationCanceledException("原修复操作已结束、已被替代或正在重载；未继续派发动作。");
            if (RepairContextValidationOverride != null) { RepairContextValidationOverride(spec, runtimeContext); return; }
            if (spec.PackageContext != UPilotServerRuntimeService.ReadBridgePackageContext() ||
                spec.PackageVersion != UPilotServerRuntimeService.ReadBridgePackageVersion() ||
                spec.HttpPort != HttpPort || spec.WsPort != WsPort)
                throw new InvalidOperationException("修复接纳后包来源、版本或端口已变化；未接管新的配置。");
            if (runtimeContext != null && runtimeContext != JsonUtility.ToJson(UPilotProjectConfig.Current.runtime))
                throw new InvalidOperationException("修复接纳后运行配置已变化；未覆盖其他选择。");
            if (UStatusService.IsBusy(UStatusService.Current))
                throw new InvalidOperationException("Unity 正在编译或更新资源，未继续修复服务环境。");
        }

        private void RequireRepairResourcesAvailable()
        {
            if (RepairRuntimePreparationOverride != null) return;
            if (UPilotServiceMaintenance.IsActive || UPilotUpdateService.Instance.IsUpdateRunning ||
                UPilotUpdateService.Instance.IsServiceStartBlocked ||
                UPilotServerRuntimeService.Instance.DownloadState.IsRunning ||
                UPilotServerRuntimeService.Instance.PythonEnvironmentState.IsRunning)
                throw new InvalidOperationException("已有维护、更新、下载或环境准备任务，未开始服务修复。");
        }

        private async Task PrepareRepairAsync(LifecycleLease lease)
        {
            var spec = _machine.Snapshot().Operation.Repair;
            ValidateRepairContext(lease, spec, spec.RuntimeContext);
            RequireRepairResourcesAvailable();
            await (RepairConfigurationVerificationOverride?.Invoke() ?? UPilotSetupState.VerifyServiceConfigurationAsync());
            if (!string.IsNullOrEmpty(spec.SelectedMode) && !string.IsNullOrEmpty(spec.SelectedPath))
                await Task.Run(() => {
                    if (!Path.IsPathRooted(spec.SelectedPath) || !File.Exists(spec.SelectedPath))
                        throw new FileNotFoundException("所选运行文件必须是现有文件的绝对路径。", spec.SelectedPath);
                });
            ValidateRepairContext(lease, spec, spec.RuntimeContext);
            RequireRepairResourcesAvailable();
            _frozenStopEndpoint = new StopEndpointSpec { operationId = lease.OperationId, projectPath = CurrentProjectRoot,
                httpPort = spec.HttpPort, wsPort = spec.WsPort };
            PersistLifecycle();
            if (!CanDispatch(lease)) return;
            StopTransport();
            _machine.Signal(lease, LifecycleSignal.PreparedForStop);
            PersistLifecycle();
        }

        private void CancelRepairExecutionIfObsolete()
        {
            var operation = _machine?.Snapshot().Operation;
            if (_repairCancellation != null && (_suspending || operation?.Id != _repairExecutorOperationId || operation?.Active != true))
                _repairCancellation.Cancel();
        }

        private async Task ExecuteRepairAsync(LifecycleLease lease)
        {
            if (!CanDispatch(lease)) return;
            var snapshot = _machine.Snapshot();
            var spec = snapshot.Operation.Repair;
            var dispatched = snapshot.Effects.FirstOrDefault(effect => effect.OperationId == lease.OperationId &&
                effect.Action == LifecycleAction.RepairRuntime);
            if (dispatched != null)
            {
                if (dispatched.Completed)
                    throw new InvalidOperationException("原修复执行已结束但成功验证回执缺失；未再次安装或启用运行环境。");
                // Reload cannot prove whether an interrupted installer finished. Keep the original
                // pending receipt and deadline; neither a timer nor a file probe can replay it.
                _nextEffectAt = LifecycleNow + 250;
                return;
            }
            ValidateRepairContext(lease, spec, spec.RuntimeContext);
            RequireRepairResourcesAvailable();
            if (!_machine.TryMarkDispatched(lease, LifecycleAction.RepairRuntime))
                throw new InvalidOperationException("停止/活动重置证据不完整，或修复动作已派发；未执行环境修改。");
            PersistLifecycle(); // Durable intent before the first installer or configuration write.
            if (!CanDispatch(lease)) return;
            var budget = CaptureLifecycleProbeBudget(lease);
            using var cancellation = new CancellationTokenSource();
            _repairCancellation = cancellation;
            _repairExecutorOperationId = lease.OperationId;
            cancellation.CancelAfter(budget.RemainingMilliseconds());
            Exception executionFailure = null;
            try
            {
                void Guard()
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    ValidateRepairContext(lease, spec, spec.RuntimeContext);
                }
                var runtimeContext = spec.RuntimeContext;
                if (RepairRuntimePreparationOverride != null)
                    await RepairRuntimePreparationOverride(spec, Guard, cancellation.Token);
                else runtimeContext = await PrepareRepairRuntimeAsync(spec, Guard, budget, cancellation.Token);
                ValidateRepairContext(lease, spec, runtimeContext);
                cancellation.Token.ThrowIfCancellationRequested();
                void SaveLaunchRuntime(UPilotProjectConfigData configuration)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    ValidateRepairContext(lease, spec, runtimeContext);
                    UPilotProjectConfig.Save(configuration, updateEndpoints: false, expectedRuntime: runtimeContext,
                        bindPython: configuration.runtime.mode == "python");
                    runtimeContext = JsonUtility.ToJson(configuration.runtime);
                }
                // Freeze the launch only after repair; the old invalid entry is sufficient for Stop,
                // but cannot be reused as the new service's launch specification.
                var prepared = await (LaunchSpecPreparationOverride != null
                    ? LaunchSpecPreparationOverride(budget) : PrepareLaunchSpecAsync(lease, budget, SaveLaunchRuntime));
                ValidateRepairContext(lease, spec, runtimeContext);
                cancellation.Token.ThrowIfCancellationRequested();
                if (prepared == null || prepared.Validate().Length != 0 || prepared.httpPort != spec.HttpPort ||
                    prepared.wsPort != spec.WsPort || !SameProjectPath(prepared.projectPath, CurrentProjectRoot))
                    throw new InvalidOperationException("修复后的启动描述与原操作不匹配。");
                await (RepairConfigurationVerificationOverride?.Invoke() ??
                    UPilotSetupState.VerifyServiceSelectionAsync(UPilotSetupState.CaptureSelection(Array.Empty<string>())));
                ValidateRepairContext(lease, spec, runtimeContext);
                if (!(PortRegistrationOverride?.Invoke(true) ?? UPilotPortRegistration.TrySyncCurrent(requireAvailable: true)))
                    throw new InvalidOperationException("修复后端口登记失败，未派发启动。");
                ValidateRepairContext(lease, spec, runtimeContext);
                _frozenSpec = prepared;
                PersistLifecycle();
                if (!CanDispatch(lease) || !_machine.CompleteRepairApplication(lease, runtimeContext))
                    throw new OperationCanceledException("修复结果未被原操作接纳，未派发启动。");
                PersistLifecycle();
            }
            catch (Exception error) { executionFailure = error; throw; }
            finally
            {
                if (ReferenceEquals(_repairCancellation, cancellation))
                { _repairCancellation = null; _repairExecutorOperationId = null; }
                // Task termination is distinct from success. Even late completion can release its
                // own pending-effect barrier without changing the failed/replacement operation.
                try
                {
                    if (!_suspending && !HasUnconfirmedRepairProcess(executionFailure) &&
                        _machine.ObserveRepairExecutionEnded(_machine.CaptureLease(), lease.OperationId))
                        PersistLifecycle();
                }
                catch (Exception) when (executionFailure != null)
                { /* PersistLifecycle already reports its storage failure; preserve the original executor exception. */ }
            }
        }

        private static bool HasUnconfirmedRepairProcess(Exception error) =>
            error is UPilotServerRuntimeService.RuntimePreparationUnconfirmedException ||
            (error is AggregateException aggregate ? aggregate.InnerExceptions.Any(HasUnconfirmedRepairProcess) :
                error?.InnerException != null && HasUnconfirmedRepairProcess(error.InnerException));

        private async Task<string> PrepareRepairRuntimeAsync(LifecycleRepairSpec spec, Action guard,
            MonotonicProbeBudget budget, CancellationToken token)
        {
            var runtime = UPilotServerRuntimeService.Instance;
            var runtimeContext = spec.RuntimeContext;
            void SaveRuntime(UPilotProjectConfigData configuration)
            {
                guard();
                UPilotProjectConfig.Save(configuration, updateEndpoints: false, expectedRuntime: runtimeContext,
                    bindPython: configuration.runtime.mode == "python");
                runtimeContext = JsonUtility.ToJson(configuration.runtime);
            }
            // Dialog ownership is execution-local; lifecycle progress/results come only from the FSM.
            UPilotServerRuntimeService.RepairOwnsFailureDialog = true;
            try
            {
                if (string.IsNullOrEmpty(spec.SelectedMode))
                    await runtime.PrepareMatchingServerForRepairAsync(guard, budget.DiagnosticDeadlineUtcMs,
                        token, repairPythonEnvironment: true, saveRuntime: SaveRuntime);
                else
                {
                    var mode = spec.SelectedMode == "python" ? UPilotServerRuntimeMode.Python : UPilotServerRuntimeMode.StandaloneExe;
                    guard();
                    if (mode == UPilotServerRuntimeMode.Python) PreparePythonEntryForRepair();
                    await runtime.ApplyRuntimeSelectionAsync(mode, spec.SelectedPath,
                        SaveRuntime, cancellationToken: token);
                }
                return runtimeContext;
            }
            finally { UPilotServerRuntimeService.RepairOwnsFailureDialog = false; }
        }

        private void ValidateRepairedLaunch(LifecycleLease lease)
        {
            var operation = _machine.Snapshot().Operation;
            if (operation?.Kind != LifecycleOperationKind.Repair) return;
            if (!operation.RepairVerified || _frozenSpec == null)
                throw new InvalidOperationException("原修复缺少已验证的启动描述，未派发启动。");
            ValidateRepairContext(lease, operation.Repair, operation.RepairedRuntimeContext);
        }
    }
}
