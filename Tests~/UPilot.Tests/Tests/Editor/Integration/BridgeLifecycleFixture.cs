// SPDX-License-Identifier: MIT
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Serialization;
using CodingRiver.UPilot.Lifecycle;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    // Real lifecycle core and Manager admission. Only time and OS effect results are fixtures.
    internal sealed class BridgeLifecycleFixture : IDisposable
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        internal readonly UPilotMcpServerManager Manager;
        internal readonly ServiceLifecycleMachine Machine;
        private readonly Process _process;
        internal int ServerProcessId => _process.Id;
        internal long Now = 1000;
        internal string OperationId => Machine.Snapshot().Operation.Id;

        internal BridgeLifecycleFixture(UPilotBridge bridge, string session, long epoch,
            string serverInstance, int serverPid = 0, bool authenticated = true, bool launchedSource = false)
        {
            Manager = (UPilotMcpServerManager)FormatterServices.GetUninitializedObject(typeof(UPilotMcpServerManager));
            Machine = new ServiceLifecycleMachine(() => Now, "isolated-editor", UPilotProjectConfig.ProjectRoot,
                serviceLifetime: UPilotServiceLifetime.Id, deferNotifications: true);
            Machine.Restore(null);
            Set(Manager, "_machine", Machine);
            Set(Manager, "_lifecycleIngress", new object());
            Set(Manager, "_subscriptionGate", new object());
            Set(Manager, "_operationUtc", new ConcurrentDictionary<string, long>());
            Set(Manager, "_completedOperations", new ConcurrentDictionary<string, ServiceOperationSnapshot>());
            Set(Manager, "_completionCallbacks", new Dictionary<string, Action>());
            Machine.Changed += (Action<LifecycleChanged>)Delegate.CreateDelegate(typeof(Action<LifecycleChanged>),
                Manager, typeof(UPilotMcpServerManager).GetMethod("QueueLifecycleChange", Private));
            Set(Manager, "_clockMono", Now);
            Set(Manager, "_clockUtc", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Set(Manager, "_initialServiceRecoveryCompleted", true);
            Set(Manager, "_serverLifetime", (string)typeof(UPilotBridge).GetField("_boundServerLifetime", Private).GetValue(bridge) ?? "");
            _process = serverPid > 0 ? Process.GetProcessById(serverPid) : Process.GetCurrentProcess();
            var processCreatedAt = _process.StartTime.ToUniversalTime().Ticks;
            Set(Manager, "_trackedProcess", _process);
            Set(Manager, "_trackedProcessId", _process.Id);
            Set(Manager, "_trackedProcessCreatedAtTicks", processCreatedAt);
            Manager.ConnectionBridgeOverride = bridge;
            Manager.PersistLifecycleOverride = _ => { };
            var admitted = Machine.Admit(new LifecycleRequest {
                RequestId = Guid.NewGuid().ToString("N"), Scope = UPilotProjectConfig.ProjectRoot,
                Kind = launchedSource ? LifecycleOperationKind.Start : LifecycleOperationKind.Attach,
                Origin = LifecycleOrigin.User, TimeoutMs = 60000,
            });
            Assert.That(admitted.Kind, Is.EqualTo(LifecycleAdmissionKind.Accepted));
            if (launchedSource)
            {
                Set(Manager, "_frozenSpec", new ServerLaunchSpec { sourceRuntime = true });
                Signal(LifecycleSignal.PreparedForLaunch);
                Assert.That(Machine.TryMarkDispatched(Machine.CaptureLease(), LifecycleAction.Launch), Is.True);
                Signal(LifecycleSignal.LaunchCompleted);
            }
            else Signal(LifecycleSignal.PreparedForAttach);
            Set(bridge, "_lifecycleManager", Manager);
            Set(bridge, "_transportOperationId", OperationId);
            Assert.That(Manager.TryRegisterBridgeTransportAttempt(OperationId, Machine.Snapshot().Generation, epoch, session), Is.True);
            Manager.ReportBridgeTransportStarted(OperationId, epoch, session);
            Assert.That(Machine.Snapshot().State, Is.EqualTo(LifecycleState.Authenticating));
            Assert.That(Machine.SetProcessReceipt(Machine.CaptureLease(), new LifecycleProcessReceipt {
                ProcessId = _process.Id, ProcessCreatedAtTicks = processCreatedAt, ServerInstanceId = serverInstance,
                ConnectionId = session,
            }), Is.True);
            if (authenticated) Signal(LifecycleSignal.AuthenticationSucceeded);
            // Bootstrap ACK retains the authenticated project/version and current receipt context.
            var helloType = typeof(UPilotBridge).GetNestedType("PendingHello", BindingFlags.NonPublic);
            var hello = Activator.CreateInstance(helloType, true);
            helloType.GetField("Ack", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .SetValue(hello, new HelloAckMessage { payload = new HelloAckPayload {
                    accepted = true, configured_project_path = UPilotProjectConfig.ProjectRoot,
                    server_version = UPilotServerRuntimeService.BridgeRuntimeVersion, server_pid = _process.Id,
                    server_instance_id = serverInstance,
                } });
            Set(bridge, "_identityHello", hello);
        }

        internal void Signal(LifecycleSignal signal) =>
            Assert.That(Machine.Signal(Machine.CaptureLease(), signal), Is.True, signal.ToString());

        internal void BeginStop(string request = "fixture-stop")
        {
            var admission = Machine.Admit(new LifecycleRequest {
                RequestId = request, Scope = UPilotProjectConfig.ProjectRoot, Kind = LifecycleOperationKind.Stop,
                Origin = LifecycleOrigin.User, TimeoutMs = 60000,
            });
            Assert.That(admission.Kind, Is.EqualTo(LifecycleAdmissionKind.Accepted));
            Signal(LifecycleSignal.PreparedForStop);
        }

        internal void CompleteStop()
        {
            Assert.That(Machine.TryMarkDispatched(Machine.CaptureLease(), LifecycleAction.Stop), Is.True);
            Signal(LifecycleSignal.StopCompleted);
        }

        internal void Expire()
        {
            Now = Machine.Snapshot().Operation.DeadlineMs;
            Machine.Tick(Machine.CaptureLease());
        }

        public void Dispose() => _process.Dispose();

        internal static void DisposeCurrent(UPilotBridge bridge)
        {
            if (bridge == null) return;
            var manager = (UPilotMcpServerManager)typeof(UPilotBridge).GetField("_lifecycleManager", Private).GetValue(bridge);
            if (manager != null) ((Process)typeof(UPilotMcpServerManager).GetField("_trackedProcess", Private).GetValue(manager))?.Dispose();
        }

        internal static void Set(object target, string name, object value) =>
            target.GetType().GetField(name, Private).SetValue(target, value);
    }
}
