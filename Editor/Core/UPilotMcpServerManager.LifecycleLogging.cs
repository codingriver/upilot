// SPDX-License-Identifier: MIT
using System;
using System.Collections.Concurrent;
using System.Threading;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        // Diagnostic receipts only; these never participate in lifecycle admission or outcomes.
        // Entries are bounded by the core's request-receipt limit for this Manager lifetime.
        private ConcurrentDictionary<string, byte> _lifecycleTerminalLogReceipts;

        private bool MarkLifecycleTerminalLogged(string operationId)
        {
            if (string.IsNullOrEmpty(operationId)) return false;
            var receipts = _lifecycleTerminalLogReceipts;
            if (receipts == null)
            {
                var created = new ConcurrentDictionary<string, byte>();
                receipts = Interlocked.CompareExchange(ref _lifecycleTerminalLogReceipts, created, null) ?? created;
            }
            return receipts.TryAdd(operationId, 0);
        }

        private static bool IsLifecycleFailure(LifecycleOutcome outcome) =>
            outcome == LifecycleOutcome.Failed || outcome == LifecycleOutcome.TimedOut;

        private void ReportLifecycleTerminal(LifecycleChanged change)
        {
            var operation = change.Snapshot.Operation;
            if (operation == null || (!IsLifecycleFailure(operation.Outcome) && change.Snapshot.State != LifecycleState.Faulted) ||
                !MarkLifecycleTerminalLogged(operation.Id)) return;
            var label = operation.Outcome == LifecycleOutcome.TimedOut ? "生命周期操作超时" : "生命周期操作失败";
            Logger.ReportFailure("SERVER", label + " operationId=" + operation.Id +
                " kind=" + operation.Kind + " origin=" + operation.Origin + " phase=" + change.PreviousState +
                " deadlineMs=" + operation.DeadlineMs + " reason=" + change.Reason,
                scope: operation.Id, terminal: true, fingerprint: "lifecycle-terminal");
        }

        private void ReportLifecycleException(LifecycleLease lease, Exception error)
        {
            var receipt = GetOperationResult(lease.OperationId);
            if (receipt != null && IsLifecycleFailure(receipt.Outcome)) MarkLifecycleTerminalLogged(lease.OperationId);
            var label = receipt?.Outcome == LifecycleOutcome.TimedOut ? "生命周期操作超时" : "生命周期操作失败";
            // Old leases may report their own exceptions, but never mutate a replacement owner.
            // Repeated catches of the same exception use the same root key and terminal receipt.
            Logger.ReportFailure("SERVER", label + " operationId=" + lease.OperationId +
                " kind=" + receipt?.Request?.Kind + " phase=" + lease.State +
                " deadlineMs=" + receipt?.DeadlineMs, error, lease.OperationId,
                terminal: true, fingerprint: "lifecycle-exception");
        }
    }
}
