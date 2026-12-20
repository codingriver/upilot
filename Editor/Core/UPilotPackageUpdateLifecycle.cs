// -----------------------------------------------------------------------
// UPilot Editor - coordinates service shutdown across UPM package updates.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace CodingRiver.UPilot
{
    [InitializeOnLoad]
    internal static partial class UPilotPackageUpdateLifecycle
    {
        private const string PackageName = "io.github.codingriver.upilot";
        private const string UpdateInProgressKey = "CodingRiver.UPilot.PackageUpdate.InProgress";
        // Legacy history cleanup only. Restart policy comes from the global Update spec.
        private const string RestartPendingKey = "CodingRiver.UPilot.PackageUpdate.RestartPending";
        private const string UpdateCompletedKey = "CodingRiver.UPilot.PackageUpdate.Completed";
        private const string RegistrationObservedKey = "CodingRiver.UPilot.PackageUpdate.RegistrationObserved";
        private const string UpdateOwnerKey = "CodingRiver.UPilot.PackageUpdate.UpdateOwner";
        private const string TargetVersionKey = "CodingRiver.UPilot.PackageUpdate.TargetVersion";
        private const string ManagedServerPendingKey = "CodingRiver.UPilot.PackageUpdate.ManagedServerPending";
        private const string TargetServerVersionKey = "CodingRiver.UPilot.PackageUpdate.TargetServerVersion";
        private const string PreparedServerPathKey = "CodingRiver.UPilot.PackageUpdate.PreparedServerPath";
        private const string AutomaticUpmDispatchLedgerKey = "CodingRiver.UPilot.PackageUpdate.AutomaticUpmDispatchLedger";
        private const string PendingPackageRetryKey = "CodingRiver.UPilot.PackageUpdate.PendingPackageRetry";
        private const string PendingTargetVersionKey = "CodingRiver.UPilot.PackageUpdate.PendingTargetVersion";
        private const string PendingTargetServerVersionKey = "CodingRiver.UPilot.PackageUpdate.PendingTargetServerVersion";
        private const string PendingNewServerPathKey = "CodingRiver.UPilot.PackageUpdate.PendingNewServerPath";
        private const string PendingOldServerPathKey = "CodingRiver.UPilot.PackageUpdate.PendingOldServerPath";
        private const string PendingOldServerVersionKey = "CodingRiver.UPilot.PackageUpdate.PendingOldServerVersion";
        private const string DeploymentRepairPendingKey = "CodingRiver.UPilot.PackageUpdate.DeploymentRepairPending";

        private const string DeploymentSupersededOperationKey = "CodingRiver.UPilot.PackageUpdate.SupersededRestart";
        private const string DeploymentRepairAttemptedKey = "CodingRiver.UPilot.PackageUpdate.RepairAttempted";
        private const string DeploymentUpdateOwnerKey = "CodingRiver.UPilot.PackageUpdate.DeploymentUpdateOwner";
        private static bool _restartScheduled;
        private static bool _restoreRunning;
        private static bool _registrationInProgress;
        private static bool _deferredRepairScheduled;
        private static bool _deferredRepairRunning;
        private const string RestoreWaitKey = "CodingRiver.UPilot.PackageUpdate.RestoreWait";
        private const string DeferredRepairWaitKey = "CodingRiver.UPilot.PackageUpdate.RepairWait";
        private static RecoveryWait _restoreWait;
        private static RecoveryWait _deferredRepairWait;
        private static string _externalPreparationInProgressId;

        [Serializable]
        private sealed class RecoveryWait
        {
            public string operationId;
            public string updateOperationId;
            public int timeoutSeconds;
            public long deadlineUtcMs;
            public bool serviceStartAttempted;
            public bool packageUpdateFailed;
        }

        private static RecoveryWait GetOrCreateRecoveryWait(string key)
        {
            var saved = GetSessionString(key, "");
            var wait = string.IsNullOrEmpty(saved) ? null : JsonUtility.FromJson<RecoveryWait>(saved);
            if (wait != null && !string.IsNullOrEmpty(wait.operationId) && wait.deadlineUtcMs > 0)
                return wait;
            int seconds = UPilotTimingSettings.PackageUpdateRecoveryTimeoutSeconds;
            var updateOwner = GetSessionString(key == DeferredRepairWaitKey ? DeploymentUpdateOwnerKey : UpdateOwnerKey, "");
            var originalDeadline = UPilotUpdateService.UpdateOperationDeadline(updateOwner);
            wait = new RecoveryWait
            {
                operationId = Guid.NewGuid().ToString("N"),
                updateOperationId = updateOwner,
                timeoutSeconds = seconds,
                deadlineUtcMs = originalDeadline > 0 ? originalDeadline : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + seconds * 1000L,
            };
            SetSessionString(key, JsonUtility.ToJson(wait));
            return wait;
        }

        private static bool IsCurrentRecoveryWait(string key, RecoveryWait wait)
        {
            if (wait == null) return false;
            var saved = GetSessionString(key, "");
            if (string.IsNullOrEmpty(saved)) return false;
            return JsonUtility.FromJson<RecoveryWait>(saved)?.operationId == wait.operationId;
        }

        // Dispatch history is deliberately independent of ClearUpdateState. A timed-out
        // Client.Add may still register its package; that is evidence, not new user intent.
        [Serializable]
        internal sealed class AutomaticUpmDispatchReceipt
        {
            public string operationId, sourcePackageContext, targetPackageId, targetVersion, targetCommit, projectPath;
            public string terminalStatus = "running", registeredContext = "";
            public long deadlineMonoMs, deadlineUtcMs;
            public bool registeringObserved, registeredObserved, sourceReinstalled, lateWarningLogged;
        }

        [Serializable]
        private sealed class AutomaticUpmDispatchLedger
        {
            public List<AutomaticUpmDispatchReceipt> receipts = new List<AutomaticUpmDispatchReceipt>();
        }

        private static AutomaticUpmDispatchLedger ReadAutomaticUpmDispatchLedger()
        {
            var saved = GetSessionString(AutomaticUpmDispatchLedgerKey, "");
            var ledger = string.IsNullOrEmpty(saved) ? null : JsonUtility.FromJson<AutomaticUpmDispatchLedger>(saved);
            if (ledger == null) return new AutomaticUpmDispatchLedger();
            if (ledger.receipts == null) ledger.receipts = new List<AutomaticUpmDispatchReceipt>();
            return ledger;
        }

        private static void SaveAutomaticUpmDispatchLedger(AutomaticUpmDispatchLedger ledger) =>
            SetSessionString(AutomaticUpmDispatchLedgerKey, JsonUtility.ToJson(ledger));

        internal static AutomaticUpmDispatchReceipt ReadAutomaticUpmDispatch(string operationId) =>
            ReadAutomaticUpmDispatchLedger().receipts.Find(receipt => receipt.operationId == operationId);

        internal static void RecordAutomaticUpmDispatch(string operationId, string sourcePackageContext,
            string targetPackageId, string targetVersion, string targetCommit, long deadlineMonoMs, long deadlineUtcMs)
        {
            if (string.IsNullOrEmpty(operationId) || string.IsNullOrEmpty(sourcePackageContext) ||
                string.IsNullOrEmpty(targetPackageId) || string.IsNullOrEmpty(targetVersion) ||
                string.IsNullOrEmpty(targetCommit) || deadlineMonoMs <= 0 || deadlineUtcMs <= 0)
                throw new ArgumentException("The automatic UPM dispatch needs its original identity, exact source, target and deadlines.");
            var ledger = ReadAutomaticUpmDispatchLedger();
            var existing = ledger.receipts.Find(receipt => receipt.operationId == operationId);
            if (existing != null)
            {
                if (existing.sourcePackageContext != sourcePackageContext || existing.targetPackageId != targetPackageId ||
                    existing.targetVersion != targetVersion || existing.targetCommit != targetCommit ||
                    existing.deadlineMonoMs != deadlineMonoMs || existing.deadlineUtcMs != deadlineUtcMs)
                    throw new InvalidOperationException("The original automatic UPM dispatch receipt cannot be replaced or renewed.");
                return;
            }
            ledger.receipts.Add(new AutomaticUpmDispatchReceipt
            {
                operationId = operationId, sourcePackageContext = sourcePackageContext,
                targetPackageId = targetPackageId, targetVersion = targetVersion, targetCommit = targetCommit,
                projectPath = UPilotProjectConfig.ProjectRoot, deadlineMonoMs = deadlineMonoMs, deadlineUtcMs = deadlineUtcMs,
            });
            SaveAutomaticUpmDispatchLedger(ledger);
        }

        internal static void RecordAutomaticUpmTerminal(string operationId, string status)
        {
            var ledger = ReadAutomaticUpmDispatchLedger();
            var receipt = ledger.receipts.Find(item => item.operationId == operationId);
            if (receipt == null || receipt.terminalStatus != "running") return;
            receipt.terminalStatus = string.IsNullOrEmpty(status) ? "unknown" : status;
            SaveAutomaticUpmDispatchLedger(ledger);
        }

        internal static bool RecordAutomaticUpmRegistration(string sourceContext, string targetPackageId,
            string targetVersion, string targetCommit, string targetContext, bool registered)
        {
            var ledger = ReadAutomaticUpmDispatchLedger();
            var changed = false;
            foreach (var receipt in ledger.receipts)
            {
                // A verified later reinstall of the original source distinguishes a
                // real new A -> B user cycle from duplicate notifications for old A -> B.
                if (registered && !string.IsNullOrEmpty(targetContext) && targetContext == receipt.sourcePackageContext)
                {
                    receipt.sourceReinstalled = true;
                    changed = true;
                }
            }
            for (var index = ledger.receipts.Count - 1; index >= 0; --index)
            {
                var receipt = ledger.receipts[index];
                if (receipt.sourceReinstalled || !UPilotDeploymentDiagnostics.SamePath(receipt.projectPath, UPilotProjectConfig.ProjectRoot) ||
                    targetPackageId != receipt.targetPackageId || targetVersion != receipt.targetVersion || string.IsNullOrEmpty(targetContext)) continue;
                var knownRegistration = receipt.registeringObserved && receipt.registeredContext == targetContext;
                if (sourceContext != receipt.sourcePackageContext && !(string.IsNullOrEmpty(sourceContext) && knownRegistration)) continue;
                if (!string.Equals(targetCommit, receipt.targetCommit, StringComparison.OrdinalIgnoreCase) &&
                    !(string.IsNullOrEmpty(targetCommit) && knownRegistration)) continue;
                var updateOwner = GetSessionString(UpdateOwnerKey, "");
                var explicitSuccessorOwnsTarget = !string.IsNullOrEmpty(updateOwner) && updateOwner != receipt.operationId &&
                    GetSessionBool(UpdateInProgressKey, false) && UPilotUpdateService.IsCurrentRunningOperation(updateOwner) &&
                    GetSessionString(TargetVersionKey, "") == targetVersion;
                if (explicitSuccessorOwnsTarget) continue;
                receipt.registeringObserved = true;
                receipt.registeredContext = targetContext;
                receipt.registeredObserved |= registered;
                var originalOwnerRunning = UPilotUpdateService.IsCurrentRunningOperation(receipt.operationId);
                if (receipt.terminalStatus == "running" && originalOwnerRunning)
                {
                    SaveAutomaticUpmDispatchLedger(ledger);
                    return false; // Let the original live owner consume its ordinary registration.
                }
                if (receipt.terminalStatus == "running") receipt.terminalStatus = "unknown";
                var warn = !receipt.lateWarningLogged;
                receipt.lateWarningLogged = true;
                SaveAutomaticUpmDispatchLedger(ledger);
                if (warn) Logger.ReportWarning("UPDATE", "[UPilot] 原自动 UPM 请求的晚注册事件仅记录结果，不重新停止或启动服务。" +
                    " operationId=" + receipt.operationId + "; target=" + receipt.targetVersion +
                    "; originalResult=" + receipt.terminalStatus + "; originalDeadlineUtcMs=" + receipt.deadlineUtcMs);
                return true;
            }
            if (changed) SaveAutomaticUpmDispatchLedger(ledger);
            return false;
        }

        private static bool HasRecoveryWaitExpired(RecoveryWait wait)
        {
            if (wait == null) return true;
            var snapshot = UPilotMcpServerManager.Instance.LifecycleSnapshot;
            if (snapshot.Operation?.Kind == LifecycleOperationKind.Update && snapshot.Operation.Update?.OwnerId == wait.updateOperationId)
                return snapshot.Operation.Outcome == LifecycleOutcome.TimedOut;
            if (wait.serviceStartAttempted) return false;
            // The UTC deadline is diagnostic once an automatic owner has frozen its
            // monotonic budget. A clock adjustment must not expire or renew that budget.
            if (UPilotAutomaticUpdateOperation.Owns(wait.updateOperationId) &&
                UPilotUpdateService.IsCurrentRunningOperation(wait.updateOperationId))
                return UPilotAutomaticUpdateOperation.Budget(wait.updateOperationId).RemainingMilliseconds() == 0;
            return UPilotMcpUpdateService.CurrentForOperation(wait.updateOperationId) != null
                ? UPilotMcpUpdateService.IsDeadlineExpired(wait.updateOperationId)
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= wait.deadlineUtcMs;
        }

        private static bool IsRecoveryUpdateCurrent(string key, RecoveryWait wait) => wait != null &&
            (string.IsNullOrEmpty(wait.updateOperationId)
                ? key == DeferredRepairWaitKey && string.IsNullOrEmpty(GetSessionString(DeploymentUpdateOwnerKey, ""))
                : UPilotUpdateService.IsCurrentRunningOperation(wait.updateOperationId));

        private static async Task<ServiceOperationSnapshot> StartOrObserveServiceAsync(string key, RecoveryWait wait, UPilotMcpServerManager manager)
        {
            if (!IsCurrentRecoveryWait(key, wait)) throw new InvalidOperationException("原包恢复请求已结束。");
            if (!IsRecoveryUpdateCurrent(key, wait)) throw new InvalidOperationException("原更新已结束或归属已变化，未派发服务启动。");
            var mcp = UPilotMcpUpdateService.CurrentForOperation(wait.updateOperationId);
            bool previouslyAttempted = wait.serviceStartAttempted || mcp?.startAttempted == true;
            if (mcp != null && !previouslyAttempted)
            {
                UPilotUpdateService.ValidateMcpPreparationContext(mcp, allowTargetPackage: true);
                await UPilotMcpUpdateService.RecordServiceOperationsAsync(wait.updateOperationId,
                    startRequestId: "package-service-start-" + wait.operationId);
                await UPilotMcpUpdateService.BeforeSideEffectAsync(wait.updateOperationId, "RestartingService");
                if (!IsRecoveryUpdateCurrent(key, wait)) throw new OperationCanceledException("原更新已结束，未派发启动。");
            }
            wait.serviceStartAttempted = previouslyAttempted;
            var operation = StartOrObserveService(key, wait, manager);
            if (mcp != null)
                await UPilotMcpUpdateService.RecordServiceOperationsAsync(wait.updateOperationId, startId: operation.id);
            return operation;
        }

        private static ServiceOperationSnapshot StartOrObserveService(string key, RecoveryWait wait, UPilotMcpServerManager manager)
        {
            if (!IsCurrentRecoveryWait(key, wait)) throw new InvalidOperationException("原包恢复请求已结束。");
            if (!IsRecoveryUpdateCurrent(key, wait)) throw new InvalidOperationException("原更新已结束或归属已变化，未派发服务启动。");
            bool previouslyAttempted = wait.serviceStartAttempted;
            UPilotUpdateService.RequireAutomaticSideEffect(wait.updateOperationId, requireLoadedTarget: true);
            wait.serviceStartAttempted = true;
            SetSessionString(key, JsonUtility.ToJson(wait));
            if (key == DeferredRepairWaitKey && string.IsNullOrEmpty(wait.updateOperationId))
                return manager.StartOrObservePackageDeployment("package-service-start-" + wait.operationId,
                    previouslyAttempted, wait.deadlineUtcMs);
            return manager.StartOrObserveUpdateService("package-service-start-" + wait.operationId,
                previouslyAttempted, UPilotMcpUpdateService.CurrentForOperation(wait.updateOperationId) != null
                    ? UPilotMcpUpdateService.DeadlineForOperation(wait.updateOperationId) : wait.deadlineUtcMs, wait.updateOperationId);
        }

        static UPilotPackageUpdateLifecycle()
        {
            Events.registeringPackages -= OnRegisteringPackages;
            Events.registeringPackages += OnRegisteringPackages;
            Events.registeredPackages -= OnRegisteredPackages;
            Events.registeredPackages += OnRegisteredPackages;
            var pendingExternalHandoff = ReadExternalPackageHandoff();
            if (pendingExternalHandoff != null && !pendingExternalHandoff.Terminal)
                ObserveExternalPackageHandoff();
            else EditorApplication.delayCall += RestoreReleaseOrResetSourceState;
        }

        private static void RestoreExternalPackageHandoffOnEditorUpdate()
        {
            var handoff = ReadExternalPackageHandoff();
            if (handoff == null || handoff.Terminal)
            {
                EditorApplication.update -= RestoreExternalPackageHandoffOnEditorUpdate;
                return;
            }
            var savedWait = GetSessionString(RestoreWaitKey, "");
            var wait = string.IsNullOrEmpty(savedWait) ? null : JsonUtility.FromJson<RecoveryWait>(savedWait);
            if ((wait?.operationId != handoff.id || !wait.serviceStartAttempted) &&
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= handoff.deadlineUtcMs)
            {
                EditorApplication.update -= RestoreExternalPackageHandoffOnEditorUpdate;
                EditorApplication.delayCall -= RestoreReleaseOrResetSourceState;
                const string message = "Package update recovery timed out at domain entry while waiting for the Editor.";
                FailExternalPackageHandoff(handoff, message);
                if (UPilotUpdateService.IsCurrentRunningOperation(handoff.updateOperationId))
                {
                    if (GetSessionString(UpdateOwnerKey, "") == handoff.updateOperationId) ClearUpdateState();
                    UPilotUpdateService.SetOperationFailed(message, stage: "RestoreExternalPackageHandoffOnEditorUpdate",
                        operationId: handoff.updateOperationId);
                }
                else Logger.LogError("UPDATE", "[UPilot] " + message + " handoff=" + handoff.id + "; update=" + handoff.updateOperationId);
                return;
            }
            // The old domain must retain the deadline while runtime selection/stop is suspended.
            // Once scheduled, the existing restore observer owns that same persisted wait.
            if (_restartScheduled && wait?.operationId == handoff.id &&
                IsCurrentRecoveryWait(RestoreWaitKey, wait))
            {
                EditorApplication.update -= RestoreExternalPackageHandoffOnEditorUpdate;
                return;
            }
            if (_externalPreparationInProgressId == handoff.id ||
                (string.IsNullOrEmpty(handoff.updateOperationId) && _registrationInProgress)) return;
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode) return;
            EditorApplication.update -= RestoreExternalPackageHandoffOnEditorUpdate;
            EditorApplication.delayCall -= RestoreReleaseOrResetSourceState;
            try
            {
                var package = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
                Logger.LogDebug("UPDATE", $"[UPilot] Package recovery domain entry. handoff={handoff.id}; update={handoff.updateOperationId}; deadline={handoff.deadlineUtcMs}; " +
                    $"registered={handoff.registered}; reloadAttempted={handoff.assemblyReloadAttempted}; preparationAttempted={handoff.preparationAttempted}; " +
                    $"preparationCompleted={handoff.preparationCompleted}; stop={handoff.stopOperationId}; start={handoff.serviceStartOperationId}; restoreWait={savedWait}; " +
                    $"updateOwner={GetSessionString(UpdateOwnerKey, "")}; inProgress={GetSessionBool(UpdateInProgressKey, false)}; completed={GetSessionBool(UpdateCompletedKey, false)}; " +
                    $"package={package?.packageId}; version={package?.version}; context={ExternalPackageContext(package)}; bridge={UPilotServerRuntimeService.BridgeRuntimeVersion}; " +
                    $"compiling={EditorApplication.isCompiling}; updating={EditorApplication.isUpdating}; changingOrPlaying={EditorApplication.isPlayingOrWillChangePlaymode}");
            }
            catch (Exception error) { Logger.ReportFailure("UPDATE", "[UPilot] Package recovery domain entry diagnostics failed: ", error); }
            RestoreReleaseOrResetSourceState();
            if (ExternalHandoffForUpdate(handoff.updateOperationId) != null &&
                GetSessionBool(UpdateInProgressKey, false)) ScheduleRestore();
        }

        private static void ObserveExternalPackageHandoff()
        {
            EditorApplication.update -= RestoreExternalPackageHandoffOnEditorUpdate;
            EditorApplication.update += RestoreExternalPackageHandoffOnEditorUpdate;
        }

        private static void RestoreReleaseOrResetSourceState()
        {
            if (ResumeExternalPackageHandoff()) return;
            if (TryResumeAutomaticPackageRecoveryAfterDomainReload()) return;
            var savedRestore = GetSessionString(RestoreWaitKey, "");
            if (!string.IsNullOrEmpty(savedRestore))
            {
                var recovery = JsonUtility.FromJson<RecoveryWait>(savedRestore);
                if (recovery?.serviceStartAttempted == true && !UPilotQuickStart.IsExplicitlyStopped)
                {
                    _restoreWait = recovery;
                    RestoreUpdatedServicesAsync(GetSessionString(TargetVersionKey, ""), recovery);
                    return;
                }
            }
            if (GetSessionBool(DeploymentRepairPendingKey, false))
            {
                RepairPackageDeployment();
                return;
            }
            if (UPilotServerRuntimeService.IsSourceUpdateChannel())
            {
                UPilotUpdateService.ResetSourceChannelState();
                return;
            }

            TryRestoreAfterUpdate();
        }

        internal static bool TryResumeAutomaticPackageRecoveryAfterDomainReload(
            Func<bool> confirmRegistration = null, UPilotMcpServerManager manager = null)
        {
            var owner = GetSessionString(UpdateOwnerKey, "");
            if (UPilotQuickStart.IsExplicitlyStopped || !GetSessionBool(UpdateInProgressKey, false) ||
                !UPilotUpdateService.IsCurrentRunningOperation(owner) || !UPilotAutomaticUpdateOperation.IsAutomatic(owner))
                return false;
            var dispatch = ReadAutomaticUpmDispatch(owner);
            if (dispatch == null || dispatch.terminalStatus != "running") return false;
            // Fresh-domain compile evidence can still be pending at this single entry
            // callback. Observe the original dispatch without replaying preparation/Add.
            ScheduleRestore();
            TryConfirmAutomaticPackageRegistration(owner, confirmRegistration, manager);
            return true;
        }

        internal static bool TryConfirmAutomaticPackageRegistration(string owner,
            Func<bool> confirmRegistration = null, UPilotMcpServerManager manager = null)
        {
            if (GetSessionBool(UpdateCompletedKey, false) || !GetSessionBool(UpdateInProgressKey, false) ||
                GetSessionString(UpdateOwnerKey, "") != owner || !UPilotUpdateService.IsCurrentRunningOperation(owner) ||
                !UPilotAutomaticUpdateOperation.IsAutomatic(owner)) return false;
            var dispatch = ReadAutomaticUpmDispatch(owner);
            if (dispatch == null || dispatch.terminalStatus != "running" ||
                !(confirmRegistration?.Invoke() ?? UPilotUpdateService.CanConfirmAutomaticPackageRegistration(owner))) return false;
            // This commits only the missing package-registration receipt. Service
            // restoration still enters its original stop/start and guard boundaries.
            CompleteRegisteredPackageUpdate(manager ?? UPilotMcpServerManager.Instance);
            return GetSessionBool(UpdateCompletedKey, false);
        }

        internal static bool PreserveCommittedAutomaticRuntime(string owner,
            Func<bool> activationCommitted = null, Action validateRecovery = null)
        {
            if (!UPilotAutomaticUpdateOperation.IsAutomatic(owner)) return false;
            if (validateRecovery != null) validateRecovery();
            else UPilotUpdateService.RequireAutomaticSideEffect(owner, requireLoadedTarget: true);
            if (!(activationCommitted?.Invoke() ?? UPilotUpdateService.IsAutomaticRuntimeActivationCommitted(owner)))
                throw new InvalidOperationException("原自动更新的服务激活回执缺失或不匹配，未重放激活；请检查当前状态后手动恢复。");
            return true;
        }

        internal static bool RestoreCommittedAutomaticRuntime(string owner, Action restoreOriginalService,
            Func<bool> activationCommitted = null, Action validateRecovery = null)
        {
            if (!PreserveCommittedAutomaticRuntime(owner, activationCommitted, validateRecovery)) return false;
            restoreOriginalService();
            return true;
        }

        internal static string ExpectedPackageRecoveryServerVersion(string owner, Func<string> automaticVersion = null)
        {
            if (!UPilotAutomaticUpdateOperation.IsAutomatic(owner))
                return UPilotMcpUpdateService.CurrentForOperation(owner)?.targetServerVersion ?? "";
            var expected = automaticVersion?.Invoke() ?? UPilotUpdateService.AutomaticExpectedServerVersion(owner);
            if (string.IsNullOrWhiteSpace(expected))
                throw new InvalidOperationException("原自动更新的冻结服务版本缺失，未派发服务恢复。");
            return expected;
        }

        private const string PackageStopKey = "UPilot.PackageStopObservationId";
        private const string NoPackageStopRequired = "no-stop-required";

        public static Task<bool> PrepareForPackageUpdateAsync(
            string targetVersion,
            Action<string, MessageType> notice = null,
            bool installManagedServerAfterUpdate = false,
            string targetServerVersion = "",
            string preparedServerPath = "")
        {
            return PrepareForPackageUpdateAsync(
                targetVersion,
                notice,
                installManagedServerAfterUpdate,
                targetServerVersion,
                preparedServerPath,
                UPilotOccupancyRetryKind.Package,
                "");
        }

        internal static Task<bool> PrepareForPackageUpdateAsync(
            string targetVersion,
            Action<string, MessageType> notice,
            bool installManagedServerAfterUpdate,
            string targetServerVersion,
            string preparedServerPath,
            UPilotOccupancyRetryKind occupancyRetryKind,
            string occupancyRetryIdentifier)
        {
            return PrepareForPackageUpdateAsync(targetVersion, notice, installManagedServerAfterUpdate,
                targetServerVersion, preparedServerPath, occupancyRetryKind, occupancyRetryIdentifier,
                UPilotMcpServerManager.Instance);
        }

        internal static async Task<bool> PrepareForPackageUpdateAsync(
            string targetVersion,
            Action<string, MessageType> notice,
            bool installManagedServerAfterUpdate,
            string targetServerVersion,
            string preparedServerPath,
            UPilotOccupancyRetryKind occupancyRetryKind,
            string occupancyRetryIdentifier,
            UPilotMcpServerManager manager,
            Func<UPilotOccupancyScanResult> scanOccupancy = null)
        {
            if (manager == null) throw new ArgumentNullException(nameof(manager));
            var externalHandoff = occupancyRetryKind == UPilotOccupancyRetryKind.ExternalPackageManager
                ? ReadExternalPackageHandoff() : null;
            if (externalHandoff == null || externalHandoff.targetPackageId != occupancyRetryIdentifier || externalHandoff.targetVersion != targetVersion || externalHandoff.Terminal)
                externalHandoff = null;
            if (externalHandoff != null) ValidateExternalPackageHandoff(externalHandoff, false);
            if (GetSessionBool(UpdateInProgressKey, false) &&
                !UPilotUpdateService.IsCurrentRunningOperation(GetSessionString(UpdateOwnerKey, "")))
                ClearUpdateState();
            if (GetSessionBool(UpdateInProgressKey, false))
            {
                if (installManagedServerAfterUpdate)
                {
                    SetSessionBool(ManagedServerPendingKey, true);
                    if (!string.IsNullOrWhiteSpace(targetServerVersion))
                        SetSessionString(TargetServerVersionKey, targetServerVersion);
                    if (!string.IsNullOrWhiteSpace(preparedServerPath))
                        SetSessionString(PreparedServerPathKey, preparedServerPath);
                }

                var originalStopId = GetSessionString(PackageStopKey, "");
                var owner = manager;
                owner.EnsureInitialServiceRecovery();
                var updateOwner = GetSessionString(UpdateOwnerKey, "");
                var originalStop = owner.FindUpdateStopObservation(originalStopId, updateOwner);
                while (originalStop?.Active == true)
                {
                    await Task.Delay(50);
                    if (!UPilotUpdateService.IsCurrentRunningOperation(updateOwner) ||
                        GetSessionString(UpdateOwnerKey, "") != updateOwner) return false;
                    originalStop = owner.FindUpdateStopObservation(originalStopId, updateOwner);
                }
                return UPilotUpdateService.IsCurrentRunningOperation(updateOwner) && PackageStopAllowsRecovery(out _);
            }

            SetSessionBool(UpdateInProgressKey, true);
            SetSessionString(UpdateOwnerKey, UPilotUpdateService.CurrentOperationId);
            EraseSessionString(PackageStopKey);
            SetSessionBool(UpdateCompletedKey, false);
            EraseSessionBool(RegistrationObservedKey);
            SetSessionString(TargetVersionKey, targetVersion ?? "");
            SetSessionBool(ManagedServerPendingKey, installManagedServerAfterUpdate);
            SetSessionString(TargetServerVersionKey, targetServerVersion ?? "");
            SetSessionString(PreparedServerPathKey, preparedServerPath ?? "");
            UPilotUpdateService.SetOperationPhase(
                UPilotUpdateOperationPhase.StoppingService,
                installManagedServerAfterUpdate
                    ? "正在停止服务，准备更新 UPilot 和 MCP 服务…"
                    : "正在停止服务，准备更新 UPilot 包…",
                targetVersion,
                targetServerVersion);
            var operationId = UPilotUpdateService.CurrentOperationId;
            if (!UPilotUpdateService.IsCurrentRunningOperation(operationId)) return false;
            UPilotUpdateService.RequireAutomaticSideEffect(operationId);
            SetSessionString(UpdateOwnerKey, operationId);
            if (externalHandoff != null)
            {
                externalHandoff.updateOperationId = operationId;
                SaveExternalPackageHandoff(externalHandoff);
                var wait = new RecoveryWait { operationId = externalHandoff.id, updateOperationId = operationId,
                    timeoutSeconds = UPilotTimingSettings.PackageUpdateRecoveryTimeoutSeconds,
                    deadlineUtcMs = externalHandoff.deadlineUtcMs };
                SetSessionString(RestoreWaitKey, JsonUtility.ToJson(wait));
                _restoreWait = wait;
            }
            if (occupancyRetryKind == UPilotOccupancyRetryKind.ExternalPackageManager || UPilotUpdateService.IsMcpUpdateOperation(operationId) ||
                UPilotAutomaticUpdateOperation.IsAutomatic(operationId))
                ScheduleRestore(); // Observe the original budget before waiting for stop or registration.

            notice?.Invoke("正在停止 MCP 服务以更新 UPilot 包…", MessageType.Info);
            var mcp = UPilotMcpUpdateService.CurrentForOperation(operationId);
            var previouslyAttempted = externalHandoff?.stopAttempted == true || mcp?.stopAttempted == true;
            if (mcp != null && !previouslyAttempted)
            {
                UPilotMcpUpdateService.RequireAdmission(mcp, beforeStop: true);
                await UPilotMcpUpdateService.BeforeSideEffectAsync(operationId, "StoppingService");
                UPilotUpdateService.ValidateMcpPreparationContext(mcp, allowTargetPackage: false);
                // Persistence may yield while new work is admitted. Recheck the actual
                // resource owners on this main-thread continuation immediately before Stop.
                UPilotMcpUpdateService.RequireAdmission(mcp, beforeStop: true);
            }
            if (externalHandoff != null)
            {
                externalHandoff.stopAttempted = true;
                SaveExternalPackageHandoff(externalHandoff);
            }
            UPilotUpdateService.RequireAutomaticSideEffect(operationId);
            var admission = UPilotUpdateService.BeginServiceUpdate(manager, UPilotServerStopOrigin.PackageUpdate, operationId,
                externalHandoff?.deadlineUtcMs ?? UPilotUpdateService.UpdateOperationDeadline(operationId), previouslyAttempted,
                externalPackageManager: occupancyRetryKind == UPilotOccupancyRetryKind.ExternalPackageManager);
            if (!admission.Accepted) throw new InvalidOperationException("包更新停止请求未接纳：" + admission.Reason);
            var stopOperationId = admission.OperationId;
            if (externalHandoff != null)
            {
                externalHandoff.stopOperationId = stopOperationId;
                SaveExternalPackageHandoff(externalHandoff);
            }
            UPilotUpdateService.RecordServiceStopOperation(operationId, stopOperationId);
            SetSessionString(PackageStopKey, stopOperationId);
            if (mcp != null) await UPilotMcpUpdateService.RecordServiceOperationsAsync(operationId, stopId: stopOperationId);
            var stop = await manager.ObserveStopOperationAsync(stopOperationId, operationId);
            if (externalHandoff != null) ValidateExternalPackageHandoff(externalHandoff, false);
            if (!UPilotUpdateService.IsCurrentRunningOperation(operationId) ||
                GetSessionString(UpdateOwnerKey, "") != operationId) return false;
            if (stop.StopConfirmed && stop.PortsAvailable && manager.IsStopResultCurrent(stop))
            {
                if (occupancyRetryKind == UPilotOccupancyRetryKind.ExternalPackageManager)
                    ContinueExternalPackageUpdateAfterStop(operationId, manager);
                return true;
            }

            ClearUpdateState();
            var reason = manager.FindUpdateStopObservation(stopOperationId, operationId)?.reason;
            var message = "无法确认 MCP 服务停止和端口释放，已取消包更新。" + (string.IsNullOrEmpty(reason) ? "" : "原因：" + reason);
            var recoveryStarted = UPilotUpdateService.Instance.BeginOccupancyRecovery(
                occupancyRetryKind,
                occupancyRetryIdentifier,
                message,
                scanOccupancy);
            UPilotUpdateService.SetOperationFailed(message, stage: "停止 MCP 服务", operationId: operationId);
            notice?.Invoke(
                recoveryStarted ? message + "请在更新中心查看文件占用证据，关闭相关程序后重试。" : message,
                MessageType.Error);
            return false;
        }

        public static void MarkPackageUpdateCompleted()
        {
            CompleteRegisteredPackageUpdate(UPilotMcpServerManager.Instance);
        }

        internal static void CompleteRegisteredPackageUpdate(UPilotMcpServerManager manager)
        {
            if (!GetSessionBool(UpdateInProgressKey, false))
                return;
            var updateOwner = GetSessionString(UpdateOwnerKey, "");
            if (!UPilotUpdateService.IsCurrentRunningOperation(updateOwner))
                return; // A delayed package callback cannot reopen a terminal update.

            // This is a package-registration receipt, not service success. If registration wins
            // the race, retain it without unlocking assemblies before the original stop finishes.
            SetSessionBool(RegistrationObservedKey, true);
            var external = ExternalHandoffForUpdate(GetSessionString(UpdateOwnerKey, ""));
            if (external != null && !external.registered) return;
            if ((external != null || UPilotUpdateService.Instance.GetOperationStatus().Phase == UPilotUpdateOperationPhase.StoppingService) &&
                (!PackageStopAllowsRecoveryForManager(manager, out _) ||
                 (GetSessionString(PackageStopKey, "") != NoPackageStopRequired &&
                  manager.LifecycleSnapshot.Operation?.Id != GetSessionString(PackageStopKey, "")))) return;

            if (GetSessionBool(UpdateCompletedKey, false))
            {
                if (!_restoreRunning) ScheduleRestore();
                return; // Duplicate registration must not move an active preparation back to WaitingForReload.
            }

            SetSessionBool(UpdateCompletedKey, true);
            var managedPending = GetSessionBool(ManagedServerPendingKey, false);
            UPilotUpdateService.SetOperationPhase(
                UPilotUpdateOperationPhase.WaitingForReload,
                managedPending
                    ? "UPilot 包已更新，等待 Unity 重载后继续更新 MCP 服务…"
                    : "UPilot 包已更新，等待 Unity 重载后恢复服务…");
            if (!UPilotUpdateService.IsCurrentRunningOperation(updateOwner) ||
                GetSessionString(UpdateOwnerKey, "") != updateOwner) return;
            UPilotUpdateService.Instance.CompleteObservedUpmUpdateFromRegistration();
            if (!UPilotUpdateService.IsCurrentRunningOperation(updateOwner) ||
                GetSessionString(UpdateOwnerKey, "") != updateOwner) return;
            ScheduleRestore();
        }

        internal static bool ContinueExternalPackageUpdateAfterStop(string updateOperationId, UPilotMcpServerManager manager)
        {
            // The automatic owner may still be probing/activating its prepared runtime.
            // Only its actual UPM dispatch may open the registration/reload phase.
            if (UPilotUpdateService.IsAutomaticUpdateAwaitingUpmDispatch(updateOperationId)) return false;
            if (!UPilotUpdateService.IsCurrentRunningOperation(updateOperationId) ||
                GetSessionString(UpdateOwnerKey, "") != updateOperationId ||
                !GetSessionBool(UpdateInProgressKey, false)) return false;
            var external = ExternalHandoffForUpdate(updateOperationId);
            var stopId = GetSessionString(PackageStopKey, "");
            if (stopId != NoPackageStopRequired && manager.LifecycleSnapshot.Operation?.Id != stopId) return false;
            if (external != null && (ReadExternalPackageHandoff()?.id != external.id ||
                (stopId != NoPackageStopRequired && (external.stopOperationId != stopId ||
                 manager.LifecycleSnapshot.Operation?.Id != stopId)) ||
                (stopId == NoPackageStopRequired &&
                 (manager.LifecycleSnapshot.Operation?.Id ?? "") != (external.initialServiceOperationId ?? "")))) return false;
            if (!PackageStopAllowsRecoveryForManager(manager, out _)) return false;
            if (manager.FindLifecycleUpdate(updateOperationId)?.Update.Trigger == CodingRiver.UPilot.Lifecycle.LifecycleUpdateTrigger.ExternalPackageManager)
                manager.ObserveExternalUpdatePackageDispatch(updateOperationId);
            if (UPilotUpdateService.Instance.GetOperationStatus().Phase == UPilotUpdateOperationPhase.StoppingService)
                UPilotUpdateService.SetOperationPhase(UPilotUpdateOperationPhase.WaitingForReload,
                    "旧服务已停止，正在等待 Unity 完成包注册和脚本重载…");
            // A subscriber can cancel this operation or start another one when the phase commits.
            if (!UPilotUpdateService.IsCurrentRunningOperation(updateOperationId) ||
                GetSessionString(UpdateOwnerKey, "") != updateOperationId) return false;
            if (external?.registered == true || GetSessionBool(RegistrationObservedKey, false))
                CompleteRegisteredPackageUpdate(manager);
            return true;
        }

        public static bool IsManagedServerUpdatePending =>
            GetSessionBool(ManagedServerPendingKey, false);

        internal static bool IsExternalUpdate(string ownerId) => ExternalHandoffForUpdate(ownerId) != null;

        public static bool HasPendingManagedPackageUpdate =>
            EditorPrefs.GetBool(ProjectPersistentKey(PendingPackageRetryKey), false);

        public static string[] GetPreferenceKeysForCurrentProject()
        {
            return new[]
            {
                ProjectPersistentKey(PendingPackageRetryKey),
                ProjectPersistentKey(PendingTargetVersionKey),
                ProjectPersistentKey(PendingTargetServerVersionKey),
                ProjectPersistentKey(PendingNewServerPathKey),
                ProjectPersistentKey(PendingOldServerPathKey),
                ProjectPersistentKey(PendingOldServerVersionKey),
            };
        }

        public static void MarkManagedPackageUpdatePending(
            string targetVersion,
            string targetServerVersion,
            string newServerPath,
            string oldServerPath,
            string oldServerVersion)
        {
            EditorPrefs.SetBool(ProjectPersistentKey(PendingPackageRetryKey), true);
            EditorPrefs.SetString(ProjectPersistentKey(PendingTargetVersionKey), targetVersion ?? "");
            EditorPrefs.SetString(ProjectPersistentKey(PendingTargetServerVersionKey), targetServerVersion ?? "");
            EditorPrefs.SetString(ProjectPersistentKey(PendingNewServerPathKey), newServerPath ?? "");
            EditorPrefs.SetString(ProjectPersistentKey(PendingOldServerPathKey), oldServerPath ?? "");
            EditorPrefs.SetString(ProjectPersistentKey(PendingOldServerVersionKey), oldServerVersion ?? "");
        }

        public static void ClearPendingManagedPackageUpdate()
        {
            EditorPrefs.DeleteKey(ProjectPersistentKey(PendingPackageRetryKey));
            EditorPrefs.DeleteKey(ProjectPersistentKey(PendingTargetVersionKey));
            EditorPrefs.DeleteKey(ProjectPersistentKey(PendingTargetServerVersionKey));
            EditorPrefs.DeleteKey(ProjectPersistentKey(PendingNewServerPathKey));
            EditorPrefs.DeleteKey(ProjectPersistentKey(PendingOldServerPathKey));
            EditorPrefs.DeleteKey(ProjectPersistentKey(PendingOldServerVersionKey));
        }

        public static void ResetUpdateStateForRepair(bool clearPendingPackageRetry)
        {
            CancelExternalPackageHandoffForUserStop();
            ClearDeferredRepair();
            ClearUpdateState();
            if (clearPendingPackageRetry)
                ClearPendingManagedPackageUpdate();
            Logger.Log("UPDATE",
                "[UPilot] Package update lifecycle state reset for repair." +
                $" clearPendingPackageRetry={clearPendingPackageRetry}");
        }

        internal static void ResetUpdateStateForSourceChannel()
        {
            var hadSessionState = GetSessionBool(UpdateInProgressKey, false) ||
                                  GetSessionBool(RestartPendingKey, false) ||
                                  GetSessionBool(UpdateCompletedKey, false) ||
                                  GetSessionBool(ManagedServerPendingKey, false);
            var hadPersistentState = HasPendingManagedPackageUpdate;
            ClearUpdateState();
            ClearPendingManagedPackageUpdate();
            if (hadSessionState || hadPersistentState)
            {
                Logger.Log("UPDATE",
                    "[UPilot] Cleared package update lifecycle state for source channel." +
                    $" sessionState={hadSessionState}; persistentState={hadPersistentState}");
            }
        }

        public static bool TryGetPendingPackageUpdateNotice(out string message)
        {
            message = "";
            if (!HasPendingManagedPackageUpdate)
                return false;

            var targetVersion = EditorPrefs.GetString(ProjectPersistentKey(PendingTargetVersionKey), "");
            var targetServerVersion = EditorPrefs.GetString(ProjectPersistentKey(PendingTargetServerVersionKey), "");
            var currentUpm = UPilotServerRuntimeService.UpmVersion;
            if (!string.IsNullOrWhiteSpace(targetVersion) &&
                UPilotServerRuntimeService.IsVersionAtLeast(currentUpm, targetVersion))
            {
                ClearPendingManagedPackageUpdate();
                return false;
            }

            var versionText = string.IsNullOrWhiteSpace(targetVersion) ? "最新版本" : targetVersion;
            var serverText = string.IsNullOrWhiteSpace(targetServerVersion) ? "新版本" : targetServerVersion;
            message = $"自动管理服务文件已准备好（目标版本 {serverText}），但 UPilot 包还未完成更新。请打开更新中心继续更新到 {versionText}。";
            return true;
        }

        public static void RestoreAfterFailedUpdate()
        {
            // Failure cleanup does not authorize another service start or replay a former recovery.
            var updateOwner = UPilotUpdateService.CurrentOperationId;
            if (!string.IsNullOrEmpty(updateOwner) && GetSessionString(DeploymentUpdateOwnerKey, "") == updateOwner)
                ClearDeferredRepair();
            var packageOwner = GetSessionString(UpdateOwnerKey, "");
            if (string.IsNullOrEmpty(packageOwner) || packageOwner == updateOwner)
            {
                ClearUpdateState();
                UPilotUpdateService.ClearExternalPackageManagerAbort();
            }
        }

        private static void OnRegisteringPackages(PackageRegistrationEventArgs args)
        {
            try
            {
                var currentPackage = FindUPilotPackage(args.changedFrom);
                var removedPackage = FindUPilotPackage(args.removed);
                var targetPackage = FindUPilotPackage(args.changedTo) ?? FindUPilotPackage(args.added);
                if (removedPackage != null || targetPackage != null) _registrationInProgress = true;
                if (targetPackage != null && RecordAutomaticUpmRegistration(ExternalPackageContext(currentPackage),
                    targetPackage.packageId, targetPackage.version, targetPackage.git?.hash,
                    ExternalPackageContext(targetPackage), registered: false)) return;
                if (UPilotScriptingDefineManager.ShouldRemoveForPackageRegistration(
                        removedPackage != null,
                        targetPackage != null))
                {
                    UPilotScriptingDefineManager.RemoveOwnedDefines();
                }
                if (targetPackage != null && GetSessionBool(UpdateInProgressKey, false) &&
                    GetSessionString(TargetVersionKey, "") != targetPackage.version)
                {
                    var previousOwner = GetSessionString(UpdateOwnerKey, "");
                    ClearUpdateState();
                    UPilotUpdateService.FailUpdateOperation(previousOwner,
                        "UPM 已切换到不同包目标；原更新已结束，未接管其他任务或自动重放停启。", stage: "外部包目标变更");
                    return;
                }
                if (removedPackage == null && currentPackage != null && targetPackage != null &&
                    ShouldManagePackageUpdate(currentPackage) && ShouldManagePackageUpdate(targetPackage) &&
                    !GetSessionBool(UpdateInProgressKey, false))
                {
                    if (ShouldHandleExternalPackageManagerConflict())
                    {
                        Logger.ReportWarning("UPDATE", "[UPilot] 已有其他更新任务；UPM 包替换继续，但本次自动配套不接管其操作，请稍后手动修复。");
                        return;
                    }
                    if (TryCaptureExternalPackageHandoff(currentPackage, targetPackage))
                        _ = ObserveExternalPackagePreparationAsync(targetPackage.version, true, targetPackage.packageId);
                    return;
                }
                if (removedPackage != null || (targetPackage != null &&
                    (currentPackage == null || !ShouldManagePackageUpdate(targetPackage) ||
                     UPilotServerRuntimeService.IsSourcePackage(currentPackage))))
                {
                    var updateOwner = GetSessionBool(UpdateInProgressKey, false)
                        ? GetSessionString(UpdateOwnerKey, "") : "";
                    ClearDeferredRepair();
                    SetSessionString(DeploymentUpdateOwnerKey, updateOwner);
                    SetSessionBool(DeploymentRepairPendingKey, true);
                    EraseSessionBool(DeploymentRepairAttemptedKey);
                    var activeRestart = UPilotMcpServerManager.Instance.CurrentServiceOperation;
                    if (activeRestart?.Active == true && activeRestart.kind == "restart")
                        SetSessionString(DeploymentSupersededOperationKey, activeRestart.id);
                    // No business-idle gate. Keep intent across removal and the next installation.
                    _ = ObserveExternalStopAsync(updateOwner);
                    return;
                }
                if (currentPackage == null || targetPackage == null)
                    return;

                if (!ShouldManagePackageUpdate(targetPackage))
                {
                    UPilotUpdateService.ResetSourceChannelState();
                    return;
                }

                if (UPilotUpdateService.Instance.GetOperationStatus().Phase == UPilotUpdateOperationPhase.Failed)
                {
                    Logger.ReportWarning("UPDATE", "[UPilot] 包注册事件未提供原更新身份，保留已失败的更新结果；UPM 注册继续，但不重新停止或启动服务。请明确重试更新或启动/重启服务。");
                    return;
                }

                var targetVersion = targetPackage.version ?? "";
                var externalConflictMessage = "";
                if (ShouldHandleExternalPackageManagerConflict())
                {
                    externalConflictMessage =
                        UPilotUpdateService.Instance.AbortForExternalPackageManagerUpdate(targetVersion);
                    UPilotMainWindow.OpenWithNotice(externalConflictMessage, MessageType.Warning);
                }

                var installManagedServer = ShouldInstallManagedServerAfterPackageUpdate();
                _ = ObserveExternalPackagePreparationAsync(targetVersion, installManagedServer, targetPackage.packageId ?? "");
            }
            catch (Exception ex)
            {
                _registrationInProgress = false;
                ReportLifecycleError("UPilot 包注册前处理失败", ex);
            }
        }

        private static async Task ObserveExternalStopAsync(string updateOwner)
        {
            try
            {
                var manager = UPilotMcpServerManager.Instance;
                var admission = manager.Stop("package-registration-stop-" + Guid.NewGuid().ToString("N"));
                if (!admission.Accepted) throw new InvalidOperationException("外部包注册停止请求未接纳：" + admission.Reason);
                SetSessionString(PackageStopKey, admission.OperationId);
                await manager.ObserveStopOperationAsync(admission.OperationId);
                // External registration cannot be paused; the recovery gate reads this original result.
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException) return;
                if (string.IsNullOrEmpty(updateOwner))
                    UPilotUpdateService.ReportUpdateFailure("外部包注册停止观察失败", ex, "", "外部包注册停止观察");
                else if (!UPilotUpdateService.IsCurrentRunningOperation(updateOwner))
                    UPilotUpdateService.ReportUpdateFailure("原外部包注册停止观察失败，已保留当前更新结果", ex, updateOwner, "外部包注册停止观察");
                else ReportLifecycleError("外部包注册停止观察失败", ex);
            }
        }

        private static async Task ObserveExternalPackagePreparationAsync(string version, bool managed, string identifier)
        {
            string updateOwner = "";
            var handoff = ReadExternalPackageHandoff();
            if (handoff == null || handoff.targetPackageId != identifier || handoff.targetVersion != version || handoff.Terminal)
                handoff = null;
            if (handoff != null)
            {
                if (_externalPreparationInProgressId == handoff.id) return;
                _externalPreparationInProgressId = handoff.id;
            }
            try
            {
                if (handoff != null)
                {
                    ValidateExternalPackageHandoff(handoff, false);
                    var isManaged = await UPilotServerRuntimeService.Instance.IsManagedReleaseRuntimeAsync();
                    ValidateExternalPackageHandoff(handoff, false);
                    if (!isManaged)
                    {
                        handoff.canceled = true;
                        SaveExternalPackageHandoff(handoff);
                        return;
                    }
                }
                var preparation = PrepareForPackageUpdateAsync(version, null, managed, "", "", UPilotOccupancyRetryKind.ExternalPackageManager, identifier);
                updateOwner = UPilotUpdateService.CurrentOperationId;
                if (handoff != null) handoff.updateOperationId = updateOwner;
                var prepared = await preparation;
                if (handoff != null)
                {
                    ValidateExternalPackageHandoff(handoff, false);
                    if (!prepared) throw new InvalidOperationException("原外部包停止准备未完成，自动配套已结束。");
                    var current = ReadExternalPackageHandoff();
                    if (current.registered) MarkPackageUpdateCompleted();
                }
            }
            catch (Exception ex)
            {
                if (handoff != null)
                {
                    if (!IsCurrentExternalPackageHandoff(handoff)) return;
                    if (ex is OperationCanceledException) CancelExternalPackageHandoffForUserStop();
                    else FailExternalPackageHandoff(handoff, ex.Message);
                    if (GetSessionString(UpdateOwnerKey, "") == handoff.updateOperationId) ClearUpdateState();
                    if (ex is OperationCanceledException && UPilotUpdateService.IsCurrentRunningOperation(handoff.updateOperationId))
                        UPilotUpdateService.SetOperationCancelled(ex.Message, "外部包交接", handoff.updateOperationId);
                }
                if (ex is OperationCanceledException) return;
                if (UPilotUpdateService.IsCurrentRunningOperation(updateOwner))
                    ReportLifecycleError("外部包更新停止观察失败", ex);
                else UPilotUpdateService.ReportUpdateFailure("原外部包更新停止观察失败，已保留当前更新结果", ex, updateOwner, "外部包更新停止观察");
            }
            finally
            {
                if (handoff != null && _externalPreparationInProgressId == handoff.id)
                    _externalPreparationInProgressId = null;
            }
        }

        private static bool PackageStopAllowsRecovery(out bool pending) =>
            PackageStopAllowsRecoveryForManager(UPilotMcpServerManager.Instance, out pending);

        private static bool PackageStopAllowsRecoveryForManager(UPilotMcpServerManager manager, out bool pending)
        {
            var id = GetSessionString(PackageStopKey, "");
            pending = false;
            if (id == NoPackageStopRequired) return true;
            if (string.IsNullOrEmpty(id)) return false;
            manager.EnsureInitialServiceRecovery();
            var record = GetPackageStopObservation(manager, id);
            pending = record?.Active == true;
            return record?.status == "succeeded";
        }

        private static string GetPackageStopOwner(string id) => UPilotUpdateService.GetRecordedServiceStopOwner(id);

        private static ServiceStopObservationRecord GetPackageStopObservation(UPilotMcpServerManager manager, string id)
        {
            if (string.IsNullOrEmpty(id) || id == NoPackageStopRequired) return null;
            var record = manager.FindUpdateStopObservation(id, GetPackageStopOwner(id));
            if (record != null) return record;
            // Package removal/reinstallation has no update transaction. Only its exact accepted request qualifies.
            record = manager.FindStopObservation(id);
            return record != null && manager.LifecycleSnapshot.Requests.Any(receipt =>
                receipt.OperationId == id && receipt.Request?.Kind == LifecycleOperationKind.Stop &&
                receipt.Request.RequestId?.StartsWith("package-registration-stop-", StringComparison.Ordinal) == true &&
                UPilotDeploymentDiagnostics.SamePath(receipt.Request.Scope, record.project)) ? record : null;
        }

        private static void FailUnconfirmedPackageStop(bool repair)
        {
            var updateOwner = repair ? _deferredRepairWait?.updateOperationId : GetSessionString(UpdateOwnerKey, "");
            var id = GetSessionString(PackageStopKey, "");
            var owner = GetPackageStopOwner(id);
            var record = GetPackageStopObservation(UPilotMcpServerManager.Instance, id);
            var message = "旧服务停止未确认，" + (repair ? "包修复" : "包恢复") +
                "已结束。原停止操作=" + (string.IsNullOrEmpty(id) ? "未知（原停止 ID 缺失）" : id) +
                "；更新操作=" + (string.IsNullOrEmpty(owner) ? "未知（原更新 ID 缺失）" : owner) + "；证据=" +
                (record == null ? "未知或身份不匹配" : record.status + "；原因=" + record.reason) + "。";
            if (repair) ClearDeferredRepair(); else ClearUpdateState();
            UPilotUpdateService.FailUpdateOperation(updateOwner, message, stage: repair ? "包修复停止验证" : "包恢复停止验证");
        }

        private static void OnRegisteredPackages(PackageRegistrationEventArgs args)
        {
            try
            {
                var targetPackage = FindUPilotPackage(args.changedTo) ?? FindUPilotPackage(args.added);
                if (targetPackage == null)
                    return;
                if (RecordAutomaticUpmRegistration(ExternalPackageContext(FindUPilotPackage(args.changedFrom)),
                    targetPackage.packageId, targetPackage.version, targetPackage.git?.hash,
                    ExternalPackageContext(targetPackage), registered: true)) return;
                UPilotScriptingDefineManager.EnsureForActiveBuildTarget();
                if (RecordExternalPackageRegistered(targetPackage)) return;
                if (GetSessionBool(DeploymentRepairPendingKey, false))
                {
                    EditorApplication.delayCall += RepairPackageDeployment;
                    return;
                }

                if (!ShouldManagePackageUpdate(targetPackage))
                {
                    UPilotUpdateService.ResetSourceChannelState();
                    return;
                }

                if (UPilotUpdateService.IsCurrentRunningOperation(GetSessionString(UpdateOwnerKey, "")))
                    UPilotUpdateService.ClearOccupancyRecovery();
                MarkPackageUpdateCompleted();
            }
            catch (Exception ex)
            {
                ReportLifecycleError("UPilot 包注册完成处理失败", ex);
            }
            finally { _registrationInProgress = false; }
        }

        private static void RepairPackageDeployment()
        {
            if (!GetSessionBool(DeploymentRepairPendingKey, false) || !UPilotSetupState.IsCompleted ||
                _deferredRepairScheduled || _deferredRepairRunning) return;
            _deferredRepairWait = GetOrCreateRecoveryWait(DeferredRepairWaitKey);
            if (!IsRecoveryUpdateCurrent(DeferredRepairWaitKey, _deferredRepairWait))
            {
                ClearDeferredRepair();
                return;
            }
            if (HasRecoveryWaitExpired(_deferredRepairWait))
            {
                FailDeferredRepairTimeout();
                return;
            }
            _deferredRepairScheduled = true;
            EditorApplication.update += PollDeferredPackageRepair;
        }

        private static void PollDeferredPackageRepair()
        {
            if (!IsCurrentRecoveryWait(DeferredRepairWaitKey, _deferredRepairWait) ||
                !IsRecoveryUpdateCurrent(DeferredRepairWaitKey, _deferredRepairWait) ||
                !GetSessionBool(DeploymentRepairPendingKey, false) || UPilotQuickStart.IsExplicitlyStopped)
            {
                ClearDeferredRepair();
                return;
            }
            if (HasRecoveryWaitExpired(_deferredRepairWait))
            {
                FailDeferredRepairTimeout();
                return;
            }
            // Once submitted, only the original Manager operation supplies the service deadline.
            if (_deferredRepairRunning) return;
            if (_deferredRepairWait.serviceStartAttempted)
            {
                _deferredRepairRunning = true;
                _ = CompleteDeferredPackageRepairAsync(_deferredRepairWait);
                return;
            }
            if (!PackageStopAllowsRecovery(out var stopPending))
            {
                if (!stopPending) FailUnconfirmedPackageStop(repair: true);
                return;
            }
            if (_registrationInProgress || EditorApplication.isCompiling || EditorApplication.isUpdating ||
                EditorApplication.isPlayingOrWillChangePlaymode) return;
            _deferredRepairRunning = true;
            _ = CompleteDeferredPackageRepairAsync(_deferredRepairWait);
        }

        private static bool CanContinueDeferredRepair(RecoveryWait wait)
        {
            if (!IsCurrentRecoveryWait(DeferredRepairWaitKey, wait)) return false;
            if (!IsRecoveryUpdateCurrent(DeferredRepairWaitKey, wait))
            {
                ClearDeferredRepair();
                return false;
            }
            if (UPilotQuickStart.IsExplicitlyStopped)
            {
                ClearDeferredRepair();
                return false;
            }
            if (!HasRecoveryWaitExpired(wait)) return true;
            FailDeferredRepairTimeout();
            return false;
        }

        private static void FailDeferredRepairTimeout()
        {
            var updateOwner = _deferredRepairWait?.updateOperationId;
            ClearDeferredRepair();
            const string message = "Package deployment recovery timed out while waiting for the Editor. Inspect current service state before requesting another repair.";
            UPilotUpdateService.FailUpdateOperation(updateOwner, message, stage: "等待包部署恢复");
        }

        private static async Task CompleteDeferredPackageRepairAsync(RecoveryWait wait)
        {
            try
            {
                if (!CanContinueDeferredRepair(wait)) return;
                if (GetSessionBool(DeploymentRepairAttemptedKey, false) && !wait.serviceStartAttempted)
                    throw new InvalidOperationException("包修复请求缺少原始接纳回执；未派发。");
                if (UPilotServerRuntimeService.IsSourceUpdateChannel())
                    UPilotUpdateService.ResetSourceChannelState();
                else if (!wait.serviceStartAttempted)
                {
                    // A manual UPM replacement may retain the previous managed EXE.
                    // Prepare its exact package release before the first Manager admission.
                    await UPilotServerRuntimeService.Instance.PrepareMatchingServerForRepairAsync(() =>
                    {
                        if (!CanContinueDeferredRepair(wait))
                            throw new OperationCanceledException("原包恢复已结束，未启用配套 Server。");
                    }, wait.deadlineUtcMs);
                    if (!CanContinueDeferredRepair(wait)) return;
                }
                var manager = UPilotMcpServerManager.Instance;
                var operation = await StartOrObserveServiceAsync(DeferredRepairWaitKey, wait, manager);
                var status = await manager.WaitForVerifiedStartupAsync("", operationId: operation.id);
                if (!CanContinueDeferredRepair(wait)) return;
                ClearDeferredRepair();
            }
            catch (Exception ex)
            {
                if (!CanContinueDeferredRepair(wait))
                {
                    if (!(ex is OperationCanceledException))
                        UPilotUpdateService.ReportUpdateFailure("原部署恢复观察失败，已保留当前更新结果", ex,
                            wait.updateOperationId, "部署恢复观察");
                    return;
                }
                ClearDeferredRepair();
                if (UPilotUpdateService.IsCurrentRunningOperation(wait.updateOperationId))
                    ReportLifecycleError("Deferred package service restoration failed", ex);
                else if (!(ex is OperationCanceledException))
                    UPilotUpdateService.ReportUpdateFailure("Deferred package service restoration failed", ex,
                        wait.updateOperationId, "部署恢复观察");
            }
            finally
            {
                if (IsCurrentRecoveryWait(DeferredRepairWaitKey, wait)) _deferredRepairRunning = false;
            }
        }

        internal static void CancelDeferredRepairForUserStop()
        {
            var handoff = ReadExternalPackageHandoff();
            var mcp = UPilotMcpUpdateService.CurrentForOperation(UPilotUpdateService.CurrentOperationId);
            if (mcp?.Active == true)
                UPilotUpdateService.SetOperationCancelled("用户已停止服务，本次 MCP 更新恢复已取消。", "用户停止", mcp.operationId);
            CancelExternalPackageHandoffForUserStop();
            ClearDeferredRepair();
            ClearUpdateState();
            if (handoff != null && UPilotUpdateService.IsCurrentRunningOperation(handoff.updateOperationId))
                UPilotUpdateService.SetOperationCancelled("用户已停止服务，原外部包恢复已取消。", "用户停止", handoff.updateOperationId);
            EditorApplication.delayCall -= RestoreReleaseOrResetSourceState;
            EditorApplication.update -= RestoreExternalPackageHandoffOnEditorUpdate;
        }

        private static void ClearDeferredRepair()
        {
            EditorApplication.update -= PollDeferredPackageRepair;
            EditorApplication.delayCall -= RepairPackageDeployment;
            _deferredRepairScheduled = false;
            _deferredRepairRunning = false;
            _deferredRepairWait = null;
            EraseSessionString(DeferredRepairWaitKey);
            EraseSessionBool(DeploymentRepairPendingKey);
            EraseSessionBool(DeploymentRepairAttemptedKey);
            EraseSessionString(DeploymentUpdateOwnerKey);
            EraseSessionString(DeploymentSupersededOperationKey);
        }

        private static bool ShouldHandleExternalPackageManagerConflict()
        {
            if (GetSessionBool(UpdateInProgressKey, false))
                return false;

            return UPilotUpdateService.Instance.HasActiveUpdateWorkForExternalPackageManagerUpdate();
        }

        internal static bool ShouldManagePackageUpdate(PackageInfo targetPackage)
        {
            return targetPackage != null &&
                   !UPilotServerRuntimeService.IsSourcePackage(targetPackage);
        }

        internal static bool ShouldManagePackageUpdate(PackageSource source, string packageRoot)
        {
            return !UPilotServerRuntimeService.IsSourcePackage(source, packageRoot);
        }

        private static PackageInfo FindUPilotPackage(
            System.Collections.Generic.IEnumerable<PackageInfo> packages)
        {
            if (packages == null)
                return null;

            foreach (var package in packages)
            {
                if (string.Equals(package?.name, PackageName, StringComparison.Ordinal))
                    return package;
            }

            return null;
        }

        private static void ScheduleRestore()
        {
            if (_restartScheduled)
                return;

            _restoreWait = GetOrCreateRecoveryWait(RestoreWaitKey);
            _restartScheduled = true;
            EditorApplication.update += WaitForEditorReady;
        }

        private static void WaitForEditorReady()
        {
            if (!IsRecoveryUpdateCurrent(RestoreWaitKey, _restoreWait))
            {
                ClearUpdateState();
                return;
            }
            if (!IsCurrentRecoveryWait(RestoreWaitKey, _restoreWait) ||
                !GetSessionBool(UpdateInProgressKey, false) || UPilotQuickStart.IsExplicitlyStopped)
            {
                ClearUpdateState();
                return;
            }
            if (HasRecoveryWaitExpired(_restoreWait))
            {
                var updateOwner = _restoreWait.updateOperationId;
                const string message = "Package update recovery timed out while waiting for the Editor. Inspect the current package and service state before retrying.";
                ClearUpdateState();
                UPilotUpdateService.SetOperationFailed(message, stage: "WaitForEditorReady", operationId: updateOwner);
                return;
            }
            var acceptingMcpStop = UPilotMcpUpdateService.CurrentForOperation(_restoreWait.updateOperationId);
            if (acceptingMcpStop != null && string.IsNullOrEmpty(GetSessionString(PackageStopKey, "")) &&
                acceptingMcpStop.sourceDomainId == UPilotUpdateService.McpDomainId)
                return; // The original async stop admission is still persisting its once-only receipt.
            if (!PackageStopAllowsRecovery(out var stopPending))
            {
                if (!stopPending) FailUnconfirmedPackageStop(repair: false);
                return;
            }
            if (!GetSessionBool(UpdateCompletedKey, false))
            {
                var updateOwner = _restoreWait.updateOperationId;
                ContinueExternalPackageUpdateAfterStop(updateOwner, UPilotMcpServerManager.Instance);
                if (!IsCurrentRecoveryWait(RestoreWaitKey, _restoreWait) ||
                    !UPilotUpdateService.IsCurrentRunningOperation(updateOwner)) return;
                var pendingHandoff = ExternalHandoffForUpdate(updateOwner);
                var mcp = UPilotMcpUpdateService.CurrentForOperation(updateOwner);
                if (mcp?.upmDispatchAttempted == true && mcp.sourceDomainId != UPilotUpdateService.McpDomainId &&
                    UPilotPackageIdentity.Version == mcp.targetUpmVersion)
                    CompleteRegisteredPackageUpdate(UPilotMcpServerManager.Instance);
                TryConfirmAutomaticPackageRegistration(updateOwner);
                if (pendingHandoff != null && !_registrationInProgress &&
                    _externalPreparationInProgressId != pendingHandoff.id &&
                    UPilotServerRuntimeService.BridgeRuntimeVersion == pendingHandoff.targetVersion)
                    ResumeExternalPackageHandoff(); // A new domain may have missed registeredPackages.
                if (!GetSessionBool(UpdateCompletedKey, false)) return;
            }
            if (EditorApplication.isCompiling || EditorApplication.isUpdating ||
                ((ExternalHandoffForUpdate(_restoreWait.updateOperationId) != null ||
                  UPilotUpdateService.IsMcpUpdateOperation(_restoreWait.updateOperationId)) && EditorApplication.isPlayingOrWillChangePlaymode))
                return;
            var currentMcp = UPilotMcpUpdateService.CurrentForOperation(_restoreWait.updateOperationId);
            var globalUpdate = UPilotMcpServerManager.Instance.FindLifecycleUpdate(_restoreWait.updateOperationId);
            if (globalUpdate?.Update.RequiresReload == true &&
                globalUpdate.Update.SourceDomainId == UPilotMcpServerManager.LifecycleDomainId) return;
            if (UPilotAutomaticUpdateOperation.IsAutomatic(_restoreWait.updateOperationId) &&
                !UPilotUpdateService.CanConfirmAutomaticPackageRegistration(_restoreWait.updateOperationId)) return;
            if (currentMcp != null && currentMcp.sourceDomainId == UPilotUpdateService.McpDomainId) return;
            var handoff = ExternalHandoffForUpdate(_restoreWait.updateOperationId);
            if (IsExternalPackageAssemblyPending(handoff))
            {
                TryRequestExternalPackageAssemblyReload(handoff);
                return;
            }

            EditorApplication.update -= WaitForEditorReady;
            _restartScheduled = false;
            TryRestoreAfterUpdate();
        }

        private static void TryRestoreAfterUpdate()
        {
            var updateOwner = GetSessionString(UpdateOwnerKey, "");
            try
            {
                TryRestoreAfterUpdateCore();
            }
            catch (Exception ex)
            {
                if (!UPilotUpdateService.IsCurrentRunningOperation(updateOwner))
                {
                    if (!(ex is OperationCanceledException))
                        UPilotUpdateService.ReportUpdateFailure("原包更新恢复失败，已保留当前更新结果", ex,
                            updateOwner, "TryRestoreAfterUpdate");
                    return;
                }
                ClearUpdateState();
                ReportLifecycleError("UPilot 包更新恢复失败", ex);
            }
        }

        private static void TryRestoreAfterUpdateCore()
        {
            if (!GetSessionBool(UpdateCompletedKey, false) || _restoreRunning)
                return;
            UPilotUpdateService.ObserveLifecycleUpdateResult(GetSessionString(UpdateOwnerKey, ""));
            if (!UPilotUpdateService.IsCurrentRunningOperation(GetSessionString(UpdateOwnerKey, "")))
            {
                ClearUpdateState();
                return;
            }

            _restoreWait = GetOrCreateRecoveryWait(RestoreWaitKey);
            if (!IsRecoveryUpdateCurrent(RestoreWaitKey, _restoreWait))
            {
                ClearUpdateState();
                return;
            }
            var automaticOwner = _restoreWait.updateOperationId;
            if (UPilotAutomaticUpdateOperation.IsAutomatic(automaticOwner) &&
                !UPilotUpdateService.CanConfirmAutomaticPackageRegistration(automaticOwner))
            {
                ScheduleRestore();
                return;
            }
            PreserveCommittedAutomaticRuntime(automaticOwner);
            if (_restoreWait.serviceStartAttempted && !UPilotQuickStart.IsExplicitlyStopped)
            {
                RestoreUpdatedServicesAsync(GetSessionString(TargetVersionKey, ""), _restoreWait);
                return;
            }
            if (UPilotQuickStart.IsExplicitlyStopped || HasRecoveryWaitExpired(_restoreWait))
            {
                bool expired = HasRecoveryWaitExpired(_restoreWait);
                var updateOwner = _restoreWait.updateOperationId;
                ClearUpdateState();
                if (expired)
                {
                    const string message = "Package update recovery timed out while waiting for the Editor.";
                    UPilotUpdateService.SetOperationFailed(message, stage: "TryRestoreAfterUpdateCore", operationId: updateOwner);
                }
                return;
            }
            if (!PackageStopAllowsRecovery(out var stopPending))
            {
                if (stopPending) ScheduleRestore();
                else FailUnconfirmedPackageStop(repair: false);
                return;
            }
            if (EditorApplication.isCompiling || EditorApplication.isUpdating ||
                (ExternalHandoffForUpdate(_restoreWait.updateOperationId) != null && EditorApplication.isPlayingOrWillChangePlaymode))
            {
                ScheduleRestore();
                return;
            }
            var handoff = ExternalHandoffForUpdate(_restoreWait.updateOperationId);
            if (IsExternalPackageAssemblyPending(handoff))
            {
                ScheduleRestore();
                TryRequestExternalPackageAssemblyReload(handoff);
                return;
            }
            if (handoff != null) ValidateExternalPackageHandoff(handoff, true);
            var mcpUpdate = UPilotMcpUpdateService.CurrentForOperation(_restoreWait.updateOperationId);
            if (mcpUpdate != null) UPilotUpdateService.ValidateMcpPreparationContext(mcpUpdate, allowTargetPackage: true);

            var globalUpdate = UPilotMcpServerManager.Instance.FindLifecycleUpdate(_restoreWait.updateOperationId);
            if (globalUpdate == null)
                throw new InvalidOperationException("原全局更新记录缺失，未导入旧包恢复记录或重新启动服务。");
            if (globalUpdate.Update.RequiresReload && globalUpdate.Update.SourceDomainId == UPilotMcpServerManager.LifecycleDomainId)
            {
                ScheduleRestore();
                return;
            }
            UPilotMcpServerManager.Instance.ObserveUpdatePackageLoaded(_restoreWait.updateOperationId);
            var shouldRestart = globalUpdate.Update.RestartAfterUpdate;
            var targetVersion = GetSessionString(TargetVersionKey, "");
            var installManagedServer = GetSessionBool(ManagedServerPendingKey, false);
            var targetServerVersion = GetSessionString(TargetServerVersionKey, "");
            var preparedServerPath = GetSessionString(PreparedServerPathKey, "");
            if (!shouldRestart && !installManagedServer)
            {
                var updateOperationId = _restoreWait.updateOperationId;
                ClearUpdateState();
                ClearPendingManagedPackageUpdate();
                UPilotUpdateService.ClearExternalPackageManagerAbort();
                UPilotUpdateService.SetOperationCompleted("UPilot 包已更新", operationId: updateOperationId);
                return;
            }

            var recovery = _restoreWait;
            UPilotProjectConfig.Reload();
            UPilotProjectConfig.ApplyEndpoints(UPilotBridge.Instance);
            var agentConfigurationRefresh = UPilotAgentSetup.RefreshManagedConfigurationAfterPackageUpdate();
            if (!string.Equals(agentConfigurationRefresh, "No changes needed.", StringComparison.Ordinal))
                Logger.Log("UPDATE", "[UPilot] 已自动刷新更新后的 Agent 配置：\n" + agentConfigurationRefresh);
            if (RestoreCommittedAutomaticRuntime(automaticOwner, () =>
                {
                    ClearPendingManagedPackageUpdate();
                    UPilotUpdateService.ClearExternalPackageManagerAbort();
                    RestoreUpdatedServicesAsync(targetVersion, recovery);
                })) return;
            if (mcpUpdate == null && handoff == null && installManagedServer && UPilotServerRuntimeService.Instance.GetConfiguredMode() ==
                UPilotServerRuntimeMode.StandaloneExe)
            {
                // Installation has its own persisted update operation. Do not repeat download/activation after reload.
                ClearUpdateState(preserveRecoveryWait: true);
                ContinueManagedServerUpdateAfterPackage(
                    targetVersion,
                    targetServerVersion,
                    preparedServerPath,
                    shouldRestart,
                    recovery);
                return;
            }

            ClearPendingManagedPackageUpdate();
            UPilotUpdateService.ClearExternalPackageManagerAbort();
            var manager = UPilotMcpServerManager.Instance;
            // Explicit MCP updates already verified and strictly activated their frozen
            // prepared runtime before Add. Retain the package recovery wait so another
            // Domain Reload observes its original Start receipt instead of reactivating.
            if (mcpUpdate == null) manager.ValidateAndAutoFixPath();
            RestoreUpdatedServicesAsync(targetVersion, recovery);
        }

        private static async void RestoreUpdatedServicesAsync(string targetVersion, RecoveryWait recovery)
        {
            if (_restoreRunning || !IsCurrentRecoveryWait(RestoreWaitKey, recovery)) return;
            if (recovery.packageUpdateFailed)
            {
                ClearUpdateState(); // Historical failed-update recovery never authorizes a launch.
                return;
            }
            if (!IsRecoveryUpdateCurrent(RestoreWaitKey, recovery))
            {
                ClearUpdateState();
                return;
            }
            _restoreRunning = true;
            var updateOperationId = recovery.updateOperationId;
            try
            {
                if (!recovery.packageUpdateFailed)
                    UPilotUpdateService.SetOperationPhase(UPilotUpdateOperationPhase.RestartingService,
                        "UPilot 包已更新，正在恢复配套服务", targetVersion);
                if (!UPilotUpdateService.IsCurrentRunningOperation(updateOperationId)) return;
                var manager = UPilotMcpServerManager.Instance;
                var handoff = ExternalHandoffForUpdate(updateOperationId);
                if (handoff != null)
                {
                    ValidateExternalPackageHandoff(handoff, true);
                    if (!recovery.serviceStartAttempted)
                        await PrepareExternalPackageRuntimeAsync(handoff);
                    ValidateExternalPackageHandoff(handoff, true);
                }
                if (!IsCurrentRecoveryWait(RestoreWaitKey, recovery) ||
                    !UPilotUpdateService.IsCurrentRunningOperation(updateOperationId)) return;
                var operation = await StartOrObserveServiceAsync(RestoreWaitKey, recovery, manager);
                if (handoff != null)
                {
                    handoff.serviceStartOperationId = operation.id;
                    SaveExternalPackageHandoff(handoff);
                }
                await manager.ObserveUpdateCompletionAsync(updateOperationId);
                if (handoff != null) ValidateExternalPackageHandoff(handoff, true);
                CompletePackageServiceRestoration(targetVersion, recovery, operation.id, updateOperationId);
            }
            catch (Exception ex)
            {
                if (!IsCurrentRecoveryWait(RestoreWaitKey, recovery) || UPilotQuickStart.IsExplicitlyStopped ||
                    !UPilotUpdateService.IsCurrentRunningOperation(updateOperationId))
                {
                    if (!(ex is OperationCanceledException))
                        UPilotUpdateService.ReportUpdateFailure("原包恢复观察失败，已保留当前更新结果", ex,
                            updateOperationId, "恢复包更新服务");
                    return;
                }
                if (ex is OperationCanceledException && ExternalHandoffForUpdate(updateOperationId) != null)
                {
                    CancelExternalPackageHandoffForUserStop();
                    ClearUpdateState();
                    UPilotUpdateService.SetOperationCancelled(ex.Message, "恢复包更新服务", updateOperationId);
                    return;
                }
                ClearUpdateState();
                ReportLifecycleError(recovery.packageUpdateFailed
                    ? "UPilot 包更新失败，原服务恢复操作也未成功"
                    : "UPilot 包已更新，但原服务恢复操作未成功", ex);
            }
            finally
            {
                if (IsCurrentRecoveryWait(RestoreWaitKey, recovery)) _restoreRunning = false;
            }
        }

        private static void CompletePackageServiceRestoration(string targetVersion, RecoveryWait recovery,
            string serviceOperationId, string updateOperationId)
        {
            if (!IsCurrentRecoveryWait(RestoreWaitKey, recovery) || UPilotQuickStart.IsExplicitlyStopped) return;
            if (recovery.updateOperationId != updateOperationId || !UPilotUpdateService.IsCurrentRunningOperation(updateOperationId))
                return;
            CompleteExternalPackageHandoff(updateOperationId);
            ClearUpdateState();
            if (!recovery.packageUpdateFailed)
                UPilotUpdateService.SetOperationCompleted("UPilot 包已更新并已恢复服务",
                    "恢复服务 serviceOperationId=" + serviceOperationId, updateOperationId);
        }

        internal static void CompleteLifecycleUpdateTask(string ownerId)
        {
            if (GetSessionString(UpdateOwnerKey, "") != ownerId) return;
            CompleteExternalPackageHandoff(ownerId);
            ClearUpdateState();
            ClearPendingManagedPackageUpdate();
            UPilotUpdateService.ClearExternalPackageManagerAbort();
        }

        private static void ReportLifecycleError(string context, Exception ex)
        {
            var operationId = UPilotUpdateService.CurrentOperationId;
            var message = context + "：" + ex.Message;
            UPilotUpdateService.FailUpdateOperation(operationId, message, ex, context);
        }

        private static async void ContinueManagedServerUpdateAfterPackage(
            string targetVersion,
            string targetServerVersion,
            string preparedServerPath,
            bool shouldRestart,
            RecoveryWait recovery)
        {
            if (!IsCurrentRecoveryWait(RestoreWaitKey, recovery) || !IsRecoveryUpdateCurrent(RestoreWaitKey, recovery) ||
                UPilotQuickStart.IsExplicitlyStopped) return;
            var updateOperationId = recovery.updateOperationId;
            try
            {
                UPilotUpdateService.SetOperationPhase(
                    UPilotUpdateOperationPhase.DownloadingService,
                    string.IsNullOrWhiteSpace(preparedServerPath)
                        ? "UPilot 包已更新，正在下载匹配的 MCP 服务…"
                        : "UPilot 包已更新，正在启用已准备好的 MCP 服务…",
                    targetVersion,
                    targetServerVersion);
                if (!UPilotUpdateService.IsCurrentRunningOperation(updateOperationId)) return;
                _ = string.IsNullOrWhiteSpace(preparedServerPath)
                    ? await UPilotUpdateService.Instance.InstallManagedServerAfterPackageUpdateAsync(
                        targetServerVersion,
                        shouldRestart,
                        startupDeadlineUtcMs: recovery.deadlineUtcMs)
                    : await UPilotUpdateService.Instance.ActivatePreparedManagedServerAfterPackageUpdateAsync(
                        preparedServerPath,
                        targetServerVersion,
                        shouldRestart,
                        startupDeadlineUtcMs: recovery.deadlineUtcMs);
                if (!IsCurrentRecoveryWait(RestoreWaitKey, recovery) || UPilotQuickStart.IsExplicitlyStopped ||
                    UPilotUpdateService.CurrentOperationId != updateOperationId) return;
                ClearUpdateState();
                ClearPendingManagedPackageUpdate();
                UPilotUpdateService.ClearExternalPackageManagerAbort();
            }
            catch (Exception ex)
            {
                if (!IsCurrentRecoveryWait(RestoreWaitKey, recovery) || UPilotQuickStart.IsExplicitlyStopped ||
                    !UPilotUpdateService.IsCurrentRunningOperation(updateOperationId))
                {
                    if (!(ex is OperationCanceledException))
                        UPilotUpdateService.ReportUpdateFailure("原服务更新观察失败，已保留当前更新结果", ex,
                            updateOperationId, "ContinueManagedServerUpdateAfterPackage");
                    return;
                }
                ClearUpdateState();
                UPilotUpdateService.ClearExternalPackageManagerAbort();
                UPilotUpdateService.FailUpdateOperation(updateOperationId, "MCP 服务更新失败：" + ex.Message,
                    ex, "ContinueManagedServerUpdateAfterPackage");
            }
        }

        private static bool ShouldInstallManagedServerAfterPackageUpdate()
        {
            return UPilotSetupState.IsCompleted &&
                   UPilotServerRuntimeService.Instance.GetConfiguredMode() ==
                   UPilotServerRuntimeMode.StandaloneExe;
        }

        private static void ClearUpdateState(bool preserveRecoveryWait = false)
        {
            if (!preserveRecoveryWait)
            {
                var handoff = ExternalHandoffForUpdate(GetSessionString(UpdateOwnerKey, ""));
                if (handoff != null) FailExternalPackageHandoff(handoff,
                    "原包更新恢复已结束；未自动重放，请检查当前状态后手动修复。");
            }
            EraseSessionString(PackageStopKey);
            EditorApplication.update -= WaitForEditorReady;
            _restartScheduled = false;
            if (!preserveRecoveryWait)
            {
                EraseSessionString(UpdateOwnerKey);
                _restoreRunning = false;
                _restoreWait = null;
                EraseSessionString(RestoreWaitKey);
            }
            EraseSessionBool(UpdateInProgressKey);
            EraseSessionBool(RestartPendingKey);
            EraseSessionBool(UpdateCompletedKey);
            EraseSessionBool(RegistrationObservedKey);
            EraseSessionString(TargetVersionKey);
            EraseSessionBool(ManagedServerPendingKey);
            EraseSessionString(TargetServerVersionKey);
            EraseSessionString(PreparedServerPathKey);
        }

        private static string ProjectPersistentKey(string key)
        {
            return UPilotPreferences.ProjectKey(key);
        }

        private static bool GetSessionBool(string key, bool defaultValue)
        {
            return SessionState.GetBool(ProjectSessionKey(key), defaultValue);
        }

        private static void SetSessionBool(string key, bool value)
        {
            SessionState.SetBool(ProjectSessionKey(key), value);
        }

        private static void EraseSessionBool(string key)
        {
            SessionState.EraseBool(ProjectSessionKey(key));
        }

        private static string GetSessionString(string key, string defaultValue)
        {
            return SessionState.GetString(ProjectSessionKey(key), defaultValue);
        }

        private static void SetSessionString(string key, string value)
        {
            SessionState.SetString(ProjectSessionKey(key), value);
        }

        private static void EraseSessionString(string key)
        {
            SessionState.EraseString(ProjectSessionKey(key));
        }

        private static string ProjectSessionKey(string key)
        {
            return UPilotPreferences.ProjectKey(key);
        }
    }
}
