// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot
{
    /// <summary>Explicit Unity process restart, independent of UPilot service recovery and watchdog diagnostics.</summary>
    public static class UPilotEditorRestartService
    {
        private const string CommandName = "editor.forceRestart";

        internal static void Register(UPilotBridge bridge)
        {
            if (bridge == null) throw new ArgumentNullException(nameof(bridge));
            Register(bridge.Router,
                (id, token) => bridge.SendResultAsync(id, CommandName, new GenericOkPayload { ok = true }, token),
                bridge.EnqueueUntracked, ForceRestartUnityEditor);
        }

        // Per-registration dependencies let isolated tests exercise the real handler without launching processes.
        // There is no mutable test hook, recovery loop, deadline, or persisted restart setting here.
        internal static void Register(UPilotCommandRouter router,
            Func<string, CancellationToken, Task> acknowledge, Action<Action> enqueue, Action restart)
        {
            if (router == null) throw new ArgumentNullException(nameof(router));
            if (acknowledge == null) throw new ArgumentNullException(nameof(acknowledge));
            if (enqueue == null) throw new ArgumentNullException(nameof(enqueue));
            if (restart == null) throw new ArgumentNullException(nameof(restart));
            router.Register(new CommandDescriptor(CommandName, category: "editor", idempotent: false, destructive: true),
                (id, json, token) => HandleForceRestartAsync(id, token, acknowledge, enqueue, restart));
        }

        private static async Task HandleForceRestartAsync(string id, CancellationToken token,
            Func<string, CancellationToken, Task> acknowledge, Action<Action> enqueue, Action restart)
        {
            Logger.LogWarning("SYSTEM", "收到 editor.forceRestart 命令，即将强制重启编辑器");
            // This legacy wire reply acknowledges the explicit request, not a completed process restart.
            await acknowledge(id, token);
            enqueue(restart);
        }

        /// <summary>
        /// 强制重启 Unity 编辑器：先杀掉当前进程再重新打开项目。
        /// 创建一个外部脚本来完成杀进程和重启。
        /// </summary>
        public static void ForceRestartUnityEditor()
        {
            UPilotOperationTracker.Instance.RecordSystemEvent(
                "sys.force.restart", "强制重启Unity",
                $"project={Application.dataPath} pid={System.Diagnostics.Process.GetCurrentProcess().Id}",
                "critical");

            try
            {
                var projectPath = Path.GetDirectoryName(Application.dataPath);
                var unityExePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrEmpty(unityExePath))
                {
                    Logger.LogError("SYSTEM", "[UPilot] 无法获取 Unity 编辑器路径，放弃重启");
                    return;
                }

                var pid = System.Diagnostics.Process.GetCurrentProcess().Id;

#if UNITY_EDITOR_WIN
                var restartScript = Path.Combine(Path.GetTempPath(), $"upilot_restart_{pid}.bat");
                var scriptContent =
                    $"@echo off\r\n" +
                    $"echo [UPilot] Waiting for Unity (PID {pid}) to exit...\r\n" +
                    $"taskkill /F /PID {pid} >nul 2>&1\r\n" +
                    $"timeout /t 3 /nobreak >nul\r\n" +
                    $"echo [UPilot] Restarting Unity project: {projectPath}\r\n" +
                    $"\"{unityExePath}\" -projectPath \"{projectPath}\"\r\n" +
                    $"del \"%~f0\"\r\n";
                File.WriteAllText(restartScript, scriptContent, Encoding.Default);

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c \"{restartScript}\"",
                    UseShellExecute = true,
                    CreateNoWindow = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                };
                System.Diagnostics.Process.Start(psi);
#else
                var restartScript = Path.Combine(Path.GetTempPath(), $"upilot_restart_{pid}.sh");
                var scriptContent =
                    $"#!/bin/bash\n" +
                    $"echo '[UPilot] Waiting for Unity (PID {pid}) to exit...'\n" +
                    $"kill -9 {pid} 2>/dev/null\n" +
                    $"sleep 3\n" +
                    $"echo '[UPilot] Restarting Unity project: {projectPath}'\n" +
                    $"\"{unityExePath}\" -projectPath \"{projectPath}\" &\n" +
                    $"rm -f \"$0\"\n";
                File.WriteAllText(restartScript, scriptContent, Encoding.UTF8);

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "/bin/bash",
                    Arguments = restartScript,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                System.Diagnostics.Process.Start(psi);
#endif
                Logger.ReportWarning("SYSTEM", $"[UPilot] 重启脚本已启动，Unity 即将关闭");
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("SYSTEM", "强制重启失败", ex);
            }
        }

    }
}
