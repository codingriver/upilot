// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // Local Unity process facts shared by the compile owner and Bridge. No service state or commands.
    internal static class UPilotEditorProcess
    {
        internal static string ComputeProjectPathHash(string root)
        {
            var normalized = root.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
            using var sha = SHA256.Create();
            var digest = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
            var result = new StringBuilder(16);
            for (var i = 0; i < 8; i++) result.Append(digest[i].ToString("x2"));
            return result.ToString();
        }

        internal static string DetermineProcessRole()
        {
            var isAssetImportWorker = false;
            try { isAssetImportWorker = AssetDatabase.IsAssetImportWorkerProcess(); }
            catch { /* older Unity versions may not expose worker state here */ }
            return DetermineProcessRoleFromArguments(Application.isBatchMode, isAssetImportWorker,
                Environment.GetCommandLineArgs() ?? Array.Empty<string>());
        }

        internal static bool IsMainEditorProcess() =>
            string.Equals(DetermineProcessRole(), "mainEditor", StringComparison.Ordinal);

        // Auxiliary processes skip the main bootstrap and must not publish settings or open its log file.
        internal static void LogAuxiliaryStartup(string message, string projectConfigPath = null, string userSettingsPath = null)
        {
            projectConfigPath ??= UPilotProjectConfig.ConfigPath;
            try
            {
                string level = UPilotProjectConfig.Load(projectConfigPath).outputs.logLevel;
                if (level != nameof(Logger.LogLevel.Debug) && level != nameof(Logger.LogLevel.Info)) return;
                if (UPilotUserSettings.Load(userSettingsPath ?? UPilotUserSettings.ConfigPath, out _).logToUnityConsole)
                    UnityEngine.Debug.Log(message);
            }
            catch (Exception error)
            {
                UnityEngine.Debug.LogException(new InvalidOperationException("Read auxiliary startup log settings: " + projectConfigPath, error));
            }
        }

        internal static string DetermineProcessRoleFromArguments(bool isBatchMode, bool isAssetImportWorker, string[] args)
        {
            if (isBatchMode) return "batchMode";
            if (isAssetImportWorker) return "assetImportWorker";
            args ??= Array.Empty<string>();
            foreach (var argument in args)
                if ((argument ?? "").Trim().IndexOf("assetimportworker", StringComparison.OrdinalIgnoreCase) >= 0)
                    return "assetImportWorker";
            for (var index = 0; index < args.Length; index++)
            {
                var value = (args[index] ?? "").Trim();
                if ((string.Equals(value, "-ump-process-role", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(value, "-editor-mode", StringComparison.OrdinalIgnoreCase)) &&
                    index + 1 < args.Length && string.Equals(args[index + 1], "profiler", StringComparison.OrdinalIgnoreCase))
                    return "profiler";
                if (string.Equals(value, "-ump-process-role", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
                {
                    var role = (args[index + 1] ?? "").Trim();
                    if (!string.IsNullOrEmpty(role) && !string.Equals(role, "editor", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(role, "main", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(role, "main-editor", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(role, "mainEditor", StringComparison.OrdinalIgnoreCase)) return "worker";
                }
            }
            foreach (var argument in args)
            {
                var value = (argument ?? "").Trim();
                if (string.Equals(value, "-adb2", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "-ump", StringComparison.OrdinalIgnoreCase) ||
                    value.StartsWith("-worker", StringComparison.OrdinalIgnoreCase)) return "worker";
            }
            return "mainEditor";
        }

        internal static long GetCurrentProcessCreatedAt()
        {
            try
            {
                using var process = Process.GetCurrentProcess();
#if UNITY_EDITOR_OSX
                return new DateTime(ServerProcessIdentity.ReadCreatedAt(process), DateTimeKind.Utc).ToFileTimeUtc();
#else
                return process.StartTime.ToUniversalTime().ToFileTimeUtc();
#endif
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("SYSTEM", "读取当前 Unity 进程创建时间失败", ex, fingerprint: "editor-process-created-at");
                return 0;
            }
        }
    }
}
