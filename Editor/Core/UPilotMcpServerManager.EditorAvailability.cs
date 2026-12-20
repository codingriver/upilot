// SPDX-License-Identifier: MIT
using System;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        // 仅依赖 Unity 本地事实；不能等待远端 Ready 或编译验证，否则握手会循环等待自身。
        internal static string EditorConnectionBlockReason(UStatusSnapshot facts, long now)
        {
            if (!UStatusService.IsFresh(facts, now) || !facts.factsObserved) return "editor_facts_unavailable";
            if (facts.quitting) return "editor_quitting";
            if (facts.reloadPending) return "domain_reload";
            if (facts.compilerRunning || facts.compileReloadPending ||
                !facts.compileDeferred && (facts.unityIsCompiling || facts.compilationRequested)) return "compilation";
            if (facts.isUpdating) return "asset_import";
            if (facts.isBuildingPlayer) return "player_build";
            if (!string.IsNullOrEmpty(facts.modeTransition) || facts.playingOrWillChange != facts.isPlaying)
                return "mode_transition";
            return "";
        }

        private void OnLifecycleEditorStatusChanged(UStatusSnapshot facts)
        {
            if (_machine == null || _suspending) return;
            try { ObserveLifecycleEditorAvailability(facts, allowResume: false); }
            catch (Exception error) { FailLifecycle(_machine.CaptureLease(), error); }
        }

        private void ObserveLifecycleEditorAvailability(UStatusSnapshot facts, bool allowResume)
        {
            var reason = EditorConnectionBlockReason(facts, StopNow);
            // 原异步准备必须先被观察结束；它的迟到结果仍受原 lease 限制。
            if (reason.Length == 0 && (!allowResume || _lifecycleEffect != null)) return;
            lock (_lifecycleIngress)
            {
                var before = _machine.Snapshot();
                if (!_machine.ObserveEditorAvailability(reason.Length > 0, facts?.reloadPending == true, reason)) return;
                CommitEditorAvailabilityChange(before, facts?.reloadPending == true);
            }
        }

        private void CommitEditorAvailabilityChange(LifecycleSnapshot before, bool domainReload)
        {
            var after = _machine.Snapshot();
            var enteredWait = after.State == LifecycleState.WaitingForEditor && before.State != LifecycleState.WaitingForEditor;
            if (enteredWait)
            {
                // 立即撤销旧传输的业务资格，实际重载回调仍可发送有界的关闭通知。
                _transportSessionId = "";
                _nextEffectAt = 0;
            }
            if (after.Operation?.Id != before.Operation?.Id)
            {
                _frozenSpec = null;
                _frozenStopEndpoint = null;
                _nextEffectAt = 0;
                FreezeTransportRetrySchedule(after); // 新请求首次尝试没有旧 backoff。
            }
            else if (before.State == LifecycleState.WaitingForEditor && after.Operation?.Active == true &&
                after.State != LifecycleState.WaitingForEditor && _transportRetry != null)
                _transportRetry.nextAttemptAt = 0;
            PersistLifecycle();
            if (enteredWait && !domainReload) StopTransport();
        }

        private bool ObserveLifecycleEffectCompletion()
        {
            if (_lifecycleEffect == null) return true;
            if (!_lifecycleEffect.IsCompleted) return false;
            var completed = _lifecycleEffect;
            var lease = _effectLease;
            _lifecycleEffect = null;
            try { completed.GetAwaiter().GetResult(); }
            catch (Exception error) { FailLifecycle(lease, error); }
            return true;
        }
    }
}
