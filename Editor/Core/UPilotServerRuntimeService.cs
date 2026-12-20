// -----------------------------------------------------------------------
// UPilot Editor - MCP server runtime discovery, download, and version info.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Runtime.Serialization.Json;
using System.Xml;
using System.Xml.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // Installation-task evidence only; this never commits service/lifecycle state.
    internal sealed class UPilotServerPreparationException : IOException
    {
        internal string Code { get; }
        internal string TargetPath { get; }
        internal string ExpectedSha256 { get; }
        internal string ActualSha256 { get; }

        internal UPilotServerPreparationException(string code, string message, string targetPath = "",
            Exception inner = null, string expectedSha256 = "", string actualSha256 = "") : base(message, inner)
        {
            Code = code;
            TargetPath = targetPath;
            ExpectedSha256 = expectedSha256;
            ActualSha256 = actualSha256;
        }
    }

    public enum UPilotServerRuntimeMode
    {
        Python,
        StandaloneExe,
    }

    public sealed class UPilotPythonProbeResult
    {
        public bool IsUsable;
        public bool InterpreterUsable;
        public bool DependenciesComplete;
        internal bool ConfiguredInterpreterUnavailable;
        public string PythonPath = "";
        public string VersionText = "";
        public string UvVersion = "";
        internal string UvPath = "";
        internal PythonEnvironmentSource UvSource;
        internal PythonEnvironmentSource PythonSource;
        public string DiscoverySource = "";
        public int Major;
        public int Minor;
        public string Message = "";
        public readonly Dictionary<string, bool> Dependencies = new();
    }

    public sealed class UPilotServerDownloadInfo
    {
        public string Platform = "";
        public string Architecture = "";
        public string Url = "";
        public string Sha256 = "";
        public long SizeBytes;
        public string FileName = "";
        public string Format = "";
        public string MinOsVersion = "";
    }

    public sealed class UPilotReleaseManifest
    {
        public string UpmVersion = "";
        public string ServerVersion = "";
        public string ProtocolVersion = "";
        public string Channel = "";
        public string CommitSha = "";
        public int UpilotUpdateProtocolVersion;
        public string MinCompatibleUpm = "";
        public string MinCompatibleServer = "";
        public string PythonRequirementsSha256 = "";
        public long PythonRequirementsBytes;
        public readonly List<UPilotServerDownloadInfo> Downloads = new();
    }

    public sealed class UPilotCompatibilityStatus
    {
        public bool IsCompatible;
        public string Reason = "";
        public string CurrentUpmVersion = "";
        public string CurrentServerVersion = "";
        public string CurrentProtocolVersion = "";
        public string ManifestChannel = "";
        public string ManifestUpmVersion = "";
        public string ManifestServerVersion = "";
        public string ManifestProtocolVersion = "";
        public string ManifestMinCompatibleUpm = "";
        public string ManifestMinCompatibleServer = "";
    }

    public sealed class UPilotDownloadState
    {
        public bool IsRunning;
        public bool IsComplete;
        public bool IsCancelled;
        public string Phase = "";
        public string WarningMessage = "";
        public string ErrorMessage = "";
        public string ErrorCode = "";
        public string Version = "";
        public string DownloadUrl = "";
        public string Sha256 = "";
        public string TargetPath = "";
        public string WorkerPath = "";
        public string PlatformDisplayName = "";
        public long BytesReceived;
        public long TotalBytes;
        public int SegmentCount;
        public int CompletedSegments;
        public int ActiveSegmentRequests;
        public int ConfiguredSegmentCount;
        public long MaxSegmentSizeBytes;
        public int MaxConcurrentSegmentRequests;
        public int PeakConcurrentSegmentRequests;
        public int DedicatedThreadId;
        public int ObservedOwnedThreadCount;
        public int ThreadConstraintViolationCount;
        public long SessionDurationMilliseconds;
        public long TransferDurationMilliseconds;
        public long VerificationDurationMilliseconds;
        public double ThroughputBytesPerSecond;
        public string ActualSha256 = "";
        public string Outcome = "";
        public double StartedAt;
        public double FinishedAt;

        public float Progress => UPilotDownloadHelper.GetProgress(this);
    }

    public sealed class UPilotPreparedServerDownload
    {
        public string Version = "";
        public string TargetPath = "";
        // TargetPath is the persistent distribution; WorkerPath is its verified cached entry.
        public string WorkerPath = "";
        public string Sha256 = "";
        public string PlatformDisplayName = "";
    }

    public sealed class UPilotPythonEnvironmentState
    {
        public bool IsRunning;
        public bool IsComplete;
        public bool IsCancelled;
        public string Phase = "";
        public string ErrorMessage = "";
        public string PythonPath = "";
        public string VenvPath = "";
        public string InterpreterPath = "";
        public double StartedAt;
        public double FinishedAt;
    }

    [InitializeOnLoad]
    public sealed class UPilotServerRuntimeService
    {
        public static UPilotServerRuntimeService Instance { get; } = new();

        // Package version adopted by this domain. Explicit Restart refreshes the snapshot;
        // ordinary reconnects and observations keep using the same value.
        internal static string BridgeRuntimeVersion { get; private set; } = "unknown";

        static UPilotServerRuntimeService()
        {
            AssemblyReloadEvents.beforeAssemblyReload += Instance.CancelPythonEnvironmentSetup;
            EditorApplication.quitting += Instance.CancelPythonEnvironmentSetup;
            try
            {
                BridgeRuntimeVersion = ReadBridgePackageVersion();
            }
            catch (Exception error)
            {
                BridgeRuntimeVersion = "unknown";
                Logger.ReportFailure("RUNTIME", "[UPilot] 读取 Bridge 运行版本失败，连接将被拒绝。", error);
            }
        }

        internal static string ReadBridgePackageVersion(Func<string> versionReader = null)
        {
            var version = (versionReader != null ? versionReader() :
                UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly)?.version)?.Trim();
            if (string.IsNullOrEmpty(version) || string.Equals(version, "unknown", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("PackageInfo 中的 UPilot 包版本缺失或为 unknown，无法进行连接准入。");
            return version;
        }

        // Called by Restart preparation on EditorApplication.update, before any Server stop effect.
        internal static void RefreshBridgeRuntimeVersion(Func<string> versionReader = null)
        {
            var previous = BridgeRuntimeVersion;
            if (versionReader == null) UPilotPackageIdentity.Refresh();
            BridgeRuntimeVersion = ReadBridgePackageVersion(versionReader);
            Logger.Log("BRIDGE", $"Bridge 包版本快照已刷新 oldVersion={previous} newVersion={BridgeRuntimeVersion}");
        }

        private const string PackageName = "io.github.codingriver.upilot";
        private const string ManifestFileName = UPilotOutputPaths.Files.SnapshotManifest;
        private const string ReleaseManifestUrl = "https://github.com/codingriver/upilot/releases/latest/download/manifest.json";
        private const int FileOperationRetryCount = 3;
        private const int FileOperationRetryDelayMs = 2000;
        private const int InstallLockRetryDelayMs = 250;
        private const int InstallLockTimeoutMs = 300000;
        internal const int FirstPythonInstallTimeoutMs = 30 * 60 * 1000;
        private const long DiskSpaceSafetyMarginBytes = 64L * 1024 * 1024;
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
        private static bool _verifiedServerHashErrorLogged;
        private static bool _projectKeyErrorLogged;
        private static bool _downloadErrorDialogPending;

        private sealed class UPilotDownloadUserActionException : IOException
        {
            public UPilotDownloadUserActionException(string message, Exception innerException = null)
                : base(message, innerException)
            {
            }
        }

        private CancellationTokenSource _downloadCts;
        private CancellationTokenSource _pythonEnvCts;
        private readonly object _downloadSessionLock = new();
        private readonly object _stateLock = new();
        private readonly object _pythonEnvLock = new();
        private UPilotDownloadState _downloadState = new();
        private UPilotPythonEnvironmentState _pythonEnvState = new();
        private string _lastManagedInstallFailurePath = "";
        internal static bool RepairOwnsFailureDialog { get; set; }

        public UPilotDownloadState DownloadState =>
            UPilotDownloadHelper.ReadDownloadStateSnapshot(ref _downloadState);

        internal string LastManagedInstallFailurePath
        {
            get
            {
                lock (_stateLock)
                    return _lastManagedInstallFailurePath;
            }
        }

        private static void LogRuntimeProbeErrorOnce(ref bool logged, string context, Exception ex)
        {
            if (logged)
                return;

            logged = true;
            Logger.ReportFailure("RUNTIME", "[UPilot] " + context + "：" + ex.Message, ex);
        }

        public UPilotPythonEnvironmentState PythonEnvironmentState
        {
            get
            {
                lock (_pythonEnvLock)
                    return CopyState(_pythonEnvState);
            }
        }

        public string RuntimeCacheRoot
        {
            get
            {
                return TryGetRuntimeCacheRoot(out var path, out _) ? path : "";
            }
        }

        internal static string GetPythonEnvironmentPath(out string sharingScope)
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
            return ResolvePythonEnvironmentPath(
                package?.source ?? PackageSource.Unknown,
                !IsSourceUpdateChannel(),
                UpmVersion,
                GetPackageRoot(),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                out sharingScope);
        }

        internal static string ResolvePythonEnvironmentPath(
            PackageSource source, bool releaseChannel, string version, string packageRoot,
            string userProfile, out string sharingScope)
        {
            if (source == PackageSource.Local || source == PackageSource.Embedded)
            {
                if (string.IsNullOrWhiteSpace(packageRoot))
                    throw new InvalidOperationException("无法确定本地 UPilot 包目录。");
                sharingScope = "同一源码工作区共享";
                return Path.Combine(packageRoot, "upilotserver~", ".venv");
            }

            if (releaseChannel)
            {
                if (string.IsNullOrWhiteSpace(userProfile))
                    throw new InvalidOperationException("无法确定当前系统用户目录，不能配置 Python 环境。");
                if (!IsStrictSemver(version) || !IsSafePathSegment(version))
                    throw new InvalidOperationException("无法确定当前正式包版本，不能配置 Python 环境。");
                sharingScope = "同一正式版本共享，不同版本隔离";
                return Path.Combine(userProfile, ".upilot", "python-envs", version, "venv");
            }

            if (string.IsNullOrWhiteSpace(packageRoot) || string.IsNullOrWhiteSpace(userProfile))
                throw new InvalidOperationException("无法确定当前源码包及用户目录，不能配置 Python 环境。");
            using var pathHash = SHA256.Create();
            string sourceKey = BitConverter.ToString(pathHash.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(packageRoot)))).Replace("-", "").ToLowerInvariant();
            sharingScope = "同一解析源码包共享";
            return Path.Combine(userProfile, ".upilot", "python-envs", "source-" +
                sourceKey, "venv");
        }

        internal static bool TryGetRuntimeCacheRoot(out string path, out string error)
        {
            path = "";
            error = "";
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile))
            {
                error = "无法确定当前系统用户目录，不能安装自动管理 MCP 服务。";
                return false;
            }

            path = Path.Combine(profile, ".upilot", "servers");
            return true;
        }

        internal static bool TryGetManagedServerPath(
            string version,
            string fileName,
            out string path,
            out string error)
        {
            path = "";
            error = "";
            if (!TryGetRuntimeCacheRoot(out var root, out error))
                return false;
            if (!IsSafePathSegment(version))
            {
                error = "发布清单中的 Server 版本不可用。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(fileName) ||
                !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal) ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                error = "发布清单中的 Server 文件名不可用。";
                return false;
            }

            path = Path.Combine(root, version, fileName);
            return true;
        }

        public string RuntimeModeLabel
        {
            get
            {
                return GetConfiguredMode() == UPilotServerRuntimeMode.StandaloneExe
                    ? "自动管理"
                    : "本机 Python";
            }
        }

        public static string CurrentPlatformDisplayName => BuildPlatformDisplayName(
            GetCurrentPlatformKey(),
            GetCurrentArchitectureKey());

        public static string CurrentPlatformFileExtension =>
            GetCurrentPlatformKey() == "windows" ? "exe" : GetCurrentPlatformKey() == "macos" ? "zip" : "";

        public static string UpmVersion
        {
            get
            {
                try
                {
                    var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
                    if (package != null && !string.IsNullOrEmpty(package.version))
                        return package.version;
                }
                catch { }

                try
                {
                    var packageJson = Path.Combine(GetPackageRoot(), "package.json");
                    if (File.Exists(packageJson))
                        return ReadJsonString(File.ReadAllText(packageJson), "version");
                }
                catch { }

                return "unknown";
            }
        }

        public static string GetPackageRoot()
        {
            try
            {
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
                if (package != null && !string.IsNullOrWhiteSpace(package.resolvedPath))
                    return package.resolvedPath;
            }
            catch { }

            return Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath;
        }

        // 源码包必须运行当前包的 Python Server；显式启动/重启会验证并持久化该选择。
        public UPilotServerRuntimeMode GetConfiguredMode() => UPilotPackageIdentity.Channel == "source"
            ? UPilotServerRuntimeMode.Python : ResolveConfiguredMode(UPilotProjectConfig.Current.runtime?.mode);

        internal static UPilotServerRuntimeMode ResolveConfiguredMode(string mode) =>
            string.Equals(mode, "exe", StringComparison.OrdinalIgnoreCase)
                ? UPilotServerRuntimeMode.StandaloneExe : UPilotServerRuntimeMode.Python;

        internal bool NeedsLegacyPythonMigration =>
            !IsSourceUpdateChannel() && ResolveConfiguredMode(UPilotProjectConfig.Current.runtime?.mode) == UPilotServerRuntimeMode.StandaloneExe;

        internal static PythonEnvironmentRequest EnvironmentRequest(string requirementsLock, string selected = null, bool repair = false)
        {
            var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var shared = UPilotUserSettings.ReadDefaultPython();
            if (shared?.IsAvailable != true) shared = null;
            return new PythonEnvironmentRequest {
                ToolsRoot = Path.Combine(user, ".upilot", "python-tools"),
                EnvironmentRoot = Path.Combine(user, ".upilot", "python-envs", "locked"),
                RequirementsLock = requirementsLock,
                SelectedPython = string.IsNullOrWhiteSpace(selected) ? null : selected,
                DefaultBasePython = shared?.basePythonPath,
                DefaultRuntimePython = shared?.runtimePath,
                DefaultRuntimeLockSha256 = shared?.lockSha256,
                Repair = repair,
                ValidationScript = "import mcp,yaml,PIL,uvicorn\nfrom mcp.server.fastmcp import FastMCP\nfrom websockets.server import WebSocketServerProtocol"
            };
        }

        internal static string LocalPythonRequirementsLock =>
            Path.Combine(GetPackageRoot(), "upilotserver~", PythonVirtualEnvironment.LockedRequirementsFile);

        internal async Task<UPilotPreparedServerDownload> PrepareReleaseRuntimeAsync(UPilotReleaseManifest manifest, CancellationToken token)
        {
            if (manifest.UpilotUpdateProtocolVersion != 2) return await PrepareLatestServerExeAsync(manifest, token);
            if (!Regex.IsMatch(manifest.PythonRequirementsSha256 ?? "", @"\A[0-9a-fA-F]{64}\z") ||
                manifest.PythonRequirementsBytes <= 0 || manifest.PythonRequirementsBytes > 2_000_000)
                throw new InvalidDataException("Python 发布清单缺少有效的依赖锁身份。");

            var runtime = UPilotProjectConfig.Current.runtime;
            var selected = runtime?.pythonPath;
            var digest = manifest.PythonRequirementsSha256.ToLowerInvariant();
            if (string.Equals(runtime?.pythonLockSha256, digest, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(selected) && Path.IsPathFullyQualified(selected) && File.Exists(selected))
                return new UPilotPreparedServerDownload { Version = manifest.ServerVersion, TargetPath = selected, Sha256 = digest };

            var context = UPilotGitHubConfiguration.Capture();
            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".upilot", "python-locks");
            var temporary = Path.Combine(cache, Guid.NewGuid().ToString("N"));
            const string fileName = "requirements-runtime.lock";
            var path = Path.Combine(temporary, fileName);
            Directory.CreateDirectory(temporary);
            try
            {
                var manifestUrl = MatchingReleaseManifestUrl(manifest.UpmVersion);
                var url = new Uri(new Uri(manifestUrl), fileName).AbsoluteUri;
                await DownloadWithRangeProbeLogAsync(url, path,
                    manifest.PythonRequirementsBytes, digest, fileName, token, context);
                if (!string.Equals(ComputeSha256(path), digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("目标 Python 依赖锁 SHA-256 不匹配。");
                var request = EnvironmentRequest(path, File.Exists(selected) ? selected : null);
                request.AllowDownload = true;
                var prepared = await PythonEnvironmentService.PrepareAsync(request, token: token);
                UPilotRuntimeToolHistory.RememberUv(prepared);
                return new UPilotPreparedServerDownload { Version = manifest.ServerVersion,
                    TargetPath = prepared.PythonPath, Sha256 = prepared.DependencyLockSha256 };
            }
            finally
            {
                // Owns only the downloaded lock staging directory. Prepared environments
                // and server processes have independent owners.
                Directory.Delete(temporary, true);
            }
        }

        public void SetPythonRuntime(string pythonPath)
        {
            SaveRuntimeSelection(UPilotServerRuntimeMode.Python, pythonPath);
        }

        internal static void SaveRuntimeSelection(UPilotServerRuntimeMode mode, string path,
            Action<UPilotProjectConfigData> save = null)
        {
            // 保存失败时不把未落盘的选择留在当前配置缓存中。
            var config = UPilotProjectConfig.Current;
            config.runtime ??= new UPilotRuntimeConfig();
            config.runtime.mode = mode == UPilotServerRuntimeMode.Python ? "python" : "exe";
            if (mode == UPilotServerRuntimeMode.Python)
            {
                if (!UPilotIdentityPaths.SamePath(config.runtime.pythonPath, path))
                    config.runtime.pythonLockSha256 = "";
                config.runtime.pythonPath = path ?? "";
                if (IsSourceUpdateChannel())
                {
                    config.runtime.serverExePath = "";
                    config.runtime.serverVersion = "";
                }
            }
            else
            {
                if (!UPilotIdentityPaths.SamePath(config.runtime.serverExePath, path))
                    config.runtime.serverVersion = "";
                config.runtime.serverExePath = path;
            }
            if (save == null)
                UPilotProjectConfig.Save(config, updateEndpoints: false, expectedRuntime: null,
                    bindPython: mode == UPilotServerRuntimeMode.Python);
            else save(config);
        }

        internal static async Task<UPilotPythonProbeResult> InspectRuntimeEnvironmentAsync(string selected)
        {
            selected = selected?.Trim();
            if (Instance.NeedsLegacyPythonMigration || !File.Exists(selected)) selected = null;
            var result = await PythonEnvironmentService.CheckAsync(EnvironmentRequest(LocalPythonRequirementsLock, selected));
            UPilotRuntimeToolHistory.RememberUv(result);
            return new UPilotPythonProbeResult {
                PythonPath = result.PythonPath ?? "", VersionText = result.PythonVersion?.ToString() ?? "",
                UvVersion = result.UvVersion ?? "", UvPath = result.UvPath ?? "",
                UvSource = result.UvSource, PythonSource = result.PythonSource, InterpreterUsable = result.PythonReady,
                IsUsable = result.RuntimeReady, DependenciesComplete = result.RuntimeReady,
                ConfiguredInterpreterUnavailable = !string.IsNullOrEmpty(selected) && !result.PythonReady,
                DiscoverySource = string.IsNullOrWhiteSpace(selected) ? "受管环境或本机解释器" : "已配置路径",
                Message = result.Diagnostic ?? (result.PythonReady ? "已找到 Python。" : "未找到匹配的 Python。")
            };
        }

        internal async Task ApplyRuntimeSelectionAsync(UPilotServerRuntimeMode mode, string path,
            Action<UPilotProjectConfigData> save = null, Func<string, Task> validatePython = null,
            CancellationToken cancellationToken = default, bool makeDefault = false, Action validateBeforeSave = null,
            bool allowDownload = true, bool inlineErrors = false)
        {
            if (mode != UPilotServerRuntimeMode.Python && mode != UPilotServerRuntimeMode.StandaloneExe)
                throw new ArgumentOutOfRangeException(nameof(mode));
            path = (path ?? "").Trim();
            cancellationToken.ThrowIfCancellationRequested();
            if (mode == UPilotServerRuntimeMode.Python && path.Length == 0 && validatePython == null && save == null)
            {
                var configured = await BeginPythonEnvironmentSetup(activate: true, cancellationToken: cancellationToken,
                    validateBeforeActivation: validateBeforeSave, inlineErrors: inlineErrors);
                if (string.IsNullOrWhiteSpace(configured))
                {
                    var state = PythonEnvironmentState;
                    if (state.IsCancelled) throw new OperationCanceledException("已取消 Python 环境配置，运行方式未保存。");
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(state.ErrorMessage)
                        ? "Python 环境配置未完成。" : state.ErrorMessage);
                }
                return;
            }
            if (!Path.IsPathRooted(path) || !File.Exists(path))
                throw new FileNotFoundException("请选择存在的运行文件绝对路径。", path);
            if (mode == UPilotServerRuntimeMode.Python)
            {
                // 只验证所选解释器，不回退到 PATH 上另一份 Python。
                if (validatePython != null) await validatePython(path);
                else
                {
                    var context = ReadBridgePackageContext();
                    var runtimeContext = JsonUtility.ToJson(UPilotProjectConfig.Current.runtime);
                    var request = EnvironmentRequest(LocalPythonRequirementsLock, path);
                    request.AllowDownload = allowDownload;
                    var result = allowDownload
                        ? await PythonEnvironmentService.PrepareAsync(request, token: cancellationToken)
                        : await PythonEnvironmentService.CheckAsync(request, cancellationToken);
                    if (!result.RuntimeReady)
                        throw new InvalidDataException(result.Diagnostic ?? "所选 Python 尚未准备锁定依赖，请在服务安装步骤配置环境。");
                    UPilotRuntimeToolHistory.RememberUv(result);
                    if (context != ReadBridgePackageContext() || runtimeContext != JsonUtility.ToJson(UPilotProjectConfig.Current.runtime))
                        throw new InvalidOperationException("UPilot 包或运行配置已变化，未保存解释器。");
                    await BackupLegacyRuntimeAsync(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    validateBeforeSave?.Invoke();
                    if (context != ReadBridgePackageContext())
                        throw new InvalidOperationException("UPilot 包已变化，未保存解释器。");
                    SaveRuntimeSelection(mode, result.PythonPath, config =>
                    {
                        RecordPythonEnvironment(config, result.DependencyLockSha256);
                        if (save == null) UPilotProjectConfig.Save(config, updateEndpoints: false,
                            expectedRuntime: runtimeContext, bindPython: true);
                        else save(config);
                    });
                    if (save == null || UPilotIdentityPaths.SamePath(UPilotPythonRuntimeSettings.Binding?.interpreterPath, result.PythonPath))
                        await UPilotPythonRuntimeSettings.RememberDefaultAsync(result, makeDefault);
                    return;
                }
            }
#if UNITY_EDITOR_OSX
            if (mode == UPilotServerRuntimeMode.StandaloneExe)
            {
                var budget = MonotonicProbeBudget.FromUtcDeadline(0, 30000);
                await Task.Run(() => UPilotServerBundle.Prepare(path, budget, cancellationToken), cancellationToken);
            }
#endif
            cancellationToken.ThrowIfCancellationRequested();
            validateBeforeSave?.Invoke();
            SaveRuntimeSelection(mode, path, save);
        }

        internal static async Task<PythonEnvironmentResult> CheckExistingPythonAsync(string path)
        {
            var check = await PythonEnvironmentService.CheckAsync(EnvironmentRequest(LocalPythonRequirementsLock, path));
            UPilotRuntimeToolHistory.RememberUv(check);
            if (!check.RuntimeReady)
                throw new InvalidDataException(check.Diagnostic ?? "所选解释器缺少已验证的锁定依赖。");
            return check;
        }

        internal static async Task ValidateExistingPythonAsync(string path) => await CheckExistingPythonAsync(path);

        private static void ValidatePythonRuntime(string interpreter, CancellationToken token, bool isolated = false)
        {
            if (string.IsNullOrWhiteSpace(interpreter) || !Path.IsPathRooted(interpreter) || !File.Exists(interpreter))
                throw new FileNotFoundException("Python 解释器不存在或不是绝对路径。", interpreter);
            // pip is needed only for installation. Import real APIs rather than accepting
            // incomplete namespace packages through find_spec alone.
            RunProcessChecked(interpreter, (isolated ? "-I " : "") + "-B -c \"import sys; assert sys.version_info >= (3,11), 'Python 3.11+ required'; import mcp, yaml, PIL, uvicorn; from mcp.server.fastmcp import FastMCP; from websockets.exceptions import ConnectionClosed; from websockets.server import WebSocketServerProtocol\"", 30000, token);
        }

        public void SetStandaloneExeRuntime(string exePath, string serverVersion = "")
            => SaveStandaloneExeRuntime(exePath, serverVersion, null);

        private static void SaveStandaloneExeRuntime(string exePath, string serverVersion, Action<UPilotProjectConfigData> save)
        {
            var config = UPilotProjectConfig.Current;
            config.runtime ??= new UPilotRuntimeConfig();
            config.runtime.mode = "exe";
            config.runtime.serverExePath = exePath ?? "";
            if (!string.IsNullOrWhiteSpace(serverVersion))
                config.runtime.serverVersion = serverVersion;
            (save ?? (value => UPilotProjectConfig.Save(value)))(config);
        }

        public bool IsStandaloneExeConfigured(out string exePath)
        {
            exePath = UPilotProjectConfig.Current.runtime?.serverExePath ?? "";
            return !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath);
        }

        public void GetConfiguredStandaloneRuntime(out string exePath, out string serverVersion)
        {
            var runtime = UPilotProjectConfig.Current.runtime;
            exePath = runtime?.serverExePath ?? "";
            serverVersion = runtime?.serverVersion ?? "";
        }

        public bool IsPythonRuntimeConfigured(out string pythonPath)
        {
            pythonPath = UPilotProjectConfig.Current.runtime?.pythonPath ?? "";
            return !string.IsNullOrWhiteSpace(pythonPath) && File.Exists(pythonPath);
        }

        public UPilotPythonProbeResult ProbePython()
        {
            var configPython = UPilotProjectConfig.Current.runtime?.pythonPath ?? "";
            return ProbePython(configPython);
        }

        internal static UPilotPythonProbeResult ProbePython(string configPython, CancellationToken token = default,
            bool lockedBase = false)
        {
            token.ThrowIfCancellationRequested();
            var platform = GetCurrentPlatformKey();
            IEnumerable<string> candidates = new[] { configPython };
            if (platform == "windows")
            {
                candidates = candidates.Concat(FindExecutables("python", token))
                    .Concat(FindExecutables("py", token)).Concat(FindExecutables("python3", token));
            }
            else
            {
                candidates = candidates.Concat(FindUnixPythonCandidates(Environment.GetEnvironmentVariable("PATH"), platform == "macos", token));
            }

            var host = ProbePythonCandidates(candidates, token, lockedBase);
            if (host.InterpreterUsable)
            {
                host.DiscoverySource = host.PythonPath == configPython ? "已配置路径" : "系统路径";
                return host;
            }
            if (platform != "windows" && platform != "macos") return host;

            var uvPaths = FindUvExecutables(Environment.GetEnvironmentVariable("PATH"),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), platform == "windows");
            foreach (var uv in uvPaths)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var listing = RunDiscoveryProcess(uv,
                        "python list --only-installed --output-format json --offline --no-python-downloads --no-config", 5000, token);
                    if (listing.TimedOut || listing.ExitCode != 0) continue;
                    var result = ProbePythonCandidates(ReadUvPythonPaths(listing.StandardOutput), token, lockedBase);
                    if (!result.InterpreterUsable) continue;
                    result.DiscoverySource = "uv";
                    return result;
                }
                catch (RuntimePreparationUnconfirmedException) { throw; }
                catch (Exception ex) when (ex is IOException || ex is System.ComponentModel.Win32Exception ||
                    ex is XmlException || ex is UnauthorizedAccessException)
                {
                    Logger.ReportFailure("SETUP", "无法读取 uv 本机解释器列表：" + uv, ex, scope: "python-discovery");
                }
            }
            return host;
        }

        internal static UPilotPythonProbeResult ProbePythonCandidates(IEnumerable<string> candidates, CancellationToken token,
            bool lockedBase = false)
        {
            var seen = new HashSet<string>(Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            UPilotPythonProbeResult firstUsableInterpreter = null;
            foreach (var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(candidate) || !seen.Add(candidate) || !File.Exists(candidate))
                    continue;

                UPilotPythonProbeResult result;
                try
                {
                    // On a clean Mac /usr/bin/python3 is a developer tools launcher. Probing it
                    // without an active toolchain would display Apple's system installer.
                    if (GetCurrentPlatformKey() == "macos" && candidate == "/usr/bin/python3")
                    {
                        var developer = RunProcessWithResult("/usr/bin/xcode-select", "--print-path", 3000, token);
                        if (developer.ExitCode != 0 || developer.TimedOut ||
                            !File.Exists(Path.Combine(developer.Output.Trim(), "usr/bin/python3"))) continue;
                    }
                    result = ProbePythonCandidate(candidate, token, lockedBase);
                }
                catch (RuntimePreparationUnconfirmedException) { throw; }
                catch (Exception ex) when (ex.GetBaseException() is System.ComponentModel.Win32Exception ||
                    ex.GetBaseException() is UnauthorizedAccessException)
                {
                    Logger.ReportFailure("SETUP", "无法执行候选 Python 解释器：" + candidate, ex, scope: "python-discovery");
                    continue;
                }
                if (result.IsUsable)
                    return result;
                if (result.InterpreterUsable && firstUsableInterpreter == null)
                    firstUsableInterpreter = result;
            }

            if (firstUsableInterpreter != null)
                return firstUsableInterpreter;

            return new UPilotPythonProbeResult
            {
                IsUsable = false,
                InterpreterUsable = false,
                DependenciesComplete = false,
                Message = "未找到满足 Python 3.11+ 的解释器。",
            };
        }

        public Task<UPilotReleaseManifest> FetchReleaseManifestAsync()
        {
            return FetchReleaseManifestAsync(ResolveManifestUrl());
        }

        public Task<UPilotReleaseManifest> FetchReleaseManifestAsync(string url) => FetchReleaseManifestAsync(url, CancellationToken.None);

        internal Task<UPilotReleaseManifest> FetchReleaseManifestAsync(string url, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return FetchReleaseManifestAsync(url, cancellationToken, UPilotGitHubConfiguration.Capture());
        }

        internal async Task<UPilotReleaseManifest> FetchReleaseManifestAsync(string url,
            CancellationToken cancellationToken, UPilotGitHubOperationContext context)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (context == null) throw new ArgumentNullException(nameof(context));
            var resolvedUrl = string.IsNullOrWhiteSpace(url) ? ResolveManifestUrl() : url;
            if (!string.IsNullOrEmpty(context.Token) && UPilotGitHubReleaseClient.IsOfficialAssetUrl(resolvedUrl))
            {
                using var github = new UPilotGitHubReleaseClient(context.Token);
                var json = await github.ReadManifestAsync(resolvedUrl, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return ParseAuthenticatedManifest(json);
            }
            async Task<UPilotReleaseManifest> ReadManifest(string requestUrl)
            {
                using var response = await Http.GetAsync(requestUrl, cancellationToken);
                response.EnsureSuccessStatusCode();
                var json = await response.Content.ReadAsStringAsync();
                cancellationToken.ThrowIfCancellationRequested();
                return ParseManifest(json);
            }
            return await ReadManifest(resolvedUrl);
        }

        public static string ResolveManifestUrl()
        {
            var updates = UPilotProjectConfig.Current.updates ?? new UPilotUpdateConfig();
            if (!string.IsNullOrWhiteSpace(updates.manifestUrl))
                return updates.manifestUrl;

            return ReleaseManifestUrl;
        }

        public static string ResolveUpdateChannel()
        {
            var updates = UPilotProjectConfig.Current.updates ?? new UPilotUpdateConfig();
            if (IsDevelopmentPackageInstall())
                return "source";

            var configured = (updates.channel ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(configured) &&
                !string.Equals(configured, "auto", StringComparison.OrdinalIgnoreCase))
            {
                if (IsReleaseChannel(configured))
                    return "release";
                if (IsSourceChannel(configured))
                    return "source";
                return configured;
            }

            return "release";
        }

        public static bool IsDevelopmentPackageInstall() =>
            IsSourcePackage(UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly));

        internal static bool IsSourcePackage(UnityEditor.PackageManager.PackageInfo package)
        {
            if (package == null)
                throw new InvalidOperationException("无法确认已加载 UPilot 包的来源；未默认选择正式包。");
            return IsSourcePackage(package.source, package.resolvedPath);
        }

        internal static bool IsSourcePackage(PackageSource source, string packageRoot)
        {
            if (string.IsNullOrWhiteSpace(packageRoot) || !Path.IsPathRooted(packageRoot))
                throw new InvalidOperationException("UPilot 包根路径缺失或不是绝对路径；未默认选择正式包。");
            var root = UPilotIdentityPaths.RealPath(packageRoot);
            if ((File.GetAttributes(root) & FileAttributes.Directory) == 0)
                throw new IOException("UPilot 包根路径不是目录：" + root);
            if (source == PackageSource.Local || source == PackageSource.Embedded)
                return true;

            // 仅检查包根的文件/目录标记；不读取 Git 内容，也不搜索宿主或父目录。
            // 枚举让权限/IO 错误直接报告，避免 Exists 将检查失败折叠为正式包。
            foreach (var marker in Directory.EnumerateFileSystemEntries(root, ".git", SearchOption.TopDirectoryOnly))
                return true;
            return false;
        }

        public void StartDownloadLatestServerExe() => StartDownloadMatchingServerExe(null);

        internal void StartDownloadMatchingServerExe(UPilotReleaseManifest manifest,
            Action validateBeforeActivation = null)
        {
            if (IsSourceUpdateChannel())
            {
                lock (_stateLock)
                {
                    var next = new UPilotDownloadState
                    {
                        IsRunning = false,
                        Phase = "已跳过",
                        ErrorMessage = "开发版不下载自动管理 MCP 服务；可使用本机 Python 或本地 EXE。",
                        PlatformDisplayName = CurrentPlatformDisplayName,
                        FinishedAt = EditorApplication.timeSinceStartup,
                    };
                    Volatile.Write(ref _downloadState, next);
                }
                return;
            }

            var packageVersion = ReadBridgePackageVersion();
            var packageContext = ReadBridgePackageContext();
            var channel = UPilotPackageIdentity.Channel;
            var runtimeContext = JsonUtility.ToJson(UPilotProjectConfig.Current.runtime ?? new UPilotRuntimeConfig());
            var manifestUrl = MatchingReleaseManifestUrl(packageVersion);
            void ValidateSelection()
            {
                validateBeforeActivation?.Invoke();
                if (IsSourceUpdateChannel() || ReadBridgePackageVersion() != packageVersion ||
                    ReadBridgePackageContext() != packageContext ||
                    JsonUtility.ToJson(UPilotProjectConfig.Current.runtime ?? new UPilotRuntimeConfig()) != runtimeContext)
                    throw new InvalidOperationException("UPilot 包版本或运行配置已变化，未启用下载的服务；请重新确认配置。");
            }
            ValidateSelection();
            if (manifest != null) ValidateMatchingReleaseManifest(manifest, packageVersion, channel);
            var session = new CancellationTokenSource(300000);
            var registered = false;
            lock (_downloadSessionLock)
            {
                lock (_stateLock)
                {
                    var current = Volatile.Read(ref _downloadState);
                    if (!current.IsRunning)
                    {
                        var next = new UPilotDownloadState
                        {
                            IsRunning = true,
                            Phase = "正在获取服务",
                            PlatformDisplayName = CurrentPlatformDisplayName,
                            StartedAt = EditorApplication.timeSinceStartup,
                        };
                        Volatile.Write(ref _downloadState, next);
                        _downloadCts = session;
                        registered = true;
                    }
                }
            }

            if (!registered)
            {
                session.Dispose();
                return;
            }

            _ = RunDownloadLatestServerExeAsync(activateOnComplete: true, manifest, session, manifestUrl,
                value => { ValidateSelection(); ValidateMatchingReleaseManifest(value, packageVersion, channel); }, ValidateSelection);
        }

        public async Task<UPilotPreparedServerDownload> PrepareLatestServerExeAsync(
            UPilotReleaseManifest manifest, CancellationToken cancellationToken = default)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            if (IsSourceUpdateChannel() || IsSourceChannel(manifest.Channel) || IsSourceChannel(manifest.ServerVersion))
                throw new InvalidOperationException("开发版不准备自动管理 MCP 服务；可使用本机 Python 或本地 EXE。");

            var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var registered = false;
            lock (_downloadSessionLock)
            {
                lock (_stateLock)
                {
                    var current = Volatile.Read(ref _downloadState);
                    if (!current.IsRunning)
                    {
                        var next = new UPilotDownloadState
                        {
                            IsRunning = true,
                            Phase = "正在准备服务文件",
                            PlatformDisplayName = CurrentPlatformDisplayName,
                            StartedAt = EditorApplication.timeSinceStartup,
                        };
                        Volatile.Write(ref _downloadState, next);
                        _downloadCts = session;
                        registered = true;
                    }
                }
            }

            if (!registered)
            {
                session.Dispose();
                throw new InvalidOperationException("已有服务下载任务正在进行。");
            }

            try
            {
                return await DownloadLatestServerExeAsync(manifest, activateOnComplete: false, session.Token);
            }
            finally { ReleaseDownloadSession(session); }
        }

        // Explicit Editor-test benchmark. Reuses the production transfer paths without preparing,
        // activating, or modifying the managed server cache (including source-package projects).
        internal async Task<UPilotDownloadState> BenchmarkDownloadAsync(
            UPilotServerDownloadInfo download, string targetPath, CancellationToken cancellationToken)
        {
            if (download == null)
                throw new ArgumentNullException(nameof(download));
            if (!TryValidateManagedServerDownload(
                    new UPilotReleaseManifest { ServerVersion = "benchmark" }, download, out var validationError))
                throw new ArgumentException(validationError, nameof(download));

            var logsRoot = UPilotOutputPaths.Resolve(UPilotOutputPaths.DownloadBenchmarks, UPilotProjectConfig.ProjectRoot);
            var fullPath = Path.GetFullPath(targetPath ?? "");
            var comparison = Application.platform == RuntimePlatform.WindowsEditor
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!fullPath.StartsWith(logsRoot + Path.DirectorySeparatorChar, comparison))
                throw new ArgumentException("Benchmark target must be inside project " + UPilotOutputPaths.DownloadBenchmarks + ".", nameof(targetPath));
            if (File.Exists(fullPath) || Directory.Exists(fullPath) ||
                File.Exists(fullPath + ".part0"))
                throw new IOException("Benchmark target already exists; no download files will be overwritten.");

            var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var registered = false;
            lock (_downloadSessionLock)
            {
                lock (_stateLock)
                {
                    var current = Volatile.Read(ref _downloadState);
                    if (!current.IsRunning)
                    {
                        var next = new UPilotDownloadState
                        {
                            IsRunning = true,
                            Phase = "Benchmark download",
                            DownloadUrl = download.Url,
                            Sha256 = download.Sha256,
                            TotalBytes = download.SizeBytes,
                            StartedAt = EditorApplication.timeSinceStartup,
                        };
                        Volatile.Write(ref _downloadState, next);
                        _downloadCts = session;
                        registered = true;
                    }
                }
            }

            if (!registered)
            {
                session.Dispose();
                throw new InvalidOperationException("A UPilot download is already in progress.");
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
                EnsureSufficientDiskSpace(Path.GetDirectoryName(fullPath), download.SizeBytes, includeWorkingCopy: true);
                var githubContext = UPilotGitHubConfiguration.Capture();
                await DownloadWithRangeProbeLogAsync(download.Url, fullPath, download.SizeBytes,
                    download.Sha256, download.FileName, session.Token, githubContext);

                UpdateState(state =>
                {
                    state.IsRunning = false;
                    state.IsComplete = true;
                    state.ActiveSegmentRequests = 0;
                    state.Phase = "Benchmark complete";
                    state.FinishedAt = EditorApplication.timeSinceStartup;
                });
                UPilotOutputMaintenance.Complete("download-benchmark/" + Guid.NewGuid().ToString("N"),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), files: new[] { fullPath });
                return DownloadState;
            }
            catch (Exception ex)
            {
                UpdateState(state =>
                {
                    state.IsRunning = false;
                    state.IsCancelled = ex is OperationCanceledException;
                    state.ActiveSegmentRequests = 0;
                    state.Phase = state.IsCancelled ? "Benchmark cancelled" : "Benchmark failed";
                    state.ErrorMessage = ex.Message;
                    state.FinishedAt = EditorApplication.timeSinceStartup;
                });
                throw;
            }
            finally { ReleaseDownloadSession(session); }
        }

        // Read-only selection classification. Capture Unity/package facts before the worker resolves paths.
        internal Task<bool> IsManagedReleaseRuntimeAsync(CancellationToken cancellationToken = default)
        {
            var runtime = UPilotProjectConfig.Current.runtime;
            var mode = runtime?.mode;
            var configuredPath = runtime?.serverExePath;
            var releaseChannel = !IsSourceUpdateChannel() && UPilotPackageIdentity.Channel == "release" &&
                IsStrictSemver(ReadBridgePackageVersion());
            if (releaseChannel && ResolveConfiguredMode(mode) == UPilotServerRuntimeMode.Python)
                return Task.FromResult(!string.IsNullOrEmpty(runtime?.pythonPath) && !string.IsNullOrEmpty(runtime.pythonLockSha256));
            TryGetRuntimeCacheRoot(out var cacheRoot, out _);
            return IsManagedReleaseRuntimeAsync(mode, configuredPath, cacheRoot, releaseChannel, cancellationToken);
        }

        internal static async Task<bool> IsManagedReleaseRuntimeAsync(string mode, string configuredPath,
            string managedCacheRoot, bool releaseChannel, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!releaseChannel || ResolveConfiguredMode(mode) != UPilotServerRuntimeMode.StandaloneExe)
                return false;
            if (string.IsNullOrWhiteSpace(configuredPath)) return true;
            if (string.IsNullOrWhiteSpace(managedCacheRoot)) return false;
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return UPilotIdentityPaths.RealPath(configuredPath).StartsWith(
                    UPilotIdentityPaths.RealPath(managedCacheRoot).TrimEnd('/') + "/",
                    Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }, cancellationToken);
        }

        internal sealed class MatchingServerPreparation
        {
            internal Func<UPilotRuntimeConfig> ReadRuntime;
            internal Func<string> ReadPackageVersion;
            internal Func<string> ReadPackageContext;
            internal bool SourceChannel;
            internal string Channel;
            internal string ManagedCacheRoot;
            internal Action PreparePython;
            internal Func<Action, CancellationToken, Task<bool>> PreparePythonEnvironment;
            internal Func<string, CancellationToken, Task<UPilotReleaseManifest>> FetchManifest;
            internal Func<UPilotReleaseManifest, CancellationToken, Task<UPilotPreparedServerDownload>> PrepareDownload;
            internal Action<UPilotPreparedServerDownload> Activate;
        }

        internal Task<bool> PrepareMatchingServerForRepairAsync(Action validateBeforeActivation = null,
            long deadlineUtcMs = 0, CancellationToken cancellationToken = default, Action<string> progress = null,
            bool repairPythonEnvironment = false, Action<UPilotProjectConfigData> saveRuntime = null)
        {
            TryGetRuntimeCacheRoot(out var cacheRoot, out _);
            var sourceChannel = IsSourceUpdateChannel();
            return PrepareMatchingServerForRepairCoreAsync(new MatchingServerPreparation
            {
                ReadRuntime = () => UPilotProjectConfig.Current.runtime,
                ReadPackageVersion = () => ReadBridgePackageVersion(),
                ReadPackageContext = ReadBridgePackageContext,
                SourceChannel = sourceChannel,
                Channel = UPilotPackageIdentity.Channel,
                ManagedCacheRoot = cacheRoot,
                PreparePython = () => UPilotMcpServerManager.Instance.PreparePythonEntryForRepair(),
                PreparePythonEnvironment = repairPythonEnvironment
                    ? (guard, token) => PreparePythonForRepairAsync(guard, token, progress, saveRuntime) : null,
                FetchManifest = (url, token) => FetchReleaseManifestAsync(url, token),
                PrepareDownload = (manifest, token) => PrepareLatestServerExeAsync(manifest, token),
                // PrepareLatestServerExeAsync already verifies the download and materialized entry on a worker.
                // After the current-selection guard, only persist that verified selection on the main thread.
                Activate = prepared => SaveStandaloneExeRuntime(prepared.TargetPath, prepared.Version, saveRuntime),
            }, () =>
            {
                validateBeforeActivation?.Invoke();
                if (sourceChannel != IsSourceUpdateChannel())
                    throw new InvalidOperationException("UPilot 包来源已变化，未启用准备好的 Server；请重新检查当前配置。");
            }, deadlineUtcMs, cancellationToken);
        }

        internal static string MatchingReleaseManifestUrl(string version)
        {
            if (!IsStrictSemver(version))
                throw new InvalidOperationException("无法确定当前包的精确发布版本：" + version);
            return $"https://github.com/codingriver/upilot/releases/download/v{version}/manifest.json";
        }

        internal static string ReadBridgePackageContext()
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
            if (package == null) throw new InvalidOperationException("无法确认当前 UPilot 包来源。");
            return package.resolvedPath + "|" + package.source + "|" + package.packageId;
        }

        internal static void ValidateMatchingReleaseManifest(UPilotReleaseManifest manifest, string version, string channel)
        {
            MatchingReleaseManifestUrl(version);
            if (manifest == null || manifest.UpmVersion != version || manifest.ServerVersion != version ||
                manifest.Channel != channel || manifest.ProtocolVersion != "1")
                throw new InvalidOperationException($"配套 Server 发布清单不匹配：Bridge={version}/{channel}；" +
                    $"清单 UPM={manifest?.UpmVersion}，Server={manifest?.ServerVersion}/{manifest?.Channel}，协议={manifest?.ProtocolVersion}");
        }

        internal static async Task<bool> PrepareMatchingServerForRepairCoreAsync(MatchingServerPreparation preparation,
            Action validateBeforeActivation = null, long deadlineUtcMs = 0, CancellationToken cancellationToken = default)
        {
            var budget = MonotonicProbeBudget.FromUtcDeadline(deadlineUtcMs, 300000);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.ThrowIfExpired("配套 Server 准备的原期限已到。");
            deadline.CancelAfter(budget.RemainingMilliseconds());
            var runtime = preparation.ReadRuntime() ?? new UPilotRuntimeConfig();
            var mode = runtime.mode;
            var python = runtime.pythonPath;
            var configured = runtime.serverExePath;
            var configuredVersion = runtime.serverVersion;
            var packageContext = preparation.ReadPackageContext?.Invoke();
            var version = "";
            void ValidateCurrent()
            {
                deadline.Token.ThrowIfCancellationRequested();
                budget.ThrowIfExpired("配套 Server 准备的原期限已到。");
                validateBeforeActivation?.Invoke();
                var current = preparation.ReadRuntime() ?? new UPilotRuntimeConfig();
                if (current.mode != mode || current.pythonPath != python || current.serverExePath != configured ||
                    current.serverVersion != configuredVersion ||
                    preparation.ReadPackageContext?.Invoke() != packageContext ||
                    (version.Length != 0 && preparation.ReadPackageVersion() != version))
                    throw new InvalidOperationException("UPilot 包版本或运行配置已变化，未启用准备好的 Server；请重新检查当前配置。");
            }
            ValidateCurrent();
            if (ResolveConfiguredMode(mode) == UPilotServerRuntimeMode.Python)
            {
                preparation.PreparePython();
                ValidateCurrent();
                try
                {
                    return preparation.PreparePythonEnvironment != null &&
                        await preparation.PreparePythonEnvironment(ValidateCurrent, deadline.Token);
                }
                catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && budget.RemainingMilliseconds() == 0)
                { throw new TimeoutException("Python 环境准备超过原定期限，未提交重启。", error); }
            }
            // Source and explicitly selected custom executables retain the user's selection.
            if (preparation.SourceChannel)
                return false;
            var managed = await IsManagedReleaseRuntimeAsync(mode, configured, preparation.ManagedCacheRoot,
                releaseChannel: !preparation.SourceChannel, cancellationToken: deadline.Token);
            ValidateCurrent();
            if (!managed) return false;
            version = preparation.ReadPackageVersion(); // Do not refresh the active Bridge snapshot here.
            var url = MatchingReleaseManifestUrl(version);
            ValidateCurrent();
            // A saved version and an existing path do not prove the current bytes are intact.
            // Exact-release preparation revalidates both distribution and materialized runtime.
            var manifest = await preparation.FetchManifest(url, deadline.Token);
            ValidateCurrent();
            ValidateMatchingReleaseManifest(manifest, version, preparation.Channel);
            var prepared = await preparation.PrepareDownload(manifest, deadline.Token);
            ValidateCurrent();
            if (prepared == null || prepared.Version != version || string.IsNullOrWhiteSpace(prepared.TargetPath))
                throw new InvalidOperationException("准备好的 Server 版本或入口与当前包不匹配。");
            if (configuredVersion == version && string.Equals(configured, prepared.TargetPath,
                    Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return false; // Current selection is intact/prepared; no configuration write is needed.
            preparation.Activate(prepared);
            return true;
        }

        internal Task ActivatePreparedStandaloneExeAsync(string exePath, string serverVersion,
            Action validateBeforeActivation = null, long deadlineUtcMs = 0, CancellationToken cancellationToken = default)
            => ActivatePreparedStandaloneExeCoreAsync(
                () => ProbePreparedStandaloneExeAsync(exePath, MonotonicProbeBudget.FromUtcDeadline(deadlineUtcMs, 5000), cancellationToken),
                validateBeforeActivation, () => SetStandaloneExeRuntime(exePath, serverVersion), cancellationToken);

        internal static async Task ActivatePreparedStandaloneExeCoreAsync(Func<Task> probe,
            Action validateBeforeActivation, Action activate, CancellationToken cancellationToken = default)
        {
            await probe();
            cancellationToken.ThrowIfCancellationRequested();
            validateBeforeActivation?.Invoke();
            activate();
        }

        internal static async Task ProbePreparedStandaloneExeAsync(string exePath, MonotonicProbeBudget budget,
            CancellationToken cancellationToken = default)
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ThrowIfExpired("启用已准备的 Server 前原期限已到。");
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                    throw new FileNotFoundException("已准备好的服务文件不存在。", exePath);
                UPilotServerBundle.ResolveExistingEntry(exePath, budget);
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            budget.ThrowIfExpired("启用已准备的 Server 超过原期限。");
        }

        public bool ActivatePreparedStandaloneExe(
            string exePath,
            string serverVersion,
            out string error)
        {
#if UNITY_EDITOR_OSX
            error = "macOS 独立服务需要异步验证并启用，请使用 ActivatePreparedStandaloneExeAsync。";
            ReportManagedServerInstallFailure("启用已准备的 MCP 服务", serverVersion, "", exePath, "", "",
                new InvalidOperationException(error));
            return false;
#else
            error = "";
            if (string.IsNullOrWhiteSpace(exePath))
            {
                error = "未找到已准备好的服务文件。";
                ReportManagedServerInstallFailure(
                    "启用已准备的 MCP 服务",
                    serverVersion,
                    "",
                    exePath,
                    "",
                    "",
                    new UPilotDownloadUserActionException(error));
                return false;
            }

            if (!File.Exists(exePath))
            {
                error = "已准备好的服务文件不存在：" + exePath;
                ReportManagedServerInstallFailure(
                    "启用已准备的 MCP 服务",
                    serverVersion,
                    "",
                    exePath,
                    "",
                    "",
                    new FileNotFoundException(error, exePath));
                return false;
            }

            try
            {
                // Activation never starts a service or repairs a cache after Stop.
                UPilotServerBundle.ResolveExistingEntry(exePath, MonotonicProbeBudget.FromUtcDeadline(0, 5000));
                SetStandaloneExeRuntime(exePath, serverVersion);
                return true;
            }
            catch (Exception ex)
            {
                error = "启用服务文件失败：" + ex.Message;
                ReportManagedServerInstallFailure(
                    "启用已准备的 MCP 服务",
                    serverVersion,
                    "",
                    exePath,
                    "",
                    TryComputeSha256(exePath),
                    ex);
                return false;
            }
#endif
        }

        public void CancelDownload()
        {
            CancellationTokenSource session;
            lock (_downloadSessionLock)
                session = _downloadCts;

            try { session?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void ReleaseDownloadSession(CancellationTokenSource session)
        {
            lock (_downloadSessionLock)
            {
                if (ReferenceEquals(_downloadCts, session))
                    _downloadCts = null;
            }

            try { session.Dispose(); }
            catch (ObjectDisposedException) { }
        }

        private async Task<DownloadResult> DownloadWithRangeProbeLogAsync(string url, string path,
            long expectedBytes, string expectedSha256, string expectedFileName, CancellationToken token,
            UPilotGitHubOperationContext context)
        {
            var options = context?.DownloadOptions ?? throw new ArgumentNullException(nameof(context));
            DownloadProgress probe = null;
            try
            {
                if (context == null) throw new ArgumentNullException(nameof(context));
                using var github = UPilotGitHubReleaseClient.IsOfficialAssetUrl(url)
                    ? new UPilotGitHubReleaseClient(context.Token) : null;
                var requestUrl = github == null ? url :
                    await github.ResolveAssetUrlAsync(url, expectedFileName, expectedBytes, token);

                return await UPilotDownloadHelper.DownloadAsync(github?.Http ?? Http, requestUrl, path, expectedBytes, expectedSha256,
                    progress =>
                    {
                        ApplyDownloadProgress(progress);
                        if (progress.RangeProbeOutcome.Length != 0) probe = progress;
                    }, token, options);
            }
            finally
            {
                // The helper reports only plain data from its dedicated thread; Unity logging stays on this caller's thread.
                LogRangeProbeOutcome(probe);
            }
        }

        internal static void LogRangeProbeOutcome(DownloadProgress probe)
        {
            if (probe == null || probe.RangeProbeOutcome.Length == 0) return; // Small files do not need a probe.
            if (probe.RangeProbeOutcome == "supported")
            {
                Logger.LogDebug("RUNTIME", "[UPilot] Range 探测成功，服务端支持分片下载。" + probe.RangeProbeDetail +
                          $"\n本次下载：每片上限 {probe.MaxSegmentSizeBytes} 字节，计划 {probe.ConfiguredSegmentCount} 片，最多 {probe.MaxConcurrentSegmentRequests} 并发。");
                return;
            }
            Logger.ReportWarning("RUNTIME", "[UPilot] Range 探测未通过，已降级为不带 Range 的单流下载。原因：" +
                probe.RangeProbeDetail +
                "\n服务端：请启用 HTTP byte-range；检查源站和 CDN/反向代理是否透传 Range 请求，并针对有效范围返回 HTTP 206 和正确的 Content-Range（而非 HTTP 200 全量响应）。" +
                "\n客户端：用 GET 请求头 Range: bytes=0-0 探测；仅当收到 HTTP 206、Content-Range: bytes 0-0/<预期文件字节数> 时才并发请求各片，正式分片还会验证响应范围和长度。" +
                "\n排查：对实际下载地址执行 curl -L -i -H \"Range: bytes=0-0\" \"<下载地址>\"，检查最终响应的状态码和 Content-Range；注意此命令在服务器忽略 Range 时可能下载完整文件，勿公开带令牌的 URL。");
        }

        private void ApplyDownloadProgress(DownloadProgress progress)
        {
            // Called only from the dedicated download thread; never access Unity here.
            UpdateState(state =>
            {
                state.BytesReceived = progress.BytesReceived;
                state.TotalBytes = progress.TotalBytes;
                state.SegmentCount = progress.SegmentCount;
                state.CompletedSegments = progress.CompletedSegments;
                state.ActiveSegmentRequests = progress.ActiveSegmentRequests;
                state.ConfiguredSegmentCount = progress.ConfiguredSegmentCount;
                state.MaxSegmentSizeBytes = progress.MaxSegmentSizeBytes;
                state.MaxConcurrentSegmentRequests = progress.MaxConcurrentSegmentRequests;
                state.PeakConcurrentSegmentRequests = progress.PeakConcurrentSegmentRequests;
                state.DedicatedThreadId = progress.DedicatedThreadId;
                state.ObservedOwnedThreadCount = progress.ObservedOwnedThreadCount;
                state.ThreadConstraintViolationCount = progress.ThreadConstraintViolationCount;
                state.SessionDurationMilliseconds = progress.SessionDurationMilliseconds;
                state.TransferDurationMilliseconds = progress.TransferDurationMilliseconds;
                state.VerificationDurationMilliseconds = progress.VerificationDurationMilliseconds;
                state.ThroughputBytesPerSecond = progress.ThroughputBytesPerSecond;
                state.ActualSha256 = progress.ActualSha256;
                state.Outcome = progress.Outcome;
                if (progress.RangeProbeOutcome == "unsupported")
                    state.WarningMessage = "Range 探测未通过，已降级为单流下载。";
                if (!string.IsNullOrEmpty(progress.ErrorMessage)) state.ErrorMessage = progress.ErrorMessage;
                if (progress.Phase == "verifying") state.Phase = "正在验证文件";
            });
        }

        public void StartAutoConfigurePythonEnvironment() => StartAutoConfigurePythonEnvironment(null);

        internal void StartAutoConfigurePythonEnvironment(Action validateBeforeActivation)
        {
            if (PythonEnvironmentState.IsRunning) return;
            _ = BeginPythonEnvironmentSetup(activate: true, validateBeforeActivation: validateBeforeActivation);
        }

        private Task<string> BeginPythonEnvironmentSetup(bool activate, bool repairExisting = false,
            CancellationToken cancellationToken = default, Action<string> progress = null, Action validateBeforeActivation = null,
            bool inlineErrors = false)
        {
            CancellationTokenSource session;
            CancellationTokenSource timeout = null;
            lock (_pythonEnvLock)
            {
                if (_pythonEnvState.IsRunning)
                    throw new InvalidOperationException("Python 环境正在配置，请等待本次操作完成。");
                _pythonEnvState = new UPilotPythonEnvironmentState
                {
                    IsRunning = true,
                    Phase = "检测 Python 环境",
                    StartedAt = EditorApplication.timeSinceStartup,
                };
                if (activate && ManagedPythonBootstrap.IsSupported)
                    timeout = new CancellationTokenSource(FirstPythonInstallTimeoutMs);
                session = _pythonEnvCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, timeout?.Token ?? CancellationToken.None);
            }

            return ConfigurePythonEnvironmentAsync(session, timeout, activate, repairExisting, progress, validateBeforeActivation, inlineErrors);
        }

        private async Task<bool> PreparePythonForRepairAsync(Action validateContext, CancellationToken token,
            Action<string> progress, Action<UPilotProjectConfigData> saveRuntime)
        {
            var selected = UPilotProjectConfig.Current.runtime?.pythonPath ?? "";
            var requirements = LocalPythonRequirementsLock;
            PythonEnvironmentResult verified = null;
            async Task VerifyCurrent(string path, CancellationToken cancellation)
            {
                if (!File.Exists(path)) throw new FileNotFoundException("Python 解释器不可用。", path);
                var request = EnvironmentRequest(requirements, path);
                var check = await PythonEnvironmentService.CheckAsync(request, cancellation);
                if (!check.RuntimeReady)
                    throw new InvalidDataException(check.Diagnostic ?? "Python 虚拟环境或锁定依赖不可用。");
                verified = check;
            }
            void Save(string path)
            {
                SaveRuntimeSelection(UPilotServerRuntimeMode.Python, path, config =>
                {
                    RecordPythonEnvironment(config, verified.DependencyLockSha256);
                    if (saveRuntime == null) UPilotProjectConfig.Save(config, updateEndpoints: false, expectedRuntime: null, bindPython: true);
                    else saveRuntime(config);
                });
            }
            var updated = await UPilotPythonEnvironmentRepair.PrepareAsync(selected,
                VerifyCurrent,
                cancellation => BeginPythonEnvironmentSetup(false, repairExisting: true,
                    cancellationToken: cancellation, progress: progress),
                Save, validateContext, progress,
                error => Logger.ReportFailure("SETUP", "当前 Python 环境验证失败，将准备 UPilot 管理的环境。解释器=" + selected,
                    error, scope: "python-environment-repair"), token);
            if (!updated && (UPilotPythonRuntimeSettings.Binding?.lockSha256 != verified.DependencyLockSha256 ||
                !UPilotIdentityPaths.SamePath(UPilotPythonRuntimeSettings.Binding?.interpreterPath, verified.PythonPath)))
            {
                Save(verified.PythonPath);
                updated = true;
            }
            if (updated) await UPilotPythonRuntimeSettings.RememberDefaultAsync(verified);
            return updated;
        }

        public void CancelPythonEnvironmentSetup()
        {
            CancellationTokenSource session;
            lock (_pythonEnvLock) session = _pythonEnvCts;
            try { session?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public UPilotCompatibilityStatus EvaluateManifestCompatibility(UPilotReleaseManifest manifest)
        {
            var status = new UPilotCompatibilityStatus
            {
                CurrentUpmVersion = UpmVersion,
                CurrentServerVersion = UPilotMcpServerManager.Instance.GetStatus().ServerVersion,
                CurrentProtocolVersion = "1",
                ManifestChannel = manifest?.Channel ?? "",
                ManifestUpmVersion = manifest?.UpmVersion ?? "",
                ManifestServerVersion = manifest?.ServerVersion ?? "",
                ManifestProtocolVersion = manifest?.ProtocolVersion ?? "",
                ManifestMinCompatibleUpm = manifest?.MinCompatibleUpm ?? "",
                ManifestMinCompatibleServer = manifest?.MinCompatibleServer ?? "",
            };

            if (manifest == null)
            {
                status.Reason = "未提供发布清单。";
                return status;
            }

            if (IsSourceChannel(manifest.Channel) || IsSourceChannel(manifest.ServerVersion))
            {
                status.Reason = "开发/source 通道不提供自动管理 MCP 服务清单。";
                return status;
            }

            if (!string.IsNullOrWhiteSpace(manifest.ProtocolVersion) &&
                !string.Equals(manifest.ProtocolVersion, status.CurrentProtocolVersion, StringComparison.OrdinalIgnoreCase))
            {
                status.Reason = $"协议版本不匹配：manifest {manifest.ProtocolVersion} / current {status.CurrentProtocolVersion}";
                return status;
            }

            if (!string.IsNullOrWhiteSpace(status.CurrentUpmVersion) &&
                !IsVersionAtLeast(status.CurrentUpmVersion, manifest.MinCompatibleUpm))
            {
                status.Reason = $"UPM 版本过低：current {status.CurrentUpmVersion} < min {manifest.MinCompatibleUpm}";
                return status;
            }

            if (!string.IsNullOrWhiteSpace(status.CurrentServerVersion) &&
                !IsVersionAtLeast(status.CurrentServerVersion, manifest.MinCompatibleServer))
            {
                status.Reason = $"MCP Server 版本过低：current {status.CurrentServerVersion} < min {manifest.MinCompatibleServer}";
                return status;
            }

            status.IsCompatible = true;
            status.Reason = "release 清单兼容。";
            return status;
        }

        private async Task RunDownloadLatestServerExeAsync(
            bool activateOnComplete,
            UPilotReleaseManifest manifest,
            CancellationTokenSource session, string manifestUrl = null,
            Action<UPilotReleaseManifest> validateManifest = null, Action validateBeforeActivation = null)
        {
            try
            {
                await DownloadLatestServerExeAsync(manifest, activateOnComplete, session.Token, manifestUrl,
                    validateManifest, validateBeforeActivation);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("RUNTIME", "[UPilot] MCP server exe background download failed: " + ex.Message, ex);
                UpdateState(state =>
                {
                    state.IsRunning = false;
                    state.ActiveSegmentRequests = 0;
                    state.ErrorMessage = ex.Message;
                    state.ErrorCode = PreparationFailureCode(ex);
                    state.Phase = "下载失败";
                    state.FinishedAt = EditorApplication.timeSinceStartup;
                });
            }
            finally { ReleaseDownloadSession(session); }
        }

        private async Task<UPilotPreparedServerDownload> DownloadLatestServerExeAsync(
            UPilotReleaseManifest manifest,
            bool activateOnComplete,
            CancellationToken token, string manifestUrl = null,
            Action<UPilotReleaseManifest> validateManifest = null, Action validateBeforeActivation = null)
        {
            string activeTmpPath = null;
            string finalPath = null;
            string workerPath = null;
            string expectedSha256 = "";
            string manifestVersion = "";
            var preserveVerifiedDownload = false;
            UPilotServerPreparationException cleanupFailure = null;
            try
            {
                var githubContext = UPilotGitHubConfiguration.Capture();
                manifest ??= await FetchReleaseManifestAsync(manifestUrl ?? ResolveManifestUrl(), token, githubContext);
                validateManifest?.Invoke(manifest);
                var download = PickCurrentPlatformDownload(manifest);
                if (download == null)
                    throw new UPilotServerPreparationException("server_manifest_invalid", $"没有找到适用于 {CurrentPlatformDisplayName} 的服务。");
                if (!TryValidateManagedServerDownload(manifest, download, out var validationError))
                    throw new UPilotServerPreparationException("server_manifest_invalid", validationError);

                manifestVersion = manifest.ServerVersion;
                expectedSha256 = download.Sha256;
                var fileName = download.FileName;
                if (!TryGetManagedServerPath(manifestVersion, fileName, out finalPath, out var pathError))
                    throw new UPilotDownloadUserActionException(pathError);
                var versionDir = Path.GetDirectoryName(finalPath);
                await Task.Run(() => Directory.CreateDirectory(versionDir), token);

                UpdateState(state =>
                {
                    state.Version = manifest.ServerVersion;
                    state.DownloadUrl = download.Url;
                    state.Sha256 = download.Sha256;
                    state.TotalBytes = download.SizeBytes;
                    state.PlatformDisplayName = CurrentPlatformDisplayName;
                    state.Phase = "正在下载安装";
                });

                var tmpPath = finalPath + ".download";
                activeTmpPath = tmpPath;
                await Task.Run(async () =>
                {
                    using var installLock = await AcquireInstallLockAsync(finalPath + ".install.lock", token);
                    try
                    {
                        var alreadyReady = InspectDistributionFile(finalPath, download.SizeBytes, expectedSha256, token,
                            out var existingFailure);
                        if (!alreadyReady && existingFailure.Code != "server_distribution_missing")
                        {
                            var warning = "已下载的 MCP 服务文件大小或 SHA256 不匹配，正在删除或隔离后重新下载。" +
                                          $"\nPath={finalPath}\n" + existingFailure.Message;
                            Logger.LogError("RUNTIME", "[UPilot] " + warning);
                            UpdateState(state =>
                            {
                                state.WarningMessage = warning;
                                state.ActualSha256 = existingFailure.ActualSha256;
                            });
                            if (!CleanupOrQuarantineFailedTarget(finalPath, token, out var quarantinePath))
                                throw new UPilotServerPreparationException("server_distribution_replacement_blocked",
                                    "无法删除或隔离校验不匹配的 MCP 服务文件。请处理文件占用或权限后重试。" +
                                    $"\nPath={finalPath}\nQuarantine={quarantinePath}", finalPath);
                        }

                        var reusableDownload = !alreadyReady && IsVerifiedDistributionFileReady(tmpPath, download.SizeBytes, expectedSha256, token);
                        if (!alreadyReady)
                        {
                            if (!reusableDownload)
                            {
                                await RetryFileOperationAsync(
                                    () => CleanupDownloadFiles(tmpPath),
                                    "清理旧的服务下载文件",
                                    token,
                                    updateProgress: false);

                                var totalBytes = download.SizeBytes;
                                EnsureSufficientDiskSpace(versionDir, totalBytes, includeWorkingCopy: true);
                                await DownloadWithRangeProbeLogAsync(download.Url, tmpPath, totalBytes,
                                    expectedSha256, fileName, token, githubContext);
                                preserveVerifiedDownload = true;
                            }
                            else
                            {
                                preserveVerifiedDownload = true;
                                UpdateState(state =>
                                {
                                    state.BytesReceived = state.TotalBytes;
                                    state.CompletedSegments = state.SegmentCount;
                                    state.Phase = "正在恢复已下载文件";
                                });
                            }

                            await ReplaceVerifiedDownloadAsync(tmpPath, finalPath, expectedSha256, token);
                            preserveVerifiedDownload = false;
                        }
                        else
                        {
                            UpdateState(state =>
                            {
                                state.BytesReceived = state.TotalBytes;
                                state.CompletedSegments = state.SegmentCount;
                                state.Phase = activateOnComplete ? "正在启用服务" : "服务文件已准备";
                            });
                        }

                        // Prepare dependencies before the update reaches its existing Stop phase.
                        // The configured/downloaded path remains the original single-file distribution.
                        // Never execute the preparation helper based only on filename/version or a past hash.
                        workerPath = PrepareVerifiedManagedDistribution(finalPath, download.SizeBytes, expectedSha256,
                            MonotonicProbeBudget.FromUtcDeadline(0, 30000), token,
                            expectedManifest: manifest, expectedDownload: download);
                    }
                    finally
                    {
                        // Keep artifact cleanup inside the same installation lock. A different Editor
                        // may start its own download as soon as this lock is released.
                        cleanupFailure = await CleanupManagedDownloadArtifactsAsync(activeTmpPath, finalPath, manifestVersion,
                            expectedSha256, preserveVerifiedDownload, token);
                    }
                }, token);
                if (cleanupFailure != null) throw cleanupFailure;
                token.ThrowIfCancellationRequested();
                Logger.Log("RUNTIME", "[UPilot] 独立服务准备完成。\nDistribution=" + finalPath + "\nWorker=" + workerPath);
                if (activateOnComplete)
                {
                    validateBeforeActivation?.Invoke();
                    UpdateState(state => state.Phase = "正在保存配置…");
                    SetStandaloneExeRuntime(finalPath, manifest.ServerVersion);
                }

                UpdateState(state =>
                {
                    state.IsRunning = false;
                    state.IsComplete = true;
                    state.Outcome = "success";
                    state.ActualSha256 = expectedSha256;
                    state.ActiveSegmentRequests = 0;
                    state.Phase = activateOnComplete ? "安装完成" : "服务文件已准备";
                    state.TargetPath = finalPath;
                    state.WorkerPath = workerPath;
                    state.BytesReceived = state.TotalBytes;
                    state.CompletedSegments = state.SegmentCount;
                    state.FinishedAt = EditorApplication.timeSinceStartup;
                });

                return new UPilotPreparedServerDownload
                {
                    Version = manifest.ServerVersion,
                    TargetPath = finalPath,
                    WorkerPath = workerPath,
                    Sha256 = expectedSha256,
                    PlatformDisplayName = CurrentPlatformDisplayName,
                };
            }
            catch (OperationCanceledException)
            {
                UpdateState(state =>
                {
                    state.IsRunning = false;
                    state.IsCancelled = true;
                    state.Outcome = "cancelled";
                    state.ActiveSegmentRequests = 0;
                    state.Phase = "已取消";
                    state.FinishedAt = EditorApplication.timeSinceStartup;
                });
                throw;
            }
            catch (Exception ex)
            {
                Exception reportedException = ex;
                if (IsDiskFullException(ex))
                {
                    reportedException = new UPilotDownloadUserActionException(
                        "磁盘空间不足，MCP 服务下载或合并未完成。请释放磁盘空间后重新更新。",
                        ex);
                }
                else if (ex is UnauthorizedAccessException)
                {
                    reportedException = new UPilotDownloadUserActionException(
                        "没有权限写入 MCP 服务目录。请检查目录权限或安全软件设置后重新更新。",
                        ex);
                }
                else if (ex is DirectoryNotFoundException || ex is PathTooLongException || ex is NotSupportedException)
                {
                    reportedException = new UPilotDownloadUserActionException(
                        "MCP 服务目标路径不可用。请检查路径和磁盘状态后重新更新。",
                        ex);
                }
                ReportManagedServerInstallFailure(
                    "安装自动管理 MCP 服务",
                    manifestVersion,
                    activeTmpPath,
                    finalPath,
                    expectedSha256,
                    (reportedException as UPilotServerPreparationException)?.ActualSha256 ?? "",
                    reportedException);
                UpdateState(state =>
                {
                    state.IsRunning = false;
                    state.ActiveSegmentRequests = 0;
                    state.ErrorMessage = reportedException.Message;
                    state.ErrorCode = PreparationFailureCode(reportedException);
                    state.Outcome = "failed";
                    state.Phase = "下载失败";
                    state.FinishedAt = EditorApplication.timeSinceStartup;
                });
                throw reportedException;
            }
        }

        private static async Task<UPilotServerPreparationException> CleanupManagedDownloadArtifactsAsync(string temporaryPath, string finalPath,
            string version, string expectedSha256, bool preserveVerifiedDownload, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(temporaryPath) || token.IsCancellationRequested) return null;
            var preserve = preserveVerifiedDownload && File.Exists(temporaryPath);
            if (preserve)
                Logger.ReportWarning("RUNTIME", "[UPilot] 已保留通过 SHA256 校验的下载文件，后续更新可直接复用。\nPath=" + temporaryPath);
            var operation = preserve ? "清理服务下载分片文件" : "清理服务下载临时文件";
            var succeeded = false;
            try
            {
                succeeded = await RetryFileOperationAsync(
                    () => { if (preserve) CleanupSegmentFiles(temporaryPath); else CleanupDownloadFiles(temporaryPath); },
                    operation, token, throwOnFailure: false, updateProgress: false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
            if (!succeeded)
            {
                var failure = new UPilotServerPreparationException("server_install_cleanup_failed",
                    $"{operation}失败。Version={version}；Temporary={temporaryPath}；ExpectedSha256={expectedSha256}", finalPath);
                // Worker-side reporting stays thread-safe. The caller reports the terminal task
                // and schedules any Editor dialog only after returning to its captured main thread.
                Logger.LogError("RUNTIME", "[UPilot] " + failure);
                return failure;
            }
            return null;
        }

        private static bool TryValidateManagedServerDownload(
            UPilotReleaseManifest manifest,
            UPilotServerDownloadInfo download,
            out string error)
        {
            error = "";
            if (manifest == null || string.IsNullOrWhiteSpace(manifest.ServerVersion))
                error = "发布清单缺少 Server 版本。";
            else if (download == null)
                error = "发布清单缺少当前平台的 Server 下载项。";
            else if (!Uri.TryCreate(download.Url, UriKind.Absolute, out var url) ||
                     !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                error = "发布清单中的 Server 下载地址必须是 HTTPS 绝对地址。";
            else if (download.SizeBytes <= 0)
                error = "发布清单中的 Server 文件大小必须大于零。";
            else if (!Regex.IsMatch(download.Sha256 ?? "", "\\A[0-9a-fA-F]{64}\\z"))
                error = "发布清单缺少或包含无效的 Server SHA256，已拒绝自动安装。";
            else if (!TryGetManagedServerPath(manifest.ServerVersion, download.FileName, out _, out error))
                return false;

            return string.IsNullOrEmpty(error);
        }

        private static async Task<IDisposable> AcquireInstallLockAsync(string lockPath, CancellationToken token,
            bool sharedPython = false, int timeoutMs = InstallLockTimeoutMs)
        {
            var stopwatch = Stopwatch.StartNew();
            Exception lastError = null;
            while (stopwatch.ElapsedMilliseconds < timeoutMs)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    try
                    {
                        if (!sharedPython || PythonVirtualEnvironment.TryLockForPythonInstall(stream)) return stream;
                    }
                    catch { stream.Dispose(); throw; }
                    stream.Dispose();
                    lastError = new IOException("另一个 Editor 正在使用 Python 安装锁。");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    lastError = ex;
                }
                await Task.Delay(InstallLockRetryDelayMs, token);
            }

            throw new UPilotServerPreparationException("server_install_locked",
                "等待共享 MCP 服务安装锁超时，请关闭可能正在更新同版本服务的 Unity 工程后重试。" +
                "\nLock=" + lockPath,
                lockPath, lastError);
        }

        private static string TryComputeSha256(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return "";
            try
            {
                return ComputeSha256(path);
            }
            catch (Exception ex)
            {
                Logger.ReportWarning("RUNTIME", "[UPilot] 无法读取 MCP 服务文件 SHA256。\nPath=" + path + "\nException=" + ex);
                return "";
            }
        }

        private static void ReportManagedServerInstallFailure(
            string operation,
            string version,
            string sourcePath,
            string targetPath,
            string expectedSha256,
            string actualSha256,
            Exception exception)
        {
            lock (Instance._stateLock)
                Instance._lastManagedInstallFailurePath = targetPath ?? "";
            var message = "[UPilot] 自动管理 MCP 服务失败" +
                          $"\nOperation={operation}" +
                          $"\nVersion={version}" +
                          $"\nSource={sourcePath}" +
                          $"\nTarget={targetPath}" +
                          $"\nExpectedSha256={expectedSha256}" +
                          $"\nActualSha256={actualSha256}";
            Logger.ReportFailure("RUNTIME", message, exception);
            Instance.UpdateState(state =>
            {
                state.ErrorMessage = exception?.Message ?? operation + "失败";
                state.ErrorCode = PreparationFailureCode(exception);
            });
            ScheduleDownloadErrorDialog((exception?.Message ?? operation + "失败") +
                                        (string.IsNullOrWhiteSpace(targetPath) ? "" : "\n\n目标文件：" + targetPath));
        }

        private static bool IsVerifiedServerFileReady(string path, string expectedSha256)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;
            if (!Regex.IsMatch(expectedSha256 ?? "", "\\A[0-9a-fA-F]{64}\\z"))
                return false;
            try
            {
                var actual = ComputeSha256(path);
                return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                LogRuntimeProbeErrorOnce(ref _verifiedServerHashErrorLogged, "校验已下载 MCP 服务文件失败", ex);
                return false;
            }
        }

        // Called on an installation worker. Missing/corrupt bytes are repairable; access/IO
        // failures remain failures rather than permission to remove an unreadable target.
        internal static bool IsVerifiedDistributionFileReady(string path, long expectedBytes,
            string expectedSha256, CancellationToken token = default) =>
            InspectDistributionFile(path, expectedBytes, expectedSha256, token, out _);

        private static bool InspectDistributionFile(string path, long expectedBytes, string expectedSha256,
            CancellationToken token, out UPilotServerPreparationException failure)
        {
            failure = null;
            try
            {
                VerifyManagedDistributionFile(path, expectedBytes, expectedSha256,
                    MonotonicProbeBudget.FromUtcDeadline(0, 300000), token);
                return true;
            }
            catch (UPilotServerPreparationException error) when (error.Code == "server_distribution_missing" ||
                error.Code == "server_distribution_size_mismatch" || error.Code == "server_distribution_sha256_mismatch")
            {
                failure = error;
                return false;
            }
        }

        internal static void VerifyManagedDistributionFile(string path, long expectedBytes, string expectedSha256,
            MonotonicProbeBudget budget, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            budget.ThrowIfExpired("Server 发行文件验证的原期限已到。");
            if (expectedBytes <= 0 || !Regex.IsMatch(expectedSha256 ?? "", "\\A[0-9a-fA-F]{64}\\z"))
                throw new UPilotServerPreparationException("server_manifest_invalid", "发布清单缺少有效的文件大小或 SHA256。", path);
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length != expectedBytes)
                    throw new UPilotServerPreparationException("server_distribution_size_mismatch",
                        $"Server 发行文件大小不匹配：Expected={expectedBytes}，Actual={stream.Length}。", path,
                        expectedSha256: expectedSha256);
                using var hash = SHA256.Create();
                var buffer = new byte[65536];
                int count;
                while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    budget.ThrowIfExpired("Server 发行文件验证超过原期限。");
                    hash.TransformBlock(buffer, 0, count, buffer, 0);
                }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                var actual = BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new UPilotServerPreparationException("server_distribution_sha256_mismatch",
                        $"Server 发行文件 SHA256 不匹配。Expected={expectedSha256}，Actual={actual}", path,
                        expectedSha256: expectedSha256, actualSha256: actual);
                token.ThrowIfCancellationRequested();
                budget.ThrowIfExpired("Server 发行文件验证超过原期限。");
            }
            catch (FileNotFoundException error)
            {
                throw new UPilotServerPreparationException("server_distribution_missing", "Server 发行文件不存在。", path, error);
            }
            catch (DirectoryNotFoundException error)
            {
                throw new UPilotServerPreparationException("server_distribution_missing", "Server 发行文件目录不存在。", path, error);
            }
        }

        internal static string PrepareVerifiedManagedDistribution(string path, long expectedBytes,
            string expectedSha256, MonotonicProbeBudget budget, CancellationToken token = default,
            Func<string, MonotonicProbeBudget, CancellationToken, string> prepare = null,
            UPilotReleaseManifest expectedManifest = null, UPilotServerDownloadInfo expectedDownload = null)
        {
            VerifyManagedDistributionFile(path, expectedBytes, expectedSha256, budget, token);
            if ((expectedManifest == null) != (expectedDownload == null))
                throw new ArgumentException("Expected manifest and download must be supplied together.");
            if (expectedManifest != null && NormalizeDownloadPlatform(expectedDownload.Platform) == "macos")
            {
                ValidateDownloadTargets(expectedManifest);
                var metadata = UPilotMacServerBundle.ReadMetadata(path, budget, token);
                if (metadata.archiveSha256 != expectedSha256.ToLowerInvariant() ||
                    metadata.platform != "macos" || metadata.architecture != NormalizeDownloadArchitecture(expectedDownload.Architecture) ||
                    metadata.serverVersion != expectedManifest.ServerVersion || metadata.upmVersion != expectedManifest.UpmVersion ||
                    metadata.channel != expectedManifest.Channel || metadata.commitSha != expectedManifest.CommitSha ||
                    metadata.protocolVersion != expectedManifest.ProtocolVersion || metadata.minOsVersion != expectedDownload.MinOsVersion)
                    throw new InvalidDataException("macOS bundle identity does not match the verified release manifest.");
                return prepare != null ? prepare(path, budget, token) : UPilotMacServerBundle.Prepare(path, budget, token,
                    new UPilotMacServerBundle.Options { ExpectedArchiveSha256 = expectedSha256.ToLowerInvariant() });
            }
            return prepare != null ? prepare(path, budget, token) : UPilotServerBundle.Prepare(path, budget, token);
        }

        internal static string PreparationFailureCode(Exception error)
        {
            if (error is UPilotServerPreparationException preparation) return preparation.Code;
            if (error?.Data["UPilotPreparationErrorCode"] is string verificationCode) return verificationCode;
            if (error is UnauthorizedAccessException) return "server_file_access_denied";
            if (error is TimeoutException) return "server_preparation_timeout";
            if (error is OperationCanceledException) return "server_preparation_cancelled";
            if (IsDiskFullException(error)) return "server_disk_full";
            if (error is IOException io && ((io.HResult & 0xffff) == 32 || (io.HResult & 0xffff) == 33))
                return "server_file_locked";
            if (error?.InnerException != null)
            {
                var innerCode = PreparationFailureCode(error.InnerException);
                if (innerCode != "server_preparation_failed") return innerCode;
            }
            return "server_preparation_failed";
        }

        private static void CleanupDownloadFiles(string targetPath)
        {
            if (File.Exists(targetPath))
                File.Delete(targetPath);
            CleanupSegmentFiles(targetPath);
        }

        private static void CleanupSegmentFiles(string targetPath)
        {
            UPilotDownloadHelper.CleanupSegmentFiles(targetPath);
        }

        private static bool CleanupOrQuarantineFailedTarget(
            string targetPath,
            CancellationToken token,
            out string quarantinePath)
        {
            quarantinePath = "";
            if (!File.Exists(targetPath))
                return true;

            try
            {
                File.Delete(targetPath);
                Logger.ReportWarning("RUNTIME", "[UPilot] 已删除不完整的 MCP 服务目标文件。\nTarget=" + targetPath);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                LogFileOperationFailure("Delete failed target", 0, ex, null, targetPath, IsDiskFullException(ex));
            }

            token.ThrowIfCancellationRequested();
            quarantinePath = targetPath + ".failed-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            try
            {
                File.Move(targetPath, quarantinePath);
                Logger.ReportWarning("RUNTIME", "[UPilot] 无法删除不完整目标文件，已将其隔离。" +
                                 $"\nTarget={targetPath}\nQuarantine={quarantinePath}");
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                LogFileOperationFailure("Quarantine failed target", 0, ex, targetPath, quarantinePath, false);
                Logger.ReportFailure("RUNTIME", "[UPilot] 删除和隔离不完整目标文件均失败，已停止更新。" +
                               $"\nTarget={targetPath}", ex);
                return false;
            }
        }

        private static void EnsureSufficientDiskSpace(
            string directoryPath,
            long expectedBytes,
            bool includeWorkingCopy)
        {
            if (expectedBytes <= 0 || string.IsNullOrWhiteSpace(directoryPath))
                return;

            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(directoryPath));
                if (string.IsNullOrWhiteSpace(root))
                    return;

                var drive = new DriveInfo(root);
                var multiplier = includeWorkingCopy ? 2L : 1L;
                var payloadBytes = expectedBytes > (long.MaxValue - DiskSpaceSafetyMarginBytes) / multiplier
                    ? long.MaxValue
                    : expectedBytes * multiplier;
                var requiredBytes = payloadBytes == long.MaxValue
                    ? long.MaxValue
                    : payloadBytes + DiskSpaceSafetyMarginBytes;
                if (drive.AvailableFreeSpace >= requiredBytes)
                    return;

                var message =
                    $"磁盘空间不足，MCP 服务更新至少需要 {FormatFileSize(requiredBytes)} 可用空间，" +
                    $"当前仅剩 {FormatFileSize(drive.AvailableFreeSpace)}。请释放磁盘空间后重新更新。";
                Logger.LogError("RUNTIME", "[UPilot] " + message + $"\nDirectory={directoryPath}");
                throw new UPilotServerPreparationException("server_disk_full", message, directoryPath);
            }
            catch (UPilotServerPreparationException) { throw; }
            catch (UPilotDownloadUserActionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.ReportWarning("RUNTIME", "[UPilot] 无法预检查 MCP 服务下载磁盘空间，将继续并依赖写入错误检测。" +
                                 $"\nDirectory={directoryPath}\nException={ex}");
            }
        }

        private static bool IsDiskFullException(Exception ex)
        {
            if (!(ex is IOException))
                return false;
            var errorCode = ex.HResult & 0xFFFF;
            return errorCode == 0x27 || errorCode == 0x70;
        }

        private static void LogFileOperationFailure(
            string operation,
            int attempt,
            Exception ex,
            string sourcePath,
            string targetPath,
            bool hardError)
        {
            var message =
                $"[UPilot] 文件操作失败。\nOperation={operation}" +
                $"\nAttempt={attempt + 1}/{FileOperationRetryCount + 1}" +
                (string.IsNullOrWhiteSpace(sourcePath) ? "" : "\nSource=" + sourcePath) +
                (string.IsNullOrWhiteSpace(targetPath) ? "" : "\nTarget=" + targetPath) +
                $"\nException={ex.GetType().Name}" +
                $"\nHResult=0x{ex.HResult:X8}" +
                $"\nMessage={ex.Message}";
            if (hardError)
                Logger.ReportFailure("RUNTIME", message, ex);
            else
                Logger.ReportWarning("RUNTIME", message);
        }

        private static string FormatFileSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024)
                return (bytes / (1024d * 1024 * 1024)).ToString("0.##") + " GB";
            if (bytes >= 1024L * 1024)
                return (bytes / (1024d * 1024)).ToString("0.##") + " MB";
            return (bytes / 1024d).ToString("0.##") + " KB";
        }

        private static void ScheduleDownloadErrorDialog(string message)
        {
            if (RepairOwnsFailureDialog) return;
            if (_downloadErrorDialogPending)
                return;

            _downloadErrorDialogPending = true;
            EditorApplication.delayCall += () =>
            {
                _downloadErrorDialogPending = false;
                EditorUtility.DisplayDialog(
                    "UPilot 更新失败",
                    message + "\n\n请检查磁盘空间、目录权限和文件占用情况后重新更新。",
                    "确定");
            };
        }

        private static async Task<bool> ReplaceVerifiedDownloadAsync(
            string verifiedPath,
            string finalPath,
            string expectedSha256,
            CancellationToken token = default)
        {
            var moved = await RetryFileOperationAsync(
                () => ReplaceVerifiedDownload(verifiedPath, finalPath),
                "移动已验证的 MCP 服务文件",
                token,
                throwOnFailure: false,
                sourcePath: verifiedPath,
                targetPath: finalPath);
            if (moved)
                return true;

            const string fallbackWarning = "服务文件持续被系统占用，正在使用兼容复制方式完成更新。";
            Instance.UpdateState(state =>
            {
                state.Phase = "正在使用兼容复制方式";
                state.WarningMessage = fallbackWarning;
            });
            Logger.ReportWarning("RUNTIME", "[UPilot] Move 重试已耗尽，正在使用兼容复制方式完成更新。" +
                             $"\nSource={verifiedPath}\nTarget={finalPath}");

            await CopyVerifiedDownloadWithRetryAsync(verifiedPath, finalPath, expectedSha256, token);
            Instance.UpdateState(state =>
            {
                state.Phase = "兼容复制已完成";
                state.WarningMessage = "服务文件已通过兼容复制方式安装，并完成完整性校验。";
            });
            return true;
        }

        private static async Task CopyVerifiedDownloadWithRetryAsync(
            string verifiedPath,
            string finalPath,
            string expectedSha256,
            CancellationToken token = default)
        {
            Exception lastError = null;
            for (var attempt = 0; attempt <= FileOperationRetryCount; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (File.Exists(finalPath) &&
                        !CleanupOrQuarantineFailedTarget(finalPath, token, out _))
                    {
                        throw new UPilotDownloadUserActionException(
                            "无法删除或隔离不完整的 MCP 服务文件。请关闭占用该文件的程序后重新更新。");
                    }

                    EnsureSufficientDiskSpace(
                        Path.GetDirectoryName(finalPath),
                        new FileInfo(verifiedPath).Length,
                        includeWorkingCopy: false);
                    Instance.UpdateState(state => state.Phase = "正在复制服务文件");
                    File.Copy(verifiedPath, finalPath, overwrite: false);

                    Instance.UpdateState(state => state.Phase = "正在校验复制文件");
                    var actualSha256 = await ComputeSha256WithRetryAsync(finalPath, token);
                    if (!string.IsNullOrWhiteSpace(expectedSha256) &&
                        !string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"复制后的文件 SHA256 不一致：期望 {expectedSha256}，实际 {actualSha256}");
                    }

                    Logger.ReportWarning("RUNTIME", "[UPilot] MCP 服务文件已通过兼容复制方式安装并完成 SHA256 校验。" +
                                     $"\nSource={verifiedPath}\nTarget={finalPath}");
                    return;
                }
                catch (UPilotDownloadUserActionException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    lastError = ex;
                    var hardError = IsDiskFullException(ex);
                    LogFileOperationFailure("Copy", attempt, ex, verifiedPath, finalPath, hardError);
                    if (File.Exists(finalPath) &&
                        !CleanupOrQuarantineFailedTarget(finalPath, token, out _))
                    {
                        throw new UPilotDownloadUserActionException(
                            "复制失败后无法删除或隔离不完整的 MCP 服务文件。请关闭占用该文件的程序后重新更新。",
                            ex);
                    }

                    if (hardError)
                    {
                        throw new UPilotDownloadUserActionException(
                            "磁盘空间不足，无法复制 MCP 服务文件。请释放磁盘空间后重新更新。",
                            ex);
                    }

                    if (attempt >= FileOperationRetryCount)
                        break;

                    var delayMs = FileOperationRetryDelayMs * (attempt + 1);
                    var retryNumber = attempt + 1;
                    Instance.UpdateState(state =>
                        state.Phase = $"复制失败，{delayMs / 1000} 秒后重试（{retryNumber}/{FileOperationRetryCount}）");
                    Logger.ReportWarning("RUNTIME",
                        $"[UPilot] Copy 失败，已清理或隔离不完整目标文件，{delayMs / 1000} 秒后进行第 {retryNumber}/{FileOperationRetryCount} 次重试。" +
                        $"\nSource={verifiedPath}\nTarget={finalPath}");
                    await Task.Delay(delayMs, token);
                }
            }

            throw new UPilotDownloadUserActionException(
                "兼容复制重试仍然失败。请检查磁盘空间、目录权限及文件占用情况后重新更新。",
                lastError);
        }

        private static async Task<string> ComputeSha256WithRetryAsync(
            string path,
            CancellationToken token)
        {
            Exception lastError = null;
            for (var attempt = 0; attempt <= FileOperationRetryCount; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    return ComputeSha256(path);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    lastError = ex;
                    LogFileOperationFailure("Verify copied file", attempt, ex, path, null, false);
                    if (attempt >= FileOperationRetryCount)
                        break;

                    var delayMs = FileOperationRetryDelayMs * (attempt + 1);
                    var retryNumber = attempt + 1;
                    Instance.UpdateState(state =>
                        state.Phase = $"校验文件暂时被占用，{delayMs / 1000} 秒后重试（{retryNumber}/{FileOperationRetryCount}）");
                    Logger.ReportWarning("RUNTIME",
                        $"[UPilot] 复制文件校验暂时失败，{delayMs / 1000} 秒后进行第 {retryNumber}/{FileOperationRetryCount} 次重试。" +
                        $"\nPath={path}");
                    await Task.Delay(delayMs, token);
                }
            }

            throw new UPilotDownloadUserActionException(
                "无法读取复制后的 MCP 服务文件进行完整性校验。请关闭占用该文件的程序后重新更新。",
                lastError);
        }

        private static async Task<bool> RetryFileOperationAsync(
            Action operation,
            string description,
            CancellationToken token,
            bool throwOnFailure = true,
            string sourcePath = null,
            string targetPath = null,
            bool updateProgress = true)
        {
            Exception lastError = null;
            for (var attempt = 0; attempt <= FileOperationRetryCount; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    operation();
                    return true;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    lastError = ex;
                    var hardError = IsDiskFullException(ex);
                    LogFileOperationFailure(description, attempt, ex, sourcePath, targetPath, hardError);
                    if (hardError)
                    {
                        throw new UPilotDownloadUserActionException(
                            "磁盘空间不足，无法完成 MCP 服务更新。请释放磁盘空间后重新更新。",
                            ex);
                    }

                    if (attempt < FileOperationRetryCount)
                    {
                        var delayMs = FileOperationRetryDelayMs * (attempt + 1);
                        var retryNumber = attempt + 1;
                        if (updateProgress)
                        {
                            Instance.UpdateState(state =>
                                state.Phase = $"{description}失败，{delayMs / 1000} 秒后重试（{retryNumber}/{FileOperationRetryCount}）");
                        }
                        Logger.ReportWarning("RUNTIME",
                            $"[UPilot] {description}失败，{delayMs / 1000} 秒后进行第 {retryNumber}/{FileOperationRetryCount} 次重试。");
                        await Task.Delay(delayMs, token);
                        continue;
                    }
                }
            }

            if (throwOnFailure)
                throw new UPilotDownloadUserActionException(description + "失败：" + lastError?.Message, lastError);

            Logger.ReportWarning("RUNTIME", "[UPilot] " + description + "重试已耗尽：" + lastError?.Message);
            return false;
        }

        private static void ReplaceVerifiedDownload(string verifiedPath, string finalPath)
        {
            if (!File.Exists(finalPath))
            {
                File.Move(verifiedPath, finalPath);
                return;
            }

            var backupPath = finalPath + ".backup";
            if (File.Exists(backupPath))
                File.Delete(backupPath);
            File.Move(finalPath, backupPath);
            try
            {
                File.Move(verifiedPath, finalPath);
                File.Delete(backupPath);
            }
            catch
            {
                if (File.Exists(finalPath))
                    File.Delete(finalPath);
                if (File.Exists(backupPath))
                    File.Move(backupPath, finalPath);
                throw;
            }
        }

        public static string ComputeSha256(string path)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            var hash = sha.ComputeHash(stream);
            var sb = new StringBuilder(hash.Length * 2);
            foreach (var b in hash)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public static string ReadJsonString(string json, string key)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key))
                return "";
            var match = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"([^\"]*)\"");
            return match.Success ? Regex.Unescape(match.Groups[1].Value) : "";
        }

        internal static UPilotReleaseManifest ParseAuthenticatedManifest(string json)
        {
            try
            {
                var manifest = ParseManifest(json);
                // Release/asset metadata is JSON too, but is never an UPilot release manifest.
                if (string.IsNullOrWhiteSpace(manifest.UpmVersion) ||
                    string.IsNullOrWhiteSpace(manifest.ServerVersion) ||
                    string.IsNullOrWhiteSpace(manifest.ProtocolVersion) ||
                    string.IsNullOrWhiteSpace(manifest.Channel))
                    throw new UPilotGitHubRequestException("GitHub 更新清单缺少 UPilot 版本、协议或渠道信息，请确认发布资产是否完整。", false);
                return manifest;
            }
            catch (UPilotGitHubRequestException) { throw; }
            catch (Exception ex)
            {
                throw new UPilotGitHubRequestException("GitHub 更新清单格式无效，请确认发布资产是否完整。", false, ex);
            }
        }

        private static UPilotReleaseManifest ParseManifest(string json)
        {
            if (string.IsNullOrWhiteSpace(json) || json.Length > 1048576)
                throw new InvalidDataException("Release manifest is empty or too large.");
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json),
                new XmlDictionaryReaderQuotas { MaxDepth = 32, MaxStringContentLength = 1048576,
                    MaxArrayLength = 1048576, MaxBytesPerRead = 4096, MaxNameTableCharCount = 16384 });
            var root = XElement.Load(reader);
            if (reader.Read()) throw new InvalidDataException("Release manifest has trailing JSON content.");
            void Object(XElement value)
            {
                if ((string)value.Attribute("type") != "object" ||
                    value.Elements().GroupBy(x => x.Name).Any(group => group.Count() != 1))
                    throw new InvalidDataException("Release manifest requires objects with unique properties.");
            }
            string String(XElement value, string key)
            {
                var field = value.Element(key);
                if (field == null) return "";
                if ((string)field.Attribute("type") != "string")
                    throw new InvalidDataException("Release manifest field must be a string: " + key);
                return field.Value;
            }
            long Number(XElement value, string key)
            {
                var field = value.Element(key);
                if (field == null) return 0;
                if ((string)field.Attribute("type") != "number" ||
                    !long.TryParse(field.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                    throw new InvalidDataException("Release manifest field must be a nonnegative integer: " + key);
                return number;
            }
            Object(root);
            var manifest = new UPilotReleaseManifest {
                UpmVersion = String(root, "upmVersion"), ServerVersion = String(root, "serverVersion"),
                ProtocolVersion = String(root, "protocolVersion"), Channel = String(root, "channel"),
                CommitSha = String(root, "commitSha"),
                UpilotUpdateProtocolVersion = checked((int)Number(root, "upilotUpdateProtocolVersion")),
                MinCompatibleUpm = String(root, "minCompatibleUpm"),
                MinCompatibleServer = String(root, "minCompatibleServer"),
                PythonRequirementsSha256 = String(root, "pythonRequirementsSha256"),
                PythonRequirementsBytes = Number(root, "pythonRequirementsBytes"),
            };
            var downloads = root.Element("downloads");
            if (downloads != null)
            {
                if ((string)downloads.Attribute("type") != "array")
                    throw new InvalidDataException("Release manifest downloads must be an array.");
                foreach (var item in downloads.Elements())
                {
                    Object(item);
                    manifest.Downloads.Add(new UPilotServerDownloadInfo {
                        Platform = String(item, "platform"), Architecture = String(item, "architecture"),
                        Format = String(item, "format"), MinOsVersion = String(item, "minOsVersion"),
                        Url = String(item, "url"), Sha256 = String(item, "sha256"),
                        FileName = String(item, "fileName"), SizeBytes = Number(item, "sizeBytes"),
                    });
                }
            }
            ValidateDownloadTargets(manifest);
            return manifest;
        }

        internal static bool SupportsStandaloneOnCurrentPlatform =>
            SupportsStandalone(GetCurrentPlatformKey(), GetCurrentArchitectureKey());

        internal static bool SupportsStandalone(string platform, string architecture) =>
            platform == "windows" && architecture == "x64" ||
            platform == "macos" && (architecture == "x64" || architecture == "arm64");

        internal static UPilotServerDownloadInfo PickCurrentPlatformDownload(UPilotReleaseManifest manifest)
            => PickDownloadForPlatform(manifest, GetCurrentPlatformKey(), GetCurrentArchitectureKey());

        internal static UPilotServerDownloadInfo PickDownloadForPlatform(
            UPilotReleaseManifest manifest, string platform, string architecture)
        {
            if (manifest == null) return null;
            ValidateDownloadTargets(manifest);
            platform = NormalizeDownloadPlatform(platform);
            architecture = NormalizeDownloadArchitecture(architecture);
            return manifest.Downloads.FirstOrDefault(item =>
                NormalizeDownloadPlatform(item.Platform) == platform &&
                NormalizeDownloadArchitecture(item.Architecture) == architecture);
        }

        private static void ValidateDownloadTargets(UPilotReleaseManifest manifest)
        {
            var targets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in manifest.Downloads)
            {
                if (item == null) throw new InvalidDataException("Release manifest has a null download.");
                var platform = NormalizeDownloadPlatform(item.Platform);
                var architecture = NormalizeDownloadArchitecture(item.Architecture);
                if (!SupportsStandalone(platform, architecture))
                    throw new InvalidDataException("Unsupported Server distribution target: " + item.Platform + "/" + item.Architecture);
                if (!targets.Add(platform + "/" + architecture))
                    throw new InvalidDataException("Duplicate Server distribution target: " + platform + "/" + architecture);
                if (platform == "macos")
                {
                    if (item.Format != "zip-directory-v1" ||
                        !Version.TryParse(item.MinOsVersion, out var minimum) || minimum.Major < 15)
                        throw new InvalidDataException("macOS Server requires zip-directory-v1 and a supported minOsVersion.");
                }
                else if (!string.IsNullOrEmpty(item.Format) && item.Format != "windows-bundle-v1")
                    throw new InvalidDataException("Unsupported Windows Server distribution format: " + item.Format);
            }
        }

        private static string NormalizeDownloadPlatform(string value)
        {
            switch ((value ?? "").Trim().ToLowerInvariant())
            {
                case "win": case "windows": return "windows";
                case "mac": case "macos": case "osx": case "darwin": return "macos";
                default: return (value ?? "").Trim().ToLowerInvariant();
            }
        }

        private static string NormalizeDownloadArchitecture(string value)
        {
            switch ((value ?? "").Trim().ToLowerInvariant())
            {
                case "x64": case "amd64": case "x86_64": case "win64": return "x64";
                case "arm64": case "aarch64": case "applesilicon": return "arm64";
                default: return (value ?? "").Trim().ToLowerInvariant();
            }
        }

        private static string GetCurrentPlatformKey()
        {
#if UNITY_EDITOR_WIN
            return "windows";
#elif UNITY_EDITOR_OSX
            return "macos";
#elif UNITY_EDITOR_LINUX
            return "linux";
#else
            return "unknown";
#endif
        }

        private static string GetCurrentArchitectureKey()
        {
            switch (RuntimeInformation.ProcessArchitecture)
            {
                case Architecture.Arm64:
                    return "arm64";
                case Architecture.X86:
                    return "x86";
                case Architecture.Arm:
                    return "arm";
                case Architecture.X64:
                    return "x64";
                default:
                    return "unknown";
            }
        }

        private static string BuildPlatformDisplayName(string platform, string architecture)
        {
            var platformName = platform == "windows" ? "Windows" : platform == "macos" ? "macOS" : platform == "linux" ? "Linux" : "当前平台";
            var architectureName = architecture == "arm64" && platform == "macos"
                ? "Apple Silicon"
                : architecture == "x64" ? "x64" : architecture.ToUpperInvariant();
            return platformName + " " + architectureName;
        }

        private static string BuildDefaultServerFileName(string version)
        {
            var platform = GetCurrentPlatformKey();
            var architecture = GetCurrentArchitectureKey();
            var extension = platform == "windows" ? ".exe" : platform == "macos" ? ".zip" : "";
            return $"upilot-mcp-server-{version}-{platform}-{architecture}{extension}";
        }

        private static UPilotPythonProbeResult ProbePythonCandidate(string python, CancellationToken token, bool lockedBase)
        {
            var result = new UPilotPythonProbeResult { PythonPath = python };
            var version = RunDiscoveryProcess(python, "--version", 3000, token);
            var versionOutput = version.Output.Trim();
            result.VersionText = versionOutput;
            var match = Regex.Match(versionOutput, @"Python\s+(\d+)\.(\d+)");
            int major;
            int minor;
            if (version.TimedOut || version.ExitCode != 0 || !match.Success ||
                !int.TryParse(match.Groups[1].Value, out major) ||
                !int.TryParse(match.Groups[2].Value, out minor))
            {
                result.Message = $"无法识别 Python 版本：{versionOutput}";
                return result;
            }
            result.Major = major;
            result.Minor = minor;

            if (result.Major < 3 || result.Major == 3 && result.Minor < 11)
            {
                result.Message = $"Python 版本过低：{versionOutput}";
                return result;
            }
            // The shipped binary-only lock has macOS wheels for standard CPython 3.11–3.14.
            // Existing/manual runtime validation only requires the server APIs to import.
            if (lockedBase)
            {
                if (major != 3 || minor > 14) return result;
                var abi = RunDiscoveryProcess(python,
                    "-I -B -c \"import sys,sysconfig,venv,ensurepip,ssl; print(sys.implementation.name, int(bool(sysconfig.get_config_var('Py_GIL_DISABLED'))))\"",
                    5000, token);
                if (abi.TimedOut || abi.ExitCode != 0 || abi.Output.Trim() != "cpython 0") return result;
            }
            result.InterpreterUsable = true;

            const string script = "import importlib.util; mods=['mcp','websockets','yaml','PIL']; print('\\n'.join(f'{m}:{importlib.util.find_spec(m) is not None}' for m in mods))";
            var deps = RunDiscoveryProcess(python, "-B -c \"" + script.Replace("\"", "\\\"") + "\"", 5000, token);
            foreach (var raw in deps.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = raw.Split(':');
                if (parts.Length != 2)
                    continue;
                var ok = string.Equals(parts[1].Trim(), "True", StringComparison.OrdinalIgnoreCase);
                result.Dependencies[parts[0].Trim()] = ok;
            }

            var allDeps = !deps.TimedOut && deps.ExitCode == 0 && new[] { "mcp", "websockets", "yaml", "PIL" }
                .All(name => result.Dependencies.TryGetValue(name, out var available) && available);
            result.DependenciesComplete = allDeps;
            result.IsUsable = result.InterpreterUsable && result.DependenciesComplete;
            result.Message = allDeps
                ? "Python 环境可用。"
                : "Python 3.11+ 可用，但 MCP server 依赖不完整，将自动创建 venv 并安装依赖。";
            return result;
        }

        internal static IEnumerable<string> FindUvExecutables(string searchPath, string userHome, bool windows)
        {
            var directories = (searchPath ?? "").Split(Path.PathSeparator).AsEnumerable();
            if (!string.IsNullOrEmpty(userHome))
                directories = directories.Append(Path.Combine(userHome, ".local", "bin"));
            if (!windows) directories = directories.Concat(new[] { "/opt/homebrew/bin", "/usr/local/bin" });
            foreach (var directory in directories.Distinct(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            {
                var path = directory.Trim('"');
                if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0 || !Path.IsPathFullyQualified(path)) continue;
                var executable = Path.Combine(path, windows ? "uv.exe" : "uv");
                if (File.Exists(executable)) yield return executable;
            }
        }

        internal static string[] ReadUvPythonPaths(string json)
        {
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            var root = XElement.Load(reader);
            if ((string)root.Attribute("type") != "array" || reader.Read())
                throw new InvalidDataException("uv 的输出应为解释器数组。");
            return root.Elements("item").Select(item => item.Element("path"))
                .Where(path => (string)path?.Attribute("type") == "string" && !string.IsNullOrWhiteSpace(path.Value) &&
                    path.Value.IndexOf('\0') < 0 && Path.IsPathFullyQualified(path.Value))
                .Select(path => path.Value).ToArray();
        }

        private static ProcessRunResult RunDiscoveryProcess(string file, string args, int timeout, CancellationToken token)
        {
            var start = new ProcessStartInfo(file, args) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            return RunProcessWithResult(start, MonotonicProbeBudget.FromDeadline(MonotonicProbeBudget.NowMilliseconds + timeout), token);
        }

        internal static IEnumerable<string> FindUnixPythonCandidates(string searchPath, bool macOS, CancellationToken token)
        {
            IEnumerable<string> directories = (searchPath ?? "").Split(':');
            if (macOS)
            {
                // Finder and Unity Hub may only pass system directories in PATH.
                directories = directories.Concat(new[] { "/opt/homebrew/bin", "/usr/local/bin",
                    "/Library/Frameworks/Python.framework/Versions/Current/bin" });
            }
            foreach (var directory in directories.Distinct(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (!directory.StartsWith("/", StringComparison.Ordinal) || directory.IndexOf('\0') >= 0)
                    continue;
                yield return Path.Combine(directory, "python3");
                yield return Path.Combine(directory, "python");
                if (!Directory.Exists(directory)) continue;
                string[] versioned;
                try { versioned = Directory.GetFiles(directory, "python3.*", SearchOption.TopDirectoryOnly); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Logger.ReportFailure("SETUP", "无法枚举 Python 解释器目录：" + directory, ex, scope: "python-discovery");
                    continue;
                }
                foreach (var path in versioned.OrderBy(path => path, StringComparer.Ordinal))
                    if (Regex.IsMatch(Path.GetFileName(path), @"^python3\.[0-9]+$"))
                        yield return path;
            }
        }

        private static IEnumerable<string> FindExecutables(string name, CancellationToken token)
        {
            var result = new List<string>();
            try
            {
                var output = RunProcess("where", name, 2000, token);
                foreach (var raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var path = raw.Trim();
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                        result.Add(path);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (RuntimePreparationUnconfirmedException) { throw; }
            catch { }
            return result;
        }

        internal sealed class ProcessRunResult
        {
            public int ExitCode;
            public string Output = "";
            public string StandardOutput = "";
            public bool TimedOut;
        }

        // An installer/probe Task ending is not proof that its OS process has exited.
        internal sealed class RuntimePreparationUnconfirmedException : PythonPreparationUnconfirmedException
        {
            internal int ProcessId { get; }
            internal RuntimePreparationUnconfirmedException(int processId, Exception inner)
                : base("Python 准备命令结束结果未确认；保留原副作用，不能重放修复。pid=" + processId, inner)
            { ProcessId = processId; }
        }

        internal static ProcessRunResult RunProcessWithResult(string fileName, string arguments, int timeoutMs, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var budget = MonotonicProbeBudget.FromDeadline(MonotonicProbeBudget.NowMilliseconds + timeoutMs);
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (Path.IsPathRooted(fileName) &&
                (string.Equals(Path.GetFileName(fileName), "python.exe", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(Path.GetFileName(fileName), "python3.exe", StringComparison.OrdinalIgnoreCase)))
            {
                // Installation must also retain the venv while using one owned Windows
                // process, so cancellation cannot leave a redirected pip worker running.
                var command = new ServerLaunchSpec { projectPath = Directory.GetCurrentDirectory(),
                    environmentKeys = Array.Empty<string>(), environmentValues = Array.Empty<string>() };
                PythonLaunchProbe.Configure(command, fileName, Path.DirectorySeparatorChar == '\\', budget,
                    checkDependencies: false, timeoutMs: 5000);
                psi.FileName = command.executablePath;
                for (var i = 0; i < command.environmentKeys.Length; ++i)
                    psi.EnvironmentVariables[command.environmentKeys[i]] = command.environmentValues[i];
            }
            return RunProcessWithResult(psi, budget, token);
        }

        private static ProcessRunResult RunProcessWithResult(ProcessStartInfo psi, MonotonicProbeBudget budget,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            budget.ThrowIfExpired("Python 命令准备已超过原期限。");
            using var proc = Process.Start(psi);
            if (proc == null)
                return new ProcessRunResult { ExitCode = -1 };
            // Drain both pipes concurrently before waiting. pip can otherwise fill a pipe
            // and deadlock its own exit. Every wait runs on a worker with one fixed budget.
            var output = ReadProcessOutputAsync(proc.StandardOutput);
            var error = ReadProcessOutputAsync(proc.StandardError);
            Exception executionFailure = null;
            try
            {
                while (!proc.WaitForExit(Math.Min(50, budget.RemainingMilliseconds())))
                {
                    token.ThrowIfCancellationRequested();
                    if (budget.RemainingMilliseconds() == 0)
                        return new ProcessRunResult { ExitCode = -1, TimedOut = true };
                }
                token.ThrowIfCancellationRequested();
                if (!Task.WaitAll(new Task[] { output, error }, budget.RemainingMilliseconds()))
                    return new ProcessRunResult { ExitCode = proc.ExitCode, TimedOut = true };
                return new ProcessRunResult { ExitCode = proc.ExitCode, StandardOutput = output.Result, Output = (output.Result + "\n" + error.Result).Trim() };
            }
            catch (Exception failure) { executionFailure = failure; throw; }
            finally
            {
                RuntimePreparationUnconfirmedException unconfirmed = null;
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill();
                        if (!proc.WaitForExit(budget.RemainingMilliseconds(1000)))
                            throw new TimeoutException("已请求结束 Python 准备命令，但原预算内未确认进程退出。");
                    }
                    if ((!output.IsCompleted || !error.IsCompleted) &&
                        !Task.WaitAll(new Task[] { output, error }, budget.RemainingMilliseconds(1000)))
                        throw new TimeoutException("Python 准备命令的输出管道仍被占用，无法确认子进程已结束。");
                }
                catch (Exception terminationFailure)
                {
                    unconfirmed = new RuntimePreparationUnconfirmedException(proc.Id, executionFailure == null
                        ? terminationFailure : new AggregateException(executionFailure, terminationFailure));
                    Logger.ReportFailure("RUNTIME", "[UPilot] Python 进程退出尚未确认。", unconfirmed);
                }
                _ = output.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                _ = error.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                if (unconfirmed != null) throw unconfirmed;
            }
        }

        private static async Task<string> ReadProcessOutputAsync(StreamReader reader)
        {
            var tail = new StringBuilder();
            var buffer = new char[1024];
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                tail.Append(buffer, 0, count);
                if (tail.Length > 32768) tail.Remove(0, tail.Length - 32768);
            }
            return tail.ToString();
        }

        private static string RunProcess(string fileName, string arguments, int timeoutMs, CancellationToken token = default)
        {
            return RunProcessWithResult(fileName, arguments, timeoutMs, token).Output;
        }

        private void UpdateState(Action<UPilotDownloadState> update)
        {
            lock (_stateLock)
            {
                var current = Volatile.Read(ref _downloadState);
                var next = UPilotDownloadHelper.CloneDownloadState(current);
                update(next);
                Volatile.Write(ref _downloadState, next);
            }
        }

        private void UpdatePythonEnvState(Action<UPilotPythonEnvironmentState> update)
        {
            lock (_pythonEnvLock)
            {
                update(_pythonEnvState);
            }
        }

        private static UPilotPythonEnvironmentState CopyState(UPilotPythonEnvironmentState source)
        {
            return new UPilotPythonEnvironmentState
            {
                IsRunning = source.IsRunning,
                IsComplete = source.IsComplete,
                IsCancelled = source.IsCancelled,
                Phase = source.Phase,
                ErrorMessage = source.ErrorMessage,
                PythonPath = source.PythonPath,
                VenvPath = source.VenvPath,
                InterpreterPath = source.InterpreterPath,
                StartedAt = source.StartedAt,
                FinishedAt = source.FinishedAt,
            };
        }

        private static void RecordPythonEnvironment(UPilotProjectConfigData config, string lockSha256)
        {
            config.runtime.pythonLockSha256 = lockSha256;
            config.runtime.serverExePath = "";
            config.runtime.serverVersion = "";
        }

        private static async Task BackupLegacyRuntimeAsync(CancellationToken token)
        {
            if (!Instance.NeedsLegacyPythonMigration) return;
            var configPath = UPilotProjectConfig.ConfigPath;
            var backup = Path.Combine(Path.GetDirectoryName(configPath), "backups", "legacy-runtime",
                Guid.NewGuid().ToString("N"), "config.json");
            await Task.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup));
                File.Copy(configPath, backup);
            }, token);
            token.ThrowIfCancellationRequested();
        }

        private async Task<string> ConfigurePythonEnvironmentAsync(CancellationTokenSource session, CancellationTokenSource timeout, bool activate,
            bool repairExisting, Action<string> progress, Action validateBeforeActivation, bool inlineErrors)
        {
            var token = session.Token;
            var venvPath = "";
            void Phase(string value)
            {
                UpdatePythonEnvState(state => state.Phase = value);
                progress?.Invoke(value);
            }
            try
            {
                venvPath = GetPythonEnvironmentPath(out _);
                var configuredPython = UPilotProjectConfig.Current.runtime?.pythonPath?.Trim();
                UpdatePythonEnvState(state =>
                {
                    state.VenvPath = venvPath;
                    state.InterpreterPath = GetVenvPythonPath(venvPath);
                    state.Phase = "等待安装锁并检查已有环境";
                });

                var packageContext = ReadBridgePackageContext();
                var packageVersion = ReadBridgePackageVersion();
                var runtimeContext = JsonUtility.ToJson(UPilotProjectConfig.Current.runtime);
                var legacyMigration = NeedsLegacyPythonMigration;
                var request = EnvironmentRequest(LocalPythonRequirementsLock,
                    !legacyMigration && File.Exists(configuredPython) ? configuredPython : null, repairExisting);
                request.AllowDownload = true;
                Phase("检查已有 UPilot Python 环境");
                var result = await PythonEnvironmentService.PrepareAsync(request, new Progress<string>(Phase), token);
                token.ThrowIfCancellationRequested();
                UPilotRuntimeToolHistory.RememberUv(result);
                var interpreterPath = result.PythonPath;
                UpdatePythonEnvState(state =>
                {
                    state.PythonPath = result.BasePythonPath;
                    state.InterpreterPath = interpreterPath;
                    state.VenvPath = Path.GetDirectoryName(Path.GetDirectoryName(interpreterPath));
                });
                token.ThrowIfCancellationRequested();
                if (activate)
                {
                    validateBeforeActivation?.Invoke();
                    if (ReadBridgePackageContext() != packageContext || ReadBridgePackageVersion() != packageVersion ||
                        JsonUtility.ToJson(UPilotProjectConfig.Current.runtime) != runtimeContext)
                        throw new InvalidOperationException("UPilot 包或运行配置已变化，请重新确认 Python 环境。");
                    if (legacyMigration)
                    {
                        await BackupLegacyRuntimeAsync(token);
                        validateBeforeActivation?.Invoke();
                    }
                    SaveRuntimeSelection(UPilotServerRuntimeMode.Python, interpreterPath, config =>
                    {
                        RecordPythonEnvironment(config, result.DependencyLockSha256);
                        UPilotProjectConfig.Save(config, updateEndpoints: false, expectedRuntime: runtimeContext, bindPython: true);
                    });
                    await UPilotPythonRuntimeSettings.RememberDefaultAsync(result);
                }
                UpdatePythonEnvState(state =>
                {
                    state.IsRunning = false;
                    state.IsComplete = true;
                    state.Phase = activate ? "环境已配置" : "环境验证通过";
                    state.FinishedAt = EditorApplication.timeSinceStartup;
                });
                return interpreterPath;
            }
            catch (OperationCanceledException) when (timeout?.IsCancellationRequested != true)
            {
                UpdatePythonEnvState(state =>
                {
                    state.IsRunning = false;
                    state.IsCancelled = true;
                    state.Phase = "已取消";
                    state.FinishedAt = EditorApplication.timeSinceStartup;
                });
                if (repairExisting) throw;
            }
            catch (Exception error)
            {
                var ex = error is OperationCanceledException && timeout?.IsCancellationRequested == true
                    ? new TimeoutException("首次配置 Python 环境超过 30 分钟，可重新点击配置。", error) : error;
                var phase = PythonEnvironmentState.Phase;
                Logger.ReportFailure("RUNTIME", $"[UPilot] Python environment setup failed.\nOperation={phase}\nVenv={venvPath}", ex);
                UpdatePythonEnvState(state =>
                {
                    state.IsRunning = false;
                    state.ErrorMessage = phase + "：" + ex.Message;
                    state.Phase = "配置失败";
                    state.FinishedAt = EditorApplication.timeSinceStartup;
                });
                if (!RepairOwnsFailureDialog && !inlineErrors) EditorApplication.delayCall += () => EditorUtility.DisplayDialog(
                    "UPilot Python 环境配置失败",
                    ex.Message + "\n\nPython 环境目录：" + venvPath +
                    "\n\n已有环境不会自动覆盖或删除。请检查权限、文件占用和依赖，人工修复后重试。",
                    "确定");
                if (repairExisting || ex is PythonPreparationUnconfirmedException) throw;
            }
            finally
            {
                lock (_pythonEnvLock)
                    if (ReferenceEquals(_pythonEnvCts, session)) _pythonEnvCts = null;
                session.Dispose();
                timeout?.Dispose();
            }
            return null;
        }

        // Worker entry shared by the wizard and the isolated cold-install acceptance case.
        internal static Task<string> PrepareAutomaticPythonEnvironmentAsync(string venvPath, string serverRoot,
            string toolsRoot, bool allowBootstrap, bool repairExisting, Func<string> findBasePython,
            Action<string> reportBasePython, Action<string> report, UPilotDownloadOptions options, CancellationToken token)
        {
            const bool lockedRequirements = true;
            var requirements = Path.Combine(serverRoot, lockedRequirements
                ? PythonVirtualEnvironment.LockedRequirementsFile : "requirements.txt");
            var canInstallBase = allowBootstrap && ManagedPythonBootstrap.IsSupported;
            var lockTimeout = canInstallBase ? FirstPythonInstallTimeoutMs : InstallLockTimeoutMs;
            Task<IDisposable> Acquire(string path, CancellationToken ct) =>
                AcquireInstallLockAsync(path, ct, sharedPython: true, timeoutMs: lockTimeout);
            async Task<string> Bootstrap(CancellationToken cancellation)
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(FirstPythonInstallTimeoutMs) };
                var python = await ManagedPythonBootstrap.EnsureInterpreterAsync(toolsRoot,
                    (url, path, bytes, hash, ct) =>
                        UPilotDownloadHelper.DownloadAsync(http, url, path, bytes, hash, null, ct, options),
                    Acquire,
                    (start, timeout, ct) =>
                    {
                        var budget = MonotonicProbeBudget.FromDeadline(MonotonicProbeBudget.NowMilliseconds + timeout);
                        return CheckedOutput(RunProcessWithResult(start, budget, ct), start.FileName, start.Arguments);
                    }, report, cancellation).ConfigureAwait(false);
                reportBasePython(python);
                return python;
            }
            string FindPython()
            {
                var python = findBasePython();
                if (!string.IsNullOrEmpty(python)) reportBasePython(python);
                return python;
            }
            bool HasPip(string interpreter, CancellationToken ct)
            {
                var pip = RunProcessWithResult(interpreter, "-B -m pip --version", 30000, ct);
                if (pip.TimedOut) throw new TimeoutException("检查 Python 安装工具超时。");
                return pip.ExitCode == 0;
            }
            Func<CancellationToken, Task<string>> bootstrap = null;
            if (canInstallBase) bootstrap = Bootstrap;
            return PreparePythonEnvironmentAsync(venvPath,
                interpreter => PythonVirtualEnvironment.InstallAsync(Path.GetDirectoryName(Path.GetDirectoryName(interpreter)),
                    requirements, lockedRequirements, FindPython, bootstrap, HasPip, RunProcessChecked, report, token,
                    canInstallBase ? FirstPythonInstallTimeoutMs : 300000),
                interpreter => ValidatePythonRuntime(interpreter, token, isolated: lockedRequirements), token, repairExisting,
                publishAfterValidation: GetCurrentPlatformKey() == "macos", acquireLock: Acquire);
        }

        internal static Task<string> PreparePythonEnvironmentAsync(string venvPath, Func<string, Task> install,
            Action<string> validate, CancellationToken token, bool repairExisting = false, bool publishAfterValidation = false,
            Func<string, CancellationToken, Task<IDisposable>> acquireLock = null) =>
            PythonVirtualEnvironment.PrepareAsync(venvPath, install, validate,
                acquireLock ?? ((path, ct) => AcquireInstallLockAsync(path, ct, sharedPython: true)),
                repairExisting, error => Logger.ReportFailure("SETUP",
                    "UPilot 管理的 Python 环境验证失败，正在安装缺失依赖。目录=" + venvPath,
                    error, scope: "managed-python-environment-repair"), token, publishAfterValidation);

        internal static string GetVenvPythonPath(string venvPath) => PythonVirtualEnvironment.InterpreterPath(venvPath);

        private static string GetProjectKey()
        {
            try
            {
                var root = UPilotProjectConfig.ProjectRoot.Replace('\\', '/').TrimEnd('/');
                using var sha = SHA256.Create();
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(root));
                var sb = new StringBuilder(24);
                for (var i = 0; i < 12 && i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
            catch (Exception ex)
            {
                LogRuntimeProbeErrorOnce(ref _projectKeyErrorLogged, "计算当前项目更新缓存 key 失败", ex);
                return "default";
            }
        }

        private static void RunProcessChecked(string fileName, string arguments, int timeoutMs, CancellationToken token)
        {
            CheckedOutput(RunProcessWithResult(fileName, arguments, timeoutMs, token), fileName, arguments);
        }

        private static string CheckedOutput(ProcessRunResult result, string fileName, string arguments)
        {
            if (result.TimedOut)
                throw new TimeoutException($"命令超时：{fileName} {arguments}");
            if (result.ExitCode != 0)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Output) ? $"命令失败：{fileName}" :
                    UPilotServerProcessInspection.RedactCommandLine(result.Output));
            return result.Output;
        }

        private static string SafePathSegment(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "unknown";
            foreach (var c in Path.GetInvalidFileNameChars())
                value = value.Replace(c, '_');
            return value;
        }

        private static bool IsSafePathSegment(string value)
        {
            return !string.IsNullOrWhiteSpace(value) &&
                   value != "." &&
                   value != ".." &&
                   value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                   value.IndexOf(Path.DirectorySeparatorChar) < 0 &&
                   value.IndexOf(Path.AltDirectorySeparatorChar) < 0;
        }

        private static bool IsMainChannel(string value)
        {
            return !string.IsNullOrWhiteSpace(value) && value.IndexOf("main", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsSourceUpdateChannel()
        {
            return IsSourceChannel(ResolveUpdateChannel());
        }

        public static bool IsSourceChannel(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;
            var normalized = value.Trim();
            return string.Equals(normalized, "source", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(normalized, "python", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(normalized, "dev", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(normalized, "development", StringComparison.OrdinalIgnoreCase) ||
                   IsMainChannel(normalized);
        }

        private static bool IsReleaseChannel(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;
            return string.Equals(value, "release", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(value, "latest", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(value, "stable", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsStrictSemver(string value)
        {
            return !string.IsNullOrWhiteSpace(value) &&
                   Regex.IsMatch(value.Trim(), @"^v?\d+\.\d+\.\d+$");
        }

        public static bool IsVersionAtLeast(string current, string minimum)
        {
            if (string.IsNullOrWhiteSpace(minimum))
                return true;
            if (string.IsNullOrWhiteSpace(current))
                return false;
            if (!TryParseVersionParts(current, out _, out _, out _) ||
                !TryParseVersionParts(minimum, out _, out _, out _))
                return false;
            return CompareVersions(current, minimum) >= 0;
        }

        public static bool IsVersionNewer(string candidate, string current)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return false;
            if (string.IsNullOrWhiteSpace(current))
                return true;
            if (!TryParseVersionParts(candidate, out _, out _, out _))
                return false;
            if (!TryParseVersionParts(current, out _, out _, out _))
                return true;
            return CompareVersions(candidate, current) > 0;
        }

        public static int CompareVersions(string left, string right)
        {
            if (!TryParseVersionParts(left, out var leftMajor, out var leftMinor, out var leftPatch))
                return string.Compare(left ?? "", right ?? "", StringComparison.OrdinalIgnoreCase);
            if (!TryParseVersionParts(right, out var rightMajor, out var rightMinor, out var rightPatch))
                return string.Compare(left ?? "", right ?? "", StringComparison.OrdinalIgnoreCase);

            var result = leftMajor.CompareTo(rightMajor);
            if (result != 0) return result;
            result = leftMinor.CompareTo(rightMinor);
            if (result != 0) return result;
            result = leftPatch.CompareTo(rightPatch);
            if (result != 0) return result;

            var leftIsMain = TryParseMainBuild(left, out var leftMainBuild);
            var rightIsMain = TryParseMainBuild(right, out var rightMainBuild);
            if (leftIsMain && rightIsMain)
                return leftMainBuild.CompareTo(rightMainBuild);
            if (leftIsMain != rightIsMain)
                return leftIsMain ? -1 : 1;
            return 0;
        }

        private static bool TryParseMainBuild(string value, out int build)
        {
            build = 0;
            if (string.IsNullOrWhiteSpace(value))
                return false;
            var match = Regex.Match(value, @"-main\.(\d+)", RegexOptions.IgnoreCase);
            return match.Success && int.TryParse(match.Groups[1].Value, out build);
        }

        private static bool TryParseVersionParts(string value, out int major, out int minor, out int patch)
        {
            major = 0;
            minor = 0;
            patch = 0;
            if (string.IsNullOrWhiteSpace(value))
                return false;
            var match = Regex.Match(value, @"(\d+)(?:\.(\d+))?(?:\.(\d+))?");
            if (!match.Success)
                return false;
            if (!int.TryParse(match.Groups[1].Value, out major))
                return false;
            if (match.Groups[2].Success && !int.TryParse(match.Groups[2].Value, out minor))
                return false;
            if (match.Groups[3].Success && !int.TryParse(match.Groups[3].Value, out patch))
                return false;
            return true;
        }
    }
}
