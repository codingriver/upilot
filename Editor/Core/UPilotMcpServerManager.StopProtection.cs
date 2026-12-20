// SPDX-License-Identifier: MIT
using System;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        internal readonly struct ServiceShutdownSnapshot
        {
            internal readonly long Generation, DeadlineUtcMs, StartedTick;
            internal readonly string OwnerId, Phase;
            internal readonly bool Stopping, ReplacementEligible;
            internal ServiceShutdownSnapshot(long generation, string ownerId, string phase, long deadline,
                bool stopping, bool replacementEligible, long startedTick = 0)
            { Generation = generation; OwnerId = ownerId ?? ""; Phase = phase ?? "idle"; DeadlineUtcMs = deadline;
                Stopping = stopping; ReplacementEligible = replacementEligible; StartedTick = startedTick; }
            internal string Detail => $"operationId={OwnerId} phase={Phase} stopping={Stopping} deadlineUtcMs={DeadlineUtcMs}";
        }
        internal readonly struct ServiceWorkResetReceipt
        {
            internal readonly bool Performed;
            internal readonly string Error;
            internal ServiceWorkResetReceipt(bool performed, string error) { Performed = performed; Error = error ?? ""; }
        }
        internal ServiceShutdownSnapshot CaptureServiceShutdown()
        {
            var snapshot = _machine?.Snapshot(); var operation = ProjectOperation(snapshot);
            var stopping = snapshot?.State == LifecycleState.Stopping ||
                (snapshot?.State == LifecycleState.Preparing && (operation?.kind == "stop" || operation?.kind == "restart" || operation?.kind == "disconnect" || operation?.kind == "repair" ||
                    (operation?.kind == "update" && !snapshot.Operation.UpdateApplicationVerified)));
            return new ServiceShutdownSnapshot(_startAttemptGeneration, operation?.id, operation?.phase, operation?.deadline ?? 0,
                stopping, (operation?.kind == "restart" || operation?.kind == "update" || operation?.kind == "repair") && operation.activityInvalidated && !stopping);
        }
        internal bool CanApplyHello(ServiceShutdownSnapshot captured, out string reason)
        {
            var current = CaptureServiceShutdown();
            if (captured.OwnerId != current.OwnerId) { reason = "operation_changed"; return false; }
            var snapshot = _machine?.Snapshot();
            var readableReady = snapshot?.IsReady == true;
            var connecting = snapshot?.State == LifecycleState.Connecting || snapshot?.State == LifecycleState.Authenticating ||
                snapshot?.State == LifecycleState.Synchronizing;
            if (current.Stopping || (!readableReady && (!connecting || snapshot?.Operation?.Active != true || _machine.RemainingMs <= 0)))
            { reason = "operation_not_connecting"; return false; }
            reason = "current"; return true;
        }
        internal bool IsOwnedResetVerificationPending(ServiceShutdownSnapshot captured) =>
            captured.OwnerId == CurrentServiceOperation?.id && _machine?.Snapshot().Operation?.Process == null;
        internal bool CanReuseOwnedReset(ServiceShutdownSnapshot captured, string serverLifetime, string serverInstanceId, out string ownerId)
        {
            ownerId = "";
            var snapshot = _machine?.Snapshot();
            if (snapshot?.Operation?.Id != captured.OwnerId || snapshot.Operation.ResetActivityDispatched != true ||
                snapshot.Operation.Process?.ServerInstanceId != serverInstanceId || string.IsNullOrEmpty(serverLifetime)) return false;
            try
            {
                var process = snapshot.Operation.Process;
                if (_trackedProcess == null || _trackedProcess.HasExited || _trackedProcess.Id != process.ProcessId ||
                    ServerProcessIdentity.ReadCreatedAt(_trackedProcess) != process.ProcessCreatedAtTicks) return false;
            }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
            ownerId = snapshot.Operation.Id; return true;
        }
    }
}
