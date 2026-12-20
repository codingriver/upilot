// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace CodingRiver.UPilot
{
    public enum PythonEnvironmentTarget { Uv, Python, RuntimeEnvironment }

    public enum PythonEnvironmentSource { None, Configured, ManagedCache, Path, StandardLocation, Uv, UserDefault }

    public sealed class PythonInterpreterCandidate
    {
        internal PythonInterpreterCandidate(string path, Version version, string architecture)
        {
            Path = path;
            Version = version;
            Architecture = architecture;
        }

        public string Path { get; }
        public Version Version { get; }
        public string Architecture { get; }
    }

    public sealed class PythonEnvironmentRequest
    {
        public PythonEnvironmentTarget Target { get; set; } = PythonEnvironmentTarget.RuntimeEnvironment;
        public string ToolsRoot { get; set; }
        public string EnvironmentRoot { get; set; }
        public string RequirementsLock { get; set; }
        public string SelectedPython { get; set; }
        public string DefaultBasePython { get; set; }
        public string DefaultRuntimePython { get; set; }
        public string DefaultRuntimeLockSha256 { get; set; }
        public string ValidationScript { get; set; }
        public bool AllowDownload { get; set; }
        public bool Repair { get; set; }

        internal PythonEnvironmentRequest Freeze() => (PythonEnvironmentRequest)MemberwiseClone();
    }

    [Serializable]
    public sealed class UvPythonInstallation
    {
        public string implementation, version, architecture, variant, path;
        public bool upilotManaged;
    }

    public sealed class PythonEnvironmentResult
    {
        public string UvPath { get; internal set; }
        public string UvVersion { get; internal set; }
        public PythonEnvironmentSource UvSource { get; internal set; }
        public UvPythonInstallation[] UvPythonInstallations { get; internal set; }
        public bool UvPythonListComplete { get; internal set; }
        public PythonEnvironmentSource PythonSource { get; internal set; }
        public string PythonPath { get; internal set; }
        public string BasePythonPath { get; internal set; }
        public Version PythonVersion { get; internal set; }
        public string DependencyLockSha256 { get; internal set; }
        public string Diagnostic { get; internal set; }
        public bool UvReady => !string.IsNullOrEmpty(UvPath);
        public bool PythonReady => !string.IsNullOrEmpty(PythonPath);
        public bool RuntimeReady { get; internal set; }
    }

    public sealed class PythonEnvironmentSupportMatrix
    {
        public string ManagedPython => ManagedPythonBootstrap.PythonVersion;
        public string ManagedUv => ManagedPythonBootstrap.UvVersion;
        public IReadOnlyList<string> AutomaticPlatforms { get; } = Array.AsReadOnly(new[] {
            "Windows x64", "macOS x64", "macOS arm64"
        });
        public IReadOnlyList<string> ExistingPythonVersions { get; } = Array.AsReadOnly(new[] {
            "3.11", "3.12", "3.13", "3.14"
        });
    }

    public static class PythonEnvironmentService
    {
        public static PythonEnvironmentSupportMatrix GetSupportMatrix() => new PythonEnvironmentSupportMatrix();
        public static string ManagedUvVersion => ManagedPythonBootstrap.UvVersion;
        public static string ActiveUvExecutable => EnvironmentProcessRunner.ActiveUvExecutable;
        public static string ManagedPythonVersion => ManagedPythonBootstrap.PythonVersion;
        public static bool SupportsAutomaticDownload => ManagedPythonBootstrap.IsSupported;
        public static bool SupportsPythonVersion(Version version) =>
            version != null && version.Major == 3 && version.Minor >= 11 && version.Minor <= 14;

        public static Task<PythonEnvironmentResult> CheckAsync(PythonEnvironmentRequest request, CancellationToken token = default)
        {
            var frozen = (request ?? throw new ArgumentNullException(nameof(request))).Freeze();
            return Task.Run(() => Check(frozen, token), token);
        }

        public static Task<bool> IsUsableBaseInterpreterAsync(string path) => Task.Run(() =>
        {
            try { return !Probe(path, CancellationToken.None).IsVirtual; }
            catch (Exception error) when (ProbeFailure(error)) { return false; }
        });

        public static Task<PythonInterpreterCandidate[]> DiscoverPathInterpretersAsync(CancellationToken token = default) =>
            DiscoverPathInterpretersAsync(Environment.GetEnvironmentVariable("PATH"), token);

        internal static Task<PythonInterpreterCandidate[]> DiscoverPathInterpretersAsync(string searchPath, CancellationToken token) =>
            Task.Run(() => DiscoverPathInterpreters(searchPath, token), token);

        private static PythonInterpreterCandidate[] DiscoverPathInterpreters(string searchPath, CancellationToken token)
        {
            var suffix = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ".exe" : "";
            var names = new[] { "python", "python3", "python3.11", "python3.12", "python3.13", "python3.14" }
                .Select(name => name + suffix).ToArray();
            var architecture = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? "x64" : "arm64";
            var candidates = new List<PythonInterpreterCandidate>();
            var identities = new HashSet<string>(ExecutablePathComparer);
            foreach (var path in FindExecutables((searchPath ?? "").Split(Path.PathSeparator), names))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var interpreter = Probe(path, token);
                    if (identities.Add(interpreter.Identity))
                        candidates.Add(new PythonInterpreterCandidate(interpreter.Path, interpreter.Version, architecture));
                }
                catch (Exception error) when (ProbeFailure(error)) { }
            }

            return candidates.ToArray();
        }

        public static Task<PythonEnvironmentResult> PrepareAsync(PythonEnvironmentRequest request,
            IProgress<string> progress = null, CancellationToken token = default)
        {
            var frozen = (request ?? throw new ArgumentNullException(nameof(request))).Freeze();
            return Task.Run(async () =>
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(30));
                using var session = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
                try { return await Prepare(frozen, progress == null ? (Action<string>)null : progress.Report, session.Token).ConfigureAwait(false); }
                catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
                { throw new TimeoutException("Python 环境准备超过 30 分钟。", error); }
            }, token);
        }

        private sealed class Interpreter
        {
            internal string Path;
            internal string BasePath;
            internal Version Version;
            internal bool IsVirtual;
            internal string Identity;
        }

        private const string IdentityScript = @"import os,platform,sys,sysconfig,venv,ensurepip,ssl
print(sys.implementation.name)
print(platform.python_version())
print(platform.machine().lower())
print(int(bool(sysconfig.get_config_var('Py_GIL_DISABLED'))))
print(sys.executable)
print(getattr(sys,'_base_executable',sys.executable))
print(int(sys.prefix != sys.base_prefix))
print(os.path.realpath(sys.executable))
print(os.path.realpath(sys.prefix))";

        private static Interpreter Probe(string path, CancellationToken token, bool exactVersion = false)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
                throw new FileNotFoundException("找不到 Python 解释器。", path);
            path = Path.GetFullPath(path);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                path.IndexOf(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new InvalidDataException("Windows 应用执行别名不能作为 Python 解释器：" + path);
            if (path == "/usr/bin/python3" && RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var developer = Run(token, "/usr/bin/xcode-select", "--print-path");
                if (!File.Exists(Path.Combine(developer, "usr/bin/python3")))
                    throw new FileNotFoundException("系统 Python 依赖尚未配置的 macOS 开发工具。", path);
            }
            var lines = Run(token, path, "-I", "-B", "-c", IdentityScript).Split('\n')
                .Select(line => line.TrimEnd('\r')).ToArray();
            if (lines.Length != 9 || !Version.TryParse(lines[1], out var version) ||
                lines[0] != "cpython" || lines[3] != "0" || !SupportsPythonVersion(version) ||
                !MatchesArchitecture(lines[2]) || exactVersion && lines[1] != ManagedPythonVersion)
                throw new InvalidDataException("Python 版本、实现或架构不受支持：" + path + "\n" + string.Join("\n", lines));
            if (!Path.IsPathFullyQualified(lines[4]) || !File.Exists(lines[4]) ||
                !Path.IsPathFullyQualified(lines[5]) || !File.Exists(lines[5]))
                throw new InvalidDataException("Python 返回的解释器位置无效：" + path);
            return new Interpreter {
                Path = Path.GetFullPath(lines[4]), BasePath = Path.GetFullPath(lines[5]), Version = version,
                IsVirtual = lines[6] == "1", Identity = lines[7] + "\n" + lines[8]
            };
        }

        private static bool MatchesArchitecture(string value)
        {
            switch (RuntimeInformation.ProcessArchitecture)
            {
                case Architecture.X64: return value == "x86_64" || value == "amd64";
                case Architecture.Arm64: return value == "arm64" || value == "aarch64";
                default: return false;
            }
        }

        private static StringComparer ExecutablePathComparer => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private static IEnumerable<(string Path, PythonEnvironmentSource Source)> Candidates(bool uv)
        {
            bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            var names = uv ? new[] { windows ? "uv.exe" : "uv" } :
                windows ? new[] { "python.exe", "python3.exe", "python3.11.exe" } : new[] { "python3.11", "python3", "python" };
            var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
            foreach (var path in FindExecutables(paths, names))
                yield return (path, PythonEnvironmentSource.Path);

            var standard = new List<string>();
            var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (Path.IsPathFullyQualified(user)) standard.Add(Path.Combine(user, ".local", "bin"));
            if (!windows) standard.AddRange(new[] { "/opt/homebrew/bin", "/usr/local/bin",
                "/Library/Frameworks/Python.framework/Versions/Current/bin" });
            foreach (var path in FindExecutables(standard, names))
                yield return (path, PythonEnvironmentSource.StandardLocation);
        }

        private static IEnumerable<string> FindExecutables(IEnumerable<string> directories, string[] names)
        {
            foreach (var directory in directories.Select(path => path.Trim('"')).Distinct(ExecutablePathComparer))
            {
                if (!Path.IsPathFullyQualified(directory)) continue;
                foreach (var name in names)
                {
                    var path = Path.Combine(directory, name);
                    if (File.Exists(path)) yield return path;
                }
            }
        }

        private static bool ProbeFailure(Exception error) => error is IOException || error is InvalidDataException || error is TimeoutException ||
            error is UnauthorizedAccessException || error is System.ComponentModel.Win32Exception;

        private static PythonEnvironmentResult Check(PythonEnvironmentRequest request, CancellationToken token)
        {
            var result = new PythonEnvironmentResult();
            string managedUv = null;
            try
            {
                if (Path.IsPathFullyQualified(request.ToolsRoot ?? ""))
                    managedUv = ManagedPythonBootstrap.FindInstalledUv(request.ToolsRoot);
            }
            catch (Exception error) when (ProbeFailure(error)) { result.Diagnostic = error.Message; }
            var uv = new[] { (Path: managedUv, Source: PythonEnvironmentSource.ManagedCache) }.Concat(Candidates(true));
            foreach (var candidate in uv.Where(value => !string.IsNullOrWhiteSpace(value.Path)))
                try
                {
                    var version = RunUv(token, candidate.Path, "--version").Split(' ');
                    if (version.Length < 2 || version[0] != "uv") continue;
                    result.UvPath = candidate.Path;
                    result.UvVersion = version[1];
                    result.UvSource = candidate.Source;
                    break;
                }
                catch (Exception error) when (ProbeFailure(error)) { result.Diagnostic = error.Message; }
            ReadUvPythonInstallations(result, request.ToolsRoot, token);
            if (request.Target == PythonEnvironmentTarget.Uv) return result;

            try
            {
                if (request.Target == PythonEnvironmentTarget.RuntimeEnvironment && !request.Repair &&
                    string.IsNullOrWhiteSpace(request.SelectedPython) && File.Exists(request.DefaultRuntimePython) &&
                    File.Exists(request.DefaultBasePython) && File.Exists(request.RequirementsLock))
                {
                    try
                    {
                        var digest = HashFile(request.RequirementsLock);
                        if (string.Equals(digest, request.DefaultRuntimeLockSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            var shared = Probe(request.DefaultRuntimePython, token);
                            var proposedBase = Probe(request.DefaultBasePython, token);
                            if (!ExecutablePathComparer.Equals(shared.BasePath, proposedBase.Path) || shared.Version != proposedBase.Version)
                                throw new InvalidDataException("共享虚拟环境的基础 Python 已变化。");
                            ValidateRuntime(request, shared, token);
                            if (HashFile(request.RequirementsLock) != digest)
                                throw new IOException("Python 依赖锁在检查期间发生变化。");
                            SetPython(result, shared);
                            result.PythonSource = PythonEnvironmentSource.UserDefault;
                            result.DependencyLockSha256 = digest;
                            result.RuntimeReady = true;
                            return result;
                        }
                    }
                    catch (Exception error) when (ProbeFailure(error)) { result.Diagnostic = error.Message; }
                }

                var (python, source) = SelectLocalPython(request, result.UvPath, token);
                if (python == null) return result;
                SetPython(result, python);
                result.PythonSource = source;
                if (request.Target == PythonEnvironmentTarget.RuntimeEnvironment && python.IsVirtual)
                {
                    var digest = string.IsNullOrWhiteSpace(request.RequirementsLock) ? null : HashFile(request.RequirementsLock);
                    ValidateRuntime(request, python, token);
                    if (digest != null && HashFile(request.RequirementsLock) != digest)
                        throw new IOException("Python 依赖锁在检查期间发生变化。");
                    result.DependencyLockSha256 = digest;
                    result.RuntimeReady = true;
                }
            }
            catch (Exception error) when (ProbeFailure(error)) { result.Diagnostic = error.Message; }
            return result;
        }

        private static (Interpreter Python, PythonEnvironmentSource Source) SelectLocalPython(
            PythonEnvironmentRequest request, string uv, CancellationToken token)
        {
            if (!string.IsNullOrWhiteSpace(request.SelectedPython))
                return (Probe(request.SelectedPython, token), PythonEnvironmentSource.Configured);
            if (File.Exists(request.DefaultBasePython))
                try
                {
                    var python = Probe(request.DefaultBasePython, token);
                    if (!python.IsVirtual) return (python, PythonEnvironmentSource.UserDefault);
                }
                catch (Exception error) when (ProbeFailure(error)) { }
            if (Path.IsPathFullyQualified(request.ToolsRoot ?? ""))
            {
                var installed = ManagedPythonBootstrap.FindInstalledPython(request.ToolsRoot);
                if (installed != null)
                    try { return (Probe(installed, token, exactVersion: true), PythonEnvironmentSource.ManagedCache); }
                    catch (Exception error) when (ProbeFailure(error)) { }
            }
            foreach (var candidate in Candidates(false).Distinct())
                try { return (Probe(candidate.Path, token, exactVersion: true), candidate.Source); }
                catch (Exception error) when (ProbeFailure(error)) { }
            foreach (var candidate in ReadUvPythonPaths(uv, token).Distinct(ExecutablePathComparer))
                try { return (Probe(candidate, token, exactVersion: true), PythonEnvironmentSource.Uv); }
                catch (Exception error) when (ProbeFailure(error)) { }
            return (null, PythonEnvironmentSource.None);
        }

        private static IEnumerable<string> ReadUvPythonPaths(string uv, CancellationToken token) =>
            (ReadUvPythonEntries(uv, token, managedOnly: false) ?? Array.Empty<XElement>())
                .Select(item => (string)item.Element("path"))
                .Where(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path));

        private static XElement[] ReadUvPythonEntries(string uv, CancellationToken token, bool managedOnly)
        {
            if (string.IsNullOrWhiteSpace(uv)) return null;
            var args = new List<string> { "python", "list", "--only-installed", "--output-format", "json",
                "--offline", "--no-python-downloads", "--no-config" };
            if (managedOnly) args.Add("--managed-python");
            try
            {
                var json = RunUv(token, uv, args.ToArray());
                using var reader = System.Runtime.Serialization.Json.JsonReaderWriterFactory.CreateJsonReader(
                    Encoding.UTF8.GetBytes(json), System.Xml.XmlDictionaryReaderQuotas.Max);
                var root = XElement.Load(reader);
                return (string)root.Attribute("type") == "array" ? root.Elements("item").ToArray() : null;
            }
            catch (Exception error) when (ProbeFailure(error) || error is System.Xml.XmlException) { return null; }
        }

        private static void ReadUvPythonInstallations(PythonEnvironmentResult result, string toolsRoot, CancellationToken token)
        {
            var entries = ReadUvPythonEntries(result.UvPath, token, managedOnly: true);
            var installations = (entries ?? Array.Empty<XElement>()).Select(item => new UvPythonInstallation
            {
                implementation = (string)item.Element("implementation"),
                version = (string)item.Element("version"),
                architecture = (string)item.Element("arch"),
                variant = (string)item.Element("variant"),
                path = (string)item.Element("path")
            }).Where(item => !string.IsNullOrWhiteSpace(item.version) && Path.IsPathFullyQualified(item.path ?? "") &&
                File.Exists(item.path)).ToList();
            result.UvPythonListComplete = entries != null;
            // The normal uv inventory does not include UPilot's private --install-dir.
            try
            {
                var managed = Path.IsPathFullyQualified(toolsRoot ?? "") ? ManagedPythonBootstrap.FindInstalledPython(toolsRoot) : null;
                if (File.Exists(managed))
                    installations.Add(new UvPythonInstallation {
                        implementation = "cpython", version = ManagedPythonVersion,
                        architecture = RuntimeInformation.ProcessArchitecture.ToString(), path = managed, upilotManaged = true
                    });
            }
            catch (Exception error) when (ProbeFailure(error)) { result.UvPythonListComplete = false; }
            result.UvPythonInstallations = installations.GroupBy(item => item.path, ExecutablePathComparer)
                .Select(group => group.Last()).ToArray();
        }

        private static async Task<PythonEnvironmentResult> Prepare(PythonEnvironmentRequest request, Action<string> progress,
            CancellationToken token)
        {
            RequireAbsolute(request.ToolsRoot, nameof(request.ToolsRoot));
            var result = Check(request, token);
            if (request.Repair && !result.PythonReady && !string.IsNullOrEmpty(request.SelectedPython))
            {
                request.SelectedPython = null;
                result = Check(request, token);
            }
            if (request.Target == PythonEnvironmentTarget.RuntimeEnvironment)
            {
                RequireAbsolute(request.EnvironmentRoot, nameof(request.EnvironmentRoot));
                RequireAbsolute(request.RequirementsLock, nameof(request.RequirementsLock));
                var digest = HashFile(request.RequirementsLock);
                if (result.RuntimeReady && !request.Repair)
                {
                    if (result.DependencyLockSha256 != digest)
                        throw new IOException("Python 依赖锁在检查期间发生变化。");
                    return result;
                }
                result.DependencyLockSha256 = digest;
            }
            if (request.Target == PythonEnvironmentTarget.Uv)
            {
                result.UvPath = await PrepareUv(request, progress, token).ConfigureAwait(false);
                result.UvVersion = ManagedUvVersion;
                result.UvSource = PythonEnvironmentSource.ManagedCache;
                ReadUvPythonInstallations(result, request.ToolsRoot, token);
                return result;
            }

            var python = result.PythonReady ? Probe(result.PythonPath, token) : null;
            if (python == null)
            {
                if (!string.IsNullOrWhiteSpace(request.SelectedPython)) throw new InvalidDataException(result.Diagnostic ?? "所选 Python 解释器不可用。");
                if (!request.AllowDownload) throw new InvalidOperationException("缺少兼容 Python，当前维护操作未启用下载。");
                result.UvPath = await PrepareUv(request, progress, token).ConfigureAwait(false);
                result.UvVersion = ManagedUvVersion;
                result.UvSource = PythonEnvironmentSource.ManagedCache;
                var installed = await ManagedPythonBootstrap.EnsureInterpreterAsync(request.ToolsRoot,
                    Download, Acquire, EnvironmentProcessRunner.Run, EnvironmentProcessRunner.RunUv, progress, token).ConfigureAwait(false);
                python = Probe(installed, token, exactVersion: true);
                ReadUvPythonInstallations(result, request.ToolsRoot, token);
            }
            SetPython(result, python);
            if (request.Target == PythonEnvironmentTarget.Python) return result;

            var basePython = Probe(python.BasePath, token);
            var key = HashText(string.Join("\n", basePython.Path, basePython.Version.ToString(),
                RuntimeInformation.ProcessArchitecture.ToString(), result.DependencyLockSha256));
            var root = Path.Combine(request.EnvironmentRoot, key);
            Directory.CreateDirectory(root);
            using var installLock = await Acquire(Path.Combine(root, "install.lock"), token).ConfigureAwait(false);
            var marker = Path.Combine(root, "current");
            var cached = ReadCurrent(root, marker);
            if (cached != null && !request.Repair)
            {
                try
                {
                    var existing = Probe(PythonVirtualEnvironment.InterpreterPath(cached), token);
                    if (!string.Equals(existing.BasePath, basePython.Path, StringComparison.OrdinalIgnoreCase) ||
                        existing.Version != basePython.Version)
                        throw new InvalidDataException("缓存环境的解释器身份已改变。");
                    ValidateRuntime(request, existing, token);
                    SetPython(result, existing);
                    result.RuntimeReady = true;
                    return result;
                }
                catch (Exception error) when (ProbeFailure(error))
                {
                    if (!ExecutablePathComparer.Equals(PythonVirtualEnvironment.InterpreterPath(cached), request.DefaultRuntimePython) ||
                        !string.IsNullOrWhiteSpace(request.SelectedPython))
                        throw new InvalidDataException("已准备的虚拟环境校验失败，请执行环境修复。", error);
                }
            }
            if (!request.AllowDownload)
                throw new InvalidOperationException("缺少已准备的虚拟环境，当前维护操作未启用依赖下载。");

            var name = "venv-" + Guid.NewGuid().ToString("N");
            var candidate = Path.Combine(root, name);
            var pending = Path.Combine(root, name + ".current");
            ManagedPythonBootstrap.CreatePrivateDirectory(candidate);
            try
            {
                progress?.Invoke("创建 Python 虚拟环境");
                Run(token, basePython.Path, "-I", "-B", "-m", "venv", candidate);
                var newPython = Probe(PythonVirtualEnvironment.InterpreterPath(candidate), token);
                if (!newPython.IsVirtual || newPython.Version != basePython.Version ||
                    !string.Equals(newPython.BasePath, basePython.Path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("创建的虚拟环境与基础解释器不匹配。");
                progress?.Invoke("安装锁定的 Python 依赖");
                RunVirtual(newPython, token, "-m", "pip", "--isolated", "--disable-pip-version-check", "install",
                    "--require-hashes", "--only-binary=:all:", "-r", request.RequirementsLock);
                ValidateRuntime(request, newPython, token);
                if (HashFile(request.RequirementsLock) != result.DependencyLockSha256)
                    throw new IOException("Python 依赖锁在环境准备期间发生变化。");
                token.ThrowIfCancellationRequested();
                File.WriteAllText(pending, name, Encoding.ASCII);
                if (File.Exists(marker)) File.Replace(pending, marker, null);
                else File.Move(pending, marker);
                SetPython(result, newPython);
                result.RuntimeReady = true;
                return result;
            }
            catch (Exception error) when (!(error is PythonPreparationUnconfirmedException))
            {
                if (File.Exists(pending)) File.Delete(pending);
                if (Directory.Exists(candidate)) Directory.Delete(candidate, true);
                throw;
            }
        }

        private static void ValidateRuntime(PythonEnvironmentRequest request, Interpreter python, CancellationToken token)
        {
            if (!python.IsVirtual) throw new InvalidDataException("目标解释器不属于虚拟环境。");
            RunVirtual(python, token, "-m", "pip", "--isolated", "check");
            if (!string.IsNullOrWhiteSpace(request.RequirementsLock))
            {
                const string verify = @"from importlib.metadata import version
from pip._vendor.packaging.requirements import Requirement
import re,sys
with open(sys.argv[1], encoding='utf-8') as lock:
    for line in lock:
        if re.match(r'^[A-Za-z0-9_.-]+==',line):
            req=Requirement(line.split(' \\')[0].strip())
            if not req.marker or req.marker.evaluate():
                assert version(req.name) in req.specifier, req.name";
                RunVirtual(python, token, "-c", verify, request.RequirementsLock);
            }
            if (!string.IsNullOrWhiteSpace(request.ValidationScript))
                RunVirtual(python, token, "-c", request.ValidationScript);
        }

        private static string RunVirtual(Interpreter python, CancellationToken token, params string[] arguments)
        {
            bool direct = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            var command = EnvironmentProcessRunner.Command(direct ? python.BasePath : python.Path,
                new[] { "-I", "-B" }.Concat(arguments).ToArray());
            if (direct) command.Environment["__PYVENV_LAUNCHER__"] = python.Path;
            return EnvironmentProcessRunner.Run(command, 300000, token);
        }

        private static string Run(CancellationToken token, string file, params string[] arguments) =>
            EnvironmentProcessRunner.Run(EnvironmentProcessRunner.Command(file, arguments), 120000, token);

        private static string RunUv(CancellationToken token, string file, params string[] arguments) =>
            EnvironmentProcessRunner.RunUv(EnvironmentProcessRunner.Command(file, arguments), 120000, token);

        private static void SetPython(PythonEnvironmentResult result, Interpreter python)
        {
            result.PythonPath = python.Path;
            result.BasePythonPath = python.BasePath;
            result.PythonVersion = python.Version;
        }

        private static async Task<string> PrepareUv(PythonEnvironmentRequest request, Action<string> progress, CancellationToken token)
        {
            var installed = ManagedPythonBootstrap.FindInstalledUv(request.ToolsRoot);
            if (installed == null && !request.AllowDownload)
                throw new InvalidOperationException("缺少受管 uv，当前维护操作未启用下载。");
            var uv = await ManagedPythonBootstrap.EnsureUvAsync(request.ToolsRoot, Download, Acquire, progress, token)
                .ConfigureAwait(false);
            if (!RunUv(token, uv, "--version").StartsWith("uv " + ManagedUvVersion, StringComparison.Ordinal))
                throw new InvalidDataException("受管 uv 运行版本与支持清单不一致。");
            return uv;
        }

        private static async Task<IDisposable> Acquire(string path, CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                FileStream stream = null;
                try
                {
                    stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    if (PythonVirtualEnvironment.TryLockForPythonInstall(stream))
                    {
                        var acquired = stream;
                        stream = null;
                        return acquired;
                    }
                }
                catch (IOException) { }
                finally { stream?.Dispose(); }
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }

        private static async Task Download(string url, string path, long bytes, string hash, CancellationToken token)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            var buffer = new byte[81920];
            long total = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
            {
                total += count;
                if (total > bytes) throw new InvalidDataException("uv 下载体积与清单不符。");
                await output.WriteAsync(buffer, 0, count, token).ConfigureAwait(false);
            }
            if (total != bytes) throw new InvalidDataException("uv 下载不完整。");
            // ManagedPythonBootstrap validates the wheel and the extracted executable before publication.
        }

        private static string ReadCurrent(string root, string marker)
        {
            if (!File.Exists(marker)) return null;
            var entry = File.ReadAllText(marker, Encoding.ASCII);
            if (entry.Length != 37 || !entry.StartsWith("venv-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(entry.Substring(5), "N", out _))
                throw new InvalidDataException("Python 环境完成记录无效：" + marker);
            return Path.Combine(root, entry);
        }

        private static void RequireAbsolute(string path, string parameter)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                throw new ArgumentException("需要绝对路径。", parameter);
        }

        private static string HashFile(string file)
        {
            using var input = File.OpenRead(file);
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }

        private static string HashText(string value)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }
    }
}

