// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileLifecyclePersistence = new("UPilot.Lifecycle.Persistence.Save");

        private const string LifecycleRecordKey = "UPilot.ServiceLifecycleMachine.v1";
        internal Action<string> PersistLifecycleOverride;
        private bool _initialServiceRecoveryCompleted;
        private bool _restoredCurrentContract;
        private bool _preserveInvalidRecord;
        [Serializable]
        private sealed class LifecycleRecord
        {
            public int contract = 1;
            public string projectPath, editorIdentity, serverLifetime;
            public LifecycleSnapshot snapshot;
            public ServerLaunchSpec spec;
            public StopEndpointSpec stopEndpoint;
            public ServerLaunchState launch;
            public StopActionReceipt stop;
            public TransportRetrySchedule transportRetry;
            public int pythonLaunchProbeTimeoutMs;
            public long clockMono, clockUtc;
            public int expectedProcessId;
            public long expectedCreatedAt;
            public bool hasOperation, hasProcess, hasSpec, hasLaunch, hasStop, hasTransportRetry, hasStopEndpoint, hasUpdate, hasRepair;
        }
        internal bool InitialServiceRecoveryCompleted => _initialServiceRecoveryCompleted;
        internal bool CanAutomaticallyStartServer => _initialServiceRecoveryCompleted && !_restoredCurrentContract &&
            _machine?.Snapshot().State == LifecycleState.Offline && CurrentServiceOperation == null;
        internal bool ExistingServiceRecoveryOwnsStartup => CurrentServiceOperation?.Active == true ||
            _machine?.Snapshot().State == LifecycleState.WaitingForEditor;
        internal string ExistingServiceRecoveryFailure => _machine?.Snapshot().State == LifecycleState.Faulted ? CurrentServiceOperation?.error ?? "" : "";
        internal string ExistingServiceRecoveryFailureId => ExistingServiceRecoveryFailure.Length > 0 ? CurrentServiceOperation?.id ?? "" : "";
        internal bool HasVerifiedRecoveredAttachment => _machine?.IsReady == true;

        private string EditorIdentity
        {
            get { using var editor = Process.GetCurrentProcess(); return editor.Id + ":" + editor.StartTime.ToUniversalTime().Ticks; }
        }
        internal void EnsureInitialServiceRecovery()
        {
            if (_initialServiceRecoveryCompleted) return;
            _initialServiceRecoveryCompleted = true;
            _clockMono = MonotonicNow; _clockUtc = StopNow;
            var editor = EditorIdentity;
            _machine = new ServiceLifecycleMachine(() => MonotonicNow, editor, CurrentProjectRoot,
                ServiceOperationTimeoutMs, UPilotServiceLifetime.Id, deferNotifications: true);
            var initialized = _machine.Snapshot();
            Logger.Lifecycle("fsm.initialized", "FSM 初始化 state=" + initialized.State +
                " sequence=" + initialized.Sequence + " generation=" + initialized.Generation + " project=" + CurrentProjectRoot);
            _machine.Changed += QueueLifecycleChange;
            _machine.ObserverFaulted += error => Logger.ReportFailure("SERVICE", "核心状态事件订阅失败", error);
            try
            {
                var json = SessionState.GetString(LifecycleRecordKey, "");
                LifecycleRecord record = string.IsNullOrEmpty(json) ? null : JsonUtility.FromJson<LifecycleRecord>(json);
                if (record == null)
                {
                    _machine.Restore(null);
                    // Legacy records remain untouched and are never resumed as active work.
                    return;
                }
                _restoredCurrentContract = true;
                if (record.contract != 1 || record.editorIdentity != editor || !SameProjectPath(record.projectPath, CurrentProjectRoot))
                    throw new InvalidOperationException("生命周期记录合同、项目或 Editor 活体身份不匹配。");
                // JsonUtility materializes inline null DTOs. Presence is explicit in this record contract.
                ValidateLifecycleRecordPresence(record);
                if (!record.hasOperation && record.snapshot != null) record.snapshot.Operation = null;
                if (!record.hasProcess && record.snapshot?.Operation != null) record.snapshot.Operation.Process = null;
                if (!record.hasUpdate && record.snapshot?.Operation != null) record.snapshot.Operation.Update = null;
                if (!record.hasRepair && record.snapshot?.Operation != null) record.snapshot.Operation.Repair = null;
                if (!record.hasSpec) record.spec = null;
                if (!record.hasStopEndpoint) record.stopEndpoint = null;
                if (!record.hasLaunch) record.launch = null;
                if (!record.hasStop) record.stop = null;
                if (!record.hasTransportRetry) record.transportRetry = null;
                RestoreTransportRetrySchedule(record.snapshot, record.transportRetry);
                // Older in-flight operations were admitted with the original five-second cap.
                _pythonLaunchProbeTimeoutMs = record.pythonLaunchProbeTimeoutMs > 0 ? record.pythonLaunchProbeTimeoutMs : 5000;
                _clockMono = record.clockMono; _clockUtc = record.clockUtc;
                _frozenSpec = record.spec; _frozenStopEndpoint = record.stopEndpoint; _launchState = record.launch;
                _serverLifetime = record.serverLifetime ?? ""; _stopAction = record.stop;
                _maintenanceExpectedProcessId = record.expectedProcessId;
                _maintenanceExpectedCreatedAt = record.expectedCreatedAt;
                if (_frozenSpec != null && (_frozenSpec.ValidateConnection().Length > 0 ||
                    !SameProjectPath(_frozenSpec.projectPath, CurrentProjectRoot)))
                    throw new InvalidOperationException("持久化启动参数无效。");
                var savedOperation = record.snapshot?.Operation;
                if (savedOperation?.Kind == LifecycleOperationKind.Repair && savedOperation.RepairVerified && _frozenSpec == null)
                    throw new InvalidOperationException("原修复的冻结启动描述缺失；不会重新安装或启动。");
                if (_frozenSpec != null && (record.snapshot.State == LifecycleState.Launching ||
                    savedOperation?.Kind == LifecycleOperationKind.Restart || savedOperation?.LaunchDispatched == true) &&
                    _frozenSpec.Validate().Length > 0)
                    throw new InvalidOperationException("已接纳启动的完整描述缺失；不会重放启动。");
                if (_frozenStopEndpoint != null &&
                    (!_frozenStopEndpoint.IsValid || !SameProjectPath(_frozenStopEndpoint.projectPath, CurrentProjectRoot) ||
                     _frozenStopEndpoint.operationId != record.snapshot?.Operation?.Id ||
                     (record.snapshot.Operation.Kind != LifecycleOperationKind.Stop && record.snapshot.Operation.Kind != LifecycleOperationKind.Restart && record.snapshot.Operation.Kind != LifecycleOperationKind.Update &&
                      record.snapshot.Operation.Kind != LifecycleOperationKind.Repair &&
                      record.snapshot.State != LifecycleState.CleaningUp && !record.snapshot.Operation.CleanupDispatched)))
                    throw new InvalidOperationException("持久化停止端点与原操作不符。");
                if (record.snapshot?.Operation?.RequestId?.StartsWith("inspected-process-stop-", StringComparison.Ordinal) == true &&
                    _frozenStopEndpoint?.inspectedOnly != true)
                    throw new InvalidOperationException("持久化精确停止选择缺失；不会重新发现或扩大目标。");
                if (record.snapshot?.ServiceLifetime != UPilotServiceLifetime.Id)
                    throw new InvalidOperationException("活动 lifetime 与生命周期记录不符；未恢复历史活动。");
                var restored = _machine.Restore(record.snapshot, new LifecycleRequest { RequestId = Guid.NewGuid().ToString("N"),
                    Scope = CurrentProjectRoot, Kind = LifecycleOperationKind.Reconnect, Origin = LifecycleOrigin.DomainReload,
                    TimeoutMs = ServiceOperationTimeoutMs });
                if (!restored.Accepted) throw new InvalidOperationException("生命周期恢复被拒绝：" + restored.Reason);
                RestoreProcessReceipts(record.snapshot);
                RestoreStopHandles();
#if UNITY_EDITOR_OSX
                if (_stopAction?.macAuthenticatedStop == true && HasTerminalPendingStop(_machine.Snapshot()))
                {
                    _effectLease = _machine.CaptureLease();
                    _lifecycleEffect = ObserveRestoredMacStopAsync(_effectLease, _stopAction);
                }
                else
#endif
                    ObserveRestoredTerminalStop();
                var snapshot = _machine.Snapshot();
                if (snapshot.State == LifecycleState.Launching && snapshot.Operation?.LaunchDispatched == true)
                {
                    if (_launchState == null || _launchState.launcherPid <= 0)
                        throw new InvalidOperationException("启动已派发但完整进程回执缺失；不会重放启动。");
                    _machine.Signal(_machine.CaptureLease(), LifecycleSignal.LaunchCompleted, "restored_launch_receipt");
                }
                ObserveTerminalUpdatePackage(_machine.Snapshot());
            }
            catch (Exception error)
            {
                _preserveInvalidRecord = true;
                if (_machine.Snapshot().State == LifecycleState.Restoring)
                {
                    _machine.Restore(null);
                    _machine.Admit(new LifecycleRequest { RequestId = Guid.NewGuid().ToString("N"), Scope = CurrentProjectRoot,
                        Kind = LifecycleOperationKind.Reconnect, Origin = LifecycleOrigin.DomainReload, TimeoutMs = ServiceOperationTimeoutMs });
                }
                if (_machine.Snapshot().Operation == null)
                    Logger.ReportFailure("SERVER", "生命周期记录无法恢复，保留原记录且不重放动作。", error, terminal: true);
                else FailLifecycle(_machine.CaptureLease(), error);
            }
        }

        private static void ValidateLifecycleRecordPresence(LifecycleRecord record)
        {
            var operation = record.snapshot?.Operation;
            var process = operation?.Process;
            // Validate before null normalization: a false/missing bit may only hide an empty
            // inline DTO created by JsonUtility, never a retained identity or dispatch receipt.
            RequireRecordPresence(record.hasOperation, !string.IsNullOrWhiteSpace(operation?.Id),
                EmptyInline(operation), "hasOperation");
            RequireRecordPresence(record.hasProcess, process != null &&
                process.ProcessId >= 0 && process.ProcessCreatedAtTicks >= 0,
                EmptyInline(process), "hasProcess");
            RequireRecordPresence(record.hasUpdate, operation?.Kind == LifecycleOperationKind.Update &&
                !string.IsNullOrWhiteSpace(operation.Update?.OwnerId), EmptyInline(operation?.Update), "hasUpdate");
            RequireRecordPresence(record.hasRepair, operation?.Kind == LifecycleOperationKind.Repair &&
                !string.IsNullOrWhiteSpace(operation.Repair?.PackageContext), EmptyInline(operation?.Repair), "hasRepair");
            RequireRecordPresence(record.hasSpec, record.spec != null && record.spec.ValidateConnection().Length == 0,
                EmptyInline(record.spec), "hasSpec");
            RequireRecordPresence(record.hasStopEndpoint, record.stopEndpoint?.IsValid == true,
                EmptyInline(record.stopEndpoint), "hasStopEndpoint");
            RequireRecordPresence(record.hasLaunch, record.launch != null && record.launch.launcherPid > 0 &&
                record.launch.launcherCreatedAt > 0 && record.launch.deadlineUtcMs > 0 &&
                record.launch.spec != null && record.launch.spec.Validate().Length == 0,
                EmptyInline(record.launch), "hasLaunch");
            RequireRecordPresence(record.hasStop, record.stop != null && !string.IsNullOrWhiteSpace(record.stop.operationId) &&
                !string.IsNullOrWhiteSpace(record.stop.projectPath) && record.stop.httpPort > 0 && record.stop.httpPort <= 65535 &&
                record.stop.wsPort > 0 && record.stop.wsPort <= 65535 && record.stop.httpPort != record.stop.wsPort,
                EmptyInline(record.stop), "hasStop");
            RequireRecordPresence(record.hasTransportRetry, !string.IsNullOrWhiteSpace(record.transportRetry?.operationId),
                EmptyInline(record.transportRetry), "hasTransportRetry");
        }

        private static void RequireRecordPresence(bool present, bool requiredData, bool empty, string field)
        {
            if (present ? !requiredData : !empty)
                throw new InvalidOperationException("生命周期记录字段存在标志与内容不一致：" + field);
        }

        private static bool EmptyInline(LifecycleOperationSnapshot value) => value == null ||
            (string.IsNullOrEmpty(value.Id) && string.IsNullOrEmpty(value.RequestId) && string.IsNullOrEmpty(value.Scope) &&
             value.Kind == 0 && value.Origin == 0 && value.Outcome == 0 && value.StartedAtMs == 0 && value.DeadlineMs == 0 &&
             value.EndedAtMs == 0 && string.IsNullOrEmpty(value.Reason) && !value.HardRestart && !value.LaunchDispatched &&
             !value.StopDispatched && !value.ResetActivityDispatched && !value.CleanupDispatched &&
             string.IsNullOrEmpty(value.PendingFailure) && EmptyInline(value.Process) && EmptyInline(value.Update) &&
             !value.UpdateApplicationVerified && !value.UpdateVersionVerified &&
             string.IsNullOrEmpty(value.UpdateReloadDomainId) && string.IsNullOrEmpty(value.UpdateStartRequestId) &&
             EmptyInline(value.Repair) && !value.RepairVerified && string.IsNullOrEmpty(value.RepairedRuntimeContext));
        private static bool EmptyInline(LifecycleRepairSpec value) => value == null ||
            (string.IsNullOrEmpty(value.PackageContext) && string.IsNullOrEmpty(value.PackageVersion) &&
             string.IsNullOrEmpty(value.RuntimeContext) && string.IsNullOrEmpty(value.SelectedMode) &&
             string.IsNullOrEmpty(value.SelectedPath) && value.HttpPort == 0 && value.WsPort == 0);
        private static bool EmptyInline(LifecycleUpdateSpec value) => value == null ||
            (string.IsNullOrEmpty(value.OwnerId) && string.IsNullOrEmpty(value.PackageVersion) &&
             string.IsNullOrEmpty(value.ServerVersion) && string.IsNullOrEmpty(value.SourceDomainId) &&
             value.Trigger == 0 && value.Target == 0 && !value.RestartAfterUpdate);
        private static bool EmptyInline(LifecycleProcessReceipt value) => value == null ||
            (value.ProcessId == 0 && value.ProcessCreatedAtTicks == 0 && string.IsNullOrEmpty(value.ServerInstanceId) &&
             string.IsNullOrEmpty(value.ConnectionId) && string.IsNullOrEmpty(value.ServerVersion) && !value.BootstrapVerified);
        private static bool EmptyArray(Array value) => value == null || value.Length == 0;
        private static bool EmptyInline(StopEndpointSpec value) => value == null ||
            (string.IsNullOrEmpty(value.operationId) && string.IsNullOrEmpty(value.projectPath) && value.httpPort == 0 && value.wsPort == 0 &&
             !value.inspectedOnly && EmptyArray(value.selectedTargets));
        private static bool EmptyInline(ServerLaunchSpec value) => value == null ||
            (string.IsNullOrEmpty(value.executablePath) && string.IsNullOrEmpty(value.arguments) &&
             string.IsNullOrEmpty(value.projectPath) && string.IsNullOrEmpty(value.expectedEntry) &&
             string.IsNullOrEmpty(value.expectedModuleRoot) && EmptyArray(value.serviceExecutablePaths) &&
             EmptyArray(value.environmentKeys) && EmptyArray(value.environmentValues) && value.httpPort == 0 && value.wsPort == 0 && !value.sourceRuntime);
        private static bool EmptyInline(ServerLaunchState value) => value == null ||
            (EmptyInline(value.spec) && value.launcherPid == 0 && value.servicePid == 0 && value.launcherCreatedAt == 0 &&
             value.serviceCreatedAt == 0 && value.deadlineUtcMs == 0 && !value.verified && !value.terminal && !value.readyVerified &&
             string.IsNullOrEmpty(value.instanceId) && string.IsNullOrEmpty(value.error) &&
             string.IsNullOrEmpty(value.controlKey) && string.IsNullOrEmpty(value.controlProjectPath) && string.IsNullOrEmpty(value.serverLifecycleId));
        private static bool EmptyInline(StopActionReceipt value) => value == null ||
            (string.IsNullOrEmpty(value.operationId) && string.IsNullOrEmpty(value.projectPath) && value.httpPort == 0 && value.wsPort == 0 &&
             !value.macAuthenticatedStop && EmptyArray(value.createdAtTicks) && string.IsNullOrEmpty(value.serverInstanceId) &&
             string.IsNullOrEmpty(value.serverLifecycleId) && EmptyArray(value.processIds) && EmptyArray(value.handles) && EmptyArray(value.attempted) && !value.dispatched &&
             !value.handlesTransferred && !value.exited && !value.portsReleased && !value.completed && !value.cleanup && EmptyArray(value.selectedFailures));
        private static bool EmptyInline(TransportRetrySchedule value) => value == null ||
            (string.IsNullOrEmpty(value.operationId) && value.delayMs == 0 && value.nextAttemptAt == 0);

        private void RestoreProcessReceipts(LifecycleSnapshot saved)
        {
            if (saved?.State == LifecycleState.Stopping || saved?.State == LifecycleState.CleaningUp || HasTerminalPendingStop(saved)) return;
            // Restore optional diagnostics only. Reconnect is admitted by the new Hello's
            // project and release version; OS handles are acquired separately for Stop.
            var process = saved?.Operation?.Process;
            if (process != null)
            {
                _trackedProcessId = process.ProcessId > 0 ? process.ProcessId : (int?)null;
                _trackedProcessCreatedAtTicks = process.ProcessCreatedAtTicks;
            }
        }

        private void RestoreStopHandles()
        {
            if (!HasUnobservedStopAction()) return;
#if UNITY_EDITOR_OSX
            if (_stopAction.macAuthenticatedStop)
            {
                ValidateMacStopReceipt(_stopAction);
                return;
            }
#endif
            if (!_stopAction.handlesTransferred || _stopAction.processIds.Length != _stopAction.handles.Length ||
                !SameProjectPath(_stopAction.projectPath, CurrentProjectRoot))
                throw new InvalidOperationException("已派发停止的 OS 句柄回执缺失；不会重放终止。");
            var adopted = new System.Collections.Generic.HashSet<long>();
            var failures = new System.Collections.Generic.List<Exception>();
            for (var i = 0; i < _stopAction.handles.Length; ++i)
            {
                try
                {
                    if (!adopted.Add(_stopAction.handles[i])) throw new InvalidOperationException("重复的停止 OS 句柄。");
                    StoppingTargets.Add(ServerStopTarget.RestoreHandle(_stopAction.handles[i], _stopAction.processIds[i]));
                }
                catch (Exception error) { failures.Add(error); }
            }
            _stopAction.handlesTransferred = false;
            if (failures.Count > 0)
                throw new AggregateException("部分停止句柄无法恢复；保留已核实句柄，只观察且不重放。", failures);
        }

        private static bool HasTerminalPendingStop(LifecycleSnapshot snapshot)
        {
            var operation = snapshot?.Operation;
            return operation != null && (operation.StopDispatched || operation.CleanupDispatched) &&
                (operation.Outcome == LifecycleOutcome.Failed || operation.Outcome == LifecycleOutcome.TimedOut) &&
                snapshot.Effects.Any(effect => effect.OperationId == operation.Id &&
                    (effect.Action == LifecycleAction.Stop || effect.Action == LifecycleAction.Cleanup) && !effect.Completed);
        }

        private bool HasUnobservedStopAction() => _stopAction?.dispatched == true &&
            _machine.Snapshot().Effects.Any(effect => effect.OperationId == _stopAction.operationId &&
                (effect.Action == LifecycleAction.Stop || effect.Action == LifecycleAction.Cleanup) && !effect.Completed);

        private bool ObserveRestoredTerminalStop()
        {
            var snapshot = _machine.Snapshot();
            if (!HasTerminalPendingStop(snapshot)) return false;
            var scope = GetCleanupStopScope();
            if (_stopAction?.dispatched != true || _stopAction.operationId != snapshot.Operation.Id ||
                !SameProjectPath(_stopAction.projectPath, CurrentProjectRoot) ||
                _stopAction.httpPort != scope.HttpPort || _stopAction.wsPort != scope.WsPort ||
                _stopAction.processIds.Length != StoppingTargets.Count ||
                !StoppingTargets.Select(target => target.ProcessId).SequenceEqual(_stopAction.processIds))
                throw new InvalidOperationException("终态停止缺少原操作的完整 OS 句柄回执；未确认副作用。");
            // These are observations of the original handles, never another stop attempt or a new owner.
            _stopAction.exited = StoppingTargets.All(target => target.HasExited);
            _stopAction.portsReleased = UPilotPortAllocator.IsPortAvailable(_stopAction.httpPort) &&
                UPilotPortAllocator.IsPortAvailable(_stopAction.wsPort);
            if (!_stopAction.exited || !_stopAction.portsReleased) return false;
            if (!_machine.AcknowledgeEffect(_machine.CaptureLease(), snapshot.Operation.Id, _stopAction.cleanup ? LifecycleAction.Cleanup : LifecycleAction.Stop)) return false;
            _stopAction.completed = true;
            ReleaseProcessReceipts();
            PersistLifecycle();
            return true;
        }

        private void PersistLifecycle()
        {
            if (_machine == null || _preserveInvalidRecord) return;
            using var profile = ProfileLifecyclePersistence.Auto();
            var snapshot = _machine.Snapshot();
            var lease = _machine.CaptureLease();
            try
            {
                var stopEndpoint = _frozenStopEndpoint;
                if (stopEndpoint != null && (stopEndpoint.operationId != snapshot.Operation?.Id ||
                    (snapshot.Operation.Kind != LifecycleOperationKind.Stop && snapshot.Operation.Kind != LifecycleOperationKind.Restart && snapshot.Operation.Kind != LifecycleOperationKind.Update &&
                     snapshot.Operation.Kind != LifecycleOperationKind.Repair &&
                     snapshot.State != LifecycleState.CleaningUp && !snapshot.Operation.CleanupDispatched)))
                    stopEndpoint = null; // A core-owned reconnect has a new operation identity.
                var record = new LifecycleRecord { projectPath = CurrentProjectRoot, editorIdentity = EditorIdentity,
                    snapshot = snapshot, spec = _frozenSpec, stopEndpoint = stopEndpoint, launch = _launchState, stop = _stopAction,
                    transportRetry = CaptureTransportRetrySchedule(),
                    pythonLaunchProbeTimeoutMs = _pythonLaunchProbeTimeoutMs,
                    serverLifetime = _serverLifetime, clockMono = _clockMono, clockUtc = _clockUtc,
                    expectedProcessId = _maintenanceExpectedProcessId, expectedCreatedAt = _maintenanceExpectedCreatedAt };
                record.hasOperation = snapshot.Operation != null; record.hasProcess = snapshot.Operation?.Process != null;
                record.hasUpdate = snapshot.Operation?.Kind == LifecycleOperationKind.Update;
                record.hasRepair = snapshot.Operation?.Kind == LifecycleOperationKind.Repair;
                record.hasSpec = _frozenSpec != null; record.hasLaunch = _launchState != null; record.hasStop = _stopAction != null;
                record.hasTransportRetry = record.transportRetry != null;
                record.hasStopEndpoint = stopEndpoint != null;
                var json = JsonUtility.ToJson(record);
                if (PersistLifecycleOverride != null) PersistLifecycleOverride(json);
                else SessionState.SetString(LifecycleRecordKey, json);
            }
            catch (Exception error)
            {
                // The failure stays visible even if this operation already ended; no new owner is affected.
                FailLifecycle(lease, error);
                throw;
            }
        }

        private void BeforeLifecycleReload()
        {
            if (_machine == null) return;
            lock (_lifecycleIngress)
            {
                var before = _machine.Snapshot();
                if (_machine.ObserveEditorAvailability(true, domainReload: true, reason: "domain_reload"))
                    CommitEditorAvailabilityChange(before, domainReload: true);
            }
            _suspending = true;
            CancelRepairExecutionIfObsolete();
            if (HasUnobservedStopAction() && !_stopAction.macAuthenticatedStop)
            {
                _stopAction.processIds = StoppingTargets.Select(target => target.ProcessId).ToArray();
                _stopAction.handles = StoppingTargets.Select(target => target.HandleValue).ToArray();
                _stopAction.handlesTransferred = true;
                PersistLifecycle();
                foreach (var target in StoppingTargets) target.DetachHandle();
                StoppingTargets.Clear();
            }
            else PersistLifecycle();
            PausePeriodicHealthObservation();
        }
        private void OnLifecycleEditorQuitting()
        {
            _suspending = true;
            CancelRepairExecutionIfObsolete();
            PersistLifecycle();
            ConnectionBridge.TransportStop();
            PausePeriodicHealthObservation();
        }

        private bool TryApplyRecoveredProcessOwnership(ref McpServerStatus status)
        {
            var process = _machine?.Snapshot().Operation?.Process;
            if (process == null || _trackedProcess == null) return false;
            try
            {
                if (_trackedProcess.HasExited || _trackedProcess.Id != process.ProcessId ||
                    ServerProcessIdentity.ReadCreatedAt(_trackedProcess) != process.ProcessCreatedAtTicks) return false;
                status.ProcessId = process.ProcessId; status.IsRunning = true;
                status.ProcessOwnership = McpProcessOwnership.CurrentUPilot;
                status.ProcessOwnershipEvidence = "当前生命周期核实并持有的 OS 进程句柄";
                return true;
            }
            catch (InvalidOperationException) { return false; }
        }
    }
}
