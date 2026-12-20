// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    internal sealed class PythonLaunchIdentity
    {
        public string implementation, executable, baseExecutable, prefix, basePrefix;
        public int major, minor, micro, processId;
        public string[] moduleSearchPaths, dependencyOrigins;
    }

    /// <summary>Read-only, worker-thread preparation. Only the Manager dispatches the service.</summary>
    internal static class PythonLaunchProbe
    {
        internal const string LauncherEnvironment = "__PYVENV_LAUNCHER__";
        private const int OutputLimit = 16384;
        private static readonly string[] Dependencies = { "mcp", "websockets", "yaml", "PIL", "uvicorn" };
        private const string IdentityScript = @"import sys,os,json,platform,importlib.util
names=('mcp','websockets','yaml','PIL','uvicorn')
origins=[]
for name in names:
    spec=importlib.util.find_spec(name)
    origins.append((spec.origin or '') if spec is not None else '')
print(json.dumps(dict(implementation=platform.python_implementation(),major=sys.version_info.major,minor=sys.version_info.minor,micro=sys.version_info.micro,processId=os.getpid(),executable=sys.executable,baseExecutable=getattr(sys,'_base_executable',sys.executable),prefix=sys.prefix,basePrefix=sys.base_prefix,moduleSearchPaths=sys.path,dependencyOrigins=origins)),flush=True)
";
        private const string Script = "import mcp,yaml,PIL,uvicorn\nfrom mcp.server.fastmcp import FastMCP\nfrom websockets.exceptions import ConnectionClosed\nfrom websockets.server import WebSocketServerProtocol\n" + IdentityScript;

        internal static void Configure(ServerLaunchSpec spec, string python, bool windows,
            MonotonicProbeBudget budget,
            Func<ProcessStartInfo, MonotonicProbeBudget, PythonLaunchIdentity> probe = null,
            bool checkDependencies = true, int? timeoutMs = null)
        {
            if (spec == null) throw new ArgumentNullException(nameof(spec));
            // Both processes observe one deadline, also bounded by the original operation.
            var limitMs = timeoutMs ?? UPilotTimingSettings.PythonLaunchProbeTimeoutSeconds * 1000;
            try { ConfigureCore(spec, python, windows, budget.Cap(limitMs), probe, checkDependencies); }
            catch (TimeoutException error)
            {
                throw new TimeoutException($"Python 启动准备失败 stage=prepare environmentExecutable={python} project={spec.projectPath}；原期限已到。", error);
            }
            catch (Exception error)
            {
                throw new InvalidOperationException($"Python 启动准备失败 stage=prepare environmentExecutable={python} project={spec.projectPath}。", error);
            }
        }

        private static void ConfigureCore(ServerLaunchSpec spec, string python, bool windows,
            MonotonicProbeBudget budget,
            Func<ProcessStartInfo, MonotonicProbeBudget, PythonLaunchIdentity> probe, bool checkDependencies)
        {
            budget.ThrowIfExpired("Python 启动准备前原期限已到。");
            probe ??= Run;
            var original = Probe(python, spec.projectPath, null, budget, probe, "environment", checkDependencies);
            ValidateIdentity(original, "environment");
            Require(original.major > 3 || original.major == 3 && original.minor >= 11,
                "environment", "要求 Python 3.11+");
            if (checkDependencies) ValidateEnvironment(original, "environment");
            Require(SamePath(original.executable, python), "environment", "配置解释器与逻辑解释器不一致");
            var isVenv = !SamePath(original.prefix, original.basePrefix);
            if (!windows || !isVenv)
            {
                spec.executablePath = python;
                spec.serviceExecutablePaths = new[] { original.executable, original.baseExecutable }
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return;
            }

            Require(string.Equals(original.implementation, "CPython", StringComparison.OrdinalIgnoreCase) &&
                (original.major > 3 || original.major == 3 && original.minor >= 11),
                "environment", "Windows venv 单进程启动要求 CPython >= 3.11");
            var direct = Probe(original.baseExecutable, spec.projectPath, original.executable, budget, probe, "direct", checkDependencies);
            ValidateIdentity(direct, "direct");
            if (checkDependencies) ValidateEnvironment(direct, "direct");
            Require(direct.processId > 0, "direct", "缺少执行进程身份");
            Require(string.Equals(original.implementation, direct.implementation, StringComparison.OrdinalIgnoreCase) &&
                original.major == direct.major && original.minor == direct.minor && original.micro == direct.micro,
                "direct", "Python 实现或版本与原环境不一致");
            Require(SamePath(original.executable, direct.executable) &&
                SamePath(original.baseExecutable, direct.baseExecutable) &&
                SamePath(original.prefix, direct.prefix) && SamePath(original.basePrefix, direct.basePrefix),
                "direct", "venv 身份与原环境不一致");
            Require(SamePaths(original.moduleSearchPaths, direct.moduleSearchPaths), "direct", "模块搜索路径与原环境不一致");
            if (checkDependencies) Require(SamePaths(original.dependencyOrigins, direct.dependencyOrigins), "direct", "依赖来源与原环境不一致");
            budget.ThrowIfExpired("Python 单进程验证超过原准备期限。");

            // Commit only after both read-only probes have succeeded. Runtime config retains the venv path.
            var keys = (spec.environmentKeys ?? Array.Empty<string>()).ToList();
            var values = (spec.environmentValues ?? Array.Empty<string>()).ToList();
            Require(keys.Count == values.Count, "freeze", "启动环境描述不完整");
            for (var i = keys.Count - 1; i >= 0; --i)
                if (string.Equals(keys[i], LauncherEnvironment, StringComparison.OrdinalIgnoreCase))
                { keys.RemoveAt(i); values.RemoveAt(i); }
            keys.Add(LauncherEnvironment);
            values.Add(original.executable);
            spec.executablePath = original.baseExecutable;
            spec.serviceExecutablePaths = new[] { original.baseExecutable };
            spec.environmentKeys = keys.ToArray();
            spec.environmentValues = values.ToArray();
        }

        private static PythonLaunchIdentity Probe(string executable, string project, string venv,
            MonotonicProbeBudget budget,
            Func<ProcessStartInfo, MonotonicProbeBudget, PythonLaunchIdentity> probe, string stage, bool checkDependencies)
        {
            budget.ThrowIfExpired($"Python 启动探测 stage={stage} 前原期限已到。");
            var info = new ProcessStartInfo
            {
                FileName = executable, Arguments = "-I -B -c \"" + (checkDependencies ? Script : IdentityScript) + "\"", WorkingDirectory = project,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            };
            // Never mutate the Editor/process environment, or accidentally inherit a different venv identity.
            info.EnvironmentVariables.Remove(LauncherEnvironment);
            if (venv != null) info.EnvironmentVariables[LauncherEnvironment] = venv;
            try
            {
                var identity = probe(info, budget);
                budget.ThrowIfExpired($"Python 启动探测 stage={stage} 超过原期限。");
                return identity;
            }
            catch (TimeoutException error)
            {
                throw new TimeoutException($"Python 启动探测失败 stage={stage} executable={executable}；原准备期限已到。", error);
            }
            catch (Exception error)
            {
                throw new InvalidOperationException($"Python 启动探测失败 stage={stage} executable={executable}。", error);
            }
        }

        // Called only from the preparation worker. Bounded waits have no Unity/main-thread continuation.
        internal static PythonLaunchIdentity Run(ProcessStartInfo info, MonotonicProbeBudget budget)
        {
            budget.ThrowIfExpired("Python 探针派发前原期限已到。");
            using var process = Process.Start(info);
            if (process == null) throw new InvalidOperationException("Python 探针未返回进程句柄。");
            var output = ReadBoundedAsync(process.StandardOutput, OutputLimit);
            var error = ReadBoundedAsync(process.StandardError, OutputLimit);
            try
            {
                if (!process.WaitForExit(budget.RemainingMilliseconds()) ||
                    !Task.WaitAll(new Task[] { output, error }, budget.RemainingMilliseconds()))
                    throw new TimeoutException("Python 探针进程或输出未在原期限内结束。");
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"Python 探针退出码={process.ExitCode}；stderrLength={error.Result.Length}。");
                if (output.Result.Length > OutputLimit || error.Result.Length > OutputLimit)
                    throw new InvalidOperationException("Python 探针输出超过有界限制。");
                PythonLaunchIdentity identity;
                try { identity = JsonUtility.FromJson<PythonLaunchIdentity>(output.Result.Trim()); }
                catch (Exception parseError) { throw new InvalidOperationException("Python 探针未返回有效身份 JSON。", parseError); }
                if (info.EnvironmentVariables.ContainsKey(LauncherEnvironment))
                {
                    Require(identity != null && identity.processId == process.Id, "direct", "探针执行 PID 与启动 PID 不一致");
                }
                return identity;
            }
            catch (Exception failure)
            {
                // Only this newly created probe is owned here. No service process is started or stopped.
                var interrupted = false;
                try
                {
                    if (!process.HasExited)
                    {
                        interrupted = true;
                        process.Kill();
                        if (!process.WaitForExit(budget.RemainingMilliseconds()))
                            throw new InvalidOperationException("探针结束请求已派发，进程退出尚未确认。");
                    }
                }
                catch (Exception cleanupError)
                {
                    throw new AggregateException($"Python 探针清理未确认 pid={process.Id}；保留原失败。", failure, cleanupError);
                }
                if (interrupted && !info.EnvironmentVariables.ContainsKey(LauncherEnvironment))
                {
                    var detail = $"Python 环境探针失败 pid={process.Id}；根进程退出已观察，派生进程退出未单独核验。";
                    if (failure is TimeoutException) throw new TimeoutException(detail, failure);
                    throw new InvalidOperationException(detail, failure);
                }
                throw;
            }
            finally
            {
                ObserveFault(output);
                ObserveFault(error);
            }
        }

        private static void ValidateIdentity(PythonLaunchIdentity identity, string stage)
        {
            Require(identity != null, stage, "缺少解释器身份");
            Require(identity.processId > 0, stage, "缺少执行进程身份");
            Require(FullyQualified(identity.executable) && File.Exists(identity.executable) &&
                FullyQualified(identity.baseExecutable) && File.Exists(identity.baseExecutable), stage, "缺少可核实的解释器文件路径");
            Require(FullyQualified(identity.prefix) && Directory.Exists(identity.prefix) &&
                FullyQualified(identity.basePrefix) && Directory.Exists(identity.basePrefix), stage, "缺少可核实的 Python 环境目录");
        }

        private static void ValidateEnvironment(PythonLaunchIdentity identity, string stage)
        {
            Require(identity.moduleSearchPaths != null && identity.moduleSearchPaths.Length > 0 &&
                identity.moduleSearchPaths.All(FullyQualified), stage, "模块搜索路径缺失或不是完全限定路径");
            Require(identity.dependencyOrigins != null && identity.dependencyOrigins.Length == Dependencies.Length,
                stage, "关键依赖来源不完整");
            for (var i = 0; i < Dependencies.Length; ++i)
                Require(FullyQualified(identity.dependencyOrigins[i]) && File.Exists(identity.dependencyOrigins[i]),
                    stage, "关键依赖缺失：" + Dependencies[i]);
        }

        private static bool FullyQualified(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return false;
            if (Path.DirectorySeparatorChar != '\\') return true;
            return path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/') ||
                path.StartsWith(@"\\", StringComparison.Ordinal) && path.Trim('\\').Contains("\\");
        }

        private static bool SamePath(string left, string right) => LifecycleIdentity.SamePath(left, right);
        private static bool SamePaths(string[] left, string[] right) => left.Length == right.Length &&
            left.Zip(right, SamePath).All(equal => equal);
        private static void Require(bool condition, string stage, string message)
        {
            if (!condition) throw new InvalidOperationException($"Python 单进程准备失败 stage={stage}：{message}。");
        }

        private static void ObserveFault(Task task) =>
            _ = task.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);

        private static async Task<string> ReadBoundedAsync(StreamReader reader, int limit)
        {
            var text = new StringBuilder();
            var buffer = new char[512];
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                var keep = Math.Min(count, Math.Max(0, limit + 1 - text.Length));
                if (keep > 0) text.Append(buffer, 0, keep);
            }
            return text.ToString();
        }
    }
}
