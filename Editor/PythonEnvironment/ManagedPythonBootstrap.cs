// SPDX-License-Identifier: MIT
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    /// <summary>Prepares a private base interpreter for an explicitly requested Windows or macOS setup.</summary>
    public static class ManagedPythonBootstrap
    {
        public const string UvVersion = "0.13.12";
        public const string PythonVersion = "3.11.18";
        // Both Darwin entries in uv's compiled 0.13.12 catalog point at this PBS
        // release and include the archive SHA-256 checked by uv before publication.
        public const string PythonBuild = "20261201";

        private sealed class Wheel
        {
            internal readonly string Architecture, Url, Sha256, ExecutableSha256;
            internal readonly long Bytes;

            internal Wheel(string arch, string url, long bytes, string sha256, string executableSha256)
            {
                Architecture = arch;
                Url = "https://files.pythonhosted.org/packages/" + url;
                Bytes = bytes;
                Sha256 = sha256;
                ExecutableSha256 = executableSha256;
            }
        }

        // PyPI's uv/0.13.12 release wheel digests and their scripts/uv RECORD hashes.
        private static readonly Wheel Intel = new Wheel("x86_64",
            "cf/2d/40df0dc394a2dfaf237d610c2f5bdfe9911e257c5a62fe31c76ab216e80a/uv-0.13.12-py3-none-macosx_10_12_x86_64.whl",
            17841624, "eb96dacbdf28bb9850da383be8407c7444bd83775941885fd6f5477565c687bf",
            "bba1831de4be067c5ff526e2273f1a754f789960291759d081eddd215e5a0e73");
        private static readonly Wheel Arm = new Wheel("aarch64",
            "c0/29/4d6699043af2d70363294ff78f613a870a5926f40bc266581631109a1c5d/uv-0.13.12-py3-none-macosx_11_0_arm64.whl",
            14754527, "b936899bf70be332514f79d405d9c5ffaf9b3a76b9a300b6d377e3b5bc6ecb83",
            "fb57fbc82951dbe55d3d2733ec4632fc3ce7988a546cc82b998841d56fb6c2ce");

        private static readonly Wheel Windows = new Wheel("x86_64",
            "d0/f8/2782c12c27d15b14952c2a203d08b2bb82d95b61ff59b7a3d24f1735afd5/uv-0.13.12-py3-none-win_amd64.whl",
            15818190, "6122dd1196dc2fcd236c4d13a327eeae995ec62bf3b85428c8aef7c72ccf0808",
            "e7dda63e9ff3a853ccc9fab500cd76ee5d1d9b33565ffc51f0d29561c23e3be3");

        private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        public static bool IsSupported => (IsWindows && RuntimeInformation.ProcessArchitecture == Architecture.X64) || IsMacSupported;
        internal static bool IsMacSupported => RuntimeInformation.IsOSPlatform(OSPlatform.OSX) &&
            (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ||
             RuntimeInformation.ProcessArchitecture == Architecture.X64);

        /// <remarks>Callbacks run on worker threads. The downloader uses the supplied size and digest.
        /// The process callback returns output and throws on failure, timeout or unconfirmed termination.</remarks>
        public static Task<string> EnsureInterpreterAsync(string managedRoot,
            Func<string, string, long, string, CancellationToken, Task> download,
            Func<string, CancellationToken, Task<IDisposable>> acquireLock,
            Func<ProcessStartInfo, int, CancellationToken, string> runChecked, Action<string> progress,
            CancellationToken token) =>
            EnsureInterpreterAsync(managedRoot, download, acquireLock, runChecked, runChecked, progress, token);

        internal static Task<string> EnsureInterpreterAsync(string managedRoot,
            Func<string, string, long, string, CancellationToken, Task> download,
            Func<string, CancellationToken, Task<IDisposable>> acquireLock,
            Func<ProcessStartInfo, int, CancellationToken, string> runChecked,
            Func<ProcessStartInfo, int, CancellationToken, string> runUv,
            Action<string> progress, CancellationToken token)
        {
            if (!IsSupported) throw new PlatformNotSupportedException("当前 Editor 平台不支持自动下载 Python。");
            if (string.IsNullOrWhiteSpace(managedRoot) || !Path.IsPathRooted(managedRoot))
                throw new ArgumentException("需要 UPilot 管理目录的绝对路径。", nameof(managedRoot));
            if (download == null) throw new ArgumentNullException(nameof(download));
            if (acquireLock == null) throw new ArgumentNullException(nameof(acquireLock));
            if (runChecked == null) throw new ArgumentNullException(nameof(runChecked));
            return Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                var wheel = IsWindows ? Windows : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? Arm : Intel;
                var root = Path.GetFullPath(managedRoot);
                Directory.CreateDirectory(Path.GetDirectoryName(root));
                CreatePrivateDirectory(root, allowExisting: true);
                var key = "cpython-" + PythonVersion + (IsWindows ? "-windows-" : "-macos-") + wheel.Architecture + "-none";
                var published = Path.Combine(root, key + "-" + PythonBuild + ".current");
                using var installLock = await acquireLock(published + ".lock", token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var existing = ReadPythonInstallation(published);
                if (existing != null)
                    return VerifyInterpreter(root, Path.Combine(existing, key), wheel, runChecked, progress, token);
                var uv = await EnsureUvAsync(root, download, acquireLock, progress, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                // Use a fresh permanent location. Another attempt's unfinished files and
                // children are never adopted, modified or used to determine progress.
                var candidate = Path.Combine(root, ".python-" + Guid.NewGuid().ToString("N"));
                CreatePrivateDirectory(candidate);
                try
                {
                    progress?.Invoke("安装受管 CPython " + PythonVersion);
                    // uv verifies the embedded catalog's archive digest. Keep its final paths stable
                    // because Python/extension configuration can contain absolute installation paths.
                    var installArgs = new System.Collections.Generic.List<string> {
                        "--no-config", "--no-progress", "--no-cache", "python", "install", "--no-bin" };
                    if (IsWindows) installArgs.Add("--no-registry");
                    installArgs.AddRange(new[] { "--install-dir", candidate, key });
                    runUv(Command(root, uv, installArgs.ToArray()), 30 * 60 * 1000, token);
                    RemoveWindowsMinorAlias(candidate);
                    var python = VerifyInterpreter(root, Path.Combine(candidate, key), wheel, runChecked, progress, token);
                    token.ThrowIfCancellationRequested();
                    PublishDirectory(candidate, published);
                    return python;
                }
                catch (Exception failure) when (!(failure is PythonPreparationUnconfirmedException) &&
                                                !(failure is ThreadAbortException))
                {
                    // The process callback has confirmed termination. Remove only this call's directory.
                    try
                    {
                        RemoveWindowsMinorAlias(candidate);
                        Directory.Delete(candidate, true);
                    }
                    catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                    throw;
                }
            }, token);
        }

        private static string VerifyInterpreter(string root, string installation, Wheel wheel,
            Func<ProcessStartInfo, int, CancellationToken, string> runChecked, Action<string> progress,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            RequirePhysicalDirectory(installation);
            var buildFile = Path.Combine(installation, "BUILD");
            if (File.ReadAllText(buildFile).Trim() != PythonBuild)
                throw new InvalidDataException("受管 CPython 构建版本不匹配。路径=" + buildFile);
            var interpreter = IsWindows ? Path.Combine(installation, "python.exe") : Path.Combine(installation, "bin", "python3.11");
            if (!File.Exists(interpreter)) throw new FileNotFoundException("受管 CPython 缺少解释器。", interpreter);
            progress?.Invoke("验证受管 CPython " + PythonVersion);
            var identity = runChecked(Command(root, interpreter, "-I", "-B", "-c",
                "import platform,venv,ensurepip,ssl;print(platform.python_implementation(),platform.python_version(),platform.machine())"),
                5000, token);
            var machine = IsWindows ? "AMD64" : wheel == Arm ? "arm64" : "x86_64";
            if (identity.Trim() != "CPython " + PythonVersion + " " + machine)
                throw new InvalidDataException("受管 CPython 的解释器版本或架构不匹配。路径=" + interpreter);
            token.ThrowIfCancellationRequested();
            return interpreter;
        }

        private static Wheel CurrentWheel => IsWindows ? Windows :
            RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? Arm : Intel;

        internal static string FindInstalledUv(string root)
        {
            if (!IsSupported) return null;
            var path = UvExecutable(root, CurrentWheel);
            if (!File.Exists(path)) return null;
            using var input = File.OpenRead(path);
            VerifyHash(input, CurrentWheel.ExecutableSha256, path);
            return path;
        }

        internal static string FindInstalledPython(string root)
        {
            if (!IsSupported) return null;
            var wheel = CurrentWheel;
            var key = "cpython-" + PythonVersion + (IsWindows ? "-windows-" : "-macos-") + wheel.Architecture + "-none";
            var installation = ReadPythonInstallation(Path.Combine(root, key + "-" + PythonBuild + ".current"));
            if (installation == null) return null;
            var directory = Path.Combine(installation, key);
            var build = Path.Combine(directory, "BUILD");
            if (!File.Exists(build) || File.ReadAllText(build).Trim() != PythonBuild)
                throw new InvalidDataException("受管 CPython 构建标识无效：" + directory);
            return IsWindows ? Path.Combine(directory, "python.exe") : Path.Combine(directory, "bin", "python3.11");
        }

        private static string UvExecutable(string root, Wheel wheel) =>
            Path.Combine(root, "uv-" + UvVersion + "-" + wheel.Architecture + (IsWindows ? ".exe" : ""));

        internal static async Task<string> EnsureUvAsync(string root,
            Func<string, string, long, string, CancellationToken, Task> download,
            Func<string, CancellationToken, Task<IDisposable>> acquireLock,
            Action<string> progress, CancellationToken token)
        {
            if (!IsSupported) throw new PlatformNotSupportedException("当前平台不支持自动下载 uv。");
            Directory.CreateDirectory(Path.GetDirectoryName(root));
            CreatePrivateDirectory(root, allowExisting: true);
            using var installLock = await acquireLock(UvExecutable(root, CurrentWheel) + ".lock", token).ConfigureAwait(false);
            return await InstallUvAsync(root, CurrentWheel, download, progress, token).ConfigureAwait(false);
        }

        private static async Task<string> InstallUvAsync(string root, Wheel wheel,
            Func<string, string, long, string, CancellationToken, Task> download,
            Action<string> progress, CancellationToken token)
        {
            var binary = IsWindows ? "uv.exe" : "uv";
            var executable = Path.Combine(root, "uv-" + UvVersion + "-" + wheel.Architecture + (IsWindows ? ".exe" : ""));
            if (!File.Exists(executable))
            {
                var stage = Path.Combine(root, ".uv-" + Guid.NewGuid().ToString("N"));
                CreatePrivateDirectory(stage);
                Exception failure = null;
                try
                {
                    progress?.Invoke("下载并校验 uv " + UvVersion);
                    var wheelPath = Path.Combine(stage, "uv.whl");
                    await download(wheel.Url, wheelPath, wheel.Bytes, wheel.Sha256, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var candidate = Path.Combine(stage, binary);
                    using (var input = File.OpenRead(wheelPath))
                    {
                        if (input.Length != wheel.Bytes)
                            throw new InvalidDataException("uv 安装包大小不符。");
                        VerifyHash(input, wheel.Sha256, wheelPath);
                        input.Position = 0;
                        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
                        var entry = zip.GetEntry("uv-" + UvVersion + ".data/scripts/" + binary) ??
                            throw new InvalidDataException("已校验的 wheel 中缺少 uv 可执行文件。");
                        using var member = entry.Open();
                        using var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        await member.CopyToAsync(output, 81920, token).ConfigureAwait(false);
                    }
                    using (var input = File.OpenRead(candidate)) VerifyHash(input, wheel.ExecutableSha256, candidate);
                    token.ThrowIfCancellationRequested();
                    if (IsWindows)
                        File.Move(candidate, executable);
                    else
                    {
                        if (Chmod(candidate, 0x140) != 0) throw NativeError("chmod", candidate); // 0500
                        if (Link(candidate, executable) != 0 && Marshal.GetLastWin32Error() != 17)
                            throw NativeError("link", executable);
                    }
                }
                catch (Exception error) { failure = error; throw; }
                finally
                {
                    try { Directory.Delete(stage, true); }
                    catch (Exception cleanup) when (failure != null) { throw new AggregateException(failure, cleanup); }
                }
            }
            token.ThrowIfCancellationRequested();
            using (var input = File.OpenRead(executable)) VerifyHash(input, wheel.ExecutableSha256, executable);
            return executable;
        }

        private static void VerifyHash(Stream stream, string expected, string path)
        {
            using var sha = SHA256.Create();
            var digest = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
            if (!string.Equals(digest, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA-256 校验失败。路径=" + path);
        }

        private static ProcessStartInfo Command(string root, string fileName, params string[] arguments)
        {
            var command = new ProcessStartInfo(fileName)
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            if (IsWindows)
                // Unity's Windows Mono uses Arguments. These arguments are paths or controlled literals.
                command.Arguments = string.Join(" ", arguments.Select(arg => "\"" + arg + "\""));
            else
                foreach (var arg in arguments) command.ArgumentList.Add(arg);
            foreach (var key in command.Environment.Keys.ToArray())
                if (key.StartsWith("UV_", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase) ||
                    key == "VIRTUAL_ENV" || key == "__PYVENV_LAUNCHER__")
                    command.Environment.Remove(key);
            // uv optionally patches a dylib for native extension builds. The /usr/bin
            // install_name_tool shim can prompt to install Xcode on a clean Mac.
            // Let uv use actual developer tools when present; wheels also work without them.
            if (!IsWindows) command.Environment["PATH"] = "/Library/Developer/CommandLineTools/usr/bin:" +
                "/Applications/Xcode.app/Contents/Developer/Toolchains/XcodeDefault.xctoolchain/usr/bin:/bin";
            return command;
        }

        internal static void CreatePrivateDirectory(string path, bool allowExisting = false)
        {
            if (IsWindows)
            {
                if (!allowExisting && Directory.Exists(path)) throw new IOException("安装目录已存在：" + path);
                Directory.CreateDirectory(path);
                RequirePhysicalDirectory(path);
                return;
            }
            if (Mkdir(path, 0x1c0) == 0) return; // 0700
            var error = Marshal.GetLastWin32Error();
            if (error != 17 || !allowExisting || !Directory.Exists(path))
                throw new IOException("mkdir 失败。路径=" + path, new Win32Exception(error));
            RequirePhysicalDirectory(path);
        }

        internal static void PublishDirectory(string physicalPath, string stablePath)
        {
            var physical = Path.GetFullPath(physicalPath);
            var stable = Path.GetFullPath(stablePath);
            if (Path.GetDirectoryName(physical) != Path.GetDirectoryName(stable))
                throw new ArgumentException("待发布的目录和入口必须位于同一父目录。", nameof(physicalPath));
            RequirePhysicalDirectory(physical);
            if (IsWindows)
            {
                // The venv embeds its base path. Publish only a pointer to its permanent directory.
                var marker = Path.Combine(physical, "completed.tmp");
                File.WriteAllText(marker, Path.GetFileName(physical), Encoding.ASCII);
                File.Move(marker, stable);
                return;
            }
            // symlink(2) publishes the verified candidate atomically and never overwrites a winner.
            if (Symlink(Path.GetFileName(physical), stable) != 0) throw NativeError("symlink", stable);
        }

        private static string ReadPythonInstallation(string published)
        {
            // A published CPython link can reference only one of our direct sibling directories.
            const string prefix = ".python-";
            string target;
            if (IsWindows)
            {
                if (!File.Exists(published)) return null;
                RequirePhysicalDirectory(published);
                if (new FileInfo(published).Length != prefix.Length + 32)
                    throw new InvalidDataException("受管 CPython 完成标记无效：" + published);
                target = File.ReadAllText(published, Encoding.ASCII);
            }
            else
            {
                var bytes = new byte[prefix.Length + 32 + 1];
                var count = Readlink(published, bytes, new UIntPtr((uint)bytes.Length)).ToInt64();
                if (count < 0)
                {
                    if (Marshal.GetLastWin32Error() == 2) return null;
                    throw NativeError("readlink", published);
                }
                target = Encoding.ASCII.GetString(bytes, 0, (int)count);
            }
            if (target.Length != prefix.Length + 32 || !target.StartsWith(prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(target.Substring(prefix.Length), "N", out _))
                throw new InvalidDataException("受管 CPython 缓存入口的目标不正确。路径=" + published);
            var directory = Path.Combine(Path.GetDirectoryName(published), target);
            RequirePhysicalDirectory(directory);
            return directory;
        }

        // uv creates a minor-version junction next to the pinned interpreter. The private
        // installation uses its exact version, and Unity Mono cannot recursively delete this junction.
        private static void RemoveWindowsMinorAlias(string candidate)
        {
            if (!IsWindows) return;
            var minor = Version.Parse(PythonVersion).ToString(2);
            var alias = Path.Combine(candidate, "cpython-" + minor + "-windows-x86_64-none");
            FileAttributes attributes;
            try { attributes = File.GetAttributes(alias); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            if ((attributes & FileAttributes.ReparsePoint) != 0 && !RemoveDirectoryW(alias))
                throw NativeError("RemoveDirectoryW", alias);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool RemoveDirectoryW(string path);

        private static void RequirePhysicalDirectory(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("受管目录是符号链接。路径=" + path);
        }

        private static IOException NativeError(string operation, string path) =>
            new IOException(operation + " 失败。路径=" + path, new Win32Exception(Marshal.GetLastWin32Error()));

        private const string LibSystem = "/usr/lib/libSystem.B.dylib";
        [DllImport(LibSystem, EntryPoint = "mkdir", SetLastError = true)]
        private static extern int Mkdir(string path, ushort mode);
        [DllImport(LibSystem, EntryPoint = "chmod", SetLastError = true)]
        private static extern int Chmod(string path, ushort mode);
        [DllImport(LibSystem, EntryPoint = "link", SetLastError = true)]
        private static extern int Link(string existing, string destination);
        [DllImport(LibSystem, EntryPoint = "symlink", SetLastError = true)]
        private static extern int Symlink(string target, string path);
        [DllImport(LibSystem, EntryPoint = "readlink", SetLastError = true)]
        private static extern IntPtr Readlink(string path, byte[] buffer, UIntPtr count);
    }
}
