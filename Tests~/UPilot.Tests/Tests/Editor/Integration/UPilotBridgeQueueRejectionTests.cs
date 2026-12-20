// SPDX-License-Identifier: MIT
using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    // The real EnqueueTracked wrapper and reset path operate on an isolated production Bridge.
    // No Bridge constructor, lifecycle mutation, sockets, polling delay or fake rejection predicate.
    public sealed class UPilotBridgeQueueRejectionTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private UPilotBridge _bridge;
        private ConcurrentQueue<Action> _queue;
        private object _queueLock;

        private static void Set(object target, string name, object value) =>
            target.GetType().GetField(name, Private).SetValue(target, value);

        [SetUp]
        public void SetUp()
        {
            _bridge = (UPilotBridge)FormatterServices.GetUninitializedObject(typeof(UPilotBridge));
            _queue = new ConcurrentQueue<Action>();
            _queueLock = new object();
            Set(_bridge, "_mainThreadQueue", _queue);
            Set(_bridge, "_queueObservationLock", _queueLock);
            Set(_bridge, "_trackedQueueActions", new ConcurrentDictionary<Action, string>());
            Set(_bridge, "_started", true);
            Set(_bridge, "_isAuthenticated", true);
            Set(_bridge, "_helloConnectionEpoch", 7L);
        }

        private void CaptureOrigin()
        {
            var origin = typeof(UPilotBridge).GetMethod("CaptureOrigin", Private)
                .Invoke(_bridge, new object[] { CancellationToken.None });
            // Exercise transport identity independently of Ready/real socket establishment.
            Set(origin, "MaintenanceControl", true);
            var local = typeof(UPilotBridge).GetProperty("RequestOrigin", Private).GetValue(_bridge);
            local.GetType().GetProperty("Value").SetValue(local, origin);
        }

        [TestCase(false, "STALE_CONNECTION_ORIGIN")]
        [TestCase(true, "UPILOT_RESET_IN_PROGRESS")]
        public void QueuedCallbackRefusalCompletesOriginalWaitWithoutExecutingEffects(bool admissionChanged, string expected)
        {
            CaptureOrigin();
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            int effects = 0, notifications = 0;
            _bridge.EnqueueTracked("queue-rejection-fixture", () => effects++, code => {
                notifications++;
                completion.TrySetResult(code);
            });
            Assert.That(_queue.Count, Is.EqualTo(1));
            Assert.That(completion.Task.IsCompleted, Is.False, "The real queued production callback is still held.");
            if (admissionChanged) Set(_bridge, "_resetExecuting", true);
            else Set(_bridge, "_helloConnectionEpoch", 8L);
            Assert.That(_queue.TryDequeue(out var callback), Is.True);
            callback();
            Assert.That(completion.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(completion.Task.GetAwaiter().GetResult(), Is.EqualTo(expected)); // proven completed
            Assert.That(effects, Is.Zero);
            Assert.That(notifications, Is.EqualTo(1));
        }

        [Test]
        public void ResetNotifiesDiscardedOwnersOutsideLockAndIsolatesCallbackFailure()
        {
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            int effects = 0, notifications = 0;
            _bridge.EnqueueTracked("queue-rejection-throws", () => effects++, code => {
                Assert.That(Monitor.IsEntered(_queueLock), Is.False);
                throw new InvalidOperationException("controlled rejection callback failure");
            });
            _bridge.EnqueueTracked("queue-rejection-completes", () => effects++, code => {
                Assert.That(Monitor.IsEntered(_queueLock), Is.False);
                notifications++;
                completion.TrySetResult(code);
            });
            _bridge.EnqueueTracked("queue-legacy-owner", () => effects++);
            Assert.That(_queue.Count, Is.EqualTo(3));
            Assert.That(completion.Task.IsCompleted, Is.False);
            LogAssert.Expect(LogType.Error, new Regex("Queued rejection callback failed; commandId=queue-rejection-throws"));
            _bridge.BeginActivityReset();
            Assert.That(completion.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(completion.Task.GetAwaiter().GetResult(), Is.EqualTo("UPILOT_RESET_IN_PROGRESS"));
            Assert.That(_queue.IsEmpty, Is.True);
            Assert.That(effects, Is.Zero);
            _bridge.BeginActivityReset();
            Assert.That(notifications, Is.EqualTo(1), "Reset cannot replay a discarded owner's completion.");
        }

        [Test]
        public void AdmittedLocalCallbackPreservesExecutionAndNeverNotifiesRejection()
        {
            int effects = 0, rejections = 0;
            _bridge.EnqueueTracked("queue-success-fixture", () => effects++, _ => rejections++);
            Assert.That(effects, Is.Zero);
            Assert.That(_queue.TryDequeue(out var callback), Is.True);
            callback();
            Assert.That(effects, Is.EqualTo(1));
            Assert.That(rejections, Is.Zero);
        }
    }
}
