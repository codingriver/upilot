// SPDX-License-Identifier: MIT
using System;

namespace CodingRiver.UPilot
{
    // Window-owned scheduling only. It never starts or stops the update operation.
    internal sealed class UPilotUpdateWindowObservation
    {
        internal bool Enabled { get; private set; }
        internal long Generation { get; private set; }
        internal long NoticeGeneration { get; private set; }
        internal long LastReadAt, NextReadAt, RefreshDeadline;
        internal string PendingOperation = "", ConsumedOperation = "", Lifetime = "";
        internal int FrozenDelaySeconds;
        private bool _dirty;
        private string _runningOperation = "";
        internal string ObservedOperation { get; private set; } = "";
        private string _consumedTerminalOperation = "";
        internal void Open(string lifetime) { Close(); Enabled = true; Lifetime = lifetime; _dirty = true; }
        internal void Close()
        {
            Enabled = false;
            ++Generation;
            ++NoticeGeneration;
            if (PendingOperation.Length > 0) ConsumedOperation = PendingOperation;
            CancelPending();
            _runningOperation = ObservedOperation = _consumedTerminalOperation = "";
        }
        internal void DiscardCompletion(string id) { ConsumedOperation = id ?? ""; CancelPending(); }
        internal void CancelPending() { PendingOperation = ""; RefreshDeadline = 0; }
        internal void Dirty() => _dirty = true;
        internal void AdjustInterval(int milliseconds) => NextReadAt = LastReadAt + milliseconds;
        internal bool ShouldRead(long now, int interval)
        {
            if (!Enabled || (!_dirty && now < NextReadAt)) return false;
            _dirty = false; LastReadAt = now; NextReadAt = now + interval; return true;
        }
        internal void ObserveOperation(string id, bool running)
        {
            if (running && id != _runningOperation) { CancelPending(); ++Generation; }
            if (running && !string.IsNullOrEmpty(id)) ObservedOperation = id;
            _runningOperation = running ? id : "";
        }
        internal bool TryConsumeTerminal(UPilotUpdateOperationStatus status)
        {
            if (!Enabled || status.IsRunning || status.Phase == UPilotUpdateOperationPhase.None ||
                string.IsNullOrEmpty(status.OperationId) || status.OperationId != ObservedOperation ||
                status.OperationId == _consumedTerminalOperation) return false;
            _consumedTerminalOperation = status.OperationId;
            return true;
        }
        internal bool Schedule(string id, long now, int seconds)
        {
            if (!Enabled || string.IsNullOrEmpty(id) || id == ConsumedOperation || id == PendingOperation) return false;
            PendingOperation = id; FrozenDelaySeconds = seconds; RefreshDeadline = now + seconds * 1000L; return true;
        }
        internal bool ConsumeDue(long now)
        {
            if (!Enabled || PendingOperation.Length == 0 || now < RefreshDeadline) return false;
            ConsumedOperation = PendingOperation; CancelPending(); return true;
        }
        internal long BeginCheck()
        {
            if (PendingOperation.Length > 0) ConsumedOperation = PendingOperation;
            CancelPending(); ++NoticeGeneration; return ++Generation;
        }
        internal long BeginUpdate() { BeginCheck(); return NoticeGeneration; }
        internal bool IsNoticeCurrent(long generation) => Enabled && NoticeGeneration == generation;
        internal bool IsCurrent(long generation, string lifetime) => Enabled && Generation == generation && Lifetime == lifetime;
    }
}
