// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        internal Func<MonotonicProbeBudget, Task<ServerLaunchSpec>> LaunchSpecWorkerOverride;

        private async Task<ServerLaunchSpec> PrepareLaunchSpecAsync(LifecycleLease lease, MonotonicProbeBudget budget,
            Action<UPilotProjectConfigData> saveRuntime = null)
        {
            // Unity package/config facts are captured on the main thread. Process probes run on a worker.
            var workerOverride = LaunchSpecWorkerOverride;
            if (workerOverride != null)
                return await Task.Run(() => workerOverride(budget));
            UPilotServerRuntimeService.RefreshBridgeRuntimeVersion(BridgeVersionReaderOverride);
            var configPath = UPilotProjectConfig.ConfigPath;
            var runtime = UPilotProjectConfig.Current.runtime;
            var project = UPilotProjectConfig.ProjectRoot;
            var source = UPilotPackageIdentity.Channel == "source";
            var root = UPilotPackageIdentity.PackageRoot;
            var entry = source ? Path.Combine(root, "upilotserver~", "run_upilot_mcp.py") :
                Path.IsPathRooted(_pythonEntryPath) ? _pythonEntryPath : Path.Combine(project, _pythonEntryPath);
            var mode = source ? UPilotServerRuntimeMode.Python : UPilotServerRuntimeService.ResolveConfiguredMode(runtime?.mode);
            var python = runtime?.pythonPath;
            var executable = runtime?.serverExePath;
            var module = Path.Combine(root, "upilotserver~", "src", "upilot_mcp");
            var http = HttpPort;
            var ws = WsPort;
            var logLevel = LogLevel;
            var pythonProbeTimeoutMs = _pythonLaunchProbeTimeoutMs;
            var channel = UPilotPackageIdentity.Channel;
            var installSource = UPilotPackageIdentity.InstallSource;
            try
            {
                var prepared = await Task.Run(() => {
                    if (source) python = SourceRuntimePolicy.SelectPython(runtime, root);
                    if (mode == UPilotServerRuntimeMode.Python && !string.IsNullOrEmpty(runtime?.pythonLockSha256))
                    {
                        var lockPath = Path.Combine(root, "upilotserver~", "deploy", "requirements-runtime.lock");
                        using var input = File.OpenRead(lockPath);
                        using var sha = System.Security.Cryptography.SHA256.Create();
                        var actual = BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
                        if (!string.Equals(actual, runtime.pythonLockSha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Python 依赖锁已变化，请准备或修复 UPilot Python 环境。");
                    }
                    var spec = ServerLaunchSpec.Create(mode, python, entry, executable, project,
                        module, http, ws, logLevel, channel, installSource, budget, pythonProbeTimeoutMs: pythonProbeTimeoutMs);
                    spec.sourceRuntime = source;
                    return spec;
                });
                if (_suspending || !CanDispatch(lease)) return null;
                if (source)
                {
                    var repairRequired = !SourceRuntimePolicy.Matches(UPilotProjectConfig.Current.runtime, python);
                    if (repairRequired)
                    {
                        Logger.ReportFailure("SERVER", $"源码运行配置不一致，正在尝试自动修复。stage=runtime_selection operationId={lease.OperationId} " +
                            $"expectedMode=python expectedEntry={entry} expectedPython={python} " +
                            $"configuredMode={runtime?.mode} configuredExe={runtime?.serverExePath}",
                            scope: lease.OperationId, fingerprint: "source-runtime-selection");
                        var configuration = SourceRuntimePolicy.Configuration(UPilotProjectConfig.Current, python);
                        if (saveRuntime == null) UPilotProjectConfig.Save(configuration, updateEndpoints: false,
                            expectedRuntime: UnityEngine.JsonUtility.ToJson(runtime), bindPython: true);
                        else saveRuntime(configuration);
                    }
                    // Read the actual document, not the tolerant cached/default configuration loader.
                    var document = await Task.Run(() => File.ReadAllText(configPath));
                    if (_suspending || !CanDispatch(lease)) return null;
                    var saved = UPilotProjectConfig.Parse(document);
                    saved.runtime = UPilotPythonRuntimeSettings.ApplyBinding(saved.runtime, UPilotPythonRuntimeSettings.ReadBinding());
                    SourceRuntimePolicy.VerifySaved(saved, python);
                    if (repairRequired)
                    {
                        Logger.CloseDiagnostics(lease.OperationId);
                        Logger.Log("SERVER", $"源码运行配置自动修复成功，配置已保存并验证。stage=runtime_selection operationId={lease.OperationId} " +
                            $"mode=python python={python} entry={entry}；旧 EXE/version 配置已清除。");
                    }
                }
                return prepared;
            }
            catch (Exception error) when (source && !(error is SourceRuntimePreparationException))
            {
                throw new SourceRuntimePreparationException($"源码 Server 准备失败 stage=runtime_prepare operationId={lease.OperationId} " +
                    $"expectedEntry={entry} expectedModule={module} actualMode={runtime?.mode} actualExe={executable}；未回退 EXE。", error);
            }
        }

#if UNITY_EDITOR_OSX
        internal static void VerifyMacServerProcess(ServerLaunchSpec spec, ServerProcessIdentity identity,
            MonotonicProbeBudget budget) =>
            MacServerProcessVerifier.Verify(identity, spec.serviceExecutablePaths, spec.expectedEntry,
                !string.IsNullOrEmpty(spec.expectedModuleRoot), spec.projectPath,
                UPilotOutputPaths.Resolve(UPilotOutputPaths.ServerLog, spec.projectPath), spec.httpPort, spec.wsPort, budget);
#endif

        internal async Task VerifyBootstrapProcessAsync(string operationId, long epoch, string sessionId,
            BridgeBootstrapReceipt receipt)
        {
            var snapshot = _machine.Snapshot();
            if (snapshot.Operation?.Id != operationId || snapshot.State != LifecycleState.Synchronizing ||
                _transportEpoch != epoch || _transportSessionId != sessionId) return;
            var spec = _frozenSpec?.Snapshot();
            var launch = _launchState?.Snapshot();
#if UNITY_EDITOR_OSX
            // Attach/Reconnect uses an endpoint-only spec. Only a matching managed receipt
            // can retain this Editor's control authority across a scripting-domain reload.
            if (launch?.spec != null && !string.IsNullOrEmpty(launch.controlKey) &&
                launch.launcherPid == receipt.ServerProcessId && spec?.httpPort == launch.spec.httpPort &&
                spec.wsPort == launch.spec.wsPort && SameProjectPath(spec.projectPath, launch.spec.projectPath))
                spec = launch.spec;
            if (spec?.sourceRuntime != true && string.IsNullOrEmpty(spec?.executablePath)) return;
#else
            if (spec?.sourceRuntime != true) return;
#endif
            if (!ConnectionBridge.TryGetServerIdentity(out var identity))
                throw new SourceRuntimePreparationException("源码 Server 缺少当前认证 Hello 身份。 ");
            var launched = snapshot.Operation.LaunchDispatched;
#if UNITY_EDITOR_OSX
            var serverLifetime = ConnectionBridge.AuthenticatedServerLifecycleId;
            var managed = launch?.spec != null && !string.IsNullOrEmpty(launch.controlKey) &&
                launch.launcherPid == receipt.ServerProcessId;
#endif
            var lease = _machine.CaptureLease();
            var budget = CaptureLifecycleProbeBudget(lease, 8000);
            var verified = await Task.Run(() => {
                budget.ThrowIfExpired("源码 Server 进程校验超过原期限。");
#if UNITY_EDITOR_OSX
                var actual = DarwinProcessEvidence.ReadIdentity(receipt.ServerProcessId);
                if (!actual.alive || actual.createdAt <= 0 || identity.server_pid <= 0 ||
                    string.IsNullOrEmpty(identity.server_instance_id) || string.IsNullOrEmpty(receipt.ServerInstanceId) ||
                    string.IsNullOrEmpty(serverLifetime) || string.IsNullOrEmpty(receipt.ServerLifecycleId))
                    throw new InvalidOperationException("macOS Server 缺少可核实的进程、实例或服务身份。");
                if (identity.server_pid != actual.pid || identity.server_instance_id != receipt.ServerInstanceId ||
                    serverLifetime != receipt.ServerLifecycleId ||
                    !MacServerProcessVerifier.SameMacFile(identity.configured_project_path, spec.projectPath) ||
                    !MacServerProcessVerifier.SameMacFile(identity.server_entry_path, spec.expectedEntry))
                    throw new MacServerIdentityMismatchException("macOS Server Hello 与当前进程、工程或启动入口不符。");
                if (launched || managed)
                {
                    if (launch == null || launch.launcherPid <= 0 || launch.launcherCreatedAt <= 0 ||
                        launch.verified && (string.IsNullOrEmpty(launch.instanceId) || string.IsNullOrEmpty(launch.serverLifecycleId)))
                        throw new InvalidOperationException("macOS Server 缺少完整的原启动进程回执。");
                    if (launch.launcherPid != actual.pid || launch.launcherCreatedAt != actual.createdAt)
                        throw new MacServerIdentityMismatchException($"macOS Server 与原启动进程回执不符。expectedPid={launch.launcherPid} " +
                            $"actualPid={actual.pid} expectedCreatedAt={launch.launcherCreatedAt} actualCreatedAt={actual.createdAt}");
                    if (launch.verified && (launch.instanceId != receipt.ServerInstanceId || launch.serverLifecycleId != receipt.ServerLifecycleId))
                        throw new MacServerIdentityMismatchException("macOS Server 实例或服务身份与原启动进程回执不符。");
                }
                VerifyMacServerProcess(spec, actual, budget);
                return actual;
#else
                using var service = Process.GetProcessById(receipt.ServerProcessId);
                var actual = ServerProcessIdentity.Read(service);
                if (!actual.alive || !spec.serviceExecutablePaths.Any(path => SameProjectPath(path, actual.executable)))
                    throw new SourceRuntimePreparationException($"源码 Server 可执行文件不一致 expected=[{string.Join(",", spec.serviceExecutablePaths)}] actual={actual.executable}");
                if (launched)
                {
                    if (launch == null) throw new SourceRuntimePreparationException("源码启动进程回执缺失。");
                    using var launcher = Process.GetProcessById(launch.launcherPid);
                    var launcherIdentity = ServerProcessIdentity.Read(launcher);
                    if (!launcherIdentity.alive || launcherIdentity.createdAt != launch.launcherCreatedAt ||
                        !SameProjectPath(launcherIdentity.executable, spec.executablePath) ||
                        (actual.pid != launch.launcherPid && actual.parentPid != launch.launcherPid) ||
                        actual.createdAt < launch.launcherCreatedAt)
                        throw new SourceRuntimePreparationException("源码 Server 的 OS 启动进程/父子关系不匹配。");
                }
                var command = ProbeProcessCommandLine(actual.pid, budget,
                    diagnosticScope: operationId, helperTimeoutMs: budget.RemainingMilliseconds());
                VerifySourceCommandLine(spec, actual.executable, command);
                var ports = SafeGetListeningPortsByPid(out var known, budget);
                if (!known || !ports.TryGetValue(actual.pid, out var owned) || !owned.Contains(spec.httpPort) || !owned.Contains(spec.wsPort))
                    throw new SourceRuntimePreparationException("源码 Server OS 监听端口归属未核实。");
                var after = ServerProcessIdentity.Read(service);
                if (!after.alive || actual.pid != after.pid || actual.createdAt != after.createdAt ||
                    !SameProjectPath(actual.executable, after.executable) || identity.server_pid != actual.pid)
                    throw new SourceRuntimePreparationException("源码 Server 校验期间进程身份变化。");
                budget.ThrowIfExpired("源码 Server 进程校验超过原期限。");
                return actual;
#endif
            }).OnEditorUpdate();
            if (_suspending || !CanDispatch(lease) || _transportEpoch != epoch || _transportSessionId != sessionId) return;
            var process = _machine.Snapshot().Operation.Process;
            process.ProcessCreatedAtTicks = verified.createdAt;
            if (!_machine.SetProcessReceipt(lease, process)) return;
#if UNITY_EDITOR_OSX
            if (managed && _launchState?.controlKey == launch.controlKey)
#else
            if (launched && _launchState != null)
#endif
            {
                _launchState.servicePid = verified.pid; _launchState.serviceCreatedAt = verified.createdAt;
                _launchState.instanceId = identity.server_instance_id; _launchState.serverLifecycleId = receipt.ServerLifecycleId;
                _launchState.controlProjectPath = identity.configured_project_path;
                _launchState.verified = true;
            }
            PersistLifecycle();
        }

        internal static void VerifySourceCommandLine(ServerLaunchSpec spec, string executable,
            ProcessCommandLineReadResult command)
        {
            if (!command.Succeeded)
            {
                var error = command.Exception != null && command.CleanupException != null
                    ? new AggregateException(command.Exception, command.CleanupException)
                    : command.Exception ?? command.CleanupException;
                throw new SourceRuntimePreparationException(
                    "源码 Server 命令行读取失败，无法核实身份。 " + command.SafeDetail, error);
            }
            var scope = new ServerStopScope(spec.projectPath, spec.expectedEntry, "", spec.httpPort, spec.wsPort);
            if (!scope.Matches(command.CommandLine, executable) || !ServerProcessIdentity.MatchesCommandLine(spec, command.CommandLine))
                throw new SourceRuntimePreparationException("源码 Server 实际命令行与冻结入口/项目/端口不一致。");
        }

        private PreparedProcessStop PrepareStopScope(ServerStopScope scope, IEnumerable<int> knownPids, long deadline, bool logLifecycle = true) =>
            PrepareStopScopeWithinBudget(scope, knownPids, MonotonicProbeBudget.FromUtcDeadline(deadline, deadline > 0 ? 8000 : 0), logLifecycle);

        private PreparedProcessStop PrepareStopScopeWithinBudget(ServerStopScope scope, IEnumerable<int> knownPids,
            MonotonicProbeBudget budget, bool logLifecycle = true)
        {
            budget.ThrowIfExpired("Server 停止候选查询前原期限已到。");
            var started = Stopwatch.GetTimestamp();
            if (logLifecycle)
                Logger.Lifecycle("server_stop_discovery_started", $"{CaptureServiceShutdown().Detail} httpPort={scope.HttpPort} wsPort={scope.WsPort} remainingMs={budget.RemainingMilliseconds()}");
            var prepared = new PreparedProcessStop { Scope = scope, HttpPort = scope.HttpPort, WsPort = scope.WsPort };
            try
            {
                using var discovery = StopDiscoveryOverride != null
                    ? StopDiscoveryOverride(scope, knownPids, budget.DiagnosticDeadlineUtcMs)
                    : DiscoverStopTargets(scope, knownPids, budget, policy: ServerStopDiscoveryPolicy.PortOwnerCleanup);
                budget.ThrowIfExpired("Server 停止候选探测超过原定期限。");
                prepared.Processes.AddRange(discovery.Targets);
                discovery.Targets.Clear();
                prepared.VerifiedPorts = discovery.ListeningPorts;
                prepared.UnmatchedPortOwners = discovery.UnmatchedPortOwners;
                if (logLifecycle)
                    foreach (var target in prepared.Processes)
                        Logger.Lifecycle("server_stop_target_verified", target.Evidence);
                if (logLifecycle)
                    Logger.Lifecycle("server_stop_discovery_finished", $"{CaptureServiceShutdown().Detail} elapsedMs={Logger.LifecycleElapsedMs(started)} targetPids=[{string.Join(",", prepared.Processes.Select(x => x.ProcessId))}] unmatchedPortOwners=[{string.Join(",", prepared.UnmatchedPortOwners)}] remainingMs={budget.RemainingMilliseconds()}");
                return prepared;
            }
            catch { prepared.Dispose(); throw; }
        }

        private static int FindExplicitForeignStopOwner(ServerStopScope scope, MonotonicProbeBudget budget)
        {
            budget.ThrowIfExpired("停止前项目证据检查已超过原期限。");
            return UPilotBridge.Instance.TryGetServerIdentity(out var identity) &&
                !LifecycleIdentity.SamePath(identity.configured_project_path, scope.ProjectPath)
                ? identity.server_pid : 0;
        }

        internal bool VerifyMaintenanceEndpointIdentity(int expectedProcessId, long deadlineUtcMs = 0) =>
            VerifyMaintenanceEndpointIdentity(expectedProcessId, MonotonicProbeBudget.FromUtcDeadline(deadlineUtcMs, 8000));

        private bool VerifyMaintenanceEndpointIdentity(int expectedProcessId, MonotonicProbeBudget budget)
        {
            if (expectedProcessId <= 0) return false;
            budget = budget.Cap(8000);
            budget.ThrowIfExpired("维护端点核验已超过原定期限。");
#if UNITY_EDITOR_OSX
            // Synchronous admission binds the *already authenticated* launch receipt.
            // ExecuteMacStopAsync re-observes the exact process and listeners on its worker before dispatch.
            var launch = _launchState;
            return launch?.verified == true && launch.servicePid == expectedProcessId && launch.serviceCreatedAt > 0 &&
                !string.IsNullOrEmpty(MacServerControlCredential.Get(launch.controlKey)) &&
                ConnectionBridge.TryGetServerIdentity(out var hello) && hello.server_pid == expectedProcessId &&
                hello.server_instance_id == launch.instanceId && ConnectionBridge.AuthenticatedServerLifecycleId == launch.serverLifecycleId &&
                SameProjectPath(hello.configured_project_path, CurrentProjectRoot);
#else
            var scope = GetStopScope(budget);
            budget.ThrowIfExpired("维护端点入口核验已超过原定期限。");
            using var target = ServerStopTarget.Open(expectedProcessId);
            if (target == null || target.HasExited) return false;
            // Preserve the existing bounded probe; unavailable evidence is not an identity mismatch.
            var command = ProbeProcessCommandLine(expectedProcessId, budget,
                diagnosticScope: "maintenance-endpoint-identity");
            if (!MatchesMaintenanceCommandLine(scope, target.ExecutablePath, command)) return false;
            var ports = SafeGetListeningPortsByPid(out var known, budget);
            if (!known) throw new InvalidOperationException("维护端点的监听归属查询失败。");
            return ports.TryGetValue(expectedProcessId, out var owned) && owned.Contains(scope.HttpPort) &&
                FindExplicitForeignStopOwner(scope, budget) != expectedProcessId && !target.HasExited;
#endif
        }
        internal static bool MatchesMaintenanceCommandLine(ServerStopScope scope, string executable,
            ProcessCommandLineReadResult command)
        {
            if (command == null)
                throw new ServiceMaintenanceException("SERVICE_MAINTENANCE_IDENTITY_UNVERIFIED",
                    "维护端点缺少命令行查询结果，未派发重启。");
            if (!command.Succeeded)
            {
                var error = command.Exception != null && command.CleanupException != null
                    ? new AggregateException(command.Exception, command.CleanupException)
                    : command.Exception ?? command.CleanupException;
                throw new ServiceMaintenanceException("SERVICE_MAINTENANCE_IDENTITY_UNVERIFIED",
                    "维护端点命令行读取失败，无法核实身份，未派发重启。 " + command.SafeDetail, error);
            }
            return scope.Matches(command.CommandLine, executable);
        }
    }
}
