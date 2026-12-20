// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotLifecycleUpdateAdapterTests : ServiceOperationTestContext
    {
        private const string Owner = "isolated-update-task";

        private void Applying(LifecycleUpdateTrigger trigger = LifecycleUpdateTrigger.Manual)
        {
            Machine = new ServiceLifecycleMachine(() => MonoNow, "isolated-editor", UPilotProjectConfig.ProjectRoot,
                deferNotifications: true);
            Machine.Restore(null);
            Set(Manager, "_machine", Machine);
            var request = new LifecycleRequest { RequestId = "package-update-stop-" + Owner,
                Scope = UPilotProjectConfig.ProjectRoot, Kind = LifecycleOperationKind.Update,
                Origin = LifecycleOrigin.PackageUpdate, TimeoutMs = 60000,
                Update = new LifecycleUpdateSpec { OwnerId = Owner, SourceDomainId = "old-domain", PackageVersion = "1.2.3",
                    ServerVersion = "1.2.3", Target = LifecycleUpdateTarget.Package, Trigger = trigger, RestartAfterUpdate = true }
            };
            Assert.That(Machine.Admit(request).Accepted, Is.True);
            Signal(LifecycleSignal.PreparedForStop);
            Assert.That(Machine.TryMarkDispatched(Machine.CaptureLease(), LifecycleAction.ResetActivity), Is.True);
            Assert.That(Machine.SetServiceLifetime(Machine.CaptureLease(), "isolated-lifetime"), Is.True);
            Assert.That(Machine.TryMarkDispatched(Machine.CaptureLease(), LifecycleAction.Stop), Is.True);
            Signal(LifecycleSignal.StopCompleted);
        }

        [Test]
        public void VerifiedStopActionDoesNotFinishUpdateOrReleaseStartAdmission()
        {
            Applying();
            var operation = Machine.Snapshot().Operation;
            var stop = Manager.FindUpdateStopObservation(operation.Id, Owner);
            Assert.That(stop.status, Is.EqualTo("succeeded"));
            Assert.That(stop.Active, Is.False);
            Assert.That(stop.processesExited && stop.portsAvailable, Is.True);
            Assert.That(Manager.FindServiceOperation(operation.Id).Active, Is.True);
            Assert.That(Manager.UpdateBlocksServiceStart, Is.True);
            Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.ApplyingUpdate));
        }

        [Test]
        public void UpdateQueriesDoNotCommitTimeoutOrRenewDeadline()
        {
            Applying();
            var before = Machine.Snapshot();
            MonoNow = before.Operation.DeadlineMs + 1;
            for (var index = 0; index < 3; ++index)
            {
                Assert.That(Manager.FindLifecycleUpdate(Owner).Active, Is.True);
                Assert.That(Manager.FindUpdateStopObservation(before.Operation.Id, Owner).status, Is.EqualTo("succeeded"));
                Assert.That(Manager.UpdateBlocksServiceStart, Is.True);
            }
            Assert.That(Machine.Snapshot().Sequence, Is.EqualTo(before.Sequence));
            Assert.That(Machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(before.Operation.DeadlineMs));
            Assert.That(Machine.Tick(Machine.CaptureLease()), Is.True);
            Assert.That(Machine.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.TimedOut));
        }

        [Test]
        public void PackageDispatchPersistsIntentBeforeWaitingAndRejectsReplay()
        {
            Applying();
            var writes = new List<LifecycleSnapshot>();
            Manager.PersistLifecycleOverride = _ => writes.Add(Machine.Snapshot());
            Manager.BeforeUpdatePackageDispatch(Owner);
            Assert.That(writes.Count, Is.EqualTo(2));
            Assert.That(writes[0].State, Is.EqualTo(LifecycleState.ApplyingUpdate));
            Assert.That(writes[0].Effects.Single(e => e.Action == LifecycleAction.InstallPackage).Completed, Is.False);
            Assert.That(writes[1].State, Is.EqualTo(LifecycleState.WaitingForReload));
            Assert.Throws<InvalidOperationException>(() => Manager.BeforeUpdatePackageDispatch(Owner));
            Assert.That(Machine.Snapshot().Effects.Count(e => e.Action == LifecycleAction.InstallPackage), Is.EqualTo(1));
        }

        [Test]
        public void ExternalRegistrationObservationIsIdempotentAndRetainsOriginalDeadline()
        {
            Applying(LifecycleUpdateTrigger.ExternalPackageManager);
            var original = Machine.Snapshot().Operation;
            Manager.ObserveExternalUpdatePackageDispatch(Owner);
            var sequence = Machine.Snapshot().Sequence;
            MonoNow += 100;
            Manager.ObserveExternalUpdatePackageDispatch(Owner);
            Assert.That(Machine.Snapshot().Sequence, Is.EqualTo(sequence));
            Assert.That(Machine.Snapshot().Operation.Id, Is.EqualTo(original.Id));
            Assert.That(Machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(original.DeadlineMs));
        }
    }
}
