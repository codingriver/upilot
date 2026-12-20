// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        internal static string ResolvePythonEntryPreference(string storedPath, bool? managedMarker,
            string projectRoot, string defaultEntry, out bool managed)
        {
            var path = string.IsNullOrWhiteSpace(storedPath) ? defaultEntry : storedPath.Trim();
            var absolute = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(projectRoot, path)).Replace('\\', '/');
            var legacyCache = Path.Combine(projectRoot, "Library", "PackageCache", PackageName + "@").Replace('\\', '/');
            managed = managedMarker ?? (LifecycleIdentity.SamePath(absolute, defaultEntry) ||
                (absolute.StartsWith(legacyCache, StringComparison.OrdinalIgnoreCase) &&
                 absolute.EndsWith("/upilotserver~/run_upilot_mcp.py", StringComparison.OrdinalIgnoreCase)));
            return managed ? defaultEntry : path;
        }

        internal static bool CanEditServiceLaunchSettings(LifecycleSnapshot snapshot, bool invalidRecord, out string reason)
        {
            if (!invalidRecord && snapshot != null && snapshot.State == LifecycleState.Offline &&
                snapshot.Operation?.Kind == LifecycleOperationKind.Stop &&
                snapshot.Operation.Outcome == LifecycleOutcome.Succeeded && !snapshot.HasPendingEffects)
            { reason = ""; return true; }
            reason = "请先明确停止 UPilot 服务并等待停止确认，再修改或保存运行环境、连接地址和 Python 入口。";
            return false;
        }

        internal bool CanEditServiceLaunchSettings(out string reason)
        {
            lock (_lifecycleIngress)
            {
                if (!CanEditServiceLaunchSettings(_machine?.Snapshot(), _preserveInvalidRecord, out reason)) return false;
                if (UPilotQuickStart.IsRepairing || UPilotServiceMaintenance.IsActive ||
                    UPilotUpdateService.Instance.IsUpdateRunning || UPilotUpdateService.Instance.IsServiceStartBlocked ||
                    UPilotServerRuntimeService.Instance.DownloadState.IsRunning ||
                    UPilotServerRuntimeService.Instance.PythonEnvironmentState.IsRunning ||
                    UStatusService.IsBusy(UStatusService.Current))
                { reason = "请等待编译、安装、下载、更新或维护完成后再保存服务启动配置。"; return false; }
                return true;
            }
        }

        // The same ingress lock excludes a new service command during the synchronous commit.
        // This projection does not admit an operation or create another lifecycle state.
        internal void SaveWhileServiceStopped(Action save)
        {
            if (save == null) throw new ArgumentNullException(nameof(save));
            lock (_lifecycleIngress)
            {
                if (!CanEditServiceLaunchSettings(out var reason)) throw new InvalidOperationException(reason);
                save();
            }
        }

        internal void ApplyVerifiedProjectPreferences(UPilotProjectSettingsValues values, ISet<string> fields)
        {
            if (fields.Contains(nameof(values.autoStart))) _autoStart = values.autoStart;
            if (fields.Contains(nameof(values.pythonEntryPath)))
            {
                _pythonEntryPath = values.pythonEntryPath;
                _pythonEntryManaged = LifecycleIdentity.SamePath(values.pythonEntryPath, DefaultPythonEntry);
            }
        }
    }
}
