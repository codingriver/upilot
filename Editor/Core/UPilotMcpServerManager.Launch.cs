// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        private ServerLaunchState _launchState;
        private Process _launcherProcess;
        private ServerLaunchOutput _launcherOutput;
        private int _stoppingHttpPort, _stoppingWsPort;
        internal Func<BridgeStatus> StartupBridgeStatusOverride;
        internal ServerLaunchState LaunchIdentity => _launchState?.Snapshot();
        internal ServerLaunchSpec LaunchSpec => _frozenSpec?.Snapshot();
        internal bool HasPendingLaunchVerification => CurrentServiceOperation?.Active == true;

        internal async Task<McpServerStatus> WaitForVerifiedStartupAsync(string expectedServerVersion,
            long deadlineUtcMs = 0, CancellationToken cancellationToken = default, string operationId = null)
        {
            var id = operationId ?? CurrentServiceOperation?.id;
            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("没有可观察的服务操作。");
            var accepted = _machine.Snapshot().Operation;
            if (accepted?.Id != id) throw new InvalidOperationException("原启动操作已被替代；未观察新操作。");
            var deadline = accepted.DeadlineMs;
            if (deadlineUtcMs > 0) deadline = Math.Min(deadline, LifecycleNow + Math.Max(0, deadlineUtcMs - StopNow));
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_machine.Snapshot().Operation?.Id != id)
                    throw new InvalidOperationException("原启动操作已被替代；未观察新操作。");
                var operation = FindServiceOperation(id);
                if (operation == null) throw new InvalidOperationException("原操作记录缺失；未重新启动。");
                if (!operation.Active)
                {
                    if (operation.status != "succeeded") throw new InvalidOperationException(operation.error);
                    var status = GetStatus();
                    var snapshot = _machine.Snapshot();
                    var process = snapshot.Operation?.Process;
                    var bridge = StartupBridgeStatusOverride?.Invoke() ?? ConnectionBridge.GetStatus();
                    var matched = snapshot.IsReady && snapshot.Operation.Id == id && process != null && process.BootstrapVerified &&
                        status.StatusQueryCompleted && status.LastSuccessfulStatusAtUtcMs > 0 && status.StatusGeneration == _statusGeneration &&
                        status.IdentityAvailable && SameProjectPath(status.Identity?.configured_project_path, CurrentProjectRoot) &&
                        status.Identity.bridge_session_id == process.ConnectionId && bridge.SessionId == process.ConnectionId &&
                        bridge.IsWsOpen && bridge.IsAuthenticated && bridge.IsStateSynchronized;
                    if (matched)
                    {
                        if (!string.IsNullOrWhiteSpace(expectedServerVersion) &&
                            !string.Equals(status.ServerVersion?.Trim(), expectedServerVersion.Trim(), StringComparison.Ordinal))
                            throw new InvalidOperationException("服务已就绪，但与明确指定的目标版本不一致。");
                        // A committed success remains observable after its initialization deadline.
                        // The deadline still bounds any further wait for the original operation or receipt.
                        return status;
                    }
                }
                if (LifecycleNow >= deadline) throw new TimeoutException("原操作或本次观察的期限已到；未续期。");
                await Task.Delay(50, cancellationToken);
            }
        }
        internal Task VerifyReadOnlyRoundTripAsync(McpServerStatus status, string bridgeSessionId, long deadlineUtcMs = 0,
            CancellationToken token = default, bool useRemainingRoundBudget = false)
        {
            token.ThrowIfCancellationRequested();
            var snapshot = _machine?.Snapshot();
            if (snapshot?.IsReady != true || snapshot.Operation.Process?.BootstrapVerified != true ||
                snapshot.Operation.Process.ConnectionId != bridgeSessionId || status.Identity?.bridge_session_id != bridgeSessionId ||
                !SameProjectPath(status.Identity?.configured_project_path, CurrentProjectRoot))
                throw new InvalidOperationException("当前操作尚无匹配的认证与 bootstrap 回执。");
            return Task.CompletedTask;
        }
        internal void VerifyBootstrapReceipt(McpServerStatus status, string bridgeSessionId, long deadlineUtcMs,
            CancellationToken token = default) => VerifyReadOnlyRoundTripAsync(status, bridgeSessionId, deadlineUtcMs, token).GetAwaiter().GetResult();
    }
}
