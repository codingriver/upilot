// SPDX-License-Identifier: MIT
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;
using UnityEditor;

namespace CodingRiver.UPilot.Tests
{
    // Real lifecycle policy with a deterministic clock; the fixture never pumps OS effects.
    public abstract class ServiceOperationTestContext
    {
        protected UPilotMcpServerManager Manager;
        protected ServiceLifecycleMachine Machine;
        protected UPilotBridge Bridge;
        protected long MonoNow;
        protected static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private protected ServiceOperationSnapshot Operation => Manager.CurrentServiceOperation;
        protected static readonly BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly Dictionary<string, string> _saved = new Dictionary<string, string>();
        private const string Missing = "missing-lifecycle-fixture";

        protected static void Set(object target, string field, object value)
        {
            var member = target.GetType().GetField(field, Fields);
            Assert.That(member, Is.Not.Null, "Fixture field is absent: " + field);
            member.SetValue(target, value);
        }
        protected static T Get<T>(object target, string field) => (T)target.GetType().GetField(field, Fields).GetValue(target);
        protected static object Call(object target, string method, params object[] arguments)
        {
            try { return target.GetType().GetMethod(method, Fields).Invoke(target, arguments); }
            catch (TargetInvocationException error) when (error.InnerException != null)
            { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
        }

        [SetUp]
        public void SetUpOwner()
        {
            foreach (var key in new[] { "UPilot.ServerLaunchIdentity.v1", "UPilot.ServerRecovery.Existing.v1" })
            { _saved[key] = SessionState.GetString(key, Missing); SessionState.EraseString(key); }
            MonoNow = 1000;
            Manager = (UPilotMcpServerManager)FormatterServices.GetUninitializedObject(typeof(UPilotMcpServerManager));
            Set(Manager, "_statusLock", new object());
            Set(Manager, "_lifecycleIngress", new object());
            Set(Manager, "_subscriptionGate", new object());
            Set(Manager, "_completedOperations", new ConcurrentDictionary<string, ServiceOperationSnapshot>());
            Set(Manager, "_operationUtc", new ConcurrentDictionary<string, long>());
            Set(Manager, "_completionCallbacks", new Dictionary<string, Action>());
            Set(Manager, "_initialServiceRecoveryCompleted", true);
            Set(Manager, "_statusGeneration", 13);
            Set(Manager, "_autoStart", false);
            Set(Manager, "_healthCheckIntervalSeconds", 600);
            Set(Manager, "_clockMono", MonoNow);
            Set(Manager, "_clockUtc", Now);
            Set(Manager, "_transportOperationId", "");
            Set(Manager, "_transportSessionId", "");
            Set(Manager, "_serverLifetime", "");
            Manager.PersistLifecycleOverride = _ => { };
            Bridge = (UPilotBridge)FormatterServices.GetUninitializedObject(typeof(UPilotBridge));
            Set(Bridge, "_lifecycleManager", Manager);
            Manager.ConnectionBridgeOverride = Bridge;
            var entry = Path.Combine(UPilotProjectConfig.ProjectRoot, "owner-fixture.exe");
            Manager.EndpointOverride = new UPilotMcpServerManager.ServerStopScope(UPilotProjectConfig.ProjectRoot, entry, entry, 18011, 18765);
            Set(Manager, "_frozenSpec", new ServerLaunchSpec { projectPath = UPilotProjectConfig.ProjectRoot,
                executablePath = entry, expectedEntry = entry, httpPort = 18011, wsPort = 18765,
                serviceExecutablePaths = new[] { entry }, environmentKeys = Array.Empty<string>(), environmentValues = Array.Empty<string>() });
            ResetMachine();
        }

        protected void ResetMachine(LifecycleOperationKind? kind = LifecycleOperationKind.Attach, long timeoutMs = 60000)
        {
            Machine = new ServiceLifecycleMachine(() => MonoNow, "fixture-editor", UPilotProjectConfig.ProjectRoot,
                60000, UPilotServiceLifetime.Id, deferNotifications: true);
            Machine.Restore(null);
            Set(Manager, "_machine", Machine);
            if (kind.HasValue) Admit(kind.Value, timeoutMs: timeoutMs);
        }

        protected LifecycleAdmission Admit(LifecycleOperationKind kind, string id = null, long timeoutMs = 60000, bool hard = false) =>
            Machine.Admit(new LifecycleRequest { RequestId = id ?? Guid.NewGuid().ToString("N"), Scope = UPilotProjectConfig.ProjectRoot,
                Kind = kind, Origin = LifecycleOrigin.User, TimeoutMs = timeoutMs, HardRestart = hard });

        protected void Signal(LifecycleSignal signal) => Assert.That(Machine.Signal(Machine.CaptureLease(), signal), Is.True, signal.ToString());

        protected void MakeReady(int processId = 42, string instanceId = "owner-server", string sessionId = "owner-session")
        {
            Signal(LifecycleSignal.PreparedForAttach);
            Signal(LifecycleSignal.SocketConnected);
            Signal(LifecycleSignal.AuthenticationSucceeded);
            Assert.That(Machine.SetProcessReceipt(Machine.CaptureLease(), new LifecycleProcessReceipt {
                ProcessId = processId, ProcessCreatedAtTicks = 1234, ServerInstanceId = instanceId,
                ConnectionId = sessionId, BootstrapVerified = true }), Is.True);
            Signal(LifecycleSignal.BootstrapSucceeded);
            Set(Manager, "_transportOperationId", Machine.Snapshot().Operation.Id);
            Set(Manager, "_transportEpoch", 1L);
            Set(Manager, "_transportSessionId", sessionId);
        }

        [TearDown]
        public void TearDownOwner()
        {
            foreach (var item in _saved)
                if (item.Value == Missing) SessionState.EraseString(item.Key); else SessionState.SetString(item.Key, item.Value);
            _saved.Clear();
        }
    }
}
