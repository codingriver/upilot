// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace CodingRiver.UPilot
{
    // ── Status snapshot returned to the status window ──────────────────────────
    public struct BridgeStatus
    {
        public bool IsStarted;
        public bool IsWsOpen;
        public bool IsAuthenticated;
        public bool IsStateSynchronized;
        public string SessionId;
        public long LastHeartbeatSentAt;   // unix ms, 0 = never
        public bool IsCompiling;
        public UStatus UnityStatus;
        public int  LastErrorCount;
        public string PlayModeState;
        /// <summary>服务端 session.hello 返回的可选 MCP 显示名（与 Cursor mcpServers 中 --label 一致）。</summary>
        public string McpLabel;
        /// <summary>服务端 ack 中的监听地址（与 MCP 进程实际一致）。</summary>
        public string McpServerHost;
        public int McpServerPort;
        /// <summary>MCP 服务端进程工作区绝对路径（与 Cursor 工程目录一致，由服务端 ack 提供）。</summary>
        public string McpWorkspaceAbsolutePath;
        public string AuthenticationErrorCode;
        public string AuthenticationError;
        public int ServerIdentityContractVersion;
        public long AuthenticationFailureAtUtcMs;
        public long LastConnectedAtUtcMs;
        public long LastAuthenticatedAtUtcMs;
        public long LastDisconnectedAtUtcMs;
        public string LastCloseCode;
        public string LastCloseReason;
        public long LastOversizeAtUtcMs;
        public string LastOversizeSource;
        public int LastOversizeActualBytes;
        public int LastOversizeLimitBytes;
        public int OversizeCount;
    }

    // ── Log entry ───────────────────────────────────────────────────────────────
    public readonly struct BridgeLogEntry
    {
        public readonly DateTime Time;
        public readonly string   Level; // "info" | "warn" | "error"
        public readonly string   Message;
        public readonly bool     IsWireStructured;
        public readonly string   WireDirection;
        public readonly bool     WireIsRaw;
        public readonly long     WireEnvelopeUnixMs;
        public readonly string   WireSessionId;
        public readonly string   WireName;
        public readonly string   WireType;
        public readonly string   WireId;
        public readonly string   WireDetail;

        public BridgeLogEntry(string level, string message)
        {
            Time               = DateTime.Now;
            Level              = level ?? "info";
            Message            = message ?? string.Empty;
            IsWireStructured   = false;
            WireDirection      = "";
            WireIsRaw          = false;
            WireEnvelopeUnixMs = 0;
            WireSessionId      = "";
            WireName           = "";
            WireType           = "";
            WireId             = "";
            WireDetail         = "";
        }

        public static BridgeLogEntry Wire(
            string level,
            string direction,
            bool isRaw,
            BridgeEnvelope env,
            string detail,
            string messageForFilter)
        {
            var sid = env?.sessionId ?? "";
            var nm  = env?.name ?? "";
            var tp  = env?.type ?? "";
            var id  = env?.id ?? "";
            var ts  = env != null ? env.timestamp : 0L;
            return new BridgeLogEntry(
                level ?? "info",
                messageForFilter ?? "",
                true,
                direction ?? "",
                isRaw,
                ts,
                sid,
                nm,
                tp,
                id,
                detail ?? "");
        }

        private BridgeLogEntry(
            string level,
            string message,
            bool isWireStructured,
            string wireDirection,
            bool wireIsRaw,
            long wireEnvelopeUnixMs,
            string wireSessionId,
            string wireName,
            string wireType,
            string wireId,
            string wireDetail)
        {
            Time               = DateTime.Now;
            Level              = level ?? "info";
            Message            = message ?? string.Empty;
            IsWireStructured   = isWireStructured;
            WireDirection      = wireDirection ?? "";
            WireIsRaw          = wireIsRaw;
            WireEnvelopeUnixMs = wireEnvelopeUnixMs;
            WireSessionId      = wireSessionId ?? "";
            WireName           = wireName ?? "";
            WireType           = wireType ?? "";
            WireId             = wireId ?? "";
            WireDetail         = wireDetail ?? "";
        }
    }

    public sealed partial class UPilotBridge
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileBridgeUpdate = new("UPilot.Bridge.Update");
        private static readonly Unity.Profiling.ProfilerMarker ProfileControlDrain = new("UPilot.Bridge.ControlQueue.Drain");
        private static readonly Unity.Profiling.ProfilerMarker ProfileControlExecute = new("UPilot.Bridge.ControlQueue.Execute");
        private static readonly Unity.Profiling.ProfilerMarker ProfileBusinessDrain = new("UPilot.Bridge.BusinessQueue.Drain");
        private static readonly Unity.Profiling.ProfilerMarker ProfileBusinessExecute = new("UPilot.Bridge.BusinessQueue.Execute");
        private static readonly Unity.Profiling.ProfilerMarker ProfileWatchdog = new("UPilot.Bridge.Watchdog.Check");

        public const string DefaultWsHost   = "127.0.0.1";
        public const int    DefaultWsPort   = 8765;
        public const int    DefaultHttpPort = 8011;
        private static string _projectPathHashSuffix;

        /// <summary>当前工程路径规范化后的 SHA256 前 8 字节（16 hex），用于 EditorPrefs 键后缀。</summary>
        private static string ProjectPathHashSuffix
        {
            get
            {
                if (_projectPathHashSuffix != null)
                    return _projectPathHashSuffix;

                var root = Path.GetDirectoryName(Application.dataPath) ?? Application.dataPath;
                _projectPathHashSuffix = ComputeProjectPathHash(root);

                return _projectPathHashSuffix;
            }
        }

        internal static string ComputeProjectPathHash(string root) => UPilotEditorProcess.ComputeProjectPathHash(root);

        internal const int   DefaultHeartbeatIntervalSeconds = 3;
        private const int    CachedEditorContextFreshnessMs = UPilotCacheConfig.DefaultContextStaleMs;
        private int          _heartbeatIntervalMs = DefaultHeartbeatIntervalSeconds * 1000;
        internal const int   IdentityContractVersion = 1;
        private const int    MaxLogEntries    = 1000;
        private const int    ExecutionStatePersistenceAttempts = 3;
        private const int    ExecutionStatePersistenceRetryDelayMs = 5;

        private static readonly Lazy<UPilotBridge> Lazy = new(() => new UPilotBridge());
        public static UPilotBridge Instance => Lazy.Value;

        // A feature observation never constructs the Bridge or starts any service.
        internal static EditorWorkSnapshot ObserveExistingBusinessWork(string authorizedFlowRunId = null) =>
            Lazy.IsValueCreated && Lazy.Value._businessHost is UPilotBridgeBusinessHost host
                ? host.ObserveExtensionHostWork(authorizedFlowRunId)
                : new EditorWorkSnapshot(false, true, "host-work:not-initialized");

        private readonly IUPilotBridgeBusinessHost _businessHost;
        internal bool CanStopForSoftRestart() =>
            !EditorApplication.isCompiling && !EditorApplication.isUpdating &&
            _businessHost is UPilotBridgeBusinessHost host && host.ObserveMcpUpdateActivity().Length == 0 &&
            UPilotTestService.ObserveNativeRunnerOccupancy() == "inactive";
        private readonly UPilotCompileService _compileService;
        private UPilotPlayInputService _playInputService => _businessHost?.PlayInputService;
        private readonly UPilotCommandRouter   _router            = new();

        public UPilotCompileService CompileService => _compileService;
        internal UPilotExecutionService ExecutionService => _businessHost?.ExecutionService;
        internal UPilotReflectionService ReflectionService => _businessHost?.ReflectionService;
        private readonly ConcurrentQueue<Action>   _mainThreadQueue   = new();
        private readonly ConcurrentDictionary<Action, string> _trackedQueueActions = new();
        private Dictionary<Action, Action<string>> _trackedQueueRejections;
        private readonly object _queueObservationLock = new();
        private Action _executingQueueAction;
        private readonly SemaphoreSlim             _sendLock          = new(1, 1);
        private readonly SemaphoreSlim             _heartbeatIntervalChanged = new(0, 1);
        private int _reconnectDelayMs = 1000;
        private readonly object                    _executionStatePublicationLock = new();
        private static readonly object             ExecutionStatePersistenceLock = new();
        private readonly object                    _logLock           = new();
        private readonly List<BridgeLogEntry>      _logBuffer         = new(MaxLogEntries);
        private readonly int                       _mainThreadId;

        private readonly ConcurrentQueue<Action> _controlQueue = new ConcurrentQueue<Action>();
        private volatile bool _resettingWork;
        private bool _resetExecuting;
        private volatile bool _admissionClosed;
        internal void EnqueueControl(Action action)
        {
            var origin = RequestOrigin.Value;
            _controlQueue.Enqueue(() => {
                if (origin != null && !IsOriginCurrent(origin, !origin.MaintenanceControl)) return;
                var previous = RequestOrigin.Value;
                try { RequestOrigin.Value = origin; action(); }
                finally { RequestOrigin.Value = previous; }
            });
        }

        private string GetAdmissionErrorCode(string commandName)
        {
            if (commandName == "service.restart" && RequestOrigin.Value?.MaintenanceControl == true) return null;
            if (_resetExecuting || _resettingWork) return "UPILOT_RESET_IN_PROGRESS";
            // Authentication closes admission until the main-thread handshake is applied.
            // Normal Domain Reload/reconnect is waiting, not a hard stop.
            if (!IsStateSynchronized) return "UPILOT_RECONNECT_PENDING";
            var status = UStatusService.Current;
            if (UStatusService.IsBusy(status) && !IsCompileObservation(commandName)
                && !IsDeferredPlayModeStop(commandName, RequestOrigin.Value?.ExitPlayModeControl == true, status))
                return "EDITOR_BUSY";
            return null;
        }

        private static bool IsDeferredPlayModeStop(string commandName, bool explicitStop, UStatus status) =>
            commandName == "playmode.set" && explicitStop &&
            (status == UStatus.PlayModeCompileDeferred || status == UStatus.PlayModePausedCompileDeferred);

        internal string ResetActiveWork(string preservedRecoveryOwnerId = "") =>
            ActiveWorkResetOverride != null ? ActiveWorkResetOverride(preservedRecoveryOwnerId) :
                _businessHost?.ResetActiveWork(preservedRecoveryOwnerId) ?? "Business host unavailable; active work cleanup is unverified.";

        internal void BeginActivityReset()
        {
            var rejected = new List<Action<string>>();
            lock (_queueObservationLock)
            {
                while (_mainThreadQueue.TryDequeue(out var action))
                {
                    if (_trackedQueueRejections != null && _trackedQueueRejections.TryGetValue(action, out var notify))
                    { rejected.Add(notify); _trackedQueueRejections.Remove(action); }
                }
                _trackedQueueActions.Clear();
            }
            // Completion callbacks may re-enter their owner. Never invoke them under the queue lock.
            foreach (var notify in rejected) notify("UPILOT_RESET_IN_PROGRESS");
        }

        internal void EnqueueInfrastructureControl(Action action) => _controlQueue.Enqueue(action);

        private ClientWebSocket      _ws;
        private CancellationTokenSource _cts;
        private Task                 _connectLoopTask;
        private string               _sessionId;
        private string               _mcpLabelFromServer = "";
        private string               _mcpHostFromServer = "";
        private int                  _mcpPortFromServer;
        private string               _mcpWorkspacePathFromServer = "";
        private bool                 _started;
        public bool                  IsStarted => _started;
        private bool                 _isAuthenticated;
        private string _authenticationErrorCode = "";
        private string _authenticationError = "";
        private int _serverIdentityContractVersion;
        private long _authenticationFailureAtUtcMs;
        private long _lastConnectedAtUtcMs;
        private long _lastAuthenticatedAtUtcMs;
        private long _lastDisconnectedAtUtcMs;
        private string _lastCloseCode = "";
        private string _lastCloseReason = "";
        private long _lastOversizeAtUtcMs;
        private string _lastOversizeSource = "";
        private int _lastOversizeActualBytes;
        private int _oversizeCount;
        private long                 _lastHeartbeatSentAt;
        private string               _processRole = "unknown";
        private string               _activeSceneName = string.Empty;
        private long                 _lastMainThreadPumpAt;
        private string               _lastDequeuedCommandId = string.Empty;
        private string _cachedPlayModeState => UStatusService.Snapshot.playModeState;
        private bool _cachedIsPlaying => UStatusService.Snapshot.isPlaying;
        private bool _cachedIsPaused => UStatusService.Snapshot.isPaused;
        private bool _cachedIsCompiling => UStatusService.IsCompiling(UStatusService.Current);
        private bool _cachedIsUpdating => UStatusService.Snapshot.isUpdating;
        private MaintenanceInitializationPayload _maintenanceInitialization;
        private long                 _pipelineCompileStartUtcMs;
        private string               _pipelineCompileStatusRequestId = string.Empty;
        private bool                 _pipelineCompileFromMcp;
        private string               _producerEpoch = string.Empty;
        private long                 _stateSequence;
        private string               _lastStateTransition = "startup";
        private bool                 _preReloadPublishFailed;
        private string               _wsHost = DefaultWsHost;
        private int                  _wsPort = DefaultWsPort;
        private int                  _httpPort = DefaultHttpPort;
        private volatile bool        _debugWireLogsEnabled;

        private UPilotBridge()
        {
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            // Compile snapshots are core Editor facts; business composition cannot own their lifetime.
            _compileService = UPilotCompileService.Instance;
            _producerEpoch = _compileService.ProducerEpoch;
            _compileService.LocalStateChanged += ObserveLocalCompileState;
            UPilotUserPreferences.Changed += _ => RuntimeSettingsChanged();
            UPilotProjectConfig.Changed += RuntimeSettingsChanged;
            LoadDefaultEndpoints();
            LoadHeartbeatIntervalPreference();
            ApplyTimingPreferenceChange("");
            UPilotTimingSettings.Changed += ApplyTimingPreferenceChange;
            _debugWireLogsEnabled = EditorPrefs.GetBool(UPilotPreferences.DebugWireLogsKey, false);
            Logger.SetWireLogsEnabled(_debugWireLogsEnabled);
            _businessHost = UPilotBridgeComposition.Create(this, _compileService);
            UPilotBridgeComposition.TryObserve("command registration", () => _businessHost?.RegisterCommands());
        }

        private void RuntimeSettingsChanged()
        {
            // Isolated test paths must never be published as the real user's configuration.
            if (UPilotUserPreferences.PathOverride != null || !IsStateSynchronized) return;
            ObserveLocalCompileState("runtime_settings_changed");
        }

        private void LoadDefaultEndpoints()
        {
            _wsHost = DefaultWsHost;
            _wsPort = DefaultWsPort;
            _httpPort = DefaultHttpPort;
        }

        /// <summary>The command router. Modules register handlers via Router.Register().</summary>
        public UPilotCommandRouter Router => _router;

        /// <summary>The main-thread work queue. Enqueue actions that must run on Unity's main thread.</summary>
        public ConcurrentQueue<Action> MainThreadQueue => _mainThreadQueue;

        // ── Public status API (called by status window on main thread) ──────────

        public string WsHost => _wsHost;
        public int HeartbeatIntervalSeconds
        {
            get => HeartbeatIntervalMs / 1000;
            set => UPilotTimingSettings.HeartbeatIntervalSeconds = value;
        }

        internal int HeartbeatIntervalMs => Volatile.Read(ref _heartbeatIntervalMs);
        internal int HeartbeatTimeoutMs => HeartbeatIntervalMs * 3;

        private void LoadHeartbeatIntervalPreference()
        {
            _heartbeatIntervalMs = UPilotUserPreferences.Current.HeartbeatIntervalSeconds * 1000;
        }

        internal void ResetHeartbeatIntervalToDefault()
        {
            // Project preference resets preserve the shared user's active heartbeat preference.
            ApplyTimingPreferenceChange(nameof(UPilotTimingSettings.HeartbeatIntervalSeconds));
        }

        private int _watchdogIntervalMs;
        internal int WatchdogIntervalMs => Volatile.Read(ref _watchdogIntervalMs);
        internal int ReconnectDelayMs => Volatile.Read(ref _reconnectDelayMs);
        private void ApplyTimingPreferenceChange(string name)
        {
            if (name.Length == 0 || name == nameof(UPilotTimingSettings.HeartbeatIntervalSeconds))
            {
                var milliseconds = UPilotUserPreferences.Current.HeartbeatIntervalSeconds * 1000;
                if (Interlocked.Exchange(ref _heartbeatIntervalMs, milliseconds) != milliseconds)
                    SignalHeartbeatIntervalChanged();
            }
            if (name.Length == 0 || name == nameof(UPilotTimingSettings.BridgeReconnectDelaySeconds))
            {
                var value = UPilotTimingSettings.BridgeReconnectDelaySeconds * 1000;
                Interlocked.Exchange(ref _reconnectDelayMs, value);
            }
            if (name.Length == 0 || name == nameof(UPilotTimingSettings.WatchdogIntervalSeconds))
                Interlocked.Exchange(ref _watchdogIntervalMs, UPilotTimingSettings.WatchdogIntervalSeconds * 1000);
        }

        private void SignalHeartbeatIntervalChanged()
        {
            try { _heartbeatIntervalChanged.Release(); }
            catch (SemaphoreFullException) { /* Coalesce changes until the existing loop consumes the signal. */ }
        }

        public int WsPort => _wsPort;
        public int HttpPort
        {
            get => _httpPort;
            set
            {
                if (_httpPort == value) return;
                SetProjectEndpoints(_wsHost, _wsPort, value);
                Logger.Log("NETWORK", $"设置HTTP端口: {_httpPort}");
            }
        }

        /// <summary>当前工程在 EditorPrefs 中使用的路径哈希后缀（16 位 hex），供界面提示。</summary>
        public static string WsEndpointEditorPrefsKeySuffix => ProjectPathHashSuffix;
        public bool DebugWireLogsEnabled
        {
            get => _debugWireLogsEnabled;
            set
            {
                if (_debugWireLogsEnabled == value) return;
                EditorPrefs.SetBool(UPilotPreferences.DebugWireLogsKey, value);
                ApplyVerifiedPreferences(value);
                Logger.Log("SYSTEM", value ? "调试日志已开启（通信命令收发可见）" : "调试日志已关闭");
            }
        }

        public bool VerboseLogsEnabled
        {
            get => Logger.MinLevel == Logger.LogLevel.Debug;
            [Obsolete("Use the project's outputs.logLevel in Advanced Settings.")] set { }
        }

        /// <summary>Applies preferences whose persistence has already been verified, without writing them again.</summary>
        internal void ApplyVerifiedPreferences(bool? debugWireLogs = null)
        {
            if (!debugWireLogs.HasValue || _debugWireLogsEnabled == debugWireLogs.Value) return;
            _debugWireLogsEnabled = debugWireLogs.Value;
            Logger.SetWireLogsEnabled(_debugWireLogsEnabled);
            RuntimeSettingsChanged();
        }

        /// <summary>
        /// 更新 WebSocket 地址并写入项目级 UPilot 配置。
        /// </summary>
        public void SetWsEndpoint(string host, int port)
        {
            SetProjectEndpoints(host, port, _httpPort);
        }

        public void ApplyProjectEndpoints(string wsHost, int wsPort, int httpPort)
        {
            _wsHost = string.IsNullOrWhiteSpace(wsHost) ? DefaultWsHost : wsHost.Trim();
            _wsPort = wsPort > 0 ? wsPort : DefaultWsPort;
            _httpPort = httpPort > 0 ? httpPort : DefaultHttpPort;
            Logger.Log("NETWORK", $"应用项目配置端点: ws={_wsHost}:{_wsPort} http={_httpPort}");
        }

        public void SetProjectEndpoints(string host, int wsPort, int httpPort)
        {
            UPilotProjectConfigData config;
            try
            {
                config = UPilotProjectConfig.Current;
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("NETWORK", "[UPilotPorts] 读取工程端口配置失败。", ex);
                throw;
            }
            config.mcp ??= new UPilotMcpConfig();
            config.mcp.wsHost = string.IsNullOrWhiteSpace(host) ? DefaultWsHost : host.Trim();
            config.mcp.wsPort = wsPort;
            config.mcp.httpPort = httpPort;
            UPilotProjectConfig.Save(config, updateEndpoints: true);
            ApplyProjectEndpoints(config.mcp.wsHost, wsPort, httpPort);
            UPilotAgentSetup.SyncProjectClients();
        }

        public string GetServerUrl() => $"ws://{_wsHost}:{_wsPort}";

        internal bool CurrentIsCompiling() => UStatusService.IsCompiling(UStatusService.Current);

        internal bool IsPlayingOrWillChangePlaymode() => UStatusService.Snapshot.playingOrWillChange;

        public BridgeStatus GetStatus() => new BridgeStatus
        {
            IsStarted           = _started,
            IsWsOpen            = _ws?.State == WebSocketState.Open,
            IsAuthenticated     = _isAuthenticated,
            IsStateSynchronized = IsStateSynchronized,
            SessionId           = _sessionId ?? "",
            LastHeartbeatSentAt = _lastHeartbeatSentAt,
            IsCompiling         = CurrentIsCompiling(),
            UnityStatus         = UStatusService.Current,
            LastErrorCount      = _compileService.LastErrorCount,
            PlayModeState       = CachedPlayModeChangedPayload().state,
            McpLabel            = _mcpLabelFromServer ?? "",
            McpServerHost       = string.IsNullOrEmpty(_mcpHostFromServer) ? _wsHost : _mcpHostFromServer,
            McpServerPort       = _mcpPortFromServer > 0 ? _mcpPortFromServer : _wsPort,
            McpWorkspaceAbsolutePath = _mcpWorkspacePathFromServer ?? "",
            AuthenticationErrorCode = _authenticationErrorCode,
            AuthenticationError = _authenticationError,
            ServerIdentityContractVersion = _serverIdentityContractVersion,
            AuthenticationFailureAtUtcMs = _authenticationFailureAtUtcMs,
            LastConnectedAtUtcMs = _lastConnectedAtUtcMs,
            LastAuthenticatedAtUtcMs = _lastAuthenticatedAtUtcMs,
            LastDisconnectedAtUtcMs = _lastDisconnectedAtUtcMs,
            LastCloseCode = _lastCloseCode,
            LastCloseReason = _lastCloseReason,
            LastOversizeAtUtcMs = _lastOversizeAtUtcMs,
            LastOversizeSource = _lastOversizeSource,
            LastOversizeActualBytes = _lastOversizeActualBytes,
            LastOversizeLimitBytes = MaxBridgeResponseBytes,
            OversizeCount = _oversizeCount,
        };

        public List<BridgeLogEntry> GetLogsCopy()
        {
            lock (_logLock) { return new List<BridgeLogEntry>(_logBuffer); }
        }

        public void ClearLogs()
        {
            Logger.Log("SYSTEM", "清除日志");
            lock (_logLock)
            {
                _logBuffer.Clear();
            }
        }

        internal bool IsTransportAttemptActive => IsConnectLoopAlive();
        private string _transportOperationId;

        private int GetTransportBudgetRemainingMs() =>
            LifecycleManager.GetReadyBudgetRemainingMs(_transportOperationId);

        // ── Lifecycle ───────────────────────────────────────────────────────────

        internal void TransportStartOnce()
        {
            var manager = LifecycleManager;
            UPilotBridgeComposition.TryObserve("lifecycle subscription", () => _businessHost?.AttachLifecycle(manager));
            var operation = manager.CurrentServiceOperation;
            if (operation?.Active != true || LifecycleManager.GetReadyBudgetRemainingMs(operation.id) <= 0) return;
            if (IsConnectLoopAlive()) return;
            _transportOperationId = operation.id;
            if (_started)
            {
                StartConnectLoop();
                return;
            }
            var processRole = DetermineProcessRole();
            _processRole = processRole;
            if (!IsMainEditorProcess(processRole))
            {
                Logger.LogWarning("SYSTEM", $"Bridge startup skipped: auxiliary Unity process role '{processRole}'.");
                return;
            }
            _connectFailureStreak = 0;

            CloseOrdinaryAdmission("bridge_starting");
            _boundServerLifetime = "";
            lock (ConnectionStateLock)
            {
                _started = true;
                _lastHeartbeatSentAt = 0;
                _sessionId = Guid.NewGuid().ToString("N");
                // Sequence belongs to this Bridge session; ordinary reconnect keeps it.
                _stateSequence = 0;
                _cts = new CancellationTokenSource();
            }
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            EditorApplication.pauseStateChanged += OnPauseStateChanged;
            EditorApplication.update += ProcessMainThreadQueue;
            CompilationPipeline.compilationStarted += OnCompilationStarted;
            CompilationPipeline.compilationFinished += OnCompilationFinished;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            AssemblyReloadEvents.afterAssemblyReload += OnAfterAssemblyReload;
            StartConnectLoop();
        }

        internal void TransportStop()
        {
            CloseOrdinaryAdmission("bridge_stopping");

            string stoppedSessionId;
            long stoppedEpoch;
            ClientWebSocket wsToClose;
            CancellationTokenSource cancellation;
            lock (ConnectionStateLock)
            {
                stoppedEpoch = ++_helloConnectionEpoch;
                stoppedSessionId = _sessionId;
                _started = false;
                _isAuthenticated = false;
                _admissionClosed = true;
                _pendingAuthenticationHello = null;
                wsToClose = _ws;
                _ws = null;
                cancellation = _cts;
                _cts = null;
                _lastHeartbeatSentAt = 0;
                _connectFailureStreak = 0;
                _connectLoopTask = null;
                ClearMcpServerDisplayState();
            }
            DiscardPendingHello("bridge_closing");
            UPilotUnityConfiguration.ResetStartupDelay();
            var unityPid = Process.GetCurrentProcess().Id;
            Logger.Lifecycle("bridge_stop_started", $"unityPid={unityPid} sessionId={stoppedSessionId} connectionEpoch={stoppedEpoch} {LifecycleManager.CaptureServiceShutdown().Detail}");
            try
            {
                AbortAndDisposeWebSocket(wsToClose);
                cancellation?.Cancel();
            }
            finally
            {
                EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
                EditorApplication.pauseStateChanged -= OnPauseStateChanged;
                EditorApplication.update -= ProcessMainThreadQueue;
                CompilationPipeline.compilationStarted -= OnCompilationStarted;
                CompilationPipeline.compilationFinished -= OnCompilationFinished;
                AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
                AssemblyReloadEvents.afterAssemblyReload -= OnAfterAssemblyReload;
                Logger.Lifecycle("bridge_stop_finished", $"unityPid={unityPid} sessionId={stoppedSessionId} socketAbortRequested=true started={_started}");
            }
        }

        private static void AbortAndDisposeWebSocket(ClientWebSocket ws)
        {
            if (ws == null)
                return;

            try { ws.Abort(); } catch { }
            _ = Task.Run(() =>
            {
                try { ws.Dispose(); } catch { }
            });
        }

        private double _lastWatchdogCheck;
        private uint _connectFailureStreak;

        private bool IsConnectLoopAlive()
        {
            return _connectLoopTask != null && !_connectLoopTask.IsCompleted && _cts != null && !_cts.IsCancellationRequested;
        }

        private void StartConnectLoop()
        {
            CancellationToken token;
            lock (ConnectionStateLock)
            {
                if (!_started) return;
                if (_cts == null || _cts.IsCancellationRequested) _cts = new CancellationTokenSource();
                token = _cts.Token;
            }
            Logger.LogDebug("NETWORK", $"[UPilotBridge] 执行单次 Bridge 连接；端点={GetServerUrl()} operationId={_transportOperationId}。");
            var task = ConnectLoopAsync(token);
            lock (ConnectionStateLock)
            {
                if (_started && _cts != null && _cts.Token == token) _connectLoopTask = task;
            }
            _ = WatchConnectLoopAsync(task);
        }

        private async Task WatchConnectLoopAsync(Task loopTask)
        {
            try { await loopTask.ConfigureAwait(false); }
            catch (Exception ex) { Logger.ReportFailure("NETWORK", "Bridge transport exited", ex); }
            // Manager owns retry admission. A transport completion never revives itself.
        }

        private void ProcessMainThreadQueue()
        {
            using var profile = ProfileBridgeUpdate.Auto();
            using (ProfileControlDrain.Auto())
            {
                while (_controlQueue.TryDequeue(out var control))
                {
                    try { using (ProfileControlExecute.Auto()) control(); }
                    catch (Exception ex) { Logger.ReportFailure("SYSTEM", "Control failed", ex, fingerprint: "control"); }
                }
            }
            ApplyPendingOwnedHello();
            RefreshMainThreadObservation();
            PublishReadyIfInitialized();

            if (UPilotPlayModeTransitions.ReconcileEditorUpdate(_cachedIsPlaying,
                    UStatusService.Snapshot.playingOrWillChange,
                    UStatusService.IsBusy(UStatusService.Current), _sessionId))
            {
                UPilotMcpServerManager.Instance.InvalidateStatusCache();
                if (_cts != null && !_cts.IsCancellationRequested)
                    _ = PublishExecutionStateAsync("play_mode_recovered", _cts.Token);
            }

            UPilotUnityConfiguration.Update(_started && _isAuthenticated && _ws != null &&
                _ws.State == WebSocketState.Open && !_admissionClosed && !_resettingWork &&
                !_cachedIsCompiling && !_cachedIsUpdating, _ws);

            using (ProfileBusinessDrain.Auto())
            {
                while (true)
                {
                    Action action;
                    lock (_queueObservationLock)
                    {
                        if (!_mainThreadQueue.TryDequeue(out action)) break;
                        Volatile.Write(ref _executingQueueAction, action);
                    }
                    try { using (ProfileBusinessExecute.Auto()) action(); }
                    catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested) { }
                    catch (Exception ex) { Logger.ReportFailure("SYSTEM", "Bridge main thread error", ex); }
                    finally
                    {
                        lock (_queueObservationLock)
                        {
                            Volatile.Write(ref _executingQueueAction, null);
                            _trackedQueueActions.TryRemove(action, out _);
                            _trackedQueueRejections?.Remove(action);
                        }
                    }
                }

            }

            if (UPilotStartupDiagnostics.NeedsEditorStateObservation)
            {
                var startupContext = BuildEditorContextPayload("startup-diagnostics");
                UPilotStartupDiagnostics.ObserveEditorState(
                    startupContext.ready, startupContext.authoritative, startupContext.isStale, _sessionId);
            }

            CheckWatchdog(UPilotOperationTracker.Instance, EditorApplication.timeSinceStartup);
        }

        internal void CheckWatchdog(UPilotOperationTracker tracker, double now)
        {
            if (tracker.HasActiveCommands &&
                now - _lastWatchdogCheck > WatchdogIntervalMs / 1000d)
            {
                _lastWatchdogCheck = now;
                // Watchdog observations never cancel work or restart the Editor.
                using (ProfileWatchdog.Auto()) tracker.RunWatchdog();
            }
        }

        /// <summary>
        /// 替代 <c>MainThreadQueue.Enqueue</c>，自动追踪"排队等待主线程→主线程执行中→主线程执行完毕"。
        /// </summary>
        public void EnqueueTracked(string commandId, Action action) => EnqueueTracked(commandId, action, null);

        /// <summary>When supplied, the original caller owns its rejection response and task completion.</summary>
        public void EnqueueTracked(string commandId, Action action, Action<string> onRejected)
        {
            if (_resettingWork) throw new InvalidOperationException("UPILOT_RESET_IN_PROGRESS");
            var lifetime = UPilotServiceLifetime.Id;
            var origin = RequestOrigin.Value;
            var ctx = UPilotOperationTracker.Instance.GetContext(commandId);
            ctx?.SetPhase("queued");
            ctx?.Step("排队等待主线程");

            Action tracked = () =>
            {
                if (lifetime != UPilotServiceLifetime.Id)
                { NotifyQueueRejection(commandId, onRejected, "SERVICE_LIFETIME_CHANGED"); return; }
                if (origin != null && !IsOriginCurrent(origin, !origin.MaintenanceControl))
                { NotifyQueueRejection(commandId, onRejected, "STALE_CONNECTION_ORIGIN"); return; }
                _lastDequeuedCommandId = commandId ?? string.Empty;
                ctx?.RecordMainThreadAction();
                ctx?.SetPhase("executing");
                ctx?.Step("主线程执行中");
                var previousOrigin = RequestOrigin.Value;
                try
                {
                    RequestOrigin.Value = origin;
                    var admissionError = origin == null ? null : GetAdmissionErrorCode(ctx?.CommandName);
                    if (admissionError != null)
                    {
                        ctx?.Fail(admissionError, "Editor admission changed before queued execution.", emitDiagnostic: false);
                        if (onRejected != null) NotifyQueueRejection(commandId, onRejected, admissionError);
                        else _ = SendErrorAsync(commandId, admissionError,
                                "Editor admission changed before queued execution.", origin.Token, ctx?.CommandName,
                                new ErrorDetailPayload { stage = "queued_execution", outcome = "not_executed",
                                    commandSubmitted = false, sideEffectsMayHaveOccurred = false });
                        return;
                    }
                    action();
                    ctx?.Step("主线程执行完毕");
                }
                catch (Exception ex)
                {
                    ctx?.Fail("MAIN_THREAD_ERROR", ex.Message, emitDiagnostic: false);
                    throw;
                }
                finally { RequestOrigin.Value = previousOrigin; }
            };
            lock (_queueObservationLock)
            {
                _trackedQueueActions[tracked] = commandId ?? string.Empty;
                if (onRejected != null)
                {
                    _trackedQueueRejections ??= new Dictionary<Action, Action<string>>();
                    _trackedQueueRejections[tracked] = code => NotifyQueueRejection(commandId, onRejected, code);
                }
                _mainThreadQueue.Enqueue(tracked);
            }
        }

        private static void NotifyQueueRejection(string commandId, Action<string> onRejected, string code)
        {
            if (onRejected == null) return;
            try { onRejected(code); }
            catch (Exception ex)
            {
                Logger.ReportFailure("COMMAND", "Queued rejection callback failed; commandId=" + commandId + "; code=" + code,
                    ex, "queue-rejection|" + commandId, terminal: true);
            }
        }

        internal void EnqueueUntracked(Action action)
        {
            lock (_queueObservationLock) _mainThreadQueue.Enqueue(action);
        }

        internal BridgeQueueSnapshot ObserveQueue(string excludeId)
        {
            lock (_queueObservationLock)
            {
                var queued = _mainThreadQueue.ToArray();
                var executing = Volatile.Read(ref _executingQueueAction);
                var active = UPilotOperationTracker.Instance.GetActiveCommandsSnapshot(excludeId);
                var result = new BridgeQueueSnapshot
                {
                    serviceLifecycleId = UPilotServiceLifetime.Id,
                    observedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    activeCount = active.Count,
                    executingCount = executing == null ? 0 : 1,
                    complete = true,
                };
                foreach (var pair in active.Take(200))
                    result.activeCommands.Add(new BridgeQueueCommand { commandId = pair.Key, commandName = pair.Value });
                foreach (var action in queued)
                {
                    if (_trackedQueueActions.TryGetValue(action, out var id) && !string.IsNullOrEmpty(id))
                    {
                        if (string.Equals(id, excludeId, StringComparison.Ordinal)) continue;
                        result.queuedCount++;
                        if (result.queuedCommands.Count < 200)
                            result.queuedCommands.Add(new BridgeQueueCommand { commandId = id });
                    }
                    else result.untrackedCount++;
                }
                if (executing != null && _trackedQueueActions.TryGetValue(executing, out var executingId)
                    && !string.IsNullOrEmpty(executingId))
                {
                    result.executingCommandId = executingId;
                    if (string.Equals(executingId, excludeId, StringComparison.Ordinal)) result.executingCount = 0;
                }
                else if (executing != null) result.untrackedCount++;
                result.truncated = result.activeCount > result.activeCommands.Count
                    || result.queuedCount > result.queuedCommands.Count;
                result.complete = !result.truncated && result.untrackedCount == 0;
                return result;
            }
        }
        private const int ConnectTimeoutMs = 3000;  // 连接超时 3s
        private const int SocketTaskDrainTimeoutMs = 250;

        private async Task ConnectLoopAsync(CancellationToken token)
        {
            var cycleOperationId = _transportOperationId;
            if (token.IsCancellationRequested || GetTransportBudgetRemainingMs() <= 0) return;
            var cycleSocket = new ClientWebSocket();
            long cycleEpoch = 0;
            string cycleSessionId = null;
            bool wasAuthenticated = false, published = false;
            Task recvTask = Task.CompletedTask;
            Task hbTask   = Task.CompletedTask;
            using var cycleCts = CancellationTokenSource.CreateLinkedTokenSource(token);

            try
            {
                var cycleShutdown = LifecycleManager.CaptureServiceShutdown();
                published = TryPublishConnectionCycle(cycleSocket, token, out cycleEpoch, out cycleSessionId, out wasAuthenticated);
                if (!published) return;
                var serverUrl = GetServerUrl();
                if (VerboseLogsEnabled)
                    Logger.LogDebug("NETWORK", $"WS connecting to {serverUrl} (attempt={_connectFailureStreak + 1})");

                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                connectCts.CancelAfter(Math.Max(1, Math.Min(ConnectTimeoutMs, GetTransportBudgetRemainingMs())));
                try
                {
                    await cycleSocket.ConnectAsync(new Uri(serverUrl), connectCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new Exception($"连接超时 ({ConnectTimeoutMs / 1000}s)");
                }

                LifecycleManager.ReportBridgeTransportStarted(cycleOperationId, cycleEpoch, cycleSessionId);
                uint previousFailures = 0;
                if (!TryUpdateConnectionCycle(cycleSocket, cycleEpoch, token, () =>
                {
                    _lastConnectedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    previousFailures = _connectFailureStreak;
                    _connectFailureStreak = 0;
                })) return;
                if (previousFailures > 0)
                {
                    Logger.Log("NETWORK", $"WS 重连成功（曾失败 {previousFailures} 次）");
                }
                else if (VerboseLogsEnabled)
                {
                    Logger.LogDebug("NETWORK", "WS connected");
                }

                await SendHelloAsync(cycleCts.Token, cycleSocket, cycleEpoch, cycleSessionId);
                if (!IsConnectionCycleCurrent(cycleSocket, cycleEpoch, token)) return;

                recvTask = ReceiveOwnedConnectionLoopAsync(cycleCts.Token, cycleSocket, cycleEpoch, cycleShutdown, cycleOperationId);
                hbTask   = HeartbeatLoopAsync(cycleCts.Token, cycleSocket, cycleEpoch, cycleSessionId, cycleOperationId);

                var completedTask = await Task.WhenAny(recvTask, hbTask);
                var disconnectReason = AnalyzeDisconnectReason(recvTask, hbTask, completedTask, cycleCts.Token);
                if (!TryUpdateConnectionCycle(cycleSocket, cycleEpoch, token, () =>
                {
                    _lastDisconnectedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    _isAuthenticated = false;
                })) return;
                if (!token.IsCancellationRequested)
                    Logger.ReportWarning("NETWORK", $"连接断开 endpoint={serverUrl} reason={disconnectReason}\n{completedTask.Exception}",
                        scope: "bridge-connection", fingerprint: "disconnect|" + disconnectReason);

            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!TryUpdateConnectionCycle(cycleSocket, cycleEpoch, token, () => _connectFailureStreak++)) return;
                if (ex is InitializationBudgetExpiredException expired)
                    ReportInitializationBudgetExpired(expired, GetServerUrl(), cycleSessionId, cycleEpoch);
                else
                    Logger.ReportWarning("NETWORK", $"WS 连接失败: {ex}",
                        scope: "bridge-connection", fingerprint: ex.GetType().FullName + "|" + ex.Message);

            }
            finally
            {
                if (published) RetireOwnedConnectionCycle(cycleSocket, cycleEpoch, cycleOperationId, cycleSessionId);
                if (!published) AbortAndDisposeWebSocket(cycleSocket);
                cycleCts.Cancel();

                var drainTask = Task.WhenAll(recvTask, hbTask);
                if (await Task.WhenAny(drainTask, Task.Delay(SocketTaskDrainTimeoutMs)).ConfigureAwait(false) == drainTask)
                {
                    try { await drainTask.ConfigureAwait(false); } catch { }
                }
            }

        }

        private string AnalyzeDisconnectReason(Task recvTask, Task hbTask, Task completedTask, CancellationToken token)
        {
            if (token.IsCancellationRequested)
                return "Bridge主动停止(CancellationToken)";

            if (completedTask == recvTask)
            {
                if (recvTask.IsFaulted)
                {
                    var ex = recvTask.Exception?.InnerException ?? recvTask.Exception;
                    if (ex is WebSocketException wsEx)
                        return $"WebSocket接收异常: {wsEx.WebSocketErrorCode} — {wsEx.Message}";
                    return $"接收循环异常: {ex?.Message}";
                }
                if (recvTask.IsCanceled)
                    return "接收循环被取消";

                // recvTask completed normally → server closed or WS state changed
                var wsState = _ws?.State;
                if (wsState == WebSocketState.CloseReceived || wsState == WebSocketState.Closed)
                    return $"服务端主动关闭连接(wsState={wsState})";
                return $"接收循环正常退出(wsState={wsState}，可能服务端断开)";
            }

            if (completedTask == hbTask)
            {
                if (hbTask.IsFaulted)
                {
                    var ex = hbTask.Exception?.InnerException ?? hbTask.Exception;
                    if (ex is WebSocketException wsEx)
                        return $"心跳发送失败: {wsEx.WebSocketErrorCode} — {wsEx.Message}";
                    return $"心跳循环异常: {ex?.Message}";
                }
                if (hbTask.IsCanceled)
                    return "心跳循环被取消";
                return $"心跳循环退出(wsState={_ws?.State}，可能WS已关闭)";
            }

            return "未知断开原因";
        }

        internal sealed class InitializationBudgetExpiredException : TimeoutException
        {
            internal readonly int RemainingBudgetMs;
            internal readonly long OriginalDeadlineTick, ReadyRecoveryDeadlineUtcMs;
            internal InitializationBudgetExpiredException(int remainingBudgetMs, long originalDeadlineTick, long readyRecoveryDeadlineUtcMs)
                : base("Bridge initialization budget expired.")
            {
                RemainingBudgetMs = remainingBudgetMs;
                OriginalDeadlineTick = originalDeadlineTick;
                ReadyRecoveryDeadlineUtcMs = readyRecoveryDeadlineUtcMs;
            }
        }

        internal static void ReportInitializationBudgetExpired(InitializationBudgetExpiredException failure,
            string endpoint, string sessionId, long epoch, string diagnosticScope = "bridge-connection")
        {
            Logger.ReportFailure("NETWORK", $"Bridge initialization failed: endpoint={endpoint} sessionId={sessionId} " +
                $"connectionEpoch={epoch} remainingBudgetMs={failure.RemainingBudgetMs} " +
                $"originalDeadlineTick={failure.OriginalDeadlineTick} readyRecoveryDeadlineUtcMs={failure.ReadyRecoveryDeadlineUtcMs} (0=unavailable); " +
                "Inspect the original service recovery failure; the original budget has not been renewed.",
                failure, scope: diagnosticScope, fingerprint: "initialization_budget_expired|" + endpoint + "|" + failure.ReadyRecoveryDeadlineUtcMs);
        }

        private async Task SendHelloAsync(CancellationToken token, ClientWebSocket socket, long epoch, string sessionId)
        {
            var projectRoot = UPilotMcpServerManager.UnityProjectRoot;
            var readyBudgetMs = GetTransportBudgetRemainingMs();
            if (readyBudgetMs <= 0)
                throw new InitializationBudgetExpiredException(readyBudgetMs, _readyDeadlineTick,
                    LifecycleManager.GetReadyRecoveryDeadlineUtcMs());
            var helloId = "h-" + Guid.NewGuid().ToString("N");
            if (!TryUpdateConnectionCycle(socket, epoch, token, () => {
                _readyHelloId = helloId;
                _readyProjectPath = projectRoot;
                _readyDeadlineTick = Stopwatch.GetTimestamp() + (long)(readyBudgetMs * (double)Stopwatch.Frequency / 1000);
            }, sessionId)) return;
            var msg = new HelloMessage
            {
                id = helloId,
                type = "hello",
                name = "session.hello",
                payload = new HelloPayload
                {
                    identityContractVersion = IdentityContractVersion,
                    supportsSoftRestart = true,
                    bridgeReadyContractVersion = BridgeReadyContractVersion,
                    readyBudgetMs = readyBudgetMs,
                    heartbeatIntervalMs = HeartbeatIntervalMs,
                    bridgeVersion = UPilotServerRuntimeService.BridgeRuntimeVersion,
                    unityVersion = Application.unityVersion,
                    projectPath = projectRoot,
                    platform = Application.platform == RuntimePlatform.OSXEditor ? "macos" :
                        Application.platform == RuntimePlatform.LinuxEditor ? "linux" : "windows",
                    processId = Process.GetCurrentProcess().Id,
                    processCreatedAt = GetCurrentProcessCreatedAt(),
                    processRole = _processRole,
                },
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                sessionId = sessionId,
            };
            await SendConnectionJsonAsync(JsonUtility.ToJson(msg), token, socket, epoch);
        }

        internal static string DetermineProcessRole() => UPilotEditorProcess.DetermineProcessRole();
        internal static bool IsMainEditorProcess() => UPilotEditorProcess.IsMainEditorProcess();
        internal static bool IsMainEditorProcess(string processRole) =>
            string.Equals(processRole, "mainEditor", StringComparison.Ordinal);
        internal static string DetermineProcessRoleFromArguments(bool isBatchMode, bool isAssetImportWorker, string[] args) =>
            UPilotEditorProcess.DetermineProcessRoleFromArguments(isBatchMode, isAssetImportWorker, args);
        internal static long GetCurrentProcessCreatedAt() => UPilotEditorProcess.GetCurrentProcessCreatedAt();

        private async Task HeartbeatLoopAsync(CancellationToken token, ClientWebSocket socket, long epoch,
            string sessionId, string operationId)
        {
            int consecutiveFailures = 0;
            while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                bool synchronized, initializationExpired = false, ownerRevoked = false;
                ConnectionOrigin heartbeatOrigin;
                lock (ConnectionStateLock)
                {
                    if (!IsConnectionCycleCurrentLocked(socket, epoch, token) ||
                        sessionId != _sessionId || operationId != _transportOperationId) return;
                    synchronized = IsStateSynchronized;
                    if (!synchronized)
                    {
                        ownerRevoked = !LifecycleManager.TryGetBridgeInitializationBudget(
                            operationId, epoch, sessionId, out var remainingMs);
                        initializationExpired = !ownerRevoked && remainingMs <= 0;
                    }
                    // Hello may update lifetime metadata. Capture it only after the original
                    // socket/epoch/session/operation has been checked under this same lock.
                    heartbeatOrigin = CaptureOrigin(token);
                }
                if (!synchronized)
                {
                    if (initializationExpired)
                    {
                        var failure = new TimeoutException("Bridge initialization did not complete within its original budget.");
                        if (FailBootstrap(heartbeatOrigin, "bootstrap_timeout", failure)) throw failure;
                        // Hello or admission may have changed after observation. Recheck the
                        // original cycle before deciding whether it still owns initialization.
                        continue;
                    }
                    if (ownerRevoked)
                    {
                        // Returning completes WhenAny and retires the socket. Let the original
                        // receive loop/Manager cancel this cycle after pending reload controls.
                        await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                        return;
                    }
                    await Task.Delay(100, token).ConfigureAwait(false);
                    continue;
                }
                try
                {
                    if (!IsOriginCurrent(heartbeatOrigin)) continue;
                    if (!TryBuildExecutionState("heartbeat", out var heartbeatPayload))
                    {
                        consecutiveFailures++;
                        await _heartbeatIntervalChanged.WaitAsync(HeartbeatIntervalMs, token).ConfigureAwait(false);
                        continue;
                    }
                    var hb = new HeartbeatMessage
                    {
                        id = $"hb-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                        type = "heartbeat",
                        name = "session.heartbeat",
                        payload = heartbeatPayload,
                        timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        sessionId = sessionId,
                    };
                    if (!await SendOriginJsonAsync(JsonUtility.ToJson(hb), token, heartbeatOrigin, true)) return;
                    if (!TryUpdateConnectionCycle(socket, epoch, token,
                        () => _lastHeartbeatSentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) return;
                    consecutiveFailures = 0;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    consecutiveFailures++;
                    if (consecutiveFailures >= 3)
                    {
                        throw new Exception($"Heartbeat failed {consecutiveFailures} times consecutively, forcing reconnect", ex);
                    }
                }
                await _heartbeatIntervalChanged.WaitAsync(HeartbeatIntervalMs, token).ConfigureAwait(false);
            }
        }

        private void ClearMcpServerDisplayState()
        {
            _mcpLabelFromServer = "";
            _mcpHostFromServer = "";
            _mcpPortFromServer = 0;
            _mcpWorkspacePathFromServer = "";
        }

        private string FormatMcpServerHintForLog()
        {
            var host = string.IsNullOrEmpty(_mcpHostFromServer) ? _wsHost : _mcpHostFromServer;
            var port = _mcpPortFromServer > 0 ? _mcpPortFromServer : _wsPort;
            var endpoint = $"{host}:{port}";
            var head = !string.IsNullOrEmpty(_mcpLabelFromServer)
                ? $"MCP「{_mcpLabelFromServer}」· {endpoint}"
                : $"MCP {endpoint}";
            if (!string.IsNullOrEmpty(_mcpWorkspacePathFromServer))
                return $"{head}  |  工作区 {_mcpWorkspacePathFromServer}";
            return head;
        }

        private Task ReceiveLoopAsync(CancellationToken token) =>
            ReceiveConnectionLoopAsync(token, _ws, Interlocked.Read(ref _helloConnectionEpoch), LifecycleManager.CaptureServiceShutdown());

        private Task ReceiveConnectionLoopAsync(CancellationToken token, ClientWebSocket receivingSocket,
            long receivingEpoch, UPilotMcpServerManager.ServiceShutdownSnapshot receivingShutdown) =>
            ReceiveOwnedConnectionLoopAsync(token, receivingSocket, receivingEpoch, receivingShutdown, _transportOperationId);

        private async Task ReceiveOwnedConnectionLoopAsync(CancellationToken token, ClientWebSocket receivingSocket,
            long receivingEpoch, UPilotMcpServerManager.ServiceShutdownSnapshot receivingShutdown, string receivingOperationId)
        {
            var buffer = new byte[65536];
            var sb = new StringBuilder();

            while (!token.IsCancellationRequested && receivingSocket?.State == WebSocketState.Open)
            {
                sb.Clear();
                WebSocketReceiveResult result;
                do
                {
                    // ConfigureAwait(false)：确保 ReceiveAsync 回调在线程池上立即执行，
                    // 不等 Unity 主线程 SynchronizationContext 的下一个 frame
                    result = await receivingSocket.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        var closeStatus = result.CloseStatus?.ToString() ?? "Unknown";
                        var closeDesc = result.CloseStatusDescription ?? "";
                        LifecycleManager.ReportBridgeTransportLost(receivingOperationId, receivingEpoch,
                            _sessionId, "socket_close:" + closeStatus);
                        if (!TryUpdateConnectionCycle(receivingSocket, receivingEpoch, token, () =>
                        {
                            _lastCloseCode = result.CloseStatus.HasValue ? ((int)result.CloseStatus.Value).ToString() : "unknown";
                            _lastCloseReason = closeDesc.Length > 256 ? closeDesc.Substring(0, 256) : closeDesc;
                            _lastDisconnectedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        })) return;
                        Logger.Lifecycle("socket_close_received", $"operationId={receivingOperationId} " +
                            $"connectionEpoch={receivingEpoch} closeStatus={closeStatus} description={closeDesc}");
                        return;
                    }
                    sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                } while (!result.EndOfMessage);

                var json = sb.ToString();

                // ── 消息组装完成后立即同步写日志，不等后续 await 调度 ──────────────
                var envelope = JsonUtility.FromJson<BridgeEnvelope>(json);
                if (envelope != null) LogInboundCommand(envelope, json);

                // Keep receiving while a command waits on Unity's main thread or
                // performs a long background operation. Blocking this loop also
                // blocks ClientWebSocket from answering server ping frames.
                var commandTask = HandleReceivedMessageAsync(json, envelope, token, receivingSocket, receivingEpoch, receivingShutdown);
                _ = commandTask.ContinueWith(
                    completed => { var ignored = completed.Exception; },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
            }
        }

        private Task HandleMessageJsonAsync(string json, BridgeEnvelope envelope, CancellationToken token) =>
            HandleReceivedMessageAsync(json, envelope, token, _ws, Interlocked.Read(ref _helloConnectionEpoch), LifecycleManager.CaptureServiceShutdown());

        private async Task HandleReceivedMessageAsync(string json, BridgeEnvelope envelope, CancellationToken token,
            ClientWebSocket receivingSocket, long receivingEpoch, UPilotMcpServerManager.ServiceShutdownSnapshot receivingShutdown)
        {
            // envelope 已在 ReceiveLoopAsync 中解析并写日志，此处直接使用
            if (envelope == null) return;

            // Handle hello result → authenticate
            if (envelope.type == "result" && envelope.name == "session.hello")
            {
                try { ReceiveHelloResult(json, envelope, token, receivingSocket, receivingEpoch, receivingShutdown); }
                catch (Exception ex)
                {
                    Logger.ReportFailure("BRIDGE", $"hello_receive_failed sessionId={envelope.sessionId} connectionEpoch={receivingEpoch}", ex,
                        scope: "hello|" + envelope.sessionId);
                    try { receivingSocket?.Abort(); } catch { }
                }
                return;
            }

            if (!IsConnectionCycleCurrent(receivingSocket, receivingEpoch, token) || envelope.sessionId != _sessionId) return;
            if (TryHandleReadinessControl(json, envelope, token, receivingSocket, receivingEpoch)) return;
            if (TryReceiveModuleInventory(json, envelope, receivingSocket, receivingEpoch)) return;

            // Absorb heartbeats from server
            if (envelope.type == "heartbeat" ||
                string.Equals(envelope.name, "session.heartbeat", StringComparison.OrdinalIgnoreCase)) return;

            // Only process commands with a bounded request identity.
            if (envelope.type != "command" || string.IsNullOrEmpty(envelope.id) || envelope.id.Length > 256) return;

            var origin = CaptureOrigin(token);
            origin.MaintenanceControl = IsMaintenanceControl(json, envelope);
            origin.ExitPlayModeControl = envelope.name == "playmode.set"
                && JsonUtility.FromJson<PlayModeSetMessage>(json)?.payload?.action == "stop";
            RequestOrigin.Value = origin;
            CommandOrigins[envelope.id] = origin;

            // Guard: require authentication
            if (!_isAuthenticated)
            {
                var resetting = _resetExecuting || _resettingWork;
                var waitingForHello = !resetting && IsInfrastructureReadWaitingForHello(
                    json, envelope, token, receivingSocket, receivingEpoch);
                resetting = _resetExecuting || _resettingWork;
                // Hello can finish on the main thread while the read is classified.
                if (!_isAuthenticated || resetting)
                {
                    waitingForHello &= !resetting;
                    var code = resetting ? "UPILOT_RESET_IN_PROGRESS" :
                        waitingForHello ? "UPILOT_RECONNECT_PENDING" : "INTERNAL_ERROR";
                    var message = resetting ? "UPilot hard stop is in progress." :
                        waitingForHello ? "UPilot 等待当前连接的 hello 在主线程完成应用。" : "会话未认证";
                    await SendErrorAsync(envelope.id, code, message, token, envelope.name,
                        waitingForHello || resetting ? new ErrorDetailPayload
                        {
                            stage = resetting ? "service_reset" : "hello_apply",
                            outcome = "not_executed", commandSubmitted = false, sideEffectsMayHaveOccurred = false,
                            nextAction = waitingForHello
                                ? "Observe the original operation identity; only this read-only query may retry within its original deadline."
                                : "Observe the original service maintenance identity; do not replay the command.",
                        } : null);
                    return;
                }
            }

            var id = envelope.id;
            if (!string.Equals(envelope.name, "upilot_flow.results", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Log("COMMAND", $"Received {envelope.name} id={id}");
            }

            try
            {
                var admissionError = GetAdmissionErrorCode(envelope.name);
                if (admissionError != null)
                {
                    var message = admissionError == "UPILOT_RESET_IN_PROGRESS"
                        ? "UPilot hard stop is in progress."
                        : admissionError == "UPILOT_RECONNECT_PENDING" ? "UPilot 等待当前连接握手完成。"
                        : UStatusService.IsBusy(UStatusService.Current) ? UStatusService.Describe(UStatusService.Current)
                        : "编译流程尚未完成，等待原编译结果核验。";
                    await SendErrorAsync(id, admissionError, message, token, envelope.name);
                    return;
                }
                if (!await _router.TryHandleAsync(envelope.name, id, json, token))
                {
                    Logger.LogWarning("COMMAND", $"Unknown command: {envelope.name}");
                    await SendErrorAsync(id, "COMMAND_NOT_FOUND", $"未注册命令：{envelope.name}", token, envelope.name);
                }
            }
            catch (OperationCanceledException ex) when (IsExpectedCommandCancellation(ex, token,
                () => IsOriginCurrent(origin, !origin.MaintenanceControl)))
            {
                throw;
            }
            catch (Exception ex)
            {
                if (CommandResultAlreadyReported(id))
                {
                    Logger.ReportFailure("COMMAND", $"Post-result exception cmd={envelope.name} id={id}", ex, id);
                    return;
                }

                try
                {
                    await SendErrorAsync(id, "INTERNAL_ERROR", $"命令处理异常：{ex.Message}", token, envelope.name, errorDetail: null, exception: ex);
                }
                catch (OperationCanceledException sendCancellation) when (IsExpectedCommandCancellation(sendCancellation, token,
                    () => IsOriginCurrent(origin, !origin.MaintenanceControl)))
                {
                    throw;
                }
                catch (Exception sendEx)
                {
                    Logger.ReportFailure("COMMAND", $"Failed to report command exception: {envelope.name} id={id}", sendEx, id);
                }
            }
        }

        private static bool CommandResultAlreadyReported(string commandId)
        {
            var entries = UPilotOperationTracker.Instance.GetEntriesCopy();
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                if (entries[i].CommandId == commandId)
                    return entries[i].ResultReported;
            }
            return false;
        }

        // ──────────────────────────────── Legacy command registration ────────────────────────────────

        [Serializable] public class AgentReportErrorMessage { public AgentReportErrorPayload payload; }
        [Serializable]
        public class AgentReportErrorPayload
        {
            public string source = "agent";
            public string errorType = "";
            public string message = "";
            public string relatedCommandId = "";
            public string context = "";
        }

        // ──────────────────────────────── Send helpers ────────────────────────────────

        private const int MaxBridgeResponseBytes = 4 * 1024 * 1024;

        private void RecordOversize(string source, int actualBytes)
        {
            _lastOversizeAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _lastOversizeSource = source?.Length > 128 ? source.Substring(0, 128) : source ?? "";
            _lastOversizeActualBytes = actualBytes;
            System.Threading.Interlocked.Increment(ref _oversizeCount);
        }
        private static int ResponseBytes(string value) => Encoding.UTF8.GetByteCount(value);

        private async Task SendBoundedErrorAsync(string id, string commandName, string code,
            string message, long actualBytes, CancellationToken token, bool resultWasProduced = false)
        {
            var error = new ErrorMessage
            {
                id = id,
                name = "command.error",
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                sessionId = OriginForSend(id, token, true)?.SessionId ?? string.Empty,
                payload = new ErrorPayload
                {
                    code = code,
                    message = message.Length > 512 ? message.Substring(0, 512) : message,
                    detail = new ErrorDetailPayload
                    {
                        commandId = id,
                        commandName = commandName,
                        actualBytes = actualBytes,
                        limitBytes = MaxBridgeResponseBytes,
                        outcome = "unknown",
                        // A produced result cannot prove absence of business side effects.
                        commandSubmitted = resultWasProduced,
                        sideEffectsMayHaveOccurred = resultWasProduced,
                        stage = resultWasProduced ? "response_serialization" : "",
                        replayAttempted = false,
                        responseTruncated = true,
                        nextAction = "Observe the original command or operation identity; do not replay its start.",
                    },
                },
            };
            var json = JsonUtility.ToJson(error);
            if (ResponseBytes(json) > 8192)
                throw new InvalidDataException("Bridge error identity exceeds diagnostic frame budget.");
            if (await SendOriginJsonAsync(json, token, OriginForSend(id, token, true), false))
                UPilotOperationTracker.Instance.GetContext(id)?.MarkReported(true);
            CommandOrigins.TryRemove(id, out _);
        }

        public async Task SendResultAsync<TPayload>(string id, string name, TPayload payload, CancellationToken token)
        {
            var origin = OriginForSend(id, token, true);
            var timing = UPilotOperationTracker.Instance.GetTimingSnapshot(id);
            var result = new ResultMessage<TPayload>
            {
                id = id,
                name = name,
                payload = payload,
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                sessionId = origin?.SessionId ?? string.Empty,
                timing = timing,
                context = BuildEditorContextPayload("bridge-response"),
            };
            var serializeWatch = Stopwatch.StartNew();
            var json = JsonUtility.ToJson(result);
            serializeWatch.Stop();
            timing.serializationMs = serializeWatch.ElapsedMilliseconds;
            if (timing.serializationMs > 0)
                json = JsonUtility.ToJson(result);
            var size = ResponseBytes(json);
            if (size > MaxBridgeResponseBytes)
            {
                RecordOversize("tool result", size);
                UPilotOperationTracker.Instance.GetContext(id)?.Fail("BRIDGE_RESPONSE_TOO_LARGE", "Result exceeds Bridge message limit.");
                await SendBoundedErrorAsync(id, name, "BRIDGE_RESPONSE_TOO_LARGE",
                    "Result exceeds Bridge message limit; outcome unknown.", size, token, resultWasProduced: true);
                return;
            }
            if (await SendOriginJsonAsync(json, token, origin, origin?.MaintenanceControl != true))
                UPilotOperationTracker.Instance.GetContext(id)?.MarkReported(false);
            CommandOrigins.TryRemove(id, out _);
        }

        public async Task SendEventAsync<TPayload>(string id, string name, TPayload payload, CancellationToken token)
        {
            var origin = OriginForSend(id, token, false);
            var evt = new EventMessage<TPayload>
            {
                id = id,
                name = name,
                payload = payload,
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                sessionId = origin?.SessionId ?? string.Empty,
            };
            var json = JsonUtility.ToJson(evt);
            var size = ResponseBytes(json);
            if (size > MaxBridgeResponseBytes)
            {
                RecordOversize(name, size);
                var diagnostic = new EventMessage<BridgeOversizeEventPayload>
                {
                    id = id, name = "bridge.payload_oversize", sessionId = origin?.SessionId ?? string.Empty,
                    timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    payload = new BridgeOversizeEventPayload { sourceEvent = name, actualBytes = size,
                        limitBytes = MaxBridgeResponseBytes },
                };
                json = JsonUtility.ToJson(diagnostic);
            }
            await SendOriginJsonAsync(json, token, origin, true).ConfigureAwait(false);
        }

        public async Task SendErrorAsync(string id, string code, string message, CancellationToken token,
            string commandName = "")
        {
            await SendErrorAsync(id, code, message, token, commandName, null);
        }

        public Task SendErrorAsync(string id, string code, string message, CancellationToken token,
            string commandName, ErrorDetailPayload errorDetail) =>
            SendErrorAsync(id, code, message, token, commandName, errorDetail, null);

        public Task SendErrorAsync(string id, string code, string message, CancellationToken token,
            string commandName, ErrorDetailPayload errorDetail, Exception exception)
            => SendErrorCoreAsync(id, code, message, token, commandName, errorDetail, exception, null);

        internal async Task SendErrorCoreAsync(string id, string code, string message, CancellationToken token,
            string commandName, ErrorDetailPayload errorDetail, Exception exception, string diagnosticScope)
        {
            ReportCommandError(id, commandName, code, message, exception, diagnosticScope);
            var origin = OriginForSend(id, token, true);
            if (errorDetail != null)
            {
                errorDetail.commandId = id;
                errorDetail.commandName = commandName;
            }
            var timing = UPilotOperationTracker.Instance.GetTimingSnapshot(id);
            var err = new ErrorMessage
            {
                id = id,
                name = "command.error",
                payload = new ErrorPayload
                {
                    code = code,
                    message = message,
                    detail = errorDetail ?? new ErrorDetailPayload { commandId = id, commandName = commandName },
                },
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                sessionId = origin?.SessionId ?? string.Empty,
                timing = timing,
                context = IsStateSynchronized ? BuildEditorContextPayload("bridge-error") : null,
            };
            var serializeWatch = Stopwatch.StartNew();
            var json = JsonUtility.ToJson(err);
            serializeWatch.Stop();
            timing.serializationMs = serializeWatch.ElapsedMilliseconds;
            if (timing.serializationMs > 0)
                json = JsonUtility.ToJson(err);
            var size = ResponseBytes(json);
            if (size > MaxBridgeResponseBytes)
            {
                UPilotOperationTracker.Instance.GetContext(id)?.Fail(code, message.Length > 512 ? message.Substring(0, 512) : message);
                await SendBoundedErrorAsync(id, commandName, code, message, size, token);
                return;
            }
            if (await SendOriginJsonAsync(json, token, OriginForSend(id, token, true), false))
                UPilotOperationTracker.Instance.GetContext(id)?.MarkReported(true);
            CommandOrigins.TryRemove(id, out _);
        }

        internal static void ReportCommandError(string id, string commandName, string code, string message,
            Exception exception = null, string diagnosticScope = null)
        {
            // Cancellation is a normal terminal result. Cleanup faults have their own error code.
            if (code == "EXECUTION_CANCELLED" || code == "OPERATION_CANCELLED") return;
            string context = $"[{code}] {message} cmd={commandName} id={id}";
            bool expected = code == "INVALID_PARAMS" || code == "INVALID_PAYLOAD" || code == "EDITOR_BUSY" ||
                code == "EDITOR_IN_PLAY_MODE" || code == "COMMAND_NOT_FOUND" || code == "TEST_SELECTORS_INVALID" || code == "UPILOT_RECONNECT_PENDING";
            if (expected)
                Logger.ReportWarning("COMMAND", context + (exception == null ? "" : "\n" + exception),
                    scope: diagnosticScope ?? id,
                    fingerprint: commandName + "|" + code + "|" + message);
            else
                Logger.ReportFailure("COMMAND", context, exception, id, terminal: true);
        }

        internal EditorContextPayload GetEditorExecutionContext(string source, out CompileErrorsPayload compile)
        {
            compile = _compileService.BuildLastCompileErrorsPayload();
            return BuildEditorContextFromCompile(source, compile);
        }

        internal EditorContextPayload GetEditorExecutionContext(string source) => BuildEditorContextPayload(source);

        internal EditorContextPayload BuildEditorContextPayload(string source) =>
            BuildEditorContextFromCompile(source, _compileService.BuildLastCompileErrorsPayload());

        // Main-thread polling consumes the existing Editor/compile owners, not diagnostic DTOs.
        internal bool IsAutomaticUpdateEditorContextEligible() => UPilotUpdateService.AutomaticUpdateEligible(UStatusService.Snapshot, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        // Unity facts have one owner; Bridge never samples or persists a second copy.
        private (long UpdatedAt, bool Authoritative, string PlayModeState, bool IsPlaying,
            bool IsPaused, bool IsCompiling, bool IsUpdating) ReadEditorFacts(long now, UStatusSnapshot state = null)
        {
            state ??= UStatusService.Snapshot;
            return (state.observedAt, UStatusService.IsFresh(state, now), state.playModeState,
                state.isPlaying, state.isPaused,
                UStatusService.IsCompiling(state.status), state.isUpdating);
        }

        private EditorContextPayload BuildEditorContextFromCompile(string source, CompileErrorsPayload compile)
        {
            string sessionId, snapshotId;
            long sequence;
            lock (ConnectionStateLock)
            {
                sessionId = _sessionId;
                sequence = _stateSequence;
                snapshotId = BuildSnapshotId();
            }
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var unityState = UStatusService.Snapshot;
            var facts = ReadEditorFacts(now, unityState);
            var updatedAt = facts.UpdatedAt;
            var connected = _started && _isAuthenticated && _ws != null && _ws.State == WebSocketState.Open;
            var authoritative = facts.Authoritative;
            var playModeState = facts.PlayModeState;
            var editorIsCompiling = facts.IsCompiling;
            var compilePhase = compile.phase ?? "idle";
            var isCompiling = editorIsCompiling;
            var blockedReason = string.Empty;
            var nextAction = string.Empty;
            if (!connected || !authoritative)
            {
                blockedReason = connected ? "EditorContextStale" : "UnityDisconnected";
                nextAction = "Wait for a live authoritative Editor response before mutating the Editor.";
            }
            else if (!UStatusService.IsIdle(unityState.status))
            {
                blockedReason = UPilotEditorAdmission.BlockReason(unityState.status);
                nextAction = UStatusService.Describe(unityState.status);
            }
            else if (playModeState == "play" || playModeState == "pause")
            {
                blockedReason = "PlayMode";
                nextAction = "Use a mode-compatible operation, or explicitly request a mode change.";
            }
            else if (playModeState != "edit")
            {
                blockedReason = "EditorModeUnknown";
                nextAction = "Wait for an authoritative stable Editor mode.";
            }
            var legacy = UStatusService.LegacySnapshot(unityState);
            return new EditorContextPayload
            {
                runtimeSettings = UPilotUserPreferences.PathOverride == null ? new RuntimeSettingsPayload {
                    debugWireLogs = _debugWireLogsEnabled,
                    userSettingsJson = JsonUtility.ToJson(UPilotUserPreferences.Current.ToData()),
                    userSettingsPath = UPilotUserSettings.ConfigPath,
                    projectSettingsJson = UPilotProjectConfig.RuntimeSettingsJson,
                    projectSettingsValid = UPilotProjectConfig.IsValid,
                    projectSettingsError = UPilotProjectConfig.LoadErrorCode
                } : null,
                uStatus = legacy.status.ToString(),
                unityState = legacy,
                uStatusName = unityState.status.ToString(),
                uStatusSnapshot = unityState,
                playModeTransition = UPilotPlayModeTransitions.Current,
                flowReset = (CodingRiver.UPilot.Flow.FlowEditorModules.Current as CodingRiver.UPilot.Flow.IFlowResetStateSource)?.ObserveFlowReset(),
                flowDeadline = (CodingRiver.UPilot.Flow.FlowEditorModules.Current as CodingRiver.UPilot.Flow.IFlowDeadlineStateSource)?.ObserveFlowDeadline(),
                heartbeatIntervalMs = HeartbeatIntervalMs,
                stateContractVersion = 3,
                projectId = ProjectPathHashSuffix,
                producerEpoch = _producerEpoch,
                sequence = sequence,
                snapshotId = snapshotId,
                transition = _lastStateTransition,
                observedAt = now,
                connected = connected,
                authoritative = authoritative,
                isStale = !authoritative,
                ready = connected && authoritative && string.IsNullOrEmpty(blockedReason),
                blocked = !string.IsNullOrEmpty(blockedReason),
                blockedReason = blockedReason,
                nextAction = nextAction,
                source = source ?? "bridge",
                sessionId = sessionId ?? string.Empty,
                updatedAt = updatedAt,
                contextUpdatedAt = updatedAt,
                playModeState = playModeState,
                isPlaying = facts.IsPlaying,
                isPaused = facts.IsPaused,
                isCompiling = isCompiling,
                isUpdating = facts.IsUpdating,
                maintenanceInitialization = _maintenanceInitialization,
                compileStatus = compile.status,
                compileEvidence = compile.compileEvidence,
                compilePhase = compilePhase,
                compileEvidenceUnavailableReason = compile.evidenceUnavailableReason,
                compileStartupObservation = compile.startupObservation,
                compileRequestId = compile.requestId,
                compileOperationId = compile.compileOperationId,
                originatingCommandRequestId = compile.requestId,
                writeBatchId = compile.writeBatchId,
                writeBatchCreatedAt = compile.writeBatchCreatedAt,
                compileOrigin = compile.compileOrigin,
                terminal = compile.terminal,
                verificationPending = compile.verificationPending,
                errorsVerified = compile.errorsVerified,
                lastCompileRequestedAt = compile.lastCompileRequestedAt,
                lastCompileStartedAt = compile.lastCompileStartedAt,
                lastCompilerFinishedAt = compile.lastCompilerFinishedAt,
                lastCompileVerifiedAt = compile.lastCompileVerifiedAt,
                lastTerminalCompileAt = compile.lastTerminalCompileAt,
                reloadId = compile.reloadId,
                domainReloadObserved = compile.domainReloadObserved,
                compileStartedAt = compile.startedAt,
                compileFinishedAt = compile.finishedAt,
                lastProgressAt = compile.lastProgressAt,
                activeScene = _activeSceneName ?? string.Empty,
                lastMainThreadPumpAt = _lastMainThreadPumpAt,
                mainThreadQueueDepth = _mainThreadQueue.Count,
                lastDequeuedCommandId = _lastDequeuedCommandId ?? string.Empty,
                processId = Process.GetCurrentProcess().Id,
                processCreatedAt = GetCurrentProcessCreatedAt(),
            };
        }

        private string BuildSnapshotId() => $"{_sessionId}:{_stateSequence}";

        private EditorExecutionStatePayload BuildExecutionStatePayload(string transition)
        {
            var compile = _compileService.BuildLastCompileErrorsPayload();
            EditorContextPayload context;
            // Capture the session and cursor in memory; persist outside the connection lock.
            lock (ConnectionStateLock)
            {
                _lastStateTransition = transition ?? "snapshot";
                _stateSequence++;
                context = BuildEditorContextFromCompile("editor.execution_state", compile);
            }
            return new EditorExecutionStatePayload
            {
                uStatus = context.uStatus,
                unityState = context.unityState,
                uStatusName = context.uStatusName,
                uStatusSnapshot = context.uStatusSnapshot,
                runtimeSettings = context.runtimeSettings,
                stateContractVersion = context.stateContractVersion,
                heartbeatIntervalMs = context.heartbeatIntervalMs,
                projectId = context.projectId,
                producerEpoch = context.producerEpoch,
                sequence = context.sequence,
                snapshotId = context.snapshotId,
                transition = context.transition,
                observedAt = context.observedAt,
                connected = context.connected,
                authoritative = context.authoritative,
                isStale = context.isStale,
                ready = context.ready,
                blocked = context.blocked,
                blockedReason = context.blockedReason,
                nextAction = context.nextAction,
                source = context.source,
                sessionId = context.sessionId,
                updatedAt = context.updatedAt,
                contextUpdatedAt = context.contextUpdatedAt,
                playModeState = context.playModeState,
                playModeTransition = context.playModeTransition,
                flowReset = context.flowReset,
                flowDeadline = context.flowDeadline,
                isPlaying = context.isPlaying,
                isPaused = context.isPaused,
                isCompiling = context.isCompiling,
                isUpdating = context.isUpdating,
                maintenanceInitialization = context.maintenanceInitialization,
                compileStatus = context.compileStatus,
                compileEvidence = context.compileEvidence,
                compilePhase = context.compilePhase,
                compileEvidenceUnavailableReason = context.compileEvidenceUnavailableReason,
                compileStartupObservation = context.compileStartupObservation,
                compileRequestId = context.compileRequestId,
                compileOperationId = context.compileOperationId,
                originatingCommandRequestId = context.originatingCommandRequestId,
                writeBatchId = context.writeBatchId,
                writeBatchCreatedAt = context.writeBatchCreatedAt,
                compileOrigin = context.compileOrigin,
                terminal = context.terminal,
                verificationPending = context.verificationPending,
                errorsVerified = context.errorsVerified,
                lastCompileRequestedAt = context.lastCompileRequestedAt,
                lastCompileStartedAt = context.lastCompileStartedAt,
                lastCompilerFinishedAt = context.lastCompilerFinishedAt,
                lastCompileVerifiedAt = context.lastCompileVerifiedAt,
                lastTerminalCompileAt = context.lastTerminalCompileAt,
                reloadId = context.reloadId,
                domainReloadObserved = context.domainReloadObserved,
                pendingWriteBatchId = context.pendingWriteBatchId,
                compileDeferredReason = context.compileDeferredReason,
                compileStartedAt = context.compileStartedAt,
                compileFinishedAt = context.compileFinishedAt,
                lastProgressAt = context.lastProgressAt,
                activeScene = context.activeScene,
                lastMainThreadPumpAt = context.lastMainThreadPumpAt,
                mainThreadQueueDepth = context.mainThreadQueueDepth,
                lastDequeuedCommandId = context.lastDequeuedCommandId,
                processId = context.processId,
                processCreatedAt = context.processCreatedAt,
                errorCount = compile.total,
                warningCount = compile.warningCount,
                preReloadPublishFailed = _preReloadPublishFailed,
            };
        }

        // The protocol envelope is a read-only composition of Unity and service observations.
        // Only UStatusService writes EditorExecutionState.json.
        private bool TryBuildExecutionState(string transition, out EditorExecutionStatePayload payload)
        {
            lock (_executionStatePublicationLock) payload = BuildExecutionStatePayload(transition);
            return true;
        }

        internal async Task<bool> PublishExecutionStateAsync(string transition, CancellationToken token)
        {
            if (RequestOrigin.Value != null && !IsOriginCurrent(RequestOrigin.Value)) return false;
            RequestOrigin.Value ??= CaptureOrigin(token);
            if (!TryBuildExecutionState(transition, out var payload)) return false;
            if (!IsStateSynchronized) return true;
            await SendEventAsync(
                $"evt-editor-execution-state-{payload.snapshotId}",
                "editor.execution_state", payload, token).ConfigureAwait(false);
            return true;
        }

        internal bool PublishExecutionStateBounded(string transition, int timeoutMs = 100)
        {
            if (!TryBuildExecutionState(transition, out var payload)) return false;
            if (!IsStateSynchronized) return true;
            try
            {
                using var timeout = new CancellationTokenSource(Math.Max(1, timeoutMs));
                SendEventAsync(
                    $"evt-editor-execution-state-{payload.snapshotId}",
                    "editor.execution_state", payload, timeout.Token)
                    .ConfigureAwait(false).GetAwaiter().GetResult();
                return true;
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("NETWORK", $"Publish {transition} failed", ex, fingerprint: "execution-state-publish|" + transition);
                return false;
            }
        }

        internal EditorStatePayload BuildEditorStatePayload(string source)
        {
            var context = BuildEditorContextPayload(source);
            return new EditorStatePayload
            {
                uStatus = context.uStatus,
                unityState = context.unityState,
                uStatusName = context.uStatusName,
                uStatusSnapshot = context.uStatusSnapshot,
                connected = context.connected,
                authoritative = context.authoritative,
                isStale = context.isStale,
                ready = context.ready,
                blocked = context.blocked,
                blockedReason = context.blockedReason,
                nextAction = context.nextAction,
                source = context.source,
                sessionId = context.sessionId,
                updatedAt = context.updatedAt,
                isCompiling = context.isCompiling,
                isUpdating = context.isUpdating,
                maintenanceInitialization = context.maintenanceInitialization,
                compileStatus = context.compileStatus,
                compileEvidence = context.compileEvidence,
                compilePhase = context.compilePhase,
                compileEvidenceUnavailableReason = context.compileEvidenceUnavailableReason,
                compileStartupObservation = context.compileStartupObservation,
                playModeState = context.playModeState,
                activeScene = context.activeScene,
            };
        }

        private async Task SendEditorStateEventAsync(CancellationToken token)
        {
            RequestOrigin.Value ??= CaptureOrigin(token);
            await PublishExecutionStateAsync(
                string.Equals(_compileService.Phase, "verifying", StringComparison.OrdinalIgnoreCase)
                    ? "domain_reload_recovered"
                    : "connected_snapshot",
                token).ConfigureAwait(false);
            var payload = BuildEditorStatePayload("editor.state.event");
            await SendEventAsync(
                $"evt-editor-state-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                "editor.state", payload, token);

            // After reconnect, proactively send current compile errors snapshot.
            // Even if _lastErrors is empty (cleared by domain reload), this tells
            // the Python side there are no errors, overriding any stale cache.
            if (!CurrentIsCompiling())
            {
                var errorsPayload = _compileService.BuildLastCompileErrorsPayload();
                await SendEventAsync(
                    $"evt-compile-errors-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                    "compile.errors", errorsPayload, token);
                if (await ObserveCompileOnMainThreadAsync(_compileService.CompleteVerification, token).ConfigureAwait(false))
                {
                    await PublishExecutionStateAsync(
                        _compileService.HasCompileErrors ? "compile_failed" : "compile_completed",
                        token).ConfigureAwait(false);
                }
            }
        }

        /// <summary>Push editor.state only (no compile.errors) — used around compile start/end to avoid duplicate error snapshots.</summary>
        private async Task SendEditorStateOnlyAsync(CancellationToken token)
        {
            if (_ws?.State != WebSocketState.Open || !_isAuthenticated) return;
            var payload = BuildEditorStatePayload("editor.state.event");
            await SendEventAsync(
                $"evt-editor-state-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                "editor.state", payload, token);
        }

        internal PlayModeChangedPayload CachedPlayModeChangedPayload()
        {
            return new PlayModeChangedPayload { state = _cachedPlayModeState };
        }

        internal async Task SendPlayModeChangedEventAsync(
            PlayModeChangedPayload payload,
            CancellationToken token)
        {
            await SendEventAsync(
                $"evt-playmode-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                "playmode.changed",
                payload ?? CachedPlayModeChangedPayload(),
                token);
        }

        private void OnPauseStateChanged(PauseState change)
        {
            // Read actual Editor facts; the notification/request is not a state source.
            _lastMainThreadPumpAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (_cts == null || _cts.IsCancellationRequested) return;
            _ = PublishExecutionStateAsync("pause_state_changed", _cts.Token);
        }

        private void OnPlayModeStateChanged(PlayModeStateChange change)
        {
            UPilotPlayModeTransitions.Observe(change, _sessionId);
            _lastMainThreadPumpAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Persist and bounded-publish the start before project callbacks can block
            // the main thread or a domain unload destroys the outgoing async send.
            if (change == PlayModeStateChange.ExitingEditMode || change == PlayModeStateChange.ExitingPlayMode)
                PublishExecutionStateBounded("play_mode_changed");
            Logger.Log("SYSTEM", $"PlayMode 状态变更: {change}");
            if (change == PlayModeStateChange.EnteredPlayMode || change == PlayModeStateChange.EnteredEditMode)
                UPilotMcpServerManager.Instance.InvalidateStatusCache();
            UPilotBridgeComposition.TryObserve("playmode observation", () => _businessHost?.OnPlayModeStateChanged(change));
            _lastMainThreadPumpAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            UPilotOperationTracker.Instance.RecordSystemEvent(
                "sys.playmode.changed", "PlayMode状态变更",
                $"state={change}");
            if (_cts == null || _cts.IsCancellationRequested) return;
            var payload = _playInputService?.CurrentPlayModeChangedPayload();
            if (payload != null)
            {
                payload.transition = UPilotPlayModeTransitions.Current;
            }
            _ = PublishExecutionStateAsync("play_mode_changed", _cts.Token);
            if (payload == null) return;
            _ = SendPlayModeChangedEventAsync(payload, _cts.Token);
        }

        private static string GetFocusStateString()
        {
            try
            {
                var fw = EditorWindow.focusedWindow;
                if (fw != null)
                    return $"focused({fw.GetType().Name})";
                return "unfocused";
            }
            catch
            {
                return "unknown";
            }
        }

        private void OnBeforeAssemblyReload()
        {
            Logger.Log("NETWORK", "[UPilotBridge] Domain Reload 即将卸载脚本域，Bridge 当前连接将断开。");
            var focus = GetFocusStateString();
            var isCompiling = CurrentIsCompiling();
            var reloadOrigin = CaptureOrigin(CancellationToken.None);
            CloseOrdinaryAdmission("domain_reload");
            reloadOrigin = CaptureOrigin(CancellationToken.None);
            _preReloadPublishFailed = !PublishExecutionStateBounded("domain_reload_starting") ||
                !string.IsNullOrEmpty(UStatusService.PersistenceError);
            UPilotOperationTracker.Instance.RecordSystemEvent(
                "sys.domain.reload.start", "Domain Reload开始",
                $"ws={(_ws?.State == WebSocketState.Open ? "连接中" : "未连接")} 认证={(_isAuthenticated ? "是" : "否")} 编译={(isCompiling ? "是" : "否")}");
            if (_ws?.State == WebSocketState.Open && _isAuthenticated)
            {
                try
                {
                    var payload = new DomainReloadPayload
                    {
                        uStatus = UStatusService.LegacySnapshot(UStatusService.Snapshot).status.ToString(),
                        unityState = UStatusService.LegacySnapshot(UStatusService.Snapshot),
                        uStatusName = UStatusService.Current.ToString(),
                        uStatusSnapshot = UStatusService.Snapshot,
                        phase = "starting",
                        isCompiling = isCompiling,
                        playModeState = CachedPlayModeChangedPayload().state,
                        compilePhase = _compileService?.Phase ?? "domain_reload",
                        compileRequestId = _compileService?.LastRequestId ?? string.Empty,
                    };
                    // Synchronous send — we must complete before the domain unloads
                    var msg = new EventMessage<DomainReloadPayload>
                    {
                        id = $"evt-domain-reload-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                        name = "domain_reload.starting",
                        payload = payload,
                        timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        sessionId = _sessionId,
                    };
                    var json = JsonUtility.ToJson(msg);
                    Logger.LogNetwork("NETWORK",
                        $"sessionId={_sessionId} | name=domain_reload.starting | type=event | id={msg.id} | (sync)", isSend: true);
                    using var timeout = new CancellationTokenSource(100);
                    SendOriginJsonAsync(json, timeout.Token, reloadOrigin, false).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Logger.ReportFailure("NETWORK", "Send domain_reload.starting failed", ex);
                }
            }
        }

        private void OnAfterAssemblyReload()
        {
            var focus = GetFocusStateString();
            UPilotOperationTracker.Instance.RecordSystemEvent(
                "sys.domain.reload.done", "Domain Reload完成",
                $"Bridge={(_started ? "运行中" : "已停止")} 焦点={focus}");

            // The Editor-owned CompileService has already restored and normalized its evidence.
        }

        private void OnCompilationStarted(object context)
        {
            if (UPilotDiagnosticModuleService.IsCompilationContext(context)) return;
            _pipelineCompileStartUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _pipelineCompileFromMcp = _compileService.IsRequestCompileActive && !string.IsNullOrEmpty(_compileService.LastRequestId);
            _pipelineCompileStatusRequestId = _pipelineCompileFromMcp
                ? _compileService.LastRequestId
                : $"editor-{_pipelineCompileStartUtcMs}";
            var focus = GetFocusStateString();
            UPilotOperationTracker.Instance.RecordSystemEvent(
                "sys.compile.start", "Unity编译开始",
                $"ws={(_ws?.State == WebSocketState.Open ? "连接中" : "未连接")} 焦点={focus}");
            var tok = _cts?.Token ?? CancellationToken.None;
            PublishExecutionStateBounded("compile_started");
            _ = SendCompileStartedMcpPushAsync(tok);
        }

        private async Task SendCompileStartedMcpPushAsync(CancellationToken token)
        {
            RequestOrigin.Value ??= CaptureOrigin(token);
            await SendCompilePipelineEventAsync(
                "compile.pipeline.started",
                new CompilePipelinePayload
                {
                    phase = "started",
                    source = "pipeline",
                    startedAt = _pipelineCompileStartUtcMs,
                    durationMs = 0,
                },
                token);

            if (_ws?.State != WebSocketState.Open || !_isAuthenticated) return;

            CompileStatusPayload startedStatus;
            if (_pipelineCompileFromMcp)
                startedStatus = _compileService.BuildStartedStatusPayload(_compileService.LastRequestId);
            else
                startedStatus = new CompileStatusPayload
                {
                    requestId = _pipelineCompileStatusRequestId,
                    status = "started",
                    errorCount = 0,
                    warningCount = 0,
                    startedAt = _pipelineCompileStartUtcMs,
                    finishedAt = 0,
                };

            await SendEventAsync(
                $"evt-compile-status-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                "compile.status",
                startedStatus,
                token);

            var lifeStarted = new CompileLifecyclePayload
            {
                phase = "started",
                requestId = _pipelineCompileStatusRequestId,
                source = _pipelineCompileFromMcp ? "mcp" : "editor",
                startedAt = startedStatus.startedAt,
                finishedAt = 0,
                errorCount = 0,
                warningCount = 0,
                durationMs = 0,
            };
            await SendEventAsync(
                $"evt-compile-started-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                "compile.started",
                lifeStarted,
                token);
            await SendEditorStateOnlyAsync(token);
        }

        private void OnCompilationFinished(object context)
        {
            if (UPilotDiagnosticModuleService.IsCompilationContext(context)) return;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var duration = now - _pipelineCompileStartUtcMs;
            if (duration < 0) duration = 0;
            var focus = GetFocusStateString();
            UPilotOperationTracker.Instance.RecordSystemEvent(
                "sys.compile.done", "Unity编译完成",
                $"耗时={duration}ms errors={_compileService.LastErrorCount} ws={(_ws?.State == WebSocketState.Open ? "连接中" : "未连接")} 焦点={focus}");
            var tok = _cts?.Token ?? CancellationToken.None;
            _ = PublishExecutionStateAsync("compiler_finished", tok);
            _ = SendCompilePipelineEventAsync(
                "compile.pipeline.finished",
                new CompilePipelinePayload
                {
                    phase = "finished",
                    source = "pipeline",
                    startedAt = _pipelineCompileStartUtcMs,
                    durationMs = duration,
                },
                tok);

            EnqueueUntracked(() =>
            {
                _ = SendCompileFinishedMcpPushAsync(tok, duration);
            });

            // Local compilation must never start a Bridge explicitly stopped by the user.
        }

        private async Task SendCompileFinishedMcpPushAsync(CancellationToken token, long pipelineDurationMs)
        {
            RequestOrigin.Value ??= CaptureOrigin(token);
            if (_ws?.State != WebSocketState.Open || !_isAuthenticated) return;

            var finishedPayload = _compileService.BuildFinishedStatusPayload(_pipelineCompileStatusRequestId);
            await SendEventAsync(
                $"evt-compile-status-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                "compile.status",
                finishedPayload,
                token);

            var dur = finishedPayload.finishedAt > 0 && finishedPayload.startedAt > 0
                ? finishedPayload.finishedAt - finishedPayload.startedAt
                : pipelineDurationMs;
            var lifeFinished = new CompileLifecyclePayload
            {
                phase = "finished",
                requestId = _pipelineCompileStatusRequestId,
                source = _pipelineCompileFromMcp ? "mcp" : "editor",
                startedAt = finishedPayload.startedAt,
                finishedAt = finishedPayload.finishedAt,
                errorCount = finishedPayload.errorCount,
                warningCount = finishedPayload.warningCount,
                durationMs = dur,
            };
            await SendEventAsync(
                $"evt-compile-finished-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                "compile.finished",
                lifeFinished,
                token);

            await SendCompileFinishedSnapshotAsync(token);
            await SendEditorStateOnlyAsync(token);
        }

        private async Task SendCompilePipelineEventAsync(string eventName, CompilePipelinePayload payload, CancellationToken token)
        {
            if (_ws?.State != WebSocketState.Open || !_isAuthenticated) return;
            try
            {
                await SendEventAsync(
                    $"evt-{eventName}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                    eventName,
                    payload,
                    token);
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("COMPILE", $"Send {eventName} failed", ex, fingerprint: eventName);
            }
        }

        private async Task SendCompileFinishedSnapshotAsync(CancellationToken token)
        {
            RequestOrigin.Value ??= CaptureOrigin(token);
            try
            {
                if (CurrentIsCompiling())
                {
                    Logger.Log("COMPILE", "Compile snapshot skipped: still compiling");
                    return;
                }

                var errorsPayload = _compileService.BuildLastCompileErrorsPayload();
                await SendEventAsync(
                    $"evt-compile-errors-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
                    "compile.errors", errorsPayload, token);
                Logger.Log("COMPILE", $"Compile errors sent: {errorsPayload.total}");
                if (errorsPayload.total > 0)
                {
                    if (await ObserveCompileOnMainThreadAsync(_compileService.CompleteVerification, token).ConfigureAwait(false))
                        await PublishExecutionStateAsync("compile_failed", token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("COMPILE", "Send compile.errors failed", ex);
            }
        }

        private Task SendConnectionJsonAsync(string json, CancellationToken token, ClientWebSocket socket, long epoch) =>
            SendFrameAsync(json, token, socket, epoch, null, false);

        private async Task<bool> SendFrameAsync(string json, CancellationToken token, ClientWebSocket socket, long epoch,
            ConnectionOrigin origin, bool requireReady)
        {
            lock (ConnectionStateLock)
            {
                if (token.IsCancellationRequested || epoch != _helloConnectionEpoch || !ReferenceEquals(socket, _ws) ||
                    (origin != null && !IsOriginCurrentLocked(origin, requireReady))) return false;
            }
            if (socket == null || socket.State != WebSocketState.Open) return false;
            var bytes = Encoding.UTF8.GetBytes(json);
            if (bytes.Length > MaxBridgeResponseBytes)
                throw new InvalidDataException("Bridge message exceeds the 4 MiB send limit.");
            LogOutboundCommand(json);
            await _sendLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lock (ConnectionStateLock)
                {
                    if (token.IsCancellationRequested || epoch != _helloConnectionEpoch || !ReferenceEquals(socket, _ws) ||
                        (origin != null && !IsOriginCurrentLocked(origin, requireReady))) return false;
                }
                if (socket.State != WebSocketState.Open) return false;
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
                return true;
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private void LogInboundCommand(BridgeEnvelope envelope, string json)
        {
            if (!_debugWireLogsEnabled || envelope == null) return;
            var type = string.IsNullOrEmpty(envelope.type) ? "(unknown)" : envelope.type;
            if (type == "heartbeat" ||
                string.Equals(envelope.name, "session.heartbeat", StringComparison.OrdinalIgnoreCase)) return;
            if (string.Equals(envelope.name, "upilot_flow.results", StringComparison.OrdinalIgnoreCase)) return;

            var payload = UPilotWireJson.StripEnvelopeForDisplay(json);
            Logger.LogNetwork("NETWORK",
                $"sessionId={envelope.sessionId} | name={envelope.name} | type={envelope.type} | id={envelope.id} | {payload}",
                isSend: false);
        }

        private void LogOutboundCommand(string json)
        {
            if (!_debugWireLogsEnabled || string.IsNullOrEmpty(json)) return;
            var envelope = JsonUtility.FromJson<BridgeEnvelope>(json);
            if (envelope == null) return;
            var type = string.IsNullOrEmpty(envelope.type) ? "(unknown)" : envelope.type;
            if (type == "heartbeat") return;
            if (string.Equals(envelope.name, "upilot_flow.results", StringComparison.OrdinalIgnoreCase)) return;

            var payload = UPilotWireJson.StripEnvelopeForDisplay(json);
            Logger.LogNetwork("NETWORK",
                $"sessionId={envelope.sessionId} | name={envelope.name} | type={envelope.type} | id={envelope.id} | {payload}",
                isSend: true);
        }
    }
}
