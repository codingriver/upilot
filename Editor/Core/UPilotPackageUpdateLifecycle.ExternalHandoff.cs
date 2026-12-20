// SPDX-License-Identifier: MIT
using System;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace CodingRiver.UPilot
{
    internal static partial class UPilotPackageUpdateLifecycle
    {
        private const string ExternalPackageHandoffKey = "CodingRiver.UPilot.PackageUpdate.ExternalHandoff";

        // Package replacement facts only. The Manager owns service state, effects and their receipts.
        [Serializable]
        internal sealed class ExternalPackageHandoff
        {
            public string id, fromPackageId, fromVersion, fromContext, targetPackageId, targetVersion, targetContext;
            public string projectPath, runtimeJson, registeredContext, updateOperationId, failure;
            public string initialServiceOperationId, stopOperationId, serviceStartOperationId;
            public string initialUpdateOperationId;
            public string successorPackageId, successorVersion, successorContext;
            public int httpPort, wsPort;
            public long deadlineUtcMs;
            public bool registered, stopAttempted, preparationAttempted, preparationCompleted, canceled, failed, completed;
            public bool assemblyReloadAttempted;
            internal bool Terminal => canceled || failed || completed;
        }

        internal static Func<Action, long, Task<bool>> PrepareExternalMatchingServerOverride;

        internal static bool ShouldAlignExternalPackage(string fromVersion, string targetVersion,
            bool fromRelease, bool targetRelease, bool setupCompleted, bool bootstrapEnabled,
            bool autoStartEnabled, bool explicitlyStopped, bool managedRuntime) =>
            fromRelease && targetRelease && setupCompleted && bootstrapEnabled && autoStartEnabled &&
            !explicitlyStopped && managedRuntime && UPilotServerRuntimeService.IsStrictSemver(fromVersion) &&
            UPilotServerRuntimeService.IsStrictSemver(targetVersion) && fromVersion != targetVersion;

        internal static ExternalPackageHandoff ReadExternalPackageHandoff()
        {
            var json = GetSessionString(ExternalPackageHandoffKey, "");
            return string.IsNullOrEmpty(json) ? null : JsonUtility.FromJson<ExternalPackageHandoff>(json);
        }

        private static void SaveExternalPackageHandoff(ExternalPackageHandoff handoff) =>
            SetSessionString(ExternalPackageHandoffKey, JsonUtility.ToJson(handoff));

        internal static bool TryBeginExternalPackageHandoff(ExternalPackageHandoff candidate)
        {
            if (candidate == null || string.IsNullOrEmpty(candidate.id) || candidate.deadlineUtcMs <= 0)
                throw new ArgumentException("包交接身份或原期限缺失。", nameof(candidate));
            var previous = ReadExternalPackageHandoff();
            if (previous != null && previous.fromPackageId == candidate.fromPackageId &&
                previous.targetPackageId == candidate.targetPackageId && previous.targetVersion == candidate.targetVersion)
            {
                var newCycle = previous.Terminal && !string.IsNullOrEmpty(previous.successorPackageId) &&
                    previous.successorPackageId == candidate.fromPackageId && previous.successorVersion == candidate.fromVersion &&
                    previous.successorContext == candidate.fromContext;
                if (!newCycle) return false; // Only a verified later registration distinguishes a new replacement cycle.
            }
            SaveExternalPackageHandoff(candidate);
            ObserveExternalPackageHandoff();
            return true;
        }

        internal static bool MatchesExternalPackageTarget(ExternalPackageHandoff handoff, string packageId,
            string version, string projectPath, int httpPort, int wsPort, string runtimeJson) =>
            handoff != null && !handoff.Terminal && handoff.targetPackageId == packageId &&
            handoff.targetVersion == version && UPilotDeploymentDiagnostics.SamePath(handoff.projectPath, projectPath) &&
            handoff.httpPort == httpPort && handoff.wsPort == wsPort && handoff.runtimeJson == runtimeJson;

        internal static void CancelExternalPackageHandoffForUserStop()
        {
            var handoff = ReadExternalPackageHandoff();
            if (handoff == null || handoff.Terminal) return;
            handoff.canceled = true;
            SaveExternalPackageHandoff(handoff);
        }

        internal static async Task<bool> PrepareExternalMatchingServerAsync(Action validateCurrent, long deadlineUtcMs)
        {
            if (validateCurrent == null) throw new ArgumentNullException(nameof(validateCurrent));
            validateCurrent();
            var prepared = PrepareExternalMatchingServerOverride != null
                ? await PrepareExternalMatchingServerOverride(validateCurrent, deadlineUtcMs)
                : await UPilotServerRuntimeService.Instance.PrepareMatchingServerForRepairAsync(validateCurrent, deadlineUtcMs);
            validateCurrent();
            return prepared;
        }

        private static string ExternalPackageContext(PackageInfo package) => package == null ? "" :
            package.resolvedPath + "|" + package.source + "|" + package.packageId;

        private static bool TryCaptureExternalPackageHandoff(PackageInfo from, PackageInfo target)
        {
            var manager = UPilotMcpServerManager.Instance;
            if (!ShouldAlignExternalPackage(from?.version, target?.version,
                    from != null && !UPilotServerRuntimeService.IsSourcePackage(from),
                    target != null && !UPilotServerRuntimeService.IsSourcePackage(target),
                    UPilotSetupState.IsCompleted, UPilotBootstrap.IsEnabled, manager.AutoStartEnabled,
                    UPilotQuickStart.IsExplicitlyStopped, true)) return false;
            return TryBeginExternalPackageHandoff(new ExternalPackageHandoff {
                id = Guid.NewGuid().ToString("N"), fromPackageId = from.packageId, fromVersion = from.version,
                fromContext = ExternalPackageContext(from), targetPackageId = target.packageId,
                targetVersion = target.version, targetContext = ExternalPackageContext(target),
                projectPath = UPilotProjectConfig.ProjectRoot, httpPort = manager.HttpPort, wsPort = manager.WsPort,
                initialServiceOperationId = manager.LifecycleSnapshot.Operation?.Id ?? "",
                initialUpdateOperationId = UPilotUpdateService.CurrentOperationId,
                runtimeJson = JsonUtility.ToJson(UPilotProjectConfig.Current.runtime),
                deadlineUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
                    UPilotTimingSettings.PackageUpdateRecoveryTimeoutSeconds * 1000L,
            });
        }

        private static bool IsCurrentExternalPackageHandoff(ExternalPackageHandoff handoff) =>
            handoff != null && ReadExternalPackageHandoff()?.id == handoff.id;

        private static void ValidateExternalPackageHandoff(ExternalPackageHandoff handoff,
            bool requireTarget, bool verifyRuntime = true)
        {
            var current = ReadExternalPackageHandoff();
            if (current?.id != handoff.id || current.Terminal)
                throw new OperationCanceledException("原包交接已结束，未继续准备或启动服务。");
            var manager = UPilotMcpServerManager.Instance;
            if (string.IsNullOrEmpty(current.updateOperationId)
                ? GetSessionBool(UpdateInProgressKey, false) ||
                    UPilotUpdateService.CurrentOperationId != (current.initialUpdateOperationId ?? "") ||
                    UPilotUpdateService.IsCurrentRunningOperation(UPilotUpdateService.CurrentOperationId)
                : current.updateOperationId != UPilotUpdateService.CurrentOperationId)
                throw new OperationCanceledException("原包交接已被其他更新任务替代，未接管其操作。");
            if (!UPilotSetupState.IsCompleted || !UPilotBootstrap.IsEnabled || !manager.AutoStartEnabled ||
                UPilotQuickStart.IsExplicitlyStopped)
                throw new OperationCanceledException("自动启动已关闭或服务已主动停止，原包交接未继续。");
            if (!UPilotDeploymentDiagnostics.SamePath(handoff.projectPath, UPilotProjectConfig.ProjectRoot) ||
                handoff.httpPort != manager.HttpPort || handoff.wsPort != manager.WsPort ||
                (verifyRuntime && handoff.runtimeJson != JsonUtility.ToJson(UPilotProjectConfig.Current.runtime)))
                throw new InvalidOperationException("包交接期间项目、端口或运行配置已变化，未继续启用或启动服务。");
            var serviceOperationId = manager.LifecycleSnapshot.Operation?.Id ?? "";
            var expectedServiceOperationId = !string.IsNullOrEmpty(current.serviceStartOperationId) ? current.serviceStartOperationId :
                !string.IsNullOrEmpty(current.stopOperationId) ? current.stopOperationId : current.initialServiceOperationId ?? "";
            if (serviceOperationId != expectedServiceOperationId)
                throw new OperationCanceledException("原包交接的服务操作已被替代，未继续准备或启动服务。");
            var package = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
            var context = ExternalPackageContext(package);
            var targetMatches = package?.packageId == handoff.targetPackageId && package.version == handoff.targetVersion &&
                context == handoff.targetContext;
            if (!targetMatches && (requireTarget || package?.packageId != handoff.fromPackageId ||
                    package.version != handoff.fromVersion || context != handoff.fromContext))
                throw new InvalidOperationException("实际加载的 UPilot 包与原交接目标不匹配，未继续准备或启动服务。");
            if (requireTarget && UPilotServerRuntimeService.BridgeRuntimeVersion != handoff.targetVersion)
                throw new InvalidOperationException("当前 Bridge 程序集尚未匹配原交接目标，未启动服务。");
            var wait = _restoreWait;
            if (wait?.operationId != handoff.id || !wait.serviceStartAttempted)
                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= handoff.deadlineUtcMs)
                    throw new TimeoutException("原包交接期限已到，未继续准备或启动服务。");
        }

        private static ExternalPackageHandoff ExternalHandoffForUpdate(string updateOperationId)
        {
            var handoff = ReadExternalPackageHandoff();
            return handoff != null && !handoff.Terminal && !string.IsNullOrEmpty(updateOperationId) &&
                handoff.updateOperationId == updateOperationId ? handoff : null;
        }

        private static bool IsExternalPackageAssemblyPending(ExternalPackageHandoff handoff)
        {
            if (handoff == null) return false;
            var package = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
            return IsExternalPackageAssemblyPendingForContext(handoff, package?.packageId, package?.version,
                ExternalPackageContext(package), UPilotServerRuntimeService.BridgeRuntimeVersion);
        }

        internal static bool IsExternalPackageAssemblyPendingForContext(ExternalPackageHandoff handoff,
            string packageId, string version, string context, string bridgeVersion) =>
            handoff != null && !handoff.Terminal && bridgeVersion == handoff.fromVersion &&
            ((packageId == handoff.fromPackageId && version == handoff.fromVersion && context == handoff.fromContext) ||
             (packageId == handoff.targetPackageId && version == handoff.targetVersion && context == handoff.targetContext));

        // Task-local once-only dispatch receipt. Reload never establishes compile or service success.
        internal static bool TryRequestExternalPackageAssemblyReload(ExternalPackageHandoff handoff,
            bool stopConfirmed, bool editorSafe, string packageId, string version, string context,
            string bridgeVersion, Action requestReload)
        {
            if (requestReload == null) throw new ArgumentNullException(nameof(requestReload));
            var current = ReadExternalPackageHandoff();
            if (string.IsNullOrEmpty(handoff?.id) || current?.id != handoff.id || current.Terminal || !current.registered ||
                current.assemblyReloadAttempted || !stopConfirmed || !editorSafe ||
                string.IsNullOrEmpty(current.targetPackageId) || string.IsNullOrEmpty(current.targetContext) ||
                string.IsNullOrEmpty(current.fromVersion) || current.fromVersion == current.targetVersion ||
                current.registeredContext != current.targetContext || packageId != current.targetPackageId ||
                version != current.targetVersion || context != current.targetContext || bridgeVersion != current.fromVersion ||
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= current.deadlineUtcMs)
                return false;
            current.assemblyReloadAttempted = true;
            SaveExternalPackageHandoff(current); // An uncertain dispatch is never replayed after polling or Domain Reload.
            try { requestReload(); }
            catch (Exception error)
            {
                FailExternalPackageHandoff(current, error.Message);
                throw;
            }
            return true;
        }

        private static void TryRequestExternalPackageAssemblyReload(ExternalPackageHandoff handoff)
        {
            var wait = _restoreWait;
            if (handoff == null || wait?.operationId != handoff.id ||
                !IsCurrentRecoveryWait(RestoreWaitKey, wait) || !IsRecoveryUpdateCurrent(RestoreWaitKey, wait) ||
                !GetSessionBool(UpdateCompletedKey, false)) return;
            try
            {
                ValidateExternalPackageHandoff(handoff, false);
                var package = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
                var editorSafe = !EditorApplication.isCompiling && !EditorApplication.isUpdating &&
                    !EditorApplication.isPlayingOrWillChangePlaymode;
                var stopConfirmed = PackageStopAllowsRecovery(out _);
                TryRequestExternalPackageAssemblyReload(handoff, stopConfirmed, editorSafe,
                    package?.packageId, package?.version, ExternalPackageContext(package),
                    UPilotServerRuntimeService.BridgeRuntimeVersion, EditorUtility.RequestScriptReload);
            }
            catch (Exception error)
            {
                if (error is OperationCanceledException) CancelExternalPackageHandoffForUserStop();
                else FailExternalPackageHandoff(handoff, error.Message);
                if (GetSessionString(UpdateOwnerKey, "") == handoff.updateOperationId) ClearUpdateState();
                if (error is OperationCanceledException && UPilotUpdateService.IsCurrentRunningOperation(handoff.updateOperationId))
                    UPilotUpdateService.SetOperationCancelled(error.Message, "请求原包程序集重载", handoff.updateOperationId);
                if (!(error is OperationCanceledException))
                    UPilotUpdateService.ReportUpdateFailure("原包程序集重载请求失败", error,
                        handoff.updateOperationId, "请求原包程序集重载");
            }
        }

        private static void FailExternalPackageHandoff(ExternalPackageHandoff handoff, string failure)
        {
            if (!IsCurrentExternalPackageHandoff(handoff)) return;
            var current = ReadExternalPackageHandoff();
            if (current.Terminal) return;
            current.failed = true;
            current.failure = failure;
            SaveExternalPackageHandoff(current);
        }

        private static void CompleteExternalPackageHandoff(string updateOperationId)
        {
            var handoff = ExternalHandoffForUpdate(updateOperationId);
            if (handoff == null) return;
            handoff.completed = true;
            SaveExternalPackageHandoff(handoff);
        }

        private static bool RecordExternalPackageRegistered(PackageInfo package)
        {
            var actualPackage = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
            var context = ExternalPackageContext(package);
            var actualPackageVerified = package != null && actualPackage != null &&
                package.packageId == actualPackage.packageId && package.version == actualPackage.version &&
                context == ExternalPackageContext(actualPackage);
            return RecordExternalPackageRegistration(package?.packageId, package?.version, context, actualPackageVerified);
        }

        internal static bool RecordExternalPackageRegistration(string packageId, string version, string context,
            bool actualPackageVerified = false)
        {
            var handoff = ReadExternalPackageHandoff();
            if (handoff == null) return false;
            var updateOwner = GetSessionString(UpdateOwnerKey, "");
            var matchesOriginalTarget = packageId == handoff.targetPackageId && version == handoff.targetVersion;
            var explicitSuccessorOwnsTarget = !string.IsNullOrEmpty(updateOwner) && updateOwner != handoff.updateOperationId &&
                GetSessionBool(UpdateInProgressKey, false) && UPilotUpdateService.IsCurrentRunningOperation(updateOwner) &&
                GetSessionString(TargetVersionKey, "") == version;
            // Consume a late event from the original terminal handoff, while allowing an explicit
            // successor that itself requested this target to receive its own registration result.
            if (handoff.Terminal)
            {
                if (actualPackageVerified && (!matchesOriginalTarget || context != handoff.targetContext))
                {
                    // A later registered package is an observed fact, not permission to resume this terminal task.
                    handoff.successorPackageId = packageId;
                    handoff.successorVersion = version;
                    handoff.successorContext = context;
                    SaveExternalPackageHandoff(handoff);
                }
                return matchesOriginalTarget && !explicitSuccessorOwnsTarget;
            }
            if (string.IsNullOrEmpty(handoff.updateOperationId)
                ? !string.IsNullOrEmpty(updateOwner) || UPilotUpdateService.CurrentOperationId != (handoff.initialUpdateOperationId ?? "") ||
                    UPilotUpdateService.IsCurrentRunningOperation(UPilotUpdateService.CurrentOperationId)
                : !string.IsNullOrEmpty(updateOwner) && updateOwner != handoff.updateOperationId)
            {
                FailExternalPackageHandoff(handoff, "原包交接已被显式更新替代。");
                return matchesOriginalTarget && !explicitSuccessorOwnsTarget;
            }
            if (!matchesOriginalTarget || context != handoff.targetContext)
            {
                FailExternalPackageHandoff(handoff, "包注册结果与冻结目标不符；请检查后手动修复。");
                if (!string.IsNullOrEmpty(handoff.updateOperationId) && updateOwner == handoff.updateOperationId)
                    ClearUpdateState();
                Logger.LogError("UPDATE", "[UPilot] 包注册结果与冻结目标不符；自动配套已结束，请检查后手动修复。");
                return true;
            }
            handoff.registered = true;
            handoff.registeredContext = context;
            SaveExternalPackageHandoff(handoff);
            return false;
        }

        private static bool ResumeExternalPackageHandoff()
        {
            var handoff = ReadExternalPackageHandoff();
            if (handoff == null || handoff.Terminal) return false;
            try
            {
                RecoverExternalPackageReceipts(handoff);
                ValidateExternalPackageHandoff(handoff, false);
                if (handoff.preparationAttempted && !handoff.preparationCompleted)
                    throw new InvalidOperationException("Domain Reload 中断了配套准备；未重放下载或启用，请手动修复。");
                if (string.IsNullOrEmpty(handoff.updateOperationId))
                {
                    _ = ObserveExternalPackagePreparationAsync(handoff.targetVersion, true, handoff.targetPackageId);
                    return true;
                }
                if (!UPilotUpdateService.IsCurrentRunningOperation(handoff.updateOperationId))
                    throw new InvalidOperationException("原更新已结束或接纳结果未知；未重新派发停启。");
                // A new domain can miss registeredPackages; its actual loaded target is stronger evidence.
                var package = PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
                if (package?.packageId == handoff.targetPackageId && package.version == handoff.targetVersion &&
                    ExternalPackageContext(package) == handoff.targetContext)
                {
                    RecordExternalPackageRegistered(package);
                    MarkPackageUpdateCompleted();
                }
                return false;
            }
            catch (Exception error)
            {
                if (error is OperationCanceledException) CancelExternalPackageHandoffForUserStop();
                else FailExternalPackageHandoff(handoff, error.Message);
                if (GetSessionString(UpdateOwnerKey, "") == handoff.updateOperationId) ClearUpdateState();
                if (error is OperationCanceledException && UPilotUpdateService.IsCurrentRunningOperation(handoff.updateOperationId))
                    UPilotUpdateService.SetOperationCancelled(error.Message, "恢复原包交接", handoff.updateOperationId);
                if (!(error is OperationCanceledException))
                    UPilotUpdateService.ReportUpdateFailure("外部包交接无法继续", error, handoff.updateOperationId, "恢复原包交接");
                return true;
            }
        }

        private static void RecoverExternalPackageReceipts(ExternalPackageHandoff handoff)
        {
            if (string.IsNullOrEmpty(handoff.updateOperationId)) return;
            var manager = UPilotMcpServerManager.Instance;
            manager.EnsureInitialServiceRecovery();
            if (handoff.stopAttempted && (string.IsNullOrEmpty(handoff.stopOperationId) ||
                string.IsNullOrEmpty(GetSessionString(PackageStopKey, ""))))
            {
                // previouslyAttempted forbids admission if the exact original request has no receipt.
                var original = UPilotUpdateService.BeginServiceUpdate(manager, UPilotServerStopOrigin.PackageUpdate,
                    handoff.updateOperationId, handoff.deadlineUtcMs, previouslyAttempted: true);
                if (!original.Accepted) throw new InvalidOperationException("原包停止请求无法确认，未重放停止。");
                handoff.stopOperationId = original.OperationId;
                SaveExternalPackageHandoff(handoff);
                UPilotUpdateService.RecordServiceStopOperation(handoff.updateOperationId, original.OperationId);
                SetSessionString(PackageStopKey, original.OperationId);
            }
            var json = GetSessionString(RestoreWaitKey, "");
            var wait = string.IsNullOrEmpty(json) ? null : JsonUtility.FromJson<RecoveryWait>(json);
            if (wait?.operationId == handoff.id) _restoreWait = wait;
            if (wait?.operationId == handoff.id && wait.serviceStartAttempted &&
                string.IsNullOrEmpty(handoff.serviceStartOperationId))
            {
                var receipt = manager.FindServiceRequest("package-service-start-" + handoff.id);
                if (receipt == null) throw new InvalidOperationException("原包启动接纳结果未知，未重新派发。");
                handoff.serviceStartOperationId = receipt.OperationId;
                SaveExternalPackageHandoff(handoff);
            }
        }

        private static async Task PrepareExternalPackageRuntimeAsync(ExternalPackageHandoff handoff)
        {
            ValidateExternalPackageHandoff(handoff, true);
            await UPilotSetupState.VerifyServiceConfigurationAsync();
            ValidateExternalPackageHandoff(handoff, true);
            if (handoff.preparationCompleted)
            {
                await UPilotSetupState.VerifyServiceSelectionAsync(UPilotSetupState.CaptureSelection(Array.Empty<string>()));
                ValidateExternalPackageHandoff(handoff, true);
                return;
            }
            if (handoff.preparationAttempted)
                throw new InvalidOperationException("原配套准备结果未知，未重放准备或启用。");
            handoff.preparationAttempted = true;
            SaveExternalPackageHandoff(handoff);
            var changed = false;
            await UPilotMcpServerManager.Instance.ApplyUpdateRuntimeAsync(handoff.updateOperationId, async () =>
            {
                changed = await PrepareExternalMatchingServerAsync(
                    () => ValidateExternalPackageHandoff(handoff, true, verifyRuntime: false), handoff.deadlineUtcMs);
            });
            ValidateExternalPackageHandoff(handoff, true, verifyRuntime: false);
            var runtime = UPilotProjectConfig.Current.runtime;
            var previous = JsonUtility.FromJson<UPilotRuntimeConfig>(handoff.runtimeJson);
            if ((!changed && JsonUtility.ToJson(runtime) != handoff.runtimeJson) ||
                (changed && (runtime.mode != previous.mode || runtime.pythonPath != previous.pythonPath ||
                    runtime.serverVersion != handoff.targetVersion || string.IsNullOrWhiteSpace(runtime.serverExePath))))
                throw new InvalidOperationException("准备完成后的运行配置无法关联到原包交接，未启动服务。");
            handoff.runtimeJson = JsonUtility.ToJson(runtime);
            SaveExternalPackageHandoff(handoff);
            await UPilotSetupState.VerifyServiceSelectionAsync(UPilotSetupState.CaptureSelection(Array.Empty<string>()));
            ValidateExternalPackageHandoff(handoff, true);
            handoff.preparationCompleted = true;
            SaveExternalPackageHandoff(handoff);
        }
    }
}
