// SPDX-License-Identifier: MIT
using System;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    [Serializable]
    internal sealed class TransportRetrySchedule
    {
        public string operationId = "";
        public int delayMs;
        public long nextAttemptAt;
        internal TransportRetrySchedule Copy() => (TransportRetrySchedule)MemberwiseClone();
    }

    public sealed partial class UPilotMcpServerManager
    {
        private TransportRetrySchedule _transportRetry;
        private volatile bool _transportRetryPersistencePending;

        private void FreezeTransportRetrySchedule(LifecycleSnapshot snapshot)
        {
            if (snapshot?.Operation == null || _transportRetry?.operationId == snapshot.Operation.Id) return;
            // Bridge exposes a volatile preference cache; a socket thread never reads EditorPrefs.
            _transportRetry = new TransportRetrySchedule {
                operationId = snapshot.Operation.Id,
                delayMs = Math.Max(1000, Math.Min(60000, ConnectionBridge.ReconnectDelayMs)),
            };
        }

        private bool IsTransportRetryDue(LifecycleSnapshot snapshot)
        {
            lock (_lifecycleIngress)
            {
                FreezeTransportRetrySchedule(snapshot);
                return snapshot?.Operation?.Active == true && snapshot.RemainingMs > 0 &&
                    snapshot.CapturedAtMs >= _transportRetry.nextAttemptAt;
            }
        }

        internal bool TryRegisterBridgeTransportAttempt(string operationId, long generation, long epoch, string sessionId)
        {
            lock (_lifecycleIngress)
            {
                var snapshot = _machine?.Snapshot();
                if (snapshot?.State != LifecycleState.Connecting || snapshot.Operation?.Id != operationId ||
                    snapshot.Generation != generation || snapshot.Operation.Active != true || snapshot.RemainingMs <= 0 ||
                    epoch <= 0 || string.IsNullOrEmpty(sessionId) ||
                    (_transportOperationId == operationId && epoch <= _transportEpoch) || !IsTransportRetryDue(snapshot)) return false;
                _transportOperationId = operationId;
                _transportEpoch = epoch;
                _transportSessionId = sessionId;
                return true;
            }
        }

        // Ownership and budget are one observation. A revoked owner is not an expired owner.
        // Keep a still-owned timeout visible after Tick has made the original operation terminal.
        internal bool TryGetBridgeInitializationBudget(string operationId, long epoch, string sessionId,
            out int remainingMs)
        {
            lock (_lifecycleIngress)
            {
                remainingMs = 0;
                var snapshot = _machine?.Snapshot();
                if (snapshot?.Operation?.Id != operationId || _transportOperationId != operationId ||
                    _transportEpoch != epoch || string.IsNullOrEmpty(sessionId) || _transportSessionId != sessionId)
                    return false;
                var initializing = snapshot.Operation.Active &&
                    (snapshot.State == LifecycleState.Authenticating || snapshot.State == LifecycleState.Synchronizing);
                var timedOut = snapshot.State == LifecycleState.Faulted &&
                    snapshot.Operation.Outcome == LifecycleOutcome.TimedOut;
                if (!initializing && !timedOut) return false;
                remainingMs = (int)Math.Min(int.MaxValue, snapshot.RemainingMs);
                return true;
            }
        }

        private void RecordBridgeTransportLoss(string operationId, long epoch, string sessionId, string reason)
        {
            lock (_lifecycleIngress)
            {
                var snapshot = _machine?.Snapshot();
                if (snapshot?.Operation?.Id != operationId || _transportOperationId != operationId ||
                    _transportEpoch != epoch || string.IsNullOrEmpty(sessionId) || _transportSessionId != sessionId) return;
                var lease = _machine.CaptureLease();
                if (lease.OperationId != operationId || lease.Generation != snapshot.Generation) return;
                // Clear ownership once. Duplicate/late retirement cannot extend the waiting interval.
                _transportSessionId = "";
                _machine.Signal(lease, LifecycleSignal.Disconnected, reason);
                snapshot = _machine.Snapshot();
                if (snapshot.Operation?.Active != true || snapshot.RemainingMs <= 0) return;
                // A failed first socket remains Connecting in the same operation; Ready loss creates
                // the core's single reconnect operation. Neither route admits a separate retry owner.
                FreezeTransportRetrySchedule(snapshot);
                _transportRetry.nextAttemptAt = snapshot.CapturedAtMs + Math.Min(snapshot.RemainingMs, _transportRetry.delayMs);
                _transportRetryPersistencePending = true;
            }
        }

        private TransportRetrySchedule CaptureTransportRetrySchedule()
        {
            lock (_lifecycleIngress) return _transportRetry?.Copy();
        }

        private void RestoreTransportRetrySchedule(LifecycleSnapshot saved, TransportRetrySchedule schedule)
        {
            if (schedule != null && (saved?.Operation == null || schedule.operationId != saved.Operation.Id ||
                schedule.delayMs < 1000 || schedule.delayMs > 60000 || schedule.nextAttemptAt < 0 ||
                schedule.nextAttemptAt > saved.Operation.DeadlineMs))
                throw new InvalidOperationException("持久化重连间隔或原操作期限不匹配。");
            _transportRetry = schedule?.Copy();
        }

        private void PersistPendingTransportRetrySchedule()
        {
            if (!_transportRetryPersistencePending) return;
            _transportRetryPersistencePending = false;
            PersistLifecycle();
        }
    }
}
