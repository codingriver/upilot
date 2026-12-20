// SPDX-License-Identifier: MIT
using System;
using System.Linq;

namespace CodingRiver.UPilot.Lifecycle
{
    public sealed partial class ServiceLifecycleMachine
    {
        private bool _editorBlocked, _resumeExistingAfterEditor;
        private string _editorBlockReason = "", _pendingConnectionRequestId = "";
        private long _pendingConnectionTimeoutMs;
        private LifecycleOperationKind _pendingConnectionKind;
        private LifecycleState _editorResumeState;

        /// <summary>等待不延长旧请求。编辑器恢复后只接纳一次新的普通连接。</summary>
        public bool ObserveEditorAvailability(bool blocked, bool domainReload = false, string reason = "")
        {
            bool changed;
            lock (_sync) changed = ObserveEditorAvailabilityCore(blocked || domainReload, domainReload, reason ?? "", Now());
            Publish();
            return changed;
        }

        private bool ObserveEditorAvailabilityCore(bool blocked, bool domainReload, string reason, long now)
        {
            if (!_restored || _restoreInvalid || !HasEventCapacityCore(critical: blocked)) return false;
            var changed = _editorBlocked != blocked || (blocked && _editorBlockReason != reason);
            _editorBlocked = blocked;
            _editorBlockReason = blocked ? reason : "";
            // 恰好到期也已失去接纳资格；编译事件不能复活失败或过期操作。
            if (_operation?.Active == true && ExpireCore(now)) return true;
            if (_state == LifecycleState.WaitingForEditor)
            {
                if (!blocked) { ResumeAfterEditorCore(now); return true; }
            }
            else if (blocked && (_state != LifecycleState.Ready || domainReload) && EnterEditorWaitCore(now))
                return true;
            if (changed) QueueEventCore(_state, blocked ? "editor_blocked" : "editor_available", now);
            return changed;
        }

        private static bool IsConnectionOnly(LifecycleOperationKind kind) =>
            kind == LifecycleOperationKind.Attach || kind == LifecycleOperationKind.Reconnect;
        private static bool IsConnectionPhase(LifecycleState state) => state == LifecycleState.Preparing ||
            state == LifecycleState.Connecting || state == LifecycleState.Authenticating || state == LifecycleState.Synchronizing;
        private static bool CanSuspendTransaction(LifecycleOperationKind kind) => kind == LifecycleOperationKind.Start ||
            kind == LifecycleOperationKind.Restart || kind == LifecycleOperationKind.Update || kind == LifecycleOperationKind.Repair;

        private bool EnterEditorWaitCore(long now)
        {
            if (_state == LifecycleState.WaitingForEditor || _operation == null) return false;
            var ready = _state == LifecycleState.Ready && _operation.Outcome == LifecycleOutcome.Succeeded;
            if (!ready && (!_operation.Active || !IsConnectionPhase(_state))) return false;
            if (!ready && (!IsConnectionOnly(_operation.Kind) || _effects.Any(effect => !effect.Completed)))
            {
                // 进程事务和结果未知的已派发动作保留原期限与回执，不能另开操作重放。
                if (!CanSuspendTransaction(_operation.Kind) && !IsConnectionOnly(_operation.Kind)) return false;
                _resumeExistingAfterEditor = true;
                _editorResumeState = _state == LifecycleState.Preparing ? LifecycleState.Preparing : LifecycleState.Connecting;
            }
            else
            {
                var owner = _requests[_operation.RequestId];
                _pendingConnectionRequestId = Guid.NewGuid().ToString("N");
                _pendingConnectionTimeoutMs = ready ? _reconnectTimeoutMs : owner.Request.TimeoutMs;
                _pendingConnectionKind = ready ? LifecycleOperationKind.Reconnect : _operation.Kind;
                if (!ready) FinishCore(LifecycleOutcome.Superseded, "connection_interrupted_by_editor", now);
                LinkSuccessorCore(_operation.Id, _pendingConnectionRequestId, "");
            }
            RevokeConnectionEvidenceCore();
            TransitionCore(LifecycleState.WaitingForEditor, "waiting_for_editor:" + _editorBlockReason, now);
            return true;
        }

        private void ResumeAfterEditorCore(long now)
        {
            if (_resumeExistingAfterEditor)
            {
                var destination = _editorResumeState;
                ClearEditorWaitCore();
                TransitionCore(destination, "editor_available_original_transaction", now);
                return;
            }
            if (_requests.Count >= MaxRequestReceipts || _pendingConnectionTimeoutMs > long.MaxValue - now)
            {
                ClearEditorWaitCore();
                TransitionCore(LifecycleState.Faulted, "request_receipt_capacity", now);
                return;
            }
            var request = new LifecycleRequest {
                RequestId = _pendingConnectionRequestId, Scope = _scope, Kind = _pendingConnectionKind,
                Origin = LifecycleOrigin.EditorRecovery, TimeoutMs = _pendingConnectionTimeoutMs
            };
            var predecessor = _operation.Id;
            var process = _operation.Process?.Copy();
            BeginCore(request, now, process, predecessor);
        }

        private void LinkSuccessorCore(string predecessor, string requestId, string operationId)
        {
            foreach (var receipt in _requests.Values.Where(item => item.OperationId == predecessor))
            { receipt.SuccessorRequestId = requestId; receipt.SuccessorOperationId = operationId; }
            if (_operation?.Id == predecessor)
            { _operation.SuccessorRequestId = requestId; _operation.SuccessorOperationId = operationId; }
        }

        private void ClearEditorWaitCore()
        {
            if (!string.IsNullOrEmpty(_pendingConnectionRequestId) && _operation != null)
                LinkSuccessorCore(_operation.Id, "", "");
            _pendingConnectionRequestId = "";
            _pendingConnectionTimeoutMs = 0;
            _pendingConnectionKind = default;
            _resumeExistingAfterEditor = false;
            _editorResumeState = default;
        }

        private void RestoreEditorWaitCore(LifecycleSnapshot snapshot)
        {
            _editorBlocked = snapshot.EditorBlocked;
            _editorBlockReason = snapshot.EditorBlockReason ?? "";
            _pendingConnectionRequestId = snapshot.PendingConnectionRequestId ?? "";
            _pendingConnectionTimeoutMs = snapshot.PendingConnectionTimeoutMs;
            _pendingConnectionKind = snapshot.PendingConnectionKind;
            _resumeExistingAfterEditor = snapshot.ResumeExistingAfterEditor;
            _editorResumeState = snapshot.EditorResumeState;
        }

        private static bool SavedEditorWaitIsValid(LifecycleSnapshot snapshot, LifecycleRequestReceipt[] records)
        {
            var pending = !string.IsNullOrWhiteSpace(snapshot.PendingConnectionRequestId);
            var operation = snapshot.Operation;
            foreach (var receipt in records)
            {
                if (receipt == null || receipt.SuccessorOperationId == receipt.OperationId ||
                    receipt.PredecessorOperationId == receipt.OperationId) return false;
                if (!string.IsNullOrEmpty(receipt.SuccessorOperationId))
                {
                    if (!records.Any(target => target?.Request?.RequestId == receipt.SuccessorRequestId &&
                        target.OperationId == receipt.SuccessorOperationId && target.PredecessorOperationId == receipt.OperationId))
                        return false;
                }
                else if (!string.IsNullOrEmpty(receipt.SuccessorRequestId) &&
                    (snapshot.State != LifecycleState.WaitingForEditor || receipt.OperationId != operation?.Id ||
                     receipt.SuccessorRequestId != snapshot.PendingConnectionRequestId)) return false;
                if (!string.IsNullOrEmpty(receipt.PredecessorOperationId) && !records.Any(previous =>
                    previous?.OperationId == receipt.PredecessorOperationId &&
                    previous.SuccessorOperationId == receipt.OperationId && records.Any(owner =>
                        owner?.OperationId == receipt.OperationId && owner.Request?.RequestId == previous.SuccessorRequestId)))
                    return false;
            }
            if (operation != null && records.Any(receipt => receipt.OperationId == operation.Id &&
                (receipt.PredecessorOperationId != operation.PredecessorOperationId ||
                 receipt.SuccessorRequestId != operation.SuccessorRequestId || receipt.SuccessorOperationId != operation.SuccessorOperationId)))
                return false;
            if (snapshot.State != LifecycleState.WaitingForEditor)
                return !pending && snapshot.PendingConnectionTimeoutMs == 0 && !snapshot.ResumeExistingAfterEditor;
            if (snapshot.SchemaVersion < 4 || operation == null || !snapshot.EditorBlocked) return false;
            if (snapshot.ResumeExistingAfterEditor)
                return operation.Active && (CanSuspendTransaction(operation.Kind) ||
                    IsConnectionOnly(operation.Kind) && (snapshot.Effects ?? Array.Empty<LifecycleActionEvidence>()).Any(effect => effect?.OperationId == operation.Id)) &&
                    !pending && snapshot.PendingConnectionTimeoutMs == 0 &&
                    (snapshot.EditorResumeState == LifecycleState.Preparing || snapshot.EditorResumeState == LifecycleState.Connecting);
            var owner = records.FirstOrDefault(receipt => receipt.Request?.RequestId == operation.RequestId);
            if (operation.Outcome == LifecycleOutcome.Superseded &&
                (owner == null || snapshot.PendingConnectionTimeoutMs != owner.Request.TimeoutMs || snapshot.PendingConnectionKind != operation.Kind))
                return false;
            if (operation.Outcome == LifecycleOutcome.Succeeded && snapshot.PendingConnectionKind != LifecycleOperationKind.Reconnect)
                return false;
            return pending && !operation.Active &&
                (operation.Outcome == LifecycleOutcome.Superseded && IsConnectionOnly(operation.Kind) || operation.Outcome == LifecycleOutcome.Succeeded) &&
                IsConnectionOnly(snapshot.PendingConnectionKind) && snapshot.PendingConnectionTimeoutMs > 0 &&
                snapshot.PendingConnectionTimeoutMs <= long.MaxValue / 2 &&
                !records.Any(item => item.Request?.RequestId == snapshot.PendingConnectionRequestId) &&
                operation.SuccessorRequestId == snapshot.PendingConnectionRequestId &&
                string.IsNullOrEmpty(operation.SuccessorOperationId);
        }
    }
}
