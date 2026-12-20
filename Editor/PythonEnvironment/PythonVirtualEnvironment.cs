// SPDX-License-Identifier: MIT
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace CodingRiver.UPilot
{
    public static class PythonVirtualEnvironment
    {
        public const string LockedRequirementsFile = "deploy/requirements-runtime.lock";

        public static string InterpreterPath(string venvPath) => Path.DirectorySeparatorChar == '\\'
            ? Path.Combine(venvPath, "Scripts", "python.exe") : Path.Combine(venvPath, "bin", "python");

        // Unity Mono only enforces FileShare.None within one process on macOS.
        // flock is released by closing the stream, including when the Editor exits.
        public static bool TryLockForPythonInstall(FileStream stream)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return true;
            if (Flock(stream.SafeFileHandle, 2 | 4) == 0) return true; // LOCK_EX | LOCK_NB
            var error = Marshal.GetLastWin32Error();
            if (error == 35) return false; // EWOULDBLOCK on Darwin
            throw new Win32Exception(error, "无法锁定 Python 安装目录：" + stream.Name);
        }

        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "flock", SetLastError = true)]
        private static extern int Flock(SafeFileHandle fd, int operation);

        public static async Task<string> PrepareAsync(string venvPath, Func<string, Task> install,
            Action<string> validate, Func<string, CancellationToken, Task<IDisposable>> acquireLock,
            bool repairExisting, Action<Exception> reportRepair, CancellationToken token, bool publishAfterValidation = false)
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(venvPath));
            using var installLock = await acquireLock(venvPath + ".install.lock.tmp", token);
            // Recheck under the shared lock: another project may have completed installation.
            var exists = Directory.Exists(venvPath) || File.Exists(venvPath);
            var interpreter = InterpreterPath(venvPath);
            if (!exists && publishAfterValidation)
            {
                // venv scripts contain absolute paths. Keep the successful physical directory
                // in place and atomically publish its stable name only after all checks pass.
                var candidate = Path.Combine(Path.GetDirectoryName(venvPath), ".upilot-venv-" + Guid.NewGuid().ToString("N"));
                ManagedPythonBootstrap.CreatePrivateDirectory(candidate);
                try
                {
                    var prepared = InterpreterPath(candidate);
                    await install(prepared);
                    token.ThrowIfCancellationRequested();
                    await Task.Run(() => validate(prepared), token);
                    token.ThrowIfCancellationRequested();
                    ManagedPythonBootstrap.PublishDirectory(candidate, venvPath);
                    return interpreter;
                }
                catch (Exception error) when (!(error is PythonPreparationUnconfirmedException) &&
                                              !(error is ThreadAbortException))
                {
                    try { Directory.Delete(candidate, true); }
                    catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                    throw;
                }
            }
            if (!exists && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Build at the final path: Windows venv launchers embed absolute paths.
                // The installation lock excludes other UPilot writers until validation completes.
                try
                {
                    await install(interpreter);
                    token.ThrowIfCancellationRequested();
                    if (!File.Exists(interpreter)) throw new FileNotFoundException("Python 环境解释器不存在。", interpreter);
                    await Task.Run(() => validate(interpreter), token);
                    return interpreter;
                }
                catch (Exception error) when (!(error is PythonPreparationUnconfirmedException) &&
                                              !(error is ThreadAbortException))
                {
                    try { if (Directory.Exists(venvPath)) Directory.Delete(venvPath, true); }
                    catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                    throw;
                }
            }
            if (!exists)
                await install(interpreter);
            token.ThrowIfCancellationRequested();
            try
            {
                if (!File.Exists(interpreter))
                    throw new FileNotFoundException("Python 环境解释器不存在。", interpreter);
                await Task.Run(() => validate(interpreter), token);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) &&
                !(ex is PythonPreparationUnconfirmedException) && exists)
            {
                if (!repairExisting)
                    throw new InvalidOperationException("已有 Python 环境验证失败，请人工修复后重试；未修改该环境。\n" + ex.Message, ex);
                if (!File.Exists(Path.Combine(venvPath, "pyvenv.cfg")))
                    throw new InvalidOperationException("已有目录缺少 pyvenv.cfg，无法确认虚拟环境；未覆盖该目录。", ex);
                reportRepair(ex);
                token.ThrowIfCancellationRequested();
                await install(interpreter);
                token.ThrowIfCancellationRequested();
                await Task.Run(() => validate(interpreter), token);
            }
            token.ThrowIfCancellationRequested();
            return interpreter;
        }

        // Called on a worker, inside the caller's shared installation lock.
        public static async Task InstallAsync(string venvPath, string requirements, bool locked,
            Func<string> findBasePython, Func<CancellationToken, Task<string>> installBasePython,
            Func<string, CancellationToken, bool> hasPip, Action<string, string, int, CancellationToken> run,
            Action<string> report, CancellationToken token, int dependencyTimeoutMs = 300000)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(requirements))
                throw new FileNotFoundException("缺少 MCP Server 依赖清单。", requirements);
            var interpreter = InterpreterPath(venvPath);
            if (!File.Exists(interpreter))
            {
                string python = findBasePython();
                if (string.IsNullOrEmpty(python) && installBasePython != null)
                    python = await installBasePython(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(python) || !Path.IsPathRooted(python) || !File.Exists(python))
                    throw new FileNotFoundException("未找到可用的 Python 3.11+ 解释器。", python);
                report("创建 Python 虚拟环境");
                run(python, (locked ? "-I " : "") + "-B -m venv " + QuotePath(venvPath), 120000, token);
            }

            if (locked)
                run(interpreter, "-I -B -c \"import os,sys; assert sys.prefix != sys.base_prefix and " +
                    "os.path.samefile(sys.prefix,sys.argv[1]), 'unexpected venv prefix'\" " +
                    QuotePath(venvPath), 30000, token);
            report("检查 Python 安装工具");
            if (!hasPip(interpreter, token))
            {
                report("准备 Python 安装工具");
                run(interpreter, "-B -m ensurepip --upgrade", 120000, token);
            }
            report("安装 MCP Server 依赖");
            var install = locked
                ? "-I -m pip --isolated --disable-pip-version-check install --require-hashes --only-binary=:all: -r "
                : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "-m pip install --prefer-binary -r " : "-m pip install -r ";
            run(interpreter, install + QuotePath(requirements), dependencyTimeoutMs, token);
            if (locked)
            {
                report("检查已安装的依赖");
                run(interpreter, "-I -m pip --isolated check", 30000, token);
            }
            report("验证 Python 环境");
        }

        private static string QuotePath(string path)
        {
            if (Path.DirectorySeparatorChar == '/') path = path.Replace("\\", "\\\\");
            return "\"" + path.Replace("\"", "\\\"") + "\"";
        }
    }
}
