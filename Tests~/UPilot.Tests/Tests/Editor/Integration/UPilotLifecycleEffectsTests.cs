// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using StopManager = CodingRiver.UPilot.UPilotMcpServerManager;

namespace CodingRiver.UPilot.Tests
{
    // Runs the actual Manager adapter over the real core, with only external effects substituted.
    // Every OS process and listening port used below belongs to this fixture.
    public sealed class UPilotLifecycleEffectsTests : ServiceOperationTestContext
    {
        private Logger.LogLevel _logLevel;
        private bool _console;
        private readonly List<StopManager> _additionalManagers = new List<StopManager>();

        [SetUp]
        public void SetUpEffects()
        {
            _logLevel = Logger.MinLevel;
            _console = Logger.LogToUnityConsole;
            Logger.MinLevel = Logger.LogLevel.Error;
            Logger.LogToUnityConsole = true;
            Manager.StopTransportOverride = () => { };
            SetEndpoint(FreePort(), FreePort());
        }

        [TearDown]
        public void TearDownEffects()
        {
            foreach (var manager in _additionalManagers) DisposeStopTargets(manager);
            _additionalManagers.Clear();
            DisposeStopTargets(Manager);
            Logger.MinLevel = _logLevel;
            Logger.LogToUnityConsole = _console;
        }

        private static void DisposeStopTargets(StopManager manager)
        {
            var targets = Get<List<StopManager.ServerStopTarget>>(manager, "_stoppingTargets");
            if (targets == null) return;
            foreach (var target in targets) target.Dispose();
            targets.Clear();
        }

        private void SetEndpoint(int http, int ws)
        {
            while (ws == http) ws = FreePort();
            var entry = Path.Combine(UPilotProjectConfig.ProjectRoot, "unlaunchable-effect-fixture.exe");
            Manager.EndpointOverride = new StopManager.ServerStopScope(UPilotProjectConfig.ProjectRoot, entry, entry, http, ws);
            Set(Manager, "_frozenSpec", new ServerLaunchSpec { projectPath = UPilotProjectConfig.ProjectRoot,
                executablePath = entry, expectedEntry = entry, httpPort = http, wsPort = ws,
                serviceExecutablePaths = new[] { entry }, environmentKeys = Array.Empty<string>(), environmentValues = Array.Empty<string>() });
        }

        [Test]
        public async Task ManualRestartAdmitsHardModeAndReportsTheOriginalFailure()
        {
            ResetMachine(LifecycleOperationKind.Attach);
            MakeReady();
            var previous = Machine.Snapshot().Operation.Id;
            var allowObservation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var observed = UPilotQuickStart.RestartAndObserveAsync(Manager, waitForChange: () => allowObservation.Task);
            var restart = Machine.Snapshot().Operation;
            try
            {
                Assert.That(restart.Id, Is.Not.EqualTo(previous));
                Assert.That(restart.Kind, Is.EqualTo(LifecycleOperationKind.Restart));
                Assert.That(restart.HardRestart, Is.True);
                Assert.That(observed.IsCompleted, Is.False, "An accepted request is still in progress.");
                Assert.That(Machine.Signal(Machine.CaptureLease(), LifecycleSignal.Failed, "manual-restart-fixture-failure"), Is.True);
                allowObservation.TrySetResult(true);
                await Task.WhenAny(observed, Task.Delay(3000));
                Assert.That(observed.IsCompleted, Is.True);
                InvalidOperationException failure = null;
                try { await observed; }
                catch (InvalidOperationException error) { failure = error; }
                Assert.That(failure?.Message, Does.Contain("manual-restart-fixture-failure"));
                Assert.That(Machine.Snapshot().Operation.Id, Is.EqualTo(restart.Id));
            }
            finally
            {
                if (Machine.Snapshot().Operation.Active)
                    Machine.Signal(Machine.CaptureLease(), LifecycleSignal.Canceled, "manual-restart-test-cleanup");
                allowObservation.TrySetResult(true);
                if (!observed.IsCompleted) await Task.WhenAny(observed, Task.Delay(3000));
                _ = observed.Exception;
            }
        }

        [UnityTest]
        public IEnumerator SourcePreparationFailureUsesOriginalOwnerCleanupAndNeverLaunches()
        {
            ResetMachine(LifecycleOperationKind.Restart);
            Set(Manager, "_frozenSpec", null);
            Machine.Changed += change => Call(Manager, "QueueLifecycleChange", change);
            var original = Machine.Snapshot().Operation;
            var discoveries = 0;
            Manager.StopDiscoveryOverride = (_, __, ___) => { discoveries++; return EmptyDiscovery(); };
            ExpectFailure("source-preparation-fixture-fault");
            Call(Manager, "FailLifecycle", Machine.CaptureLease(),
                new SourceRuntimePreparationException("source-preparation-fixture-fault"));
            Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.CleaningUp));
            Assert.That(Machine.TryMarkDispatched(Machine.CaptureLease(), LifecycleAction.ResetActivity), Is.True);
            Assert.That(Machine.SetServiceLifetime(Machine.CaptureLease(), UPilotServiceLifetime.Id), Is.True);
            ExpectFailure("owned_process_cleanup_verified");
            yield return PumpUntil(() => !Machine.Snapshot().Operation.Active);
            Call(Manager, "DrainLifecycleNotifications");
            Assert.That(Machine.Snapshot().Operation.Id, Is.EqualTo(original.Id));
            Assert.That(Machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(original.DeadlineMs));
            Assert.That(Machine.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.Failed));
            Assert.That(discoveries, Is.EqualTo(1));
            Assert.That(Machine.Snapshot().Operation.CleanupDispatched, Is.True);
            Assert.That(Machine.Snapshot().Operation.StopDispatched, Is.False);
            AssertNoLaunch();
        }

        [Test]
        public void SourceStartAttachmentFailureDoesNotTerminateExistingService()
        {
            ResetMachine(LifecycleOperationKind.Start);
            var spec = Get<ServerLaunchSpec>(Manager, "_frozenSpec");
            spec.sourceRuntime = true;
            Signal(LifecycleSignal.PreparedForAttach);
            ExpectFailure("source-attachment-fixture-fault");
            Call(Manager, "FailLifecycle", Machine.CaptureLease(),
                new SourceRuntimePreparationException("source-attachment-fixture-fault"));
            Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.Faulted));
            Assert.That(Machine.Snapshot().Operation.CleanupDispatched, Is.False);
            Assert.That(Machine.Snapshot().Operation.StopDispatched, Is.False);
            AssertNoLaunch();
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
            finally { listener.Stop(); }
        }

        private static StopManager.ServerStopDiscovery EmptyDiscovery() => new StopManager.ServerStopDiscovery {
            ListeningPorts = new Dictionary<int, List<int>>()
        };

        private static void ExpectFailure(string detail) =>
            LogAssert.Expect(LogType.Error, new Regex(@"生命周期操作失败[\s\S]*" + Regex.Escape(detail)));

        private IEnumerator PumpUntil(Func<bool> done, StopManager manager = null, int budgetMs = 8000)
        {
            manager ??= Manager;
            var timer = Stopwatch.StartNew();
            while (!done() && timer.ElapsedMilliseconds < budgetMs)
            {
                MonoNow += 10;
                Call(manager, "PumpLifecycle");
                yield return null;
            }
            Assert.That(done(), Is.True, "The fixture adapter did not reach its expected state within the test observation budget.");
        }

        private static bool EffectFinished(StopManager manager) =>
            Get<Task>(manager, "_lifecycleEffect")?.IsCompleted != false;

        private void AssertNoLaunch()
        {
            Assert.That(Get<Process>(Manager, "_launcherProcess"), Is.Null);
            Assert.That(Get<ServerLaunchState>(Manager, "_launchState"), Is.Null);
        }















        private IEnumerator ObserveWorkerPreparation(string outcome)
        {
            var validation = VerifyWorkerPreparationAsync(outcome);
            while (!validation.IsCompleted) yield return null;
            Assert.That(validation.IsCanceled, Is.False, "Unexpected cancellation must fail the fixture.");
            // The frame loop proved completion; this read never waits for a Unity continuation.
            validation.GetAwaiter().GetResult();
        }

        private async Task VerifyWorkerPreparationAsync(string outcome)
        {
            var deadline = Task.Delay(8000);
            var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var editorUpdated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task preparing = null;
            Exception failure = null;
            var mainThread = Thread.CurrentThread.ManagedThreadId;
            EditorApplication.CallbackFunction observeEditor = () => {
                if (started.Task.IsCompleted && !release.Task.IsCompleted) editorUpdated.TrySetResult(true);
            };
            EditorApplication.update += observeEditor;
            try
            {
                ResetMachine(LifecycleOperationKind.Start);
                var prepared = Get<ServerLaunchSpec>(Manager, "_frozenSpec");
                Set(Manager, "_frozenSpec", null);
                Set(Manager, "_pythonEntryPath", prepared.expectedEntry);
                var original = Machine.Snapshot().Operation;
                var registrations = 0;
                var bridgeStops = 0;
                var observedDeadline = 0L;
                Manager.PortRegistrationOverride = _ => { registrations++; return true; };
                Manager.StopTransportOverride = () => bridgeStops++;
                Manager.LaunchSpecWorkerOverride = async budget => {
                    observedDeadline = budget.DeadlineMs;
                    started.TrySetResult(Thread.CurrentThread.ManagedThreadId);
                    await release.Task.ConfigureAwait(false);
                    if (outcome == "fault" || outcome == "late_fault")
                        throw new InvalidOperationException("fixture-worker-probe-fault");
                    return prepared;
                };

                // Use the real preparation entry and its Task.Run; only external worker IO is replaced.
                Call(Manager, "PumpLifecycle");
                preparing = Get<Task>(Manager, "_lifecycleEffect");
                Assert.That(preparing, Is.Not.Null);
                await Task.WhenAny(started.Task, deadline);
                Assert.That(started.Task.IsCompleted, Is.True, "The production worker never entered its probe.");
                Assert.That(await started.Task, Is.Not.EqualTo(mainThread));
                Assert.That(observedDeadline, Is.EqualTo(original.DeadlineMs));
                Assert.That(preparing.IsCompleted, Is.False, "The unreleased production probe must still be pending.");
                Assert.That(Get<ServerLaunchSpec>(Manager, "_frozenSpec"), Is.Null);

                await Task.WhenAny(editorUpdated.Task, deadline);
                Assert.That(editorUpdated.Task.IsCompleted, Is.True, "Editor updates did not advance while preparation was suspended.");
                Assert.That(preparing.IsCompleted, Is.False);
                Call(Manager, "PumpLifecycle");
                Assert.That(Machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(original.DeadlineMs));
                Assert.That(registrations, Is.Zero);
                AssertNoLaunch();

                if (outcome == "suspending") Set(Manager, "_suspending", true);
                if (outcome == "expired") MonoNow = original.DeadlineMs;
                if (outcome == "failed" || outcome == "replaced" || outcome == "late_fault")
                    Signal(LifecycleSignal.Failed);
                if (outcome == "replaced" || outcome == "late_fault")
                {
                    Assert.That(Admit(LifecycleOperationKind.Start, "replacement-during-worker-probe").Accepted, Is.True);
                    // The next pump may consume the old fault, but must not begin unrelated replacement IO.
                    Set(Manager, "_nextEffectAt", long.MaxValue);
                }
                var beforeRelease = Machine.Snapshot().Operation;
                release.TrySetResult(true);
                await Task.WhenAny(preparing, deadline);
                Assert.That(preparing.IsCompleted, Is.True, "Preparation termination is unverified within the original fixture deadline.");
                Assert.That(preparing.IsCanceled, Is.False);
                if (outcome == "fault" || outcome == "late_fault")
                {
                    InvalidOperationException observed = null;
                    try { await preparing; }
                    catch (InvalidOperationException error) { observed = error; }
                    Assert.That(observed?.Message, Is.EqualTo("fixture-worker-probe-fault"));
                    ExpectFailure("fixture-worker-probe-fault");
                    Call(Manager, "PumpLifecycle");
                }
                else await preparing;

                var current = Machine.Snapshot().Operation;
                Assert.That(Manager.GetOperationResult(original.Id).DeadlineMs, Is.EqualTo(original.DeadlineMs));
                Assert.That(current.LaunchDispatched, Is.False);
                Assert.That(current.StopDispatched, Is.False);
                Assert.That(bridgeStops, Is.Zero);
                AssertNoLaunch();
                if (outcome == "success")
                {
                    Assert.That(Get<ServerLaunchSpec>(Manager, "_frozenSpec"), Is.SameAs(prepared));
                    Assert.That(registrations, Is.EqualTo(1));
                    Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.Launching));
                }
                else
                {
                    Assert.That(Get<ServerLaunchSpec>(Manager, "_frozenSpec"), Is.Null);
                    Assert.That(registrations, Is.Zero);
                    Assert.That(Machine.Snapshot().State, Is.Not.EqualTo(LifecycleState.Launching));
                }
                Assert.That(current.Id, Is.EqualTo(beforeRelease.Id));
                Assert.That(current.DeadlineMs, Is.EqualTo(beforeRelease.DeadlineMs));
                if (outcome == "fault") Assert.That(current.Outcome, Is.EqualTo(LifecycleOutcome.Failed));
                if (outcome == "expired") Assert.That(current.Outcome, Is.EqualTo(LifecycleOutcome.TimedOut));
                if (outcome == "replaced" || outcome == "late_fault" || outcome == "suspending")
                    Assert.That(current.Outcome, Is.EqualTo(LifecycleOutcome.Running));
            }
            catch (OperationCanceledException error)
            {
                failure = error;
                Assert.Fail("Unexpected cancellation during worker preparation verification: " + error.GetType().Name);
            }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                Set(Manager, "_suspending", true);
                release.TrySetResult(true);
                EditorApplication.update -= observeEditor;
                Manager.LaunchSpecWorkerOverride = null;
                if (preparing != null)
                {
                    await Task.WhenAny(preparing, deadline);
                    if (preparing.IsCompleted)
                    {
                        // Observe fixture faults without replacing an earlier assertion or cancellation failure.
                        if (preparing.IsFaulted) { var ignored = preparing.Exception; }
                    }
                    else
                    {
                        _ = preparing.ContinueWith(task => { var ignored = task.Exception; },
                            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                        const string detail = "Worker preparation cleanup exceeded the original deadline; termination is unverified.";
                        if (failure == null) Assert.Fail(detail);
                        else TestContext.WriteLine(detail);
                    }
                }
            }
        }























        private static void SetBridgeRuntimeVersion(string version)
        {
            var property = typeof(UPilotServerRuntimeService).GetProperty(
                nameof(UPilotServerRuntimeService.BridgeRuntimeVersion), BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(property?.GetSetMethod(true), Is.Not.Null);
            property.GetSetMethod(true).Invoke(null, new object[] { version });
        }





        private static string ThrowBridgeVersionReadFailure() =>
            throw new IOException("fixture-version-api-error");













        private IEnumerator PrepareStop(string requestId)
        {
            ResetMachine(null);
            var endpoint = Manager.EndpointOverride;
            Assert.That(Manager.Stop(requestId).Kind, Is.EqualTo(LifecycleAdmissionKind.Accepted));
            SetEndpoint(endpoint.HttpPort, endpoint.WsPort);
            yield return PumpUntil(() => Machine.Snapshot().State == LifecycleState.Stopping);
            // Supply the real core's reset receipt without resetting the live Editor's global activity.
            Assert.That(Machine.TryMarkDispatched(Machine.CaptureLease(), LifecycleAction.ResetActivity), Is.True);
            Assert.That(Machine.SetServiceLifetime(Machine.CaptureLease(), UPilotServiceLifetime.Id), Is.True);
        }

#if UNITY_EDITOR_OSX
        [UnityTest]
        public IEnumerator MacUnmanagedListenerIsPreservedWithoutSendingStop()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                SetEndpoint(((IPEndPoint)listener.LocalEndpoint).Port, FreePort());
                yield return PrepareStop("mac-unmanaged-port");
                var accepted = Machine.Snapshot().Operation;
                ExpectFailure("无法确认端口释放");
                yield return PumpUntil(() => !Machine.Snapshot().Operation.Active && EffectFinished(Manager));
                Assert.That(Machine.Snapshot().Operation.Id, Is.EqualTo(accepted.Id));
                Assert.That(Machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(accepted.DeadlineMs));
                Assert.That(Machine.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.Failed));
                Assert.That(Machine.Snapshot().Operation.StopDispatched, Is.False);
                Assert.That(listener.Pending(), Is.False);
            }
            finally { listener.Stop(); }
        }

        [UnityTest]
        public IEnumerator MacRestoredStopObservesOriginalReceiptUntilReplacementReleasesPort()
        {
            // The synthetic lost-ACK receipt names a nonexistent original PID. The
            // rejecting replacement is a real, fixture-owned listener with no credential.
            var replacement = new TcpListener(IPAddress.Loopback, 0);
            replacement.Start();
            try
            {
                SetEndpoint(((IPEndPoint)replacement.LocalEndpoint).Port, FreePort());
                yield return PrepareStop("mac-stop-reload");
                Assert.That(Machine.TryMarkDispatched(Machine.CaptureLease(), LifecycleAction.Stop), Is.True);
                var accepted = Machine.Snapshot().Operation;
                var receiptType = typeof(StopManager).GetNestedType("StopActionReceipt", BindingFlags.NonPublic);
                var receipt = Activator.CreateInstance(receiptType, true);
                void Field(string name, object value) => receiptType.GetField(name).SetValue(receipt, value);
                Field("macAuthenticatedStop", true); Field("dispatched", true); Field("operationId", accepted.Id);
                Field("projectPath", UPilotProjectConfig.ProjectRoot);
                Field("httpPort", Manager.EndpointOverride.HttpPort); Field("wsPort", Manager.EndpointOverride.WsPort);
                Field("processIds", new[] { int.MaxValue }); Field("createdAtTicks", new long[] { 17 });
                Field("attempted", new[] { int.MaxValue }); Field("serverInstanceId", "original");
                Field("serverLifecycleId", "original-lifetime");
                Set(Manager, "_stopAction", receipt);
                Call(Manager, "BeforeLifecycleReload");

                var restored = new ServiceLifecycleMachine(() => MonoNow, "fixture-editor", UPilotProjectConfig.ProjectRoot,
                    60000, UPilotServiceLifetime.Id, deferNotifications: true);
                Assert.That(restored.Restore(Machine.Snapshot()).Accepted, Is.True);
                Machine = restored;
                Set(Manager, "_machine", restored);
                Set(Manager, "_stopAction", JsonUtility.FromJson(JsonUtility.ToJson(receipt), receiptType));
                Set(Manager, "_suspending", false);
                Call(Manager, "RestoreStopHandles");
                yield return PumpUntil(() => Manager.StopObservation.processesExited);
                Assert.That(Manager.StopObservation.portsAvailable, Is.False);
                Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.Stopping));
                Assert.That(replacement.Pending(), Is.False);
                replacement.Stop();
                yield return PumpUntil(() => !Machine.Snapshot().Operation.Active && EffectFinished(Manager));
                Assert.That(Machine.Snapshot().Operation.Id, Is.EqualTo(accepted.Id));
                Assert.That(Machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(accepted.DeadlineMs));
                Assert.That(Machine.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.Succeeded));
                Assert.That(Manager.StopObservation.processIds, Is.EqualTo(new[] { int.MaxValue }));
            }
            finally { replacement.Stop(); }
        }
#endif

#if UNITY_EDITOR_WIN




        private IEnumerator VerifyExactStopPartialFailure(bool preparationFailure)
        {
            using var first = UPilotPortOwnerStopTests.OwnedProcess.Start("upilot-mcp-server-0.3.54-windows-x64.exe");
            using var second = UPilotPortOwnerStopTests.OwnedProcess.Start("upilot-mcp-server-0.3.55-windows-x64.exe");
            UPilotServerProcessInfo Identity(UPilotPortOwnerStopTests.OwnedProcess child, long createdAtOffset = 0) =>
                new UPilotServerProcessInfo(child.Process.Id, "owned-exact-stop", child.Process.StartTime.ToUniversalTime().Ticks + createdAtOffset,
                    child.Executable, child.Executable, "", Array.Empty<int>(), true, true);
            ResetMachine(null);
            var endpoint = Manager.EndpointOverride;
            var discoveries = 0;
            var attempts = new List<int>();
            string persisted = null;
            Manager.PersistLifecycleOverride = json => persisted = json;
            Manager.StopDiscoveryOverride = (_, __, ___) => { discoveries++; return EmptyDiscovery(); };
            Manager.StopTerminationOverride = target => {
                attempts.Add(target.ProcessId);
                Assert.That(target.ProcessId, Is.EqualTo(first.Process.Id).Or.EqualTo(second.Process.Id), "Only fixture-owned children may be terminated.");
                if (target.ProcessId == first.Process.Id) throw new InvalidOperationException("fixture-exact-termination");
                target.Terminate();
            };
            var receipt = Manager.BeginInspectedProcessesStop(new[] { Identity(first, preparationFailure ? 1 : 0), Identity(second) });
            Assert.That(receipt.Kind, Is.EqualTo(LifecycleAdmissionKind.Accepted));
            var original = Machine.Snapshot().Operation;
            SetEndpoint(endpoint.HttpPort, endpoint.WsPort);
            yield return PumpUntil(() => Machine.Snapshot().State == LifecycleState.Stopping);
            // Supply the existing isolated fixture's reset receipt; never reset the live Editor's activity.
            Assert.That(Machine.TryMarkDispatched(Machine.CaptureLease(), LifecycleAction.ResetActivity), Is.True);
            Assert.That(Machine.SetServiceLifetime(Machine.CaptureLease(), UPilotServiceLifetime.Id), Is.True);
            var stage = preparationFailure ? "prepare_identity" : "terminate";
            LogAssert.Expect(LogType.Error, new Regex("精确停止目标失败；PID=" + first.Process.Id + "; stage=" + stage));
            ExpectFailure("部分选中进程停止失败");

            yield return PumpUntil(() => !Machine.Snapshot().Operation.Active && EffectFinished(Manager));
            Assert.That(second.Process.WaitForExit(5000), Is.True, "A failed first selection must not strand the next owned target.");
            for (var i = 0; i < 3; i++) Call(Manager, "PumpLifecycle");

            var snapshot = Machine.Snapshot();
            Assert.That(first.Process.HasExited, Is.False, "The rejected or failed original target remains alive.");
            Assert.That(discoveries, Is.Zero, "An exact selection must not expand into endpoint discovery.");
            Assert.That(attempts, Is.EqualTo(preparationFailure ? new[] { second.Process.Id } : new[] { first.Process.Id, second.Process.Id }));
            Assert.That(snapshot.Operation.Id, Is.EqualTo(receipt.OperationId));
            Assert.That(snapshot.Operation.Id, Is.EqualTo(original.Id));
            Assert.That(snapshot.Operation.DeadlineMs, Is.EqualTo(original.DeadlineMs));
            Assert.That(snapshot.Operation.Outcome, Is.EqualTo(LifecycleOutcome.Failed));
            Assert.That(snapshot.Operation.Reason, Does.Contain("部分选中进程停止失败"));
            Assert.That(snapshot.Operation.StopDispatched, Is.True);
            Assert.That(snapshot.Operation.LaunchDispatched, Is.False);
            var action = Get<object>(Manager, "_stopAction");
            var failure = "PID=" + first.Process.Id + "; stage=" + stage + "; error=InvalidOperationException";
            Assert.That((string[])action.GetType().GetField("selectedFailures").GetValue(action), Is.EqualTo(new[] { failure }));
            Assert.That((int[])action.GetType().GetField("attempted").GetValue(action), Is.EqualTo(attempts));
            Assert.That(persisted, Does.Contain("\"selectedFailures\":[\"" + failure + "\"]"));
            AssertNoLaunch();
        }

        private void DiscoverOwnedChild(OwnedChild child)
        {
            Manager.StopDiscoveryOverride = (_, __, ___) => {
                var discovery = EmptyDiscovery();
                discovery.Targets.Add(StopManager.ServerStopTarget.Open(child.Process.Id));
                return discovery;
            };
        }





        [UnityTest]
        public IEnumerator DuplicateStopRequestDispatchesTerminationOnceAndKeepsOriginalDeadline()
        {
            using var child = OwnedChild.Start();
            DiscoverOwnedChild(child);
            yield return PrepareStop("same-stop-request");
            var original = Machine.Snapshot().Operation;
            var terminations = 0;
            Manager.StopTerminationOverride = target => { terminations++; target.Terminate(); };
            Assert.That(Manager.Stop("same-stop-request").Kind, Is.EqualTo(LifecycleAdmissionKind.Duplicate));
            yield return PumpUntil(() => !Machine.Snapshot().Operation.Active);
            Assert.That(Manager.Stop("same-stop-request").Kind, Is.EqualTo(LifecycleAdmissionKind.Duplicate));
            Call(Manager, "PumpLifecycle");
            Assert.That(terminations, Is.EqualTo(1));
            Assert.That(Machine.Snapshot().Operation.Id, Is.EqualTo(original.Id));
            Assert.That(Machine.Snapshot().Operation.DeadlineMs, Is.EqualTo(original.DeadlineMs));
            Assert.That(Machine.Snapshot().Operation.Outcome, Is.EqualTo(LifecycleOutcome.Succeeded));
        }





        private IEnumerator PrepareTerminalStop(OwnedChild child, bool expire)
        {
            ResetMachine(LifecycleOperationKind.Attach);
            Assert.That(Machine.SetProcessReceipt(Machine.CaptureLease(), new LifecycleProcessReceipt {
                ProcessId = child.Process.Id, ProcessCreatedAtTicks = child.Process.StartTime.ToUniversalTime().Ticks,
                ServerInstanceId = "terminal-stop-fixture" }), Is.True);
            var endpoint = Manager.EndpointOverride;
            Assert.That(Manager.Stop("terminal-stop-reload").Kind, Is.EqualTo(LifecycleAdmissionKind.Accepted));
            SetEndpoint(endpoint.HttpPort, endpoint.WsPort);
            DiscoverOwnedChild(child);
            yield return PumpUntil(() => Machine.Snapshot().State == LifecycleState.Stopping);
            Assert.That(Machine.TryMarkDispatched(Machine.CaptureLease(), LifecycleAction.ResetActivity), Is.True);
            Assert.That(Machine.SetServiceLifetime(Machine.CaptureLease(), UPilotServiceLifetime.Id), Is.True);
            Manager.StopTerminationOverride = _ => { };
            yield return PumpUntil(() => Machine.Snapshot().Operation.StopDispatched && EffectFinished(Manager));
            if (expire)
            {
                MonoNow = Machine.Snapshot().Operation.DeadlineMs;
                Assert.That(Machine.Tick(Machine.CaptureLease()), Is.True);
            }
            else Assert.That(Machine.Signal(Machine.CaptureLease(), LifecycleSignal.Failed, "original-stop-failure"), Is.True);
        }

        private StopManager RestoreTerminalStopManager(LifecycleSnapshot saved)
        {
            Call(Manager, "BeforeLifecycleReload");
            var action = Get<object>(Manager, "_stopAction");
            var restoredAction = JsonUtility.FromJson(JsonUtility.ToJson(action), action.GetType());
            var manager = (StopManager)FormatterServices.GetUninitializedObject(typeof(StopManager));
            UPilotLifecycleManagerTestHelper.Attach(manager, ready: false);
            _additionalManagers.Add(manager);
            var restored = new ServiceLifecycleMachine(() => MonoNow, "fixture-editor", UPilotProjectConfig.ProjectRoot,
                60000, UPilotServiceLifetime.Id, deferNotifications: true);
            Assert.That(restored.Restore(saved).Accepted, Is.True);
            Set(manager, "_machine", restored);
            Set(manager, "_clockMono", Get<long>(Manager, "_clockMono"));
            Set(manager, "_clockUtc", Get<long>(Manager, "_clockUtc"));
            Set(manager, "_stopAction", restoredAction);
            Set(manager, "_frozenSpec", Get<ServerLaunchSpec>(Manager, "_frozenSpec"));
            manager.EndpointOverride = Manager.EndpointOverride;
            manager.StopTransportOverride = () => Assert.Fail("A terminal stop must not stop transport again.");
            manager.StopDiscoveryOverride = (_, __, ___) => throw new InvalidOperationException("A terminal stop must not rediscover targets.");
            manager.StopTerminationOverride = _ => Assert.Fail("A terminal stop must not terminate again.");
            Call(manager, "RestoreProcessReceipts", saved);
            Call(manager, "RestoreStopHandles");
            return manager;
        }

        private static void AssertTerminalStopUnchanged(LifecycleSnapshot original, StopManager manager)
        {
            var observed = manager.LifecycleSnapshot;
            Assert.That(observed.State, Is.EqualTo(LifecycleState.Faulted));
            Assert.That(observed.Operation.Id, Is.EqualTo(original.Operation.Id));
            Assert.That(observed.Operation.Outcome, Is.EqualTo(original.Operation.Outcome));
            Assert.That(observed.Operation.Reason, Is.EqualTo(original.Operation.Reason));
            Assert.That(observed.Operation.DeadlineMs, Is.EqualTo(original.Operation.DeadlineMs));
            Assert.That(observed.Operation.EndedAtMs, Is.EqualTo(original.Operation.EndedAtMs));
            Assert.That(manager.StopObservation.status, Is.EqualTo(original.Operation.Outcome == LifecycleOutcome.TimedOut ? "timed_out" : "failed"));
            Assert.That(observed.Requests.Length, Is.EqualTo(original.Requests.Length));
            Assert.That(Get<Process>(manager, "_launcherProcess"), Is.Null);
            Assert.That(Get<long>(manager, "_transportEpoch"), Is.Zero);
        }









        private sealed class OwnedChild : IDisposable
        {
            internal Process Process { get; }
            private OwnedChild(Process process) { Process = process; }
            internal static OwnedChild Start(int listenPort = 0)
            {
                var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "WindowsPowerShell", "v1.0", "powershell.exe");
                var command = listenPort > 0
                    ? "$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, " + listenPort +
                        "); $listener.Start(); [Console]::WriteLine('UPILOT_EFFECT_CHILD_READY'); [Console]::Out.Flush(); " +
                        "try { while (($command = [Console]::ReadLine()) -ne $null) { if ($command -eq 'release') { " +
                        "$listener.Stop(); [Console]::WriteLine('UPILOT_EFFECT_CHILD_RELEASED'); [Console]::Out.Flush(); " +
                        "} } } finally { $listener.Stop(); }"
                    : "[Console]::WriteLine('UPILOT_EFFECT_CHILD_READY'); [Console]::Out.Flush(); Start-Sleep -Seconds 60";
                var process = Process.Start(new ProcessStartInfo { FileName = executable,
                    Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"" + command + "\"",
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    RedirectStandardOutput = true, RedirectStandardError = true });
                Assert.That(process, Is.Not.Null);
                var child = new OwnedChild(process);
                try
                {
                    var ready = process.StandardOutput.ReadLineAsync();
                    Assert.That(ready.Wait(5000), Is.True);
                    Assert.That(ready.Result, Is.EqualTo("UPILOT_EFFECT_CHILD_READY"));
                    return child;
                }
                catch { child.Dispose(); throw; }
            }

            internal void ReleaseListener()
            {
                Process.StandardInput.WriteLine("release");
                Process.StandardInput.Flush();
                var released = Process.StandardOutput.ReadLineAsync();
                Assert.That(released.Wait(5000), Is.True, "The fixture-owned listener did not release its port.");
                Assert.That(released.Result, Is.EqualTo("UPILOT_EFFECT_CHILD_RELEASED"));
            }
            public void Dispose()
            {
                try
                {
                    if (!Process.HasExited)
                    {
                        Process.Kill();
                        if (!Process.WaitForExit(5000)) throw new TimeoutException("The fixture-owned child did not exit.");
                    }
                }
                finally { Process.Dispose(); }
            }
        }
#endif
    }
}
