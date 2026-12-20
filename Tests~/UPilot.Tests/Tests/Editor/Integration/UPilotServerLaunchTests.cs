// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotServerLaunchTests
    {
        // 同一场景矩阵适用于两个描述以及两种真实进程结构；不启动/杀死服务。
        private static readonly string[] Rejections = { "valid", "wrong_parent", "reused_launcher",
            "missing_launcher_time", "older_service", "wrong_launcher_exe", "wrong_service_exe",
            "foreign_port", "unknown_port", "health_only", "wrong_health_pid", "wrong_os_pid",
            "missing_http", "missing_ws", "missing_health", "wrong_project", "wrong_configured_project",
            "wrong_entry", "wrong_module", "missing_instance", "missing_command", "wrong_command_port",
            "wrong_command_project", "wrong_command_entry", "launcher_exited", "service_exited", "missing_spec" };

        private static IEnumerable<TestCaseData> IdentityCases()
        {
            foreach (var mode in new[] { "python", "exe" })
                foreach (var child in new[] { false, true })
                    foreach (var scenario in Rejections)
                        yield return new TestCaseData(mode, child, scenario)
                            .SetName($"UnifiedIdentity_{mode}_{(child ? "child" : "single")}_{scenario}");
        }

        private static ServerLaunchSpec Spec(string mode)
        {
            var root = Path.Combine(Path.GetTempPath(), "upilot-launch-tests");
            var executable = Path.Combine(root, mode == "python" ? "venv/python.exe" : "upilot-mcp-server.exe");
            var spec = new ServerLaunchSpec
            {
                executablePath = executable, projectPath = Path.Combine(root, "project"),
                expectedEntry = mode == "python" ? Path.Combine(root, "run_upilot_mcp.py") : executable,
                expectedModuleRoot = mode == "python" ? Path.Combine(root, "src/upilot_mcp") : "",
                serviceExecutablePaths = mode == "python" ? new[] { executable, Path.Combine(root, "base/python.exe") } : new[] { executable },
                httpPort = 18011, wsPort = 18765,
                environmentKeys = new[] { "UPILOT_INSTALL_SOURCE" }, environmentValues = new[] { "Local" },
            };
            spec.arguments = $"--http-port {spec.httpPort} --port {spec.wsPort} --log-file \"{UPilotOutputPaths.Resolve(UPilotOutputPaths.ServerLog, spec.projectPath)}\"";
            return spec;
        }

        private static void Evidence(ServerLaunchSpec spec, bool child, out ServerProcessIdentity launch,
            out ServerProcessIdentity service, out McpServerStatus status)
        {
            launch = new ServerProcessIdentity { pid = 42, parentPid = 10, createdAt = 100,
                alive = true, executable = spec.executablePath };
            service = child ? new ServerProcessIdentity { pid = 43, parentPid = 42, createdAt = 102,
                alive = true, executable = spec.serviceExecutablePaths[spec.serviceExecutablePaths.Length - 1] } : launch;
            Assert.That(spec.TryGetLogFilePath(out var logPath), Is.True);
            status = new McpServerStatus
            {
                ProcessId = service.pid, ProcessOwnership = McpProcessOwnership.CurrentUPilot,
                ProcessOwnershipEvidence = "监听端口与启动参数匹配", HttpPortListening = true, WsPortListening = true,
                IdentityAvailable = true, IdentityIdentifiesUPilot = true, IdentityServerProcessId = service.pid,
                IdentityProjectPath = spec.projectPath,
                ProcessCommandLine = $"\"{service.executable}\" \"{spec.expectedEntry}\" --http-port {spec.httpPort} --port {spec.wsPort} --log-file \"{logPath}\"",
                Identity = new UPilotServerIdentity { server_pid = service.pid, server_instance_id = "instance",
                    configured_project_path = spec.projectPath, server_entry_path = spec.expectedEntry,
                    server_module_root = spec.expectedModuleRoot }
            };
        }

        [Test]
        public void FrozenLogIdentityKeepsOneExactPathWhenOutputDefaultsChange()
        {
            var spec = Spec("python");
            var currentPath = UPilotOutputPaths.Resolve(UPilotOutputPaths.ServerLog, spec.projectPath);
            var frozenPath = Path.Combine(spec.projectPath, "log", "mcp-server.log");
            spec.arguments = spec.arguments.Replace(currentPath, frozenPath);
            var snapshot = spec.Snapshot();
            spec.arguments = spec.arguments.Replace(frozenPath, currentPath);

            Assert.That(snapshot.TryGetLogFilePath(out var observed), Is.True);
            Assert.That(observed, Is.EqualTo(frozenPath));
            Evidence(snapshot, false, out var launch, out var service, out var status);
            Assert.That(ServerProcessIdentity.Verify(snapshot, launch.pid, launch.createdAt, launch, service, status), Is.Empty);
            Assert.That(ServerProcessIdentity.MatchesCommandLine(snapshot, status.ProcessCommandLine.Replace(frozenPath, currentPath)), Is.False);
            Assert.That(ServerProcessIdentity.MatchesCommandLine(spec, status.ProcessCommandLine), Is.False);

            var actualLegacyPath = Path.Combine(UPilotProjectConfig.ProjectRoot, "log", "mcp-server.log");
            var oldCommand = $"run_upilot_mcp.py --http-port 18011 --port 18765 --log-file \"{actualLegacyPath}\"";
            Assert.That(UPilotMcpServerManager.IsCurrentProjectMcpCommandLine(oldCommand, 18011, 18765), Is.False);
        }






























        private static UPilotMcpServerManager RestartReceiptManager(ServerLaunchState state, System.Diagnostics.Process editor)
        {
            var manager = (UPilotMcpServerManager)FormatterServices.GetUninitializedObject(typeof(UPilotMcpServerManager));
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(UPilotMcpServerManager).GetField("_launchState", flags).SetValue(manager, state);
            typeof(UPilotMcpServerManager).GetField("_launcherProcess", flags).SetValue(manager, editor);
            typeof(UPilotMcpServerManager).GetField("_trackedProcess", flags).SetValue(manager, editor);
            return manager;
        }





    }
}
