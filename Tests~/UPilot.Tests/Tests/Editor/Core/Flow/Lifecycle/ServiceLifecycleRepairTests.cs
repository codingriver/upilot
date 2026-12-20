// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests.Lifecycle
{
    public sealed class ServiceLifecycleRepairTests
    {
        private long _now;
        [SetUp] public void SetUp() => _now = 1000;

        private ServiceLifecycleMachine New(bool restore = true)
        {
            var machine = new ServiceLifecycleMachine(() => _now, "editor", "project");
            if (restore) Assert.That(machine.Restore(null).Accepted, Is.True);
            return machine;
        }

        private static LifecycleRequest Request(string id = "repair-request") => new LifecycleRequest {
            RequestId = id, Scope = "project", Kind = LifecycleOperationKind.Repair,
            Origin = LifecycleOrigin.User, TimeoutMs = 5000,
            Repair = new LifecycleRepairSpec { PackageContext = "package-source", PackageVersion = "1.2.3",
                RuntimeContext = "original-runtime", HttpPort = 8011, WsPort = 8765 }
        };
        private static void Signal(ServiceLifecycleMachine machine, LifecycleSignal signal) =>
            Assert.That(machine.Signal(machine.CaptureLease(), signal), Is.True, signal.ToString());

        private ServiceLifecycleMachine Repairing()
        {
            var machine = New();
            Assert.That(machine.Admit(Request()).Accepted, Is.True);
            Signal(machine, LifecycleSignal.PreparedForStop);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.ResetActivity), Is.True);
            Assert.That(machine.SetServiceLifetime(machine.CaptureLease(), "repaired-lifetime"), Is.True);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Stop), Is.True);
            Signal(machine, LifecycleSignal.StopCompleted);
            Assert.That(machine.Snapshot().State, Is.EqualTo(LifecycleState.Repairing));
            return machine;
        }
        private static void Apply(ServiceLifecycleMachine machine)
        {
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.RepairRuntime), Is.True);
            Assert.That(machine.CompleteRepairApplication(machine.CaptureLease(), "verified-runtime"), Is.True);
        }

        [Test]
        public void RepairKeepsOneOwnerAndDeadlineUntilMatchingBootstrap()
        {
            var machine = Repairing();
            var original = machine.Snapshot().Operation;
            _now += 800;
            Apply(machine);
            Assert.That(machine.Snapshot().State, Is.EqualTo(LifecycleState.Launching));
            Assert.That(machine.IsReady, Is.False);
            Assert.That(machine.Snapshot().Operation.Active, Is.True);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Launch), Is.True);
            Signal(machine, LifecycleSignal.LaunchCompleted);
            Signal(machine, LifecycleSignal.SocketConnected);
            Signal(machine, LifecycleSignal.AuthenticationSucceeded);
            Assert.That(machine.Signal(machine.CaptureLease(), LifecycleSignal.BootstrapSucceeded), Is.False);
            Assert.That(machine.SetProcessReceipt(machine.CaptureLease(), new LifecycleProcessReceipt {
                ProcessId = 42, ProcessCreatedAtTicks = 123, ServerInstanceId = "server", ServerVersion = "1.2.3",
                ConnectionId = "authenticated-session", BootstrapVerified = true
            }), Is.True);
            Signal(machine, LifecycleSignal.BootstrapSucceeded);
            var done = machine.Snapshot();
            Assert.That(done.IsReady, Is.True);
            Assert.That(done.Operation.Kind, Is.EqualTo(LifecycleOperationKind.Repair));
            Assert.That(done.Operation.Id, Is.EqualTo(original.Id));
            Assert.That(done.Operation.DeadlineMs, Is.EqualTo(original.DeadlineMs));
            Assert.That(done.Requests.Length, Is.EqualTo(1));
            Assert.That(done.Effects.Select(effect => effect.Action), Is.EquivalentTo(new[] {
                LifecycleAction.ResetActivity, LifecycleAction.Stop, LifecycleAction.RepairRuntime, LifecycleAction.Launch }));
        }

        [Test]
        public void RepairCannotInstallBeforeStopAndCannotLaunchFromAProgressSignal()
        {
            var machine = New();
            machine.Admit(Request());
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.RepairRuntime), Is.False);
            Assert.That(machine.Signal(machine.CaptureLease(), LifecycleSignal.PreparedForLaunch), Is.False);
            Signal(machine, LifecycleSignal.PreparedForStop);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Stop), Is.True);
            Assert.That(machine.Signal(machine.CaptureLease(), LifecycleSignal.StopCompleted), Is.False,
                "The actual restart must invalidate old activity before installing a replacement.");
            machine = Repairing();
            Assert.That(machine.Signal(machine.CaptureLease(), LifecycleSignal.RepairApplied), Is.False);
            Assert.That(machine.CompleteRepairApplication(machine.CaptureLease(), "verified-runtime"), Is.False);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Launch), Is.False);
        }

        [Test]
        public void DuplicateAndMergedRequestsKeepTheOriginalBudgetAndFrozenInputs()
        {
            var machine = New();
            var request = Request();
            var admitted = machine.Admit(request);
            request.Repair.PackageVersion = "changed-by-caller";
            Assert.That(machine.Snapshot().Operation.Repair.PackageVersion, Is.EqualTo("1.2.3"));
            _now += 300;
            Assert.That(machine.Admit(Request()).Kind, Is.EqualTo(LifecycleAdmissionKind.Duplicate));
            var merged = machine.Admit(Request("second-caller"));
            Assert.That(merged.Kind, Is.EqualTo(LifecycleAdmissionKind.Merged));
            Assert.That(merged.OperationId, Is.EqualTo(admitted.OperationId));
            Assert.That(merged.DeadlineMs, Is.EqualTo(admitted.DeadlineMs));
            var conflicting = Request(); conflicting.Repair.SelectedMode = "exe"; conflicting.Repair.SelectedPath = "other.exe";
            Assert.That(machine.Admit(conflicting).Reason, Is.EqualTo("request_id_conflict"));
            var snapshot = machine.Snapshot(); snapshot.Operation.Repair.RuntimeContext = "changed-projection";
            Assert.That(machine.Snapshot().Operation.Repair.RuntimeContext, Is.EqualTo("original-runtime"));
        }

        [Test]
        public void FailureAndReadOnlyPollingDoNotStartAnotherRepair()
        {
            var machine = Repairing();
            Signal(machine, LifecycleSignal.Failed);
            var failed = machine.Snapshot();
            for (var i = 0; i < 5; ++i) { _now += 1000; machine.Snapshot(); machine.ReadAvailability(); }
            Assert.That(machine.Snapshot().State, Is.EqualTo(LifecycleState.Faulted));
            Assert.That(machine.Snapshot().Sequence, Is.EqualTo(failed.Sequence));
            Assert.That(machine.Snapshot().Operation.Id, Is.EqualTo(failed.Operation.Id));
            Assert.That(machine.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.Failed));
            Assert.That(machine.Snapshot().Effects.Any(effect => effect.Action == LifecycleAction.RepairRuntime), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReloadPreservesUndispatchedAndPendingRepairWithoutReplay(bool dispatched)
        {
            var machine = Repairing();
            if (dispatched) Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.RepairRuntime), Is.True);
            var oldLease = machine.CaptureLease();
            var saved = machine.Snapshot();
            _now += 400;
            var restored = New(false);
            Assert.That(restored.Restore(saved).Accepted, Is.True);
            Assert.That(restored.Snapshot().Operation.Id, Is.EqualTo(saved.Operation.Id));
            Assert.That(restored.Snapshot().Operation.DeadlineMs, Is.EqualTo(saved.Operation.DeadlineMs));
            Assert.That(restored.TryMarkDispatched(restored.CaptureLease(), LifecycleAction.RepairRuntime), Is.EqualTo(!dispatched));
            Assert.That(restored.CompleteRepairApplication(oldLease, "old-domain-result"), Is.False);
            Assert.That(restored.Signal(restored.CaptureLease(), LifecycleSignal.RepairApplied), Is.False);
            _now = saved.Operation.DeadlineMs;
            Assert.That(restored.Tick(restored.CaptureLease()), Is.True);
            Assert.That(restored.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.TimedOut));
            Assert.That(restored.Snapshot().HasPendingEffects, Is.True);
            Assert.That(restored.Admit(Request("new-repair")).Reason, Is.EqualTo("pending_effects_require_observation"));
        }

        [Test]
        public void ReloadAfterVerifiedRepairDoesNotRepeatStopRepairOrRenewLaunchDeadline()
        {
            var machine = Repairing(); Apply(machine);
            var saved = machine.Snapshot();
            var restored = New(false);
            Assert.That(restored.Restore(saved).Accepted, Is.True);
            Assert.That(restored.Snapshot().State, Is.EqualTo(LifecycleState.Launching));
            Assert.That(restored.TryMarkDispatched(restored.CaptureLease(), LifecycleAction.RepairRuntime), Is.False);
            Assert.That(restored.TryMarkDispatched(restored.CaptureLease(), LifecycleAction.Stop), Is.False);
            Assert.That(restored.TryMarkDispatched(restored.CaptureLease(), LifecycleAction.Launch), Is.True);
            Assert.That(restored.Snapshot().Operation.DeadlineMs, Is.EqualTo(saved.Operation.DeadlineMs));
        }

        [Test]
        public void LateExecutorTerminationReleasesOnlyItsEffectWithoutRevivingFailedRepair()
        {
            var machine = Repairing();
            var repairLease = machine.CaptureLease();
            Assert.That(machine.TryMarkDispatched(repairLease, LifecycleAction.RepairRuntime), Is.True);
            _now = machine.Snapshot().Operation.DeadlineMs;
            Assert.That(machine.Tick(repairLease), Is.True);
            Assert.That(machine.CompleteRepairApplication(repairLease, "late-runtime"), Is.False);
            var stop = machine.Admit(new LifecycleRequest { RequestId = "stop", Scope = "project",
                Kind = LifecycleOperationKind.Stop, Origin = LifecycleOrigin.User, TimeoutMs = 5000 });
            Assert.That(stop.Accepted, Is.True);
            Assert.That(machine.ObserveRepairExecutionEnded(machine.CaptureLease(), repairLease.OperationId), Is.True);
            Assert.That(machine.ObserveRepairExecutionEnded(machine.CaptureLease(), repairLease.OperationId), Is.False);
            var current = machine.Snapshot();
            Assert.That(current.Operation.Id, Is.EqualTo(stop.OperationId));
            Assert.That(current.State, Is.EqualTo(LifecycleState.Preparing));
            Assert.That(current.HasPendingEffects, Is.False);
            Assert.That(current.Requests.Single(r => r.OperationId == repairLease.OperationId).Outcome, Is.EqualTo(LifecycleOutcome.TimedOut));
        }

        [TestCase("missing_stop")]
        [TestCase("missing_repair")]
        [TestCase("changed_target")]
        [TestCase("old_schema")]
        public void RestoreRejectsIncompleteOrMismatchedRepairEvidence(string damage)
        {
            var machine = Repairing(); Apply(machine);
            var saved = machine.Snapshot();
            if (damage == "missing_stop") saved.Effects = saved.Effects.Where(e => e.Action != LifecycleAction.Stop).ToArray();
            if (damage == "missing_repair") saved.Effects = saved.Effects.Where(e => e.Action != LifecycleAction.RepairRuntime).ToArray();
            if (damage == "changed_target") saved.Operation.Repair.PackageVersion = "other";
            if (damage == "old_schema") saved.SchemaVersion = 2;
            var restored = New(false);
            Assert.That(restored.Restore(saved).Reason, Is.EqualTo("saved_operation_invalid"));
            Assert.That(restored.Snapshot().State, Is.EqualTo(LifecycleState.Faulted));
        }

        [Test]
        public void FailedLaunchedRepairUsesExistingCleanupWithoutBecomingSuccessful()
        {
            var machine = Repairing(); Apply(machine);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Launch), Is.True);
            Signal(machine, LifecycleSignal.LaunchCompleted);
            Assert.That(machine.Signal(machine.CaptureLease(), LifecycleSignal.CleanupRequired, "authentication-failed"), Is.True);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Cleanup), Is.True);
            Signal(machine, LifecycleSignal.CleanupCompleted);
            Assert.That(machine.Snapshot().State, Is.EqualTo(LifecycleState.Faulted));
            Assert.That(machine.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.Failed));
            Assert.That(machine.Snapshot().Operation.Reason, Does.Contain("authentication-failed"));
        }
    }
}
