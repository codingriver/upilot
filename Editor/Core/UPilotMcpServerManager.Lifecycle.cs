// SPDX-License-Identifier: MIT
using System;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        private long _lifecycleGeneration => _machine?.Snapshot().Generation ?? 0;
        private CancellationTokenSource _lifecycleQueryCancellation;
        private bool OrdinaryStatusAllowed => _machine?.IsReady == true;
        internal long GetReadyRecoveryDeadlineUtcMs() => CurrentServiceOperation?.deadline ?? 0;
        internal int GetReadyBudgetRemainingMs() => (int)Math.Min(int.MaxValue, _machine?.RemainingMs ?? 0);
        internal int GetReadyBudgetRemainingMs(string operationId) =>
            _machine?.Snapshot().Operation?.Id == operationId ? GetReadyBudgetRemainingMs() : 0;
        internal sealed class LifecycleProbeDeferredException : OperationCanceledException { }
        private bool TryGetDeferredLifecycleStatus(out McpServerStatus status)
        {
            status = GetStatus(); return !OrdinaryStatusAllowed;
        }
        internal async Task<System.Net.Http.HttpResponseMessage> SendLifecycleStatusAsync(
            System.Net.Http.HttpClient client, string url, long deadlineUtcMs, CancellationToken token = default,
            int requestTimeoutMs = 2000, long expectedGeneration = -1, bool ownerProbe = false)
        {
            var generation = _lifecycleGeneration;
            if (!OrdinaryStatusAllowed || (expectedGeneration >= 0 && expectedGeneration != generation))
                throw new LifecycleProbeDeferredException();
            var response = await SendBoundedStatusAsync(client, url, deadlineUtcMs, token, requestTimeoutMs);
            if (!OrdinaryStatusAllowed || generation != _lifecycleGeneration)
            { response.Dispose(); throw new LifecycleProbeDeferredException(); }
            return response;
        }
        internal async Task<McpServerStatus> GetRepairPreflightStatusAsync(long deadlineUtcMs = 0,
            CancellationToken token = default, Func<int, bool> portAvailable = null,
            Func<long, CancellationToken, Task<McpServerStatus>> ownershipProbe = null)
        {
            var budget = MonotonicProbeBudget.FromUtcDeadline(deadlineUtcMs, 8000);
            token.ThrowIfCancellationRequested();
            var startGeneration = _startAttemptGeneration;
            var restartGeneration = _restartGeneration;
            var lifecycleGeneration = _lifecycleGeneration;
            var httpPort = HttpPort;
            var wsPort = WsPort;
            void CheckCurrent()
            {
                token.ThrowIfCancellationRequested();
                budget.ThrowIfExpired("Repair preflight exceeded its original deadline.");
                if (startGeneration != _startAttemptGeneration || restartGeneration != _restartGeneration ||
                    lifecycleGeneration != _lifecycleGeneration || httpPort != HttpPort || wsPort != WsPort)
                    throw new LifecycleProbeDeferredException();
            }
            CheckCurrent();
            if (_machine?.Snapshot().Operation?.Active == true)
                throw new InvalidOperationException("现有服务生命周期仍在执行；保留原操作及期限，未重复派发修复。");
            portAvailable ??= UPilotPortAllocator.IsPortAvailable;
            var httpAvailable = portAvailable(httpPort);
            var wsAvailable = portAvailable(wsPort);
            CheckCurrent();
            if (httpAvailable && wsAvailable)
                return new McpServerStatus { StatusQueryCompleted = true };
            // Use current configured endpoints. A terminal launch's old runtime spec is not a new launch request.
            var status = await (ownershipProbe != null ? ownershipProbe(budget.DiagnosticDeadlineUtcMs, token) :
                GetRestartStatusAsync(budget, token));
            CheckCurrent();
            if (status.ProcessOwnership != McpProcessOwnership.CurrentUPilot || status.ProcessId.GetValueOrDefault() <= 0)
                throw new InvalidOperationException("无法安全确定当前项目 Server，未停止任何进程。\n" +
                    (status.ErrorMessage ?? status.ProcessOwnershipEvidence));
            status.IsRunning = true;
            status.StatusQueryCompleted = true;
            return status;
        }

    }
}
