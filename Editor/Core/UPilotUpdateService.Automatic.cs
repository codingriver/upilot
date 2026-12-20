// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace CodingRiver.UPilot
{
    internal readonly struct UPilotUpdateTarget
    {
        internal readonly bool Package, Server, ServerUnknown, ServerBlocked;
        internal bool IncludeServer => Server && (!ServerBlocked || Package);
        internal bool HasAction => Package || IncludeServer;
        internal UPilotUpdateTarget(bool package, bool server, bool unknown, bool blocked)
        { Package = package; Server = server; ServerUnknown = unknown; ServerBlocked = blocked; }
    }

    internal enum UPilotAutomaticCheckOutcome { Skipped, UpdateAvailable, NoUpdate, Failed, Cancelled }

    // A check result describes comparison/admission, never successful installation.
    internal readonly struct UPilotAutomaticCheckResult
    {
        internal readonly UPilotAutomaticCheckOutcome Outcome;
        internal readonly string TargetVersion;
        internal readonly Exception Error;
        internal UPilotAutomaticCheckResult(UPilotAutomaticCheckOutcome outcome, string targetVersion = "", Exception error = null)
        { Outcome = outcome; TargetVersion = targetVersion ?? ""; Error = error; }
    }

    internal sealed class UPilotAutomaticPackageEvidence
    {
        internal bool CompileReady;
        internal string DomainId, Version, PackageId, LoadedVersion, Commit;
        internal UnityEditor.PackageManager.PackageSource Source;
    }

    // Per-check dependencies keep tests on the real async decision path without network,
    // user preferences, package installation or a second lifecycle controller.
    internal sealed class UPilotAutomaticCheckDependencies
    {
        internal Func<bool> IsEligible;
        internal Func<CancellationToken, Task<bool>> SupportsRuntime;
        internal Func<CancellationToken, Task<UPilotReleaseManifest>> FetchManifest;
        internal Func<UPilotReleaseManifest, UPilotUpdateTarget> SelectTarget;
        internal Action<UPilotReleaseManifest> Publish;
        internal Func<string, bool> TryMarkAttempted;
        internal Func<UPilotReleaseManifest, UPilotUpdateTarget, CancellationToken, Task> Apply;
        internal Action<string> Info, Warning;
        internal Action<string, Exception> Error;
        internal string CurrentVersion;
    }

    public sealed partial class UPilotUpdateService
    {
        [Serializable]
        private sealed class AutomaticUpdateRecord
        {
            public string operationId, sourcePackageContext, expectedRuntimeJson, sourceDomainId;
            public string targetUpmVersion, targetServerVersion, targetCommit;
            public bool upmDispatchAttempted, runtimeActivationCommitted;
        }

        private const string AutomaticRecordKey = "UPilot.AutomaticUpdate.Record";
        private const string AutomaticAttemptPrefix = "UPilot.AutomaticUpdate.Attempt.";
        private bool _automaticCheckRunning;

        internal static UPilotUpdateTarget SelectUpdateTarget(UPilotReleaseManifest manifest,
            string currentPackage, string currentServer, bool managedServer, bool localPackage = false)
        {
            if (manifest == null) throw new InvalidOperationException("发布清单为空，无法比较更新版本。");
            var package = !localPackage && UPilotServerRuntimeService.IsVersionNewer(manifest.UpmVersion, currentPackage);
            var unknown = managedServer && string.IsNullOrWhiteSpace(currentServer);
            var server = managedServer && (unknown || UPilotServerRuntimeService.IsVersionNewer(manifest.ServerVersion, currentServer));
            var blocked = server && !UPilotServerRuntimeService.IsVersionAtLeast(currentPackage, manifest.MinCompatibleUpm);
            return new UPilotUpdateTarget(package, server, unknown, blocked);
        }

        internal static UPilotUpdateTarget SelectAutomaticUpdateTarget(UPilotReleaseManifest manifest,
            string currentPackage, string currentServer)
        {
            ValidateMcpReleaseTarget(manifest, "", manifest?.UpmVersion);
            var target = SelectUpdateTarget(manifest, currentPackage, currentServer, true);
            var packageVersion = target.Package ? manifest.UpmVersion : currentPackage;
            var serverVersion = target.IncludeServer ? manifest.ServerVersion : currentServer;
            if (!UPilotServerRuntimeService.IsVersionAtLeast(packageVersion, manifest.MinCompatibleUpm) ||
                !UPilotServerRuntimeService.IsVersionAtLeast(serverVersion, manifest.MinCompatibleServer))
                throw new InvalidOperationException("冻结目标不满足发布清单的最低包或服务兼容性要求，未自动安装。");
            // Package recovery requires its exact matching Server. Never turn an automatic
            // package upgrade into an implicit downgrade of a newer installed Server.
            if (target.Package && UPilotServerRuntimeService.IsVersionNewer(currentServer, manifest.ServerVersion))
                throw new InvalidOperationException("当前服务版本高于目标包的配套服务版本，请手动选择更新方式。");
            return target;
        }

        internal static bool AutomaticUpdateEligible(UStatusSnapshot snapshot, long now) => UStatusService.IsFresh(snapshot, now) &&
            !snapshot.isPaused && snapshot.playModeState == "edit" &&
            (snapshot.status == UStatus.EditModeIdle || snapshot.status == UStatus.EditModeCompileFailed);

        internal static bool IsAutomaticUpdateEditorEligible()
        {
            if (!UPilotBootstrap.IsEnabled || !UPilotSetupState.IsCompleted || UPilotQuickStart.IsExplicitlyStopped) return false;
            return UPilotMcpServerManager.Instance.ReadServiceAvailability().IsReady &&
                UPilotBridge.Instance.IsAutomaticUpdateEditorContextEligible();
        }

        internal static bool IsAutomaticUpdateEditorContextEligible(EditorContextPayload context) =>
            context.uStatusSnapshot != null
                ? context.authoritative && !context.isStale && AutomaticUpdateEligible(
                    context.uStatusSnapshot, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                : context.authoritative && !context.isStale && context.playModeState == "edit" &&
            !context.isCompiling && !context.isUpdating && !context.verificationPending &&
            !string.Equals(context.compilePhase, "unknown", StringComparison.OrdinalIgnoreCase);

        internal static bool IsAutomaticUpdateIdle()
        {
            var service = Instance;
            return !service._automaticCheckRunning && !service._releaseCheckRunning &&
                !service.ReadOperationSnapshot().IsRunning && !UPilotAutomaticUpdateOperation.HasOperation &&
                !GetReloadGuardStatus().IsActive && !UPilotServiceMaintenance.IsActive &&
                !UPilotServerRuntimeService.Instance.DownloadState.IsRunning && !UPilotUpdateWindow.HasActiveManifestCheck &&
                UPilotBridge.Instance.GetEditorExecutionContext("upilot.autoUpdate.idle").mainThreadQueueDepth == 0 &&
                !UPilotOperationTracker.Instance.GetEntriesCopy().Any(entry => !entry.CompletedAt.HasValue);
        }

        internal async Task CheckAndApplyAutomaticUpdateAsync(Func<bool> isCurrent, CancellationToken token)
        {
            if (_automaticCheckRunning || !IsAutomaticUpdateIdle() || !IsAutomaticUpdateEditorEligible() ||
                UPilotServerRuntimeService.IsSourceUpdateChannel()) return;
            _automaticCheckRunning = true;
            try
            {
                var context = UPilotGitHubConfiguration.Capture();
                var packageContext = UPilotServerRuntimeService.ReadBridgePackageContext();
                var runtimeJson = JsonUtility.ToJson(UPilotProjectConfig.Current.runtime);
                var currentVersion = UPilotServerRuntimeService.UpmVersion;
                await CheckAndApplyAutomaticUpdateAsync(isCurrent, token, new UPilotAutomaticCheckDependencies
                {
                    IsEligible = () => IsAutomaticUpdateEditorEligible() && UPilotUserPreferences.Current.AutoUpdateEnabled &&
                        context.IsCurrent && packageContext == UPilotServerRuntimeService.ReadBridgePackageContext() &&
                        runtimeJson == JsonUtility.ToJson(UPilotProjectConfig.Current.runtime) &&
                        !ReadOperationSnapshot().IsRunning && !UPilotUpdateWindow.HasActiveManifestCheck &&
                        !UPilotServerRuntimeService.Instance.DownloadState.IsRunning &&
                        !UPilotOperationTracker.Instance.GetEntriesCopy().Any(entry => !entry.CompletedAt.HasValue),
                    SupportsRuntime = async cancellation =>
                    {
                        var package = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
                        if (package == null) return false;
                        try { ValidateMcpCurrentPackage(package.source, package.version, package.packageId); }
                        catch (InvalidOperationException) { return false; }
                        return await UPilotServerRuntimeService.Instance.IsManagedReleaseRuntimeAsync(cancellation);
                    },
                    FetchManifest = cancellation => UPilotServerRuntimeService.Instance.FetchReleaseManifestAsync(
                        UPilotServerRuntimeService.ResolveManifestUrl(), cancellation, context),
                    SelectTarget = manifest =>
                    {
                        // Validate release identity before comparison. A locally newer stable
                        // package is a successful no-update check, never a downgrade request.
                        return SelectAutomaticUpdateTarget(manifest, currentVersion,
                            GetCurrentServerVersion(UPilotServerRuntimeService.Instance.GetConfiguredMode()));
                    },
                    Publish = manifest =>
                    {
                        _latestReleaseManifest = manifest;
                        _releaseCheckCompleted = true;
                        _releaseCheckGeneration = context.Generation;
                        _releaseCheckStatus = new UPilotReleaseUpdateCheckStatus();
                    },
                    TryMarkAttempted = version =>
                    {
                        var key = ProjectKey(AutomaticAttemptPrefix + version);
                        if (SessionState.GetBool(key, false)) return false;
                        SessionState.SetBool(key, true);
                        return true;
                    },
                    Apply = (manifest, target, cancellation) => ApplyAutomaticUpdateAsync(manifest, target, isCurrent, cancellation),
                    Info = message => Logger.Log("UPDATE", "[UPilot][自动更新] " + message),
                    Warning = message => Logger.ReportWarning("UPDATE", "[UPilot][自动更新] " + message),
                    Error = (message, exception) => ReportUpdateFailure(message, exception, stage: "自动检查更新"),
                    CurrentVersion = currentVersion,
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { ReportUpdateFailure("自动检查更新失败", error, stage: "自动检查更新"); }
            finally { _automaticCheckRunning = false; }
        }

        internal static async Task<UPilotAutomaticCheckResult> CheckAndApplyAutomaticUpdateAsync(Func<bool> isCurrent, CancellationToken token,
            UPilotAutomaticCheckDependencies dependencies)
        {
            bool Current() => !token.IsCancellationRequested && isCurrent() && dependencies.IsEligible();
            var networkStarted = false;
            var targetVersion = "";
            UPilotAutomaticCheckResult Inactive() => new UPilotAutomaticCheckResult(networkStarted
                ? UPilotAutomaticCheckOutcome.Cancelled : UPilotAutomaticCheckOutcome.Skipped, targetVersion);
            try
            {
                if (!Current()) return Inactive();
                if (!await dependencies.SupportsRuntime(token))
                {
                    if (Current()) dependencies.Info("当前安装方式不支持自动更新，已跳过本轮。");
                    return new UPilotAutomaticCheckResult(UPilotAutomaticCheckOutcome.Skipped);
                }
                if (!Current()) return Inactive();
                networkStarted = true;
                var manifest = await dependencies.FetchManifest(token);
                if (!Current()) return Inactive();
                targetVersion = manifest?.UpmVersion ?? "";
                var target = dependencies.SelectTarget(manifest);
                if (target.ServerUnknown) throw new InvalidOperationException("当前服务版本未知，未执行自动版本比较或安装。");
                dependencies.Publish(manifest);
                if (!target.HasAction)
                {
                    if (target.ServerBlocked) throw new InvalidOperationException("当前包版本不满足配套服务的最低要求，未自动安装。");
                    dependencies.Info("当前已是最新版本（" + dependencies.CurrentVersion + "）。");
                    return new UPilotAutomaticCheckResult(UPilotAutomaticCheckOutcome.NoUpdate, targetVersion);
                }
                dependencies.Warning("发现新版本：当前 " + dependencies.CurrentVersion + "，目标 " + manifest.UpmVersion + "。");
                if (!Current()) return Inactive();
                if (!dependencies.TryMarkAttempted(manifest.UpmVersion))
                {
                    dependencies.Info("本次 Unity 会话已自动尝试版本 " + manifest.UpmVersion + "，请手动重试。");
                    return new UPilotAutomaticCheckResult(UPilotAutomaticCheckOutcome.Skipped, targetVersion);
                }
                await dependencies.Apply(manifest, target, token);
                return new UPilotAutomaticCheckResult(UPilotAutomaticCheckOutcome.UpdateAvailable, targetVersion);
            }
            catch (OperationCanceledException error)
            {
                return new UPilotAutomaticCheckResult(UPilotAutomaticCheckOutcome.Cancelled, targetVersion, error);
            }
            catch (Exception error)
            {
                if (!Current()) return Inactive();
                dependencies.Error("自动检查或更新失败", error);
                return new UPilotAutomaticCheckResult(UPilotAutomaticCheckOutcome.Failed, targetVersion, error);
            }
        }

        private async Task ApplyAutomaticUpdateAsync(UPilotReleaseManifest manifest, UPilotUpdateTarget target,
            Func<bool> isCurrent, CancellationToken token)
        {
            // Check the queue again after the network await. This check owns no Tracker task.
            if (token.IsCancellationRequested || !isCurrent() || !IsAutomaticUpdateEditorEligible() ||
                ReadOperationSnapshot().IsRunning || GetReloadGuardStatus().IsActive ||
                UPilotOperationTracker.Instance.GetEntriesCopy().Any(entry => !entry.CompletedAt.HasValue)) return;
            _notice = null;
            SetOperationPhaseCore(UPilotUpdateOperationPhase.DownloadingService, "自动更新：正在准备目标版本…",
                manifest.UpmVersion, manifest.ServerVersion, applyReloadGuard: false);
            var id = CurrentOperationId;
            var record = new AutomaticUpdateRecord
            {
                operationId = id, sourcePackageContext = UPilotServerRuntimeService.ReadBridgePackageContext(), sourceDomainId = RuntimeId,
                expectedRuntimeJson = JsonUtility.ToJson(UPilotProjectConfig.Current.runtime),
                targetUpmVersion = manifest.UpmVersion, targetServerVersion = manifest.ServerVersion, targetCommit = manifest.CommitSha,
            };
            SessionState.SetString(ProjectKey(AutomaticRecordKey), JsonUtility.ToJson(record));
            MonotonicProbeBudget? budget = null;
            try
            {
                UPilotAutomaticUpdateOperation.Begin(id);
                budget = UPilotAutomaticUpdateOperation.Budget(id);
                using var preparation = CancellationTokenSource.CreateLinkedTokenSource(token);
                preparation.CancelAfter(budget.Value.RemainingMilliseconds());
                ValidateAutomaticPreparation(id, isCurrent, preparation.Token);
                UPilotMainWindow.OpenWithNotice("发现新版本 " + manifest.UpmVersion + "，正在自动更新。安装期间暂时禁止进入 PlayMode。", MessageType.Warning);
                UPilotUpdateWindow.OpenAutomaticUpdate(manifest, id);
                var prepared = await InstallManagedServerBeforePackageUpdateAsync(manifest, null,
                    release => UPilotServerRuntimeService.Instance.PrepareReleaseRuntimeAsync(release, preparation.Token));
                if (prepared == null || !IsCurrentRunningOperation(id)) return;
                ValidateAutomaticPreparation(id, isCurrent, preparation.Token);
                if (!IsAutomaticUpdateEditorEligible() ||
                    UPilotOperationTracker.Instance.GetEntriesCopy().Any(entry => !entry.CompletedAt.HasValue))
                    throw new OperationCanceledException("安装前 Editor 或任务队列已变化，已跳过本轮自动更新。");
                var installTarget = SelectAutomaticUpdateTarget(manifest, UPilotServerRuntimeService.UpmVersion,
                    GetCurrentServerVersion(UPilotServerRuntimeService.Instance.GetConfiguredMode()));
                if (installTarget.Package != target.Package || installTarget.IncludeServer != target.IncludeServer)
                    throw new OperationCanceledException("安装前版本选择已变化，未继续使用旧检查结果。");
                RequireAutomaticSideEffect(id);
                if (target.Package)
                    await StartPackageUpdateAsync(manifest, target.IncludeServer, null, prepared.TargetPath);
                else
                {
                    var manager = UPilotMcpServerManager.Instance;
                    var admission = BeginServiceUpdate(manager, UPilotServerStopOrigin.ManagedServerUpdate, id, UpdateOperationDeadline(id));
                    if (!admission.Accepted) throw new InvalidOperationException("自动更新停止请求未接纳：" + admission.Reason);
                    RecordServiceStopOperation(id, admission.OperationId);
                    var stop = await manager.ObserveStopOperationAsync(admission.OperationId, id);
                    await WaitForAutomaticEditorReadyAsync(id);
                    RequireAutomaticSideEffect(id);
                    if (!stop.StopConfirmed || !stop.PortsAvailable || !manager.IsStopResultCurrent(stop))
                        throw new InvalidOperationException("自动更新未确认旧服务退出和端口释放。");
                    await ActivatePreparedManagedServerAfterPackageUpdateAsync(prepared.TargetPath, manifest.ServerVersion,
                        true, startupDeadlineUtcMs: UpdateOperationDeadline(id));
                }
                // Package execution completes after registration/Domain Reload. Its owner,
                // playback guard and original budget remain in SessionState until terminal.
            }
            catch (OperationCanceledException error)
            {
                if (!IsCurrentRunningOperation(id)) return;
                if (budget.HasValue && budget.Value.RemainingMilliseconds() == 0)
                    InterruptAutomaticUpdate(id, "自动更新原期限已到；已提交动作的最终结果可能仍未知。");
                else if (IsCurrentRunningOperation(id))
                    FinishUpdateOperation(id, UPilotUpdateOutcome.Cancelled, error.Message,
                        terminalPhase: UPilotUpdateOperationPhase.Failed,
                        cleanupBeforeNotify: () => ResetInterruptedAutomaticUpdate(id, "automatic update canceled"));
            }
            catch (Exception error) { FailUpdateOperation(id, "自动更新失败：" + error.Message, error, "自动安装"); }
        }

        private static void ValidateAutomaticPreparation(string id, Func<bool> isCurrent, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!isCurrent() || !UPilotUserPreferences.Current.AutoUpdateEnabled || !IsAutomaticUpdateEditorEligible())
                throw new OperationCanceledException("自动更新准备条件已变化，已跳过本轮。");
            ValidateAutomaticContext(id, false);
        }

        private static AutomaticUpdateRecord ReadAutomaticRecord(string id)
        {
            var saved = SessionState.GetString(ProjectKey(AutomaticRecordKey), "");
            var record = string.IsNullOrEmpty(saved) ? null : JsonUtility.FromJson<AutomaticUpdateRecord>(saved);
            return record?.operationId == id ? record : null;
        }

        private static void ValidateAutomaticContext(string id, bool requireLoadedTarget)
        {
            if (!IsCurrentRunningOperation(id) || UPilotQuickStart.IsExplicitlyStopped || !UPilotBootstrap.IsEnabled)
                throw new OperationCanceledException("原自动更新已结束或 UPilot 已停止。");
            var record = ReadAutomaticRecord(id) ?? throw new InvalidOperationException("原自动更新记录缺失。");
            UPilotAutomaticUpdateOperation.Budget(id).ThrowIfExpired("原自动更新期限已到。");
            if (record.expectedRuntimeJson != JsonUtility.ToJson(UPilotProjectConfig.Current.runtime))
                throw new InvalidOperationException("运行配置已变化，未继续自动更新。");
            if (!record.upmDispatchAttempted && record.sourcePackageContext != UPilotServerRuntimeService.ReadBridgePackageContext())
                throw new InvalidOperationException("包来源或版本已变化，未继续自动更新。");
            if (requireLoadedTarget && record.upmDispatchAttempted)
            {
                var package = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
                ValidateMcpCurrentPackage(package.source, package.version, package.packageId);
                if (package.version != record.targetUpmVersion || UPilotPackageIdentity.Version != record.targetUpmVersion ||
                    !string.Equals(package.git?.hash, record.targetCommit, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("实际加载的包版本或提交与自动更新冻结目标不匹配。");
            }
        }

        internal static void RequireAutomaticSideEffect(string id, bool requireLoadedTarget = false)
        {
            var lifecycle = UPilotMcpServerManager.Instance.FindLifecycleUpdate(id);
            if (lifecycle == null && HasRecordedServiceStop(id))
                throw new OperationCanceledException("原全局更新操作已被替代；未派发后续动作。");
            if (lifecycle != null && (!lifecycle.Active || UPilotMcpServerManager.Instance.LifecycleSnapshot.RemainingMs <= 0))
                throw new OperationCanceledException("原全局更新操作已结束；未派发后续动作。");
            if (!UPilotAutomaticUpdateOperation.IsAutomatic(id)) return;
            ValidateAutomaticContext(id, requireLoadedTarget);
            // The Bridge transport intentionally stops during installation. Its cached
            // pump timestamp is not an Editor authority once that transport is stopped.
            // Use the independent Unity compile owner and current main-thread facts.
            if (!UPilotAutomaticUpdateOperation.IsInstalling && !IsAutomaticUpdateEditorEligible())
                throw new OperationCanceledException("安装前 Editor 的权威 EditMode 状态尚未确认。");
            if (!IsAutomaticUpdateCompileReady())
                throw new OperationCanceledException("Editor 或编译验证尚未就绪，未派发自动更新动作。");
            UPilotAutomaticUpdateOperation.BeforeSideEffect(id);
        }

        internal static bool IsAutomaticUpdateCompileReady()
        {
            var compile = UPilotBridge.Instance.CompileService;
            return !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isPaused &&
                !EditorApplication.isCompiling && !EditorApplication.isUpdating && !compile.VerificationPending &&
                (compile.Phase == "idle" || compile.Phase == "completed" || compile.Phase == "failed");
        }

        internal static async Task WaitForAutomaticEditorReadyAsync(string id)
        {
            if (!UPilotAutomaticUpdateOperation.IsAutomatic(id)) return;
            ValidateAutomaticContext(id, false);
            while (!IsAutomaticUpdateCompileReady())
            {
                ValidateAutomaticContext(id, false);
                await Task.Delay(50);
            }
            ValidateAutomaticContext(id, false);
        }

        private static void AutomaticRuntimeActivated(string id)
        {
            var record = ReadAutomaticRecord(id);
            if (record == null) return;
            record.expectedRuntimeJson = JsonUtility.ToJson(UPilotProjectConfig.Current.runtime);
            record.runtimeActivationCommitted = true;
            SessionState.SetString(ProjectKey(AutomaticRecordKey), JsonUtility.ToJson(record));
        }

        internal static bool IsAutomaticRuntimeActivationCommitted(string id) =>
            UPilotAutomaticUpdateOperation.IsAutomatic(id) && ReadAutomaticRecord(id)?.runtimeActivationCommitted == true;

        internal static string AutomaticExpectedServerVersion(string id) =>
            ReadAutomaticRecord(id)?.targetServerVersion ?? "";

        internal static bool MatchesAutomaticPackageRegistration(string sourceDomainId, string targetVersion,
            string targetCommit, UPilotAutomaticPackageEvidence evidence)
        {
            if (evidence == null || !evidence.CompileReady || string.IsNullOrEmpty(sourceDomainId) ||
                string.IsNullOrEmpty(evidence.DomainId) || sourceDomainId == evidence.DomainId ||
                string.IsNullOrEmpty(targetVersion) || string.IsNullOrEmpty(targetCommit) ||
                evidence.Version != targetVersion || evidence.LoadedVersion != targetVersion ||
                !string.Equals(evidence.Commit, targetCommit, StringComparison.OrdinalIgnoreCase)) return false;
            try { ValidateMcpCurrentPackage(evidence.Source, evidence.Version, evidence.PackageId); }
            catch (InvalidOperationException) { return false; }
            return true;
        }

        internal static bool CanConfirmAutomaticPackageRegistration(string id)
        {
            var record = ReadAutomaticRecord(id);
            if (record?.upmDispatchAttempted != true || !UPilotAutomaticUpdateOperation.Owns(id) ||
                !IsCurrentRunningOperation(id) || !IsAutomaticUpdateCompileReady() ||
                UPilotAutomaticUpdateOperation.Budget(id).RemainingMilliseconds() == 0) return false;
            var package = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
            return package != null && MatchesAutomaticPackageRegistration(record.sourceDomainId,
                record.targetUpmVersion, record.targetCommit, new UPilotAutomaticPackageEvidence
                {
                    CompileReady = true, DomainId = RuntimeId, Version = package.version, Source = package.source,
                    PackageId = package.packageId, LoadedVersion = UPilotPackageIdentity.Version, Commit = package.git?.hash,
                });
        }

        private static void MarkAutomaticUpmDispatch(string id)
        {
            var record = ReadAutomaticRecord(id);
            if (record == null) return;
            RequireAutomaticSideEffect(id);
            record.upmDispatchAttempted = true;
            SessionState.SetString(ProjectKey(AutomaticRecordKey), JsonUtility.ToJson(record));
            UPilotPackageUpdateLifecycle.RecordAutomaticUpmDispatch(id, record.sourcePackageContext,
                "io.github.codingriver.upilot@https://github.com/codingriver/upilot.git#v" + record.targetUpmVersion,
                record.targetUpmVersion, record.targetCommit, UPilotAutomaticUpdateOperation.Budget(id).DeadlineMs,
                UPilotAutomaticUpdateOperation.DeadlineUtcMs(id));
        }

        internal static long UpdateOperationDeadline(string id)
        {
            var manager = UPilotMcpServerManager.Instance;
            var operation = manager.FindLifecycleUpdate(id);
            if (operation != null) return manager.FindServiceOperation(operation.Id).deadline;
            return UPilotAutomaticUpdateOperation.IsAutomatic(id) ? UPilotAutomaticUpdateOperation.DeadlineUtcMs(id) : McpUpdateDeadline(id);
        }

        private static bool CanObserveAutomaticUpdateAfterReload() =>
            UPilotAutomaticUpdateOperation.IsAutomatic(CurrentOperationId) && ReadAutomaticRecord(CurrentOperationId)?.upmDispatchAttempted == true;

        internal static bool IsAutomaticUpdateAwaitingUpmDispatch(string id) =>
            UPilotAutomaticUpdateOperation.IsAutomatic(id) && ReadAutomaticRecord(id)?.upmDispatchAttempted != true;

        private static void ResetInterruptedAutomaticUpdate(string id, string reason)
        {
            if (CurrentOperationId != id) return;
            Instance.CancelUpmObservation(reason);
            UPilotServerRuntimeService.Instance.CancelDownload();
            UPilotPackageUpdateLifecycle.ResetUpdateStateForRepair(clearPendingPackageRetry: true);
            EndUpdateReloadGuard(reason, force: true, clearFailure: false);
        }

        private static void InterruptAutomaticUpdate(string id, string reason)
        {
            if (!IsCurrentRunningOperation(id)) return;
            FinishUpdateOperation(id, UPilotUpdateOutcome.Failed, reason, new TimeoutException(reason), "自动更新收尾",
                cleanupBeforeNotify: () => ResetInterruptedAutomaticUpdate(id, "automatic update interrupted"));
        }
    }
}
