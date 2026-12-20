// SPDX-License-Identifier: MIT
#if UNITY_EDITOR && UPILOT
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Lifecycle;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.connection_recovery_contract", Subtitle = "验证连接恢复契约", Description = "验证计划内的编辑器中断、新连接准入，以及对过期回调的隔离。")]
    public sealed class ConnectionRecoveryContractStep : FlowJsonStepBase
    {
        private static readonly string[] Scenarios = { "interrupted_stages", "reload_cycles", "connected_and_stop",
            "deadline_and_failures", "transactions", "local_facts", "adapter_callbacks", "snapshot_validation" };
        private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        private int _checks;
        private Task _pendingAdapterPreparation;
        private Action _finishAdapterChecks;
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("scenario", required: true, allowed: Scenarios);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Integer("checks", min: 1);
        protected override string[] AllowedModes => new[] { "edit" };

        protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments)
        {
            switch (arguments.String("scenario"))
            {
                case "interrupted_stages": InterruptedStages(); break;
                case "reload_cycles": ReloadCycles(); break;
                case "connected_and_stop": ConnectedAndStop(); break;
                case "deadline_and_failures": DeadlinesAndFailures(); break;
                case "transactions": Transactions(); PendingEffectObservation(); break;
                case "local_facts": LocalFacts(); break;
                case "adapter_callbacks": AdapterCallbacks(); break;
                case "snapshot_validation": SnapshotValidation(); break;
                default: throw new InvalidOperationException("Unknown contract scenario.");
            }
            CompleteChecks(phase);
        }

        protected override void Observe(FlowCommittedPhase phase, FlowArgumentReader arguments) => CompleteChecks(phase);

        private void CompleteChecks(FlowCommittedPhase phase)
        {
            if (_pendingAdapterPreparation != null && !_pendingAdapterPreparation.IsCompleted) return;
            var finish = _finishAdapterChecks;
            _finishAdapterChecks = null;
            finish?.Invoke();
            Output(phase, "checks", (long)_checks);
            Succeed();
        }

        private void Check(bool condition, string message)
        {
            ++_checks;
            if (!condition) throw new InvalidOperationException("CONNECTION_RECOVERY_CONTRACT: " + message);
        }
        private static object Call(object target, string name, params object[] args) =>
            (target as Type ?? target.GetType()).GetMethod(name, Flags).Invoke(target is Type ? null : target, args);
        private static object Get(object target, string name) => target.GetType().GetField(name, Flags).GetValue(target);
        private static void Set(object target, string name, object value) => target.GetType().GetField(name, Flags).SetValue(target, value);
        private static object Blank(Type type) => FormatterServices.GetUninitializedObject(type);

        private sealed class Fixture
        {
            internal long Now = 1000;
            internal ServiceLifecycleMachine Machine;
            internal Fixture() { Machine = NewMachine(); Machine.Restore(null); }
            internal ServiceLifecycleMachine NewMachine() => new(() => Now, "contract-editor", "contract-project", 120000, "original-lifetime");
            internal LifecycleSnapshot Snapshot => Machine.Snapshot();
            internal LifecycleRequest Request(LifecycleOperationKind kind = LifecycleOperationKind.Attach) => new() {
                RequestId = Guid.NewGuid().ToString("N"), Scope = "contract-project", Kind = kind,
                Origin = LifecycleOrigin.User, TimeoutMs = 120000
            };
            internal void Signal(LifecycleSignal signal)
            {
                if (!Machine.Signal(Machine.CaptureLease(), signal)) throw new InvalidOperationException("Fixture transition rejected: " + signal);
            }
            internal void Advance(LifecycleState state)
            {
                if (state == LifecycleState.Preparing) return;
                Signal(LifecycleSignal.PreparedForAttach);
                if (state == LifecycleState.Connecting) return;
                Signal(LifecycleSignal.SocketConnected);
                if (state == LifecycleState.Authenticating) return;
                Signal(LifecycleSignal.AuthenticationSucceeded);
                if (state == LifecycleState.Synchronizing) return;
                Machine.SetProcessReceipt(Machine.CaptureLease(), new LifecycleProcessReceipt {
                    ProcessId = 123, ConnectionId = "original-session", ServerInstanceId = "server", BootstrapVerified = true
                });
                Signal(LifecycleSignal.BootstrapSucceeded);
            }
            internal LifecycleAdmission Reload()
            {
                var saved = JsonUtility.FromJson<LifecycleSnapshot>(JsonUtility.ToJson(Snapshot));
                Machine = NewMachine();
                return Machine.Restore(saved);
            }
        }

        private void InterruptedStages()
        {
            foreach (var kind in new[] { LifecycleOperationKind.Attach, LifecycleOperationKind.Reconnect })
            foreach (var state in new[] { LifecycleState.Preparing, LifecycleState.Connecting, LifecycleState.Authenticating, LifecycleState.Synchronizing })
            {
                var f = new Fixture();
                var request = f.Request(kind);
                f.Machine.Admit(request); f.Advance(state);
                var old = f.Snapshot.Operation; var lease = f.Machine.CaptureLease();
                ++f.Now;
                f.Machine.ObserveEditorAvailability(true, reason: "compilation");
                Check(f.Snapshot.State == LifecycleState.WaitingForEditor && f.Snapshot.Operation.Outcome == LifecycleOutcome.Superseded, "interrupted owner terminates: " + state);
                Check(f.Snapshot.Operation.Id == old.Id && f.Snapshot.Operation.DeadlineMs == old.DeadlineMs, "original receipt and deadline retained");
                var successor = f.Snapshot.PendingConnectionRequestId;
                f.Now += 600000;
                Check(!f.Machine.Tick(f.Machine.CaptureLease()) && f.Snapshot.State == LifecycleState.WaitingForEditor, "long compile does not spend a new connection budget");
                Check(f.Reload().Accepted && f.Snapshot.PendingConnectionRequestId == successor, "reload preserves the one pending intent");
                f.Machine.ObserveEditorAvailability(false);
                var current = f.Snapshot.Operation;
                Check(current.Id != old.Id && current.RequestId == successor && current.StartedAtMs == f.Now &&
                    current.DeadlineMs == f.Now + request.TimeoutMs && f.Snapshot.State == LifecycleState.Preparing, "fresh first connection budget");
                Check(current.PredecessorOperationId == old.Id && f.Snapshot.Requests.Single(r => r.Request.RequestId == request.RequestId).SuccessorOperationId == current.Id, "bidirectional correlation");
                Check(!f.Machine.Signal(lease, LifecycleSignal.AuthenticationSucceeded), "old lease cannot advance successor");
                Check(f.Machine.Admit(request).Outcome == LifecycleOutcome.Superseded, "duplicate original request remains terminal");
            }
        }

        private void ReloadCycles()
        {
            var f = new Fixture(); f.Machine.Admit(f.Request()); f.Advance(LifecycleState.Synchronizing);
            for (int cycle = 0; cycle < 3; ++cycle)
            {
                var old = f.Snapshot.Operation.Id;
                f.Machine.ObserveEditorAvailability(true, true, "domain_reload");
                var pending = f.Snapshot.PendingConnectionRequestId;
                int receipts = f.Snapshot.Requests.Length;
                f.Machine.ObserveEditorAvailability(true, true, "domain_reload");
                f.Now += 500000;
                Check(f.Reload().Accepted && f.Reload().Accepted, "multiple domain restores are valid");
                Check(f.Snapshot.PendingConnectionRequestId == pending && f.Snapshot.Requests.Length == receipts, "reload does not duplicate admission");
                f.Machine.ObserveEditorAvailability(false);
                var renewed = f.Snapshot.Operation.Id;
                f.Machine.ObserveEditorAvailability(false);
                Check(renewed != old && f.Snapshot.Operation.Id == renewed && f.Snapshot.Requests.Length == receipts + 1, "one admission after each stable boundary");
                f.Advance(LifecycleState.Synchronizing);
            }
            f.Machine.SetProcessReceipt(f.Machine.CaptureLease(), new LifecycleProcessReceipt { ConnectionId = "fresh", BootstrapVerified = true });
            f.Signal(LifecycleSignal.BootstrapSucceeded);
            Check(f.Machine.IsReady && f.Snapshot.ServiceLifetime == "original-lifetime", "repeated reload preserves service activity lifetime");
        }

        private void ConnectedAndStop()
        {
            var f = new Fixture(); f.Machine.Admit(f.Request()); f.Advance(LifecycleState.Ready);
            var old = f.Snapshot.Operation;
            f.Machine.ObserveEditorAvailability(true, reason: "compilation");
            Check(f.Machine.IsReady && f.Snapshot.Operation.Process.ConnectionId == old.Process.ConnectionId, "compilation start preserves a ready connection");
            f.Machine.ObserveEditorAvailability(false);
            Check(f.Snapshot.Operation.Id == old.Id, "compile without reload does not reconnect");
            f.Machine.ObserveEditorAvailability(true, true, "domain_reload");
            Check(!f.Machine.IsReady && f.Snapshot.Operation.Outcome == LifecycleOutcome.Succeeded, "actual reload revokes readiness without rewriting prior success");
            f.Now += 600000; f.Reload(); f.Machine.ObserveEditorAvailability(false);
            Check(f.Snapshot.Operation.Kind == LifecycleOperationKind.Reconnect && f.Snapshot.Operation.Id != old.Id, "ready reload uses a new reconnect request");
            foreach (var kind in new[] { LifecycleOperationKind.Stop, LifecycleOperationKind.Disconnect })
            {
                f = new Fixture(); f.Machine.Admit(f.Request()); f.Machine.ObserveEditorAvailability(true, reason: "compilation");
                f.Machine.Admit(f.Request(kind));
                if (kind == LifecycleOperationKind.Stop)
                {
                    f.Signal(LifecycleSignal.PreparedForStop);
                    f.Machine.TryMarkDispatched(f.Machine.CaptureLease(), LifecycleAction.Stop);
                    f.Signal(LifecycleSignal.StopCompleted);
                }
                else f.Signal(LifecycleSignal.Disconnected);
                var stopped = f.Snapshot.Operation.Id;
                f.Machine.ObserveEditorAvailability(false);
                Check(f.Snapshot.State == LifecycleState.Offline && f.Snapshot.Operation.Id == stopped &&
                    string.IsNullOrEmpty(f.Snapshot.PendingConnectionRequestId), "explicit stop prevents resurrection: " + kind);
            }
        }

        private void DeadlinesAndFailures()
        {
            foreach (int offset in new[] { -1, 0, 1 })
            {
                var f = new Fixture(); f.Machine.Admit(f.Request()); f.Advance(LifecycleState.Authenticating);
                f.Now = f.Snapshot.Operation.DeadlineMs + offset;
                f.Machine.ObserveEditorAvailability(true, true, "domain_reload");
                Check(f.Snapshot.Operation.Outcome == (offset < 0 ? LifecycleOutcome.Superseded : LifecycleOutcome.TimedOut), "deadline boundary: " + offset);
                if (offset >= 0)
                {
                    var id = f.Snapshot.Operation.Id; f.Machine.ObserveEditorAvailability(false);
                    Check(f.Snapshot.State == LifecycleState.Faulted && f.Snapshot.Operation.Id == id, "expired request never revives");
                }
            }
            foreach (string failure in new[] { "authentication_rejected", "PROJECT_IDENTITY_MISMATCH", "VERSION_MISMATCH" })
            {
                var f = new Fixture(); f.Machine.Admit(f.Request()); f.Advance(LifecycleState.Authenticating);
                f.Machine.Signal(f.Machine.CaptureLease(), LifecycleSignal.Failed, failure);
                f.Machine.ObserveEditorAvailability(true, true, "domain_reload"); f.Reload(); f.Machine.ObserveEditorAvailability(false);
                Check(f.Snapshot.State == LifecycleState.Faulted && f.Snapshot.Operation.Reason == failure, "real failure remains visible: " + failure);
            }
            var busy = new Fixture(); busy.Machine.ObserveEditorAvailability(true, reason: "compilation");
            var admitted = busy.Machine.Admit(busy.Request());
            var pending = busy.Snapshot.PendingConnectionRequestId;
            Check(admitted.Outcome == LifecycleOutcome.Superseded && admitted.Reason == "waiting_for_editor", "request during compilation reports the actual interrupted outcome");
            Check(busy.Machine.Admit(busy.Request()).Kind == LifecycleAdmissionKind.Merged &&
                busy.Snapshot.PendingConnectionRequestId == pending, "repeated connect while waiting shares one pending successor");
        }

        private void Transactions()
        {
            foreach (var kind in new[] { LifecycleOperationKind.Start, LifecycleOperationKind.Restart, LifecycleOperationKind.Repair, LifecycleOperationKind.Update })
            {
                var f = new Fixture(); var request = f.Request(kind);
                if (kind == LifecycleOperationKind.Repair) request.Repair = new LifecycleRepairSpec {
                    PackageContext = "package", PackageVersion = "1", RuntimeContext = "runtime", HttpPort = 8011, WsPort = 8765 };
                if (kind == LifecycleOperationKind.Update) request.Update = new LifecycleUpdateSpec {
                    OwnerId = "update", PackageVersion = "1", ServerVersion = "1", SourceDomainId = "old-domain" };
                Check(f.Machine.Admit(request).Accepted, "transaction admitted: " + kind);
                if (kind == LifecycleOperationKind.Start || kind == LifecycleOperationKind.Restart)
                {
                    if (kind == LifecycleOperationKind.Restart)
                    {
                        f.Signal(LifecycleSignal.PreparedForStop);
                        f.Machine.TryMarkDispatched(f.Machine.CaptureLease(), LifecycleAction.Stop);
                        f.Signal(LifecycleSignal.StopCompleted);
                    }
                    else f.Signal(LifecycleSignal.PreparedForLaunch);
                    f.Machine.TryMarkDispatched(f.Machine.CaptureLease(), LifecycleAction.Launch);
                    f.Signal(LifecycleSignal.LaunchCompleted);
                }
                var old = f.Snapshot;
                f.Machine.ObserveEditorAvailability(true, true, "domain_reload");
                Check(f.Snapshot.ResumeExistingAfterEditor && f.Snapshot.Operation.Active, "transaction retains its accepted owner");
                f.Now += 1000; Check(f.Reload().Accepted, "transaction wait restores");
                f.Machine.ObserveEditorAvailability(false);
                Check(f.Snapshot.Operation.Id == old.Operation.Id && f.Snapshot.Operation.DeadlineMs == old.Operation.DeadlineMs &&
                    f.Snapshot.Effects.Length == old.Effects.Length, "transaction deadline/effect receipts unchanged");
                Check(!f.Machine.TryMarkDispatched(f.Machine.CaptureLease(), LifecycleAction.Launch), "no repeated launch");
                f.Machine.ObserveEditorAvailability(true, reason: "compilation");
                f.Now = old.Operation.DeadlineMs; f.Machine.Tick(f.Machine.CaptureLease());
                Check(f.Snapshot.State == LifecycleState.Faulted && f.Snapshot.Operation.Outcome == LifecycleOutcome.TimedOut, "transaction total deadline still applies");
            }
        }

        private void PendingEffectObservation()
        {
            var f = new Fixture(); f.Machine.Admit(f.Request()); f.Advance(LifecycleState.Authenticating);
            var original = f.Snapshot.Operation;
            Check(f.Machine.TryMarkDispatched(f.Machine.CaptureLease(), LifecycleAction.ResetActivity), "activity reset dispatched once");
            f.Machine.ObserveEditorAvailability(true, reason: "compilation");
            Check(f.Snapshot.ResumeExistingAfterEditor, "unknown effect keeps its original owner");
            Check(f.Machine.SetServiceLifetime(f.Machine.CaptureLease(), "observed-lifetime", true), "original effect completion remains observable");
            Check(f.Reload().Accepted, "completed effect receipt can restore a suspended connection");
            f.Machine.ObserveEditorAvailability(false);
            Check(f.Snapshot.Operation.Id == original.Id && f.Snapshot.Operation.DeadlineMs == original.DeadlineMs &&
                !f.Machine.TryMarkDispatched(f.Machine.CaptureLease(), LifecycleAction.ResetActivity), "observed effect is not replayed");
        }

        private void LocalFacts()
        {
            const long now = 1000000000;
            string Reason(UStatusSnapshot facts) => (string)Call(typeof(UPilotMcpServerManager), "EditorConnectionBlockReason", facts, now);
            UStatusSnapshot Stable() => new() { factsObserved = true, observedAt = now, modeTransition = "" };
            Check(Reason(Stable()) == "", "fresh local facts allow connection without remote Ready");
            var value = Stable(); value.scriptCompilationFailed = true;
            Check(Reason(value) == "", "stable failed compilation still allows diagnostic connection");
            value = Stable(); value.compilerRunning = true; Check(Reason(value) == "compilation", "running compiler blocks");
            value = Stable(); value.compileReloadPending = true; Check(Reason(value) == "compilation", "compiler-finished pending reload blocks");
            value = Stable(); value.reloadPending = true; Check(Reason(value) == "domain_reload", "reload blocks");
            value = Stable(); value.isUpdating = true; Check(Reason(value) == "asset_import", "import blocks");
            value = Stable(); value.factsObserved = false; Check(Reason(value) != "", "unknown facts block");
            value = Stable(); value.observedAt = 1; Check(Reason(value) != "", "stale facts block");
            value = Stable(); value.unityIsCompiling = value.compilationRequested = value.compileDeferred = value.isPlaying = value.playingOrWillChange = true;
            Check(Reason(value) == "", "deferred playmode compilation is not running compilation");
            value.compilerRunning = true; Check(Reason(value) == "compilation", "actual compiler overrides deferral");
        }

        private object IsolatedManager(Fixture f, out UPilotBridge bridge, Action stopped)
        {
            var manager = Blank(typeof(UPilotMcpServerManager)); bridge = (UPilotBridge)Blank(typeof(UPilotBridge));
            Set(manager, "_machine", f.Machine); Set(manager, "_lifecycleIngress", new object());
            Set(manager, "_operationUtc", new ConcurrentDictionary<string, long>());
            var cacheField = manager.GetType().GetField("_completedOperations", Flags);
            cacheField.SetValue(manager, Activator.CreateInstance(cacheField.FieldType));
            Set(manager, "_clockMono", f.Now); Set(manager, "_clockUtc", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Set(manager, "_serverLifetime", "server"); Set(manager, "_initialServiceRecoveryCompleted", true);
            Set(manager, "ConnectionBridgeOverride", bridge); Set(manager, "PersistLifecycleOverride", (Action<string>)(_ => { }));
            Set(manager, "StopTransportOverride", stopped);
            Set(bridge, "_lifecycleManager", manager);
            return manager;
        }

        private void AdapterCallbacks()
        {
            var f = new Fixture(); f.Machine.Admit(f.Request()); f.Advance(LifecycleState.Authenticating);
            var old = f.Snapshot.Operation; var oldLease = f.Machine.CaptureLease();
            int stops = 0;
            var manager = IsolatedManager(f, out var bridge, () => ++stops);
            var helloType = typeof(UPilotBridge).GetNestedType("PendingHello", BindingFlags.NonPublic);
            var hello = Activator.CreateInstance(helloType, true);
            Set(bridge, "_started", true); Set(bridge, "_sessionId", "old-session"); Set(bridge, "_transportOperationId", old.Id);
            Set(bridge, "_helloConnectionEpoch", 11L); Set(bridge, "_readyHelloId", "old-hello");
            Set(hello, "OperationId", old.Id); Set(hello, "SessionId", "old-session"); Set(hello, "ConnectionEpoch", 11L);
            Set(hello, "Ack", new HelloAckMessage { id = "old-hello" }); Set(hello, "Shutdown", Call(manager, "CaptureServiceShutdown"));
            var queued = new Queue<Action>(); queued.Enqueue(() => Call(bridge, "ApplyHelloSafely", hello));
            bool lateAccepted = true, settled = false;
            var gate = new TaskCompletionSource<bool>();
            async Task OldPreparation()
            {
                try { await gate.Task.ConfigureAwait(false); lateAccepted = f.Machine.Signal(oldLease, LifecycleSignal.AuthenticationSucceeded); }
                finally { settled = true; }
            }
            var originalTask = OldPreparation(); Set(manager, "_lifecycleEffect", originalTask); Set(manager, "_effectLease", oldLease);
            UStatusSnapshot Facts(bool busy, bool reload = false) => new() {
                factsObserved = true, observedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), compilerRunning = busy,
                reloadPending = reload, modeTransition = "" };
            Call(manager, "ObserveLifecycleEditorAvailability", Facts(true), false);
            Check(stops == 1 && f.Snapshot.State == LifecycleState.WaitingForEditor, "adapter retires only the interrupted transport");
            f.Now += 600000;
            Call(manager, "ObserveLifecycleEditorAvailability", Facts(false), true);
            Check(f.Snapshot.Operation.Id == old.Id && !settled && !originalTask.IsCompleted, "new owner waits for genuinely pending preparation");
            _pendingAdapterPreparation = originalTask;
            _finishAdapterChecks = () => {
            Check(originalTask.IsCompleted && settled && !lateAccepted, "old preparation settles without advancing the replacement");
            Check((bool)Call(manager, "ObserveLifecycleEffectCompletion"), "original task is observed exactly once");
            Call(manager, "ObserveLifecycleEditorAvailability", Facts(false), true);
            Check(f.Snapshot.Operation.Id != old.Id && f.Snapshot.RemainingMs == 120000, "adapter admits fresh owner after settlement");
            var schedule = Get(manager, "_transportRetry");
            Check((long)Get(schedule, "nextAttemptAt") == 0 && (string)Get(schedule, "operationId") == f.Snapshot.Operation.Id, "successor first attempt has no previous retry backoff");
            queued.Dequeue()();
            Check((bool)Get(hello, "Discarded") && !(bool)Get(bridge, "_isAuthenticated") &&
                f.Snapshot.State == LifecycleState.Preparing, "queued old Hello cannot authenticate a new operation");
            var receipt = Call(manager, "FindServiceOperation", old.Id);
            Check((string)Get(receipt, "successorOperationId") == f.Snapshot.Operation.Id, "operation API retains successor correlation");

            f = new Fixture(); f.Machine.Admit(f.Request()); f.Advance(LifecycleState.Ready); stops = 0;
            manager = IsolatedManager(f, out bridge, () => ++stops);
            Call(manager, "ObserveLifecycleEditorAvailability", Facts(true), false);
            Check(stops == 0 && f.Machine.IsReady, "ready compile preserves WS transport");
            Call(manager, "ObserveLifecycleEditorAvailability", Facts(true, true), false);
            Check(stops == 0 && !f.Machine.IsReady && f.Snapshot.State == LifecycleState.WaitingForEditor,
                "reload closes admission but leaves bounded reload notification transport intact");
            };
            // Continuations may use the ThreadPool; the Flow owner observes completion on its next phase.
            gate.SetResult(true);
        }

        private void SnapshotValidation()
        {
            var f = new Fixture(); f.Machine.Admit(f.Request()); f.Machine.ObserveEditorAvailability(true, true, "domain_reload");
            var saved = f.Snapshot;
            foreach (string field in new[] { "PendingConnectionRequestId", "PendingConnectionTimeoutMs", "EditorBlocked" })
            {
                var damaged = JsonUtility.FromJson<LifecycleSnapshot>(JsonUtility.ToJson(saved));
                Set(damaged, field, field == "PendingConnectionRequestId" ? (object)"" : field == "PendingConnectionTimeoutMs" ? 0L : false);
                Check(!f.NewMachine().Restore(damaged).Accepted, "corrupt waiting evidence rejected: " + field);
            }
            var changedBudget = JsonUtility.FromJson<LifecycleSnapshot>(JsonUtility.ToJson(saved));
            changedBudget.PendingConnectionTimeoutMs++;
            Check(!f.NewMachine().Restore(changedBudget).Accepted, "pending connection cannot replace the frozen timeout");
            f.Now += 500000; f.Machine.ObserveEditorAvailability(false);
            var extra = f.Request(); f.Machine.Admit(extra);
            Check(f.Reload().Accepted, "successor with merged requests restores");
            var current = f.Snapshot;
            current.Requests.First(r => r.SuccessorOperationId.Length > 0).SuccessorOperationId = "wrong-owner";
            Check(!f.NewMachine().Restore(current).Accepted, "corrupt successor link rejected");
            Check(saved.Operation.DeadlineMs == 121000 && saved.PendingConnectionTimeoutMs == 120000, "detached snapshot cannot rewrite original deadline");
        }
    }
}
#endif
