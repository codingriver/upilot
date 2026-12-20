using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using System.Text.RegularExpressions;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotModalObserverTests
    {
        private static readonly FieldInfo Observing = typeof(UPilotModalObserver.Watch).GetField("_observing", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo Gate = typeof(UPilotModalObserver.Watch).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic);

        private static bool IsObserving(UPilotModalObserver.Watch watch)
        { lock (Gate.GetValue(watch)) return (bool)Observing.GetValue(watch); }

        private static async Task Until(Func<bool> condition, Task deadline)
        {
            while (!condition() && !deadline.IsCompleted) await Task.WhenAny(Task.Delay(10), deadline);
            Assert.That(condition(), Is.True, "Original test deadline elapsed; observation is incomplete.");
        }

        private static async Task Cleanup(UPilotModalObserver.Watch watch, Task deadline, Exception original)
        {
            watch.Dispose();
            while (IsObserving(watch) && !deadline.IsCompleted) await Task.WhenAny(Task.Delay(10), deadline);
            if (!IsObserving(watch)) return;
            const string message = "Test-owned modal scan termination is unverified under the original deadline.";
            if (original == null) Assert.Fail(message);
            else { original.Data["cleanupFailure"] = message; Debug.LogError(message); }
        }

        private static ExpectedModalPayload Expected() => new ExpectedModalPayload { title = "owned dialog", buttons = new[] { "OK" }, clickButton = "OK" };
        private static UPilotModalObserver.ModalWindow Modal(string title = "owned dialog")
        {
            var modal = new UPilotModalObserver.ModalWindow { Handle = new IntPtr(123), Title = title, ClassName = "#32770" };
            modal.Buttons.Add("OK", new IntPtr(456));
            return modal;
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SuspendedScanDoesNotBlockEditorSnapshotsOrTermination(bool complete)
        {
            var deadline = Task.Delay(8000);
            Exception failure = null;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            int scans = 0, returned = 0, posts = 0, updates = 0;
            void Update() => updates++;
            EditorApplication.update += Update;
            var watch = new UPilotModalObserver.Watch("scan-gate", IntPtr.Zero, "target", "title", Expected(), false, 5000, 50,
                scan: () => {
                    Interlocked.Increment(ref scans); entered.TrySetResult(true);
                    // Bounded worker-only wait; the Editor never waits for this gate.
                    release.Wait(TimeSpan.FromSeconds(3)); Interlocked.Increment(ref returned);
                    return new List<UPilotModalObserver.ModalWindow> { Modal() };
                }, ownsModal: _ => true, post: (_, __, ___, ____) => { Interlocked.Increment(ref posts); return true; });
            try
            {
                await Task.WhenAny(entered.Task, deadline);
                Assert.That(entered.Task.IsCompleted, Is.True);
                Assert.That(IsObserving(watch), Is.True);
                var before = watch.Snapshot(); int beforeUpdates = updates;
                Assert.That(before.terminal, Is.False);
                for (int i = 0; i < 10; i++) watch.RecoverGenericMenu();
                await Task.WhenAny(Task.Delay(150), deadline);
                Assert.That(updates, Is.GreaterThan(beforeUpdates), "Editor updates must advance while the actual scan is suspended.");
                Assert.That(Volatile.Read(ref scans), Is.EqualTo(1), "A suspended scan must not admit another scan.");
                Assert.That(Volatile.Read(ref returned), Is.Zero, "Probe must still be suspended before termination.");
                if (complete) watch.Complete(new GenericOkPayload { ok = true }); else watch.Dispose();
                var terminal = watch.Snapshot();
                Assert.That(terminal.terminal, Is.True);
                Assert.That(terminal.state, Is.EqualTo(complete ? "command_returned" : "observation_stopped"));
                Assert.That(watch.ObservationEnded.IsCompleted, Is.True);
                Assert.That(Volatile.Read(ref returned), Is.Zero, "Snapshot/Complete/Dispose must not wait for the scan gate.");
                release.Set(); await Until(() => !IsObserving(watch), deadline);
                Assert.That(watch.Snapshot().state, Is.EqualTo(terminal.state));
                Assert.That(watch.Snapshot().observationDeadlineUtcMs, Is.EqualTo(before.observationDeadlineUtcMs));
                Assert.That(Volatile.Read(ref posts), Is.Zero, "A late scan must not act after termination.");
                Assert.That(Volatile.Read(ref scans), Is.EqualTo(1));
            }
            catch (OperationCanceledException ex) { failure = ex; Assert.Fail("Unexpected cancellation: " + ex); }
            catch (Exception ex) { failure = ex; throw; }
            finally
            {
                release.Set(); watch.Dispose(); EditorApplication.update -= Update;
                await Cleanup(watch, deadline, failure);
            }
        }

        [Test]
        public async Task SuspendedOwnershipProbeCannotPostAfterCompletion()
        {
            var deadline = Task.Delay(8000);
            Exception failure = null;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            int returned = 0, posts = 0;
            var watch = new UPilotModalObserver.Watch("ownership-gate", IntPtr.Zero, "target", "title", Expected(), false, 5000, 50,
                scan: () => new List<UPilotModalObserver.ModalWindow> { Modal() },
                ownsModal: _ => { entered.TrySetResult(true); release.Wait(TimeSpan.FromSeconds(3)); Interlocked.Increment(ref returned); return true; },
                post: (_, __, ___, ____) => { Interlocked.Increment(ref posts); return true; });
            try
            {
                await Task.WhenAny(entered.Task, deadline); Assert.That(entered.Task.IsCompleted, Is.True);
                watch.Complete(new GenericOkPayload { ok = true });
                Assert.That(Volatile.Read(ref returned), Is.Zero);
                Assert.That(watch.Snapshot().commandReturned, Is.True);
                release.Set(); await Until(() => !IsObserving(watch), deadline);
                Assert.That(Volatile.Read(ref posts), Is.Zero);
                Assert.That(watch.Snapshot().state, Is.EqualTo("command_returned"));
            }
            catch (OperationCanceledException ex) { failure = ex; Assert.Fail("Unexpected cancellation: " + ex); }
            catch (Exception ex) { failure = ex; throw; }
            finally { release.Set(); await Cleanup(watch, deadline, failure); }
        }

        [TestCase("match", 1)]
        [TestCase("title", 0)]
        [TestCase("buttons", 0)]
        [TestCase("ownership", 0)]
        [TestCase("ambiguous", 0)]
        public async Task OnlyOneExactOwnedModalCanPostOnce(string scenario, int expectedPosts)
        {
            var deadline = Task.Delay(8000);
            Exception failure = null;
            int scans = 0, posts = 0; IntPtr receiver = IntPtr.Zero; uint message = 0;
            var expected = Expected();
            var watch = new UPilotModalObserver.Watch("whitelist", IntPtr.Zero, "target", "title", expected, false, 5000, 50,
                scan: () => {
                    var modal = Modal(scenario == "title" ? "wrong dialog" : "owned dialog");
                    if (scenario == "buttons") modal.Buttons.Add("Cancel", new IntPtr(789));
                    Interlocked.Increment(ref scans);
                    return scenario == "ambiguous" ? new List<UPilotModalObserver.ModalWindow> { modal, Modal() } : new List<UPilotModalObserver.ModalWindow> { modal };
                }, ownsModal: _ => scenario != "ownership",
                post: (target, command, _, __) => { receiver = target; message = command; Interlocked.Increment(ref posts); return true; });
            // Accepted expectations are frozen; callers cannot expand the whitelist after arming.
            expected.title = "mutated"; expected.buttons[0] = "mutated";
            try
            {
                await Until(() => Volatile.Read(ref scans) >= 3 && !IsObserving(watch), deadline);
                Assert.That(Volatile.Read(ref posts), Is.EqualTo(expectedPosts));
                Assert.That(watch.Snapshot().actionAttempted, Is.EqualTo(expectedPosts == 1));
                if (expectedPosts == 1)
                {
                    Assert.That(receiver, Is.EqualTo(new IntPtr(456))); Assert.That(message, Is.EqualTo(0x00F5));
                    var copy = watch.Snapshot(); copy.buttons[0] = "caller mutation"; copy.terminal = true;
                    Assert.That(watch.Snapshot().buttons[0], Is.EqualTo("OK"));
                    Assert.That(watch.Snapshot().terminal, Is.False);
                }
            }
            catch (OperationCanceledException ex) { failure = ex; Assert.Fail("Unexpected cancellation: " + ex); }
            catch (Exception ex) { failure = ex; throw; }
            finally { await Cleanup(watch, deadline, failure); }
        }

        [Test]
        public async Task DeadlineElapsedDuringSuspendedScanPreventsConfirmation()
        {
            var deadline = Task.Delay(8000);
            Exception failure = null;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            int posts = 0, returned = 0;
            var watch = new UPilotModalObserver.Watch("expiry-gate", IntPtr.Zero, "target", "title", Expected(), false, 500, 50,
                scan: () => { entered.TrySetResult(true); release.Wait(TimeSpan.FromSeconds(3)); Interlocked.Increment(ref returned); return new List<UPilotModalObserver.ModalWindow> { Modal() }; },
                ownsModal: _ => true, post: (_, __, ___, ____) => { Interlocked.Increment(ref posts); return true; });
            try
            {
                long originalDeadline = watch.Snapshot().observationDeadlineUtcMs;
                await Task.WhenAny(entered.Task, deadline); Assert.That(entered.Task.IsCompleted, Is.True);
                await Until(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= originalDeadline, deadline);
                Assert.That(Volatile.Read(ref returned), Is.Zero, "The affected production scan must remain suspended across its deadline.");
                release.Set(); await Until(() => !IsObserving(watch) && watch.Snapshot().terminal, deadline);
                Assert.That(watch.Snapshot().state, Is.EqualTo("observation_timed_out"));
                Assert.That(watch.Snapshot().observationDeadlineUtcMs, Is.EqualTo(originalDeadline));
                Assert.That(Volatile.Read(ref posts), Is.Zero);
            }
            catch (OperationCanceledException ex) { failure = ex; Assert.Fail("Unexpected cancellation: " + ex); }
            catch (Exception ex) { failure = ex; throw; }
            finally { release.Set(); await Cleanup(watch, deadline, failure); }
        }

        [Test]
        public async Task GenericMenuRecoveryPostsEscapeOnceAndDoesNotClaimCommandCompletion()
        {
            var deadline = Task.Delay(8000); Exception failure = null;
            int scans = 0, posts = 0; uint message = 0; IntPtr key = IntPtr.Zero;
            var watch = new UPilotModalObserver.Watch("menu-recovery", IntPtr.Zero, "target", "title", null, true, 5000, 50,
                scan: () => { Interlocked.Increment(ref scans); var menu = Modal(); menu.ClassName = "#32768"; return new List<UPilotModalObserver.ModalWindow> { menu }; },
                ownsModal: _ => true, post: (_, command, argument, __) => { message = command; key = argument; Interlocked.Increment(ref posts); return true; });
            try
            {
                await Until(() => Volatile.Read(ref scans) >= 1 && !IsObserving(watch), deadline);
                Assert.That(watch.HasActiveModal(), Is.True); Assert.That(Volatile.Read(ref posts), Is.Zero);
                watch.RecoverGenericMenu();
                await Until(() => watch.ObservationEnded.IsCompleted && !IsObserving(watch), deadline);
                Assert.That(watch.Snapshot().commandReturned, Is.False);
                Assert.That(message, Is.EqualTo(0x0100)); Assert.That(key, Is.EqualTo(new IntPtr(0x1B)));
                int previousScans = Volatile.Read(ref scans);
                for (int i = 0; i < 10; i++) watch.RecoverGenericMenu();
                await Until(() => Volatile.Read(ref scans) > previousScans && !IsObserving(watch), deadline);
                Assert.That(Volatile.Read(ref posts), Is.EqualTo(1));
                watch.Complete(new GenericOkPayload { ok = true });
                Assert.That(watch.Snapshot().commandReturned, Is.True);
            }
            catch (OperationCanceledException ex) { failure = ex; Assert.Fail("Unexpected cancellation: " + ex); }
            catch (Exception ex) { failure = ex; throw; }
            finally { await Cleanup(watch, deadline, failure); }
        }

        [Test]
        public async Task RecoveryRequestedDuringScanIsRetainedForTheNextScan()
        {
            var deadline = Task.Delay(8000); Exception failure = null;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            int scans = 0, posts = 0;
            var watch = new UPilotModalObserver.Watch("deferred-recovery", IntPtr.Zero, "target", "title", null, true, 5000, 50,
                scan: () => {
                    if (Interlocked.Increment(ref scans) == 1)
                    {
                        entered.TrySetResult(true); release.Wait(TimeSpan.FromSeconds(3));
                        return new List<UPilotModalObserver.ModalWindow>();
                    }
                    var menu = Modal(); menu.ClassName = "#32768";
                    return new List<UPilotModalObserver.ModalWindow> { menu };
                }, ownsModal: _ => true, post: (_, __, ___, ____) => { Interlocked.Increment(ref posts); return true; });
            try
            {
                await Task.WhenAny(entered.Task, deadline); Assert.That(entered.Task.IsCompleted, Is.True);
                watch.RecoverGenericMenu(); Assert.That(IsObserving(watch), Is.True);
                Assert.That(Volatile.Read(ref scans), Is.EqualTo(1));
                release.Set(); await Until(() => watch.ObservationEnded.IsCompleted && !IsObserving(watch), deadline);
                Assert.That(Volatile.Read(ref scans), Is.GreaterThanOrEqualTo(2));
                Assert.That(Volatile.Read(ref posts), Is.EqualTo(1));
                Assert.That(watch.Snapshot().budgetElapsed, Is.False, "The explicit recovery request must survive until the next scan, not wait for expiry.");
            }
            catch (OperationCanceledException ex) { failure = ex; Assert.Fail("Unexpected cancellation: " + ex); }
            catch (Exception ex) { failure = ex; throw; }
            finally { release.Set(); await Cleanup(watch, deadline, failure); }
        }

        [Test]
        public async Task ScanFailureRetainsOriginalExceptionAndReportsRedError()
        {
            var deadline = Task.Delay(8000); Exception failure = null;
            var original = new InvalidOperationException("MODAL_TEST_SCAN_FAILURE");
            LogAssert.Expect(LogType.Error, new Regex("MODAL_TEST_SCAN_FAILURE"));
            var watch = new UPilotModalObserver.Watch("scan-failure", IntPtr.Zero, "", "", null, false, 5000, 50,
                scan: () => throw original);
            try
            {
                await Until(() => watch.Snapshot().terminal && !IsObserving(watch), deadline);
                Assert.That(watch.Failure, Is.SameAs(original));
                Assert.That(watch.Snapshot().state, Is.EqualTo("observation_failed"));
                Assert.That(watch.Snapshot().error, Is.EqualTo(original.Message));
                Assert.That(watch.ObservationEnded.IsCompleted, Is.True);
            }
            catch (OperationCanceledException ex) { failure = ex; Assert.Fail("Unexpected cancellation: " + ex); }
            catch (Exception ex) { failure = ex; throw; }
            finally { await Cleanup(watch, deadline, failure); }
        }
    }
}
