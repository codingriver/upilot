// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    // Real Manager/FSM with isolated IO boundaries; never installs, edits preferences or starts a process.
    public sealed class UPilotLifecycleRepairAdapterTests : ServiceOperationTestContext
    {
        private void BeginRepair(bool stopCompleted = true)
        {
            ResetMachine(null);
            var request = new LifecycleRequest { RequestId = "isolated-repair", Scope = UPilotProjectConfig.ProjectRoot,
                Kind = LifecycleOperationKind.Repair, Origin = LifecycleOrigin.User, TimeoutMs = 60000,
                Repair = new LifecycleRepairSpec { PackageContext = "fixture-package", PackageVersion = "1.2.3",
                    RuntimeContext = "fixture-original-runtime", HttpPort = 18011, WsPort = 18765 } };
            Assert.That(Machine.Admit(request).Accepted, Is.True);
            Manager.RepairContextValidationOverride = (_, __) => { };
            Manager.RepairConfigurationVerificationOverride = () => Task.CompletedTask;
            Manager.RepairRuntimePreparationOverride = (_, __, ___) => Task.CompletedTask;
            Manager.PortRegistrationOverride = _ => true;
            Manager.StopTransportOverride = () => { };
            var prepared = Get<ServerLaunchSpec>(Manager, "_frozenSpec");
            Manager.LaunchSpecPreparationOverride = _ => Task.FromResult(prepared);
            Set(Manager, "_frozenSpec", null);
            if (!stopCompleted) return;
            Signal(LifecycleSignal.PreparedForStop);
            Assert.That(Machine.TryMarkDispatched(Machine.CaptureLease(), LifecycleAction.ResetActivity), Is.True);
            Assert.That(Machine.SetServiceLifetime(Machine.CaptureLease(), UPilotServiceLifetime.Id), Is.True);
            Assert.That(Machine.TryMarkDispatched(Machine.CaptureLease(), LifecycleAction.Stop), Is.True);
            Signal(LifecycleSignal.StopCompleted);
        }

        [TestCase("success")]
        [TestCase("expired")]
        [TestCase("stopped")]
        [TestCase("reload")]
        public async Task SuspendedRepairUsesOriginalOwnerAndCannotCommitAfterCancellation(string outcome)
        {
            BeginRepair();
            var original = Machine.Snapshot().Operation;
            var deadline = Task.Delay(8000);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task execution = null;
            Exception failure = null;
            var persisted = new List<LifecycleSnapshot>();
            var executions = 0;
            var saves = 0;
            var tokenObserved = CancellationToken.None;
            Manager.PersistLifecycleOverride = _ => persisted.Add(Machine.Snapshot());
            Manager.RepairRuntimePreparationOverride = async (_, guard, token) => {
                executions++;
                tokenObserved = token;
                Assert.That(persisted.Last().Effects.Single(e => e.Action == LifecycleAction.RepairRuntime).Completed, Is.False);
                started.TrySetResult(true);
                await release.Task; // Deliberately retain a late continuation even after cancellation.
                guard();
                saves++;
            };
            try
            {
                execution = (Task)Call(Manager, "ExecuteRepairAsync", Machine.CaptureLease());
                await Task.WhenAny(started.Task, deadline);
                Assert.That(started.Task.IsCompleted, Is.True);
                Assert.That(execution.IsCompleted, Is.False, "The production installer must actually suspend.");
                Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.Repairing));
                Assert.That(Machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(original.DeadlineMs));
                if (outcome == "expired") { MonoNow = original.DeadlineMs; Machine.Tick(Machine.CaptureLease()); }
                if (outcome == "stopped") Assert.That(Manager.Stop("stop-during-repair").Accepted, Is.True);
                if (outcome == "reload") Set(Manager, "_suspending", true);
                if (outcome != "success") Call(Manager, "CancelRepairExecutionIfObsolete");
                if (outcome != "success") Assert.That(tokenObserved.IsCancellationRequested, Is.True);
                var currentOwner = Machine.Snapshot().Operation.Id;
                release.TrySetResult(true);
                await Task.WhenAny(execution, deadline);
                Assert.That(execution.IsCompleted, Is.True, "Repair task termination was not observed.");
                OperationCanceledException cancellation = null;
                try { await execution; }
                catch (OperationCanceledException error) { cancellation = error; }
                Assert.That(cancellation != null, Is.EqualTo(outcome != "success"));
                Assert.That(executions, Is.EqualTo(1));
                Assert.That(saves, Is.EqualTo(outcome == "success" ? 1 : 0));
                Assert.That(Machine.Snapshot().Operation.Id, Is.EqualTo(currentOwner));
                Assert.That(Manager.GetOperationResult(original.Id).DeadlineMs, Is.EqualTo(original.DeadlineMs));
                Assert.That(Machine.Snapshot().Operation.LaunchDispatched, Is.False);
                if (outcome == "success")
                {
                    Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.Launching));
                    Assert.That(Machine.Snapshot().Operation.RepairVerified, Is.True);
                    Assert.That(persisted.Any(s => s.State == LifecycleState.Repairing), Is.True);
                    Assert.That(Get<ServerLaunchSpec>(Manager, "_frozenSpec"), Is.Not.Null);
                }
                else
                {
                    Assert.That(Get<ServerLaunchSpec>(Manager, "_frozenSpec"), Is.Null);
                    Assert.That(Machine.Snapshot().State, Is.Not.EqualTo(LifecycleState.Launching));
                    Assert.That(Machine.Snapshot().HasPendingEffects, Is.EqualTo(outcome == "reload"));
                    if (outcome == "expired") Assert.That(Machine.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.TimedOut));
                    if (outcome == "stopped") Assert.That(Manager.GetOperationResult(original.Id).Outcome, Is.EqualTo(LifecycleOutcome.Superseded));
                }
            }
            catch (OperationCanceledException error) { failure = error; Assert.Fail("Unexpected fixture cancellation: " + error.GetType().Name); }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                Set(Manager, "_suspending", true);
                Call(Manager, "CancelRepairExecutionIfObsolete");
                release.TrySetResult(true);
                await ObserveCleanup(execution, deadline, failure);
            }
        }

        [Test]
        public async Task InspectionRemainsInAcceptedPreparingUntilReadOnlyVerificationFinishes()
        {
            BeginRepair(stopCompleted: false);
            var deadline = Task.Delay(8000);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task preparing = null;
            Exception failure = null;
            var stops = 0;
            Manager.StopTransportOverride = () => stops++;
            Manager.RepairConfigurationVerificationOverride = async () => { started.TrySetResult(true); await release.Task; };
            try
            {
                var original = Machine.Snapshot().Operation;
                preparing = (Task)Call(Manager, "PrepareRepairAsync", Machine.CaptureLease());
                await Task.WhenAny(started.Task, deadline);
                Assert.That(started.Task.IsCompleted, Is.True);
                Assert.That(preparing.IsCompleted, Is.False);
                Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.Preparing));
                Assert.That(stops, Is.Zero);
                Assert.That(Machine.Snapshot().Effects, Is.Empty);
                release.TrySetResult(true);
                await Task.WhenAny(preparing, deadline);
                Assert.That(preparing.IsCompleted, Is.True);
                await preparing;
                Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.Stopping));
                Assert.That(Machine.Snapshot().Operation.Id, Is.EqualTo(original.Id));
                Assert.That(Machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(original.DeadlineMs));
                Assert.That(stops, Is.EqualTo(1));
            }
            catch (OperationCanceledException error) { failure = error; Assert.Fail("Unexpected inspection cancellation: " + error.GetType().Name); }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                Set(Manager, "_suspending", true);
                release.TrySetResult(true);
                await ObserveCleanup(preparing, deadline, failure);
            }
        }

        [Test]
        public async Task RuntimeChangedWhilePreparingLaunchCannotBeAcceptedAsRepairOutput()
        {
            BeginRepair();
            var deadline = Task.Delay(8000);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var originalPreparer = Manager.LaunchSpecPreparationOverride;
            var observedRuntime = Machine.Snapshot().Operation.Repair.RuntimeContext;
            Manager.RepairContextValidationOverride = (_, expected) => {
                if (expected != null && expected != observedRuntime)
                    throw new InvalidOperationException("fixture-runtime-changed-during-launch-preparation");
            };
            Manager.LaunchSpecPreparationOverride = async budget => {
                started.TrySetResult(true);
                await release.Task;
                return await originalPreparer(budget);
            };
            Task execution = null;
            Exception failure = null;
            try
            {
                var lease = Machine.CaptureLease();
                execution = (Task)Call(Manager, "ExecuteRepairAsync", lease);
                await Task.WhenAny(started.Task, deadline);
                Assert.That(started.Task.IsCompleted, Is.True);
                Assert.That(execution.IsCompleted, Is.False);
                observedRuntime = "unrelated-runtime-selection";
                release.TrySetResult(true);
                await Task.WhenAny(execution, deadline);
                Assert.That(execution.IsCompleted, Is.True);
                InvalidOperationException observed = null;
                try { await execution; }
                catch (InvalidOperationException error) { observed = error; }
                Assert.That(observed?.Message, Is.EqualTo("fixture-runtime-changed-during-launch-preparation"));
                Assert.That(Get<ServerLaunchSpec>(Manager, "_frozenSpec"), Is.Null);
                Assert.That(Machine.Snapshot().Operation.RepairVerified, Is.False);
                Assert.That(Machine.Snapshot().Operation.LaunchDispatched, Is.False);
                LogAssert.Expect(LogType.Error, new Regex("fixture-runtime-changed-during-launch-preparation"));
                Call(Manager, "FailLifecycle", lease, observed);
                Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.Faulted));
            }
            catch (OperationCanceledException error) { failure = error; Assert.Fail("Unexpected fixture cancellation: " + error.GetType().Name); }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                Set(Manager, "_suspending", true);
                Call(Manager, "CancelRepairExecutionIfObsolete");
                release.TrySetResult(true);
                await ObserveCleanup(execution, deadline, failure);
            }
        }

        [Test]
        public async Task RestoredPendingRepairOnlyObservesAndNeverCallsInstaller()
        {
            BeginRepair();
            Assert.That(Machine.TryMarkDispatched(Machine.CaptureLease(), LifecycleAction.RepairRuntime), Is.True);
            var saved = Machine.Snapshot();
            var restored = new ServiceLifecycleMachine(() => MonoNow, saved.EditorSessionId, saved.Scope, deferNotifications: true);
            Assert.That(restored.Restore(saved).Accepted, Is.True);
            Set(Manager, "_machine", restored); Machine = restored;
            var executions = 0;
            Manager.RepairRuntimePreparationOverride = (_, __, ___) => { executions++; return Task.CompletedTask; };
            var sequence = Machine.Snapshot().Sequence;
            try { await (Task)Call(Manager, "ExecuteRepairAsync", Machine.CaptureLease()); }
            catch (OperationCanceledException) { Assert.Fail("Pending restoration must not cancel its original operation."); }
            Assert.That(executions, Is.Zero);
            Assert.That(Machine.Snapshot().Sequence, Is.EqualTo(sequence));
            Assert.That(Machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(saved.Operation.DeadlineMs));
            Assert.That(Machine.Snapshot().HasPendingEffects, Is.True);
        }

        [Test]
        public async Task FailedDispatchPersistencePreventsEveryRuntimeMutation()
        {
            BeginRepair();
            var executions = 0;
            Manager.RepairRuntimePreparationOverride = (_, __, ___) => { executions++; return Task.CompletedTask; };
            Manager.PersistLifecycleOverride = _ => throw new InvalidOperationException("repair-persist-fixture-failure");
            LogAssert.Expect(LogType.Error, new Regex("repair-persist-fixture-failure"));
            InvalidOperationException failure = null;
            try { await (Task)Call(Manager, "ExecuteRepairAsync", Machine.CaptureLease()); }
            catch (InvalidOperationException error) { failure = error; }
            catch (OperationCanceledException) { Assert.Fail("Persistence failure must remain a real failure."); }
            Assert.That(failure?.Message, Is.EqualTo("repair-persist-fixture-failure"));
            Assert.That(executions, Is.Zero);
            Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.Faulted));
            Assert.That(Machine.Snapshot().Operation.RepairVerified, Is.False);
            Assert.That(Machine.Snapshot().HasPendingEffects, Is.True);
        }

        [Test]
        public async Task UnconfirmedInstallerProcessRetainsPendingEffectAndBlocksAnotherRepair()
        {
            BeginRepair();
            var lease = Machine.CaptureLease();
            var unknown = new UPilotServerRuntimeService.RuntimePreparationUnconfirmedException(123,
                new TimeoutException("fixture-process-exit-unconfirmed"));
            Manager.RepairRuntimePreparationOverride = (_, __, ___) => Task.FromException(unknown);
            UPilotServerRuntimeService.RuntimePreparationUnconfirmedException observed = null;
            try { await (Task)Call(Manager, "ExecuteRepairAsync", lease); }
            catch (UPilotServerRuntimeService.RuntimePreparationUnconfirmedException error) { observed = error; }
            catch (OperationCanceledException) { Assert.Fail("Unknown process termination must not become cancellation success."); }
            Assert.That(observed, Is.SameAs(unknown));
            LogAssert.Expect(LogType.Error, new Regex("fixture-process-exit-unconfirmed"));
            Call(Manager, "FailLifecycle", lease, observed);
            Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.Faulted));
            Assert.That(Machine.Snapshot().HasPendingEffects, Is.True);
            Assert.That(Machine.Snapshot().Operation.RepairVerified, Is.False);
            var next = Machine.Snapshot().Requests.Single().Request;
            next.RequestId = "another-repair";
            Assert.That(Machine.Admit(next).Reason, Is.EqualTo("pending_effects_require_observation"));
        }

        [Test]
        public async Task UnknownPythonProbeCannotFallBackToAnotherInstallation()
        {
            var unknown = new UPilotServerRuntimeService.RuntimePreparationUnconfirmedException(123,
                new TimeoutException("fixture-probe-exit-unconfirmed"));
            var installations = 0;
            var saves = 0;
            UPilotServerRuntimeService.RuntimePreparationUnconfirmedException observed = null;
            try
            {
                await UPilotPythonEnvironmentRepair.PrepareAsync("fixture-python",
                    (_, __) => Task.FromException(unknown), _ => { installations++; return Task.FromResult("other-python"); },
                    _ => saves++, () => { }, null, _ => Assert.Fail("An unknown probe cannot be treated as a missing dependency."),
                    CancellationToken.None);
            }
            catch (UPilotServerRuntimeService.RuntimePreparationUnconfirmedException error) { observed = error; }
            catch (OperationCanceledException) { Assert.Fail("Unexpected fixture cancellation."); }
            Assert.That(observed, Is.SameAs(unknown));
            Assert.That(installations, Is.Zero);
            Assert.That(saves, Is.Zero);
        }

        [Test]
        public void SerializationPreservesRepairPresenceAndRejectsHiddenIdentity()
        {
            BeginRepair();
            string json = null;
            Manager.PersistLifecycleOverride = value => json = value;
            Call(Manager, "PersistLifecycle");
            var recordType = typeof(UPilotMcpServerManager).GetNestedType("LifecycleRecord", BindingFlags.NonPublic);
            var record = JsonUtility.FromJson(json, recordType);
            var validate = typeof(UPilotMcpServerManager).GetMethod("ValidateLifecycleRecordPresence", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(recordType.GetField("hasRepair").GetValue(record), Is.True);
            validate.Invoke(null, new[] { record });
            var saved = (LifecycleSnapshot)recordType.GetField("snapshot").GetValue(record);
            Assert.That(saved.SchemaVersion, Is.EqualTo(3));
            Assert.That(saved.Operation.Repair.PackageContext, Is.EqualTo("fixture-package"));
            recordType.GetField("hasRepair").SetValue(record, false);
            var error = Assert.Throws<TargetInvocationException>(() => validate.Invoke(null, new[] { record }));
            Assert.That(error.InnerException, Is.TypeOf<InvalidOperationException>());
            Assert.That(error.InnerException.Message, Does.Contain("hasRepair"));
        }

        [Test]
        public void RepairLabelsAndAdmissionComeFromSnapshotWithoutAdvancingIt()
        {
            BeginRepair();
            var before = Machine.Snapshot();
            Assert.That(UPilotQuickStart.ProjectServiceLifecycle(before).Title, Is.EqualTo("正在修复服务环境"));
            Assert.That(UPilotStatusWindow.LifecycleStateLabel(before), Is.EqualTo("正在修复服务环境"));
            Assert.That(Manager.CanApplyHello(Manager.CaptureServiceShutdown(), out _), Is.False);
            Assert.That(Machine.Snapshot().Sequence, Is.EqualTo(before.Sequence));
            Assert.That(Machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(before.Operation.DeadlineMs));
        }

        private static async Task ObserveCleanup(Task task, Task deadline, Exception originalFailure)
        {
            if (task == null) return;
            await Task.WhenAny(task, deadline);
            if (task.IsCompleted) { if (task.IsFaulted) { var ignored = task.Exception; } return; }
            _ = task.ContinueWith(done => { var ignored = done.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            const string message = "Fixture cleanup exceeded its original deadline; repair task termination is unverified.";
            if (originalFailure == null) Assert.Fail(message); else TestContext.WriteLine(message);
        }
    }
}
