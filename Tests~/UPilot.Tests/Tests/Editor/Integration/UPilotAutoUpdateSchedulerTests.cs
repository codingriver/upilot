// SPDX-License-Identifier: MIT
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;
using Unity.Profiling;
using UnityEditorInternal;
using UnityEditor;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotAutoUpdateSchedulerTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private ServiceLifecycleMachine _machine;
        private UPilotMcpServerManager _manager;
        private UStatusSnapshot _editor;
        private long _now;

        private static void Set(object target, string field, object value) =>
            target.GetType().GetField(field, Private).SetValue(target, value);
        private static LifecycleRequest Request(string id) => new LifecycleRequest {
            RequestId = id, Scope = "auto-update-test", Kind = LifecycleOperationKind.Attach,
            Origin = LifecycleOrigin.User, TimeoutMs = 5000
        };
        private void Signal(LifecycleSignal signal) =>
            Assert.That(_machine.Signal(_machine.CaptureLease(), signal), Is.True);
        private void Handshake(string lifetime, bool activityResetVerified = false)
        {
            Signal(LifecycleSignal.SocketConnected);
            Signal(LifecycleSignal.AuthenticationSucceeded);
            Assert.That(_machine.SetProcessReceipt(_machine.CaptureLease(), new LifecycleProcessReceipt {
                ProcessId = 42, ProcessCreatedAtTicks = 1234, ConnectionId = "connection",
                ServerInstanceId = "server", BootstrapVerified = true
            }), Is.True);
            Assert.That(_machine.SetServiceLifetime(_machine.CaptureLease(), lifetime, activityResetVerified), Is.True);
            Signal(LifecycleSignal.BootstrapSucceeded);
        }

        [SetUp]
        public void SetUp()
        {
            _machine = new ServiceLifecycleMachine(() => 1000, "editor", "auto-update-test");
            Assert.That(_machine.Restore(null).Accepted, Is.True);
            Assert.That(_machine.Admit(Request("initial")).Accepted, Is.True);
            Signal(LifecycleSignal.PreparedForAttach);
            Handshake("lifetime-a");
            _manager = (UPilotMcpServerManager)FormatterServices.GetUninitializedObject(typeof(UPilotMcpServerManager));
            Set(_manager, "_machine", _machine);
            Set(_manager, "_operationUtc", new ConcurrentDictionary<string, long>());
            Set(_manager, "_frozenSpec", new ServerLaunchSpec { projectPath = "auto-update-test" });
            _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _editor = new UStatusSnapshot { status = UStatus.EditModeIdle, observedAt = _now, playModeState = "edit" };
        }

        [Test]
        public void AvailabilityTracksOwnerAcrossReconnectAndLifetimeChange()
        {
            var original = _machine.Snapshot();
            Assert.That(_manager.ReadServiceAvailability(), Is.EqualTo((true, "lifetime-a")));
            Signal(LifecycleSignal.Disconnected);
            Assert.That(_manager.ReadServiceAvailability(), Is.EqualTo((false, "lifetime-a")));
            Signal(LifecycleSignal.PreparedForAttach);
            Handshake("lifetime-a");
            Assert.That(_manager.ReadServiceAvailability(), Is.EqualTo((true, "lifetime-a")));
            Signal(LifecycleSignal.Disconnected);
            Signal(LifecycleSignal.PreparedForAttach);
            Handshake("lifetime-b", activityResetVerified: true);
            Assert.That(_manager.ReadServiceAvailability(), Is.EqualTo((true, "lifetime-b")));
            Assert.That(_machine.Snapshot().Generation, Is.GreaterThan(original.Generation));
            Assert.That(_manager.ReadServiceAvailability().IsReady, Is.EqualTo(_machine.Snapshot().IsReady));
        }

        [TestCase(UStatus.EditModeIdle, true)]
        [TestCase(UStatus.EditModeCompileFailed, true)]
        [TestCase(UStatus.EditModeCompileReloadPending, false)]
        [TestCase(UStatus.EditModeCompileUnverified, false)]
        [TestCase(UStatus.EditModeCompileQueued, false)]
        [TestCase(UStatus.EditModeCompiling, false)]
        [TestCase(UStatus.EditModeCompilerFinished, false)]
        [TestCase(UStatus.EditModeCompileVerifying, false)]
        [TestCase(UStatus.EditModeUpdatingAssets, false)]
        [TestCase(UStatus.CompileDomainReloading, false)]
        [TestCase(UStatus.BuildingPlayer, false)]
        [TestCase(UStatus.Unknown, false)]
        public void LightweightAndDetailedReadsUseTheSameCommittedStatus(UStatus status, bool expected)
        {
            _editor.status = status;
            Assert.That(ReadLightweightEligibility(), Is.EqualTo(expected));
            Assert.That(UPilotUpdateService.IsAutomaticUpdateEditorContextEligible(Detailed()), Is.EqualTo(expected));
        }

        private EditorContextPayload Detailed() => new() {
            authoritative = UStatusService.IsFresh(_editor, _now), isStale = !UStatusService.IsFresh(_editor, _now),
            uStatusSnapshot = _editor.Copy(), playModeState = _editor.playModeState,
            // Deliberately contradictory v1 diagnostic fields must not replace v2 authority.
            compilePhase = "unknown", verificationPending = true
        };

        [TestCase(false, false, true)]
        [TestCase(false, true, false)]
        [TestCase(true, false, false)]
        [TestCase(true, true, false)]
        public void AutomaticUpdateRequiresUnpausedEditMode(bool play, bool pause, bool expected)
        {
            _editor.isPlaying = play; _editor.isPaused = pause;
            _editor.playModeState = play ? (pause ? "pause" : "play") : "edit";
            _editor.status = play ? (pause ? UStatus.PlayModePausedIdle : UStatus.PlayModeIdle)
                : pause ? UStatus.EditModePausedIdle : UStatus.EditModeIdle;
            Assert.That(ReadLightweightEligibility(), Is.EqualTo(expected));
        }

        [Test]
        public async Task WorkerAndMainThreadReadsShareTheOwnerFreshnessBoundary()
        {
            _editor.observedAt = _now - UPilotCacheConfig.DefaultContextStaleMs - 1;
            Assert.That(ReadLightweightEligibility(), Is.False);
            var task = Task.Run(ReadLightweightEligibility);
            await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.That(task.IsCompleted, Is.True, "Worker observation did not complete.");
            try { Assert.That(await task, Is.False); }
            catch (OperationCanceledException) { Assert.Fail("Unexpected worker cancellation."); }
            Assert.That(UPilotUpdateService.IsAutomaticUpdateEditorContextEligible(Detailed()), Is.False);
        }

        private bool ReadLightweightEligibility() => _manager.ReadServiceAvailability().IsReady &&
            UPilotUpdateService.AutomaticUpdateEligible(_editor, _now);
        private bool ReadPreviousEligibility()
        {
            var lifecycle = _manager.LifecycleSnapshot;
            var context = Detailed();
            return lifecycle.IsReady && _manager.LifecycleSnapshot.IsReady && !_manager.IsServiceTransitionActive &&
                UPilotUpdateService.IsAutomaticUpdateEditorContextEligible(context);
        }

        [Test]
        public void IdleEligibilityDoesNotAllocateWithRetainedRequestAndCompileHistory()
        {
            for (var i = 0; i < 64; i++) _machine.Admit(Request("history-" + i));
            var profilerEnabled = ProfilerDriver.enabled;
            var profileEditor = ProfilerDriver.profileEditor;
            try
            {
                ProfilerDriver.profileEditor = true;
                ProfilerDriver.enabled = true;
                using var allocations = new ProfilerRecorder("GC.Alloc", 65536,
                    ProfilerRecorderOptions.CollectOnlyOnCurrentThread);
                Assert.That(allocations.Valid, Is.True, "Native allocation recorder must be available.");
                for (var i = 0; i < 128; i++) ReadLightweightEligibility();
                ReadPreviousEligibility();
                var allEligible = true;
                allocations.Start();
                var started = Stopwatch.GetTimestamp();
                for (var i = 0; i < 4096; i++) allEligible &= ReadLightweightEligibility();
                var elapsed = Stopwatch.GetTimestamp() - started;
                allocations.Stop();
                var allocated = AllocatedBytes(allocations);
                allocations.Reset();
                allocations.Start();
                started = Stopwatch.GetTimestamp();
                for (var i = 0; i < 16; i++) allEligible &= ReadPreviousEligibility();
                var previousElapsed = Stopwatch.GetTimestamp() - started;
                allocations.Stop();
                var previousAllocated = AllocatedBytes(allocations);
                UnityEngine.Debug.Log($"[AutoUpdatePerformance] Idle eligibility: lightweight {elapsed * 1000d / Stopwatch.Frequency / 4096:F6} ms/read, {allocated / 4096d:F1} B/read; previous detailed path {previousElapsed * 1000d / Stopwatch.Frequency / 16:F6} ms/read, {previousAllocated / 16d:F1} B/read.");
                Assert.That(allEligible, Is.True);
                Assert.That(previousAllocated, Is.GreaterThan(0), "The comparison must exercise the previous allocating path.");
                Assert.That(allocated, Is.Zero, "Idle polling must not clone history, compile evidence or launch specs.");
                Assert.That(_machine.Snapshot().Requests.Length, Is.EqualTo(65));
            }
            finally
            {
                ProfilerDriver.enabled = profilerEnabled;
                ProfilerDriver.profileEditor = profileEditor;
            }
        }

        private static long AllocatedBytes(ProfilerRecorder recorder)
        {
            Assert.That(recorder.Count, Is.LessThan(recorder.Capacity), "Allocation samples must not be truncated.");
            long bytes = 0;
            for (var i = 0; i < recorder.Count; i++) bytes += recorder.GetSample(i).Value;
            return bytes;
        }

        [Test]
        public void FirstRoundRequiresContinuousStabilityAndPeriodicSlotsDoNotCatchUp()
        {
            var schedule = new UPilotAutoUpdateSchedule();
            Assert.That(schedule.Tick(0, true, 1, "a", true, true, false), Is.False);
            Assert.That(schedule.MayDispatchAt(9999, 1, "a"), Is.False);
            schedule.Tick(9999, true, 1, "a", false, true, false);
            schedule.Tick(10000, true, 1, "a", true, true, false);
            Assert.That(schedule.Tick(19999, true, 1, "a", true, true, false), Is.False);
            Assert.That(schedule.MayDispatchAt(20000, 1, "a"), Is.True);
            Assert.That(schedule.Tick(20000, true, 1, "a", true, true, false), Is.True);
            Assert.That(schedule.Tick(200000, true, 1, "a", false, true, false), Is.False);
            Assert.That(schedule.Tick(200001, true, 1, "a", true, true, false), Is.False);
            Assert.That(schedule.NextCheckAtMs, Is.EqualTo(260000));
        }

        [Test]
        public void PreferenceAndLifetimeChangesPreserveScheduleRules()
        {
            var schedule = new UPilotAutoUpdateSchedule();
            schedule.Tick(0, true, 1, "a", true, true, false);
            schedule.Tick(10000, true, 1, "a", true, true, false);
            schedule.Tick(20000, true, 2, "a", true, true, false);
            Assert.That(schedule.NextCheckAtMs, Is.EqualTo(140000));
            Assert.That(schedule.MayDispatchAt(70000, 2, "a"), Is.False);
            schedule.Tick(30000, true, 2, "b", true, true, false);
            Assert.That(schedule.FirstCheckConsumed, Is.False);
            Assert.That(schedule.Tick(40000, true, 2, "b", true, true, false), Is.True);
            schedule.Tick(40001, false, 2, "b", true, true, false);
            Assert.That(schedule.FirstCheckConsumed, Is.False);
            Assert.That(schedule.NextCheckAtMs, Is.EqualTo(-1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RunningCheckCancelsWhenEligibilityOrLifetimeChanges(bool changeLifetime)
        {
            var deadline = Task.Delay(TimeSpan.FromSeconds(5));
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var input = new UPilotAutoUpdateInputs(true, 1, "a", true, true);
            var dispatches = 0;
            Exception failure = null;
            Func<bool> current = null;
            using var runner = new UPilotAutoUpdateRunner(new UPilotAutoUpdateSchedule(), () => input,
                async (isCurrent, token) => {
                    dispatches++;
                    current = isCurrent;
                    using var registration = token.Register(() => release.TrySetCanceled());
                    started.TrySetResult(true);
                    await release.Task;
                }, exception => failure = exception);
            try
            {
                runner.Tick(0);
                runner.Tick(10000);
                await Task.WhenAny(started.Task, deadline);
                Assert.That(started.Task.IsCompleted, Is.True);
                Assert.That(runner.RunningTask.IsCompleted, Is.False);
                input = new UPilotAutoUpdateInputs(true, 1, changeLifetime ? "b" : "a", changeLifetime, true);
                runner.Tick(10001);
                Assert.That(current(), Is.False);
                await Task.WhenAny(runner.RunningTask, deadline);
                Assert.That(runner.RunningTask.IsCompleted, Is.True);
                await runner.RunningTask;
                Assert.That(failure, Is.Null);
                Assert.That(dispatches, Is.EqualTo(1));
            }
            catch (OperationCanceledException) { Assert.Fail("Unexpected cancellation escaped the runner."); }
            finally
            {
                runner.Dispose();
                release.TrySetResult(true);
                await Task.WhenAny(runner.RunningTask, deadline);
                Assert.That(runner.RunningTask.IsCompleted, Is.True, "Runner cleanup did not finish within its original budget.");
            }
        }
    }
}
