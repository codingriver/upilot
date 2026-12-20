// SPDX-License-Identifier: MIT
using System;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotUpdateService
    {
        internal static void ObserveLifecycleUpdateResult(string ownerId)
        {
            var snapshot = UPilotMcpServerManager.Instance.LifecycleSnapshot;
            var receipt = Array.Find(snapshot.Requests, item => item.Request?.Kind == LifecycleOperationKind.Update &&
                item.Request.Update?.OwnerId == ownerId);
            if (receipt == null || receipt.Outcome == LifecycleOutcome.Running) return;
            if (receipt.Outcome == LifecycleOutcome.Succeeded)
            {
                if (!IsOperationFromPreviousRuntime()) return; // The live task completes its own result and notices.
                // The core has already verified installation and, when requested, the new bootstrap/version.
                FinishUpdateOperation(ownerId, UPilotUpdateOutcome.Succeeded,
                    receipt.Request.Update.RestartAfterUpdate ? "更新已完成并通过服务验证" : "更新已完成，服务保持停止",
                    cleanupBeforeNotify: () => UPilotPackageUpdateLifecycle.CompleteLifecycleUpdateTask(ownerId));
                return;
            }
            if (receipt.Outcome == LifecycleOutcome.Canceled || receipt.Outcome == LifecycleOutcome.Superseded)
                SetOperationCancelled("全局更新操作已取消或被替代：" + receipt.Reason, operationId: ownerId);
            else SetOperationFailed("全局更新操作失败：" + receipt.Reason, operationId: ownerId);
        }

        private static bool CanObserveGlobalUpdateAfterReload() =>
            UPilotMcpServerManager.Instance.FindLifecycleUpdate(CurrentOperationId) != null;

        internal static LifecycleAdmission BeginServiceUpdate(UPilotMcpServerManager manager, UPilotServerStopOrigin origin,
            string ownerId, long deadlineUtcMs = 0, bool previouslyAttempted = false, bool externalPackageManager = false)
        {
            var existing = manager.FindLifecycleUpdate(ownerId);
            var status = Instance.ReadOperationSnapshot();
            if (existing == null && (status.OperationId != ownerId || !status.IsRunning))
                throw new InvalidOperationException("原更新任务身份不匹配，未接纳全局更新操作。");
            var package = origin == UPilotServerStopOrigin.PackageUpdate;
            var spec = existing?.Update ?? new LifecycleUpdateSpec {
                OwnerId = ownerId, SourceDomainId = UPilotMcpServerManager.LifecycleDomainId,
                Trigger = UPilotAutomaticUpdateOperation.IsAutomatic(ownerId) ? LifecycleUpdateTrigger.Automatic :
                    IsMcpUpdateOperation(ownerId) ? LifecycleUpdateTrigger.Agent :
                    externalPackageManager || UPilotPackageUpdateLifecycle.IsExternalUpdate(ownerId) ? LifecycleUpdateTrigger.ExternalPackageManager : LifecycleUpdateTrigger.Manual,
                Target = package ? (UPilotPackageUpdateLifecycle.IsManagedServerUpdatePending ? LifecycleUpdateTarget.Both : LifecycleUpdateTarget.Package)
                    : LifecycleUpdateTarget.Server,
                PackageVersion = package ? status.TargetUpmVersion : UPilotServerRuntimeService.BridgeRuntimeVersion?.Trim(),
                ServerVersion = string.IsNullOrWhiteSpace(status.TargetServerVersion) ? status.TargetUpmVersion : status.TargetServerVersion,
                RestartAfterUpdate = UPilotSetupState.IsCompleted,
            };
            if (deadlineUtcMs <= 0) deadlineUtcMs = UpdateOperationDeadline(ownerId);
            if (deadlineUtcMs <= 0) deadlineUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                (package ? UPilotTimingSettings.PackageUpdateRecoveryTimeoutSeconds * 1000L : 300000L);
            return manager.BeginUpdateStop(origin, ownerId, deadlineUtcMs,
                previouslyAttempted, spec);
        }

        private static UPilotUpdateOperationPhase ProjectLifecycleUpdatePhase(UPilotUpdateOperationPhase taskPhase, string ownerId)
        {
            var snapshot = UPilotMcpServerManager.Instance.LifecycleSnapshot;
            if (snapshot.Operation?.Kind != LifecycleOperationKind.Update || snapshot.Operation.Update?.OwnerId != ownerId)
                return taskPhase;
            if (snapshot.Operation.Outcome == LifecycleOutcome.Failed || snapshot.Operation.Outcome == LifecycleOutcome.TimedOut)
                return UPilotUpdateOperationPhase.Failed;
            if (!snapshot.Operation.Active) return taskPhase;
            switch (snapshot.State)
            {
                case LifecycleState.Stopping: return UPilotUpdateOperationPhase.StoppingService;
                case LifecycleState.ApplyingUpdate: return UPilotUpdateOperationPhase.ApplyingUpdate;
                case LifecycleState.WaitingForReload: return UPilotUpdateOperationPhase.WaitingForReload;
                case LifecycleState.VerifyingUpdate: return UPilotUpdateOperationPhase.VerifyingUpdate;
                case LifecycleState.Preparing:
                    return snapshot.Operation.UpdateApplicationVerified ? UPilotUpdateOperationPhase.RestartingService : UPilotUpdateOperationPhase.StoppingService;
                case LifecycleState.Launching:
                case LifecycleState.Connecting:
                case LifecycleState.Authenticating:
                case LifecycleState.Synchronizing: return UPilotUpdateOperationPhase.RestartingService;
                default: return taskPhase;
            }
        }
    }
}
