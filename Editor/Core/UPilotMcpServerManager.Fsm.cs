// SPDX-License-Identifier: MIT
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileLifecyclePump = new("UPilot.Lifecycle.Pump");
        private static readonly Unity.Profiling.ProfilerMarker ProfileLifecycleTick = new("UPilot.Lifecycle.Tick");
        private static readonly Unity.Profiling.ProfilerMarker ProfileLifecycleNotifications = new("UPilot.Lifecycle.Notifications.Dispatch");
        private static readonly Unity.Profiling.ProfilerMarker ProfileLifecycleEffect = new("UPilot.Lifecycle.Effect.Dispatch");

        private ServiceLifecycleMachine _machine;
        private readonly object _lifecycleIngress = new object();
        private readonly ConcurrentDictionary<string, ServiceOperationSnapshot> _completedOperations = new ConcurrentDictionary<string, ServiceOperationSnapshot>();
        private readonly ConcurrentDictionary<string, long> _operationUtc = new ConcurrentDictionary<string, long>();
        private ServerLaunchSpec _frozenSpec;
        // Operation-owned endpoint facts, not another service state. Stop does not need a launch file.
        [Serializable]
        private sealed class StopEndpointSpec
        {
            public string operationId, projectPath;
            public int httpPort, wsPort;
            public bool inspectedOnly;
            public SelectedProcessIdentity[] selectedTargets = Array.Empty<SelectedProcessIdentity>();
            internal bool IsValid => !string.IsNullOrWhiteSpace(operationId) &&
                !string.IsNullOrWhiteSpace(projectPath) && Path.IsPathRooted(projectPath) &&
                httpPort > 0 && httpPort <= 65535 && wsPort > 0 && wsPort <= 65535 && httpPort != wsPort &&
                (inspectedOnly ? selectedTargets?.Length > 0 && selectedTargets.All(target => target?.IsValid == true) &&
                    selectedTargets.Select(target => target.processId).Distinct().Count() == selectedTargets.Length
                    : selectedTargets == null || selectedTargets.Length == 0);
        }
        private StopEndpointSpec _frozenStopEndpoint;
        private int _pythonLaunchProbeTimeoutMs = UPilotUserSettingsData.DefaultPythonLaunchProbeTimeoutSeconds * 1000;
        private int _maintenanceExpectedProcessId;
        private long _maintenanceExpectedCreatedAt;
        internal Func<bool, bool> PortRegistrationOverride;
        internal Action StopTransportOverride;
        internal Func<string> BridgeVersionReaderOverride;
        internal Func<MonotonicProbeBudget, Task<ServerLaunchSpec>> LaunchSpecPreparationOverride;
        private Task _lifecycleEffect;
        private string _effectOperationId = "";
        private LifecycleLease _effectLease;
        private long _nextEffectAt;
        private bool _pumping, _suspending;
        private volatile bool _statusNotificationPending;
        private long _clockMono, _clockUtc;
        private long _transportEpoch;
        private string _transportOperationId = "", _transportSessionId = "", _serverLifetime = "";
        private readonly Dictionary<string, Action> _completionCallbacks = new Dictionary<string, Action>();
        internal event Action<string> ServiceLifetimeChanged;
        public event Action<LifecycleChanged> LifecycleChanged;
        private readonly object _subscriptionGate = new object();
        internal static string UnityProjectRoot => CurrentProjectRoot;
        public LifecycleSnapshot LifecycleSnapshot => _machine?.Snapshot() ?? new LifecycleSnapshot {
            State = LifecycleState.Restoring, Scope = CurrentProjectRoot
        };
        internal (bool IsReady, string ServiceLifetime) ReadServiceAvailability() =>
            _machine?.ReadAvailability() ?? (false, string.Empty);
        public LifecycleRequestReceipt GetOperationResult(string operationId) =>
            _machine?.Snapshot().Requests.FirstOrDefault(receipt => receipt.OperationId == operationId);
        public IDisposable SubscribeLifecycle(Action<LifecycleChanged> observer, out LifecycleSnapshot initialSnapshot)
        {
            if (observer == null) throw new ArgumentNullException(nameof(observer));
            lock (_subscriptionGate)
            {
                initialSnapshot = LifecycleSnapshot;
                var sequence = initialSnapshot.Sequence;
                Action<LifecycleChanged> listener = change => { if (change.Sequence > sequence) observer(change); };
                LifecycleChanged += listener;
                return new LifecycleSubscription(() => { lock (_subscriptionGate) LifecycleChanged -= listener; });
            }
        }
        private sealed class LifecycleSubscription : IDisposable
        {
            private Action _unsubscribe;
            internal LifecycleSubscription(Action unsubscribe) { _unsubscribe = unsubscribe; }
            public void Dispose() => Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
        }
        private static long MonotonicNow => MonotonicProbeBudget.NowMilliseconds;
        private long LifecycleNow => _machine?.Snapshot().CapturedAtMs ?? MonotonicNow;
        private static long StopNow => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private static int ServiceOperationTimeoutMs => UPilotUserPreferences.Current.ServiceOperationTimeoutSeconds * 1000;
        private MonotonicProbeBudget CaptureLifecycleProbeBudget(LifecycleLease lease, int maximumMs = int.MaxValue)
        {
            var machine = _machine;
            var snapshot = machine?.Snapshot();
            if (snapshot?.Operation?.Active != true || !machine.IsCurrent(lease))
                throw new InvalidOperationException("原生命周期操作不再持有探测预算。");
            // Capture this owner's absolute deadline and this machine's clock once. A later owner cannot renew it.
            return MonotonicProbeBudget.FromDeadline(snapshot.Operation.DeadlineMs,
                () => machine.Snapshot().CapturedAtMs, ProjectOperation(snapshot).deadline).Cap(maximumMs);
        }
        private void StopTransport()
        {
            if (StopTransportOverride != null) StopTransportOverride();
            else ConnectionBridge.TransportStop();
        }
        private bool CanDispatch(LifecycleLease lease)
        {
            if (!_machine.IsCurrent(lease)) return false;
            _machine.Tick(lease);
            return _machine.IsCurrent(lease) && _machine.Snapshot().Operation?.Active == true && _machine.RemainingMs > 0;
        }

        public LifecycleAdmission Start(string requestId = null) => RequestLifecycle(LifecycleOperationKind.Start, LifecycleOrigin.User, requestId);
        public LifecycleAdmission Connect(string requestId = null) => RequestLifecycle(LifecycleOperationKind.Attach, LifecycleOrigin.User, requestId);
        public LifecycleAdmission Disconnect(string requestId = null) => RequestLifecycle(LifecycleOperationKind.Disconnect, LifecycleOrigin.User, requestId);
        public LifecycleAdmission Stop(string requestId = null) => RequestLifecycle(LifecycleOperationKind.Stop, LifecycleOrigin.User, requestId);
        public LifecycleAdmission Restart(string requestId = null) => RequestLifecycle(LifecycleOperationKind.Restart, LifecycleOrigin.User, requestId, hardRestart: true);
        internal LifecycleAdmission ReconnectBridge(string requestId = null) => RequestLifecycle(LifecycleOperationKind.Reconnect, LifecycleOrigin.User, requestId);
        // Package/install orchestration persists its attempted marker before entering here.
        // This is a projection/admission adapter; the lifecycle machine owns every effect and deadline.
        internal ServiceOperationSnapshot StartOrObserveUpdateService(string requestId, bool previouslyAttempted,
            long preparationDeadlineUtcMs = 0, string updateOwnerId = null)
        {
            if (string.IsNullOrWhiteSpace(requestId)) throw new ArgumentException("更新启动请求身份缺失。", nameof(requestId));
            EnsureInitialServiceRecovery();
            var completed = FindUpdateResult(updateOwnerId);
            if (completed?.Outcome == LifecycleOutcome.Succeeded) return FindServiceOperation(completed.OperationId);
            var operation = RequireUpdateOwner(updateOwnerId, requireActive: false);
            if (operation.UpdateApplicationVerified && operation.UpdateStartRequestId == requestId)
                return FindServiceOperation(operation.Id);
            if (previouslyAttempted)
                throw new InvalidOperationException("原更新启动请求的接纳结果未知；未再次派发。");
            if (!operation.Update.RestartAfterUpdate) throw new InvalidOperationException("原更新明确保持服务停止，不能追加启动。");
            CompleteUpdateApplication(updateOwnerId, requestId);
            return FindServiceOperation(operation.Id);
        }

        public void StartServer() => Start();
        public void StopServer() => Stop();
        internal void StopServer(UPilotServerStopOrigin origin, string requestId = "") => Stop(requestId);
        public void RestartServer(Action afterStart = null) => RestartPreparedServer(afterStart);
        internal LifecycleAdmission StartServerAutomatically() => RequestLifecycle(LifecycleOperationKind.Start, LifecycleOrigin.Bootstrap);

        private LifecycleAdmission RequestLifecycle(LifecycleOperationKind kind, LifecycleOrigin origin,
            string requestId = null, long remainingMs = 0, bool hardRestart = false,
            int expectedProcessId = 0, long expectedCreatedAt = 0, SelectedProcessIdentity[] selectedStopTargets = null,
            LifecycleUpdateSpec update = null, LifecycleRepairSpec repair = null)
        {
            EnsureInitialServiceRecovery();
            lock (_lifecycleIngress)
            {
                if (_preserveInvalidRecord)
                    throw new InvalidOperationException("生命周期记录缺少可信副作用证据；保留原记录，不能派发新的启动或停止。");
                ObserveLifecycleEditorAvailability(UStatusService.Snapshot, allowResume: false);
                var previous = _machine.Snapshot().Operation;
                if (previous?.Active != true && !UPilotUserPreferences.IsLoaded && EndpointOverride == null &&
                    kind != LifecycleOperationKind.Stop && kind != LifecycleOperationKind.Disconnect)
                {
                    var error = new InvalidOperationException("用户设置正在初始化；请在设置加载完成后重新发起操作。操作尚未接纳，未启动默认期限。");
                    Logger.ReportFailure("SETTINGS", $"Lifecycle admission requires loaded user settings operation={kind} path={UPilotUserSettings.ConfigPath}",
                        error, "settings-admission", terminal: true);
                    throw error;
                }
                if (selectedStopTargets != null && (kind != LifecycleOperationKind.Stop || selectedStopTargets.Length == 0 ||
                    selectedStopTargets.Any(target => target?.IsValid != true)))
                    throw new InvalidOperationException("精确进程选择只适用于具有完整身份的 Stop 请求。");
                if (selectedStopTargets != null && previous?.Active == true)
                    throw new InvalidOperationException("已有生命周期操作正在执行；精确进程清理未覆盖原操作。");
                if (previous?.Active == true && previous.Kind == LifecycleOperationKind.Stop &&
                    (selectedStopTargets != null || _frozenStopEndpoint?.inspectedOnly == true))
                    throw new InvalidOperationException("已有停止操作正在执行；精确进程选择不得与其他 Stop 合并或扩大目标。");
                var timeoutMs = remainingMs > 0 ? remainingMs : ServiceOperationTimeoutMs;
                var admission = _machine.Admit(new LifecycleRequest {
                    RequestId = string.IsNullOrEmpty(requestId) ? Guid.NewGuid().ToString("N") : requestId,
                    Scope = CurrentProjectRoot, Kind = kind, Origin = origin,
                    TimeoutMs = timeoutMs, HardRestart = hardRestart, Update = update, Repair = repair
                });
                if (admission.Accepted)
                {
                    try
                    {
                        if (admission.Kind == LifecycleAdmissionKind.Accepted)
                        {
                            _pythonLaunchProbeTimeoutMs = UPilotTimingSettings.PythonLaunchProbeTimeoutSeconds * 1000;
                            Logger.Log("SETTINGS", $"Lifecycle timeout frozen from memory operationId={admission.OperationId} operation={kind} timeoutMs={timeoutMs} pythonLaunchProbeTimeoutMs={_pythonLaunchProbeTimeoutMs}");
                            _operationUtc[admission.OperationId] = StopNow;
                            _maintenanceExpectedProcessId = expectedProcessId;
                            _maintenanceExpectedCreatedAt = expectedCreatedAt;
                            _nextEffectAt = 0;
                            FreezeTransportRetrySchedule(_machine.Snapshot());
                            _frozenStopEndpoint = selectedStopTargets == null ? null : new StopEndpointSpec {
                                operationId = admission.OperationId, projectPath = CurrentProjectRoot, httpPort = HttpPort, wsPort = WsPort,
                                inspectedOnly = true, selectedTargets = selectedStopTargets.Select(target => target.Copy()).ToArray()
                            };
                            // Preparing freezes either connection endpoints or the new launch description.
                            if (kind != LifecycleOperationKind.Disconnect)
                                _frozenSpec = null;
                        }
                        PersistLifecycle();
                        CancelRepairExecutionIfObsolete();
                    }
                    catch (Exception error) { FailLifecycle(admission.Lease, error); }
                }
                else
                    Logger.ReportWarning("SERVER", "生命周期请求未接纳：" + admission.Reason, admission.OperationId);
                return admission;
            }
        }

        internal void RestartPreparedServer(Action afterStart = null, long maintenanceDeadlineUtcMs = 0,
            int expectedProcessId = 0, long acceptedAtUtcMs = 0, string resetOwnerId = "", bool hardRestart = true)
        {
            var budget = MonotonicProbeBudget.FromUtcDeadline(maintenanceDeadlineUtcMs,
                maintenanceDeadlineUtcMs > 0 ? int.MaxValue : ServiceOperationTimeoutMs);
            budget.ThrowIfExpired("原维护期限已到，未派发重启。");
            long expectedCreatedAt = 0;
            if (expectedProcessId > 0)
            {
#if UNITY_EDITOR_OSX
                if (!VerifyMaintenanceEndpointIdentity(expectedProcessId, budget))
                    throw new InvalidOperationException("已认证的 Mac 维护目标与受管启动回执不符。");
                expectedCreatedAt = _launchState.serviceCreatedAt;
#else
                using var expected = Process.GetProcessById(expectedProcessId);
                var handle = expected.Handle;
                expectedCreatedAt = expected.StartTime.ToUniversalTime().Ticks;
                if (!VerifyMaintenanceEndpointIdentity(expectedProcessId, budget) || expected.HasExited)
                    throw new InvalidOperationException("原维护目标进程或端点身份已经变化，未派发重启。");
#endif
                budget.ThrowIfExpired("原维护期限已到，未派发重启。");
            }
            var remaining = budget.RemainingMilliseconds();
            if (remaining == 0) throw new TimeoutException("原维护期限已到，未派发重启。");
            var receipt = RequestLifecycle(LifecycleOperationKind.Restart,
                string.IsNullOrEmpty(resetOwnerId) ? LifecycleOrigin.User : LifecycleOrigin.Agent,
                resetOwnerId, remaining, hardRestart: hardRestart, expectedProcessId: expectedProcessId,
                expectedCreatedAt: expectedCreatedAt);
            if (!receipt.Accepted) throw new InvalidOperationException(receipt.Reason);
            if (afterStart != null && receipt.Outcome == LifecycleOutcome.Running)
                _completionCallbacks[receipt.OperationId] = afterStart;
        }

        private void PumpLifecycle()
        {
            using var profile = ProfileLifecyclePump.Auto();
            if (_pumping || _suspending) return;
            _pumping = true;
            try
            {
                EnsureInitialServiceRecovery();
                ObserveLifecycleEditorAvailability(UStatusService.Snapshot, allowResume: false);
                using (ProfileLifecycleTick.Auto()) _machine.Tick(_machine.CaptureLease());
                CancelRepairExecutionIfObsolete();
                DrainLifecycleNotifications();
                PersistPendingTransportRetrySchedule();
                if (!ObserveLifecycleEffectCompletion()) return;
                ObserveLifecycleEditorAvailability(UStatusService.Snapshot, allowResume: true);
                var snapshot = _machine.Snapshot();
                if (snapshot.State == LifecycleState.Ready)
                {
                    return;
                }
                if (snapshot.Operation?.Active != true || LifecycleNow < _nextEffectAt) return;
                if (snapshot.Operation.LaunchDispatched &&
                    (snapshot.State == LifecycleState.Connecting || snapshot.State == LifecycleState.Authenticating ||
                     snapshot.State == LifecycleState.Synchronizing) && _launcherProcess != null &&
                    _launchState?.launcherPid == _launcherProcess.Id)
                {
                    var launchFailure = ServerLaunchOutput.ObserveExit(_launcherProcess, _launcherOutput);
                    if (launchFailure != null) throw launchFailure;
                }
                _effectLease = _machine.CaptureLease();
                _effectOperationId = _effectLease.OperationId;
                using (ProfileLifecycleEffect.Auto())
                switch (snapshot.State)
                {
                    case LifecycleState.Preparing: _lifecycleEffect = PrepareLifecycleAsync(_effectLease); break;
                    case LifecycleState.Stopping:
                    case LifecycleState.CleaningUp: _lifecycleEffect = ExecuteStopAsync(_effectLease); break;
                    case LifecycleState.Launching: ExecuteLaunch(_effectLease); break;
                    case LifecycleState.Repairing: _lifecycleEffect = ExecuteRepairAsync(_effectLease); break;
                    case LifecycleState.Connecting:
                        if (!IsTransportRetryDue(snapshot)) break;
                        if (_frozenSpec == null || ConnectionBridge.HttpPort != _frozenSpec.httpPort ||
                            ConnectionBridge.WsPort != _frozenSpec.wsPort)
                            throw new InvalidOperationException("连接端点已偏离本操作冻结配置；未连接其他端点。");
                        if (!ConnectionBridge.GetStatus().IsWsOpen && !ConnectionBridge.IsTransportAttemptActive)
                            ConnectionBridge.TransportStartOnce();
                        break;
                    case LifecycleState.Synchronizing:
                        var bridge = ConnectionBridge.GetStatus();
                        if (!string.IsNullOrEmpty(bridge.AuthenticationError))
                            FailLifecycle(_effectLease, new InvalidOperationException(bridge.AuthenticationError));
                        break;
                }
            }
            catch (Exception error) { if (_machine != null) FailLifecycle(_machine.CaptureLease(), error); else Logger.ReportFailure("SERVER", "生命周期初始化失败", error); }
            finally { _pumping = false; }
        }

        private ServerStopScope GetCleanupStopScope()
        {
            var operation = _machine.Snapshot().Operation;
            var endpoint = _frozenStopEndpoint;
            // Current-contract records written before endpoint-only Stop retain their launch specification.
            if (endpoint == null && _frozenSpec != null)
                endpoint = new StopEndpointSpec { operationId = operation?.Id, projectPath = _frozenSpec.projectPath,
                    httpPort = _frozenSpec.httpPort, wsPort = _frozenSpec.wsPort };
            if (operation?.RequestId?.StartsWith("inspected-process-stop-", StringComparison.Ordinal) == true && endpoint?.inspectedOnly != true)
                throw new InvalidOperationException("原精确停止选择证据缺失；不会降级为普通目标发现。");
            if (endpoint?.IsValid != true || endpoint.operationId != operation?.Id ||
                !SameProjectPath(endpoint.projectPath, CurrentProjectRoot) ||
                (operation.Kind != LifecycleOperationKind.Stop && operation.Kind != LifecycleOperationKind.Restart && operation.Kind != LifecycleOperationKind.Update &&
                 operation.Kind != LifecycleOperationKind.Repair &&
                 _machine.Snapshot().State != LifecycleState.CleaningUp && !operation.CleanupDispatched))
                throw new InvalidOperationException("原停止操作的冻结端点证据缺失。");
            var strictSpec = _launchState?.spec ?? _frozenSpec;
            if (strictSpec != null && (strictSpec.Validate().Length != 0 ||
                !SameProjectPath(strictSpec.projectPath, endpoint.projectPath) ||
                strictSpec.httpPort != endpoint.httpPort || strictSpec.wsPort != endpoint.wsPort)) strictSpec = null;
            var python = strictSpec != null && string.Equals(Path.GetExtension(strictSpec.expectedEntry), ".py", StringComparison.OrdinalIgnoreCase);
            return new ServerStopScope(endpoint.projectPath, python ? strictSpec.expectedEntry : "",
                strictSpec != null && !python ? strictSpec.expectedEntry : "", endpoint.httpPort, endpoint.wsPort,
                ServerStopDiscoveryPolicy.PortOwnerCleanup);
        }

        private async Task PrepareLifecycleAsync(LifecycleLease lease)
        {
            var snapshot = _machine.Snapshot();
            if (!_machine.IsCurrent(lease)) return;
            if (!UPilotBridge.IsMainEditorProcess(UPilotBridge.DetermineProcessRole()))
                throw new InvalidOperationException("辅助 Unity 进程不能启动 UPilot。");
            if (snapshot.Operation.Kind == LifecycleOperationKind.Start || snapshot.Operation.Kind == LifecycleOperationKind.Restart
                || snapshot.Operation.Kind == LifecycleOperationKind.Attach || snapshot.Operation.Kind == LifecycleOperationKind.Reconnect)
            {
                // The existing operation owns this preparation and its original deadline.
                // Preserve the old stop identity before loading a restart's new launch configuration.
                if (snapshot.Operation.Kind == LifecycleOperationKind.Restart)
                    _frozenStopEndpoint ??= new StopEndpointSpec { operationId = lease.OperationId,
                        projectPath = CurrentProjectRoot, httpPort = HttpPort, wsPort = WsPort };
                // The accepted operation uses the loaded user snapshot and its fixed deadline.
                // Refreshing user settings here would pair a new value with an older timeout.
                if (EndpointOverride == null && (snapshot.Operation.Kind == LifecycleOperationKind.Start || snapshot.Operation.Kind == LifecycleOperationKind.Restart))
                {
                    await UPilotProjectConfig.ReloadAsync();
                    if (!CanDispatch(lease)) return;
                    UPilotProjectConfig.ApplyEndpoints(UPilotBridge.Instance);
                }
            }
            if (snapshot.Operation.Kind == LifecycleOperationKind.Repair)
            {
                await PrepareRepairAsync(lease);
                return;
            }
            if (snapshot.Operation.Kind == LifecycleOperationKind.Disconnect)
            {
                StopTransport();
                PersistLifecycle();
                if (!CanDispatch(lease)) return;
                _machine.Signal(lease, LifecycleSignal.Disconnected, "explicit_disconnect");
                return;
            }
            var attach = snapshot.Operation.Kind == LifecycleOperationKind.Attach || snapshot.Operation.Kind == LifecycleOperationKind.Reconnect;
            if (snapshot.Operation.Kind == LifecycleOperationKind.Start)
            {
                attach = _frozenSpec != null && string.IsNullOrEmpty(_frozenSpec.executablePath);
                if (!attach)
                {
#if UNITY_EDITOR_OSX
                    var http = HttpPort;
                    var ws = WsPort;
                    var previousLaunch = _launchState?.Snapshot();
                    attach = await Task.Run(() => {
                        if (!MacServerStopControl.EndpointsReleased(http, ws)) return true;
                        if (previousLaunch != null)
                        {
                            if (previousLaunch.launcherPid <= 0 || previousLaunch.launcherCreatedAt <= 0)
                                throw new InvalidOperationException("原 macOS 启动回执不完整，无法确认新启动资格。");
                            var original = DarwinProcessEvidence.ReadIdentity(previousLaunch.launcherPid);
                            if (original.alive && original.createdAt == previousLaunch.launcherCreatedAt)
                                throw new InvalidOperationException("原 macOS 服务进程仍存活；保留启动回执和控制凭据。");
                        }
                        return false;
                    });
                    if (_suspending || !CanDispatch(lease)) return;
#else
                    attach = !UPilotPortAllocator.IsPortAvailable(HttpPort) || !UPilotPortAllocator.IsPortAvailable(WsPort);
#endif
                }
            }
            var updateStopping = snapshot.Operation.Kind == LifecycleOperationKind.Update && !snapshot.Operation.UpdateApplicationVerified;
            if (snapshot.Operation.Kind == LifecycleOperationKind.Stop || updateStopping)
            {
                if (snapshot.Operation.RequestId?.StartsWith("inspected-process-stop-", StringComparison.Ordinal) == true &&
                    _frozenStopEndpoint?.inspectedOnly != true)
                    throw new InvalidOperationException("精确停止选择证据缺失；未重新发现或扩大目标。");
                _frozenStopEndpoint ??= new StopEndpointSpec { operationId = lease.OperationId,
                    projectPath = CurrentProjectRoot, httpPort = HttpPort, wsPort = WsPort };
                if (!_frozenStopEndpoint.IsValid || _frozenStopEndpoint.operationId != lease.OperationId ||
                    !SameProjectPath(_frozenStopEndpoint.projectPath, CurrentProjectRoot))
                    throw new InvalidOperationException("冻结停止端点无效或不属于当前操作。");
            }
            else
            {
                if (_frozenSpec == null)
                {
                    // A source Start on occupied ports may attach, but must verify the same package contract.
                    var verifySourceAttach = snapshot.Operation.Kind == LifecycleOperationKind.Start &&
                        UPilotPackageIdentity.Channel == "source" && LaunchSpecPreparationOverride == null;
                    var prepared = attach && !verifySourceAttach
                        ? new ServerLaunchSpec { projectPath = CurrentProjectRoot, httpPort = HttpPort, wsPort = WsPort }
                        : await (LaunchSpecPreparationOverride != null
                            ? LaunchSpecPreparationOverride(CaptureLifecycleProbeBudget(lease))
                            : PrepareLaunchSpecAsync(lease, CaptureLifecycleProbeBudget(lease)));
                    // Late package preparation cannot freeze facts or advance a terminal/replaced owner.
                    if (_suspending || !CanDispatch(lease)) return;
                    _frozenSpec = prepared ?? throw new InvalidOperationException("启动准备未返回冻结描述。");
                }
                if (_frozenSpec.ValidateConnection().Length > 0 || _frozenSpec.httpPort != HttpPort || _frozenSpec.wsPort != WsPort ||
                    !SameProjectPath(_frozenSpec.projectPath, CurrentProjectRoot))
                    throw new InvalidOperationException("冻结配置与当前项目/端口不一致。");
                if (snapshot.Operation.Kind == LifecycleOperationKind.Restart)
                    _frozenStopEndpoint ??= new StopEndpointSpec { operationId = lease.OperationId,
                        projectPath = _frozenSpec.projectPath, httpPort = _frozenSpec.httpPort, wsPort = _frozenSpec.wsPort };
            }
            PersistLifecycle();
            if (!CanDispatch(lease)) return;
            if (snapshot.Operation.Kind == LifecycleOperationKind.Stop || snapshot.Operation.Kind == LifecycleOperationKind.Restart || updateStopping)
            {
                if (snapshot.Operation.Kind == LifecycleOperationKind.Restart && !snapshot.Operation.HardRestart &&
                    !UPilotBridge.Instance.CanStopForSoftRestart())
                {
                    _nextEffectAt = LifecycleNow + 250;
                    return;
                }
                StopTransport();
                if (snapshot.Operation.Kind == LifecycleOperationKind.Restart)
                {
                    try { UPilotServerRuntimeService.RefreshBridgeRuntimeVersion(BridgeVersionReaderOverride); }
                    catch (Exception error)
                    {
                        throw new InvalidOperationException(
                            "Bridge 包版本刷新失败 stage=restart_bridge_version_refresh；Bridge 连接已关闭，尚未停止 Server。", error);
                    }
                }
                _machine.Signal(lease, LifecycleSignal.PreparedForStop);
                PersistLifecycle(); return;
            }
            if (snapshot.Operation.Kind == LifecycleOperationKind.Attach || snapshot.Operation.Kind == LifecycleOperationKind.Reconnect)
            {
                StopTransport();
                _machine.Signal(lease, LifecycleSignal.PreparedForAttach);
                PersistLifecycle(); return;
            }
            // Occupied endpoints are verified by the matching project's version handshake.
            // Start never probes or terminates their process; only explicit Stop/Restart does.
            if (!(PortRegistrationOverride != null ? PortRegistrationOverride(!attach)
                : UPilotPortRegistration.TrySyncCurrent(requireAvailable: !attach)))
                throw new InvalidOperationException("当前项目端口登记失败。");
            if (!CanDispatch(lease)) return;
            if (!attach) { ReleaseProcessReceipts(); _machine.Signal(lease, LifecycleSignal.PreparedForLaunch); }
            else _machine.Signal(lease, LifecycleSignal.PreparedForAttach);
            PersistLifecycle();
        }

        private void ExecuteLaunch(LifecycleLease lease)
        {
            ValidateRepairedLaunch(lease);
            if (_frozenSpec == null) throw new InvalidOperationException("启动缺少冻结参数。");
            if (!_machine.TryMarkDispatched(lease, LifecycleAction.Launch))
                throw new InvalidOperationException("启动已派发或旧动作结果未知；仅允许观察原进程。");
            PersistLifecycle(); // Persist dispatch intent before Process.Start.
            if (!CanDispatch(lease)) return;
            var startInfo = _frozenSpec.StartInfo();
            string controlKey = null;
#if UNITY_EDITOR_OSX
            controlKey = MacServerControlCredential.Configure(startInfo);
#endif
            Process process;
            try { process = Process.Start(startInfo); }
            catch
            {
#if UNITY_EDITOR_OSX
                MacServerControlCredential.Forget(controlKey);
#endif
                throw;
            }
            if (process == null) throw new InvalidOperationException("启动未返回进程句柄；不会重放启动。");
#if !UNITY_EDITOR_OSX
            var handle = process.Handle;
#endif
            _launcherProcess = process;
            _launcherOutput = new ServerLaunchOutput(process);
            _launchState = new ServerLaunchState { spec = _frozenSpec.Snapshot(), launcherPid = process.Id,
                controlKey = controlKey, launcherCreatedAt = ServerProcessIdentity.ReadCreatedAt(process),
                deadlineUtcMs = CurrentServiceOperation.deadline };
            PersistLifecycle();
            _machine.Signal(lease, LifecycleSignal.LaunchCompleted);
            PersistLifecycle();
            var environmentIndex = Array.IndexOf(_frozenSpec.environmentKeys, "__PYVENV_LAUNCHER__");
            var environmentExecutable = environmentIndex >= 0
                ? _frozenSpec.environmentValues[environmentIndex] : _frozenSpec.executablePath;
            Logger.Lifecycle("server_launch_dispatched", $"operationId={lease.OperationId} launcherPid={process.Id} createdAt={_launchState.launcherCreatedAt} actualExecutable={_frozenSpec.executablePath} environmentExecutable={environmentExecutable}");
        }

        internal bool CanAuthenticateServerHello(HelloAckPayload payload)
        {
            var snapshot = _machine?.Snapshot();
            return snapshot?.Operation?.Active == true && snapshot.RemainingMs > 0 &&
                UPilotBridge.MatchesProjectAndVersion(payload);
        }

        internal void ReportBridgeTransportStarted(string operationId, long epoch, string sessionId)
        {
            lock (_lifecycleIngress)
            {
                var snapshot = _machine?.Snapshot();
                if (snapshot?.Operation?.Id != operationId || snapshot.State != LifecycleState.Connecting ||
                    _transportOperationId != operationId || _transportEpoch != epoch || _transportSessionId != sessionId) return;
                _machine.Signal(_machine.CaptureLease(), LifecycleSignal.SocketConnected);
            }
        }

        internal void ReportBridgeTransportLost(string operationId, long epoch, string sessionId, string reason)
            => RecordBridgeTransportLoss(operationId, epoch, sessionId, reason);

        internal void ReportBridgeAuthenticationRejected(string operationId, long epoch, string sessionId, string code, string reason)
        {
            lock (_lifecycleIngress)
            {
                if (_machine?.Snapshot().Operation?.Id != operationId || _transportOperationId != operationId || _transportEpoch != epoch || _transportSessionId != sessionId) return;
                // Bridge already emitted the original error. Cleanup stays inside this operation.
                var lease = _machine.CaptureLease();
                if (!TryBeginSourceFailureCleanup(lease, code + ": " + reason))
                {
                    if (_machine.Signal(lease, LifecycleSignal.Failed, code + ": " + reason))
                        MarkLifecycleTerminalLogged(operationId);
                }
            }
        }

        internal bool IsBridgeAdmissionOpen(string operationId, long epoch, string sessionId)
        {
            lock (_lifecycleIngress) return _machine?.IsReady == true && operationId == _transportOperationId &&
                epoch == _transportEpoch && !string.IsNullOrEmpty(sessionId) && sessionId == _transportSessionId;
        }

        internal bool TryAcceptServerLifetime(HelloAckPayload payload, string operationId, long epoch, string sessionId)
        {
            if (!CanAuthenticateServerHello(payload)) return false;
            SourceRuntimePolicy.VerifyHello(_frozenSpec, payload);
            bool changed, invalidated = false;
            lock (_lifecycleIngress)
            {
                if (_machine.Snapshot().Operation?.Id != operationId || _transportOperationId != operationId || _transportEpoch != epoch || _transportSessionId != sessionId ||
                    _machine.Snapshot().State != LifecycleState.Authenticating) return false;
                if (string.IsNullOrWhiteSpace(payload.serverLifecycleId))
                    throw new InvalidOperationException("Hello 缺少 Server lifetime 身份。");
                if (!_machine.SetProcessReceipt(_machine.CaptureLease(), new LifecycleProcessReceipt {
                    ProcessId = Math.Max(0, payload.server_pid), ServerInstanceId = payload.server_instance_id ?? "",
                    ConnectionId = sessionId, ServerVersion = payload.server_version ?? "",
                })) return false;
                changed = _serverLifetime.Length > 0 && _serverLifetime != payload.serverLifecycleId;
                if (changed && !_machine.Snapshot().Operation.ResetActivityDispatched)
                {
                    if (!_machine.TryMarkDispatched(_machine.CaptureLease(), LifecycleAction.ResetActivity)) return false;
                    PersistLifecycle();
                    if (!CanDispatch(_machine.CaptureLease()) || _machine.Snapshot().Operation.Id != operationId) return false;
                    var lifetime = UPilotServiceLifetime.Advance();
                    invalidated = true;
                    _machine.SetServiceLifetime(_machine.CaptureLease(), lifetime, activityResetVerified: true);
                }
                _serverLifetime = payload.serverLifecycleId ?? "";
            }
            // This handshake callback runs on Unity's main thread. Publish before new work admission.
            if (invalidated) PublishLifetimeChanged();
            if (!_machine.Signal(_machine.CaptureLease(), LifecycleSignal.AuthenticationSucceeded)) return false;
            PersistLifecycle(); return true;
        }

        internal bool TryCommitBridgeReady(string operationId, long epoch, string sessionId, BridgeBootstrapReceipt receipt)
        {
            lock (_lifecycleIngress)
            {
                var snapshot = _machine?.Snapshot();
                if (snapshot?.State != LifecycleState.Synchronizing || snapshot.Operation?.Id != operationId ||
                    _transportOperationId != operationId || _transportEpoch != epoch || _transportSessionId != sessionId || receipt == null ||
                    receipt.SessionId != sessionId || receipt.ConnectionEpoch != epoch ||
                    receipt.ServerLifecycleId != _serverLifetime || string.IsNullOrEmpty(receipt.BootstrapId) ||
                    string.IsNullOrEmpty(receipt.SnapshotId) || string.IsNullOrEmpty(receipt.Nonce) ||
                    !SameProjectPath(receipt.ProjectPath, CurrentProjectRoot)) return false;
                var process = snapshot.Operation.Process ?? new LifecycleProcessReceipt();
                process.ProcessId = Math.Max(0, receipt.ServerProcessId);
                process.ServerInstanceId = receipt.ServerInstanceId ?? "";
                process.BootstrapVerified = true; process.ConnectionId = sessionId;
                var lease = _machine.CaptureLease();
                if (!_machine.SetProcessReceipt(lease, process)) return false;
                try
                {
                    // The complete receipt is durable while the operation is still running.
                    // Only the main-thread protocol pump calls this method; storage never runs on a socket thread.
                    PersistLifecycle();
                    if (!CanDispatch(lease) || !_machine.Signal(lease, LifecycleSignal.BootstrapSucceeded)) return false;
                    if (snapshot.Operation.Kind == LifecycleOperationKind.Update)
                    {
                        lease = _machine.CaptureLease();
                        PersistLifecycle(); // Durable matching bootstrap before target-version admission.
                        var verifiedLease = _machine.CaptureLease();
                        if (!_machine.VerifyUpdate(verifiedLease, UPilotServerRuntimeService.BridgeRuntimeVersion?.Trim(),
                            process.ServerVersion))
                            throw new InvalidOperationException("更新后的包或运行中 Server 与原目标版本不匹配。");
                        PersistLifecycle();
                    }
                    return _machine.IsReady;
                }
                catch (Exception error) { FailLifecycle(lease, error); return false; }
            }
        }

        private void PublishLifetimeChanged()
        {
            var callbacks = ServiceLifetimeChanged;
            if (callbacks == null) return;
            foreach (Action<string> callback in callbacks.GetInvocationList())
                try { callback(UPilotServiceLifetime.Id); }
                catch (Exception error) { Logger.ReportFailure("SERVICE", "生命周期订阅者清理失败", error); }
        }

        private bool TryBeginSourceFailureCleanup(LifecycleLease lease, string reason, bool sourcePreparationFailed = false)
        {
            var snapshot = _machine.Snapshot();
            var operation = snapshot.Operation;
            if (!_machine.IsCurrent(lease) || operation?.Active != true || snapshot.State == LifecycleState.CleaningUp ||
                snapshot.State == LifecycleState.Stopping ||
                !(sourcePreparationFailed || _frozenSpec?.sourceRuntime == true) ||
                !(operation.Kind == LifecycleOperationKind.Restart ||
                  operation.Kind == LifecycleOperationKind.Repair && operation.LaunchDispatched ||
                  operation.Kind == LifecycleOperationKind.Update && operation.LaunchDispatched ||
                  operation.Kind == LifecycleOperationKind.Start && operation.LaunchDispatched)) return false;
            _frozenStopEndpoint = new StopEndpointSpec { operationId = operation.Id, projectPath = CurrentProjectRoot,
                httpPort = HttpPort, wsPort = WsPort };
            if (!_machine.Signal(lease, LifecycleSignal.CleanupRequired, reason)) return false;
            // A restart can have completed its old-process Stop before its new launch failed.
            // Cleanup has its own once-only action receipt under the same operation/deadline.
            if (_stopAction?.completed == true) _stopAction = null;
            PersistLifecycle();
            return true;
        }

        private void FailLifecycle(LifecycleLease lease, Exception error)
        {
            if (error is OperationCanceledException)
            {
                if (_machine?.IsCurrent(lease) == true)
                    _machine.Signal(lease, LifecycleSignal.Canceled, error.Message);
                return;
            }
            if (_machine?.IsCurrent(lease) == true &&
                !TryBeginSourceFailureCleanup(lease, error.Message, error is SourceRuntimePreparationException))
                _machine.Signal(lease, LifecycleSignal.Failed, error.Message);
            ReportLifecycleException(lease, error);
        }

        private void QueueLifecycleChange(LifecycleChanged change)
        {
            if (change.PreviousState != change.Snapshot.State)
                Logger.Lifecycle("fsm.changed", "FSM 状态切换 " + change.PreviousState + " -> " + change.Snapshot.State +
                    " reason=" + change.Reason + " operationId=" + change.Snapshot.Operation?.Id + " sequence=" + change.Sequence);
            ReportLifecycleTerminal(change);
            var operation = ProjectOperation(change.Snapshot);
            if (operation != null && !operation.Active)
            {
                _completedOperations[operation.id] = operation;
                if (_completedOperations.Count > 64) _completedOperations.TryRemove(_completedOperations.Keys.First(), out _);
                if (_completionCallbacks.TryGetValue(operation.id, out var callback))
                {
                    _completionCallbacks.Remove(operation.id);
                    if (operation.status == "succeeded")
                        try { callback(); } catch (Exception error) { Logger.ReportFailure("SERVER", "服务完成订阅失败", error); }
                }
            }
            if (change.Snapshot.State == LifecycleState.Ready && _machine.IsReady &&
                _machine.Snapshot().Operation?.Id == change.Snapshot.Operation?.Id)
            {
                var status = new McpServerStatus(); ApplyCurrentServerIdentity(ref status);
                status.ProcessId = change.Snapshot.Operation.Process?.ProcessId;
                status.IsRunning = status.HttpPortListening = status.WsPortListening = true;
                status.ProcessOwnership = McpProcessOwnership.CurrentUPilot;
                status.ProcessOwnershipEvidence = "项目与版本匹配，当前连接的 bootstrap 已完成";
                status.StatusQueryCompleted = true; status.StatusGeneration = _statusGeneration;
                status.LastSuccessfulStatusAtUtcMs = StopNow;
                lock (_statusLock) { _cachedStatus = status; _periodicHealthNeedsVerification = false; }
                if (_launchState != null) _launchState.readyVerified = true;
                ResumePeriodicHealthObservation();
            }
            else if (change.PreviousState == LifecycleState.Ready) PausePeriodicHealthObservation();
            try { PersistLifecycle(); } catch { /* PersistLifecycle records the error and freezes active work. */ }
            Action<LifecycleChanged> callbacks;
            lock (_subscriptionGate) callbacks = LifecycleChanged;
            if (callbacks != null) foreach (Action<LifecycleChanged> callback in callbacks.GetInvocationList())
                try { callback(change.DetachedCopy()); } catch (Exception error) { Logger.ReportFailure("SERVICE", "状态订阅者失败", error); }
            _statusNotificationPending = true;
        }

        private void DrainLifecycleNotifications()
        {
            using var profile = ProfileLifecycleNotifications.Auto();
            _machine?.DrainNotifications();
            if (_statusNotificationPending)
            {
                _statusNotificationPending = false;
                var callbacks = StatusChanged;
                if (callbacks != null) foreach (Action callback in callbacks.GetInvocationList())
                    try { callback(); } catch (Exception error) { Logger.ReportFailure("SERVICE", "状态观察者失败", error); }
            }
        }

        internal void EndMaintenanceObservation(string operationId)
        {
            if (_machine?.Snapshot().Operation?.Id == operationId) _machine.Tick(_machine.CaptureLease());
        }
    }
}
