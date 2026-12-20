// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // Composition and active-resource cleanup are business concerns, independent of socket ownership.
    internal sealed class UPilotBridgeBusinessHost : IUPilotBridgeBusinessHost
    {
        private readonly UPilotBridge _bridge;
        private readonly UPilotCompileService _compileService;
        private readonly UPilotPlayInputService _playInputService = new UPilotPlayInputService();
        private bool _resetExecuting;
        private string _resetErrors = "";
        private string _observedServiceLifetime;
        private readonly bool _subscribeLifecycle;
        private UPilotMcpServerManager _lifecycleManager;
        public UPilotPlayInputService PlayInputService => _playInputService;
        public UPilotExecutionService ExecutionService => _executionService;
        public UPilotReflectionService ReflectionService => _reflectionService;

        internal UPilotBridgeBusinessHost(UPilotBridge bridge, UPilotCompileService compileService, bool subscribeLifecycle)
        {
            _bridge = bridge;
            _compileService = compileService ?? throw new ArgumentNullException(nameof(compileService));
            _observedServiceLifetime = UPilotServiceLifetime.Id;
            _subscribeLifecycle = subscribeLifecycle;
            if (subscribeLifecycle) EditorApplication.delayCall += AttachDefaultLifecycle;
        }

        private void AttachDefaultLifecycle()
        {
            var manager = UPilotMcpServerManager.Instance;
            UPilotBridgeComposition.TryObserve("lifecycle subscription", () => AttachLifecycle(manager));
        }

        public void AttachLifecycle(UPilotMcpServerManager manager)
        {
            if (!_subscribeLifecycle || _lifecycleManager != null) return;
            EditorApplication.delayCall -= AttachDefaultLifecycle;
            _lifecycleManager = manager ?? throw new ArgumentNullException(nameof(manager));
            // Initial attachment and Domain Reload observe the current lifetime without clearing it.
            _observedServiceLifetime = UPilotServiceLifetime.Id;
            manager.ServiceLifetimeChanged += OnServiceLifetimeChanged;
            manager.LifecycleChanged += OnLifecycleChanged;
            manager.LifecycleChanged += UPilotServerRestartDiagnostics.ObserveLifecycle;
        }

        private void OnLifecycleChanged(LifecycleChanged change)
        {
            var snapshot = change.Snapshot;
            var operation = snapshot.Operation;
            var detail = $"operationId={operation?.Id} state={snapshot.State} reason={change.Reason}";
            UPilotOperationTracker.Instance.RecordSystemEvent("sys.service.state", "服务状态变化", detail,
                snapshot.State == LifecycleState.Faulted ? "failed" : snapshot.State.ToString().ToLowerInvariant());
            if (snapshot.State == LifecycleState.Synchronizing)
                UPilotStartupDiagnostics.ObserveBridgeAuthenticated(_bridge.GetStatus().SessionId);
        }

        public void RegisterCommands()
        {
            RegisterCoreCommands();
            RegisterModuleServices();
        }

        private void OnServiceLifetimeChanged(string serviceLifetime)
        {
            if (serviceLifetime == _observedServiceLifetime) return;
            _observedServiceLifetime = serviceLifetime;
            ResetActiveWork();
        }

        public void OnPlayModeStateChanged(PlayModeStateChange change) =>
            _executionService?.OnPlayModeStateChanged(change);

        // Modules are owned here; the transport never constructs or enumerates them.
        private UPilotConsoleService        _consoleService;
        private UPilotConsoleCaptureService _consoleCaptureService;
        private UPilotGameObjectService _gameObjectService;
        private UPilotSceneService      _sceneService;
        private UPilotComponentService  _componentService;
        private UPilotSnapshotService   _snapshotService;
        private UPilotAssetService      _assetService;
        private UPilotPrefabService     _prefabService;
        private UPilotMaterialService   _materialService;
        private UPilotMenuService       _menuService;
        private UPilotPackageService    _packageService;
        private UPilotTestService       _testService;
        // P2 services
        private UPilotScriptService     _scriptService;
        private UPilotExecutionService  _executionService;
        private UPilotReflectionService _reflectionService;
        private UPilotBatchService      _batchService;
        private UPilotSelectionService  _selectionService;
        private UPilotResourceService   _resourceService;
        private UPilotBuildService      _buildService;
        private UPilotDragDropService   _dragDropService;
        private UPilotKeyboardService   _keyboardService;
        private UPilotEditorService     _editorService;
        private UPilotWindowService     _windowService;
        private UPilotEditorDelayService _editorDelayService;
        private UPilotOperationService  _operationService;
        private UPilotRuntimeDiagnosticsService _runtimeDiagnosticsService;


        public string ResetActiveWork(string preservedRecoveryOwnerId = "")
        {
            if (_resetExecuting) return _resetErrors;
            _bridge.BeginActivityReset();
            _resetExecuting = true;
            try
            {
                var errors = new System.Collections.Generic.List<string>();
                void Reset(Action action)
                {
                    try { action(); }
                    catch (Exception ex)
                    {
                        errors.Add(ex.Message);
                        Logger.ReportFailure("SYSTEM", "UPilot activity reset failed", ex,
                            scope: "bridge-reset", fingerprint: action.Method.Name);
                    }
                }
                Reset(() => UPilotUpmRequestObservation.ResetAll("service_reset"));
                Reset(() => UPilotOperationTracker.Instance.AbortActive());
                Reset(() => Flow.FlowEditorModules.Current.ResetActive());
                Reset(() => _testService?.ResetActive());
                Reset(() => _snapshotService?.ResetActive());
                Reset(() => _batchService?.ResetActive());
                Reset(() => _buildService?.ResetActive());
                Reset(() => _editorDelayService?.ResetActive());
                Reset(UPilotRuntimeDiagnosticsService.ResetActive);
                Reset(() => _executionService?.HardCloseModules());
                Reset(() => _executionService?.Sessions.CloseAll());
                Reset(UPilotConsoleCaptureService.ResetActive);
                _resetErrors = string.Join("; ", errors);
                return _resetErrors;
            }
            finally { _resetExecuting = false; }
        }

        private void RegisterCoreCommands()
        {
            _bridge.Router.Register("compile.request",   HandleCompileRequestAsync);
            _bridge.Router.Register("compile.wait",      HandleCompileWaitAsync);
            _bridge.Router.Register("compile.errors.get", HandleCompileErrorsGetAsync);
            _bridge.Router.Register("playmode.set",       HandlePlayModeSetAsync);
            _bridge.Router.Register("mouse.event",        HandleMouseEventAsync);
            _bridge.Router.Register("editor.state",       HandleEditorStateAsync);
            _bridge.Router.Register("agent.reportError",  HandleAgentReportErrorAsync);
        }

        private void RegisterModuleServices()
        {
            Flow.FlowEditorModules.Current.RegisterCommands(_bridge);
            new UPilotAgentIntegrationService(_bridge).RegisterCommands();
            UPilotServiceMaintenance.Register(_bridge);
            UPilotMcpUpdateService.Register(_bridge);
            UPilotEditorRestartService.Register(_bridge);
            UPilotQueueCleanupLog.Register(_bridge);

            _consoleService = new UPilotConsoleService(_bridge);
            _consoleService.RegisterCommands();

            _consoleCaptureService = new UPilotConsoleCaptureService(_bridge);
            _consoleCaptureService.RegisterCommands();

            _gameObjectService = new UPilotGameObjectService(_bridge);
            _gameObjectService.RegisterCommands();

            _sceneService = new UPilotSceneService(_bridge);
            _sceneService.RegisterCommands();

            _componentService = new UPilotComponentService(_bridge);
            _componentService.RegisterCommands();

            _snapshotService = new UPilotSnapshotService(_bridge);
            _snapshotService.RegisterCommands();
            new UPilotFastCaptureService(_bridge).RegisterCommands();

            _assetService = new UPilotAssetService(_bridge);
            _assetService.RegisterCommands();

            _prefabService = new UPilotPrefabService(_bridge);
            _prefabService.RegisterCommands();

            _materialService = new UPilotMaterialService(_bridge);
            _materialService.RegisterCommands();

            _menuService = new UPilotMenuService(_bridge);
            _menuService.RegisterCommands();

            _packageService = new UPilotPackageService(_bridge);
            _packageService.RegisterCommands();

            _testService = UPilotTestService.AttachBridge(_bridge);
            _testService.RegisterCommands();

            _dragDropService = new UPilotDragDropService(_bridge);
            _dragDropService.RegisterCommands();

            _keyboardService = new UPilotKeyboardService(_bridge);
            _keyboardService.RegisterCommands();

            // P2 services
            _scriptService = new UPilotScriptService(_bridge);
            _scriptService.RegisterCommands();
            _executionService = new UPilotExecutionService(_bridge);
            _executionService.RegisterCommands();
            _reflectionService = new UPilotReflectionService(_bridge, _executionService);
            _reflectionService.RegisterCommands();
            _batchService = new UPilotBatchService(_bridge);
            _batchService.RegisterCommands();
            _selectionService = new UPilotSelectionService(_bridge);
            _selectionService.RegisterCommands();
            _resourceService = new UPilotResourceService(_bridge);
            _resourceService.RegisterCommands();
            _buildService = new UPilotBuildService(_bridge);
            _buildService.RegisterCommands();

            _editorService = new UPilotEditorService(_bridge);
            _editorService.RegisterCommands();

            _windowService = new UPilotWindowService(_bridge);
            _windowService.RegisterCommands();

            _editorDelayService = new UPilotEditorDelayService(_bridge);
            _editorDelayService.RegisterCommands();

            _operationService = new UPilotOperationService(_bridge);
            _operationService.RegisterCommands();

            _runtimeDiagnosticsService = new UPilotRuntimeDiagnosticsService(_bridge);
            _runtimeDiagnosticsService.RegisterCommands();


            UPilotMcpUpdateService.AdditionalAdmission = RequireIdleForMcpUpdate;
        }

        private void RequireIdleForMcpUpdate(UPilotMcpUpdateRecord record, bool beforeStop) =>
            RequireNoMcpUpdateActivity(ObserveMcpUpdateActivity(), record.updateId, beforeStop);

        // A point-in-time inventory of existing owners, never a second lifecycle authority.
        // All callers run on the Editor main thread and no probe advances its producer.
        internal EditorWorkSnapshot ObserveExtensionHostWork(string authorizedFlowRunId = null)
        {
            UPilotEditorExtensions.RequireMainThread();
            var flow = Flow.FlowEditorModules.Current.ObserveActivity();
            if (!string.IsNullOrEmpty(authorizedFlowRunId))
            {
                if (flow?.initialized != true || flow.run?.runId != authorizedFlowRunId)
                    return new EditorWorkSnapshot(false, true, "flow-plugin:original-owner-changed");
                flow = new Flow.FlowActivitySnapshot(true, false, flow.run);
            }
            var nativeTest = UPilotTestService.ObserveNativeRunnerOccupancy();
            var upm = UPilotUpmRequestObservation.Diagnostics().Any(item => !item.IsEnded);
            return AssessExtensionHostWork(flow, _testService?.ObserveActiveWork(), _buildService?.ObserveActiveWork(),
                nativeTest, BuildPipeline.isBuildingPlayer,
                UPilotUpdateService.IsCurrentRunningOperation(UPilotUpdateService.CurrentOperationId)
                    || UPilotMcpUpdateService.HasActiveWork, upm);
        }

        internal static EditorWorkSnapshot AssessExtensionHostWork(Flow.FlowActivitySnapshot flow,
            string[] tests, string[] builds, string nativeTest, bool unityBuild, bool update, bool upm)
        {
            var work = new List<string>();
            bool known = flow?.initialized == true && tests != null && builds != null
                && (nativeTest == "active" || nativeTest == "inactive");
            if (flow?.initialized != true) work.Add("flow:unknown");
            else if (flow.busy) work.Add("flow:" + (flow.run?.runId ?? "cleanup"));
            if (tests == null) work.Add("test:unknown"); else work.AddRange(tests.Select(id => "test:" + id));
            if (builds == null) work.Add("build:unknown"); else work.AddRange(builds.Select(id => "build:" + id));
            if (nativeTest != "inactive") work.Add("native-test:" + (nativeTest ?? "unknown"));
            if (unityBuild) work.Add("unity-build");
            if (update) work.Add("package-update");
            if (upm) work.Add("upm");
            return new EditorWorkSnapshot(known, work.Count != 0, string.Join(", ", work));
        }

        internal string[] ObserveMcpUpdateActivity()
        {
            var work = new List<string>();
            if (UPilotEditorExtensions.TryGetBlockingWork(out var extensionWork)) work.Add(extensionWork);
            void Add(string kind, string[] identities)
            {
                if (identities == null) { work.Add(kind + ":unknown"); return; }
                work.AddRange(identities.Select(identity => kind + ":" + identity));
            }

            var step = Flow.FlowEditorModules.Current.ObserveActivity();
            if (!step.initialized) work.Add("step:unknown");
            else if (step.busy) work.Add("step:" + (step.run?.runId ?? "cleanup"));
            if (_compileService.IsCompiling || _compileService.IsRequestCompileActive || _compileService.VerificationPending)
                work.Add("compile:" + _compileService.CompileOperationId);
            if (BuildPipeline.isBuildingPlayer) work.Add("unity-build");
            Add("build", _buildService?.ObserveActiveWork());
            Add("test", _testService?.ObserveActiveWork());
            Add("batch", _batchService?.ObserveActiveWork());
            Add("snapshot", _snapshotService?.ObserveActiveWork());
            Add("execution", _executionService?.ObserveActiveWork());
            Add("profiler", UPilotRuntimeDiagnosticsService.ObserveActiveWork());
            if (UPilotConsoleCaptureService.TryGetActiveSequenceBoundary(out var captureId, out _))
                work.Add("console-capture:" + captureId);
            if (_editorDelayService == null) work.Add("editor-delay:unknown");
            else if (_editorDelayService.HasPendingWork) work.Add("editor-delay");
            foreach (var observation in UPilotUpmRequestObservation.Diagnostics())
                if (!observation.IsEnded) work.Add("upm:" + observation.Id);

            Add("commands", ObserveMcpUpdateQueue(_bridge.ObserveQueue("")));
            {
            }
            return work.ToArray();
        }

        internal static string[] ObserveMcpUpdateQueue(BridgeQueueSnapshot snapshot)
        {
            if (snapshot == null || !snapshot.complete || snapshot.truncated || snapshot.untrackedCount != 0 ||
                snapshot.activeCount < 0 || snapshot.queuedCount < 0 || snapshot.executingCount < 0 ||
                snapshot.activeCommands == null || snapshot.activeCount != snapshot.activeCommands.Count ||
                snapshot.activeCommands.Any(command => command == null || string.IsNullOrEmpty(command.commandId)))
                return new[] { "unknown" };
            var work = snapshot.activeCommands
                .Where(command => command.commandName != "upilot.update" && command.commandName != "upilot.update.status")
                .Select(command => command.commandId ?? "unknown").ToList();
            if (snapshot.queuedCount != 0) work.Add("queued");
            if (snapshot.executingCount != 0) work.Add("executing:" + snapshot.executingCommandId);
            return work.ToArray();
        }

        internal static void RequireNoMcpUpdateActivity(IEnumerable<string> activity, string updateId, bool beforeStop)
        {
            var work = activity?.ToArray();
            if (work == null || work.Length != 0)
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_BUSY",
                    "Update requires idle business resources; no work was stopped. updateId=" + updateId +
                    "; gate=" + (beforeStop ? "before_stop" : "admission") + "; activity=" +
                    (work == null ? "unknown" : string.Join(", ", work.Take(16))));
        }

        // ──────────────────────────────── Command handlers ────────────────────────────────

        private async Task HandleCompileRequestAsync(string id, string json, CancellationToken token)
        {
            var opCtx = UPilotOperationTracker.Instance.GetContext(id);
            var command = JsonUtility.FromJson<CompileRequestMessage>(json);
            var requestId = command?.payload?.requestId ?? string.Empty;
            var diagnosticScope = "compile|" + (string.IsNullOrEmpty(command?.payload?.writeBatchId)
                ? (string.IsNullOrEmpty(requestId) ? id : requestId) : command.payload.writeBatchId);
            Logger.Log("COMPILE", $"收到 compile.request: requestId={requestId} id={id}");

            // Fast-path: already compiling
            if (_bridge.IsPlayingOrWillChangePlaymode())
            {
                await _bridge.SendErrorCoreAsync(id, "EDITOR_IN_PLAY_MODE", "Unity 正在 PlayMode 或切换 PlayMode，不能触发脚本编译", token, "compile.request", null, null, diagnosticScope);
                return;
            }

            if (_bridge.CurrentIsCompiling())
            {
                await _bridge.SendErrorCoreAsync(id, "EDITOR_BUSY", "编译进行中，请稍后重试", token, "compile.request", null, null, diagnosticScope);
                return;
            }
            opCtx?.Step("参数校验通过，准备触发编译");

            var startTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            string rejectedMode = null;
            string startFailureCode = null;
            _bridge.EnqueueTracked(id, () =>
            {
                if (!_compileService.TryBeginCompile(
                    requestId,
                    command?.payload?.writeBatchId,
                    command?.payload?.writeBatchCreatedAt ?? 0,
                    () => _bridge.PublishExecutionStateBounded("compile_queued")))
                {
                    startFailureCode = _compileService.LastStartFailureCode;
                    rejectedMode = UPilotPlayModeCompilePolicy.CurrentMode;
                    startTcs.TrySetResult(false);
                    return;
                }
                startTcs.TrySetResult(true);
            });

            var compileStarted = await startTcs.Task;
            if (!compileStarted)
            {
                var persistenceFailed = string.Equals(
                    startFailureCode,
                    "StatePersistenceFailed",
                    StringComparison.Ordinal);
                var playModeRejected = startFailureCode == "EditorInPlayMode";
                await _bridge.SendErrorCoreAsync(
                    id,
                    persistenceFailed ? "STATE_PERSISTENCE_FAILED" : playModeRejected ? "EDITOR_IN_PLAY_MODE" : "EDITOR_BUSY",
                    persistenceFailed ? "编译前状态持久化失败，未触发编译" : playModeRejected ? $"Unity 正在播放、暂停或切换模式，未触发编译；observedMode={rejectedMode}" : "编译进行中，请稍后重试",
                    token,
                    "compile.request", null, null, diagnosticScope);
                return;
            }
            Logger.CloseDiagnostics(diagnosticScope);
            Logger.Log("COMPILE", $"编译已触发，等待完成: requestId={requestId} timeout=120s");

            // compile.status / compile.started / compile.finished / compile.errors are pushed from
            // OnCompilationStarted / SendCompileFinishedMcpPushAsync for every compilation cycle.

            opCtx?.Step("等待编译完成", "超时120s");
            var compileTask = _compileService.WaitForCompileAsync();
            var waitDeadline = OperationContext.CreateWaitDeadline(120000);
            opCtx?.SetWaitingUntil(waitDeadline);
            var timeoutTask = Task.Delay(OperationContext.RemainingWaitMilliseconds(waitDeadline), token);
            var winner = await Task.WhenAny(compileTask, timeoutTask);
            opCtx?.SetPhase("executing");
            token.ThrowIfCancellationRequested();
            if (winner == timeoutTask)
            {

                // A caller timeout cannot rewrite the Unity owner or the original compile evidence.
                await _bridge.SendErrorAsync(id, "COMMAND_TIMEOUT", "编译超时", token, "compile.request");
                return;
            }

            opCtx?.Step("编译完成，发送结果");
            Logger.Log("COMPILE", $"编译完成，发送结果: requestId={requestId} errors={_compileService.LastErrorCount}");
            var accepted = new CompileAcceptedPayload
            {
                accepted = true,
                compileRequestId = requestId,
                compileOperationId = _compileService.CompileOperationId,
                writeBatchId = _compileService.WriteBatchId,
            };
            await _bridge.SendResultAsync(id, "compile.request", accepted, token);
        }

        private async Task HandleCompileErrorsGetAsync(string id, string json, CancellationToken token)
        {
            var includeWarnings = JsonUtility.FromJson<CompileErrorsGetMessage>(json)?.payload?.includeWarnings ?? false;
            var transitioned = await _bridge.ObserveCompileOnMainThreadAsync(_compileService.CompleteVerification, token).ConfigureAwait(false);
            var payload = _compileService.BuildLastCompileErrorsPayload(includeWarnings);
            if (transitioned)
            {
                await _bridge.PublishExecutionStateAsync(
                    _compileService.HasCompileErrors ? "compile_failed" : "compile_completed",
                    token).ConfigureAwait(false);
            }
            Logger.Log("COMPILE", $"compile.errors.get: errors={payload.total} requestId={payload.requestId}");
            await _bridge.SendResultAsync(id, "compile.errors.get", payload, token);
        }

        /// <summary>
        /// Wait until EditorApplication reports no script compilation (any source). Polls on main thread via EditorApplication.update.
        /// </summary>
        private async Task HandleCompileWaitAsync(string id, string json, CancellationToken token)
        {
            var opCtx = UPilotOperationTracker.Instance.GetContext(id);
            var command = JsonUtility.FromJson<CompileWaitMessage>(json);
            var timeoutMs = command?.payload?.timeoutMs ?? 300000;
            if (timeoutMs < 1000) timeoutMs = 1000;
            if (timeoutMs > 600000) timeoutMs = 600000;
            opCtx?.Step("等待编译空闲", $"timeout={timeoutMs}ms");
            Logger.Log("COMPILE", $"compile.wait 开始: timeout={timeoutMs}ms isCompiling={_bridge.CurrentIsCompiling()} id={id}");

            if (_bridge.IsPlayingOrWillChangePlaymode())
            {
                await _bridge.SendResultAsync(id, "compile.wait", new GenericOkPayload
                {
                    ok = false,
                    state = "compile_blocked",
                    status = "blocked",
                    blocked = true,
                    blockedReason = "PlayMode",
                    nextAction = "Exit PlayMode after user confirmation, then retry the compile wait.",
                    playModeState = _bridge.CachedPlayModeChangedPayload().state,
                    compilePhase = _compileService.Phase,
                }, token);
                return;
            }

            bool CompileWaitPending()
            {
                var state = UStatusService.Current;
                var activity = UStatusService.Activity(state);
                return UStatusService.IsBusy(state) && state != UStatus.Unknown && state != UStatus.Quitting;
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waitDeadline = OperationContext.CreateWaitDeadline(timeoutMs);
            var delayTask = Task.Delay(OperationContext.RemainingWaitMilliseconds(waitDeadline), token);
            var stop = false;

            void PollIdle()
            {
                if (stop) return;
                if (!CompileWaitPending())
                {
                    EditorApplication.update -= PollIdle;
                    tcs.TrySetResult(true);
                }
            }

            _bridge.EnqueueTracked(id, () =>
            {
                if (!CompileWaitPending())
                {
                    tcs.TrySetResult(true);
                    return;
                }

                opCtx?.SetWaitingUntil(waitDeadline);
                EditorApplication.update += PollIdle;
                PollIdle();
            });

            var winner = await Task.WhenAny(tcs.Task, delayTask);
            opCtx?.SetPhase("executing");
            stop = true;
            _bridge.EnqueueInfrastructureControl(() => { EditorApplication.update -= PollIdle; });
            token.ThrowIfCancellationRequested();

            if (winner == delayTask)
            {

                await _bridge.SendErrorAsync(id, "COMMAND_TIMEOUT", $"等待编译结束超时（{timeoutMs}ms）", token, "compile.wait");
                return;
            }

            Logger.Log("COMPILE", $"compile.wait 观测结束 UStatus={UStatusService.Current} id={id}");
            if (UStatusService.Current == UStatus.Unknown)
            {
                await _bridge.SendResultAsync(id, "compile.wait", new GenericOkPayload {
                    ok = false, state = "compile_unknown", status = "unknown", blocked = true,
                    blockedReason = "UnityStateUnknown", compilePhase = _compileService.Phase,
                    nextAction = "Wait for a fresh Unity state observation. This wait does not verify a compile operation.",
                    playModeState = _bridge.CachedPlayModeChangedPayload().state,
                }, token);
                return;
            }
            if (!UStatusService.IsIdle(UStatusService.Current))
            {
                await _bridge.SendResultAsync(id, "compile.wait", new GenericOkPayload
                {
                    ok = false,
                    state = "compile_blocked",
                    status = "blocked",
                    blocked = true,
                    blockedReason = UPilotEditorAdmission.BlockReason(UStatusService.Current),
                    nextAction = UStatusService.Describe(UStatusService.Current),
                    playModeState = _bridge.CachedPlayModeChangedPayload().state,
                    compilePhase = _compileService.Phase,
                }, token);
                return;
            }
            await _bridge.SendResultAsync(id, "compile.wait",
                new GenericOkPayload
                {
                    ok = true,
                    state = "compile_idle",
                    status = "ready",
                    playModeState = _bridge.CachedPlayModeChangedPayload().state,
                    compilePhase = _compileService.Phase,
                }, token);
        }

        private async Task HandlePlayModeSetAsync(string id, string json, CancellationToken token)
        {
            var command = JsonUtility.FromJson<PlayModeSetMessage>(json);
            var action = command?.payload?.action ?? "stop";

            if (action != "play" && action != "stop" && action != "pause" && action != "resume")
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", $"非法 PlayMode 动作：{action}", token, "playmode.set",
                    new ErrorDetailPayload
                    {
                        commandId = id,
                        commandName = "playmode.set",
                        commandSubmitted = false,
                        stateObserved = false,
                        changed = false,
                        writeCount = 0,
                        stage = "preflight",
                        blockedReason = "INVALID_PAYLOAD",
                        nextAction = "Use play, stop, pause, or resume.",
                        sideEffectsMayHaveOccurred = false,
                    });
                return;
            }

            if (token.IsCancellationRequested)
            {
                await _bridge.SendErrorAsync(id, "EXECUTION_CANCELLED", "PlayMode request was cancelled before it reached the main thread.",
                    CancellationToken.None, "playmode.set", new ErrorDetailPayload
                    {
                        commandId = id,
                        commandName = "playmode.set",
                        commandSubmitted = false,
                        stateObserved = false,
                        changed = false,
                        writeCount = 0,
                        stage = "cancelled",
                        nextAction = "Inspect the current PlayMode state; do not submit the cancelled request again.",
                        sideEffectsMayHaveOccurred = false,
                    });
                return;
            }

            var resultTcs = new TaskCompletionSource<GenericOkPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                if (token.IsCancellationRequested)
                {
                    resultTcs.TrySetCanceled(token);
                    return;
                }
                if (action == "play" && !EditorApplication.isPlaying)
                    UPilotPlayModeTransitions.RegisterIntent("upilot", action == "play" ? "play" : "edit",
                        command?.payload?.requestId, id, command?.payload?.operationId, command?.payload?.toolName);
                else if (action == "stop" && EditorApplication.isPlaying)
                    UPilotPlayModeTransitions.RegisterIntent("upilot", "edit",
                        command?.payload?.requestId, id, command?.payload?.operationId, command?.payload?.toolName);
                var payload = _playInputService.SetPlayMode(action);
                resultTcs.TrySetResult(payload);
            });

            GenericOkPayload result;
            try { result = await resultTcs.Task; }
            catch (OperationCanceledException)
            {
                await _bridge.SendErrorAsync(id, "EXECUTION_CANCELLED", "PlayMode request was cancelled before the state setter ran.",
                    CancellationToken.None, "playmode.set", new ErrorDetailPayload
                    {
                        commandId = id,
                        commandName = "playmode.set",
                        commandSubmitted = false,
                        stateObserved = false,
                        changed = false,
                        writeCount = 0,
                        stage = "cancelled",
                        nextAction = "Inspect the current PlayMode state; do not submit the cancelled request again.",
                        sideEffectsMayHaveOccurred = false,
                    });
                return;
            }
            if (!result.ok)
            {
                await _bridge.SendErrorAsync(id, result.blockedReason ?? "PLAYMODE_SET_REJECTED",
                    result.nextAction ?? "PlayMode request was rejected.", token, "playmode.set",
                    new ErrorDetailPayload
                    {
                        commandId = id,
                        commandName = "playmode.set",
                        commandSubmitted = false,
                        stateObserved = false,
                        changed = false,
                        writeCount = 0,
                        stage = "preflight",
                        blockedReason = result.blockedReason ?? "PLAYMODE_SET_REJECTED",
                        nextAction = result.nextAction ?? "PlayMode request was rejected.",
                        sideEffectsMayHaveOccurred = false,
                    });
                return;
            }
            result.commandId = id;
            result.stateObserved = true;
            result.commandSubmitted = true;
            var context = _bridge.BuildEditorContextPayload("playmode.set");
            result.authoritative = context.authoritative;
            result.isStale = context.isStale;
            result.confirmed = result.authoritative && !result.isStale;
            var responseToken = token.IsCancellationRequested ? CancellationToken.None : token;
            await _bridge.SendResultAsync(id, "playmode.set", result, responseToken);
            await _bridge.SendPlayModeChangedEventAsync(new PlayModeChangedPayload { state = result.state }, responseToken);
        }

        private async Task HandleMouseEventAsync(string id, string json, CancellationToken token)
        {
            UPilotWindowInputRegistry.ValidatePayload<MouseEventPayload>(json);
            var command = JsonUtility.FromJson<MouseEventMessage>(json);
            var mousePayload = command?.payload ?? new MouseEventPayload();

            var validButtons = new[] { "left", "middle", "right" };
            if (Array.IndexOf(validButtons, mousePayload.button) < 0)
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", $"非法鼠标按键：{mousePayload.button}", token, "mouse.event");
                return;
            }

            var mouseResult = await UPilotModalObserver.RunAsync(_bridge, id,
                () => _playInputService.HandleMouseEvent(mousePayload),
                escapeGenericMenu: mousePayload.escapeGenericMenu,
                target: () => UPilotWindowInputRegistry.Resolve(mousePayload.windowInstanceId));
            // The observer returns object (receipt or pending modal). JsonUtility would
            // serialize ResultMessage<object>.payload as {}, so retain the concrete wire type.
            if (mouseResult is GenericOkPayload receipt)
                await _bridge.SendResultAsync(id, "mouse.event", receipt, token);
            else if (mouseResult is ModalObservationPayload modal)
                await _bridge.SendResultAsync(id, "mouse.event", modal, token);
            else
                throw new InvalidOperationException("Unexpected mouse observation result type.");
        }

        private async Task HandleEditorStateAsync(string id, string json, CancellationToken token)
        {
            await _bridge.PublishExecutionStateAsync("editor_state_requested", token).ConfigureAwait(false);
            var payload = _bridge.BuildEditorStatePayload("editor.state");
            await _bridge.SendResultAsync(id, "editor.state", payload, token);
        }

        // ──────────────────────────────── Agent error ingestion ────────────────────────

        private async Task HandleAgentReportErrorAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<UPilotBridge.AgentReportErrorMessage>(json);
            var p   = msg?.payload ?? new UPilotBridge.AgentReportErrorPayload();

            UPilotOperationTracker.Instance.IngestAgentError(
                p.source, p.errorType, p.message, p.relatedCommandId, p.context);
            Logger.LogWarning("AGENT", $"[{p.errorType}] {p.message}");

            await _bridge.SendResultAsync(id, "agent.reportError", new GenericOkPayload { ok = true }, token);
        }


    }
}
