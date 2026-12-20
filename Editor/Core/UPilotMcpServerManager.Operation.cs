// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    // Current UTC operation snapshot. Only the lifecycle machine commits outcomes.
    [Serializable]
    internal sealed class ServiceOperationSnapshot
    {
        public int schemaVersion = 3;
        public string id, kind, projectPath, status, phase, error;
        public string predecessorOperationId = "", successorRequestId = "", successorOperationId = "";
        public long startedAt, deadline, endedAt;
        public bool launchDispatched, stopDispatched, activityInvalidated;
        public int serverProcessId;
        public string serverInstanceId;
        // Request-ledger fallback knows the outcome, but has no process/dispatch evidence.
        public bool hasExecutionFacts, bootstrapVerified;
        public string bridgeSessionId = "";
        public ServerLaunchSpec spec;
        internal bool Active => status == "running";
        internal int Remaining(long now) => Active ? (int)Math.Max(0, Math.Min(int.MaxValue, deadline - now)) : 0;
    }

    public sealed partial class UPilotMcpServerManager
    {
        internal UPilotBridge ConnectionBridgeOverride;
        private UPilotBridge ConnectionBridge => ConnectionBridgeOverride ?? UPilotBridge.Instance;
        internal ServiceOperationSnapshot CurrentServiceOperation => ProjectOperation(_machine?.Snapshot());
        internal ServiceOperationSnapshot FindServiceOperation(string operationId)
        {
            var current = CurrentServiceOperation;
            if (current?.id == operationId) return current;
            // Correlation can be committed after the terminal operation was cached.
            var receipt = GetOperationResult(operationId);
            if (_completedOperations.TryGetValue(operationId ?? "", out var record))
            {
                var result = UnityEngine.JsonUtility.FromJson<ServiceOperationSnapshot>(UnityEngine.JsonUtility.ToJson(record));
                if (receipt != null)
                {
                    result.predecessorOperationId = receipt.PredecessorOperationId;
                    result.successorRequestId = receipt.SuccessorRequestId;
                    result.successorOperationId = receipt.SuccessorOperationId;
                }
                return result;
            }
            // Terminal queries must work before the main-thread notification drain catches up.
            if (receipt == null) return null;
            var deadlineUtc = _clockUtc + receipt.DeadlineMs - _clockMono;
            return new ServiceOperationSnapshot { id = receipt.OperationId, kind = receipt.Request.Kind.ToString().ToLowerInvariant(),
                projectPath = receipt.Request.Scope, status = OutcomeName(receipt.Outcome), error = receipt.Reason,
                phase = receipt.Outcome == LifecycleOutcome.Running ? "pending" : "terminal",
                startedAt = deadlineUtc - receipt.Request.TimeoutMs, deadline = deadlineUtc,
                predecessorOperationId = receipt.PredecessorOperationId,
                successorRequestId = receipt.SuccessorRequestId, successorOperationId = receipt.SuccessorOperationId };
        }
        private ServiceOperationSnapshot ProjectOperation(LifecycleSnapshot snapshot)
        {
            var operation = snapshot?.Operation;
            if (operation == null) return null;
            var startUtc = _operationUtc.TryGetValue(operation.Id, out var utc) ? utc : _clockUtc + operation.StartedAtMs - _clockMono;
            return new ServiceOperationSnapshot {
                id = operation.Id, kind = operation.Kind.ToString().ToLowerInvariant(), projectPath = operation.Scope,
                predecessorOperationId = operation.PredecessorOperationId,
                successorRequestId = operation.SuccessorRequestId, successorOperationId = operation.SuccessorOperationId,
                status = OutcomeName(operation.Outcome), phase = snapshot.State.ToString().ToLowerInvariant(), error = operation.Reason,
                startedAt = startUtc, deadline = startUtc + operation.DeadlineMs - operation.StartedAtMs,
                endedAt = operation.EndedAtMs > 0 ? startUtc + operation.EndedAtMs - operation.StartedAtMs : 0,
                launchDispatched = operation.LaunchDispatched, stopDispatched = operation.StopDispatched,
                activityInvalidated = operation.ResetActivityDispatched, hasExecutionFacts = true,
                bootstrapVerified = operation.Process?.BootstrapVerified == true,
                bridgeSessionId = operation.Process?.ConnectionId ?? "",
                serverProcessId = operation.Process?.ProcessId ?? _launchState?.servicePid ?? 0,
                serverInstanceId = operation.Process?.ServerInstanceId ?? _launchState?.instanceId ?? "",
                spec = _frozenSpec?.Snapshot()
            };
        }
        private static string OutcomeName(LifecycleOutcome outcome) => outcome == LifecycleOutcome.TimedOut ? "timed_out" :
            outcome == LifecycleOutcome.Canceled || outcome == LifecycleOutcome.Superseded ? "stopped" : outcome.ToString().ToLowerInvariant();
    }
}
