// SPDX-License-Identifier: MIT
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Reflection;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    internal static class UPilotLifecycleManagerTestHelper
    {
        private const string AbortReceiptPrefix = "UPilot.Tests.BridgeAbortReceipt.v1.";
        private const string AbortAcceptanceProject = "D:/upilot/Tests~/UPilotTest";

        [Serializable]
        private sealed class AbortExpectedIdentity
        {
            public string projectPath, serverInstanceId, serverLifecycleId, bridgeSessionId;
            public string managerOperationId, managerServiceLifetime, editorSessionId;
            public int unityProcessId, serverProcessId;
            public long unityProcessCreatedAt, serverProcessCreatedAtTicks, connectionEpoch;
        }

        [Serializable]
        private sealed class AbortReceipt
        {
            public int schemaVersion = 1;
            public string nonce, status;
            public AbortExpectedIdentity expected;
            public long dispatchIntentAtUtcMs, endedAtUtcMs;
            public int abortCallCount;
            public bool abortReturned;
            public string socketType, socketStateBefore, socketStateAfter;
            public string exceptionType, exceptionMessage, exceptionStackTrace;
        }

        // Explicit test-only fault injection. It owns no recovery, retry, reconnect or restart.
        // A lost MCP response is observed through ReadAbortReceipt with the original nonce.
        internal static string AbortCurrentBridgeOnce(string nonce, string expectedIdentityJson)
        {
            AbortReceipt receipt = null;
            bool intentPersisted = false;
            ClientWebSocket socket = null;
            try
            {
                RequireAbortProjectAndNonce(nonce);
                if (string.IsNullOrEmpty(expectedIdentityJson) || expectedIdentityJson.Length > 8192)
                    throw new ArgumentException("A bounded exact expected identity is required.", nameof(expectedIdentityJson));
                if (SessionState.GetString(AbortReceiptPrefix + nonce, "").Length != 0)
                    throw new InvalidOperationException("This nonce was already consumed; only ReadAbortReceipt is permitted.");
                var expected = JsonUtility.FromJson<AbortExpectedIdentity>(expectedIdentityJson);
                if (expected == null || !SameAbortPath(expected.projectPath, AbortAcceptanceProject) ||
                    expected.unityProcessId <= 0 || expected.unityProcessCreatedAt <= 0 || expected.serverProcessId <= 0 ||
                    expected.serverProcessCreatedAtTicks <= 0 || expected.connectionEpoch <= 0 ||
                    string.IsNullOrEmpty(expected.serverInstanceId) || string.IsNullOrEmpty(expected.serverLifecycleId) ||
                    string.IsNullOrEmpty(expected.bridgeSessionId) || string.IsNullOrEmpty(expected.managerOperationId) ||
                    string.IsNullOrEmpty(expected.managerServiceLifetime) || string.IsNullOrEmpty(expected.editorSessionId))
                    throw new ArgumentException("Expected project/process/connection/operation/lifetime identity is incomplete.");
                RequireCurrentUnityProcessIdentity(expected.unityProcessId, expected.unityProcessCreatedAt);
                using (var server = System.Diagnostics.Process.GetProcessById(expected.serverProcessId))
                    if (server.HasExited || server.StartTime.ToUniversalTime().Ticks != expected.serverProcessCreatedAtTicks)
                        throw new InvalidOperationException("The expected Server process identity is not current.");

                var bridge = UPilotBridge.Instance;
                var manager = UPilotMcpServerManager.Instance;
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var gate = typeof(UPilotBridge).GetProperty("ConnectionStateLock", flags)?.GetValue(bridge);
                var socketField = typeof(UPilotBridge).GetField("_ws", flags);
                if (gate == null || socketField == null)
                    throw new InvalidOperationException("The inspected Bridge socket/connection-lock members are unavailable.");
                lock (gate)
                {
                    // The same lock used by Bridge captures one exact socket, not a future replacement.
                    var snapshot = manager.LifecycleSnapshot;
                    var operation = snapshot.Operation;
                    var process = operation?.Process;
                    if (!snapshot.IsReady || snapshot.EditorSessionId != expected.editorSessionId ||
                        snapshot.ServiceLifetime != expected.managerServiceLifetime || UPilotServiceLifetime.Id != expected.managerServiceLifetime ||
                        !SameAbortPath(snapshot.Scope, expected.projectPath) || operation?.Id != expected.managerOperationId ||
                        process == null || !process.BootstrapVerified || process.ProcessId != expected.serverProcessId ||
                        process.ProcessCreatedAtTicks != expected.serverProcessCreatedAtTicks ||
                        process.ServerInstanceId != expected.serverInstanceId || process.ConnectionId != expected.bridgeSessionId)
                        throw new InvalidOperationException("The expected Manager Ready operation/process/lifetime is no longer current.");
                    if (!bridge.TryGetBootstrapReceipt(expected.bridgeSessionId, expected.serverInstanceId, out var bootstrap) ||
                        bootstrap.ConnectionEpoch != expected.connectionEpoch || bootstrap.ServerLifecycleId != expected.serverLifecycleId ||
                        bootstrap.ProcessId != expected.unityProcessId || bootstrap.ProcessCreatedAt != expected.unityProcessCreatedAt ||
                        bootstrap.ServerProcessId != expected.serverProcessId || !SameAbortPath(bootstrap.ProjectPath, expected.projectPath) ||
                        !manager.IsBridgeAdmissionOpen(expected.managerOperationId, expected.connectionEpoch, expected.bridgeSessionId))
                        throw new InvalidOperationException("The expected authenticated bootstrap/admission receipt is not current.");
                    socket = socketField.GetValue(bridge) as ClientWebSocket;
                    if (socket == null || socket.State != WebSocketState.Open)
                        throw new InvalidOperationException("The captured Bridge ClientWebSocket is not Open.");
                    // Recheck consumption while holding the connection lock. Intent survives Reload;
                    // a crash after this write consumes the nonce without claiming Abort completed.
                    if (SessionState.GetString(AbortReceiptPrefix + nonce, "").Length != 0)
                        throw new InvalidOperationException("This nonce was already consumed; only ReadAbortReceipt is permitted.");
                    receipt = new AbortReceipt { nonce = nonce, expected = expected, status = "dispatch_intent",
                        dispatchIntentAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        socketType = socket.GetType().FullName, socketStateBefore = socket.State.ToString() };
                    WriteAbortReceipt(receipt);
                    intentPersisted = true;
                }
                // Follow Bridge's existing discipline: never hold its connection lock across Abort.
                // A concurrent replacement cannot redirect this call; it targets the captured socket.
                receipt.abortCallCount = 1;
                socket.Abort();
                receipt.abortReturned = true;
                receipt.socketStateAfter = socket.State.ToString();
                if (socket.State == WebSocketState.Open)
                    throw new InvalidOperationException("Abort returned while the captured socket remained Open.");
                receipt.status = "completed";
                receipt.endedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                WriteAbortReceipt(receipt);
                return JsonUtility.ToJson(receipt);
            }
            catch (Exception error)
            {
                if (intentPersisted && receipt != null)
                {
                    receipt.status = "failed";
                    receipt.endedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    receipt.exceptionType = error.GetType().FullName;
                    receipt.exceptionMessage = error.Message;
                    receipt.exceptionStackTrace = error.ToString();
                    try { if (socket != null) receipt.socketStateAfter = socket.State.ToString(); }
                    catch (Exception observationError) { Debug.LogException(observationError); }
                    try { WriteAbortReceipt(receipt); }
                    catch (Exception persistenceError) { Debug.LogException(persistenceError); }
                }
                Debug.LogError("UPilot one-shot Bridge Abort failed; nonce=" + nonce +
                    " operation=" + receipt?.expected?.managerOperationId + "; the injection must not be replayed.");
                Debug.LogException(error);
                throw;
            }
        }

        // Published Unity/Bootstrap processCreatedAt is FILETIME; Server receipts keep .NET ticks.
        internal static void RequireCurrentUnityProcessIdentity(int expectedProcessId, long expectedCreatedAtFileTime)
        {
            using (var editor = System.Diagnostics.Process.GetCurrentProcess())
                if (editor.Id != expectedProcessId || editor.StartTime.ToUniversalTime().ToFileTimeUtc() != expectedCreatedAtFileTime)
                    throw new InvalidOperationException("The expected Unity process identity is not current.");
        }

        internal static string ReadAbortReceipt(string nonce)
        {
            RequireAbortProjectAndNonce(nonce);
            return SessionState.GetString(AbortReceiptPrefix + nonce, "");
        }

        private static void WriteAbortReceipt(AbortReceipt receipt)
        {
            var json = JsonUtility.ToJson(receipt);
            var key = AbortReceiptPrefix + receipt.nonce;
            SessionState.SetString(key, json);
            if (!string.Equals(SessionState.GetString(key, ""), json, StringComparison.Ordinal))
                throw new InvalidOperationException("The original Abort receipt could not be persisted and verified.");
        }

        private static void RequireAbortProjectAndNonce(string nonce)
        {
            if (!Guid.TryParseExact(nonce, "N", out var parsed) || parsed.ToString("N") != nonce)
                throw new ArgumentException("Abort receipt nonce must be a canonical lowercase GUID without separators.", nameof(nonce));
            if (!SameAbortPath(UPilotProjectConfig.ProjectRoot, AbortAcceptanceProject) ||
                !SameAbortPath(Path.GetDirectoryName(Application.dataPath), AbortAcceptanceProject))
                throw new InvalidOperationException("Bridge Abort acceptance is restricted to D:/upilot/Tests~/UPilotTest.");
        }

        private static bool SameAbortPath(string left, string right) => !string.IsNullOrWhiteSpace(left) &&
            !string.IsNullOrWhiteSpace(right) && string.Equals(Path.GetFullPath(left).TrimEnd('/', '\\'),
                Path.GetFullPath(right).TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase);

        internal static ServiceLifecycleMachine Attach(UPilotMcpServerManager manager, bool ready = true)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Set(manager, "_statusLock", new object());
            Set(manager, "_lifecycleIngress", new object());
            Set(manager, "_subscriptionGate", new object());
            Set(manager, "_completedOperations", new ConcurrentDictionary<string, ServiceOperationSnapshot>());
            Set(manager, "_operationUtc", new ConcurrentDictionary<string, long>());
            Set(manager, "_completionCallbacks", new Dictionary<string, Action>());
            Set(manager, "_initialServiceRecoveryCompleted", true);
            Set(manager, "_clockMono", now);
            Set(manager, "_clockUtc", now);
            Set(manager, "_serverLifetime", "");
            Set(manager, "_transportOperationId", "");
            Set(manager, "_transportSessionId", "");
            manager.PersistLifecycleOverride = _ => { };
            var machine = new ServiceLifecycleMachine(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                "diagnostic-fixture", UPilotProjectConfig.ProjectRoot, 60000, UPilotServiceLifetime.Id, deferNotifications: true);
            machine.Restore(null);
            machine.Admit(new LifecycleRequest { RequestId = Guid.NewGuid().ToString("N"), Scope = UPilotProjectConfig.ProjectRoot,
                Kind = LifecycleOperationKind.Attach, Origin = LifecycleOrigin.User, TimeoutMs = 60000 });
            Set(manager, "_machine", machine);
            if (ready)
            {
                machine.Signal(machine.CaptureLease(), LifecycleSignal.PreparedForAttach);
                machine.Signal(machine.CaptureLease(), LifecycleSignal.SocketConnected);
                machine.Signal(machine.CaptureLease(), LifecycleSignal.AuthenticationSucceeded);
                machine.SetProcessReceipt(machine.CaptureLease(), new LifecycleProcessReceipt {
                    ProcessId = 42, ProcessCreatedAtTicks = 1234, ServerInstanceId = "diagnostic-fixture",
                    ConnectionId = "fixture-session", BootstrapVerified = true });
                machine.Signal(machine.CaptureLease(), LifecycleSignal.BootstrapSucceeded);
                Set(manager, "_transportOperationId", machine.Snapshot().Operation.Id);
                Set(manager, "_transportEpoch", 1L);
                Set(manager, "_transportSessionId", "fixture-session");
            }
            return machine;
        }

        internal static ServiceLifecycleMachine Core(UPilotMcpServerManager manager) =>
            (ServiceLifecycleMachine)typeof(UPilotMcpServerManager).GetField("_machine", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(manager);

        private static void Set(UPilotMcpServerManager manager, string field, object value) =>
            typeof(UPilotMcpServerManager).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(manager, value);
    }
}
