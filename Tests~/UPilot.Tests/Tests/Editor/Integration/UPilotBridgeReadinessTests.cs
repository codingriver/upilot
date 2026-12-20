// SPDX-License-Identifier: MIT
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    // In-memory protocol tests. No Bridge constructor, Editor callbacks, real sockets or state-file writes.
    // Public IsStateSynchronized/receipt success and actual sends need a real Open ClientWebSocket.
    public sealed class UPilotBridgeReadinessTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private const string Session = "readiness-fixture-session";
        private const string Hello = "readiness-fixture-hello";
        private const string ServerLifetime = "readiness-fixture-lifetime";
        private const string ServerInstance = "readiness-fixture-instance";
        private const string Nonce = "0123456789abcdef0123456789abcdef";
        private UPilotBridge _bridge;
        private BridgeLifecycleFixture _lifecycle;
        private ConcurrentQueue<Action> _control, _main;

        private static void Set(object target, string field, object value) =>
            target.GetType().GetField(field, Private).SetValue(target, value);
        private static T Get<T>(object target, string field) =>
            (T)target.GetType().GetField(field, Private).GetValue(target);
        private static object Call(object target, string method, params object[] args)
        {
            try { return target.GetType().GetMethod(method, Private).Invoke(target, args); }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            { ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); throw; }
        }

        [SetUp]
        public void SetUp()
        {
            _bridge = (UPilotBridge)FormatterServices.GetUninitializedObject(typeof(UPilotBridge));
            _control = new ConcurrentQueue<Action>();
            _main = new ConcurrentQueue<Action>();
            Set(_bridge, "_controlQueue", _control);
            Set(_bridge, "_mainThreadQueue", _main);
            Set(_bridge, "_trackedQueueActions", new ConcurrentDictionary<Action, string>());
            Set(_bridge, "_queueObservationLock", new object());
            Set(_bridge, "_started", true);
            Set(_bridge, "_isAuthenticated", true);
            Set(_bridge, "_sessionId", Session);
            Set(_bridge, "_helloConnectionEpoch", 7L);
            Set(_bridge, "_boundServerLifetime", ServerLifetime);
            Set(_bridge, "_readyHelloId", Hello);
            Set(_bridge, "_readyServerInstanceId", ServerInstance);
            Set(_bridge, "_readyProjectPath", UPilotProjectConfig.ProjectRoot);
            _lifecycle = new BridgeLifecycleFixture(_bridge, Session, 7, ServerInstance);
            Set(_bridge, "_localReadyAnnounced", true);
            Set(_bridge, "_admissionClosed", true);
            Set(_bridge, "_producerEpoch", "producer-fixture");
        }

        [TearDown]
        public void TearDown() => _lifecycle?.Dispose();

        private BridgeBootstrapMessage Message(bool ack = true) => new BridgeBootstrapMessage {
            id = ack ? "bootstrap-ack-fixture" : "bootstrap-fixture",
            type = ack ? "event" : "command", name = ack ? "session.bootstrap.ack" : "session.bootstrap",
            sessionId = Session,
            payload = new BridgeBootstrapPayload {
                bridgeReadyContractVersion = UPilotBridge.BridgeReadyContractVersion,
                helloId = Hello, serverLifecycleId = ServerLifetime, serverInstanceId = ServerInstance,
                bootstrapId = "bootstrap-fixture", nonce = Nonce, snapshotId = Session + ":11",
                producerEpoch = "producer-fixture", sequence = 11,
            },
        };

        private void PrepareSnapshot()
        {
            Set(_bridge, "_bootstrapRequestId", "bootstrap-fixture");
            Set(_bridge, "_bootstrapNonce", Nonce);
            Set(_bridge, "_bootstrapSnapshotId", Session + ":11");
            Set(_bridge, "_bootstrapSnapshot", new EditorExecutionStatePayload {
                snapshotId = Session + ":11", producerEpoch = "producer-fixture",
                sequence = 11, processId = 42, processCreatedAt = 12345,
            });
        }

        private bool Receive(BridgeBootstrapMessage message, CancellationToken token = default,
            ClientWebSocket socket = null, long epoch = 7) =>
            (bool)Call(_bridge, "TryHandleReadinessControl", JsonUtility.ToJson(message), message, token, socket, epoch);

        private void DrainControl()
        {
            while (_control.TryDequeue(out var action)) action();
        }

        private void ReceiveAndCommit()
        {
            Receive(Message());
            DrainControl();
        }

        private object Origin(CancellationToken token = default) => Call(_bridge, "CaptureOrigin", token);
        private bool Current(object origin, bool requireReady = true) =>
            (bool)Call(_bridge, "IsOriginCurrent", origin, requireReady);

        private void SetRequestOrigin(object origin)
        {
            var local = typeof(UPilotBridge).GetProperty("RequestOrigin", Private).GetValue(_bridge);
            local.GetType().GetProperty("Value").SetValue(local, origin);
        }







        private void VerifyReadyWithoutMaintenanceInitialization(MaintenanceInitializationPayload initialization)
        {
            Set(_bridge, "_maintenanceInitialization", initialization);
            Set(_bridge, "_localReadyAnnounced", false);
            var helloType = typeof(UPilotBridge).GetNestedType("PendingHello", BindingFlags.NonPublic);
            var pending = Activator.CreateInstance(helloType, true);
            Set(pending, "ConnectionEpoch", 7L);
            Set(pending, "Ack", new HelloAckMessage { id = Hello,
                payload = new HelloAckPayload { server_instance_id = ServerInstance } });
            Set(_bridge, "_initializingHello", pending);
            Assert.That(Get<IUPilotBridgeBusinessHost>(_bridge, "_businessHost"), Is.Null);
            Call(_bridge, "PublishReadyIfInitialized");
            Assert.That(Get<bool>(_bridge, "_localReadyAnnounced"), Is.True,
                "A business recovery check cannot block the authenticated protocol ready notice.");
            Assert.That(_lifecycle.Machine.IsReady, Is.False, "The exact bootstrap ACK is still required.");
            PrepareSnapshot();
            ReceiveAndCommit();
            Assert.That(_lifecycle.Machine.IsReady, Is.True);
        }







        [TestCase(true)]
        [TestCase(false)]
        public void BootstrapIdentityMismatchRejectsOwnerAndTransientFailureRetries(bool mismatch)
        {
            var before = _lifecycle.Machine.Snapshot();
            var origin = Origin();
            Exception error = mismatch
                ? (Exception)new MacServerIdentityMismatchException("fixture entry mismatch")
                : new System.IO.IOException("fixture process evidence unavailable");
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("bootstrap_commit_failed"));
            Assert.That(Call(_bridge, "FailBootstrap", origin, "bootstrap_commit_failed", error), Is.True);

            var after = _lifecycle.Machine.Snapshot();
            Assert.That(after.Operation.Id, Is.EqualTo(before.Operation.Id));
            Assert.That(after.Operation.DeadlineMs, Is.EqualTo(before.Operation.DeadlineMs));
            Assert.That(after.State, Is.EqualTo(mismatch ? LifecycleState.Faulted : LifecycleState.Connecting));
            Assert.That(after.Operation.Outcome, Is.EqualTo(mismatch ? LifecycleOutcome.Failed : LifecycleOutcome.Running));
            if (mismatch)
                Assert.That(after.Operation.Reason, Is.EqualTo("server_process_identity_mismatch: " + error.Message));
            Assert.That(Get<bool>(_bridge, "_admissionClosed"), Is.True);
            Assert.That(Call(_bridge, "FailBootstrap", origin, "bootstrap_commit_failed", error), Is.False);
        }

        [Test]
        public void LaunchedSourceBootstrapMismatchPreservesOwnerAndRequiresCleanup()
        {
            _lifecycle.Dispose();
            _lifecycle = new BridgeLifecycleFixture(_bridge, Session, 7, ServerInstance, launchedSource: true);
            var origin = Origin();
            var before = _lifecycle.Machine.Snapshot();
            var error = new MacServerIdentityMismatchException("fixture launched PID mismatch");
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("bootstrap_commit_failed"));
            Assert.That(Call(_bridge, "FailBootstrap", origin, "bootstrap_commit_failed", error), Is.True);
            var after = _lifecycle.Machine.Snapshot();
            Assert.That(after.State, Is.EqualTo(LifecycleState.CleaningUp));
            Assert.That(after.Operation.PendingFailure, Does.Contain(error.Message));
            Assert.That(after.Operation.Id, Is.EqualTo(before.Operation.Id));
            Assert.That(after.Operation.DeadlineMs, Is.EqualTo(before.Operation.DeadlineMs));
            Assert.That(after.Operation.LaunchDispatched, Is.True);
            Assert.That(after.Operation.CleanupDispatched, Is.False);
            Assert.That(Call(_bridge, "FailBootstrap", origin, "bootstrap_commit_failed", error), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BootstrapIdentityMismatchRequiresCurrentEpochAndRemainingBudget(bool expired)
        {
            var before = _lifecycle.Machine.Snapshot();
            var origin = Origin();
            if (expired) _lifecycle.Now = before.Operation.DeadlineMs;
            else Set(origin, "Epoch", 6L);
            Assert.That(Call(_bridge, "FailBootstrap", origin, "bootstrap_commit_failed",
                new MacServerIdentityMismatchException("fixture entry mismatch")), Is.False);
            var after = _lifecycle.Machine.Snapshot();
            Assert.That(after.Sequence, Is.EqualTo(before.Sequence));
            Assert.That(after.State, Is.EqualTo(LifecycleState.Synchronizing));
            Assert.That(Get<bool>(_bridge, "_localReadyAnnounced"), Is.True);
        }

        [Test]
        public void ExactAckCommitsManagerReadyOnceAndRetainsSnapshotIdentity()
        {
            PrepareSnapshot();
            var origin = Origin();
            var invalid = Message();
            invalid.payload.sequence = 10;
            Receive(invalid);
            invalid = Message();
            invalid.sessionId = "previous-session";
            Receive(invalid);
            invalid = Message();
            invalid.payload.bridgeReadyContractVersion = UPilotBridge.BridgeReadyContractVersion - 1;
            Receive(invalid);
            Assert.That(_control.IsEmpty, Is.True, "Only the current session, contract and frozen snapshot can commit Ready.");
            Set(_bridge, "_stateSequence", 467L);
            Assert.That(Call(_bridge, "BuildSnapshotId"), Is.EqualTo(Session + ":467"));
            var ack = Message();
            Assert.That(Receive(ack), Is.True);
            Assert.That(Get<bool>(_bridge, "_bootstrapAcknowledged"), Is.False);
            Assert.That(_lifecycle.Machine.IsReady, Is.False, "Receipt parsing cannot commit lifecycle state on the receive thread.");
            Assert.That(_control.Count, Is.EqualTo(1));
            Receive(ack);
            Assert.That(_control.Count, Is.EqualTo(1), "Duplicate ACK cannot queue another commit.");
            DrainControl();
            Assert.That(Get<bool>(_bridge, "_bootstrapAcknowledged"), Is.True);
            Assert.That(_lifecycle.Machine.IsReady, Is.True);
            Assert.That(Get<bool>(_bridge, "_admissionClosed"), Is.False);
            Assert.That(Current(origin), Is.True);
            var receipt = Get<BridgeBootstrapReceipt>(_bridge, "_bootstrapReceipt");
            Assert.That(receipt.SessionId, Is.EqualTo(Session));
            Assert.That(receipt.ServerLifecycleId, Is.EqualTo(ServerLifetime));
            Assert.That(receipt.ServerInstanceId, Is.EqualTo(ServerInstance));
            Assert.That(receipt.ConnectionEpoch, Is.EqualTo(7));
            Assert.That(receipt.ProcessId, Is.EqualTo(42));
            Assert.That(receipt.ProcessCreatedAt, Is.EqualTo(12345));
            Assert.That(receipt.SnapshotId, Is.EqualTo(Session + ":11"));
            Assert.That(receipt.BootstrapId, Is.EqualTo("bootstrap-fixture"));
            Assert.That(_control.IsEmpty, Is.True);
            Receive(ack);
            Assert.That(_control.IsEmpty, Is.True, "Duplicate ACK cannot schedule a second Ready completion.");
            Assert.That(Get<BridgeBootstrapReceipt>(_bridge, "_bootstrapReceipt"), Is.SameAs(receipt));
            // Memory synchronization alone never claims a live network connection.
            Assert.That(_bridge.IsStateSynchronized, Is.False);
            Assert.That(_bridge.TryGetBootstrapReceipt(Session, ServerInstance, out _), Is.False);
        }
















    }
}
