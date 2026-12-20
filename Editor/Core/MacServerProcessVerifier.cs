// SPDX-License-Identifier: MIT
using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace CodingRiver.UPilot
{
    internal sealed class MacServerIdentityMismatchException : InvalidOperationException
    {
        internal MacServerIdentityMismatchException(string message) : base(message) { }
    }

    internal static class MacServerProcessVerifier
    {
        // Worker-only: use the kernel's argv boundaries. JSON, shell quoting and process
        // display names are never used to reconstruct the script or its arguments.
        internal static void Verify(ServerProcessIdentity identity, string[] executablePaths, string entry, bool isPython,
            string projectPath, string expectedLogPath, int httpPort, int wsPort, MonotonicProbeBudget budget)
        {
            budget.ThrowIfExpired("macOS Server 进程核验超过原期限。");
            if (!identity.alive || identity.createdAt <= 0 || executablePaths == null || executablePaths.Length == 0)
                throw new InvalidOperationException("macOS Server 缺少可核实的进程身份或预期程序。");
            var argv = DarwinProcessEvidence.ReadArguments(identity.pid);
            var listening = DarwinProcessEvidence.ReadListeningPorts(identity.pid, budget);
            var after = DarwinProcessEvidence.ReadIdentity(identity.pid);
            if (!after.alive || after.createdAt != identity.createdAt || after.parentPid != identity.parentPid ||
                !string.Equals(after.executable, identity.executable, StringComparison.Ordinal))
                throw new InvalidOperationException("macOS Server 进程身份在核验期间变化。");
            budget.ThrowIfExpired("macOS Server 进程核验超过原期限。");
            if (!executablePaths.Any(path => SameMacFile(path, identity.executable)))
                throw new MacServerIdentityMismatchException("macOS Server 可执行文件与冻结身份不一致。");

            var firstOption = isPython ? 2 : 1;
            if (argv.Length < firstOption) throw new InvalidDataException("macOS Server 缺少启动入口参数。");
            if (!SameMacFile(argv[0], identity.executable) ||
                !SameMacFile(isPython ? argv[1] : identity.executable, entry))
                throw new MacServerIdentityMismatchException("macOS Server 启动入口与冻结参数不一致。");

            var project = MacOption(argv, firstOption, "--project-path");
            var log = MacOption(argv, firstOption, "--log-file");
            // --log-file denotes the logical log, while its writer creates a dated file.
            if (!SameMacFile(project, projectPath))
                throw new MacServerIdentityMismatchException($"macOS Server 工程不一致：expected={projectPath} actual={project}");
            if (!Path.IsPathRooted(log) || !Path.IsPathRooted(expectedLogPath))
                throw new InvalidDataException("macOS Server 缺少有效的日志绝对路径。");
            if (!string.Equals(Path.GetFullPath(log), expectedLogPath, StringComparison.Ordinal))
                throw new MacServerIdentityMismatchException("macOS Server 日志路径与冻结参数不一致。");
            VerifyPort(argv, firstOption, "--http-port", httpPort);
            VerifyPort(argv, firstOption, "--port", wsPort);
            if (!listening.Contains(httpPort) || !listening.Contains(wsPort))
                throw new InvalidOperationException("macOS Server 双端口归属未核实。");
            budget.ThrowIfExpired("macOS Server 进程核验超过原期限。");
        }

        internal static bool SameMacFile(string left, string right)
        {
            if (!Path.IsPathRooted(left) || !Path.IsPathRooted(right))
                throw new InvalidDataException("macOS Server 缺少可核实的绝对路径。");
            return string.Equals(DarwinProcessEvidence.RealPath(left), DarwinProcessEvidence.RealPath(right), StringComparison.Ordinal);
        }

        private static void VerifyPort(string[] arguments, int start, string name, int expected)
        {
            var raw = MacOption(arguments, start, name);
            if (expected < 1 || expected > 65535 || !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
                port < 1 || port > 65535 || raw != port.ToString(CultureInfo.InvariantCulture))
                throw new InvalidDataException("macOS Server 缺少有效的监听端口参数：" + name);
            if (port != expected)
                throw new MacServerIdentityMismatchException($"macOS Server 监听参数 {name} 不一致：expected={expected} actual={port}");
        }

        private static string MacOption(string[] arguments, int start, string name)
        {
            string value = null;
            for (var i = start; i < arguments.Length; i++)
            {
                var argument = arguments[i];
                if (argument == name || argument.StartsWith(name + "=", StringComparison.Ordinal))
                {
                    if (value != null) return "";
                    value = argument == name ? (i + 1 < arguments.Length ? arguments[i + 1] : "") :
                        argument.Substring(name.Length + 1);
                }
            }
            return value ?? "";
        }
    }
}
