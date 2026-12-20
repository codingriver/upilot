// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests.Lifecycle
{
    public sealed class ServiceLifecycleMachineTests
    {
        private const string Scope = "project-a";
        private long _now;

        [SetUp]
        public void SetUp() { _now = 1000; }

        private ServiceLifecycleMachine New(string session = "editor-a", bool restore = true, bool deferNotifications = false)
        {
            var machine = new ServiceLifecycleMachine(() => _now, session, Scope, 2500, deferNotifications: deferNotifications);
            if (restore) Assert.That(machine.Restore(null).Accepted, Is.True);
            return machine;
        }

        private static LifecycleRequest Request(string id = "request-a", LifecycleOperationKind kind = LifecycleOperationKind.Start,
            long timeout = 5000, LifecycleOrigin origin = LifecycleOrigin.User, bool hard = false) =>
            new LifecycleRequest { RequestId = id, Scope = Scope, Kind = kind, Origin = origin, TimeoutMs = timeout, HardRestart = hard };

        private static void Signal(ServiceLifecycleMachine machine, LifecycleSignal signal) =>
            Assert.That(machine.Signal(machine.CaptureLease(), signal), Is.True, signal.ToString());

        private static LifecycleProcessReceipt Receipt(bool verified = false) => new LifecycleProcessReceipt {
            ProcessId = 42, ProcessCreatedAtTicks = 1234, ServerInstanceId = "server-a",
            ConnectionId = "connection-a", BootstrapVerified = verified
        };

        private static void CompleteHandshake(ServiceLifecycleMachine machine)
        {
            Signal(machine, LifecycleSignal.SocketConnected);
            Signal(machine, LifecycleSignal.AuthenticationSucceeded);
            Assert.That(machine.SetProcessReceipt(machine.CaptureLease(), Receipt(true)), Is.True);
            Assert.That(machine.SetServiceLifetime(machine.CaptureLease(), "lifetime-a"), Is.True);
            Signal(machine, LifecycleSignal.BootstrapSucceeded);
        }

        private ServiceLifecycleMachine Ready()
        {
            var machine = New();
            Assert.That(machine.Admit(Request()).Accepted, Is.True);
            Signal(machine, LifecycleSignal.PreparedForAttach);
            CompleteHandshake(machine);
            return machine;
        }



























        [Test]
        public void BootstrapSuccess_RequiresCurrentConnectionAndVerifiedReceipt()
        {
            var machine = New();
            machine.Admit(Request());
            Signal(machine, LifecycleSignal.PreparedForAttach);
            Assert.That(machine.SetProcessReceipt(machine.CaptureLease(), Receipt(true)), Is.True);
            Assert.That(machine.Snapshot().Operation.Process.BootstrapVerified, Is.False);
            Signal(machine, LifecycleSignal.SocketConnected);
            Signal(machine, LifecycleSignal.AuthenticationSucceeded);
            Assert.That(machine.Signal(machine.CaptureLease(), LifecycleSignal.BootstrapSucceeded), Is.False);
            var incomplete = Receipt(true);
            incomplete.ConnectionId = "";
            Assert.That(machine.SetProcessReceipt(machine.CaptureLease(), incomplete), Is.True);
            Assert.That(machine.Signal(machine.CaptureLease(), LifecycleSignal.BootstrapSucceeded), Is.False);
            Assert.That(machine.SetProcessReceipt(machine.CaptureLease(), Receipt(true)), Is.True);
            Signal(machine, LifecycleSignal.BootstrapSucceeded);
        }


























































    }
}
