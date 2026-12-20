// -----------------------------------------------------------------------
// upilot Editor — first-run setup state.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;

namespace CodingRiver.UPilot
{
    public static class UPilotSetupState
    {
        private static Task<UPilotSetupConfigurationAssessment> _inspection;
        private static (string Project, string Package, bool Source, string Entry, bool Completed,
            long Revision, string PythonPath, string PythonLock) _inspectionInputs;
        private static int _inspectionGeneration;
        internal static UPilotSetupConfigurationAssessment CurrentConfigurationAssessment { get; private set; }
        public static bool IsCompleted => EditorPrefs.GetBool(UPilotPreferences.SetupCompletedKey, false);
        internal static bool HasCompletionMarker => EditorPrefs.HasKey(UPilotPreferences.SetupCompletedKey);
        internal static bool WasReset => HasCompletionMarker && !IsCompleted;

        public static void MarkCompleted()
        {
            EditorPrefs.SetBool(UPilotPreferences.SetupCompletedKey, true);
            if (!EditorPrefs.HasKey(UPilotPreferences.SetupCompletedKey) ||
                !EditorPrefs.GetBool(UPilotPreferences.SetupCompletedKey, false))
                throw new InvalidOperationException("首次配置完成标记未能回读确认。");
            _inspectionGeneration++;
            _inspectionInputs = default;
            CurrentConfigurationAssessment = new UPilotSetupConfigurationAssessment(
                UPilotSetupConfigurationKind.Completed, "首次配置已保存。服务连接结果以 Manager 为准。", Array.Empty<string>());
        }

        internal static Task<UPilotSetupConfigurationAssessment> InspectConfigurationAsync(bool manual = false)
        {
            var completed = IsCompleted;
            if (completed && !manual)
                return Task.FromResult(CurrentConfigurationAssessment ??= new UPilotSetupConfigurationAssessment(
                    UPilotSetupConfigurationKind.Completed, "首次配置已保存。", Array.Empty<string>()));
            var project = UPilotProjectConfig.ProjectRoot;
            var package = UPilotPackageIdentity.PackageRoot;
            bool source = UPilotPackageIdentity.Channel == "source";
            var entry = PythonEntry(project, package, source);
            var binding = UPilotPythonRuntimeSettings.ReadBinding();
            var inputs = (project, package, source, entry, completed, UPilotProjectConfig.Revision,
                binding?.interpreterPath, binding?.lockSha256);
            var pending = _inspection?.IsCompleted == false ? _inspection : null;
            if (pending != null && inputs == _inspectionInputs) return pending;

            _inspectionInputs = inputs;
            return _inspection = InspectCoreAsync(project, completed, package, source, entry, binding,
                ++_inspectionGeneration, pending);
        }

        private static string PythonEntry(string project, string package, bool source)
        {
            if (source) return Path.Combine(package, "upilotserver~", "run_upilot_mcp.py");
            var entry = UPilotMcpServerManager.Instance.PythonEntryPath;
            return string.IsNullOrEmpty(entry) ? Path.Combine(package, "upilotserver~", "run_upilot_mcp.py") : Path.Combine(project, entry);
        }

        private static async Task<UPilotSetupConfigurationAssessment> InspectCoreAsync(string project, bool completed,
            string packageRoot, bool source, string entry, UPilotLocalPythonBinding binding, int generation,
            Task<UPilotSetupConfigurationAssessment> pending)
        {
            // A superseding request waits for the previous file inspection to release its locks.
            if (pending != null) await Task.WhenAny(pending);
            UPilotSetupConfigurationAssessment assessment;
            // PackageManager and EditorPrefs facts were captured on the main thread.
            try { assessment = await Task.Run(() => UPilotSetupConfiguration.InspectAt(project, completed, packageRoot, source, entry, binding)); }
            catch (UPilotSetupConfigurationException ex)
            {
                Logger.ReportFailure("SETUP", "读取首次配置证据失败；project=" + project + "；配置未知，未执行修复。", ex,
                    scope: "setup-configuration:" + project);
                assessment = new UPilotSetupConfigurationAssessment(UPilotSetupConfigurationKind.InvalidConfiguration,
                    (IsCompleted ? "首次配置已保存，但当前配置无法确认。" : ex.Message) + "\n" + ex.InnerException?.Message, ex.EvidencePaths);
            }
            if (generation == _inspectionGeneration && completed == IsCompleted)
                CurrentConfigurationAssessment = assessment;
            return assessment;
        }

        internal static UPilotSetupConfigurationSelection CaptureSelection(IEnumerable<string> enabledAgentClients,
            bool? projectWriteAccessApproved = null)
        {
            var project = UPilotProjectConfig.Current;
            var runtime = project.runtime ?? throw new InvalidOperationException("所选服务运行方式尚未保存。");
            var mcp = project.mcp ?? throw new InvalidOperationException("所选端口尚未保存。");
            var package = UPilotPackageIdentity.PackageRoot;
            var source = UPilotPackageIdentity.Channel == "source";
            return new UPilotSetupConfigurationSelection {
                ProjectRoot = UPilotProjectConfig.ProjectRoot, PackageRoot = package, SourcePackage = source,
                PythonEntry = PythonEntry(UPilotProjectConfig.ProjectRoot, package, source),
                WsHost = mcp.wsHost, WsPort = mcp.wsPort, HttpPort = mcp.httpPort,
                RuntimeMode = runtime.mode, RuntimePath = runtime.mode == "exe" ? runtime.serverExePath : runtime.pythonPath,
                PythonBinding = UPilotPythonRuntimeSettings.Binding,
                ServerVersion = string.IsNullOrEmpty(runtime.serverVersion) ? null : runtime.serverVersion,
                EnabledAgentClients = UPilotSetupConfiguration.NormalizeClients(enabledAgentClients),
                ProjectWriteAccessApproved = projectWriteAccessApproved
            };
        }

        internal static Task VerifyServiceConfigurationAsync()
        {
            var project = UPilotProjectConfig.ProjectRoot;
            var binding = UPilotPythonRuntimeSettings.ReadBinding();
            return Task.Run(() => UPilotSetupConfiguration.VerifyServiceAt(project, binding));
        }

        internal static async Task VerifyServiceSelectionAsync(UPilotSetupConfigurationSelection selection)
        {
            var frozen = selection.Freeze();
            await Task.Run(() => UPilotSetupConfiguration.VerifyServiceSelectionAt(frozen));
            VerifyBinding(frozen);
        }

        internal static Task VerifyAndMarkCompletedAsync(UPilotSetupConfigurationSelection selection,
            Action markCompleted = null, Func<Task> verifyIntegrations = null)
        {
            selection = selection.Freeze();
            return UPilotSetupConfiguration.VerifyAndCommitAsync(selection,
                verifyIntegrations ?? (() => Task.Run(() => UPilotSetupConfiguration.VerifyIntegrations(selection))),
                () =>
                {
                    VerifyBinding(selection);
                    (markCompleted ?? MarkCompleted)();
                });
        }

        private static void VerifyBinding(UPilotSetupConfigurationSelection selection)
        {
            if (selection.RuntimeMode != "python") return;
            var actual = UPilotPythonRuntimeSettings.ReadBinding();
            if (actual?.interpreterPath != selection.PythonBinding?.interpreterPath ||
                actual?.lockSha256 != selection.PythonBinding?.lockSha256)
                throw new IOException("本机 Python 运行绑定已变化，请重新确认。");
        }

        public static void OpenFirstSetup()
        {
            UPilotMainWindow.OpenSetup();
        }

        public static void ResetSetupState()
        {
            if (!EditorUtility.DisplayDialog(
                    "Reset UPilot setup?",
                    "This only resets the first-run setup marker for the current Unity project. Existing ports and config files are not deleted.",
                    "Reset",
                    "Cancel"))
                return;

            ResetCompletionMarker();
            UPilotMainWindow.OpenSetup();
        }

        internal static void ResetCompletionMarker()
        {
            UPilotBootstrap.SuppressPendingAutomaticStartForConfiguration();
            UPilotBootstrap.ClearAutomaticStartFailure();
            EditorPrefs.SetBool(UPilotPreferences.SetupCompletedKey, false);
            _inspectionGeneration++;
            _inspectionInputs = default;
            CurrentConfigurationAssessment = null;
        }
    }
}
