// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests.Lifecycle
{
    public sealed class ServiceLifecycleUpdateTests
    {
        private long _now;
        private const string Owner = "update-task-a", Package = "1.2.3", Server = "1.2.3";

        [SetUp]
        public void SetUp() => _now = 1000;

        private ServiceLifecycleMachine New(bool restore = true)
        {
            var machine = new ServiceLifecycleMachine(() => _now, "editor-a", "project-a");
            if (restore) Assert.That(machine.Restore(null).Accepted, Is.True);
            return machine;
        }

        private static LifecycleRequest Request(LifecycleUpdateTarget target = LifecycleUpdateTarget.Both, bool restart = true) =>
            new LifecycleRequest {
                RequestId = "update-request-a", Scope = "project-a", Kind = LifecycleOperationKind.Update,
                Origin = LifecycleOrigin.PackageUpdate, TimeoutMs = 5000,
                Update = new LifecycleUpdateSpec { OwnerId = Owner, Target = target, PackageVersion = Package,
                    ServerVersion = Server, SourceDomainId = "old-domain", RestartAfterUpdate = restart }
            };

        private static void Signal(ServiceLifecycleMachine machine, LifecycleSignal signal) =>
            Assert.That(machine.Signal(machine.CaptureLease(), signal), Is.True, signal.ToString());

        private ServiceLifecycleMachine Applying(LifecycleUpdateTarget target = LifecycleUpdateTarget.Both, bool restart = true)
        {
            var machine = New();
            Assert.That(machine.Admit(Request(target, restart)).Accepted, Is.True);
            Signal(machine, LifecycleSignal.PreparedForStop);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.ResetActivity), Is.True);
            Assert.That(machine.SetServiceLifetime(machine.CaptureLease(), "new-service-lifetime"), Is.True);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Stop), Is.True);
            Signal(machine, LifecycleSignal.StopCompleted);
            Assert.That(machine.Snapshot().State, Is.EqualTo(LifecycleState.ApplyingUpdate));
            Assert.That(machine.Snapshot().Operation.Active, Is.True, "Stopping finishes only the action, not the Update.");
            return machine;
        }

        private static void Activate(ServiceLifecycleMachine machine)
        {
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.ActivateRuntime), Is.True);
            Assert.That(machine.AcknowledgeEffect(machine.CaptureLease(), machine.Snapshot().Operation.Id,
                LifecycleAction.ActivateRuntime), Is.True);
        }

        private static void DispatchPackage(ServiceLifecycleMachine machine)
        {
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.InstallPackage), Is.True);
            Signal(machine, LifecycleSignal.UpdateReloadRequired);
        }

        private static bool Apply(ServiceLifecycleMachine machine, string domain = "new-domain") =>
            machine.CompleteUpdateApplication(machine.CaptureLease(), Owner, Package, Server, domain, "start-continuation");

        private static void Bootstrap(ServiceLifecycleMachine machine, string serverVersion = Server)
        {
            Signal(machine, LifecycleSignal.SocketConnected);
            Signal(machine, LifecycleSignal.AuthenticationSucceeded);
            Assert.That(machine.SetProcessReceipt(machine.CaptureLease(), new LifecycleProcessReceipt {
                ProcessId = 42, ProcessCreatedAtTicks = 123, ServerInstanceId = "server-a", ConnectionId = "connection-a",
                BootstrapVerified = true, ServerVersion = serverVersion
            }), Is.True);
            Signal(machine, LifecycleSignal.BootstrapSucceeded);
            Assert.That(machine.Snapshot().State, Is.EqualTo(LifecycleState.VerifyingUpdate));
            Assert.That(machine.IsReady, Is.False);
        }

        private static void Launch(ServiceLifecycleMachine machine)
        {
            Signal(machine, LifecycleSignal.PreparedForLaunch);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Launch), Is.True);
            Signal(machine, LifecycleSignal.LaunchCompleted);
        }

        [TestCase(LifecycleUpdateTarget.Server)]
        [TestCase(LifecycleUpdateTarget.Package)]
        [TestCase(LifecycleUpdateTarget.Both)]
        public void UpdateKeepsOwnerAndDeadlineUntilVerifiedReady(LifecycleUpdateTarget target)
        {
            var machine = Applying(target);
            var original = machine.Snapshot().Operation;
            if (target != LifecycleUpdateTarget.Package) Activate(machine);
            if (target != LifecycleUpdateTarget.Server)
            {
                DispatchPackage(machine);
                _now += 500;
                var saved = machine.Snapshot();
                machine = New(false);
                Assert.That(machine.Restore(saved).Accepted, Is.True);
                Assert.That(machine.ObserveUpdateReload(machine.CaptureLease(), Owner, Package, "new-domain"), Is.True);
            }
            Assert.That(Apply(machine), Is.True);
            Launch(machine);
            Bootstrap(machine);
            Assert.That(machine.VerifyUpdate(machine.CaptureLease(), Package, Server), Is.True);
            var final = machine.Snapshot();
            Assert.That(final.IsReady, Is.True);
            Assert.That(final.Operation.Kind, Is.EqualTo(LifecycleOperationKind.Update));
            Assert.That(final.Operation.Id, Is.EqualTo(original.Id));
            Assert.That(final.Operation.DeadlineMs, Is.EqualTo(original.DeadlineMs));
            Assert.That(final.Requests.Length, Is.EqualTo(1));
            Assert.That(final.Effects.Count(effect => effect.Action == LifecycleAction.Stop), Is.EqualTo(1));
            Assert.That(final.Effects.Count(effect => effect.Action == LifecycleAction.Launch), Is.EqualTo(1));
        }

        [Test]
        public void ReloadRequiresMatchingOwnerTargetAndDifferentDomain()
        {
            var machine = Applying();
            Activate(machine);
            DispatchPackage(machine);
            var lease = machine.CaptureLease();
            Assert.That(machine.ObserveUpdateReload(lease, "other-task", Package, "new-domain"), Is.False);
            Assert.That(machine.ObserveUpdateReload(lease, Owner, "9.9.9", "new-domain"), Is.False);
            Assert.That(machine.ObserveUpdateReload(lease, Owner, Package, "old-domain"), Is.False);
            Assert.That(machine.AcknowledgeEffect(lease, lease.OperationId, LifecycleAction.InstallPackage), Is.False);
            Assert.That(machine.Signal(lease, LifecycleSignal.UpdateReloadRecovered), Is.False);
            Assert.That(Apply(machine), Is.False);
            Assert.That(machine.ObserveUpdateReload(lease, Owner, Package, "new-domain"), Is.True);
            Assert.That(machine.ObserveUpdateReload(lease, Owner, Package, "new-domain"), Is.False);
            Assert.That(Apply(machine, "unrelated-domain"), Is.False);
            Assert.That(Apply(machine), Is.True);
        }

        [Test]
        public void PendingActivationCannotLaunchAndCannotBeReplayedAfterRestore()
        {
            var machine = Applying(LifecycleUpdateTarget.Server);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.ActivateRuntime), Is.True);
            var saved = machine.Snapshot();
            machine = New(false);
            Assert.That(machine.Restore(saved).Accepted, Is.True);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.ActivateRuntime), Is.False);
            Assert.That(Apply(machine), Is.False);
            Assert.That(machine.Signal(machine.CaptureLease(), LifecycleSignal.UpdateApplied), Is.False);
            Assert.That(machine.Signal(machine.CaptureLease(), LifecycleSignal.PreparedForLaunch), Is.False);
            _now = saved.Operation.DeadlineMs;
            Assert.That(machine.Tick(machine.CaptureLease()), Is.True);
            Assert.That(machine.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.TimedOut));
            Assert.That(machine.Snapshot().HasPendingEffects, Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InstallOnlyFinishesOfflineWithoutLaunching(bool package)
        {
            var machine = Applying(package ? LifecycleUpdateTarget.Both : LifecycleUpdateTarget.Server, restart: false);
            Activate(machine);
            if (package)
            {
                DispatchPackage(machine);
                Assert.That(machine.ObserveUpdateReload(machine.CaptureLease(), Owner, Package, "new-domain"), Is.True);
            }
            Assert.That(Apply(machine), Is.True);
            var snapshot = machine.Snapshot();
            Assert.That(snapshot.State, Is.EqualTo(LifecycleState.Offline));
            Assert.That(snapshot.Operation.Outcome, Is.EqualTo(LifecycleOutcome.Succeeded));
            Assert.That(snapshot.Operation.LaunchDispatched, Is.False);
            Assert.That(snapshot.IsReady, Is.False);
        }

        [Test]
        public void BootstrapAndMatchingReceiptAreBothRequiredForUpdateVerification()
        {
            var machine = Applying(LifecycleUpdateTarget.Server);
            Activate(machine);
            Assert.That(Apply(machine), Is.True);
            Launch(machine);
            Assert.That(machine.VerifyUpdate(machine.CaptureLease(), Package, Server), Is.False);
            Bootstrap(machine, "0.0.1");
            Assert.That(machine.VerifyUpdate(machine.CaptureLease(), Package, Server), Is.False);
            Assert.That(machine.Signal(machine.CaptureLease(), LifecycleSignal.UpdateVerified), Is.False);
            Signal(machine, LifecycleSignal.Disconnected);
            Bootstrap(machine);
            Assert.That(machine.VerifyUpdate(machine.CaptureLease(), "9.9.9", Server), Is.False);
            Assert.That(machine.VerifyUpdate(machine.CaptureLease(), Package, "9.9.9"), Is.False);
            Assert.That(machine.VerifyUpdate(machine.CaptureLease(), Package, Server), Is.True);
        }

        [Test]
        public void RestoreVerifyingRequiresNewBootstrapWithoutNewLaunchOrDeadline()
        {
            var machine = Applying(LifecycleUpdateTarget.Server);
            Activate(machine);
            Assert.That(Apply(machine), Is.True);
            Launch(machine);
            Bootstrap(machine);
            var saved = machine.Snapshot();
            var oldLease = machine.CaptureLease();
            machine = New(false);
            Assert.That(machine.Restore(saved).Accepted, Is.True);
            Assert.That(machine.Snapshot().State, Is.EqualTo(LifecycleState.Connecting));
            Assert.That(machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(saved.Operation.DeadlineMs));
            Assert.That(machine.VerifyUpdate(oldLease, Package, Server), Is.False);
            Assert.That(machine.TryMarkDispatched(machine.CaptureLease(), LifecycleAction.Launch), Is.False);
            Bootstrap(machine);
            Assert.That(machine.VerifyUpdate(machine.CaptureLease(), Package, Server), Is.True);
        }

        [TestCase(LifecycleSignal.Canceled, LifecycleOutcome.Canceled)]
        [TestCase(LifecycleSignal.Failed, LifecycleOutcome.Failed)]
        public void LatePackageEvidenceCannotReopenTerminalUpdate(LifecycleSignal terminal, LifecycleOutcome outcome)
        {
            var machine = Applying();
            Activate(machine);
            DispatchPackage(machine);
            var lease = machine.CaptureLease();
            Signal(machine, terminal);
            Assert.That(machine.ObserveUpdateReload(lease, Owner, Package, "new-domain"), Is.False);
            Assert.That(machine.Snapshot().HasPendingEffects, Is.True);
            Assert.That(machine.ObserveUpdateReload(machine.CaptureLease(), Owner, Package, "new-domain"), Is.True);
            Assert.That(machine.Snapshot().Operation.Outcome, Is.EqualTo(outcome));
            Assert.That(machine.Snapshot().HasPendingEffects, Is.False);
            Assert.That(machine.IsReady, Is.False);
            Assert.That(Apply(machine), Is.False);
        }

        [Test]
        public void DefinitivePackageFailureCompletesOnlyItsEffectAndKeepsUpdateFailed()
        {
            var machine = Applying();
            Activate(machine);
            DispatchPackage(machine);
            Assert.That(machine.ObserveUpdatePackageFailure(machine.CaptureLease(), Owner, "upm-rejected"), Is.True);
            Assert.That(machine.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.Failed));
            Assert.That(machine.Snapshot().HasPendingEffects, Is.False);
            Assert.That(machine.Snapshot().Operation.LaunchDispatched, Is.False);
            Assert.That(Apply(machine), Is.False);
        }

        [Test]
        public void FrozenTargetCannotBeChangedByCallerOrSnapshotAndDuplicateCannotRenewDeadline()
        {
            var machine = New();
            var request = Request();
            var admitted = machine.Admit(request);
            request.Update.ServerVersion = "changed";
            var copy = machine.Snapshot();
            copy.Operation.Update.ServerVersion = "changed-again";
            copy.Requests[0].Request.Update.SourceDomainId = "changed-domain";
            _now += 100;
            Assert.That(machine.Admit(Request()).Kind, Is.EqualTo(LifecycleAdmissionKind.Duplicate));
            Assert.That(machine.Snapshot().Operation.Update.ServerVersion, Is.EqualTo(Server));
            Assert.That(machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(admitted.DeadlineMs));
            Assert.That(machine.Admit(request).Kind, Is.EqualTo(LifecycleAdmissionKind.Rejected));
            var other = Request(); other.RequestId = "different-request"; other.Update.OwnerId = "different-task";
            Assert.That(machine.Admit(other).Kind, Is.EqualTo(LifecycleAdmissionKind.Busy));
        }

        [TestCase("missing-stop")]
        [TestCase("changed-target")]
        [TestCase("missing-install")]
        [TestCase("fake-ready")]
        public void RestoreRejectsIncompleteOrConflictingUpdateEvidence(string corruption)
        {
            var machine = Applying();
            Activate(machine);
            DispatchPackage(machine);
            var saved = machine.Snapshot();
            if (corruption == "missing-stop") saved.Effects = saved.Effects.Where(e => e.Action != LifecycleAction.Stop).ToArray();
            if (corruption == "changed-target") saved.Operation.Update.ServerVersion = "changed";
            if (corruption == "missing-install") saved.Effects = saved.Effects.Where(e => e.Action != LifecycleAction.InstallPackage).ToArray();
            if (corruption == "fake-ready") saved.State = LifecycleState.Ready;
            Assert.That(New(false).Restore(saved).Accepted, Is.False);
        }

        [Test]
        public void OrdinaryStartAndLegacySnapshotRemainSupported()
        {
            var machine = New();
            var request = Request(); request.Kind = LifecycleOperationKind.Start; request.Update = null;
            Assert.That(machine.Admit(request).Accepted, Is.True);
            Signal(machine, LifecycleSignal.PreparedForAttach);
            var saved = machine.Snapshot(); saved.SchemaVersion = 1;
            machine = New(false);
            Assert.That(machine.Restore(saved).Accepted, Is.True);
            Signal(machine, LifecycleSignal.SocketConnected);
            Signal(machine, LifecycleSignal.AuthenticationSucceeded);
            Assert.That(machine.SetProcessReceipt(machine.CaptureLease(), new LifecycleProcessReceipt {
                ConnectionId = "ordinary-connection", BootstrapVerified = true
            }), Is.True);
            Signal(machine, LifecycleSignal.BootstrapSucceeded);
            Assert.That(machine.IsReady, Is.True);
        }
    }
}
