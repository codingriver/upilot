// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;

namespace CodingRiver.UPilot
{
    /// <summary>本次启动的冻结描述。运行时差异只在创建描述时处理。</summary>
    [Serializable]
    internal sealed class ServerLaunchSpec
    {
        public string executablePath;
        public string distributionExecutablePath;
        public string arguments;
        public string projectPath;
        public string expectedEntry;
        public string expectedModuleRoot;
        public string[] serviceExecutablePaths;
        public string[] environmentKeys;
        public string[] environmentValues;
        public int httpPort, wsPort;
        public bool sourceRuntime;

        internal ServerLaunchSpec Snapshot() => JsonUtility.FromJson<ServerLaunchSpec>(JsonUtility.ToJson(this));

        internal string ValidateConnection()
        {
            if (!Absolute(projectPath)) return "连接描述的项目路径缺失或不是绝对路径";
            if (httpPort <= 0 || httpPort > 65535 || wsPort <= 0 || wsPort > 65535 || httpPort == wsPort)
                return "连接描述的端口无效";
            return "";
        }

        internal string Validate()
        {
            if (!string.IsNullOrEmpty(distributionExecutablePath) && !Absolute(distributionExecutablePath))
                return "分发入口不是绝对路径";
            if (!Absolute(executablePath) || !Absolute(projectPath) || !Absolute(expectedEntry) ||
                (!string.IsNullOrEmpty(expectedModuleRoot) && !Absolute(expectedModuleRoot)))
                return "启动描述的路径身份缺失或不是绝对路径";
            if (serviceExecutablePaths == null || serviceExecutablePaths.Length == 0 ||
                serviceExecutablePaths.Length > 4 || serviceExecutablePaths.Any(p => !Absolute(p)))
                return "服务可执行文件身份缺失";
            if (httpPort <= 0 || httpPort > 65535 || wsPort <= 0 || wsPort > 65535 || httpPort == wsPort)
                return "启动描述的端口无效";
            if (environmentKeys == null || environmentValues == null || environmentKeys.Length != environmentValues.Length)
                return "启动环境描述不完整";
            return "";
        }

        private static bool Absolute(string path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path);

        internal bool TryGetLogFilePath(out string logPath)
        {
            logPath = null;
            if (!Absolute(projectPath) || string.IsNullOrWhiteSpace(arguments)) return false;
            var options = Regex.Matches(arguments, @"(?:^|\s)--log-file(?=\s|=|$)", RegexOptions.IgnoreCase);
            if (options.Count != 1) return false;
            var match = Regex.Match(arguments,
                "(?:^|\\s)--log-file(?:\\s+|=)(?:\"([^\"]+)\"|([^\"\\s]+))(?=\\s|$)",
                RegexOptions.IgnoreCase);
            if (!match.Success) return false;
            var value = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (!Absolute(value)) return false;
            try
            {
                var root = Path.GetFullPath(projectPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                var candidate = Path.GetFullPath(value);
                var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!candidate.StartsWith(root, comparison)) return false;
                logPath = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal ProcessStartInfo StartInfo()
        {
            var error = Validate();
            if (error.Length != 0) throw new InvalidOperationException(error);
            var info = new ProcessStartInfo
            {
                FileName = executablePath, Arguments = arguments, WorkingDirectory = projectPath,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            for (var i = 0; i < environmentKeys.Length; i++)
                info.EnvironmentVariables[environmentKeys[i]] = environmentValues[i];
            return info;
        }

        /// <summary>唯一运行模式分支；不启动或接管服务进程。</summary>
        internal static ServerLaunchSpec Create(UPilotServerRuntimeMode mode, string python, string entry,
            string exe, string project, string module, int http, int ws, string logLevel,
            string channel, string installSource, long deadlineUtcMs) =>
            Create(mode, python, entry, exe, project, module, http, ws, logLevel, channel, installSource,
                MonotonicProbeBudget.FromUtcDeadline(deadlineUtcMs, mode == UPilotServerRuntimeMode.Python ? int.MaxValue : 5000));

        internal static ServerLaunchSpec Create(UPilotServerRuntimeMode mode, string python, string entry,
            string exe, string project, string module, int http, int ws, string logLevel,
            string channel, string installSource, MonotonicProbeBudget budget,
            Func<string, MonotonicProbeBudget, string> prepareStandalone = null, int? pythonProbeTimeoutMs = null)
        {
            budget.ThrowIfExpired("启动描述准备超过原定期限。");
            var spec = new ServerLaunchSpec
            {
                projectPath = Path.GetFullPath(project), httpPort = http, wsPort = ws,
                expectedModuleRoot = "", environmentKeys = new[] { "UPILOT_BUILD_CHANNEL", "UPILOT_INSTALL_SOURCE" },
                environmentValues = new[] { channel, installSource },
            };
            using var unity = Process.GetCurrentProcess();
            var common = $"--transport http --http-port {http} --port {ws} --project-path \"{spec.projectPath}\" --log-file \"{UPilotOutputPaths.Resolve(UPilotOutputPaths.ServerLog, spec.projectPath)}\" --log-level {logLevel} --unity-pid {unity.Id}";
            if (mode == UPilotServerRuntimeMode.Python)
            {
                if (!Absolute(python) || !File.Exists(python)) throw new FileNotFoundException("Python 解释器不存在", python);
                if (!Absolute(entry) || !File.Exists(entry)) throw new FileNotFoundException("Server 入口不存在", entry);
                spec.expectedEntry = Path.GetFullPath(entry);
                spec.expectedModuleRoot = Path.GetFullPath(module);
                spec.arguments = $"\"{spec.expectedEntry}\" {common}";
                PythonLaunchProbe.Configure(spec, Path.GetFullPath(python), Path.DirectorySeparatorChar == '\\', budget,
                    timeoutMs: pythonProbeTimeoutMs);
            }
            else
            {
                if (!Absolute(exe) || !File.Exists(exe)) throw new FileNotFoundException("独立 Server 文件不存在", exe);
                spec.distributionExecutablePath = Path.GetFullPath(exe);
                spec.executablePath = spec.expectedEntry = prepareStandalone != null
                    ? prepareStandalone(spec.distributionExecutablePath, budget)
                    : UPilotServerBundle.Prepare(spec.distributionExecutablePath, budget);
                spec.serviceExecutablePaths = new[] { spec.executablePath };
                spec.arguments = common;
                spec.environmentValues[1] = "ManagedExe";
            }
            var error = spec.Validate();
            if (error.Length != 0) throw new InvalidOperationException(error);
            budget.ThrowIfExpired("启动描述准备超过原定期限。");
            return spec;
        }

    }

    internal partial struct ServerProcessIdentity
    {
        internal static long ReadCreatedAt(Process process)
        {
#if UNITY_EDITOR_OSX
            return DarwinProcessEvidence.ReadCreatedAt(process.Id);
#else
            return process.StartTime.ToUniversalTime().Ticks;
#endif
        }

        internal static ServerProcessIdentity Read(Process process)
        {
#if UNITY_EDITOR_OSX
            return DarwinProcessEvidence.ReadIdentity(process.Id);
#else
            return new ServerProcessIdentity {
                pid = process.Id, parentPid = UPilotMcpServerManager.ReadParentProcessId(process.Id),
                createdAt = ReadCreatedAt(process),
                executable = process.MainModule.FileName, alive = !process.HasExited,
            };
#endif
        }

        /// <summary>只校验证据；不读取运行模式、配置或自行寻找其他进程。</summary>
        internal static string Verify(ServerLaunchSpec spec, int launchPid, long launchCreatedAt,
            ServerProcessIdentity launch, ServerProcessIdentity service, McpServerStatus status)
        {
            if (spec == null || spec.Validate().Length != 0) return "launch_spec_missing";
            if (!launch.alive || !service.alive) return "process_exited";
            if (launchPid <= 0 || launchCreatedAt <= 0 || launch.pid != launchPid || launch.createdAt != launchCreatedAt)
                return "launcher_identity_changed";
            if (!CodingRiver.UPilot.Lifecycle.LifecycleIdentity.SamePath(launch.executable, spec.executablePath)) return "launcher_executable_mismatch";
            if (service.pid <= 0 || service.createdAt <= 0 ||
                (service.pid == launchPid ? service.createdAt != launchCreatedAt :
                 service.parentPid != launchPid || service.createdAt < launchCreatedAt)) return "service_relationship_mismatch";
            if (!spec.serviceExecutablePaths.Any(p => CodingRiver.UPilot.Lifecycle.LifecycleIdentity.SamePath(p, service.executable)))
                return "service_executable_mismatch";
            if (!UPilotMcpServerManager.IsVerifiedStartupHealth(status) || !status.HttpPortListening || !status.WsPortListening ||
                status.ProcessId != service.pid || status.Identity?.server_pid != service.pid) return "service_ownership_unverified";
            if (!CodingRiver.UPilot.Lifecycle.LifecycleIdentity.SamePath(spec.projectPath, status.IdentityProjectPath) ||
                !CodingRiver.UPilot.Lifecycle.LifecycleIdentity.SamePath(spec.projectPath, status.Identity.configured_project_path)) return "project_identity_mismatch";
            if (!CodingRiver.UPilot.Lifecycle.LifecycleIdentity.SamePath(spec.expectedEntry, status.Identity.server_entry_path)) return "entry_identity_mismatch";
            if (string.IsNullOrEmpty(status.Identity.server_instance_id)) return "server_instance_missing";
            var tokens = Regex.Matches(status.ProcessCommandLine ?? "", "\"([^\"]*)\"|(\\S+)").Cast<Match>()
                .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            if (!tokens.Any(t => Path.IsPathRooted(t) && CodingRiver.UPilot.Lifecycle.LifecycleIdentity.SamePath(t, spec.expectedEntry))) return "entry_command_line_mismatch";
            if (!MatchesCommandLine(spec, status.ProcessCommandLine))
                return "command_line_identity_mismatch";
            return "";
        }

        internal static bool MatchesCommandLine(ServerLaunchSpec spec, string command)
        {
            if (spec == null || !spec.TryGetLogFilePath(out var expectedLogPath) || string.IsNullOrWhiteSpace(command)) return false;
            string Argument(string name)
            {
                var matches = Regex.Matches(command, "(?:^|\\s)" + Regex.Escape(name) + "(?:\\s+|=)(?:\"([^\"]+)\"|(\\S+))");
                if (matches.Count != 1) return "";
                return matches[0].Groups[1].Success ? matches[0].Groups[1].Value : matches[0].Groups[2].Value;
            }
            var log = Argument("--log-file");
            return Argument("--http-port") == spec.httpPort.ToString() && Argument("--port") == spec.wsPort.ToString() &&
                Path.IsPathRooted(log) && CodingRiver.UPilot.Lifecycle.LifecycleIdentity.SamePath(log, expectedLogPath);
        }

        internal static string VerifyUnchanged(ServerProcessIdentity launch, ServerProcessIdentity launchAfter,
            ServerProcessIdentity service, ServerProcessIdentity serviceAfter) =>
            !launchAfter.alive || !serviceAfter.alive ? "process_exited" :
            launch.pid != launchAfter.pid || launch.createdAt != launchAfter.createdAt ||
            service.pid != serviceAfter.pid || service.createdAt != serviceAfter.createdAt ||
            service.parentPid != serviceAfter.parentPid ||
            !CodingRiver.UPilot.Lifecycle.LifecycleIdentity.SamePath(launch.executable, launchAfter.executable) ||
            !CodingRiver.UPilot.Lifecycle.LifecycleIdentity.SamePath(service.executable, serviceAfter.executable)
                ? "process_identity_changed_during_probe" : "";
    }

    /// <summary>只跨同一 Editor 的 Domain Reload 保存进程观察；不恢复任务或重放启动。</summary>
    [Serializable]
    internal sealed class ServerLaunchState
    {
        public ServerLaunchSpec spec;
        public int launcherPid, servicePid;
        public long launcherCreatedAt, serviceCreatedAt, deadlineUtcMs;
        public bool verified, terminal;
        public bool readyVerified; // 身份确认与完整只读就绪分开保存，Reload 不延长未完成的启动。
        public string instanceId = "", error = "";
        public string controlKey, serverLifecycleId, controlProjectPath;

        internal ServerLaunchState Snapshot()
        {
            return JsonUtility.FromJson<ServerLaunchState>(JsonUtility.ToJson(this));
        }
    }
}
