// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Lifecycle
{
    /// <summary>
    /// One owner of service intent, phase and terminal outcome. It performs no I/O.
    /// The adapter persists Snapshot after marking an action and before dispatching it.
    /// All callbacks must carry the lease captured when their work was scheduled.
    /// </summary>
    public sealed partial class ServiceLifecycleMachine
    {
        private const int MaxRequestReceipts = 4096;
        private const int MaxPendingEvents = 1024;
        private readonly object _sync = new object();
        private readonly Func<long> _clock;
        private readonly string _editorSessionId;
        private readonly string _machineId = Guid.NewGuid().ToString("N");
        private readonly long _reconnectTimeoutMs;
        private readonly bool _deferNotifications;
        private readonly Dictionary<string, LifecycleRequestReceipt> _requests = new Dictionary<string, LifecycleRequestReceipt>(StringComparer.Ordinal);
        private readonly List<LifecycleActionEvidence> _effects = new List<LifecycleActionEvidence>();
        private readonly Queue<LifecycleChanged> _events = new Queue<LifecycleChanged>();
        private readonly LifecycleStateNode[] _states = {
            new RestoringState(), new OfflineState(), new PreparingState(), new StoppingState(),
            new LaunchingState(), new ConnectingState(), new AuthenticatingState(),
            new SynchronizingState(), new ReadyState(), new FaultedState(), new CleaningUpState(),
            new ApplyingUpdateState(), new WaitingForReloadState(), new VerifyingUpdateState(), new RepairingState(), new WaitingForEditorState()
        };
        private string _scope;
        private string _serviceLifetime;
        private LifecycleState _state = LifecycleState.Restoring;
        private LifecycleOperationSnapshot _operation;
        private long _generation;
        private long _sequence;
        private long _lastCommittedAt;
        private bool _publishing;
        private bool _restored;
        private bool _restoreInvalid;

        public event Action<LifecycleChanged> Changed;
        public event Action<Exception> ObserverFaulted;

        /// <summary>Atomically captures the current snapshot and subscribes to later changes.</summary>
        public IDisposable Subscribe(Action<LifecycleChanged> observer, out LifecycleSnapshot initialSnapshot)
        {
            if (observer == null) throw new ArgumentNullException(nameof(observer));
            lock (_sync)
            {
                initialSnapshot = SnapshotCore(Now());
                var subscription = new Subscription(this, observer, initialSnapshot.Sequence);
                Changed += subscription.Deliver;
                return subscription;
            }
        }

        private sealed class Subscription : IDisposable
        {
            private readonly ServiceLifecycleMachine _owner;
            private readonly Action<LifecycleChanged> _observer;
            private readonly long _afterSequence;
            private volatile bool _disposed;
            internal Subscription(ServiceLifecycleMachine owner, Action<LifecycleChanged> observer, long afterSequence)
            { _owner = owner; _observer = observer; _afterSequence = afterSequence; }
            internal void Deliver(LifecycleChanged change)
            {
                if (!_disposed && change.Sequence > _afterSequence) _observer(change);
            }
            public void Dispose()
            {
                lock (_owner._sync)
                {
                    if (_disposed) return;
                    _disposed = true;
                    _owner.Changed -= Deliver;
                }
            }
        }

        public ServiceLifecycleMachine(Func<long> monotonicMilliseconds, string editorSessionId,
            string scope = "", long reconnectTimeoutMs = 120000, string serviceLifetime = "", bool deferNotifications = false)
        {
            _clock = monotonicMilliseconds ?? throw new ArgumentNullException(nameof(monotonicMilliseconds));
            if (string.IsNullOrWhiteSpace(editorSessionId)) throw new ArgumentException("An Editor process identity is required.", nameof(editorSessionId));
            if (reconnectTimeoutMs <= 0 || reconnectTimeoutMs > long.MaxValue / 2) throw new ArgumentOutOfRangeException(nameof(reconnectTimeoutMs));
            _editorSessionId = editorSessionId;
            _scope = scope ?? "";
            _serviceLifetime = serviceLifetime ?? "";
            _reconnectTimeoutMs = reconnectTimeoutMs;
            _deferNotifications = deferNotifications;
        }

        public bool IsReady { get { lock (_sync) return _state == LifecycleState.Ready && _operation?.Outcome == LifecycleOutcome.Succeeded; } }
        public LifecycleOrigin? CurrentOrigin { get { lock (_sync) return _operation == null ? (LifecycleOrigin?)null : _operation.Origin; } }
        public long RemainingMs { get { lock (_sync) return RemainingCore(Now()); } }
        public LifecycleSnapshot Snapshot() { lock (_sync) return SnapshotCore(Now()); }
        // Atomic owner projection for polling; no request/effect history or operation copies.
        public (bool IsReady, string ServiceLifetime) ReadAvailability()
        {
            lock (_sync) return (_state == LifecycleState.Ready &&
                _operation?.Outcome == LifecycleOutcome.Succeeded, _serviceLifetime);
        }
        public LifecycleLease CaptureLease() { lock (_sync) return LeaseCore(); }
        public bool IsCurrent(LifecycleLease lease) { lock (_sync) return OwnsCore(lease); }

        public LifecycleAdmission Admit(LifecycleRequest request)
        {
            LifecycleAdmission result;
            lock (_sync) result = AdmitCore(request?.Copy(), Now());
            Publish();
            return result;
        }

        private LifecycleAdmission AdmitCore(LifecycleRequest request, long now)
        {
            var invalid = ValidateRequest(request);
            if (invalid.Length != 0) return AdmissionCore(LifecycleAdmissionKind.Rejected, invalid);
            if (request.TimeoutMs > long.MaxValue - now) return AdmissionCore(LifecycleAdmissionKind.Rejected, "request_timeout_invalid");
            if (!_restored) return AdmissionCore(LifecycleAdmissionKind.Busy, "restoring");
            if (_restoreInvalid) return AdmissionCore(LifecycleAdmissionKind.Rejected, "restore_evidence_invalid");
            if (_scope.Length > 0 && request.Scope != _scope) return AdmissionCore(LifecycleAdmissionKind.Rejected, "project_scope_mismatch");
            if (_requests.TryGetValue(request.RequestId, out var previous))
            {
                if (!previous.Request.SameParameters(request)) return AdmissionCore(LifecycleAdmissionKind.Rejected, "request_id_conflict");
                return new LifecycleAdmission(LifecycleAdmissionKind.Duplicate, previous.Reason, previous.OperationId,
                    previous.Outcome, previous.DeadlineMs, previous.OperationId == _operation?.Id ? LeaseCore() : default);
            }
            if (_requests.Count >= MaxRequestReceipts) return AdmissionCore(LifecycleAdmissionKind.Rejected, "request_receipt_capacity");
            if (!HasEventCapacityCore()) return AdmissionCore(LifecycleAdmissionKind.Busy, "event_queue_capacity");
            ExpireCore(now);
            if (_operation?.Active == true)
            {
                if (_operation.Kind == request.Kind && _operation.Scope == request.Scope && _operation.HardRestart == request.HardRestart &&
                    (request.Kind != LifecycleOperationKind.Update || _operation.Update?.SameParameters(request.Update) == true) &&
                    (request.Kind != LifecycleOperationKind.Repair || _operation.Repair?.SameParameters(request.Repair) == true))
                {
                    AddReceipt(request, _operation);
                    return AdmissionCore(LifecycleAdmissionKind.Merged, "existing_operation");
                }
                if (request.Kind != LifecycleOperationKind.Stop && request.Kind != LifecycleOperationKind.Disconnect &&
                    !(request.Kind == LifecycleOperationKind.Restart && request.HardRestart))
                    return AdmissionCore(LifecycleAdmissionKind.Busy, "service_operation_active");
                FinishCore(LifecycleOutcome.Superseded, "preempted_by_" + request.Kind, now);
                QueueEventCore(_state, "operation_superseded", now);
            }
            else if (_state == LifecycleState.Ready &&
                (request.Kind == LifecycleOperationKind.Start || request.Kind == LifecycleOperationKind.Attach))
            {
                AddReceipt(request, _operation);
                return AdmissionCore(LifecycleAdmissionKind.Merged, "already_ready");
            }
            if (_effects.Any(effect => !effect.Completed) && request.Kind != LifecycleOperationKind.Stop &&
                request.Kind != LifecycleOperationKind.Disconnect && !(request.Kind == LifecycleOperationKind.Restart && request.HardRestart))
                return AdmissionCore(LifecycleAdmissionKind.Rejected, "pending_effects_require_observation");
            if (_state == LifecycleState.WaitingForEditor && !_resumeExistingAfterEditor && request.Kind == _pendingConnectionKind)
            {
                AddReceipt(request, _operation);
                return AdmissionCore(LifecycleAdmissionKind.Merged, "waiting_for_editor");
            }
            var previousProcess = _operation?.Process?.Copy();
            BeginCore(request, now, previousProcess);
            if (_editorBlocked && IsConnectionOnly(request.Kind)) EnterEditorWaitCore(now);
            return AdmissionCore(LifecycleAdmissionKind.Accepted, _state == LifecycleState.WaitingForEditor ? "waiting_for_editor" : "accepted");
        }

        private void BeginCore(LifecycleRequest request, long now, LifecycleProcessReceipt previousProcess, string predecessor = "")
        {
            ClearEditorWaitCore();
            _scope = request.Scope;
            _operation = new LifecycleOperationSnapshot {
                Id = Guid.NewGuid().ToString("N"), RequestId = request.RequestId, Scope = request.Scope,
                Kind = request.Kind, Origin = request.Origin, Outcome = LifecycleOutcome.Running,
                StartedAtMs = now, DeadlineMs = checked(now + request.TimeoutMs), HardRestart = request.HardRestart,
                Process = previousProcess, Update = request.Update?.Copy(), Repair = request.Repair?.Copy(),
                PredecessorOperationId = predecessor
            };
            RevokeConnectionEvidenceCore();
            AddReceipt(request, _operation);
            if (!string.IsNullOrEmpty(predecessor)) LinkSuccessorCore(predecessor, request.RequestId, _operation.Id);
            TransitionCore(LifecycleState.Preparing, "operation_accepted", now);
        }

        public bool Signal(LifecycleLease lease, LifecycleSignal signal, string reason = "")
        {
            bool result;
            lock (_sync) result = SignalCore(lease, signal, reason ?? "", Now());
            Publish();
            return result;
        }

        private bool SignalCore(LifecycleLease lease, LifecycleSignal signal, string reason, long now)
        {
            if (!OwnsCore(lease) || _operation == null) return false;
            var critical = signal == LifecycleSignal.Disconnected || signal == LifecycleSignal.Failed ||
                signal == LifecycleSignal.Canceled || signal == LifecycleSignal.CleanupRequired ||
                signal == LifecycleSignal.CleanupCompleted || (_operation.Active && now >= _operation.DeadlineMs);
            if (!HasEventCapacityCore(critical)) return false;
            if (_state == LifecycleState.Ready && signal == LifecycleSignal.Disconnected)
            {
                if (_editorBlocked || reason == "domain_reload")
                {
                    _editorBlocked = true;
                    if (reason == "domain_reload") _editorBlockReason = reason;
                    EnterEditorWaitCore(now);
                    return true;
                }
                // The loss and the new reconnect owner commit atomically before any observer runs.
                var request = new LifecycleRequest { RequestId = Guid.NewGuid().ToString("N"), Scope = _scope,
                    Kind = LifecycleOperationKind.Reconnect, Origin = LifecycleOrigin.Reconnect, TimeoutMs = _reconnectTimeoutMs };
                if (_requests.Count >= MaxRequestReceipts || _reconnectTimeoutMs > long.MaxValue - now)
                {
                    RevokeConnectionEvidenceCore();
                    TransitionCore(LifecycleState.Faulted, "request_receipt_capacity", now);
                    return true;
                }
                BeginCore(request, now, _operation.Process?.Copy());
                return true;
            }
            if (!_operation.Active) return false;
            if (ExpireCore(now)) return false;
            if (signal == LifecycleSignal.Disconnected && reason == "domain_reload")
                return ObserveEditorAvailabilityCore(true, true, reason, now);
            if (signal == LifecycleSignal.CleanupRequired)
            {
                if ((_operation.Kind != LifecycleOperationKind.Start && _operation.Kind != LifecycleOperationKind.Restart &&
                     _operation.Kind != LifecycleOperationKind.Update && _operation.Kind != LifecycleOperationKind.Repair) ||
                    _state == LifecycleState.CleaningUp || _operation.CleanupDispatched || string.IsNullOrEmpty(reason)) return false;
                _operation.PendingFailure = reason;
                RevokeConnectionEvidenceCore();
                TransitionCore(LifecycleState.CleaningUp, reason, now);
                return true;
            }
            if (signal == LifecycleSignal.CleanupCompleted)
            {
                if (_state != LifecycleState.CleaningUp || !_operation.CleanupDispatched || string.IsNullOrEmpty(_operation.PendingFailure)) return false;
                CompleteEffectCore(_operation.Id, LifecycleAction.Cleanup, now);
                _operation.Process = null;
                FinishCore(LifecycleOutcome.Failed, _operation.PendingFailure + "; owned_process_cleanup_verified", now);
                TransitionCore(LifecycleState.Faulted, _operation.Reason, now);
                return true;
            }
            if (signal == LifecycleSignal.Failed || signal == LifecycleSignal.Canceled)
            {
                if (_state == LifecycleState.CleaningUp && !string.IsNullOrEmpty(_operation.PendingFailure))
                    reason = _operation.PendingFailure + "; owned_process_cleanup_unverified: " + reason;
                ClearEditorWaitCore();
                FinishCore(signal == LifecycleSignal.Failed ? LifecycleOutcome.Failed : LifecycleOutcome.Canceled, reason, now);
                RevokeConnectionEvidenceCore();
                TransitionCore(signal == LifecycleSignal.Failed ? LifecycleState.Faulted : LifecycleState.Offline, reason, now);
                return true;
            }
            if (!_states[(int)_state].TryTransition(_operation.Kind, signal, out var next)) return false;
            if (!UpdateSignalAllowedCore(signal)) return false;
            if (!RepairSignalAllowedCore(signal)) return false;
            if (signal == LifecycleSignal.LaunchCompleted && !_operation.LaunchDispatched) return false;
            if (signal == LifecycleSignal.StopCompleted && !_operation.StopDispatched) return false;
            if (signal == LifecycleSignal.BootstrapSucceeded && !HasBootstrapEvidenceCore()) return false;
            if (signal == LifecycleSignal.BootstrapSucceeded && _effects.Any(effect => !effect.Completed)) return false;
            if (signal == LifecycleSignal.Disconnected) RevokeConnectionEvidenceCore();
            if (signal == LifecycleSignal.StopCompleted)
            {
                CompleteEffectCore(_operation.Id, LifecycleAction.Stop, now);
                _operation.Process = null;
            }
            if (signal == LifecycleSignal.LaunchCompleted) CompleteEffectCore(_operation.Id, LifecycleAction.Launch, now);
            if (signal == LifecycleSignal.PreparedForLaunch)
                _operation.Process = null;
            if (next == LifecycleState.Ready || next == LifecycleState.Offline)
                FinishCore(LifecycleOutcome.Succeeded, reason, now);
            TransitionCore(next, reason.Length == 0 ? signal.ToString() : reason, now);
            if (_editorBlocked && IsConnectionPhase(next)) EnterEditorWaitCore(now);
            return true;
        }

        public bool Tick(LifecycleLease lease)
        {
            bool changed;
            lock (_sync) changed = HasEventCapacityCore(critical: true) && OwnsCore(lease) && ExpireCore(Now());
            Publish();
            return changed;
        }

        // Return true once, then persist Snapshot before performing the non-idempotent effect.
        // A restored true marker permits observing the original effect, never dispatching again.
        public bool TryMarkDispatched(LifecycleLease lease, LifecycleAction action)
        {
            var marked = false;
            lock (_sync)
            {
                var now = Now();
                if (HasEventCapacityCore() && OwnsCore(lease) && _operation?.Active == true && !ExpireCore(now) && !_effects.Any(effect => !effect.Completed))
                {
                    if (action == LifecycleAction.Launch && _state == LifecycleState.Launching && !_operation.LaunchDispatched)
                    { _operation.LaunchDispatched = true; marked = true; }
                    else if (action == LifecycleAction.Stop && _state == LifecycleState.Stopping && !_operation.StopDispatched)
                    { _operation.StopDispatched = true; marked = true; }
                    else if (action == LifecycleAction.Cleanup && _state == LifecycleState.CleaningUp && !_operation.CleanupDispatched)
                    { _operation.CleanupDispatched = true; marked = true; }
                    else if ((action == LifecycleAction.InstallPackage || action == LifecycleAction.ActivateRuntime) &&
                        _operation.Kind == LifecycleOperationKind.Update && _state == LifecycleState.ApplyingUpdate &&
                        HasCompletedEffectCore(LifecycleAction.Stop) && !_operation.UpdateApplicationVerified &&
                        (action != LifecycleAction.InstallPackage || _operation.Update.RequiresReload) &&
                        !_effects.Any(effect => effect.OperationId == _operation.Id && effect.Action == action))
                    { marked = true; }
                    else if (action == LifecycleAction.RepairRuntime && _operation.Kind == LifecycleOperationKind.Repair &&
                        _state == LifecycleState.Repairing && HasCompletedEffectCore(LifecycleAction.Stop) &&
                        HasCompletedEffectCore(LifecycleAction.ResetActivity) && !_operation.RepairVerified &&
                        !_effects.Any(effect => effect.OperationId == _operation.Id && effect.Action == action))
                    { marked = true; }
                    else if (action == LifecycleAction.ResetActivity && !_operation.ResetActivityDispatched &&
                        (_state == LifecycleState.Stopping || _state == LifecycleState.CleaningUp || _state == LifecycleState.Connecting ||
                         _state == LifecycleState.Authenticating || _state == LifecycleState.Synchronizing))
                    { _operation.ResetActivityDispatched = true; marked = true; }
                    if (marked)
                    {
                        _effects.Add(new LifecycleActionEvidence { OperationId = _operation.Id, Action = action, DispatchedAtMs = now });
                        QueueEventCore(_state, "action_marked_" + action, now);
                    }
                }
            }
            Publish();
            return marked;
        }

        // Only call after observing the original effect. This never redispatches it.
        public bool AcknowledgeEffect(LifecycleLease lease, string operationId, LifecycleAction action)
        {
            // Package completion additionally requires the exact target loaded in a new domain.
            if (action == LifecycleAction.InstallPackage || action == LifecycleAction.RepairRuntime) return false;
            var acknowledged = false;
            lock (_sync)
            {
                var now = Now();
                if (HasEventCapacityCore() && OwnsCore(lease) && _operation != null)
                {
                    // A terminal stop may receive later OS facts without reopening its owner or deadline.
                    var terminalStop = !_operation.Active && operationId == _operation.Id &&
                        action == LifecycleAction.Stop && _operation.StopDispatched &&
                        (_operation.Outcome == LifecycleOutcome.Failed || _operation.Outcome == LifecycleOutcome.TimedOut);
                    if (terminalStop || (_operation.Active && !ExpireCore(now)))
                    {
                        acknowledged = CompleteEffectCore(operationId, action, now);
                        if (acknowledged)
                        {
                            if (terminalStop) _operation.Process = null;
                            QueueEventCore(_state, "effect_observed_" + action, now);
                        }
                    }
                }
            }
            Publish();
            return acknowledged;
        }

        private bool CompleteEffectCore(string operationId, LifecycleAction action, long now)
        {
            var effect = _effects.FirstOrDefault(candidate => candidate.OperationId == operationId && candidate.Action == action && !candidate.Completed);
            if (effect == null) return false;
            effect.Completed = true;
            effect.CompletedAtMs = now;
            return true;
        }

        public bool SetProcessReceipt(LifecycleLease lease, LifecycleProcessReceipt receipt)
        {
            var recorded = false;
            lock (_sync)
            {
                var now = Now();
                if (HasEventCapacityCore() && OwnsCore(lease) && _operation?.Active == true && !ExpireCore(now) && receipt != null &&
                    receipt.ProcessId >= 0 && receipt.ProcessCreatedAtTicks >= 0 &&
                    (_state == LifecycleState.Preparing || _state == LifecycleState.Launching || _state == LifecycleState.Connecting ||
                     _state == LifecycleState.Authenticating || _state == LifecycleState.Synchronizing))
                {
                    // Process fields are optional diagnostics. The adapter correlates the
                    // current operation/transport before reporting its connection receipt.
                    _operation.Process = receipt.Copy();
                    if (_state != LifecycleState.Synchronizing) _operation.Process.BootstrapVerified = false;
                    QueueEventCore(_state, "process_receipt", now);
                    recorded = true;
                }
            }
            Publish();
            return recorded;
        }

        public bool SetServiceLifetime(LifecycleLease lease, string serviceLifetime, bool activityResetVerified = false)
        {
            var changed = false;
            lock (_sync)
            {
                var now = Now();
                var reset = _operation?.ResetActivityDispatched == true;
                var attachment = _state == LifecycleState.Connecting || _state == LifecycleState.Authenticating || _state == LifecycleState.Synchronizing;
                if (HasEventCapacityCore() && OwnsCore(lease) && _operation?.Active == true && !ExpireCore(now) &&
                    (reset || (attachment && (string.IsNullOrEmpty(_serviceLifetime) || _serviceLifetime == serviceLifetime || activityResetVerified))) &&
                    !string.IsNullOrWhiteSpace(serviceLifetime))
                {
                    _serviceLifetime = serviceLifetime;
                    CompleteEffectCore(_operation.Id, LifecycleAction.ResetActivity, now);
                    QueueEventCore(_state, "service_lifetime_changed", now);
                    changed = true;
                }
            }
            Publish();
            return changed;
        }

        public LifecycleAdmission Restore(LifecycleSnapshot persisted, LifecycleRequest reconnect = null)
        {
            LifecycleAdmission result;
            lock (_sync) result = RestoreCore(persisted, reconnect?.Copy(), Now());
            Publish();
            return result;
        }

        private LifecycleAdmission RestoreCore(LifecycleSnapshot persisted, LifecycleRequest reconnect, long now)
        {
            if (_restored) return AdmissionCore(LifecycleAdmissionKind.Rejected, "restore_already_completed");
            if (!HasEventCapacityCore()) return AdmissionCore(LifecycleAdmissionKind.Busy, "event_queue_capacity");
            _restored = true;
            if (persisted == null)
            {
                TransitionCore(LifecycleState.Offline, "no_saved_operation", now);
                return AdmissionCore(LifecycleAdmissionKind.Accepted, "offline");
            }
            if ((persisted.SchemaVersion != 1 && persisted.SchemaVersion != 2 && persisted.SchemaVersion != 3 && persisted.SchemaVersion != 4) || persisted.EditorSessionId != _editorSessionId ||
                (_scope.Length > 0 && persisted.Scope != _scope) || !Enum.IsDefined(typeof(LifecycleState), persisted.State))
            {
                // A former Editor's record can be displayed by the adapter, never resumed here.
                TransitionCore(LifecycleState.Offline, "saved_operation_not_current", now);
                return AdmissionCore(LifecycleAdmissionKind.Rejected, "saved_operation_not_current");
            }
            var records = persisted.Requests ?? Array.Empty<LifecycleRequestReceipt>();
            var effects = persisted.Effects ?? Array.Empty<LifecycleActionEvidence>();
            if (!SavedSnapshotIsValid(persisted, records, effects, now))
            {
                _restoreInvalid = true;
                TransitionCore(LifecycleState.Faulted, "saved_operation_invalid", now);
                return AdmissionCore(LifecycleAdmissionKind.Rejected, "saved_operation_invalid");
            }
            _scope = persisted.Scope;
            _serviceLifetime = persisted.ServiceLifetime ?? "";
            _generation = Math.Max(_generation, persisted.Generation);
            _sequence = Math.Max(_sequence, persisted.Sequence);
            foreach (var record in records) _requests.Add(record.Request.RequestId, record.Copy());
            _effects.AddRange(effects.Select(effect => effect.Copy()));
            _operation = persisted.Operation?.Copy();
            RestoreEditorWaitCore(persisted);
            RevokeConnectionEvidenceCore();
            if (persisted.State == LifecycleState.WaitingForEditor)
            {
                if (_operation?.Active == true && ExpireCore(now))
                    return AdmissionCore(LifecycleAdmissionKind.Accepted, "restored_expired");
                TransitionCore(LifecycleState.WaitingForEditor, "editor_wait_restored", now);
                return AdmissionCore(LifecycleAdmissionKind.Accepted, "editor_wait_restored");
            }
            if (_operation?.Active == true)
            {
                if (ExpireCore(now)) return AdmissionCore(LifecycleAdmissionKind.Accepted, "restored_expired");
                var state = persisted.State;
                if (state == LifecycleState.Authenticating || state == LifecycleState.Synchronizing || state == LifecycleState.VerifyingUpdate)
                    state = LifecycleState.Connecting;
                if (_operation.Kind == LifecycleOperationKind.Update) _operation.UpdateVersionVerified = false;
                if (state == LifecycleState.Ready || state == LifecycleState.Offline || state == LifecycleState.Faulted || state == LifecycleState.Restoring)
                {
                    FinishCore(LifecycleOutcome.Failed, "saved_active_state_invalid", now);
                    TransitionCore(LifecycleState.Faulted, "saved_active_state_invalid", now);
                    return AdmissionCore(LifecycleAdmissionKind.Rejected, "saved_active_state_invalid");
                }
                TransitionCore(state, "operation_restored", now);
                return AdmissionCore(LifecycleAdmissionKind.Accepted, "operation_restored");
            }
            TransitionCore(persisted.State == LifecycleState.Faulted ? LifecycleState.Faulted : LifecycleState.Offline,
                "saved_terminal_preserved", now);
            if (persisted.State == LifecycleState.Ready && _operation?.Outcome == LifecycleOutcome.Succeeded && reconnect != null)
            {
                if (reconnect.Kind != LifecycleOperationKind.Reconnect || reconnect.Origin != LifecycleOrigin.DomainReload)
                    return AdmissionCore(LifecycleAdmissionKind.Rejected, "reload_requires_reconnect_request");
                return AdmitCore(reconnect, now);
            }
            return AdmissionCore(LifecycleAdmissionKind.Accepted, "terminal_history_only");
        }

        private static string ValidateRequest(LifecycleRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.RequestId) || string.IsNullOrWhiteSpace(request.Scope)) return "request_identity_required";
            if (!Enum.IsDefined(typeof(LifecycleOperationKind), request.Kind) || !Enum.IsDefined(typeof(LifecycleOrigin), request.Origin)) return "request_kind_invalid";
            if (request.TimeoutMs <= 0 || request.TimeoutMs > long.MaxValue / 2) return "request_timeout_invalid";
            if (request.HardRestart && request.Kind != LifecycleOperationKind.Restart) return "hard_restart_kind_invalid";
            if (request.Kind == LifecycleOperationKind.Update && !ValidUpdateSpec(request.Update)) return "update_target_required";
            if (request.Kind != LifecycleOperationKind.Update && !EmptyUpdateSpec(request.Update)) return "unexpected_update_target";
            if (request.Kind == LifecycleOperationKind.Repair && !ValidRepairSpec(request.Repair)) return "repair_context_required";
            if (request.Kind != LifecycleOperationKind.Repair && !EmptyRepairSpec(request.Repair)) return "unexpected_repair_context";
            return "";
        }

        private static bool SavedSnapshotIsValid(LifecycleSnapshot snapshot, LifecycleRequestReceipt[] records,
            LifecycleActionEvidence[] effects, long now)
        {
            if (!SavedEditorWaitIsValid(snapshot, records)) return false;
            if (snapshot.Scope == null || snapshot.Generation < 0 || snapshot.Generation == long.MaxValue ||
                snapshot.Sequence < 0 || snapshot.Sequence == long.MaxValue || snapshot.CapturedAtMs < 0 ||
                records.Length > MaxRequestReceipts || effects.Length > MaxRequestReceipts * 7) return false;
            if (records.Any(record => record?.Request == null || ValidateRequest(record.Request).Length != 0 ||
                record.Request.Scope != snapshot.Scope || string.IsNullOrWhiteSpace(record.OperationId) ||
                !Enum.IsDefined(typeof(LifecycleOutcome), record.Outcome) || record.DeadlineMs <= 0)) return false;
            if (records.Select(record => record.Request.RequestId).Distinct(StringComparer.Ordinal).Count() != records.Length) return false;
            if (snapshot.SchemaVersion < 3 && records.Any(record => record.Request.Kind == LifecycleOperationKind.Repair)) return false;
            if (effects.Any(effect => effect == null || string.IsNullOrWhiteSpace(effect.OperationId) ||
                !Enum.IsDefined(typeof(LifecycleAction), effect.Action) || effect.DispatchedAtMs < 0 ||
                effect.DispatchedAtMs > snapshot.CapturedAtMs ||
                (effect.Completed && (effect.CompletedAtMs < effect.DispatchedAtMs || effect.CompletedAtMs > snapshot.CapturedAtMs)) ||
                (!effect.Completed && effect.CompletedAtMs != 0) || !records.Any(record => record.OperationId == effect.OperationId))) return false;
            if (effects.Select(effect => effect.OperationId + ":" + effect.Action).Distinct(StringComparer.Ordinal).Count() != effects.Length) return false;
            if (effects.Any(effect => effect.Action == LifecycleAction.RepairRuntime && !records.Any(record =>
                record.OperationId == effect.OperationId && record.Request.Kind == LifecycleOperationKind.Repair))) return false;
            var operation = snapshot.Operation;
            if (operation == null)
                return records.All(record => record.Outcome != LifecycleOutcome.Running) &&
                    (snapshot.State == LifecycleState.Restoring || snapshot.State == LifecycleState.Offline || snapshot.State == LifecycleState.Faulted);
            if (string.IsNullOrWhiteSpace(operation.Id) || operation.Scope != snapshot.Scope ||
                !Enum.IsDefined(typeof(LifecycleOperationKind), operation.Kind) || !Enum.IsDefined(typeof(LifecycleOrigin), operation.Origin) ||
                !Enum.IsDefined(typeof(LifecycleOutcome), operation.Outcome) || operation.StartedAtMs < 0 || operation.StartedAtMs > now ||
                operation.DeadlineMs <= operation.StartedAtMs || operation.DeadlineMs - operation.StartedAtMs > long.MaxValue / 2 ||
                (operation.HardRestart && operation.Kind != LifecycleOperationKind.Restart) ||
                (!operation.Active && (operation.EndedAtMs < operation.StartedAtMs || operation.EndedAtMs > snapshot.CapturedAtMs))) return false;
            var owner = records.FirstOrDefault(record => record.Request.RequestId == operation.RequestId);
            if (owner == null || owner.OperationId != operation.Id || owner.Request.Kind != operation.Kind ||
                owner.Request.Origin != operation.Origin || owner.Request.HardRestart != operation.HardRestart ||
                owner.Request.TimeoutMs != operation.DeadlineMs - operation.StartedAtMs) return false;
            if (!SavedUpdateIsValid(snapshot, effects, owner.Request)) return false;
            if (!SavedRepairIsValid(snapshot, effects, owner.Request)) return false;
            if (records.Any(record => record.OperationId == operation.Id &&
                (record.Outcome != operation.Outcome || record.DeadlineMs != operation.DeadlineMs))) return false;
            if (records.Any(record => record.Outcome == LifecycleOutcome.Running && record.OperationId != operation.Id)) return false;
            // A missing dispatch receipt is not permission to repeat a side effect after reload.
            if (operation.LaunchDispatched != effects.Any(effect => effect.OperationId == operation.Id && effect.Action == LifecycleAction.Launch) ||
                operation.StopDispatched != effects.Any(effect => effect.OperationId == operation.Id && effect.Action == LifecycleAction.Stop) ||
                operation.ResetActivityDispatched != effects.Any(effect => effect.OperationId == operation.Id && effect.Action == LifecycleAction.ResetActivity) ||
                operation.CleanupDispatched != effects.Any(effect => effect.OperationId == operation.Id && effect.Action == LifecycleAction.Cleanup)) return false;
            if (snapshot.State == LifecycleState.CleaningUp &&
                (!operation.Active || string.IsNullOrEmpty(operation.PendingFailure) ||
                 (operation.Kind != LifecycleOperationKind.Start && operation.Kind != LifecycleOperationKind.Restart &&
                  operation.Kind != LifecycleOperationKind.Update && operation.Kind != LifecycleOperationKind.Repair))) return false;
            if (operation.Process != null && (operation.Process.ProcessId < 0 || operation.Process.ProcessCreatedAtTicks < 0)) return false;
            return true;
        }

        private bool ExpireCore(long now)
        {
            if (_operation?.Active != true || now < _operation.DeadlineMs) return false;
            var reason = _state == LifecycleState.CleaningUp && !string.IsNullOrEmpty(_operation.PendingFailure)
                ? _operation.PendingFailure + "; owned_process_cleanup_unverified: service_operation_timeout"
                : "service_operation_timeout";
            ClearEditorWaitCore();
            FinishCore(LifecycleOutcome.TimedOut, reason, now);
            RevokeConnectionEvidenceCore();
            TransitionCore(LifecycleState.Faulted, reason, now);
            return true;
        }

        private void FinishCore(LifecycleOutcome outcome, string reason, long now)
        {
            if (_operation?.Active != true) return;
            _operation.Outcome = outcome;
            _operation.Reason = reason ?? "";
            _operation.EndedAtMs = now;
            foreach (var receipt in _requests.Values)
                if (receipt.OperationId == _operation.Id) { receipt.Outcome = outcome; receipt.Reason = _operation.Reason; }
        }

        private bool HasBootstrapEvidenceCore() => _operation.Process != null &&
            !string.IsNullOrWhiteSpace(_operation.Process.ConnectionId) && _operation.Process.BootstrapVerified;

        private void RevokeConnectionEvidenceCore()
        {
            if (_operation?.Process == null) return;
            _operation.Process.ConnectionId = "";
            _operation.Process.BootstrapVerified = false;
        }

        private void AddReceipt(LifecycleRequest request, LifecycleOperationSnapshot operation) =>
            _requests.Add(request.RequestId, new LifecycleRequestReceipt { Request = request.Copy(),
                OperationId = operation.Id, Outcome = operation.Outcome, DeadlineMs = operation.DeadlineMs, Reason = operation.Reason,
                PredecessorOperationId = operation.PredecessorOperationId,
                SuccessorRequestId = operation.SuccessorRequestId, SuccessorOperationId = operation.SuccessorOperationId });

        private long Now() => Math.Max(_lastCommittedAt, Math.Max(0, _clock()));
        // Normal admission may emit two events. Reserve two more for connection loss and
        // the current owner's terminal outcome, so backpressure never preserves readiness.
        // Once normal work is blocked, no new connection or owner can consume that reserve.
        private bool HasEventCapacityCore(bool critical = false) => critical
            ? _events.Count < MaxPendingEvents : _events.Count <= MaxPendingEvents - 4;
        private long RemainingCore(long now) => _operation?.Active == true ? Math.Max(0, _operation.DeadlineMs - now) : 0;
        private LifecycleLease LeaseCore() => new LifecycleLease(_machineId, _operation?.Id ?? "", _generation, _state);
        private bool OwnsCore(LifecycleLease lease) => lease.MachineId == _machineId &&
            lease.OperationId == (_operation?.Id ?? "") && lease.Generation == _generation && lease.State == _state;

        private LifecycleAdmission AdmissionCore(LifecycleAdmissionKind kind, string reason) =>
            new LifecycleAdmission(kind, reason, _operation?.Id ?? "", _operation?.Outcome ?? LifecycleOutcome.Succeeded,
                _operation?.DeadlineMs ?? 0, LeaseCore());

        private void TransitionCore(LifecycleState next, string reason, long now)
        {
            var previous = _state;
            _state = next;
            ++_generation;
            QueueEventCore(previous, reason, now);
        }

        private void QueueEventCore(LifecycleState previous, string reason, long now)
        {
            _lastCommittedAt = now;
            ++_sequence;
            _events.Enqueue(new LifecycleChanged(_sequence, previous, reason, SnapshotCore(now)));
        }

        private LifecycleSnapshot SnapshotCore(long now) => new LifecycleSnapshot {
            EditorSessionId = _editorSessionId, Scope = _scope, ServiceLifetime = _serviceLifetime,
            State = _state, Generation = _generation, Sequence = _sequence, CapturedAtMs = now,
            EditorBlocked = _editorBlocked, EditorBlockReason = _editorBlockReason,
            PendingConnectionRequestId = _pendingConnectionRequestId, PendingConnectionTimeoutMs = _pendingConnectionTimeoutMs,
            PendingConnectionKind = _pendingConnectionKind, ResumeExistingAfterEditor = _resumeExistingAfterEditor,
            EditorResumeState = _editorResumeState,
            Operation = _operation?.Copy(), Requests = _requests.Values.Select(r => r.Copy()).ToArray(),
            Effects = _effects.Select(effect => effect.Copy()).ToArray()
        };

        private void Publish()
        {
            if (!_deferNotifications) DrainNotifications();
        }

        /// <summary>Delivers pending ordered notifications on the caller's thread, outside the state lock.</summary>
        public void DrainNotifications()
        {
            int remaining;
            lock (_sync)
            {
                if (_publishing) return;
                _publishing = true;
                // Deferred adapters yield to their host after the initial backlog. An observer
                // that produces another event cannot keep one main-thread pump alive forever.
                remaining = _deferNotifications ? _events.Count : int.MaxValue;
            }
            while (true)
            {
                LifecycleChanged change;
                Delegate[] listeners;
                lock (_sync)
                {
                    if (_events.Count == 0 || remaining == 0) { _publishing = false; return; }
                    change = _events.Dequeue();
                    if (_deferNotifications) --remaining;
                    listeners = Changed?.GetInvocationList() ?? Array.Empty<Delegate>();
                }
                foreach (var listener in listeners)
                {
                    try
                    {
                        ((Action<LifecycleChanged>)listener)(change.DetachedCopy());
                    }
                    catch (Exception exception)
                    {
                        var faults = ObserverFaulted?.GetInvocationList() ?? Array.Empty<Delegate>();
                        foreach (var fault in faults)
                        {
                            try { ((Action<Exception>)fault)(exception); }
                            catch { /* A broken diagnostic sink cannot stop core progress or other observers. */ }
                        }
                    }
                }
            }
        }
    }
}
