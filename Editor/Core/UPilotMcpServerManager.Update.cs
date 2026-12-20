// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        internal static readonly string LifecycleDomainId = Guid.NewGuid().ToString("N");

        // A fresh deployment after removal has no update owner. Its Start still enters this Manager.
        internal ServiceOperationSnapshot StartOrObservePackageDeployment(string requestId, bool previouslyAttempted, long deadlineUtcMs)
        {
            EnsureInitialServiceRecovery();
            var receipt = FindServiceRequest(requestId);
            if (receipt != null)
            {
                if (receipt.Request.Kind != LifecycleOperationKind.Start || receipt.Request.Origin != LifecycleOrigin.PackageUpdate ||
                    !SameProjectPath(receipt.Request.Scope, CurrentProjectRoot))
                    throw new InvalidOperationException("包部署启动请求与原回执冲突。");
                return FindServiceOperation(receipt.OperationId) ?? throw new InvalidOperationException("原部署启动记录缺失。");
            }
            if (previouslyAttempted) throw new InvalidOperationException("原部署启动结果未知，未再次派发。");
            var remaining = deadlineUtcMs - StopNow;
            if (remaining <= 0) throw new TimeoutException("原包部署期限已到。");
            var admission = RequestLifecycle(LifecycleOperationKind.Start, LifecycleOrigin.PackageUpdate, requestId, remaining);
            if (!admission.Accepted) throw new InvalidOperationException("包部署启动未接纳：" + admission.Reason);
            return FindServiceOperation(admission.OperationId);
        }

        internal bool UpdateBlocksServiceStart => _machine?.Snapshot().Operation is LifecycleOperationSnapshot operation &&
            operation.Kind == LifecycleOperationKind.Update && operation.Active;

        internal LifecycleOperationSnapshot FindLifecycleUpdate(string ownerId)
        {
            var operation = _machine?.Snapshot().Operation;
            return operation?.Kind == LifecycleOperationKind.Update && operation.Update?.OwnerId == ownerId ? operation : null;
        }

        internal LifecycleRequestReceipt FindUpdateResult(string ownerId) => _machine?.Snapshot().Requests.FirstOrDefault(item =>
            item.Request?.Kind == LifecycleOperationKind.Update && item.Request.Update?.OwnerId == ownerId);

        internal async Task ObserveUpdateCompletionAsync(string ownerId)
        {
            var original = FindUpdateResult(ownerId) ?? throw new InvalidOperationException("原全局更新回执缺失。");
            while (true)
            {
                var receipt = FindUpdateResult(ownerId);
                if (receipt?.OperationId != original.OperationId) throw new InvalidOperationException("原全局更新回执不匹配。");
                if (receipt.Outcome == LifecycleOutcome.Succeeded) return;
                if (receipt.Outcome != LifecycleOutcome.Running)
                    throw new InvalidOperationException("原全局更新未成功：" + receipt.Reason);
                // The controller commits timeout/results. This waiter only observes that original receipt.
                await Task.Delay(50);
            }
        }

        private LifecycleOperationSnapshot RequireUpdateOwner(string ownerId, bool requireActive = true)
        {
            EnsureInitialServiceRecovery();
            var operation = FindLifecycleUpdate(ownerId);
            if (operation == null) throw new InvalidOperationException("原全局更新操作不存在或已被替代；未派发更新动作。");
            if (requireActive && !CanDispatch(_machine.CaptureLease()))
                throw new OperationCanceledException("原全局更新操作已结束或期限已到；未派发更新动作。");
            return operation;
        }

        internal void ObserveUpdatePackageLoaded(string ownerId)
        {
            var operation = RequireUpdateOwner(ownerId);
            if (_machine.Snapshot().State != LifecycleState.WaitingForReload) return;
            var loaded = UPilotServerRuntimeService.BridgeRuntimeVersion?.Trim();
            if (loaded != operation.Update.PackageVersion || UPilotServerRuntimeService.ReadBridgePackageVersion()?.Trim() != loaded ||
                !_machine.ObserveUpdateReload(_machine.CaptureLease(), ownerId, loaded, LifecycleDomainId))
                throw new InvalidOperationException("目标包尚未在新 Domain 加载，或原 UPM 派发回执缺失；保留原更新操作。");
            PersistLifecycle();
        }

        internal void BeforeUpdatePackageDispatch(string ownerId)
        {
            RequireUpdateOwner(ownerId);
            var lease = _machine.CaptureLease();
            if (!_machine.TryMarkDispatched(lease, LifecycleAction.InstallPackage))
                throw new InvalidOperationException("UPM 更新已派发或原动作未确认；不会重复提交。");
            PersistLifecycle();
            if (!CanDispatch(lease) || !_machine.Signal(lease, LifecycleSignal.UpdateReloadRequired))
                throw new InvalidOperationException("全局状态未允许等待更新重载。");
            PersistLifecycle();
        }

        internal void ObserveExternalUpdatePackageDispatch(string ownerId)
        {
            var operation = RequireUpdateOwner(ownerId);
            if (operation.Update.Trigger != LifecycleUpdateTrigger.ExternalPackageManager)
                throw new InvalidOperationException("外部包注册证据与原更新来源不匹配。");
            // UPM already owns the replacement. Record that fact once; never issue another Add.
            if (_machine.Snapshot().State == LifecycleState.WaitingForReload) return;
            BeforeUpdatePackageDispatch(ownerId);
        }

        internal void ObserveUpdatePackageFailure(string ownerId, string reason)
        {
            if (FindLifecycleUpdate(ownerId) == null) return;
            if (_machine.ObserveUpdatePackageFailure(_machine.CaptureLease(), ownerId, reason)) PersistLifecycle();
        }

        private void ObserveTerminalUpdatePackage(LifecycleSnapshot snapshot)
        {
            var operation = snapshot.Operation;
            if (operation?.Kind != LifecycleOperationKind.Update || operation.Active || !operation.Update.RequiresReload ||
                operation.Update.SourceDomainId == LifecycleDomainId || !snapshot.Effects.Any(item =>
                    item.OperationId == operation.Id && item.Action == LifecycleAction.InstallPackage && !item.Completed)) return;
            var loaded = UPilotServerRuntimeService.BridgeRuntimeVersion?.Trim();
            if (loaded != operation.Update.PackageVersion || UPilotServerRuntimeService.ReadBridgePackageVersion()?.Trim() != loaded) return;
            if (_machine.ObserveUpdateReload(_machine.CaptureLease(), operation.Update.OwnerId, loaded, LifecycleDomainId)) PersistLifecycle();
        }

        private bool BeginUpdateRuntimeActivation(string ownerId, out LifecycleLease lease)
        {
            ObserveUpdatePackageLoaded(ownerId);
            RequireUpdateOwner(ownerId);
            lease = _machine.CaptureLease();
            var operationId = lease.OperationId;
            var effect = _machine.Snapshot().Effects.FirstOrDefault(item => item.OperationId == operationId &&
                item.Action == LifecycleAction.ActivateRuntime);
            if (effect?.Completed == true)
            {
                VerifyActivatedServerVersion(ownerId);
                return false;
            }
            if (!_machine.TryMarkDispatched(lease, LifecycleAction.ActivateRuntime))
                throw new InvalidOperationException("Server 激活动作已派发但结果未确认，或更新状态不允许激活；未再次写入。");
            PersistLifecycle();
            if (!CanDispatch(lease)) throw new OperationCanceledException("原更新激活授权已失效。");
            return true;
        }

        private void CompleteUpdateRuntimeActivation(string ownerId, LifecycleLease lease)
        {
            RequireUpdateOwner(ownerId);
            // Before package installation, only the Server target must match; the old Bridge is still loaded.
            var operation = FindLifecycleUpdate(ownerId);
            VerifyActivatedServerVersion(ownerId);
            if (!_machine.IsCurrent(lease) || !_machine.AcknowledgeEffect(lease, operation.Id, LifecycleAction.ActivateRuntime))
                throw new InvalidOperationException("Server 激活结果与原更新身份或目标版本不匹配。");
            PersistLifecycle();
        }

        private void VerifyActivatedServerVersion(string ownerId)
        {
            var operation = RequireUpdateOwner(ownerId);
            var runtime = UPilotProjectConfig.Current.runtime;
            var server = UPilotServerRuntimeService.ResolveConfiguredMode(runtime?.mode) == UPilotServerRuntimeMode.StandaloneExe
                ? runtime?.serverVersion?.Trim() : UPilotServerRuntimeService.BridgeRuntimeVersion?.Trim();
            if (server != operation.Update.ServerVersion)
                throw new InvalidOperationException("Server 激活结果与原更新目标版本不匹配。");
        }

        internal async Task ApplyUpdateRuntimeAsync(string ownerId, Func<Task> activate)
        {
            if (!BeginUpdateRuntimeActivation(ownerId, out var lease)) return;
            try
            {
                await activate();
                CompleteUpdateRuntimeActivation(ownerId, lease);
            }
            catch (Exception error) { FailLifecycle(lease, error); throw; }
        }

        internal void ApplyUpdateRuntime(string ownerId, Action activate)
        {
            if (!BeginUpdateRuntimeActivation(ownerId, out var lease)) return;
            try { activate(); CompleteUpdateRuntimeActivation(ownerId, lease); }
            catch (Exception error) { FailLifecycle(lease, error); throw; }
        }

        private string VerifyAppliedUpdateVersions(string ownerId)
        {
            var operation = RequireUpdateOwner(ownerId);
            var package = UPilotServerRuntimeService.BridgeRuntimeVersion?.Trim();
            if (package != operation.Update.PackageVersion || UPilotServerRuntimeService.ReadBridgePackageVersion()?.Trim() != package)
                throw new InvalidOperationException("当前加载包与本次更新的冻结目标版本不一致。");
            var runtime = UPilotProjectConfig.Current.runtime;
            var server = UPilotServerRuntimeService.ResolveConfiguredMode(runtime?.mode) == UPilotServerRuntimeMode.StandaloneExe
                ? runtime?.serverVersion?.Trim() : package;
            if (server != operation.Update.ServerVersion)
                throw new InvalidOperationException("已选择的 Server 文件版本与本次更新目标不一致。");
            return server;
        }

        private void CompleteUpdateApplication(string ownerId, string startRequestId)
        {
            ObserveUpdatePackageLoaded(ownerId);
            var server = VerifyAppliedUpdateVersions(ownerId);
            _frozenSpec = null; // The post-update launch is prepared from the new package under the original owner.
            if (!_machine.CompleteUpdateApplication(_machine.CaptureLease(), ownerId,
                UPilotServerRuntimeService.BridgeRuntimeVersion?.Trim(), server, LifecycleDomainId, startRequestId))
                throw new InvalidOperationException("更新应用证据尚未完整确认，未派发服务启动。");
            _nextEffectAt = 0;
            PersistLifecycle();
        }

        internal void CompleteUpdateTask(string ownerId, bool requiresServiceOperation = false)
        {
            var operation = FindLifecycleUpdate(ownerId);
            if (operation == null)
            {
                var receipt = FindUpdateResult(ownerId);
                if (receipt?.Outcome == LifecycleOutcome.Succeeded) return;
                if (receipt != null || requiresServiceOperation)
                    throw new InvalidOperationException("原全局更新操作已被替代或无法恢复，不能报告更新成功。");
                return; // Version checks/download-only work need no service transition.
            }
            if (!operation.Update.RestartAfterUpdate && operation.Active)
                CompleteUpdateApplication(ownerId, "");
            operation = FindLifecycleUpdate(ownerId);
            if (operation.Outcome != LifecycleOutcome.Succeeded ||
                (operation.Update.RestartAfterUpdate && !_machine.IsReady))
                throw new InvalidOperationException("全局更新操作未通过完成验证，不能报告更新成功。");
        }

        internal void EndUpdateTask(string ownerId, bool canceled, string reason)
        {
            var operation = FindLifecycleUpdate(ownerId);
            if (operation?.Active != true) return;
            _machine.Signal(_machine.CaptureLease(), canceled ? LifecycleSignal.Canceled : LifecycleSignal.Failed, reason);
            PersistLifecycle();
        }
    }
}
