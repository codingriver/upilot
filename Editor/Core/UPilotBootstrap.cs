// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using UnityEditor;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    [InitializeOnLoad]
    public static class UPilotBootstrap
    {
        public const string EnabledPrefKey = "CodingRiver.UPilot.BridgeEnabled";
        private static readonly string ServerStartCycleId = Guid.NewGuid().ToString("N");
        // Cancellation belongs only to this bootstrap callback, never to service lifecycle state.
        private static readonly CancellationTokenSource AutomaticStartCancellation = new CancellationTokenSource();

        internal static bool IsAdoptingExistingConfiguration { get; private set; }
        internal static string AutomaticStartFailure { get; private set; }
        internal static void ClearAutomaticStartFailure() => AutomaticStartFailure = null;

        internal static void SuppressPendingAutomaticStartForConfiguration()
        {
            EditorApplication.update -= TryStartMcpServer;
            AutomaticStartCancellation.Cancel();
        }

        internal static async Task ObserveAutomaticStartPreflightAsync(Func<Task> verify, Action dispatch,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return;
            await verify();
            if (!cancellationToken.IsCancellationRequested) dispatch();
        }

        public static bool IsEnabled
        {
            get => EditorPrefs.GetBool(UPilotPreferences.BridgeEnabledKey, true);
            set => EditorPrefs.SetBool(UPilotPreferences.BridgeEnabledKey, value);
        }

        static UPilotBootstrap()
        {
            try
            {
                var processRole = UPilotBridge.DetermineProcessRole();
                if (!UPilotBridge.IsMainEditorProcess(processRole))
                {
                    UPilotEditorProcess.LogAuxiliaryStartup(
                        $"[UPilotBootstrap] Startup skipped for auxiliary Unity process role '{processRole}'.");
                    return;
                }

                UPilotStartupDiagnostics.EnterBootstrap();
                UPilotStartupDiagnostics.BeginServerStartCycle(ServerStartCycleId);
                UPilotProjectConfig.Reload();
                Logger.LogDebug("STARTUP", "[UPilotBootstrap] static constructor");
                UPilotProjectConfig.ApplyEndpoints(UPilotBridge.Instance);
                // Run once in the main Editor even when Manager is already Ready or auto-start is off.
                EditorApplication.update += UPilotAgentSetup.SyncOnceAfterEditorLoad;
                EditorApplication.update += TryStartMcpServer;
            }
            catch (Exception ex)
            {
                ReportBootstrapError("UPilot 初始化失败", ex);
            }
        }

        private static bool NeedsLocalPythonConfiguration()
        {
            if (!UPilotProjectConfig.IsValid) return false;
            var runtime = UPilotProjectConfig.Current.runtime;
            if (runtime?.mode != "python") return false;
            if (!string.IsNullOrEmpty(runtime.pythonPath)) return !File.Exists(runtime.pythonPath);
            return UPilotPackageIdentity.Channel != "source";
        }

        private static async void TryStartMcpServer()
        {
            var token = AutomaticStartCancellation.Token;
            try
            {
                if (UPilotUpdateService.Instance.IsServiceStartBlocked) return;
                EditorApplication.update -= TryStartMcpServer;
                if (!CanContinueStartup(token)) return;
                var manager = UPilotMcpServerManager.Instance;
                manager.EnsureInitialServiceRecovery();
                if (!manager.CanAutomaticallyStartServer) return;

                bool completed = UPilotSetupState.IsCompleted;
                if (UPilotServerRuntimeService.Instance.NeedsLegacyPythonMigration ||
                    completed && NeedsLocalPythonConfiguration())
                {
                    if (!UnityEngine.Application.isBatchMode)
                        UPilotMainWindow.OpenPythonSetup("");
                    return;
                }

                if (!completed)
                {
                    if (UnityEngine.Application.isBatchMode) return;
                    if (UPilotSetupState.WasReset)
                    {
                        UPilotMainWindow.OpenAfterConfigurationInspection(UPilotSetupConfigurationKind.FirstSetup);
                        return;
                    }

                    IsAdoptingExistingConfiguration = true;
                    var revision = UPilotProjectConfig.Revision;
                    var assessment = await UPilotSetupState.InspectConfigurationAsync();
                    if (!CanContinueStartup(token) || UPilotSetupState.HasCompletionMarker ||
                        !manager.CanAutomaticallyStartServer) return;
                    EnsureCurrentConfiguration(revision);

                    if (assessment.Kind != UPilotSetupConfigurationKind.ExistingConfiguration)
                    {
                        UPilotMainWindow.OpenAfterConfigurationInspection(assessment.Kind);
                        return;
                    }
                    if (NeedsLocalPythonConfiguration())
                    {
                        UPilotMainWindow.OpenPythonSetup(assessment.Saved.RuntimePath);
                        return;
                    }

                    await UPilotSetupState.VerifyAndMarkCompletedAsync(assessment.Saved, markCompleted: () =>
                    {
                        if (!CanContinueStartup(token) || UPilotSetupState.HasCompletionMarker ||
                            !manager.CanAutomaticallyStartServer)
                            throw new OperationCanceledException();
                        EnsureCurrentConfiguration(revision);
                        UPilotAgentSetup.SyncSetupClients(assessment.Saved);
                        UPilotSetupState.MarkCompleted();
                    });
                    Logger.Log("STARTUP", "已验证并采用本机已有 UPilot 配置。");
                }

                if (!CanStartServer(manager, token)) return;
                await UPilotUserPreferences.EnsureLoadedAsync().OnEditorUpdate();
                if (!CanStartServer(manager, token)) return;
                var context = manager.CapturePreparedServiceContext();
                await ObserveAutomaticStartPreflightAsync(UPilotSetupState.VerifyServiceConfigurationAsync, () =>
                {
                    if (!CanStartServer(manager, token)) return;
                    manager.ValidatePreparedServiceContext(context);
                    manager.ValidateAndAutoFixPath();
                    manager.ValidatePreparedServiceContext(context);
                    var admission = manager.StartServerAutomatically();
                    if (!admission.Accepted)
                        throw new InvalidOperationException("Manager 未接纳自动启动：" + admission.Reason);
                }, token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                EditorApplication.update -= TryStartMcpServer;
                AutomaticStartFailure = ex.Message;
                ReportBootstrapError("自动启动 UPilot 失败", ex);
            }
            finally
            {
                IsAdoptingExistingConfiguration = false;
            }
        }

        private static bool CanContinueStartup(CancellationToken token) =>
            !token.IsCancellationRequested && IsEnabled &&
            !UPilotUpdateService.Instance.IsServiceStartBlocked &&
            UPilotUpdateService.Instance.GetOperationStatus().Phase != UPilotUpdateOperationPhase.Failed;

        private static bool CanStartServer(UPilotMcpServerManager manager, CancellationToken token) =>
            CanContinueStartup(token) && UPilotSetupState.IsCompleted && !UPilotQuickStart.IsExplicitlyStopped &&
            manager.AutoStartEnabled && manager.CanAutomaticallyStartServer;

        private static void EnsureCurrentConfiguration(long revision)
        {
            if (revision != UPilotProjectConfig.Revision)
                throw new InvalidOperationException("检查期间项目配置已变化，请重新检查。");
        }

        private static void ReportBootstrapError(string context, Exception ex)
        {
            Logger.ReportFailure("STARTUP", "[UPilotBootstrap] " + context + "：" + ex.Message, ex);
        }
    }
}
