// -----------------------------------------------------------------------
// UPilot Editor - release manifest update helpers.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal enum UPilotUpdateOperationPhase
    {
        None,
        StoppingService,
        UpdatingPackage,
        WaitingForReload,
        DownloadingService,
        RestartingService,
        Completed,
        Failed,
        ApplyingUpdate,
        VerifyingUpdate,
    }

    internal enum UPilotOccupancyRetryKind
    {
        None,
        Package,
        ManagedServer,
        PackageAndManagedServer,
        ExternalPackageManager,
    }

    internal enum UPilotUpdateOutcome
    {
        None,
        Succeeded,
        Failed,
        Cancelled,
    }

    internal readonly struct UPilotUpdateOperationStatus
    {
        public UPilotUpdateOperationStatus(
            UPilotUpdateOperationPhase phase,
            string label,
            string message,
            string targetUpmVersion,
            string targetServerVersion, string operationId = "", UPilotUpdateOutcome outcome = UPilotUpdateOutcome.None,
            bool blocksServiceStart = false)
        {
            Phase = phase;
            Label = label ?? "";
            Message = message ?? "";
            TargetUpmVersion = targetUpmVersion ?? "";
            TargetServerVersion = targetServerVersion ?? "";
            OperationId = operationId ?? "";
            Outcome = outcome;
            BlocksServiceStart = blocksServiceStart;
        }

        public UPilotUpdateOperationPhase Phase { get; }
        public string Label { get; }
        public string Message { get; }
        public string TargetUpmVersion { get; }
        public string TargetServerVersion { get; }
        public string OperationId { get; }
        public UPilotUpdateOutcome Outcome { get; }

        public bool IsRunning =>
            Phase != UPilotUpdateOperationPhase.None &&
            Phase != UPilotUpdateOperationPhase.Completed &&
            Phase != UPilotUpdateOperationPhase.Failed;

        public bool BlocksServiceStart { get; }
    }

    internal readonly struct UPilotUpdateReloadGuardStatus
    {
        public UPilotUpdateReloadGuardStatus(
            bool isActive,
            bool isCurrentRuntime,
            string phase,
            string failureMessage,
            long sinceUnixMs)
        {
            IsActive = isActive;
            IsCurrentRuntime = isCurrentRuntime;
            Phase = phase ?? "";
            FailureMessage = failureMessage ?? "";
            SinceUnixMs = sinceUnixMs;
        }

        public bool IsActive { get; }
        public bool IsCurrentRuntime { get; }
        public string Phase { get; }
        public string FailureMessage { get; }
        public long SinceUnixMs { get; }
        public bool HasFailure => !string.IsNullOrWhiteSpace(FailureMessage);
        public bool NeedsRepair => HasFailure || (IsActive && !IsCurrentRuntime);
    }

    internal sealed class UPilotReleaseUpdateCheckStatus
    {
        public bool IsChecking;
        public bool HasUpdate;
        public bool IsSuppressed;
        public string LatestVersion = "";
        public string CurrentUpmVersion = "";
        public string CurrentServerVersion = "";
        public string Message = "";
        public string ErrorMessage = "";
    }

    public sealed partial class UPilotUpdateService
    {
        public static UPilotUpdateService Instance { get; } = new();

        internal const string ServiceStartBlockedMessage = "UPilot 正在更新，服务暂不可启动";
        internal const string ServicePausedForUpdateMessage = "UPilot 正在更新，更新成功后会恢复服务；失败请查看 Console，手动重试。";
        internal const string ForceStoppingServiceMessage = "UPilot 正在更新，检测到服务仍在运行，正在强制停止服务…";
        internal const string ForceStopFailedMessage = "更新期间服务未能停止，请稍候或查看更新中心。";

        private const string OperationPhaseKey = "CodingRiver.UPilot.UpdateService.Phase";
        private const string OperationMessageKey = "CodingRiver.UPilot.UpdateService.Message";
        private const string OperationTargetUpmKey = "CodingRiver.UPilot.UpdateService.TargetUpm";
        private const string OperationTargetServerKey = "CodingRiver.UPilot.UpdateService.TargetServer";
        private const string OperationRuntimeIdKey = "CodingRiver.UPilot.UpdateService.RuntimeId";
        private const string OperationIdKey = "CodingRiver.UPilot.UpdateService.OperationId";
        private const string OperationOutcomeKey = "CodingRiver.UPilot.UpdateService.Outcome";
        private const string StopOwnerOperationKey = "CodingRiver.UPilot.UpdateService.StopOwnerOperation";
        private const string StopManagerOperationKey = "CodingRiver.UPilot.UpdateService.StopManagerOperation";
        private const string StartAttemptRequestKey = "CodingRiver.UPilot.UpdateService.StartAttemptRequest";
        internal static event Action OperationStatusChanged;

        internal static string CurrentOperationId => SessionState.GetString(ProjectKey(OperationIdKey), "");

        internal static bool IsCurrentRunningOperation(string operationId)
        {
            var phase = ReadOperationPhase();
            return !string.IsNullOrEmpty(operationId) && operationId == CurrentOperationId &&
                   phase != UPilotUpdateOperationPhase.None &&
                   phase != UPilotUpdateOperationPhase.Completed && phase != UPilotUpdateOperationPhase.Failed;
        }

        internal static void RecordServiceStopOperation(string updateOperationId, string managerOperationId)
        {
            SessionState.SetString(StopOwnerOperationKey, updateOperationId ?? "");
            SessionState.SetString(StopManagerOperationKey, managerOperationId ?? "");
        }

        internal static bool HasUnconfirmedOwnServiceStop(string updateOperationId)
        {
            if (!HasRecordedServiceStop(updateOperationId)) return false;
            var operation = GetRecordedServiceStopOperation(updateOperationId);
            return operation == null || operation.status != "succeeded";
        }

        internal static bool HasRecordedServiceStop(string updateOperationId) =>
            !string.IsNullOrEmpty(updateOperationId) && SessionState.GetString(StopOwnerOperationKey, "") == updateOperationId;

        internal static string GetRecordedServiceStopOwner(string managerOperationId) =>
            !string.IsNullOrEmpty(managerOperationId) && SessionState.GetString(StopManagerOperationKey, "") == managerOperationId
                ? SessionState.GetString(StopOwnerOperationKey, "") : "";

        internal static ServiceStopObservationRecord GetRecordedServiceStopOperation(string updateOperationId) =>
            HasRecordedServiceStop(updateOperationId)
                ? UPilotMcpServerManager.Instance.FindUpdateStopObservation(
                    SessionState.GetString(StopManagerOperationKey, ""), updateOperationId) : null;
        private const string ReloadGuardActiveKey = "CodingRiver.UPilot.UpdateService.ReloadGuardActive";
        private const string ReloadGuardRuntimeIdKey = "CodingRiver.UPilot.UpdateService.ReloadGuardRuntimeId";
        private const string ReloadGuardPhaseKey = "CodingRiver.UPilot.UpdateService.ReloadGuardPhase";
        private const string ReloadGuardSinceUnixMsKey = "CodingRiver.UPilot.UpdateService.ReloadGuardSinceUnixMs";
        private const string ReloadGuardFailureKey = "CodingRiver.UPilot.UpdateService.ReloadGuardFailure";
        private const string ReloadGuardAutoRefreshBlockedKey = "CodingRiver.UPilot.UpdateService.ReloadGuardAutoRefreshBlocked";
        private const string ReloadGuardAssemblyReloadLockedKey = "CodingRiver.UPilot.UpdateService.ReloadGuardAssemblyReloadLocked";
        private const string ExternalPackageManagerAbortKey = "CodingRiver.UPilot.UpdateService.ExternalPackageManagerAbort";
        private const string OccupancyRecoveryPendingKey = "CodingRiver.UPilot.UpdateService.OccupancyRecoveryPending";
        private const string OccupancyRecoveryKindKey = "CodingRiver.UPilot.UpdateService.OccupancyRecoveryKind";
        private const string OccupancyRecoveryIdentifierKey = "CodingRiver.UPilot.UpdateService.OccupancyRecoveryIdentifier";
        private const string OccupancyRecoveryMessageKey = "CodingRiver.UPilot.UpdateService.OccupancyRecoveryMessage";
        private const string SkipReleaseReminderVersionKey = "CodingRiver.UPilot.UpdateService.SkipReleaseReminderVersion";
        private static readonly string RuntimeId = Guid.NewGuid().ToString("N");
        private static bool _reloadGuardActive;
        private static bool _reloadGuardAutoRefreshBlocked;
        private static bool _reloadGuardAssemblyReloadLocked;

        private UPilotUpmRequestObservation _upmObservation;
        private Action<string, MessageType> _notice;
        private bool _releaseCheckRunning;
        private bool _releaseCheckCompleted;
        private UPilotReleaseUpdateCheckStatus _releaseCheckStatus = new();
        private UPilotReleaseManifest _latestReleaseManifest;
        private CancellationTokenSource _releaseCheckCancellation;
        private long _releaseCheckGeneration = -1;
        internal Func<UPilotGitHubOperationContext, CancellationToken, Task<UPilotReleaseManifest>> ReleaseManifestFetcherForTests;
        private static UPilotOccupancyScanResult _occupancyRecoveryScan;

        static UPilotUpdateService()
        {
            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            EditorApplication.quitting -= OnEditorQuitting;
            EditorApplication.quitting += OnEditorQuitting;
            UPilotGitHubConfiguration.OnChanged += Instance.InvalidateLatestReleaseCheck;
            UPilotAutomaticUpdateOperation.Interrupted += InterruptAutomaticUpdate;
            EditorApplication.update += ObserveLifecycleUpdateTask;
        }

        internal static string[] GetPreferenceKeysForCurrentProject()
        {
            return new[] { SkippedReleaseReminderVersionPreferenceKey };
        }

        internal static string SkippedReleaseReminderVersionPreferenceKey => ProjectKey(SkipReleaseReminderVersionKey);

        internal static string GetSkippedReleaseReminderVersion() =>
            EditorPrefs.GetString(SkippedReleaseReminderVersionPreferenceKey, "").Trim();

        public void CheckForUpdates(Action<string, MessageType> notice)
        {
            try
            {
                if (UPilotServerRuntimeService.IsSourceUpdateChannel())
                    ResetSourceChannelState();

                if (IsUpdateRunning)
                {
                    // Do not start a release manifest check while an update is active; show progress only.
                    if (UPilotUpdateWindow.OpenActiveUpdate(notice))
                        notice?.Invoke("UPilot 正在更新，已显示当前进度，未重新检查更新。", MessageType.Info);
                    return;
                }

                UPilotUpdateWindow.Open(notice);
            }
            catch (Exception ex)
            {
                var message = "打开更新中心失败：" + ex.Message;
                ReportUpdateFailure(message, ex);
                try
                {
                    notice?.Invoke(message, MessageType.Error);
                }
                catch (Exception noticeEx)
                {
                    ReportUpdateFailure("更新错误通知失败", noticeEx);
                }
            }
        }

        internal bool IsUpdateRunning =>
            !UPilotServerRuntimeService.IsSourceUpdateChannel() &&
            GetOperationStatus().IsRunning;

        internal bool IsServiceStartBlocked =>
            UPilotMcpServerManager.Instance.UpdateBlocksServiceStart;

        internal bool HasActiveUpdateWorkForExternalPackageManagerUpdate()
        {
            if (UPilotServerRuntimeService.IsSourceUpdateChannel())
                return false;

            var status = GetOperationStatus();
            var guard = GetReloadGuardStatus();
            var downloadState = UPilotServerRuntimeService.Instance.DownloadState;
            return status.IsRunning ||
                   downloadState.IsRunning ||
                   guard.IsActive ||
                   guard.NeedsRepair;
        }

        internal string AbortForExternalPackageManagerUpdate(string targetVersion)
        {
            var status = GetOperationStatus();
            var guard = GetReloadGuardStatus();
            var downloadState = UPilotServerRuntimeService.Instance.DownloadState;
            var targetText = string.IsNullOrWhiteSpace(targetVersion) ? "未知版本" : targetVersion;
            var message =
                $"检测到你在 UPilot 更新过程中通过 Unity Package Manager 更新 UPilot 包（目标：{targetText}）。" +
                "已取消当前 UPilot 更新任务并释放更新保护，正在尝试切换为 Package Manager 更新恢复流程。";

            CancelUpmObservation("external_package_manager_takeover");
            SessionState.SetBool(ProjectKey(ExternalPackageManagerAbortKey), true);
            if (downloadState.IsRunning)
            {
                Logger.ReportWarning("UPDATE", "[UPilot] Cancelling active MCP download because Package Manager started an UPilot package update.");
                UPilotServerRuntimeService.Instance.CancelDownload();
            }

            var context = $"external_package_manager_takeover TargetVersion={targetText}" +
                          $" label={status.Label} downloadRunning={downloadState.IsRunning}" +
                          $" reloadGuardActive={guard.IsActive} reloadGuardCurrentRuntime={guard.IsCurrentRuntime}" +
                          $" reloadGuardPhase={guard.Phase}";
            SetOperationFailed(message, stage: context, operationId: status.OperationId);
            return message;
        }

        internal static bool IsExternalPackageManagerAbortActive()
        {
            return SessionState.GetBool(ProjectKey(ExternalPackageManagerAbortKey), false);
        }

        internal static void ClearExternalPackageManagerAbort()
        {
            SessionState.EraseBool(ProjectKey(ExternalPackageManagerAbortKey));
        }

        internal bool HasOccupancyRecovery =>
            SessionState.GetBool(ProjectKey(OccupancyRecoveryPendingKey), false);

        internal UPilotOccupancyScanResult GetOccupancyRecoveryScan(bool refresh = false)
        {
            if (!HasOccupancyRecovery)
                return null;
            if (refresh || _occupancyRecoveryScan == null)
            {
                _occupancyRecoveryScan = UPilotProcessOccupancyService.Scan(
                    UPilotMcpServerManager.Instance.GetUpdateOccupancyResourcePaths());
            }
            return _occupancyRecoveryScan;
        }

        internal bool BeginOccupancyRecovery(
            UPilotOccupancyRetryKind retryKind,
            string retryIdentifier,
            string failureMessage,
            Func<UPilotOccupancyScanResult> scanOccupancy = null)
        {
            var scan = scanOccupancy != null ? scanOccupancy() : UPilotProcessOccupancyService.Scan(
                UPilotMcpServerManager.Instance.GetUpdateOccupancyResourcePaths());
            if (scan.IsComplete && scan.Processes.Count == 0)
                return false;

            _occupancyRecoveryScan = scan;
            SessionState.SetBool(ProjectKey(OccupancyRecoveryPendingKey), true);
            SessionState.SetString(ProjectKey(OccupancyRecoveryKindKey), retryKind.ToString());
            SessionState.SetString(ProjectKey(OccupancyRecoveryIdentifierKey), retryIdentifier ?? "");
            SessionState.SetString(ProjectKey(OccupancyRecoveryMessageKey), failureMessage ?? "");
            Logger.ReportWarning("UPDATE",
                "[UPilot] 更新失败，已保留本次写入资源的只读占用诊断。" +
                $"\nReason={failureMessage}\nRetry={retryKind}\n" + UPilotProcessOccupancyService.BuildReport(scan));
            return true;
        }

        internal string GetOccupancyRecoveryMessage()
        {
            return SessionState.GetString(ProjectKey(OccupancyRecoveryMessageKey), "更新失败，请查看文件使用诊断。");
        }

        internal void CancelOccupancyRecovery()
        {
            var reason = GetOccupancyRecoveryMessage();
            ClearOccupancyRecovery();
            if (IsCurrentRunningOperation(CurrentOperationId))
                SetOperationCancelled("已取消更新：" + reason, "occupancy_recovery",
                    terminalPhase: UPilotUpdateOperationPhase.Failed);
            else
                RunAfterUpdateCommit(CurrentOperationId, "记录占用恢复取消", () =>
                    Logger.Log("UPDATE", $"operationId={CurrentOperationId} event=recovery_cancelled {reason}"));
        }

        internal bool RetryUpdateAfterOccupancyCheck(out string message)
        {
            var scan = GetOccupancyRecoveryScan(refresh: true);
            if (scan == null || !scan.IsComplete)
            {
                message = scan == null ? "没有待重试的更新，请重新执行更新。"
                    : "占用查询未完成，请刷新诊断后重试。";
                return false;
            }
            var retryKind = ReadOccupancyRetryKind();
            var identifier = SessionState.GetString(ProjectKey(OccupancyRecoveryIdentifierKey), "");
            if (retryKind == UPilotOccupancyRetryKind.None || !Enum.IsDefined(typeof(UPilotOccupancyRetryKind), retryKind) ||
                (retryKind == UPilotOccupancyRetryKind.ExternalPackageManager && string.IsNullOrWhiteSpace(identifier)))
            {
                message = "原更新目标不可用，请重新执行更新。";
                return false;
            }
            ClearOccupancyRecovery();
            StartOccupancyRecoveryRetry(retryKind, identifier);
            message = "已按请求重试更新。";
            return true;
        }

        private void StartOccupancyRecoveryRetry(UPilotOccupancyRetryKind retryKind, string identifier)
        {
            switch (retryKind)
            {
                case UPilotOccupancyRetryKind.Package:
                    UpdateUpmFromManifest(null);
                    break;
                case UPilotOccupancyRetryKind.ManagedServer:
                    UpdateManagedServerAndRestart(null);
                    break;
                case UPilotOccupancyRetryKind.PackageAndManagedServer:
                    UpdateFromManifest(true, true, null);
                    break;
                case UPilotOccupancyRetryKind.ExternalPackageManager:
                    RetryExternalPackageManagerUpdate(identifier);
                    break;
                default:
                    SetOperationFailed("无法确定占用恢复后的更新目标，请重新执行更新。");
                    break;
            }
        }

        private async void RetryExternalPackageManagerUpdate(string identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier))
            {
                ReportUpdateFailure("无法读取 Unity Package Manager 的原始更新目标，请在 Package Manager 中重新更新。");
                return;
            }
            SetOperationPhase(UPilotUpdateOperationPhase.StoppingService, "正在准备重试 Unity Package Manager 更新…");
            var operationId = CurrentOperationId;
            if (!IsCurrentRunningOperation(operationId)) return;
            try
            {
                var prepared = await UPilotPackageUpdateLifecycle.PrepareForPackageUpdateAsync(
                    "", null, false, "", "",
                    UPilotOccupancyRetryKind.ExternalPackageManager, identifier);
                if (!IsCurrentRunningOperation(operationId) || !prepared) return;
                SetOperationPhase(UPilotUpdateOperationPhase.UpdatingPackage, "正在重试 Unity Package Manager 更新…");
                BeginUpmObservation(identifier);
            }
            catch (Exception ex)
            {
                FailUpdateOperation(operationId, "重试 Unity Package Manager 更新失败：" + ex.Message, ex);
            }
        }

        private static UPilotOccupancyRetryKind ReadOccupancyRetryKind()
        {
            var raw = SessionState.GetString(ProjectKey(OccupancyRecoveryKindKey), "");
            return Enum.TryParse(raw, out UPilotOccupancyRetryKind kind) ? kind : UPilotOccupancyRetryKind.None;
        }

        internal static void ClearOccupancyRecovery()
        {
            _occupancyRecoveryScan = null;
            SessionState.EraseBool(ProjectKey(OccupancyRecoveryPendingKey));
            SessionState.EraseString(ProjectKey(OccupancyRecoveryKindKey));
            SessionState.EraseString(ProjectKey(OccupancyRecoveryIdentifierKey));
            SessionState.EraseString(ProjectKey(OccupancyRecoveryMessageKey));
        }

        internal void EnsureLatestReleaseCheck(bool force = false)
        {
            if (UPilotServerRuntimeService.IsSourceUpdateChannel())
            {
                ResetSourceChannelState();
                return;
            }

            UPilotGitHubOperationContext context;
            try { context = UPilotGitHubConfiguration.Capture(); }
            catch (UPilotGitHubConfigurationException ex)
            {
                InvalidateLatestReleaseCheck();
                _releaseCheckStatus.ErrorMessage = ex.Message;
                return;
            }
            if (_releaseCheckGeneration != context.Generation) InvalidateLatestReleaseCheck();
            if (!force && (_releaseCheckRunning || _releaseCheckCompleted))
                return;
            if (GetOperationStatus().IsRunning || UPilotServerRuntimeService.Instance.DownloadState.IsRunning)
                return;

            _ = CheckLatestReleaseSilentlyAsync(context);
        }

        internal UPilotReleaseUpdateCheckStatus GetLatestReleaseCheckStatus()
        {
            if (_latestReleaseManifest == null)
                return GetLatestReleaseCheckStatus("", "", default);

            var mode = UPilotServerRuntimeService.Instance.GetConfiguredMode();
            return GetLatestReleaseCheckStatus(
                UPilotServerRuntimeService.UpmVersion, GetCurrentServerVersion(mode), mode);
        }

        internal UPilotReleaseUpdateCheckStatus GetLatestReleaseCheckStatus(
            string currentUpmVersion, string currentServerVersion, UPilotServerRuntimeMode mode)
        {
            var manifest = _latestReleaseManifest;
            if (manifest != null)
            {
                var target = SelectUpdateTarget(manifest, currentUpmVersion, currentServerVersion,
                    mode == UPilotServerRuntimeMode.StandaloneExe);
                var packageNeedsUpdate = target.Package;
                var serverNeedsUpdate = target.Server && !target.ServerUnknown;
                var latestVersion = packageNeedsUpdate && !string.IsNullOrWhiteSpace(manifest.UpmVersion)
                    ? manifest.UpmVersion
                    : manifest.ServerVersion;

                return new UPilotReleaseUpdateCheckStatus
                {
                    IsChecking = _releaseCheckStatus.IsChecking,
                    HasUpdate = packageNeedsUpdate || serverNeedsUpdate,
                    IsSuppressed = IsReleaseReminderSuppressed(latestVersion),
                    LatestVersion = latestVersion,
                    CurrentUpmVersion = currentUpmVersion,
                    CurrentServerVersion = currentServerVersion,
                    Message = BuildReleaseReminderMessage(
                        latestVersion, currentUpmVersion, currentServerVersion, packageNeedsUpdate, serverNeedsUpdate),
                    ErrorMessage = _releaseCheckStatus.ErrorMessage,
                };
            }

            return new UPilotReleaseUpdateCheckStatus
            {
                IsChecking = _releaseCheckStatus.IsChecking,
                HasUpdate = _releaseCheckStatus.HasUpdate,
                IsSuppressed = IsReleaseReminderSuppressed(_releaseCheckStatus.LatestVersion),
                LatestVersion = _releaseCheckStatus.LatestVersion,
                CurrentUpmVersion = _releaseCheckStatus.CurrentUpmVersion,
                CurrentServerVersion = _releaseCheckStatus.CurrentServerVersion,
                Message = _releaseCheckStatus.Message,
                ErrorMessage = _releaseCheckStatus.ErrorMessage,
            };
        }

        internal void SuppressLatestReleaseReminder(string version)
        {
            if (string.IsNullOrWhiteSpace(version))
                return;

            var skippedVersion = version.Trim();
            EditorPrefs.SetString(SkippedReleaseReminderVersionPreferenceKey, skippedVersion);
            ApplyVerifiedSkippedReleaseReminderVersion(skippedVersion);
        }

        internal void ApplyVerifiedSkippedReleaseReminderVersion(string version)
        {
            var skippedVersion = (version ?? "").Trim();
            _releaseCheckStatus.IsSuppressed = !string.IsNullOrWhiteSpace(_releaseCheckStatus.LatestVersion) &&
                string.Equals(_releaseCheckStatus.LatestVersion.Trim(), skippedVersion, StringComparison.OrdinalIgnoreCase);
        }

        internal UPilotUpdateOperationStatus GetOperationStatus(UPilotDownloadState downloadState = null)
            => ReadOperationSnapshot(downloadState ?? UPilotServerRuntimeService.Instance.DownloadState);

        private static void ObserveLifecycleUpdateTask()
        {
            var ownerId = CurrentOperationId;
            if (!IsCurrentRunningOperation(ownerId)) return;
            try
            {
                ObserveLifecycleUpdateResult(ownerId);
                if (!IsCurrentRunningOperation(ownerId)) return;
                ObserveInterruptedUpdateTask();
            }
            catch (Exception error) { FailUpdateOperation(ownerId, "更新任务恢复失败：" + error.Message, error, "更新恢复"); }
        }

        private static void ObserveInterruptedUpdateTask()
        {
            var phase = ReadOperationPhase();
            RecoverInterruptedReloadGuardIfNeeded(phase);
            phase = ReadOperationPhase();
            var downloadState = UPilotServerRuntimeService.Instance.DownloadState;
            var showDownload = downloadState.IsRunning &&
                               phase != UPilotUpdateOperationPhase.Failed && phase != UPilotUpdateOperationPhase.Completed;
            if (!showDownload && IsMemoryBoundUpdatePhase(phase) && IsOperationFromPreviousRuntime() &&
                     !CanObserveMcpUpdateAfterReload() && !CanObserveAutomaticUpdateAfterReload() && !CanObserveGlobalUpdateAfterReload())
            {
                FailStaleMemoryBoundOperation(phase);
            }
        }

        // Projection only. Recovery is driven by Editor updates, never by an MCP query.
        internal UPilotUpdateOperationStatus ReadOperationSnapshot(UPilotDownloadState downloadState = null)
        {
            var phase = ReadOperationPhase();
            bool showDownload = downloadState?.IsRunning == true &&
                phase != UPilotUpdateOperationPhase.Completed && phase != UPilotUpdateOperationPhase.Failed;
            if (showDownload) phase = UPilotUpdateOperationPhase.DownloadingService;
            phase = ProjectLifecycleUpdatePhase(phase, CurrentOperationId);
            var message = SessionState.GetString(ProjectKey(OperationMessageKey), "");
            if (showDownload)
                message = FormatDownloadProgressLabel(downloadState);

            return new UPilotUpdateOperationStatus(
                phase,
                BuildOperationLabel(phase),
                message,
                SessionState.GetString(ProjectKey(OperationTargetUpmKey), ""),
                SessionState.GetString(ProjectKey(OperationTargetServerKey), ""),
                SessionState.GetString(ProjectKey(OperationIdKey), ""),
                ReadOperationOutcome(), UPilotMcpServerManager.Instance.UpdateBlocksServiceStart);
        }

        internal static UPilotUpdateReloadGuardStatus GetReloadGuardStatus()
        {
            var active = _reloadGuardActive || SessionState.GetBool(ProjectKey(ReloadGuardActiveKey), false);
            var runtimeId = SessionState.GetString(ProjectKey(ReloadGuardRuntimeIdKey), "");
            var phase = SessionState.GetString(ProjectKey(ReloadGuardPhaseKey), "");
            var failure = SessionState.GetString(ProjectKey(ReloadGuardFailureKey), "");
            var sinceText = SessionState.GetString(ProjectKey(ReloadGuardSinceUnixMsKey), "0");
            long.TryParse(sinceText, out var sinceUnixMs);
            return new UPilotUpdateReloadGuardStatus(
                active,
                !string.IsNullOrWhiteSpace(runtimeId) &&
                string.Equals(runtimeId, RuntimeId, StringComparison.Ordinal),
                phase,
                failure,
                sinceUnixMs);
        }

        internal static string GetReloadGuardNotice(UPilotUpdateReloadGuardStatus status, bool compact)
        {
            if (status.HasFailure)
                return status.FailureMessage;
            if (!status.IsActive)
                return "";
            return compact
                ? "正在保护更新流程：Unity 自动刷新/脚本重载已暂时拦截，更新完成后会自动恢复。"
                : "正在保护更新流程：Unity 自动刷新/脚本重载已暂时拦截。修改代码会在更新完成后自动刷新/重载，请暂时不要手动刷新。";
        }

        internal static bool ShouldShowRepairUpdateStateButton(
            UPilotUpdateOperationStatus status,
            UPilotUpdateReloadGuardStatus guardStatus)
        {
            if (status.IsRunning || guardStatus.IsActive || guardStatus.NeedsRepair)
                return true;
            return status.Phase == UPilotUpdateOperationPhase.Failed &&
                   status.Message.IndexOf("重载", StringComparison.Ordinal) >= 0;
        }

        internal static string GetRepairUpdateStateButtonLabel(
            UPilotUpdateOperationStatus status, UPilotUpdateReloadGuardStatus guardStatus) =>
            status.IsRunning || guardStatus.IsActive ? "取消更新并解除保护" : "修复更新状态";

        internal void InvalidateLatestReleaseCheck()
        {
            var cancellation = _releaseCheckCancellation;
            _releaseCheckCancellation = null;
            _releaseCheckRunning = false;
            _releaseCheckCompleted = false;
            _releaseCheckGeneration = -1;
            _releaseCheckStatus = new UPilotReleaseUpdateCheckStatus();
            _latestReleaseManifest = null;
            cancellation?.Cancel();
        }

        private bool IsCurrentReleaseCheck(CancellationTokenSource cancellation, UPilotGitHubOperationContext context) =>
            ReferenceEquals(_releaseCheckCancellation, cancellation) && !cancellation.IsCancellationRequested && context.IsCurrent;

        internal async Task CheckLatestReleaseSilentlyAsync(UPilotGitHubOperationContext context)
        {
            // A forced check supersedes its predecessor. The old finally owns only its
            // own CTS and cannot complete or clear the replacement check.
            InvalidateLatestReleaseCheck();
            if (!context.IsCurrent) return;
            var cancellation = new CancellationTokenSource();
            _releaseCheckCancellation = cancellation;
            _releaseCheckGeneration = context.Generation;

            _releaseCheckRunning = true;
            _releaseCheckStatus = new UPilotReleaseUpdateCheckStatus { IsChecking = true };
            try
            {
                var fetch = ReleaseManifestFetcherForTests;
                var manifest = fetch != null
                    ? await fetch(context, cancellation.Token)
                    : await UPilotServerRuntimeService.Instance.FetchReleaseManifestAsync(
                        UPilotServerRuntimeService.ResolveManifestUrl(), cancellation.Token, context);
                if (!IsCurrentReleaseCheck(cancellation, context)) return;
                _latestReleaseManifest = manifest;
            }
            catch (Exception ex)
            {
                if (!IsCurrentReleaseCheck(cancellation, context)) return;
                LogUpdateError("自动检查更新失败：" + ex.Message, ex);
                _releaseCheckStatus = new UPilotReleaseUpdateCheckStatus
                {
                    ErrorMessage = ex.Message,
                };
            }
            finally
            {
                if (IsCurrentReleaseCheck(cancellation, context))
                {
                    _releaseCheckCancellation = null;
                    _releaseCheckStatus.IsChecking = false;
                    _releaseCheckRunning = false;
                    _releaseCheckCompleted = true;
                }
                cancellation.Dispose();
            }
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

        private static bool IsReleaseReminderSuppressed(string version)
        {
            if (string.IsNullOrWhiteSpace(version))
                return false;
            var skipped = GetSkippedReleaseReminderVersion();
            return string.Equals(skipped, version.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        private static string BuildReleaseReminderMessage(
            string latestVersion,
            string currentUpm,
            string currentServer,
            bool packageNeedsUpdate,
            bool serverNeedsUpdate)
        {
            if (packageNeedsUpdate && serverNeedsUpdate)
                return $"当前 {currentUpm}，最新 {latestVersion}，UPilot 包和 MCP 服务都有更新。";
            if (packageNeedsUpdate)
                return $"当前 {currentUpm}，最新 {latestVersion}，正式版可用。";
            if (serverNeedsUpdate)
                return $"当前服务 {currentServer}，最新 {latestVersion}，MCP 服务可更新。";
            return "";
        }

        private static bool CompleteIfSourceUpdateChannel(Action<string, MessageType> notice)
        {
            if (!UPilotServerRuntimeService.IsSourceUpdateChannel())
                return false;

            var message = "开发/source 通道仅使用本机 Python，不执行自动管理服务或包更新。正式对外版本请通过 v* tag 发布。";
            ResetSourceChannelState();
            notice?.Invoke(message, MessageType.Info);
            return true;
        }

        private static void HandleUnexpectedUpdateException(
            string context,
            Exception ex,
            Action<string, MessageType> notice,
            string operationId)
        {
            var message = context + "：" + ex.Message;
            if (!FailUpdateOperation(operationId, message, ex, context)) return;
            try
            {
                notice?.Invoke(message, ex is OperationCanceledException ? MessageType.Info : MessageType.Error);
            }
            catch (Exception noticeEx)
            {
                ReportUpdateFailure("更新错误通知失败", noticeEx);
            }
        }

        private static void LogUpdateError(string message, Exception ex)
        {
            ReportUpdateFailure(message, ex);
        }

        private static string UpdateDiagnosticScope => "update|" + SessionState.GetString(ProjectKey(OperationIdKey), "");

        internal static void ReportUpdateFailure(string message, Exception exception = null,
            string operationId = null, string stage = null)
        {
            operationId ??= CurrentOperationId;
            var phase = ReadOperationPhase();
            Logger.ReportFailure("UPDATE", $"operationId={operationId} phase={stage ?? phase.ToString()} {message}",
                exception, "update|" + operationId,
                terminal: operationId != CurrentOperationId ||
                          phase == UPilotUpdateOperationPhase.Completed || phase == UPilotUpdateOperationPhase.Failed);
        }

        internal static bool FailUpdateOperation(string operationId, string message, Exception exception = null,
            string stage = null)
        {
            var current = IsCurrentRunningOperation(operationId);
            var failureStage = stage ?? (current ? ReadOperationPhase().ToString() : "late_callback");
            if (current)
            {
                if (exception is OperationCanceledException)
                    SetOperationCancelled(message, failureStage, operationId, UPilotUpdateOperationPhase.Failed);
                else
                    SetOperationFailed(message, exception, failureStage, operationId);
            }
            else if (!(exception is OperationCanceledException))
                ReportUpdateFailure(message, exception, operationId, failureStage);
            return current;
        }

        public async void UpdateManagedServerAndRestart(Action<string, MessageType> notice)
        {
            string operationId = "";
            try
            {
                var update = UpdateManagedServerAndRestartAsync(notice);
                operationId = CurrentOperationId;
                await update;
            }
            catch (Exception ex)
            {
                HandleUnexpectedUpdateException("更新 MCP 服务失败", ex, notice, operationId);
            }
        }

        private async Task UpdateManagedServerAndRestartAsync(Action<string, MessageType> notice)
        {
            _notice = notice;
            if (CompleteIfSourceUpdateChannel(notice))
                return;

            SetOperationPhase(UPilotUpdateOperationPhase.StoppingService, "正在准备更新 MCP 服务…");
            var operationId = CurrentOperationId;
            if (!IsCurrentRunningOperation(operationId)) return;
            UPilotReleaseManifest manifest;
            try
            {
                manifest = await UPilotServerRuntimeService.Instance.FetchReleaseManifestAsync();
                if (!IsCurrentRunningOperation(operationId)) return;
            }
            catch (Exception ex)
            {
                var message = "读取发布清单失败：" + ex.Message;
                if (FailUpdateOperation(operationId, message, ex, "读取发布清单"))
                    notice?.Invoke(message, ex is OperationCanceledException ? MessageType.Info : MessageType.Error);
                return;
            }

            var currentUpm = UPilotServerRuntimeService.UpmVersion;
            if (!UPilotServerRuntimeService.IsVersionAtLeast(currentUpm, manifest.MinCompatibleUpm))
            {
                var message = $"请先将 UPilot 包更新到 {manifest.MinCompatibleUpm} 或更高版本";
                FailUpdateOperation(operationId, message);
                notice?.Invoke(message, MessageType.Warning);
                return;
            }

            await InstallManagedServerAndRestartAsync(
                manifest.ServerVersion,
                shouldRestart: UPilotSetupState.IsCompleted,
                stopFirst: true,
                notice: notice);
        }

        public async void UpdateFromManifest(
            bool updatePackage,
            bool updateManagedServer,
            Action<string, MessageType> notice)
        {
            string operationId = "";
            try
            {
                var update = UpdateFromManifestAsync(updatePackage, updateManagedServer, notice);
                operationId = CurrentOperationId;
                await update;
            }
            catch (Exception ex)
            {
                HandleUnexpectedUpdateException("更新失败", ex, notice, operationId);
            }
        }

        private async Task UpdateFromManifestAsync(
            bool updatePackage,
            bool updateManagedServer,
            Action<string, MessageType> notice)
        {
            _notice = notice;
            if (CompleteIfSourceUpdateChannel(notice))
                return;

            SetOperationPhase(UPilotUpdateOperationPhase.StoppingService, "正在读取更新信息…");
            var operationId = CurrentOperationId;
            if (!IsCurrentRunningOperation(operationId)) return;
            UPilotReleaseManifest manifest;
            try
            {
                manifest = await UPilotServerRuntimeService.Instance.FetchReleaseManifestAsync();
                if (!IsCurrentRunningOperation(operationId)) return;
            }
            catch (Exception ex)
            {
                var message = "读取发布清单失败：" + ex.Message;
                if (FailUpdateOperation(operationId, message, ex, "读取发布清单"))
                    notice?.Invoke(message, ex is OperationCanceledException ? MessageType.Info : MessageType.Error);
                return;
            }

            SetOperationTargets(manifest.UpmVersion, manifest.ServerVersion);
            if (updatePackage)
            {
                var preparedServerPath = "";
                if (updateManagedServer || manifest.UpilotUpdateProtocolVersion == 2)
                {
                    var prepared = await InstallManagedServerBeforePackageUpdateAsync(manifest, notice);
                    if (prepared == null || !IsCurrentRunningOperation(operationId))
                        return;
                    preparedServerPath = prepared.TargetPath;
                }

                await StartPackageUpdateAsync(manifest, updateManagedServer || manifest.UpilotUpdateProtocolVersion == 2,
                    notice, preparedServerPath);
                return;
            }

            if (updateManagedServer)
            {
                var currentUpm = UPilotServerRuntimeService.UpmVersion;
                if (!UPilotServerRuntimeService.IsVersionAtLeast(currentUpm, manifest.MinCompatibleUpm))
                {
                    var message = $"请先将 UPilot 包更新到 {manifest.MinCompatibleUpm} 或更高版本";
                    FailUpdateOperation(operationId, message);
                    notice?.Invoke(message, MessageType.Warning);
                    return;
                }

                await InstallManagedServerAndRestartAsync(
                    manifest.ServerVersion,
                    shouldRestart: UPilotSetupState.IsCompleted,
                    stopFirst: true,
                    notice: notice);
                return;
            }

            SetOperationCompleted("已是最新版本", operationId: operationId);
            notice?.Invoke("已是最新版本", MessageType.Info);
        }

        internal async Task<bool> InstallManagedServerAfterPackageUpdateAsync(
            string expectedServerVersion,
            bool shouldRestart,
            Action<string, MessageType> notice = null,
            long startupDeadlineUtcMs = 0)
        {
            if (CompleteIfSourceUpdateChannel(notice))
                return false;

            var operationId = CurrentOperationId;
            if (!IsCurrentRunningOperation(operationId)) return false;

            try
            {
                expectedServerVersion = ResolveManagedServerVersionAfterPackageUpdate(
                    expectedServerVersion, UPilotServerRuntimeService.ReadBridgePackageVersion());
                if (!IsCurrentRunningOperation(operationId)) return false;
                SetOperationTargets(expectedServerVersion, expectedServerVersion);
            }
            catch (Exception ex)
            {
                var message = "确认当前包配套服务版本失败：" + ex.Message;
                if (FailUpdateOperation(operationId, message, ex, "确认配套服务版本"))
                    notice?.Invoke(message, ex is OperationCanceledException ? MessageType.Info : MessageType.Error);
                return false;
            }

            return await InstallManagedServerAndRestartAsync(
                expectedServerVersion,
                shouldRestart,
                stopFirst: false,
                notice: notice,
                startupDeadlineUtcMs: startupDeadlineUtcMs);
        }

        internal async Task<bool> ActivatePreparedManagedServerAfterPackageUpdateAsync(
            string preparedServerPath,
            string expectedServerVersion,
            bool shouldRestart,
            Action<string, MessageType> notice = null,
            long startupDeadlineUtcMs = 0)
        {
            if (CompleteIfSourceUpdateChannel(notice))
                return false;

            var operationId = CurrentOperationId;
            if (!IsCurrentRunningOperation(operationId)) return false;

            try
            {
                expectedServerVersion = ResolveManagedServerVersionAfterPackageUpdate(
                    expectedServerVersion, UPilotServerRuntimeService.ReadBridgePackageVersion());
                if (!IsCurrentRunningOperation(operationId)) return false;
                SetOperationTargets(expectedServerVersion, expectedServerVersion);
            }
            catch (Exception ex)
            {
                var message = "确认当前包配套服务版本失败：" + ex.Message;
                if (!FailUpdateOperation(operationId, message, ex, "确认配套服务版本")) return false;
                notice?.Invoke(message, ex is OperationCanceledException ? MessageType.Info : MessageType.Error);
                UPilotMainWindow.OpenWithNotice(
                    "UPilot 包已更新，但服务版本确认失败。请在主窗口手动启动或重启服务。",
                    MessageType.Warning);
                return false;
            }

            SetOperationPhase(
                UPilotUpdateOperationPhase.RestartingService,
                "正在启用已准备好的 MCP 服务…",
                targetServerVersion: expectedServerVersion);

            if (!IsCurrentRunningOperation(operationId)) return false;
            try
            {
                await WaitForAutomaticEditorReadyAsync(operationId);
                var mcp = UPilotMcpUpdateService.CurrentForOperation(operationId);
                RequireAutomaticSideEffect(operationId, requireLoadedTarget: true);
                if (mcp != null)
                {
                    ValidateMcpPreparationContext(mcp, allowTargetPackage: true);
                    await UPilotMcpUpdateService.BeforeSideEffectAsync(operationId, "启用目标 Server");
                }
                var activationBudget = MonotonicProbeBudget.FromUtcDeadline(startupDeadlineUtcMs, 300000);
                var validateActivation = CreateManagedServerUpdateValidation(expectedServerVersion,
                    () => UPilotServerRuntimeService.ReadBridgePackageVersion(), UPilotServerRuntimeService.ReadBridgePackageContext,
                    () => UPilotProjectConfig.Current.runtime,
                    () => {
                        if (!IsCurrentRunningOperation(operationId))
                            throw new OperationCanceledException("原更新操作已结束或被替代，未启用准备好的服务文件。");
                        RequireAutomaticSideEffect(operationId, requireLoadedTarget: true);
                        var currentMcp = UPilotMcpUpdateService.CurrentForOperation(operationId);
                        if (currentMcp != null) ValidateMcpPreparationContext(currentMcp, allowTargetPackage: true);
                    }, activationBudget, default);
                if (mcp != null)
                    await ActivateMcpPreparedRuntimeAsync(operationId, preparedServerPath, expectedServerVersion, allowTargetPackage: true);
                else
                    await UPilotMcpServerManager.Instance.ApplyUpdateRuntimeAsync(operationId, () =>
                        UPilotServerRuntimeService.Instance.ActivatePreparedStandaloneExeAsync(
                            preparedServerPath, expectedServerVersion, validateActivation, startupDeadlineUtcMs));
                AutomaticRuntimeActivated(operationId);
                if (!IsCurrentRunningOperation(operationId)) return false;
            }
            catch (Exception ex)
            {
                var message = "启用已准备的 MCP 服务文件失败：" + ex.Message;
                if (!FailUpdateOperation(operationId, message, ex, "启用 MCP 服务文件")) return false;
                if (ex is OperationCanceledException)
                {
                    notice?.Invoke(message, MessageType.Info);
                    return false;
                }
                notice?.Invoke(message, MessageType.Error);
                UPilotMainWindow.OpenWithNotice(
                    "UPilot 包已更新，但服务文件启用失败。请在主窗口手动启动或重启服务。",
                    MessageType.Error);
                return false;
            }

            if (!shouldRestart)
            {
                var message = "MCP 服务文件已准备好，将在完成首次设置后启动";
                SetOperationCompleted(message, operationId: operationId);
                notice?.Invoke(message, MessageType.Info);
                return true;
            }

            return await RestartAndConfirmManagedServerAsync(
                expectedServerVersion,
                notice,
                failureNotice: "UPilot 包已更新，但服务未能自动启动。请在主窗口点击启动或重启服务。",
                startupDeadlineUtcMs: startupDeadlineUtcMs);
        }

        private async Task<UPilotPreparedServerDownload> InstallManagedServerBeforePackageUpdateAsync(
            UPilotReleaseManifest manifest,
            Action<string, MessageType> notice)
        {
            if (CompleteIfSourceUpdateChannel(notice))
                return null;

            return await InstallManagedServerBeforePackageUpdateAsync(
                manifest, notice,
                release => UPilotServerRuntimeService.Instance.PrepareReleaseRuntimeAsync(release, CancellationToken.None));
        }

        internal async Task<UPilotPreparedServerDownload> InstallManagedServerBeforePackageUpdateAsync(
            UPilotReleaseManifest manifest,
            Action<string, MessageType> notice,
            Func<UPilotReleaseManifest, Task<UPilotPreparedServerDownload>> prepareServer)
        {
            SetOperationPhase(
                UPilotUpdateOperationPhase.DownloadingService,
                "正在下载并验证 MCP 服务，完成后将更新 UPilot 包…",
                manifest.UpmVersion,
                manifest.ServerVersion);
            var operationId = CurrentOperationId;
            if (!IsCurrentRunningOperation(operationId)) return null;
            notice?.Invoke("正在下载 MCP 服务…", MessageType.Info);

            try
            {
                UPilotServerRuntimeService.Instance.GetConfiguredStandaloneRuntime(
                    out var oldServerPath,
                    out var oldServerVersion);
                var prepared = await prepareServer(manifest);
                if (!IsCurrentRunningOperation(operationId)) return null;
                if (prepared == null || string.IsNullOrWhiteSpace(prepared.TargetPath))
                    throw new InvalidOperationException("MCP 服务文件未准备完成。");

                // Keep the running entry until package-stop identity is verified.
                UPilotPackageUpdateLifecycle.MarkManagedPackageUpdatePending(
                    manifest.UpmVersion,
                    manifest.ServerVersion,
                    prepared.TargetPath,
                    oldServerPath,
                    oldServerVersion);

                SetOperationPhase(
                    UPilotUpdateOperationPhase.StoppingService,
                    "MCP 服务文件已准备好，正在准备停止旧服务并更新 UPilot 包…",
                    manifest.UpmVersion,
                    manifest.ServerVersion);
                notice?.Invoke("MCP 服务文件已准备好，正在准备更新 UPilot 包…", MessageType.Info);
                return prepared;
            }
            catch (OperationCanceledException)
            {
                if (!IsCurrentRunningOperation(operationId)) return null;
                // The explicit MCP owner distinguishes its fixed preparation deadline
                // from a user cancellation. Do not turn a download timeout into success
                // or swallow the signal before that owner can commit its terminal result.
                if (IsMcpUpdateOperation(operationId) || UPilotAutomaticUpdateOperation.IsAutomatic(operationId)) throw;
                if (IsExternalPackageManagerAbortActive())
                {
                    Logger.ReportWarning("UPDATE", "[UPilot] MCP 服务下载已因 Package Manager 外部包更新而取消。");
                    notice?.Invoke("已取消 MCP 服务下载，转由 Package Manager 更新 UPilot 包。", MessageType.Warning);
                    return null;
                }

                SetOperationCancelled("已取消 MCP 服务下载", operationId: operationId);
                notice?.Invoke("已取消 MCP 服务下载", MessageType.Info);
                return null;
            }
            catch (Exception ex)
            {
                var message = "MCP 服务更新失败：" + ex.Message;
                if (!FailUpdateOperation(operationId, message, ex, "准备 MCP 服务")) return null;
                BeginOccupancyRecovery(
                    UPilotOccupancyRetryKind.PackageAndManagedServer,
                    "",
                    message);
                notice?.Invoke(message, MessageType.Error);
                return null;
            }
        }

        internal static async Task WaitForDownloadCompletionAsync()
        {
            while (UPilotServerRuntimeService.Instance.DownloadState.IsRunning)
                await Task.Delay(200);
        }

        internal static void SetOperationPhase(
            UPilotUpdateOperationPhase phase,
            string message = "",
            string targetUpmVersion = null,
            string targetServerVersion = null)
        {
            SetOperationPhaseCore(phase, message, targetUpmVersion, targetServerVersion, applyReloadGuard: true);
        }

        private static void SetOperationPhaseCore(
            UPilotUpdateOperationPhase phase,
            string message,
            string targetUpmVersion,
            string targetServerVersion,
            bool applyReloadGuard)
        {
            if (phase == UPilotUpdateOperationPhase.Completed || phase == UPilotUpdateOperationPhase.Failed)
            {
                FinishUpdateOperation(null,
                    phase == UPilotUpdateOperationPhase.Failed ? UPilotUpdateOutcome.Failed : UPilotUpdateOutcome.Succeeded,
                    message, null, null, targetUpmVersion, targetServerVersion, applyReloadGuard);
                return;
            }

            var previous = ReadOperationPhase();
            if (phase != UPilotUpdateOperationPhase.None &&
                (previous == UPilotUpdateOperationPhase.None ||
                 ((previous == UPilotUpdateOperationPhase.Completed || previous == UPilotUpdateOperationPhase.Failed) &&
                  phase != UPilotUpdateOperationPhase.Completed && phase != UPilotUpdateOperationPhase.Failed)))
            {
                UPilotEditorExtensions.RequireNoBlockingWork("package-update");
                Logger.CloseDiagnostics(UpdateDiagnosticScope);
                SessionState.SetString(ProjectKey(OperationIdKey), Guid.NewGuid().ToString("N"));
            }
            SessionState.EraseString(ProjectKey(OperationOutcomeKey));
            SessionState.SetString(ProjectKey(OperationPhaseKey), phase.ToString());
            SessionState.SetString(ProjectKey(OperationMessageKey), message ?? "");
            if (targetUpmVersion != null)
                SessionState.SetString(ProjectKey(OperationTargetUpmKey), targetUpmVersion);
            if (targetServerVersion != null)
                SessionState.SetString(ProjectKey(OperationTargetServerKey), targetServerVersion);
            if (IsMemoryBoundUpdatePhase(phase))
                SessionState.SetString(ProjectKey(OperationRuntimeIdKey), RuntimeId);
            var operationId = CurrentOperationId;
            bool StillOwnsPhase() => CurrentOperationId == operationId && ReadOperationPhase() == phase;
            PersistMcpOperationSnapshot();
            NotifyOperationStatusChanged(operationId);

            if (!applyReloadGuard || !StillOwnsPhase())
                return;

            var guardError = ApplyReloadGuardForPhase(phase, out var guardException);
            if (string.IsNullOrWhiteSpace(guardError) || !StillOwnsPhase())
                return;

            var failure = "拦截 Unity 脚本重载失败：" + guardError + "。已取消更新，请重新更新。";
            SetReloadGuardFailure(failure);
            FinishUpdateOperation(operationId, UPilotUpdateOutcome.Failed, failure,
                guardException, phase.ToString(), targetUpmVersion, targetServerVersion, applyReloadGuard: false,
                cleanupBeforeNotify: () => ResetInterruptedUpdate(operationId, "guard enable failed"));
        }

        private static bool FinishUpdateOperation(string operationId, UPilotUpdateOutcome outcome, string message,
            Exception exception = null, string stage = null, string targetUpmVersion = null,
            string targetServerVersion = null, bool applyReloadGuard = true,
            UPilotUpdateOperationPhase? terminalPhase = null, bool cleanupFailedOperation = false,
            Action cleanupBeforeNotify = null)
        {
            var previous = ReadOperationPhase();
            var currentId = CurrentOperationId;
            if (operationId != null && !IsCurrentRunningOperation(operationId))
                return false;
            if (previous == UPilotUpdateOperationPhase.Completed || previous == UPilotUpdateOperationPhase.Failed)
                return false;

            // Preserve the existing internal fixture/compatibility entry from None, but an identity-bound
            // callback may only finish the running operation it originally observed.
            if (string.IsNullOrEmpty(currentId))
            {
                currentId = Guid.NewGuid().ToString("N");
                SessionState.SetString(ProjectKey(OperationIdKey), currentId);
            }
            // Service completion/admission belongs to the FSM. Task progress cannot override it.
            try
            {
                var manager = UPilotMcpServerManager.Instance;
                if (outcome == UPilotUpdateOutcome.Succeeded) manager.CompleteUpdateTask(currentId, HasRecordedServiceStop(currentId));
                else manager.EndUpdateTask(currentId, outcome == UPilotUpdateOutcome.Cancelled, message);
            }
            catch (Exception lifecycleError)
            {
                outcome = UPilotUpdateOutcome.Failed;
                terminalPhase = UPilotUpdateOperationPhase.Failed;
                exception = lifecycleError;
                message = "全局更新结果无法确认：" + lifecycleError.Message;
                try { UPilotMcpServerManager.Instance.EndUpdateTask(currentId, false, message); }
                catch (Exception persistenceError) { exception = new AggregateException(lifecycleError, persistenceError); }
            }
            var phase = terminalPhase ?? (outcome == UPilotUpdateOutcome.Failed
                ? UPilotUpdateOperationPhase.Failed : UPilotUpdateOperationPhase.Completed);
            var previousStage = stage ?? previous.ToString();
            SetOperationTargets(targetUpmVersion, targetServerVersion);
            var upm = SessionState.GetString(ProjectKey(OperationTargetUpmKey), "");
            var server = SessionState.GetString(ProjectKey(OperationTargetServerKey), "");
            SessionState.SetString(ProjectKey(OperationMessageKey), message ?? "");
            SessionState.SetString(ProjectKey(OperationOutcomeKey), outcome.ToString());
            SessionState.SetString(ProjectKey(OperationPhaseKey), phase.ToString());
            PersistMcpOperationSnapshot(outcome == UPilotUpdateOutcome.Failed ? "UPILOT_UPDATE_FAILED" : "",
                outcome == UPilotUpdateOutcome.Failed ? message : "");
            RunAfterUpdateCommit(currentId, "记录自动 UPM 操作终态", () =>
                UPilotPackageUpdateLifecycle.RecordAutomaticUpmTerminal(currentId, outcome.ToString()));

            // Commit before emitting logs or notifying subscribers. The persisted terminal phase also
            // rejects repeated callbacks after Domain Reload; reading old records never emits a log.
            var diagnostic = $"operationId={currentId} outcome={outcome.ToString().ToLowerInvariant()} " +
                             $"phase={previous} stage={previousStage} targetUpm={upm} targetServer={server} {message}";
            RunAfterUpdateCommit(currentId, "记录更新结果", () => {
                if (outcome == UPilotUpdateOutcome.Failed)
                    Logger.ReportFailure("UPDATE", diagnostic, exception, "update|" + currentId, terminal: true);
                else
                    Logger.Log("UPDATE", diagnostic);
            });
            RunAfterUpdateCommit(currentId, "结束更新诊断", () => Logger.CloseDiagnostics("update|" + currentId));

            bool StillOwnsOperation() => CurrentOperationId == currentId && ReadOperationPhase() == phase;
            if (applyReloadGuard && StillOwnsOperation())
                RunAfterUpdateCommit(currentId, "释放更新重载保护", () => ApplyReloadGuardForPhase(phase, out _));
            if (cleanupFailedOperation && StillOwnsOperation())
                RunAfterUpdateCommit(currentId, "结束 UPM 更新观察", () => Instance.CancelUpmObservation("update_failed"));
            if (cleanupFailedOperation && StillOwnsOperation())
                RunAfterUpdateCommit(currentId, "取消服务下载", () => UPilotServerRuntimeService.Instance.CancelDownload());
            if (cleanupFailedOperation && StillOwnsOperation())
                RunAfterUpdateCommit(currentId, "清理失败更新", UPilotPackageUpdateLifecycle.RestoreAfterFailedUpdate);
            if (cleanupBeforeNotify != null && StillOwnsOperation())
                RunAfterUpdateCommit(currentId, "清理中断更新", cleanupBeforeNotify);
            RunAfterUpdateCommit(currentId, "释放自动更新播放保护", () => UPilotAutomaticUpdateOperation.Release(currentId));
            if (StillOwnsOperation()) NotifyOperationStatusChanged(currentId);
            return true;
        }

        private static void ResetInterruptedUpdate(string operationId, string reason)
        {
            if (CurrentOperationId != operationId || ReadOperationPhase() != UPilotUpdateOperationPhase.Failed) return;
            UPilotPackageUpdateLifecycle.ResetUpdateStateForRepair(clearPendingPackageRetry: false);
            if (CurrentOperationId == operationId && ReadOperationPhase() == UPilotUpdateOperationPhase.Failed)
                EndUpdateReloadGuard(reason, force: true, clearFailure: false);
        }

        private static void RunAfterUpdateCommit(string operationId, string context, Action action)
        {
            try { action(); }
            catch (Exception ex)
            {
                // A failed observer/sink must never turn an already committed success/cancellation into
                // an update failure or cause the operation's side effects to run again.
                try { ReportUpdateFailure(context + "失败", ex, operationId, context); }
                catch (Exception logError)
                {
                    Debug.LogError($"[UPilot] operationId={operationId} {context}失败\n{ex}\n日志输出失败\n{logError}");
                }
            }
        }

        private static void NotifyOperationStatusChanged(string operationId)
        {
            var subscribers = OperationStatusChanged;
            if (subscribers == null) return;
            foreach (Action subscriber in subscribers.GetInvocationList())
                RunAfterUpdateCommit(operationId, "更新状态通知", subscriber);
        }

        internal static void SetOperationTargets(string targetUpmVersion, string targetServerVersion)
        {
            if (targetUpmVersion != null)
                SessionState.SetString(ProjectKey(OperationTargetUpmKey), targetUpmVersion);
            if (targetServerVersion != null)
                SessionState.SetString(ProjectKey(OperationTargetServerKey), targetServerVersion);
        }

        internal static void SetOperationCompleted(string message, string stage = null, string operationId = null)
        {
            FinishUpdateOperation(operationId, UPilotUpdateOutcome.Succeeded, message, stage: stage);
        }

        internal static void SetOperationCancelled(string message, string stage = null, string operationId = null,
            UPilotUpdateOperationPhase terminalPhase = UPilotUpdateOperationPhase.Completed)
        {
            FinishUpdateOperation(operationId, UPilotUpdateOutcome.Cancelled, message, stage: stage,
                terminalPhase: terminalPhase, cleanupFailedOperation: terminalPhase == UPilotUpdateOperationPhase.Failed);
        }

        internal static void SetOperationFailed(string message, Exception exception = null, string stage = null,
            string operationId = null)
        {
            FinishUpdateOperation(operationId, UPilotUpdateOutcome.Failed, message, exception, stage,
                cleanupFailedOperation: true);
        }

        internal static void ClearOperationStatus()
        {
            string diagnosticScope = UpdateDiagnosticScope;
            SessionState.EraseString(ProjectKey(OperationPhaseKey));
            SessionState.EraseString(ProjectKey(OperationMessageKey));
            SessionState.EraseString(ProjectKey(OperationTargetUpmKey));
            SessionState.EraseString(ProjectKey(OperationTargetServerKey));
            SessionState.EraseString(ProjectKey(OperationRuntimeIdKey));
            SessionState.EraseString(ProjectKey(OperationOutcomeKey));
            NotifyOperationStatusChanged(CurrentOperationId);
            SessionState.EraseBool(ProjectKey(ExternalPackageManagerAbortKey));
            EndUpdateReloadGuard("operation status cleared", force: false, clearFailure: true);
            Logger.CloseDiagnostics(diagnosticScope);
            SessionState.EraseString(ProjectKey(OperationIdKey));
        }

        internal static void ResetSourceChannelState()
        {
            var phase = ReadOperationPhase();
            var guard = GetReloadGuardStatus();
            var downloadRunning = UPilotServerRuntimeService.Instance.DownloadState.IsRunning;
            var hadState = phase != UPilotUpdateOperationPhase.None ||
                           guard.IsActive ||
                           guard.HasFailure ||
                           downloadRunning ||
                           IsExternalPackageManagerAbortActive();

            if (downloadRunning)
                UPilotServerRuntimeService.Instance.CancelDownload();

            Instance.CancelUpmObservation("source_channel_reset");
            Instance.InvalidateLatestReleaseCheck();
            if (guard.IsActive || guard.HasFailure)
                EndUpdateReloadGuard("source channel reset", force: true, clearFailure: true);
            // Changing the observed installation channel does not rewrite a terminal update result.
            if (phase != UPilotUpdateOperationPhase.Failed)
                ClearOperationStatus();
            UPilotPackageUpdateLifecycle.ResetUpdateStateForSourceChannel();

            if (hadState)
            {
                Logger.Log("UPDATE",
                    "[UPilot] Cleared update operation state for source channel." +
                    $" phase={phase}; guardActive={guard.IsActive}; downloadRunning={downloadRunning}");
            }
        }

        internal string RepairUpdateState(Action<string, MessageType> notice = null)
        {
            var operationId = CurrentOperationId;
            var phase = ReadOperationPhase();
            Logger.ReportWarning("UPDATE", "[UPilot] Repairing update state and reload guard.");
            void Cleanup(UPilotUpdateOperationPhase expectedPhase)
            {
                bool OwnsState() => CurrentOperationId == operationId && ReadOperationPhase() == expectedPhase;
                if (OwnsState()) CancelUpmObservation("manual_repair");
                if (OwnsState()) UPilotServerRuntimeService.Instance.CancelDownload();
                if (OwnsState()) UPilotPackageUpdateLifecycle.ResetUpdateStateForRepair(clearPendingPackageRetry: true);
                if (OwnsState()) ClearOccupancyRecovery();
                if (OwnsState()) EndUpdateReloadGuard("manual repair", force: true, clearFailure: true);
            }
            if (IsCurrentRunningOperation(operationId))
                FinishUpdateOperation(operationId, UPilotUpdateOutcome.Cancelled,
                    "更新恢复已取消。已提交的 UPM 包替换可能继续完成，请查看 Console，手动重试。",
                    stage: "manual_repair", applyReloadGuard: false,
                    terminalPhase: UPilotUpdateOperationPhase.Failed,
                    cleanupBeforeNotify: () => Cleanup(UPilotUpdateOperationPhase.Failed));
            else
                Cleanup(phase);
            var message = "原更新的恢复意图和保护已清理，原结果已保留。已提交的 UPM 包替换可能继续完成，但晚到回调不会恢复已取消任务。请待包加载完成后手动启动、重启或重新更新。";
            notice?.Invoke(message, MessageType.Info);
            return message;
        }

        internal static string FormatDownloadProgressLabel(UPilotDownloadState state)
        {
            var phase = string.IsNullOrWhiteSpace(state.Phase) ? "正在更新服务" : state.Phase;
            if (phase.IndexOf("下载", StringComparison.Ordinal) < 0)
                return phase;

            if (state.SegmentCount > 1)
            {
                var completed = UPilotDownloadHelper.GetCompletedSegmentCount(state);
                var active = UPilotDownloadHelper.GetActiveSegmentCount(state);
                var concurrency = state.MaxConcurrentSegmentRequests > 0
                    ? $"，最多 {Math.Min(state.SegmentCount, state.MaxConcurrentSegmentRequests)} 并发" : "";
                return $"{phase}（{state.SegmentCount} 分片，正在下载 {active}{concurrency}，已完成 {completed}/{state.SegmentCount}）";
            }
            if (state.SegmentCount == 1)
                return $"{phase}（单流下载）";
            return phase;
        }

        internal static string FormatDownloadProgressDetail(UPilotDownloadState state)
        {
            var phase = string.IsNullOrWhiteSpace(state.Phase) ? "正在更新服务" : state.Phase;
            if (phase.IndexOf("下载", StringComparison.Ordinal) < 0)
                return "";

            var sizeText = state.TotalBytes > 0
                ? $"{FormatBytes(state.BytesReceived)} / {FormatBytes(state.TotalBytes)}"
                : FormatBytes(state.BytesReceived);
            if (state.SegmentCount > 1)
            {
                var completed = UPilotDownloadHelper.GetCompletedSegmentCount(state);
                var active = UPilotDownloadHelper.GetActiveSegmentCount(state);
                var concurrency = state.MaxConcurrentSegmentRequests > 0
                    ? $" · 最多 {Math.Min(state.SegmentCount, state.MaxConcurrentSegmentRequests)} 并发" : "";
                var segmentSize = state.MaxSegmentSizeBytes > 0
                    ? $" · 每片上限 {state.MaxSegmentSizeBytes / 1024d:0.###} KiB" : "";
                return $"{sizeText} · {state.SegmentCount} 分片下载 · 正在下载 {active}{concurrency} · 已完成 {completed}/{state.SegmentCount}{segmentSize}";
            }
            if (state.SegmentCount == 1)
                return $"{sizeText} · 单流下载";
            return sizeText;
        }

        internal static float EstimateOperationProgress(UPilotUpdateOperationPhase phase)
        {
            return phase switch
            {
                UPilotUpdateOperationPhase.StoppingService => 0.12f,
                UPilotUpdateOperationPhase.DownloadingService => 0.35f,
                UPilotUpdateOperationPhase.UpdatingPackage => 0.58f,
                UPilotUpdateOperationPhase.WaitingForReload => 0.78f,
                UPilotUpdateOperationPhase.RestartingService => 0.9f,
                UPilotUpdateOperationPhase.Completed => 1f,
                _ => 0.05f,
            };
        }

        internal static string ResolveManagedServerVersionAfterPackageUpdate(string expectedVersion, string installedVersion)
        {
            // Validate the fresh installed package identity before considering a release URL.
            UPilotServerRuntimeService.MatchingReleaseManifestUrl(installedVersion);
            if (!string.IsNullOrWhiteSpace(expectedVersion) &&
                !string.Equals(expectedVersion, installedVersion, StringComparison.Ordinal))
                throw new InvalidOperationException($"包与待启用服务版本不匹配：UPM={installedVersion}；Server={expectedVersion}");
            return installedVersion;
        }

        internal static async Task PrepareAndActivateMatchingManagedServerAsync(
            string expectedVersion, string channel,
            Func<string, Task<UPilotReleaseManifest>> fetchManifest,
            Func<UPilotReleaseManifest, Task<UPilotPreparedServerDownload>> prepareServer,
            Action validateOwner,
            Action<UPilotPreparedServerDownload> activateServer)
        {
            validateOwner();
            var manifest = await fetchManifest(UPilotServerRuntimeService.MatchingReleaseManifestUrl(expectedVersion));
            validateOwner();
            UPilotServerRuntimeService.ValidateMatchingReleaseManifest(manifest, expectedVersion, channel);
            var prepared = await prepareServer(manifest);
            validateOwner();
            if (prepared == null || string.IsNullOrWhiteSpace(prepared.TargetPath) ||
                !string.Equals(prepared.Version, expectedVersion, StringComparison.Ordinal))
                throw new InvalidOperationException("准备的 MCP 服务文件与冻结的配套发布版本不匹配。");
            activateServer(prepared);
        }

        internal static Action CreateManagedServerUpdateValidation(string expectedVersion,
            Func<string> readPackageVersion, Func<string> readPackageContext, Func<UPilotRuntimeConfig> readRuntime,
            Action validateOperation, MonotonicProbeBudget budget, CancellationToken cancellationToken)
        {
            var packageContext = readPackageContext();
            var runtime = JsonUtility.ToJson(readRuntime() ?? new UPilotRuntimeConfig());
            void Validate()
            {
                validateOperation();
                budget.ThrowIfExpired("配套 MCP 服务更新的原期限已到。");
                cancellationToken.ThrowIfCancellationRequested();
                if (readPackageVersion() != expectedVersion || readPackageContext() != packageContext ||
                    JsonUtility.ToJson(readRuntime() ?? new UPilotRuntimeConfig()) != runtime)
                    throw new InvalidOperationException("UPilot 包版本、来源或运行配置已变化，未启用准备好的 Server。");
            }
            Validate();
            return Validate;
        }

        private async Task<bool> InstallManagedServerAndRestartAsync(
            string expectedServerVersion,
            bool shouldRestart,
            bool stopFirst,
            Action<string, MessageType> notice,
            long startupDeadlineUtcMs = 0)
        {
            if (CompleteIfSourceUpdateChannel(notice))
                return false;

            var updateOperationId = CurrentOperationId;
            if (!IsCurrentRunningOperation(updateOperationId)) return false;
            var downloadBudget = MonotonicProbeBudget.FromUtcDeadline(startupDeadlineUtcMs, 300000);
            using var downloadDeadline = new CancellationTokenSource();
            Action validateDownloadOwner;
            try
            {
                validateDownloadOwner = CreateManagedServerUpdateValidation(expectedServerVersion,
                    () => UPilotServerRuntimeService.ReadBridgePackageVersion(), UPilotServerRuntimeService.ReadBridgePackageContext,
                    () => UPilotProjectConfig.Current.runtime,
                    () => {
                        if (!IsCurrentRunningOperation(updateOperationId))
                            throw new OperationCanceledException("原更新操作已结束或被替代，未启用下载的服务文件。");
                    }, downloadBudget, downloadDeadline.Token);
                downloadDeadline.CancelAfter(downloadBudget.RemainingMilliseconds());
            }
            catch (Exception ex)
            {
                var message = "配套 MCP 服务更新准备失败：" + ex.Message;
                if (FailUpdateOperation(updateOperationId, message, ex, "确认配套服务版本与配置"))
                    notice?.Invoke(message, ex is OperationCanceledException ? MessageType.Info : MessageType.Error);
                return false;
            }
            var manager = UPilotMcpServerManager.Instance;
            if (stopFirst)
            {
                SetOperationPhase(
                    UPilotUpdateOperationPhase.StoppingService,
                    "正在停止 MCP 服务，避免更新时文件被占用…",
                    targetServerVersion: expectedServerVersion);
                notice?.Invoke("正在停止 MCP 服务…", MessageType.Info);
                var admission = BeginServiceUpdate(manager, UPilotServerStopOrigin.ManagedServerUpdate, updateOperationId);
                if (!admission.Accepted) throw new InvalidOperationException("更新停止请求未接纳：" + admission.Reason);
                var stopOperationId = admission.OperationId;
                RecordServiceStopOperation(updateOperationId, stopOperationId);
                var stopResult = await manager.ObserveStopOperationAsync(stopOperationId, updateOperationId);
                if (!IsCurrentRunningOperation(updateOperationId)) return false;
                if (!stopResult.StopConfirmed || !stopResult.PortsAvailable || !manager.IsStopResultCurrent(stopResult))
                {
                    var reason = manager.FindUpdateStopObservation(stopOperationId, updateOperationId)?.reason;
                    var message = "无法确认 MCP 服务停止和端口释放，已取消更新。" + (string.IsNullOrEmpty(reason) ? "" : "原因：" + reason);
                    FailUpdateOperation(updateOperationId, message, stage: "停止 MCP 服务");
                    var recoveryStarted = BeginOccupancyRecovery(
                        UPilotOccupancyRetryKind.ManagedServer,
                        "",
                        message);
                    notice?.Invoke(
                        recoveryStarted ? message + "请在更新中心查看文件使用证据后，手动重试。" : message,
                        MessageType.Error);
                    return false;
                }
            }

            SetOperationPhase(
                UPilotUpdateOperationPhase.DownloadingService,
                "正在下载并安装 MCP 服务…",
                targetServerVersion: expectedServerVersion);
            notice?.Invoke("正在更新 MCP 服务…", MessageType.Info);
            try
            {
                var runtime = UPilotServerRuntimeService.Instance;
                await PrepareAndActivateMatchingManagedServerAsync(
                    expectedServerVersion, UPilotPackageIdentity.Channel,
                    url => runtime.FetchReleaseManifestAsync(url, downloadDeadline.Token),
                    manifest => runtime.PrepareLatestServerExeAsync(manifest, downloadDeadline.Token),
                    validateDownloadOwner,
                    // Preparation already verified bytes and materialized the entry on a worker.
                    prepared => manager.ApplyUpdateRuntime(updateOperationId, () => runtime.SetStandaloneExeRuntime(prepared.TargetPath, prepared.Version)));
                if (!IsCurrentRunningOperation(updateOperationId)) return false;
            }
            catch (OperationCanceledException ex) when (downloadBudget.RemainingMilliseconds() == 0)
            {
                var message = "配套 MCP 服务更新的原期限已到。";
                if (FailUpdateOperation(updateOperationId, message, new TimeoutException(message, ex), "下载并安装 MCP 服务"))
                    notice?.Invoke(message, MessageType.Error);
                return false;
            }
            catch (OperationCanceledException)
            {
                if (!IsCurrentRunningOperation(updateOperationId)) return false;
                const string message = "已取消 MCP 服务下载";
                SetOperationCancelled(message, operationId: updateOperationId);
                notice?.Invoke(message, MessageType.Info);
                return false;
            }
            catch (Exception ex)
            {
                var message = "MCP 服务更新失败：" + ex.Message;
                if (!FailUpdateOperation(updateOperationId, message, ex, "下载并安装 MCP 服务")) return false;
                BeginOccupancyRecovery(UPilotOccupancyRetryKind.ManagedServer, "", message);
                notice?.Invoke(message, MessageType.Error);
                return false;
            }

            if (!shouldRestart)
            {
                var message = "MCP 服务已更新，将在完成首次设置后启动";
                SetOperationCompleted(message, operationId: updateOperationId);
                notice?.Invoke(message, MessageType.Info);
                return true;
            }

            SetOperationPhase(
                UPilotUpdateOperationPhase.RestartingService,
                "MCP 服务已更新，正在自动重启…",
                targetServerVersion: expectedServerVersion);
            notice?.Invoke("MCP 服务已更新，正在重新启动…", MessageType.Info);
            return await RestartAndConfirmManagedServerAsync(
                expectedServerVersion,
                notice,
                failureNotice: "MCP 服务已更新，但未能自动启动。请在主窗口点击启动或重启服务。",
                startupDeadlineUtcMs: startupDeadlineUtcMs);
        }

        private static async Task<bool> RestartAndConfirmManagedServerAsync(
            string expectedServerVersion,
            Action<string, MessageType> notice,
            string failureNotice,
            long startupDeadlineUtcMs = 0)
        {
            var operationId = CurrentOperationId;
            if (!IsCurrentRunningOperation(operationId)) return false;
            var manager = UPilotMcpServerManager.Instance;
            try
            {
                if (string.IsNullOrEmpty(operationId)) throw new InvalidOperationException("更新操作身份缺失，未派发启动。");
                var requestId = "managed-update-start-" + operationId;
                var attemptedKey = ProjectKey(StartAttemptRequestKey);
                var mcp = UPilotMcpUpdateService.CurrentForOperation(operationId);
                bool previouslyAttempted = SessionState.GetString(attemptedKey, "") == requestId || mcp?.startAttempted == true;
                if (mcp != null && !previouslyAttempted)
                {
                    ValidateMcpPreparationContext(mcp, allowTargetPackage: true);
                    await UPilotMcpUpdateService.RecordServiceOperationsAsync(operationId, startRequestId: requestId);
                    await UPilotMcpUpdateService.BeforeSideEffectAsync(operationId, "RestartingService");
                    if (!IsCurrentRunningOperation(operationId)) return false;
                }
                if (!previouslyAttempted) manager.ValidateAndAutoFixPath();
                await WaitForAutomaticEditorReadyAsync(operationId);
                RequireAutomaticSideEffect(operationId, requireLoadedTarget: true);
                SessionState.SetString(attemptedKey, requestId);
                var serviceOperation = manager.StartOrObserveUpdateService(requestId, previouslyAttempted,
                    UpdateOperationDeadline(operationId) > 0 ? UpdateOperationDeadline(operationId) : startupDeadlineUtcMs, operationId);
                if (mcp != null)
                    await UPilotMcpUpdateService.RecordServiceOperationsAsync(operationId, startId: serviceOperation.id);
                await manager.ObserveUpdateCompletionAsync(operationId);
                if (!IsCurrentRunningOperation(operationId)) return false;
                SetOperationCompleted($"MCP 服务已更新并通过启动验证，目标版本 {expectedServerVersion}", operationId: operationId);
                notice?.Invoke($"MCP 服务已更新并通过启动验证，目标版本 {expectedServerVersion}", MessageType.Info);
                return true;
            }
            catch (OperationCanceledException)
            {
                if (IsCurrentRunningOperation(operationId))
                {
                    SetOperationCancelled("MCP 服务启动验证已取消", operationId: operationId);
                    notice?.Invoke("MCP 服务启动验证已取消", MessageType.Info);
                }
                return false;
            }
            catch (Exception ex)
            {
                var message = $"MCP 服务已更新，但启动验证失败（期望版本：{expectedServerVersion}）：{ex.Message}";
                if (FailUpdateOperation(operationId, message, ex, "验证 MCP 服务启动"))
                {
                    notice?.Invoke(message, MessageType.Error);
                    UPilotMainWindow.OpenWithNotice(failureNotice, MessageType.Error);
                }
                return false;
            }
        }

        public async void UpdateUpmFromManifest(Action<string, MessageType> notice)
        {
            string operationId = "";
            try
            {
                var update = UpdateUpmFromManifestAsync(notice);
                operationId = CurrentOperationId;
                await update;
            }
            catch (Exception ex)
            {
                HandleUnexpectedUpdateException("更新 UPilot 包失败", ex, notice, operationId);
            }
        }

        private async Task UpdateUpmFromManifestAsync(Action<string, MessageType> notice)
        {
            _notice = notice;
            if (CompleteIfSourceUpdateChannel(notice))
                return;

            SetOperationPhase(UPilotUpdateOperationPhase.StoppingService, "正在读取更新信息…");
            var operationId = CurrentOperationId;
            if (!IsCurrentRunningOperation(operationId)) return;
            UPilotReleaseManifest manifest;
            try
            {
                manifest = await UPilotServerRuntimeService.Instance.FetchReleaseManifestAsync();
                if (!IsCurrentRunningOperation(operationId)) return;
            }
            catch (Exception ex)
            {
                var message = "读取发布清单失败：" + ex.Message;
                if (FailUpdateOperation(operationId, message, ex, "读取发布清单"))
                    notice?.Invoke(message, ex is OperationCanceledException ? MessageType.Info : MessageType.Error);
                return;
            }

            await StartPackageUpdateAsync(
                manifest,
                installManagedServerAfterUpdate: false,
                notice,
                preparedServerPath: "");
        }

        private static async Task ActivatePreparedReleaseRuntimeAsync(UPilotReleaseManifest manifest,
            string path, string operationId)
        {
            if (manifest.UpilotUpdateProtocolVersion != 2)
            {
                await UPilotServerRuntimeService.Instance.ActivatePreparedStandaloneExeAsync(path, manifest.ServerVersion,
                    () => RequireAutomaticSideEffect(operationId), UpdateOperationDeadline(operationId));
                return;
            }
            await Task.Run(() => ValidatePreparedPythonPath(path));
            RequireAutomaticSideEffect(operationId);
            UPilotServerRuntimeService.SaveRuntimeSelection(UPilotServerRuntimeMode.Python, path, config =>
            {
                config.runtime.pythonLockSha256 = manifest.PythonRequirementsSha256;
                config.runtime.serverExePath = "";
                config.runtime.serverVersion = "";
                UPilotProjectConfig.Save(config, updateEndpoints: false, expectedRuntime: null, bindPython: true);
            });
        }

        private async Task StartPackageUpdateAsync(
            UPilotReleaseManifest manifest,
            bool installManagedServerAfterUpdate,
            Action<string, MessageType> notice,
            string preparedServerPath)
        {
            var operationId = CurrentOperationId;
            if (!IsCurrentRunningOperation(operationId)) return;
            RequireAutomaticSideEffect(operationId);
            if (string.IsNullOrWhiteSpace(manifest.UpmVersion))
            {
                FailUpdateOperation(operationId, "发布清单缺少 upmVersion");
                notice?.Invoke("发布清单缺少 upmVersion", MessageType.Error);
                return;
            }

            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
            if (package != null && package.source == PackageSource.Local)
            {
                var confirmed = EditorUtility.DisplayDialog(
                    "本地开发包",
                    "当前 UPilot 是 file: 本地包。自动 UPM 更新通常适用于 registry/git 安装。是否仍尝试按 GitHub tag 更新？",
                    "尝试更新",
                    "取消");
                if (!confirmed)
                {
                    SetOperationCancelled("已取消 UPilot 包更新", operationId: operationId);
                    notice?.Invoke("已取消 UPilot 包更新", MessageType.Info);
                    return;
                }
            }

            var revision = "v" + manifest.UpmVersion;
            var identifier = $"https://github.com/codingriver/upilot.git#{revision}";

            SetOperationPhase(
                UPilotUpdateOperationPhase.StoppingService,
                installManagedServerAfterUpdate
                    ? "正在停止服务，准备更新 UPilot 和 MCP 服务…"
                    : "正在停止服务，准备更新 UPilot 包…",
                manifest.UpmVersion,
                installManagedServerAfterUpdate ? manifest.ServerVersion : "");
            var prepared = await UPilotPackageUpdateLifecycle.PrepareForPackageUpdateAsync(
                    manifest.UpmVersion,
                    notice,
                    installManagedServerAfterUpdate,
                    manifest.ServerVersion,
                    preparedServerPath,
                    installManagedServerAfterUpdate
                        ? UPilotOccupancyRetryKind.PackageAndManagedServer
                        : UPilotOccupancyRetryKind.Package,
                    identifier);
            if (!IsCurrentRunningOperation(operationId)) return;
            if (!prepared)
            {
                if (GetOperationStatus().Phase == UPilotUpdateOperationPhase.Failed)
                    return; // Retain the exact stop/preparation failure already committed by the child flow.
                if (UPilotPackageUpdateLifecycle.TryGetPendingPackageUpdateNotice(out var pendingNotice))
                {
                    FailUpdateOperation(operationId, "UPilot 包更新未完成，请继续更新");
                    UPilotMainWindow.OpenWithNotice(pendingNotice, MessageType.Warning);
                }
                else
                {
                    FailUpdateOperation(operationId, "无法停止 MCP 服务，已取消更新");
                }

                return;
            }

            try
            {
                await WaitForAutomaticEditorReadyAsync(operationId);
                if (IsMcpUpdateOperation(operationId))
                {
                    await UPilotMcpUpdateService.BeforeSideEffectAsync(operationId, "启用已准备的 Server");
                    var record = UPilotMcpUpdateService.CurrentForOperation(operationId);
                    ValidateMcpPreparationContext(record, allowTargetPackage: false);
                    await ActivateMcpPreparedRuntimeAsync(operationId, preparedServerPath, manifest.ServerVersion, allowTargetPackage: false);
                }
                else if (!string.IsNullOrWhiteSpace(preparedServerPath) &&
                    UPilotAutomaticUpdateOperation.IsAutomatic(operationId))
                {
                    RequireAutomaticSideEffect(operationId);
                    await UPilotMcpServerManager.Instance.ApplyUpdateRuntimeAsync(operationId, () =>
                        ActivatePreparedReleaseRuntimeAsync(manifest, preparedServerPath, operationId));
                    if (!IsCurrentRunningOperation(operationId)) return;
                    AutomaticRuntimeActivated(operationId);
                }
                else if (!string.IsNullOrWhiteSpace(preparedServerPath))
                    await UPilotMcpServerManager.Instance.ApplyUpdateRuntimeAsync(operationId, () =>
                        ActivatePreparedReleaseRuntimeAsync(manifest, preparedServerPath, operationId));

                await WaitForAutomaticEditorReadyAsync(operationId);
                if (!IsCurrentRunningOperation(operationId)) return;
                SetOperationPhase(UPilotUpdateOperationPhase.UpdatingPackage, "正在更新 UPilot 包…", manifest.UpmVersion, installManagedServerAfterUpdate ? manifest.ServerVersion : "");
                if (IsMcpUpdateOperation(operationId))
                    await UPilotMcpUpdateService.BeforeSideEffectAsync(operationId, "UpdatingPackage", markUpmDispatch: true);
                RequireAutomaticSideEffect(operationId);
                BeginUpmObservation(identifier);
            }
            catch (Exception ex)
            {
                var message = "无法启动 UPilot 包更新：" + ex.Message;
                if (FailUpdateOperation(operationId, message, ex, "启动 UPM 更新"))
                    notice?.Invoke(message, ex is OperationCanceledException ? MessageType.Info : MessageType.Error);
                return;
            }

            if (_upmObservation != null) notice?.Invoke("正在更新 UPilot 包…", MessageType.Info);
        }

        internal void CompleteObservedUpmUpdateFromRegistration() => _upmObservation?.CompleteFromRegistration();

        private void CancelUpmObservation(string reason)
        {
            var observation = _upmObservation;
            observation?.Cancel(reason);
            if (ReferenceEquals(_upmObservation, observation)) _upmObservation = null;
        }

        private void BeginUpmObservation(string identifier)
        {
            var operationId = CurrentOperationId;
            if (!IsCurrentRunningOperation(operationId)) return;
            RequireAutomaticSideEffect(operationId);
            if (_upmObservation != null && !_upmObservation.IsEnded)
                throw new InvalidOperationException("An UPM update observation is already active.");
            AddRequest request = null;
            var notice = _notice;
            UPilotUpmRequestObservation observation = null;
            var mcpRecord = UPilotMcpUpdateService.CurrentForOperation(operationId);
            observation = UPilotUpmRequestObservation.Create(this, mcpRecord?.upmObservationId ?? Guid.NewGuid().ToString("N"), "upilot.update",
                () => {
                    UPilotMcpServerManager.Instance.BeforeUpdatePackageDispatch(operationId);
                    MarkAutomaticUpmDispatch(operationId);
                    request = Client.Add(identifier);
                }, () => request != null && request.IsCompleted,
                () => request.Status == StatusCode.Failure
                    ? new UPilotUpmRequestException("UPM_REQUEST_FAILED", request.Error?.message ?? "unknown") : null,
                () =>
                {
                    request = null;
                    if (!ReferenceEquals(_upmObservation, observation)) return;
                    _upmObservation = null;
                    if (!IsCurrentRunningOperation(operationId)) return;
                    var managedPending = UPilotPackageUpdateLifecycle.IsManagedServerUpdatePending;
                    if (ReadOperationPhase() != UPilotUpdateOperationPhase.WaitingForReload)
                        UPilotPackageUpdateLifecycle.MarkPackageUpdateCompleted();
                    notice?.Invoke(managedPending ? "UPilot 包已更新，Unity 重载后将继续更新 MCP 服务"
                        : "UPilot 包已更新，Unity 重载后将自动恢复服务", MessageType.Info);
                },
                ex =>
                {
                    request = null;
                    HandleUpmObservationFailure(observation, ex, notice, operationId);
                }, parentDeadlineUtcMs: UpdateOperationDeadline(operationId));
            _upmObservation = observation;
            observation.Start();
        }

        internal void HandleUpmObservationFailure(
            UPilotUpmRequestObservation observation,
            Exception ex,
            Action<string, MessageType> notice,
            string operationId = null)
        {
            operationId ??= CurrentOperationId;
            if (!ReferenceEquals(_upmObservation, observation))
            {
                if (!(ex is OperationCanceledException))
                    ReportUpdateFailure("原 UPM 更新观察失败：" + ex.Message, ex, operationId, "观察 UPM 更新");
                return;
            }
            _upmObservation = null;
            if (ex is UPilotUpmRequestException upmError && upmError.Code == "UPM_REQUEST_FAILED")
                UPilotMcpServerManager.Instance.ObserveUpdatePackageFailure(operationId, ex.Message);
            if (ex is OperationCanceledException &&
                string.Equals(observation.EndReason, "domain_reload", StringComparison.Ordinal))
            {
                // End only this domain's observation; package registration still owns recovery.
                if (IsCurrentRunningOperation(operationId) && ReadOperationPhase() == UPilotUpdateOperationPhase.UpdatingPackage)
                    SetOperationPhase(UPilotUpdateOperationPhase.WaitingForReload, "正在等待 Unity 重载后确认包更新…");
                return;
            }

            var message = (ex is OperationCanceledException
                ? "UPilot 包更新观察结束：" : "UPilot 包更新失败：") + ex.Message;
            if (FailUpdateOperation(operationId, message, ex, "观察 UPM 更新") && !(ex is OperationCanceledException))
                notice?.Invoke(message, MessageType.Error);
        }

        private static UPilotUpdateOperationPhase ReadOperationPhase()
        {
            var raw = SessionState.GetString(ProjectKey(OperationPhaseKey), UPilotUpdateOperationPhase.None.ToString());
            return Enum.TryParse(raw, out UPilotUpdateOperationPhase phase)
                ? phase
                : UPilotUpdateOperationPhase.None;
        }

        private static UPilotUpdateOutcome ReadOperationOutcome()
        {
            var raw = SessionState.GetString(ProjectKey(OperationOutcomeKey), "");
            return Enum.TryParse(raw, out UPilotUpdateOutcome outcome) ? outcome : UPilotUpdateOutcome.None;
        }

        private static bool IsMemoryBoundUpdatePhase(UPilotUpdateOperationPhase phase)
        {
            return phase == UPilotUpdateOperationPhase.StoppingService ||
                   phase == UPilotUpdateOperationPhase.DownloadingService ||
                   phase == UPilotUpdateOperationPhase.UpdatingPackage ||
                   phase == UPilotUpdateOperationPhase.RestartingService;
        }

        private static bool IsReloadGuardedPhase(UPilotUpdateOperationPhase phase)
        {
            return phase == UPilotUpdateOperationPhase.StoppingService ||
                   phase == UPilotUpdateOperationPhase.DownloadingService ||
                   phase == UPilotUpdateOperationPhase.RestartingService;
        }

        private static string ApplyReloadGuardForPhase(UPilotUpdateOperationPhase phase, out Exception exception)
        {
            exception = null;
            if (IsReloadGuardedPhase(phase) &&
                !(phase == UPilotUpdateOperationPhase.DownloadingService && IsMcpUpdateOperation(CurrentOperationId)))
            {
                return BeginUpdateReloadGuard(phase.ToString(), out exception);
            }

            EndUpdateReloadGuard(
                phase.ToString(),
                force: phase == UPilotUpdateOperationPhase.Completed ||
                       phase == UPilotUpdateOperationPhase.Failed,
                clearFailure: phase != UPilotUpdateOperationPhase.Failed);
            return "";
        }

        private static string BeginUpdateReloadGuard(string reason, out Exception exception)
        {
            exception = null;
            SessionState.SetBool(ProjectKey(ReloadGuardActiveKey), true);
            SessionState.SetString(ProjectKey(ReloadGuardRuntimeIdKey), RuntimeId);
            SessionState.SetString(ProjectKey(ReloadGuardPhaseKey), reason ?? "");
            if (SessionState.GetString(ProjectKey(ReloadGuardSinceUnixMsKey), "").Length == 0)
            {
                SessionState.SetString(
                    ProjectKey(ReloadGuardSinceUnixMsKey),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
            }
            SessionState.EraseString(ProjectKey(ReloadGuardFailureKey));

            if (_reloadGuardActive)
            {
                Logger.LogDebug("UPDATE",
                    "[UPilot] Update reload guard still active." +
                    $" phase={reason}; runtime={RuntimeId}");
                return "";
            }

            var autoRefreshBlocked = false;
            var reloadLocked = false;
            try
            {
                AssetDatabase.DisallowAutoRefresh();
                autoRefreshBlocked = true;
                SessionState.SetBool(ProjectKey(ReloadGuardAutoRefreshBlockedKey), true);
                EditorApplication.LockReloadAssemblies();
                reloadLocked = true;
                SessionState.SetBool(ProjectKey(ReloadGuardAssemblyReloadLockedKey), true);
                _reloadGuardActive = true;
                _reloadGuardAutoRefreshBlocked = true;
                _reloadGuardAssemblyReloadLocked = true;
                Logger.LogDebug("UPDATE",
                    "[UPilot] Update reload guard enabled." +
                    $" phase={reason}; runtime={RuntimeId}; autoRefresh=blocked; assemblyReload=locked");
                return "";
            }
            catch (Exception ex)
            {
                exception = ex;
                var message = ex.Message;
                SetReloadGuardFailure(message);
                ReleaseReloadGuardHandles(
                    "guard enable failed cleanup",
                    autoRefreshBlocked,
                    reloadLocked);
                _reloadGuardActive = false;
                _reloadGuardAutoRefreshBlocked = false;
                _reloadGuardAssemblyReloadLocked = false;
                ClearReloadGuardActiveState(clearFailure: false);
                return message;
            }
        }

        private static void EndUpdateReloadGuard(string reason, bool force, bool clearFailure)
        {
            var persistedActive = SessionState.GetBool(ProjectKey(ReloadGuardActiveKey), false);
            var persistedAutoRefreshBlocked =
                SessionState.GetBool(ProjectKey(ReloadGuardAutoRefreshBlockedKey), false);
            var persistedAssemblyReloadLocked =
                SessionState.GetBool(ProjectKey(ReloadGuardAssemblyReloadLockedKey), false);
            if (!_reloadGuardActive && !force && !persistedActive &&
                !persistedAutoRefreshBlocked && !persistedAssemblyReloadLocked)
                return;

            var releaseAssemblyReload = _reloadGuardAssemblyReloadLocked || persistedAssemblyReloadLocked;
            var releaseAutoRefresh = _reloadGuardAutoRefreshBlocked || persistedAutoRefreshBlocked;

            ReleaseReloadGuardHandles(reason, releaseAutoRefresh, releaseAssemblyReload);

            _reloadGuardActive = false;
            _reloadGuardAutoRefreshBlocked = false;
            _reloadGuardAssemblyReloadLocked = false;
            ClearReloadGuardActiveState(clearFailure);
            Logger.LogDebug("UPDATE",
                "[UPilot] Update reload guard disabled." +
                $" reason={reason}; runtime={RuntimeId}; force={force}; persistedActive={persistedActive}" +
                $"; autoRefreshReleased={releaseAutoRefresh}; assemblyReloadReleased={releaseAssemblyReload}");
        }

        private static void ReleaseReloadGuardHandles(
            string reason,
            bool releaseAutoRefresh,
            bool releaseAssemblyReload)
        {
            if (releaseAssemblyReload)
            {
                try
                {
                    EditorApplication.UnlockReloadAssemblies();
                }
                catch (Exception ex)
                {
                    ReportUpdateFailure("Failed to unlock assemblies after update guard. reason=" + reason, ex);
                }
            }

            if (!releaseAutoRefresh)
                return;

            try
            {
                AssetDatabase.AllowAutoRefresh();
            }
            catch (Exception ex)
            {
                ReportUpdateFailure("Failed to allow auto refresh after update guard. reason=" + reason, ex);
            }
        }

        private static void ClearReloadGuardActiveState(bool clearFailure)
        {
            SessionState.EraseBool(ProjectKey(ReloadGuardActiveKey));
            SessionState.EraseString(ProjectKey(ReloadGuardRuntimeIdKey));
            SessionState.EraseString(ProjectKey(ReloadGuardPhaseKey));
            SessionState.EraseString(ProjectKey(ReloadGuardSinceUnixMsKey));
            SessionState.EraseBool(ProjectKey(ReloadGuardAutoRefreshBlockedKey));
            SessionState.EraseBool(ProjectKey(ReloadGuardAssemblyReloadLockedKey));
            if (clearFailure)
                SessionState.EraseString(ProjectKey(ReloadGuardFailureKey));
        }

        private static void RecoverInterruptedReloadGuardIfNeeded(UPilotUpdateOperationPhase phase)
        {
            if (CanObserveGlobalUpdateAfterReload()) return;
            if (CanObserveMcpUpdateAfterReload()) return;
            if (UPilotServerRuntimeService.IsSourceUpdateChannel())
                return;

            var guard = GetReloadGuardStatus();
            if (!guard.IsActive || guard.IsCurrentRuntime)
                return;

            var phaseText = BuildOperationPhaseText(phase);
            var message = guard.HasFailure
                ? guard.FailureMessage
                : $"更新任务在 {phaseText} 阶段被 Unity 脚本重载中断，已解除更新保护，请修复更新状态后重新更新。";
            SetReloadGuardFailure(message);
            // An interrupted in-memory operation is ended by FailStaleMemoryBoundOperation below.
            // Already committed terminal records are observed, not replayed as another failure.
            if (phase == UPilotUpdateOperationPhase.Completed || phase == UPilotUpdateOperationPhase.Failed)
                RunAfterUpdateCommit(CurrentOperationId, "记录重载保护恢复", () => Logger.Log("UPDATE",
                    $"operationId={CurrentOperationId} event=reload_guard_recovered phase={phase}"));
            else if (!IsMemoryBoundUpdatePhase(phase) || !IsOperationFromPreviousRuntime())
                ReportUpdateFailure(message, stage: "domain_reload_guard_recovery");
            EndUpdateReloadGuard("domain reload recovery", force: true, clearFailure: false);
        }

        private static string FailStaleMemoryBoundOperation(UPilotUpdateOperationPhase phase)
        {
            var guard = GetReloadGuardStatus();
            var phaseText = BuildOperationPhaseText(phase);
            var message = guard.HasFailure
                ? guard.FailureMessage
                : $"更新任务在 {phaseText} 阶段被 Unity 脚本重载中断，请修复更新状态后重新更新。";
            SetReloadGuardFailure(message);
            var operationId = CurrentOperationId;
            FinishUpdateOperation(operationId, UPilotUpdateOutcome.Failed, message,
                stage: phase.ToString(), applyReloadGuard: false,
                cleanupBeforeNotify: () => ResetInterruptedUpdate(operationId, "stale memory-bound update"));
            return message;
        }

        private static void OnEditorQuitting()
        {
            Instance.InvalidateLatestReleaseCheck();
            Instance.CancelUpmObservation("editor_quitting");
            UPilotServerRuntimeService.Instance.CancelDownload();
        }

        private static void OnBeforeAssemblyReload()
        {
            Instance.InvalidateLatestReleaseCheck();
            Instance.CancelUpmObservation("domain_reload");
            UPilotServerRuntimeService.Instance.CancelDownload();
            if (UPilotServerRuntimeService.IsSourceUpdateChannel())
                return;

            var guard = GetReloadGuardStatus();
            if (!guard.IsActive)
                return;

            var message =
                "检测到 Unity 在 UPilot 更新保护期间执行脚本重载。更新已中断，请修复更新状态后重新更新。";
            SetReloadGuardFailure(message);
            FinishUpdateOperation(CurrentOperationId, UPilotUpdateOutcome.Failed, message,
                stage: guard.Phase, applyReloadGuard: false);
        }

        private static void SetReloadGuardFailure(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            SessionState.SetString(ProjectKey(ReloadGuardFailureKey), message);
        }

        private static bool IsOperationFromPreviousRuntime()
        {
            var runtimeId = SessionState.GetString(ProjectKey(OperationRuntimeIdKey), "");
            return string.IsNullOrWhiteSpace(runtimeId) ||
                   !string.Equals(runtimeId, RuntimeId, StringComparison.Ordinal);
        }

        private static string BuildOperationPhaseText(UPilotUpdateOperationPhase phase)
        {
            var label = BuildOperationLabel(phase);
            return string.IsNullOrWhiteSpace(label) ? phase.ToString() : label;
        }

        private static string ProjectKey(string key)
        {
            return UPilotPreferences.ProjectKey(key);
        }

        private static string BuildOperationLabel(UPilotUpdateOperationPhase phase)
        {
            return phase switch
            {
                UPilotUpdateOperationPhase.StoppingService => "正在停止服务",
                UPilotUpdateOperationPhase.UpdatingPackage => "正在更新 UPilot",
                UPilotUpdateOperationPhase.WaitingForReload => "等待更新完成",
                UPilotUpdateOperationPhase.DownloadingService => "正在更新服务",
                UPilotUpdateOperationPhase.RestartingService => "正在重启服务",
                UPilotUpdateOperationPhase.ApplyingUpdate => "正在应用更新",
                UPilotUpdateOperationPhase.VerifyingUpdate => "正在验证更新",
                UPilotUpdateOperationPhase.Completed => "更新完成",
                UPilotUpdateOperationPhase.Failed => "更新失败",
                _ => "",
            };
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            var kb = bytes / 1024d;
            if (kb < 1024) return kb.ToString("0.0") + " KB";
            var mb = kb / 1024d;
            if (mb < 1024) return mb.ToString("0.0") + " MB";
            return (mb / 1024d).ToString("0.0") + " GB";
        }
    }
}
