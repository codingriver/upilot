// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    // Detached status projection of an operation and its OS effect receipt.
    [Serializable]
    internal sealed class ServiceStopObservationRecord
    {
        public string id, project, lifetime, origin, requestId = "", ownerOperationId = "", status = "", reason = "";
        public long startedAt, deadline, endedAt, monotonicStartedAt;
        public bool dispatched, processesExited, portsAvailable;
        public int httpPort, wsPort, unityPid, intervalMs;
        public int[] processIds = Array.Empty<int>();
        public string maintenanceId = "", shutdownOwnerId = "", pendingTerminationDiagnostic = "";
        internal bool Active => status == "observing";
        internal bool PreventsAutomaticUpdateRetry(string operationId) => ownerOperationId == operationId && status != "succeeded";
        internal string EndMessage => status == "succeeded" ? "Server 进程退出和端口释放已核实" : "Server 停止未完成";
        internal string StartMessage => "停止服务；operationId=" + id;
        internal string TerminalMessage => EndMessage + "；" + reason;
    }
    public sealed partial class UPilotMcpServerManager
    {
        [Serializable]
        private sealed class StopActionReceipt
        {
            public string operationId, projectPath;
            public int httpPort, wsPort;
            public int[] processIds = Array.Empty<int>();
            public long[] handles = Array.Empty<long>();
            // Darwin has no PID-safe termination handle. These are the original OS creation
            // identities to observe, even after a lost HTTP response or a Domain Reload.
            public bool macAuthenticatedStop;
            public long[] createdAtTicks = Array.Empty<long>();
            public string serverInstanceId, serverLifecycleId;
            public int[] attempted = Array.Empty<int>();
            public string[] selectedFailures = Array.Empty<string>();
            public bool dispatched, handlesTransferred, exited, portsReleased, completed, cleanup;
        }
        private StopActionReceipt _stopAction;
        internal Func<ServerStopScope, IEnumerable<int>, long, ServerStopDiscovery> StopDiscoveryOverride;
        internal Action<ServerStopTarget> StopTerminationOverride;
        internal bool HasActiveStopObservation => _machine?.Snapshot().State == LifecycleState.Stopping ||
            _machine?.Snapshot().State == LifecycleState.CleaningUp;
        internal bool StopBlocksAutomaticRecovery => _machine?.Snapshot().State == LifecycleState.Faulted ||
            CurrentServiceOperation?.kind == "stop";
        internal ServiceStopObservationRecord StopObservation
        {
            get
            {
                var operation = CurrentServiceOperation;
                if (operation == null || (operation.kind != "stop" && operation.kind != "restart" && operation.kind != "update" && operation.kind != "repair")) return null;
                var action = _stopAction?.operationId == operation.id ? _stopAction : null;
                return new ServiceStopObservationRecord { id = operation.id, requestId = operation.id,
                    project = operation.projectPath, lifetime = _machine.Snapshot().ServiceLifetime,
                    status = HasActiveStopObservation ? "observing" : !operation.Active && operation.status != "succeeded"
                        ? operation.status : action?.completed == true ? "succeeded" : operation.status,
                    reason = operation.error, startedAt = operation.startedAt, deadline = operation.deadline,
                    endedAt = operation.endedAt, httpPort = action?.httpPort ?? HttpPort, wsPort = action?.wsPort ?? WsPort,
                    dispatched = operation.stopDispatched, processesExited = action?.exited == true,
                    portsAvailable = action?.portsReleased == true, processIds = action?.processIds ?? Array.Empty<int>() };
            }
        }

        // Return the accepted identity before callers persist their package-update handoff.
        // Repeated requests observe the original receipt and its frozen budget.
        internal LifecycleAdmission BeginUpdateStop(UPilotServerStopOrigin origin, string updateOperationId,
            long parentDeadlineUtcMs = 0, bool previouslyAttempted = false, LifecycleUpdateSpec update = null)
        {
            if (string.IsNullOrWhiteSpace(updateOperationId))
                throw new ArgumentException("更新停止请求的原更新身份缺失。", nameof(updateOperationId));
            string requestId;
            switch (origin)
            {
                case UPilotServerStopOrigin.PackageUpdate: requestId = "package-update-stop-" + updateOperationId; break;
                case UPilotServerStopOrigin.ManagedServerUpdate: requestId = "managed-update-stop-" + updateOperationId; break;
                default: throw new ArgumentException("更新停止请求来源无效。", nameof(origin));
            }
            EnsureInitialServiceRecovery();
            var original = _machine.Snapshot().Requests.FirstOrDefault(item => item.Request?.RequestId == requestId);
            if (original != null)
            {
                if (original.Request.Kind != LifecycleOperationKind.Update ||
                    original.Request.Origin != LifecycleOrigin.PackageUpdate ||
                    !SameProjectPath(original.Request.Scope, CurrentProjectRoot))
                    throw new InvalidOperationException("原更新停止请求的身份不匹配。");
                return RequestLifecycle(LifecycleOperationKind.Update, original.Request.Origin, requestId,
                    original.Request.TimeoutMs, update: original.Request.Update);
            }
            if (previouslyAttempted)
                throw new InvalidOperationException("原更新停止请求的接纳结果未知；未再次派发。");
            var budget = parentDeadlineUtcMs > 0 ? parentDeadlineUtcMs - StopNow : ServiceOperationTimeoutMs;
            if (budget <= 0) throw new TimeoutException("原更新停止期限已到，未派发停止。");
            if (update?.OwnerId != updateOperationId) throw new InvalidOperationException("更新缺少匹配的冻结目标。");
            return RequestLifecycle(LifecycleOperationKind.Update, LifecycleOrigin.PackageUpdate, requestId, budget, update: update);
        }

        // Detached historical facts only; this query never advances the lifecycle or renews a deadline.
        internal ServiceStopObservationRecord FindUpdateStopObservation(string operationId, string updateOperationId)
        {
            if (string.IsNullOrWhiteSpace(operationId) || string.IsNullOrWhiteSpace(updateOperationId)) return null;
            var snapshot = _machine?.Snapshot();
            var receipts = (snapshot?.Requests ?? Array.Empty<LifecycleRequestReceipt>())
                .Where(item => item.OperationId == operationId).ToArray();
            var owner = receipts.FirstOrDefault(item => item.Request != null &&
                item.Request.Origin == LifecycleOrigin.PackageUpdate &&
                (item.Request.RequestId == "package-update-stop-" + updateOperationId ||
                 item.Request.RequestId == "managed-update-stop-" + updateOperationId));
            return owner == null ? null : ProjectStopObservation(snapshot, owner, updateOperationId);
        }

        internal ServiceStopObservationRecord FindStopObservation(string operationId)
        {
            if (string.IsNullOrWhiteSpace(operationId)) return null;
            var snapshot = _machine?.Snapshot();
            return snapshot == null ? null : ProjectStopObservation(snapshot,
                snapshot.Requests.FirstOrDefault(item => item.OperationId == operationId));
        }

        private ServiceStopObservationRecord ProjectStopObservation(LifecycleSnapshot snapshot,
            LifecycleRequestReceipt receipt, string updateOperationId = "")
        {
            if (receipt?.Request == null || (receipt.Request.Kind != LifecycleOperationKind.Stop && receipt.Request.Kind != LifecycleOperationKind.Update) ||
                !SameProjectPath(receipt.Request.Scope, CurrentProjectRoot)) return null;
            var effect = snapshot.Effects.FirstOrDefault(item => item.OperationId == receipt.OperationId &&
                item.Action == LifecycleAction.Stop);
            // Late OS facts may complete an effect after failure. They never change the owner's outcome.
            var succeeded = effect?.Completed == true && (receipt.Outcome == LifecycleOutcome.Succeeded ||
                (receipt.Request.Kind == LifecycleOperationKind.Update && receipt.Outcome == LifecycleOutcome.Running));
            var active = receipt.Outcome == LifecycleOutcome.Running && !succeeded;
            var action = _stopAction?.operationId == receipt.OperationId ? _stopAction : null;
            var deadline = _clockUtc + receipt.DeadlineMs - _clockMono;
            return new ServiceStopObservationRecord {
                id = receipt.OperationId, requestId = receipt.Request.RequestId, ownerOperationId = updateOperationId,
                project = receipt.Request.Scope, lifetime = snapshot.ServiceLifetime,
                status = active ? "observing" : succeeded ? "succeeded" : receipt.Outcome == LifecycleOutcome.Succeeded
                    ? "unknown" : OutcomeName(receipt.Outcome),
                reason = receipt.Reason, startedAt = deadline - receipt.Request.TimeoutMs, deadline = deadline,
                endedAt = effect?.Completed == true ? _clockUtc + effect.CompletedAtMs - _clockMono : 0,
                httpPort = action?.httpPort ?? 0, wsPort = action?.wsPort ?? 0,
                dispatched = effect != null, processesExited = succeeded, portsAvailable = succeeded,
                processIds = action?.processIds?.ToArray() ?? Array.Empty<int>()
            };
        }

        internal async Task<ServerStopResult> ObserveStopOperationAsync(string operationId, string updateOperationId = "")
        {
            if (string.IsNullOrWhiteSpace(operationId)) throw new ArgumentException("原停止操作身份缺失。", nameof(operationId));
            while (true)
            {
                var record = !string.IsNullOrEmpty(updateOperationId)
                    ? FindUpdateStopObservation(operationId, updateOperationId) : FindStopObservation(operationId);
                if (record == null) throw new InvalidOperationException("原停止操作证据不可用；未重放停止。");
                if (!record.Active)
                {
                    var succeeded = record.status == "succeeded";
                    return new ServerStopResult(succeeded && record.processesExited, succeeded && record.portsAvailable,
                        _statusGeneration, _startAttemptGeneration, _restartGeneration, succeeded);
                }
                await Task.Delay(50);
            }
        }

        private async Task ExecuteStopAsync(LifecycleLease lease)
        {
            if (!_machine.IsCurrent(lease)) return;
            var cleanup = _machine.Snapshot().State == LifecycleState.CleaningUp;
            var stopAction = cleanup ? LifecycleAction.Cleanup : LifecycleAction.Stop;
            StopTransport();
#if UNITY_EDITOR_OSX
            var priorEffectsObserved = await ObservePriorEffectsAsync(lease);
#else
            var priorEffectsObserved = ObservePriorEffects(lease);
#endif
            if (!priorEffectsObserved) { _nextEffectAt = LifecycleNow + 250; return; }
            var operation = _machine.Snapshot().Operation;
            if (!operation.ResetActivityDispatched)
            {
                if (operation.Kind == LifecycleOperationKind.Restart && !operation.HardRestart &&
                    !UPilotBridge.Instance.CanStopForSoftRestart())
                {
                    _nextEffectAt = LifecycleNow + 250;
                    return;
                }
                if (!_machine.TryMarkDispatched(lease, LifecycleAction.ResetActivity))
                    throw new InvalidOperationException("原副作用尚无完整回执，不能重复重置活动。");
                PersistLifecycle();
                if (!CanDispatch(lease)) return;
                var lifetime = UPilotServiceLifetime.Advance();
                _machine.SetServiceLifetime(lease, lifetime);
                PersistLifecycle();
                PublishLifetimeChanged();
            }
#if UNITY_EDITOR_OSX
            if (StopDiscoveryOverride == null)
            {
                await ExecuteMacStopAsync(lease, cleanup, stopAction);
                return;
            }
#endif
            if (_stopAction?.operationId != lease.OperationId)
            {
                if (_stopAction?.dispatched == true && !_stopAction.completed)
                    throw new InvalidOperationException("原停止动作结果未确认，未重复派发。");
                var scope = GetCleanupStopScope();
                var budget = CaptureLifecycleProbeBudget(lease, 8000);
                var known = new List<int>();
                if (_trackedProcess != null && !_trackedProcess.HasExited && _trackedProcess.Id == _trackedProcessId &&
                    _trackedProcess.StartTime.ToUniversalTime().Ticks == _trackedProcessCreatedAtTicks)
                    known.Add(_trackedProcess.Id);
                if (_launcherProcess != null && !_launcherProcess.HasExited && _launcherProcess.Id == _launchState?.launcherPid &&
                    _launcherProcess.StartTime.ToUniversalTime().Ticks == _launchState.launcherCreatedAt)
                    known.Add(_launcherProcess.Id);
                var selected = _frozenStopEndpoint?.operationId == lease.OperationId && _frozenStopEndpoint.inspectedOnly
                    ? _frozenStopEndpoint.selectedTargets : null;
                var selectedFailures = new List<string>();
                using var prepared = await Task.Run(() => selected != null
                    ? PrepareInspectedStopTargets(scope, selected, budget, selectedFailures) : PrepareStopScopeWithinBudget(scope, known, budget));
                if (!CanDispatch(lease)) return;
                if (_maintenanceExpectedProcessId > 0)
                {
                    if (prepared.VerifiedPorts.Any(pair => pair.Key != _maintenanceExpectedProcessId &&
                        (pair.Value.Contains(scope.HttpPort) || pair.Value.Contains(scope.WsPort))))
                        throw new InvalidOperationException("维护接纳后端点 owner 已变化，未停止替代进程。");
                    var expected = prepared.Processes.FirstOrDefault(target => target.ProcessId == _maintenanceExpectedProcessId);
                    if (expected != null && expected.CreatedAtTicks != _maintenanceExpectedCreatedAt)
                        throw new InvalidOperationException("维护目标 PID 已复用，未终止该进程。");
                }
                foreach (var old in StoppingTargets) old.Dispose();
                StoppingTargets.Clear();
                StoppingTargets.AddRange(prepared.Processes);
                foreach (var target in prepared.Processes) prepared.Transferred.Add(target.ProcessId);
                _stopAction = new StopActionReceipt { operationId = lease.OperationId, projectPath = scope.ProjectPath,
                    httpPort = scope.HttpPort, wsPort = scope.WsPort, cleanup = cleanup,
                    selectedFailures = selectedFailures.ToArray(),
                    processIds = StoppingTargets.Select(target => target.ProcessId).ToArray(),
                    handles = StoppingTargets.Select(target => target.HandleValue).ToArray() };
                if (!_machine.TryMarkDispatched(lease, stopAction))
                    throw new InvalidOperationException("停止已经派发或旧动作结果未知。");
                _stopAction.dispatched = true;
                PersistLifecycle();
                foreach (var target in StoppingTargets)
                {
                    var selectedStage = "observe_before_dispatch";
                    try
                    {
                        if (!_machine.IsCurrent(lease) || _machine.RemainingMs <= 0) return;
                        if (target.HasExited) continue;
                        selectedStage = "persist_attempt";
                        _stopAction.attempted = _stopAction.attempted.Concat(new[] { target.ProcessId }).ToArray();
                        PersistLifecycle();
                        if (!CanDispatch(lease)) return;
                        if (target.RequiresCurrentPortOwnership)
                        {
                            selectedStage = "verify_port_ownership";
                            // A held handle prevents PID reuse; it does not prove the endpoint is still owned.
                            var latest = ReadListeningPortOwnership(CaptureLifecycleProbeBudget(lease, 8000));
                            if (!latest.Success)
                                throw new InvalidOperationException("终止前监听端口归属查询失败；" + latest.SafeDetail, latest.Exception);
                            if (target.HasExited) continue;
                            if (!latest.PortsByPid.TryGetValue(target.ProcessId, out var currentPorts) ||
                                (!currentPorts.Contains(scope.HttpPort) && !currentPorts.Contains(scope.WsPort)))
                                throw new InvalidOperationException("终止前目标已不再监听本次端口，保留该进程且未追踪新 owner；PID=" + target.ProcessId);
                        }
                        if (!CanDispatch(lease)) return;
                        if (target.HasExited) continue;
                        try
                        {
                            selectedStage = "terminate";
                            if (StopTerminationOverride != null) StopTerminationOverride(target); else target.Terminate();
                        }
                        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 5)
                        {
                            Logger.LifecycleFailure("server_termination_unconfirmed", "OS 未确认终止；按原句柄与期限观察，不重复派发。PID=" + target.ProcessId,
                                error, scope: lease.OperationId);
                            if (selected != null) _stopAction.selectedFailures = _stopAction.selectedFailures.Concat(new[] {
                                "PID=" + target.ProcessId + "; stage=terminate; error=" + error.GetType().Name }).ToArray();
                        }
                    }
                    catch (Exception error) when (selected != null && _machine.Snapshot().Operation?.Active == true)
                    {
                        LogSelectedStopFailure(target.ProcessId, selectedStage, error);
                        _stopAction.selectedFailures = _stopAction.selectedFailures.Concat(new[] {
                            "PID=" + target.ProcessId + "; stage=" + selectedStage + "; error=" + error.GetType().Name }).ToArray();
                    }
                }
                PersistLifecycle();
            }
            var action = _stopAction;
            if (action.selectedFailures?.Length > 0)
                throw new InvalidOperationException("部分选中进程停止失败；已继续处理其余选中目标，未重复派发。" + string.Join("；", action.selectedFailures));
            action.exited = StoppingTargets.All(target => target.HasExited);
            var httpReleased = UPilotPortAllocator.IsPortAvailable(action.httpPort);
            var wsReleased = UPilotPortAllocator.IsPortAvailable(action.wsPort);
            action.portsReleased = httpReleased && wsReleased;
            if (action.exited && action.portsReleased)
            {
                action.completed = true;
                PersistLifecycle();
                if (!CanDispatch(lease)) return;
                ReleaseProcessReceipts();
                _machine.Signal(lease, cleanup ? LifecycleSignal.CleanupCompleted : LifecycleSignal.StopCompleted);
                Logger.Lifecycle("server_stop_verified", $"operationId={lease.OperationId} cleanup={cleanup} processesExited=true portsReleased=true");
            }
            else
            {
                // Port ownership is volatile. Refresh it every observation, never reuse discovery's snapshot.
                var budget = CaptureLifecycleProbeBudget(lease, 8000);
                var observation = await Task.Run(() => ReadListeningPortOwnership(budget));
                if (!CanDispatch(lease)) return;
                if (!observation.Success)
                    throw new InvalidOperationException("停止观察的监听端口归属查询失败；" + observation.SafeDetail, observation.Exception);
                var unexpected = observation.PortsByPid.Where(pair =>
                    (pair.Value.Contains(action.httpPort) || pair.Value.Contains(action.wsPort)) && !action.processIds.Contains(pair.Key))
                    .Select(pair => "PID=" + pair.Key + " ports=[" + string.Join(",", pair.Value.Where(port => port == action.httpPort || port == action.wsPort)) + "]").ToArray();
                if (unexpected.Length > 0)
                    throw new InvalidOperationException("停止后端口仍由非 UPilot、身份未知或新 owner 占用；未终止这些进程：" + string.Join("；", unexpected));
                _nextEffectAt = LifecycleNow + 250;
            }
        }

#if UNITY_EDITOR_OSX
        private async Task<bool> ObservePriorEffectsAsync(LifecycleLease lease)
#else
        private bool ObservePriorEffects(LifecycleLease lease)
#endif
        {
            foreach (var effect in _machine.Snapshot().Effects.Where(effect => !effect.Completed && effect.OperationId != lease.OperationId))
            {
                if (effect.Action == LifecycleAction.Launch)
                {
                    var operation = _machine.Snapshot().Operation;
                    if (operation?.Kind != LifecycleOperationKind.Stop && operation?.Kind != LifecycleOperationKind.Restart &&
                        operation?.Kind != LifecycleOperationKind.Update)
                        throw new InvalidOperationException("只有明确停止或重启可以核实原启动副作用。");
                    if (_launchState == null || _launchState.launcherPid <= 0 || _launchState.launcherCreatedAt <= 0)
                        throw new InvalidOperationException("原启动副作用没有完整进程回执；未重复派发。");
#if UNITY_EDITOR_OSX
                    var original = _launchState.Snapshot();
                    var identity = await Task.Run(() => DarwinProcessEvidence.ReadIdentity(original.launcherPid));
                    if (identity.alive && identity.createdAt == original.launcherCreatedAt &&
                        !original.spec.serviceExecutablePaths.Any(path => SameProjectPath(path, identity.executable)))
                        throw new InvalidOperationException("原启动进程的可执行身份已变化，未重放启动。");
#else
                    var launcher = _launcherProcess;
                    var reopened = launcher == null;
                    try
                    {
                        // Connection recovery never opens OS processes. Explicit cleanup
                        // may reacquire only the original launch receipt's exact process.
                        launcher ??= System.Diagnostics.Process.GetProcessById(_launchState.launcherPid);
                        var handle = launcher.Handle;
                        if (launcher.Id != _launchState.launcherPid ||
                            launcher.StartTime.ToUniversalTime().Ticks != _launchState.launcherCreatedAt)
                            throw new InvalidOperationException("原启动进程创建身份已变化；未确认或重放原启动。");
                        if (reopened) _launcherProcess = launcher;
                    }
                    catch (Exception error)
                    {
                        if (reopened) launcher?.Dispose();
                        throw new InvalidOperationException("原启动副作用的进程身份无法核实；未确认或重放原启动。", error);
                    }
#endif
                    if (!CanDispatch(lease) || !_machine.AcknowledgeEffect(lease, effect.OperationId, LifecycleAction.Launch)) return false;
                }
                else if (effect.Action == LifecycleAction.Stop || effect.Action == LifecycleAction.Cleanup)
                {
#if UNITY_EDITOR_OSX
                    if (_stopAction?.macAuthenticatedStop == true && _stopAction.operationId == effect.OperationId)
                    {
                        var receipt = _stopAction;
                        await ObserveMacStopAsync(receipt);
                        if (!CanDispatch(lease) || !receipt.exited || !receipt.portsReleased) return false;
                        if (!_machine.AcknowledgeEffect(lease, effect.OperationId, effect.Action)) return false;
                        receipt.completed = true;
                        ReleaseProcessReceipts();
                        PersistLifecycle();
                        continue;
                    }
#endif
                    if (_stopAction?.operationId != effect.OperationId || !_stopAction.dispatched ||
                        StoppingTargets.Count != _stopAction.processIds.Length)
                        throw new InvalidOperationException("原停止的完整 OS 句柄回执缺失；未重复终止。");
                    _stopAction.exited = StoppingTargets.All(target => target.HasExited);
                    _stopAction.portsReleased = UPilotPortAllocator.IsPortAvailable(_stopAction.httpPort) &&
                        UPilotPortAllocator.IsPortAvailable(_stopAction.wsPort);
                    if (!_stopAction.exited || !_stopAction.portsReleased) return false;
                    _stopAction.completed = true;
                    _machine.AcknowledgeEffect(lease, effect.OperationId, effect.Action);
                    ReleaseProcessReceipts();
                }
                else if (effect.Action == LifecycleAction.RepairRuntime)
                    throw new InvalidOperationException("原修复动作结果未确认；保留副作用屏障，未重放安装或派发后续停启。operationId=" + effect.OperationId);
                else throw new InvalidOperationException("原活动失效副作用回执不完整；未重放清理。");
                PersistLifecycle();
            }
            return true;
        }

        private void ReleaseProcessReceipts()
        {
#if UNITY_EDITOR_OSX
            MacServerControlCredential.Forget(_launchState?.controlKey);
#endif
            _launcherProcess?.Dispose(); _launcherProcess = null; _launchState = null;
            _launcherOutput = null;
            DisposeTrackedProcess(); _trackedProcessId = null; _trackedProcessCreatedAtTicks = 0;
        }
    }
}
