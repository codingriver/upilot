// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotBridge
    {
        private const string ServerLifetimeSessionKey = "UPilot.ServerLifetime";
        private object _connectionStateLock;
        private object ConnectionStateLock => LazyInitializer.EnsureInitialized(ref _connectionStateLock);
        private long _helloConnectionEpoch;
        private PendingHello _pendingOwnedHello;
        private PendingHello _pendingAuthenticationHello;
        private PendingHello _identityHello;
        private string _boundServerLifetime;
        private long _lastReceivedHelloEpoch = -1;
        private string _lastReceivedHelloId;
        private UPilotMcpServerManager _lifecycleManager;
        private UPilotMcpServerManager LifecycleManager => _lifecycleManager ?? UPilotMcpServerManager.Instance;

        // 隔离协议应用的外部副作用；正常 Bridge 始终使用真实清理和通知入口。
        internal Func<string, string> ActiveWorkResetOverride;
        internal Action HelloAppliedOverride;

        private sealed class PendingHello
        {
            internal HelloAckMessage Ack;
            internal string SessionId, RequestStack, OperationId;
            internal CancellationToken Token;
            internal ClientWebSocket Socket;
            internal long ConnectionEpoch, EnqueuedTick;
            internal UPilotMcpServerManager.ServiceShutdownSnapshot Shutdown;
            internal bool WaitingLogged, Discarded;
        }

        private bool IsConnectionCycleCurrentLocked(ClientWebSocket socket, long epoch, CancellationToken token) =>
            _started && !token.IsCancellationRequested && epoch == _helloConnectionEpoch && ReferenceEquals(socket, _ws);

        private bool IsConnectionCycleCurrent(ClientWebSocket socket, long epoch, CancellationToken token)
        {
            lock (ConnectionStateLock) return IsConnectionCycleCurrentLocked(socket, epoch, token);
        }

        private bool TryUpdateConnectionCycle(ClientWebSocket socket, long epoch, CancellationToken token,
            Action update, string sessionId = null)
        {
            lock (ConnectionStateLock)
            {
                if (!IsConnectionCycleCurrentLocked(socket, epoch, token) ||
                    (sessionId != null && sessionId != _sessionId)) return false;
                update();
                return true;
            }
        }

        private bool TryPublishConnectionCycle(ClientWebSocket socket, CancellationToken token,
            out long epoch, out string sessionId, out bool wasAuthenticated)
        {
            string operationId;
            long operationGeneration;
            var manager = LifecycleManager;
            lock (ConnectionStateLock)
            {
                epoch = 0; sessionId = _sessionId; wasAuthenticated = false;
                if (!_started || token.IsCancellationRequested || _cts == null || _cts.Token != token) return false;
                epoch = ++_helloConnectionEpoch;
                wasAuthenticated = _isAuthenticated;
                CloseOrdinaryAdmissionLocked();
                _ws = socket;
                _isAuthenticated = false;
                _admissionClosed = true;
                _pendingAuthenticationHello = null;
                ClearMcpServerDisplayState();
                operationId = _transportOperationId;
                operationGeneration = manager.LifecycleSnapshot.Generation;
            }
            // Register the attempt before ConnectAsync: connection refusal/timeout must reach
            // Manager even though SocketConnected has not occurred. Generation rejects stale starts.
            if (manager.TryRegisterBridgeTransportAttempt(operationId, operationGeneration, epoch, sessionId)) return true;
            RetireOwnedConnectionCycle(socket, epoch, operationId, sessionId);
            return false;
        }

        // A cancelled loop owns only its captured socket. It cannot retire a replacement cycle.
        private bool RetireConnectionCycle(ClientWebSocket socket, long epoch) =>
            RetireOwnedConnectionCycle(socket, epoch, _transportOperationId, _sessionId);

        private bool RetireOwnedConnectionCycle(ClientWebSocket socket, long epoch, string operationId, string sessionId)
        {
            bool current, mayClose;
            long currentEpoch;
            lock (ConnectionStateLock)
            {
                current = epoch == _helloConnectionEpoch && ReferenceEquals(socket, _ws);
            }
            if (current) LifecycleManager.ReportBridgeTransportLost(operationId, epoch, sessionId, "transport_retired");
            lock (ConnectionStateLock)
            {
                currentEpoch = _helloConnectionEpoch;
                current = epoch == currentEpoch && ReferenceEquals(socket, _ws);
                mayClose = current || !ReferenceEquals(socket, _ws);
                if (current)
                {
                    CloseOrdinaryAdmissionLocked();
                    _ws = null;
                    _isAuthenticated = false;
                    _admissionClosed = true;
                    _pendingAuthenticationHello = null;
                    ClearMcpServerDisplayState();
                }
            }
            if (mayClose) AbortAndDisposeWebSocket(socket);
            if (!current)
                Logger.Lifecycle("connection_cycle_retirement_dropped", $"connectionEpoch={epoch} currentConnectionEpoch={currentEpoch} reason=connection_cycle_changed");
            return current;
        }

        private void ReceiveHelloResult(string json, BridgeEnvelope envelope, CancellationToken token,
            ClientWebSocket receivingSocket, long receivingEpoch, UPilotMcpServerManager.ServiceShutdownSnapshot receivingShutdown)
        {
            // A session has one hello exchange; duplicate delivery of its request is not a new decision.
            lock (ConnectionStateLock)
            {
                if (!string.IsNullOrEmpty(envelope.id) && _lastReceivedHelloEpoch == receivingEpoch &&
                    _lastReceivedHelloId == envelope.id) return;
                if (IsConnectionCycleCurrentLocked(receivingSocket, receivingEpoch, token) && envelope.sessionId == _sessionId &&
                    !string.IsNullOrEmpty(_readyHelloId) && envelope.id == _readyHelloId)
                {
                    _lastReceivedHelloEpoch = receivingEpoch;
                    _lastReceivedHelloId = envelope.id;
                }
            }
            var hello = new PendingHello
            {
                Ack = JsonUtility.FromJson<HelloAckMessage>(json), SessionId = envelope.sessionId,
                OperationId = _transportOperationId,
                Token = token, Socket = receivingSocket, ConnectionEpoch = receivingEpoch,
                Shutdown = receivingShutdown,
                EnqueuedTick = Stopwatch.GetTimestamp(), RequestStack = Logger.CaptureLifecycleStack(),
            };
            Logger.Lifecycle("hello_received", HelloDetail(hello));
            if (!CanApplyHello(hello, out var reason))
            {
                DiscardHello(hello, reason);
                return;
            }
            // 这里只能关闭准入；认证、生命周期绑定和重新放行统一在主线程生效。
            if (!TryUpdateConnectionCycle(hello.Socket, hello.ConnectionEpoch, hello.Token,
                () =>
                {
                    _admissionClosed = true;
                    var payload = hello.Ack?.payload;
                    _pendingAuthenticationHello = MatchesProjectAndVersion(payload) ? hello : null;
                }, hello.SessionId))
            {
                DiscardHello(hello, "connection_cycle_changed");
                return;
            }
            EnqueueControl(() => ApplyHelloSafely(hello));
            Logger.Lifecycle("hello_enqueued", HelloDetail(hello));
        }

        // Match the Server's existing reload read allowlist. A pending hello never
        // admits a command; original request context and retry budgets stay with the Server.
        private bool IsInfrastructureReadWaitingForHello(string json, BridgeEnvelope command, CancellationToken token,
            ClientWebSocket socket, long epoch)
        {
            if (command.name != "compile.errors.get" && command.name != "resource.editorState" &&
                command.name != "test.status" && command.name != "test.results") return false;
            if (command.name == "test.results")
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(JsonUtility.FromJson<TestResultsMessage>(json)?.payload?.runGuid)) return false;
                }
                catch (ArgumentException) { return false; }
            }
            PendingHello hello;
            lock (ConnectionStateLock)
            {
                hello = _pendingAuthenticationHello;
                if (_isAuthenticated || _resetExecuting || _resettingWork || hello == null || hello.Discarded ||
                    !IsConnectionCycleCurrentLocked(socket, epoch, token) || command.sessionId != _sessionId ||
                    hello.SessionId != command.sessionId || hello.ConnectionEpoch != epoch ||
                    !ReferenceEquals(hello.Socket, socket) || hello.Token != token || hello.Token.IsCancellationRequested) return false;
            }
            if (!CanApplyHello(hello, out _)) return false;
            lock (ConnectionStateLock)
                return ReferenceEquals(_pendingAuthenticationHello, hello) && !hello.Discarded &&
                    !_isAuthenticated && !_resetExecuting && !_resettingWork &&
                    hello.Token == token && !hello.Token.IsCancellationRequested &&
                    IsConnectionCycleCurrentLocked(socket, epoch, token) && command.sessionId == _sessionId;
        }

        private bool CanApplyHello(PendingHello hello, out string reason)
        {
            lock (ConnectionStateLock)
            {
                if (!_started) { reason = "bridge_stopped"; return false; }
                if (hello.OperationId != _transportOperationId) { reason = "service_operation_changed"; return false; }
                if (hello.Token.IsCancellationRequested) { reason = "connection_cancelled"; return false; }
                if (hello.SessionId != _sessionId) { reason = "session_changed"; return false; }
                if (hello.ConnectionEpoch != _helloConnectionEpoch || !ReferenceEquals(hello.Socket, _ws))
                { reason = "connection_cycle_changed"; return false; }
                if (hello.Socket != null && hello.Socket.State != WebSocketState.Open)
                { reason = "socket_not_open"; return false; }
                // Called at receipt and again before main-thread apply: only the exact sent challenge may bind.
                if (string.IsNullOrEmpty(_readyHelloId) || hello.Ack?.id != _readyHelloId)
                { reason = "hello_id_mismatch"; return false; }
            }
            return LifecycleManager.CanApplyHello(hello.Shutdown, out reason);
        }

        // Candidate ACK is observable before authentication; process fields remain diagnostics.
        // Never synthesize this identity from /health, cached status or a previous socket.
        internal bool TryGetServerIdentity(out UPilotServerIdentity identity)
        {
            identity = null;
            lock (ConnectionStateLock)
            {
                var hello = _pendingAuthenticationHello ?? _identityHello;
                if (hello == null || hello.Discarded || hello.Socket?.State != WebSocketState.Open || !CanApplyHello(hello, out _) ||
                    !IsConnectionCycleCurrentLocked(hello.Socket, hello.ConnectionEpoch, hello.Token)) return false;
                var p = hello.Ack?.payload;
                if (!MatchesProjectAndVersion(p)) return false;
                identity = new UPilotServerIdentity {
                    server_pid = p.server_pid, configured_project_path = p.configured_project_path,
                    project_path = p.configured_project_path, server_instance_id = p.server_instance_id,
                    bridge_session_id = hello.SessionId, identity_contract_version = p.identityContractVersion,
                    server_version = p.server_version, protocol_version = p.protocol_version,
                    build_channel = p.build_channel, build_commit = p.build_commit,
                    server_started_at_ms = p.server_started_at_ms, server_entry_path = p.server_entry_path,
                    server_module_root = p.server_module_root, server_install_source = p.server_install_source,
                };
                return true;
            }
        }

        private static string KnownHelloIdentity(string value) => string.IsNullOrEmpty(value) ? "unknown" : value;

        internal static bool MatchesProjectAndVersion(HelloAckPayload payload) =>
            ValidateProjectAndVersion(payload, out _, out _, out _);

        private static bool ValidateProjectAndVersion(HelloAckPayload payload, out string code,
            out string message, out Exception exception)
        {
            exception = null;
            code = "";
            message = "";
            if (payload == null)
            {
                code = "hello_payload_missing";
                message = "Server 未返回 session.hello payload。";
                return false;
            }
            if (!payload.accepted)
            {
                code = string.IsNullOrWhiteSpace(payload.rejectionCode) ? "authentication_rejected" : payload.rejectionCode;
                message = "Bridge 认证被拒绝：" + (string.IsNullOrWhiteSpace(payload.rejectionReason)
                    ? "Server 未返回原因" : payload.rejectionReason);
                return false;
            }
            var bridgeVersion = UPilotServerRuntimeService.BridgeRuntimeVersion?.Trim();
            var serverVersion = payload.server_version?.Trim();
            if (string.IsNullOrEmpty(bridgeVersion) || string.Equals(bridgeVersion, "unknown", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(serverVersion) || string.Equals(serverVersion, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                code = "VERSION_UNKNOWN";
                message = "Bridge 或 Server 的运行版本未知，无法认证。";
                return false;
            }
            if (!string.Equals(bridgeVersion, serverVersion, StringComparison.Ordinal))
            {
                code = "VERSION_MISMATCH";
                message = "Bridge 与 Server 的完整运行版本不一致。";
                return false;
            }
            try
            {
                if (UPilotIdentityPaths.SamePath(payload.configured_project_path?.Trim(), UPilotMcpServerManager.UnityProjectRoot))
                    return true;
                code = "PROJECT_IDENTITY_MISMATCH";
                message = "Server 的规范化工程路径与当前 Bridge 工程不一致。";
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException ||
                ex is System.IO.IOException || ex is System.Security.SecurityException)
            {
                exception = ex;
                code = "PROJECT_PATH_INVALID";
                message = "无法规范化 Server 工程路径。";
            }
            return false;
        }

        private static string HelloAuthenticationDetail(HelloAckPayload payload) =>
            $"bridgeProject={KnownHelloIdentity(UPilotMcpServerManager.UnityProjectRoot)} " +
            $"serverProject={KnownHelloIdentity(payload?.configured_project_path)} " +
            $"bridgeVersion={KnownHelloIdentity(UPilotServerRuntimeService.BridgeRuntimeVersion)} " +
            $"serverVersion={KnownHelloIdentity(payload?.server_version)}";

        private string HelloDetail(PendingHello hello)
        {
            return $"source=hello sessionId={KnownHelloIdentity(hello.SessionId)} currentSessionId={KnownHelloIdentity(_sessionId)} " +
                $"connectionEpoch={hello.ConnectionEpoch} currentConnectionEpoch={Interlocked.Read(ref _helloConnectionEpoch)} " +
                $"helloId={KnownHelloIdentity(hello.Ack?.id)} previousServerLifetime={KnownHelloIdentity(_boundServerLifetime)} " +
                $"incomingServerLifetime={KnownHelloIdentity(hello.Ack?.payload?.serverLifecycleId)} serverInstanceId={KnownHelloIdentity(hello.Ack?.payload?.server_instance_id)} " +
                $"started={_started} tokenCancelled={hello.Token.IsCancellationRequested} " +
                $"queueDelayMs={Logger.LifecycleElapsedMs(hello.EnqueuedTick)} {hello.Shutdown.Detail}";
        }

        private void DiscardHello(PendingHello hello, string reason)
        {
            lock (ConnectionStateLock)
            {
                if (hello.Discarded) return;
                hello.Discarded = true;
                if (ReferenceEquals(_pendingOwnedHello, hello)) _pendingOwnedHello = null;
                if (ReferenceEquals(_pendingAuthenticationHello, hello)) _pendingAuthenticationHello = null;
            }
            Logger.Lifecycle("service_reset_blocked",
                $"reason={reason} {HelloDetail(hello)} current={LifecycleManager.CaptureServiceShutdown().Detail}",
                hello.RequestStack, captureExecutionStack: true);
            // A current socket carrying a superseded operation must reconnect, never remain half-authenticated.
            try { hello.Socket?.Abort(); } catch { }
        }

        private void DiscardPendingHello(string reason)
        {
            var hello = _pendingOwnedHello;
            if (hello != null) DiscardHello(hello, reason);
        }

        private void ApplyPendingOwnedHello()
        {
            var hello = _pendingOwnedHello;
            if (hello != null) ApplyHelloSafely(hello);
        }

        private void ApplyHelloSafely(PendingHello hello)
        {
            try { ApplyHello(hello); }
            catch (Exception ex)
            {
                lock (ConnectionStateLock)
                {
                    hello.Discarded = true;
                    if (ReferenceEquals(_pendingOwnedHello, hello)) _pendingOwnedHello = null;
                    if (ReferenceEquals(_pendingAuthenticationHello, hello)) _pendingAuthenticationHello = null;
                }
                TryUpdateConnectionCycle(hello.Socket, hello.ConnectionEpoch, hello.Token, () =>
                {
                    _isAuthenticated = false;
                    _admissionClosed = true;
                    _authenticationErrorCode = "hello_apply_failed";
                    _authenticationError = ex.Message;
                    _authenticationFailureAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }, hello.SessionId);
                Logger.ReportFailure("BRIDGE", $"hello_apply_failed {HelloAuthenticationDetail(hello.Ack?.payload)} {HelloDetail(hello)}", ex,
                    scope: "hello|" + hello.SessionId);
                LifecycleManager.ReportBridgeAuthenticationRejected(hello.OperationId, hello.ConnectionEpoch,
                    hello.SessionId, "hello_apply_failed", ex.Message);
                try { hello.Socket?.Abort(); } catch { }
            }
        }

        private void ApplyHello(PendingHello hello)
        {
            if (hello.Discarded) return;
            if (!CanApplyHello(hello, out var reason))
            {
                DiscardHello(hello, reason);
                return;
            }
            var payload = hello.Ack?.payload;
            if (!ValidateProjectAndVersion(payload, out var code, out var message, out var exception))
            {
                RejectHello(hello, code, message, exception);
                return;
            }
            if (!LifecycleManager.CanAuthenticateServerHello(payload))
            {
                if (!TryUpdateConnectionCycle(hello.Socket, hello.ConnectionEpoch, hello.Token,
                    () => _pendingOwnedHello = hello, hello.SessionId))
                    DiscardHello(hello, "connection_cycle_changed");
                return;
            }
            if (!LifecycleManager.TryAcceptServerLifetime(payload, _transportOperationId,
                    hello.ConnectionEpoch, hello.SessionId))
            {
                DiscardHello(hello, "server_lifetime_not_accepted");
                return;
            }
            var serverLifetime = payload.serverLifecycleId ?? "";
            // Lifecycle and activity-reset ownership have already been decided by Manager.
            // Cleanup callbacks can synchronously reenter shutdown; never reopen a superseded operation.
            if (!CanApplyHello(hello, out reason))
            {
                DiscardHello(hello, reason);
                return;
            }
            if (!TryUpdateConnectionCycle(hello.Socket, hello.ConnectionEpoch, hello.Token, () =>
            {
                _boundServerLifetime = serverLifetime;
                _serverIdentityContractVersion = payload.identityContractVersion;
                _mcpLabelFromServer = payload.mcpLabel ?? "";
                _mcpHostFromServer = payload.mcpHost ?? "";
                _mcpPortFromServer = payload.mcpPort;
                _mcpWorkspacePathFromServer = payload.mcpWorkingDirectory ?? "";
                _authenticationErrorCode = ""; _authenticationError = ""; _authenticationFailureAtUtcMs = 0;
                _resettingWork = false; _admissionClosed = true; _isAuthenticated = true;
                _readyServerInstanceId = payload.server_instance_id;
                _initializingHello = hello;
                _identityHello = hello;
                _lastAuthenticatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (ReferenceEquals(_pendingOwnedHello, hello)) _pendingOwnedHello = null;
                if (ReferenceEquals(_pendingAuthenticationHello, hello)) _pendingAuthenticationHello = null;
            }, hello.SessionId))
            {
                DiscardHello(hello, "connection_cycle_changed");
                return;
            }
            Logger.Lifecycle("hello_applied", $"decision=manager_accepted {HelloDetail(hello)}");
            if (HelloAppliedOverride != null) { HelloAppliedOverride(); return; }
            // First data is requested by the Server after this frame has refreshed the Editor observation.
        }

        private void RejectHello(PendingHello hello, string code, string message, Exception exception = null)
        {
            message += " " + HelloAuthenticationDetail(hello.Ack?.payload);
            if (!TryUpdateConnectionCycle(hello.Socket, hello.ConnectionEpoch, hello.Token, () =>
            {
                if (ReferenceEquals(_pendingOwnedHello, hello)) _pendingOwnedHello = null;
                if (ReferenceEquals(_pendingAuthenticationHello, hello)) _pendingAuthenticationHello = null;
                _isAuthenticated = false;
                _authenticationErrorCode = code; _authenticationError = message;
                _authenticationFailureAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }, hello.SessionId))
            {
                DiscardHello(hello, "connection_cycle_changed");
                return;
            }
            Logger.ReportFailure("BRIDGE", $"hello_rejected reason={code} sessionId={hello.SessionId} {message}",
                exception, scope: "hello|" + hello.SessionId);
            LifecycleManager.ReportBridgeAuthenticationRejected(hello.OperationId, hello.ConnectionEpoch,
                hello.SessionId, code, message);
            try { hello.Socket?.Abort(); } catch { }
        }
    }
}
