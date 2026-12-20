// SPDX-License-Identifier: MIT
using System;

namespace CodingRiver.UPilot.Lifecycle
{
    public enum LifecycleOperationKind { Start, Attach, Reconnect, Restart, Stop, Disconnect, Update, Repair }
    public enum LifecycleUpdateTrigger { Manual, Automatic, Agent, ExternalPackageManager }
    public enum LifecycleUpdateTarget { Server, Package, Both }
    public enum LifecycleOrigin { Bootstrap, User, Agent, Reconnect, DomainReload, PackageUpdate, EditorRecovery }
    public enum LifecycleOutcome { Running, Succeeded, Failed, TimedOut, Canceled, Superseded }
    public enum LifecycleAdmissionKind { Accepted, Merged, Duplicate, Busy, Rejected }
    public enum LifecycleAction { Launch, Stop, ResetActivity, Cleanup, InstallPackage, ActivateRuntime, RepairRuntime }
    public enum LifecycleSignal
    {
        PreparedForLaunch, PreparedForAttach, PreparedForStop,
        StopCompleted, LaunchCompleted, SocketConnected,
        AuthenticationSucceeded, BootstrapSucceeded, Disconnected, Failed, Canceled, CleanupRequired, CleanupCompleted,
        UpdateReloadRequired, UpdateReloadRecovered, UpdateApplied, UpdateInstalled, UpdateVerified, RepairApplied
    }

    [Serializable]
    public sealed class LifecycleRepairSpec
    {
        // Frozen request inputs, not a second lifecycle or a mutable preparation phase.
        public string PackageContext = "", PackageVersion = "", RuntimeContext = "";
        public string SelectedMode = "", SelectedPath = "";
        public int HttpPort, WsPort;
        internal LifecycleRepairSpec Copy() => (LifecycleRepairSpec)MemberwiseClone();
        internal bool SameParameters(LifecycleRepairSpec other) => other != null &&
            PackageContext == other.PackageContext && PackageVersion == other.PackageVersion &&
            RuntimeContext == other.RuntimeContext && SelectedMode == other.SelectedMode && SelectedPath == other.SelectedPath &&
            HttpPort == other.HttpPort && WsPort == other.WsPort;
    }

    [Serializable]
    public sealed class LifecycleUpdateSpec
    {
        public string OwnerId = "", PackageVersion = "", ServerVersion = "", SourceDomainId = "";
        public LifecycleUpdateTrigger Trigger;
        public LifecycleUpdateTarget Target;
        public bool RestartAfterUpdate;
        public bool RequiresReload => Target != LifecycleUpdateTarget.Server;
        internal LifecycleUpdateSpec Copy() => (LifecycleUpdateSpec)MemberwiseClone();
        internal bool SameParameters(LifecycleUpdateSpec other) => other != null && OwnerId == other.OwnerId &&
            PackageVersion == other.PackageVersion && ServerVersion == other.ServerVersion &&
            SourceDomainId == other.SourceDomainId && Trigger == other.Trigger && Target == other.Target &&
            RestartAfterUpdate == other.RestartAfterUpdate;
    }

    [Serializable]
    public sealed class LifecycleRequest
    {
        public string RequestId = "";
        public string Scope = "";
        public LifecycleOperationKind Kind;
        public LifecycleOrigin Origin;
        public long TimeoutMs;
        public bool HardRestart;
        public LifecycleUpdateSpec Update;
        public LifecycleRepairSpec Repair;

        internal LifecycleRequest Copy()
        {
            var result = (LifecycleRequest)MemberwiseClone();
            result.Update = Update?.Copy();
            result.Repair = Repair?.Copy();
            return result;
        }
        internal bool SameParameters(LifecycleRequest other) => other != null &&
            Scope == other.Scope && Kind == other.Kind && Origin == other.Origin &&
            TimeoutMs == other.TimeoutMs && HardRestart == other.HardRestart &&
            (Kind != LifecycleOperationKind.Update || Update?.SameParameters(other.Update) == true) &&
            (Kind != LifecycleOperationKind.Repair || Repair?.SameParameters(other.Repair) == true);
    }

    // These DTOs are detached copies. Changing one cannot change the machine.
    [Serializable]
    public sealed class LifecycleProcessReceipt
    {
        public int ProcessId;
        public long ProcessCreatedAtTicks;
        public string ServerInstanceId = "";
        public string ConnectionId = "";
        public string ServerVersion = "";
        public bool BootstrapVerified;
        internal LifecycleProcessReceipt Copy() => (LifecycleProcessReceipt)MemberwiseClone();
    }

    [Serializable]
    public sealed class LifecycleOperationSnapshot
    {
        public string Id = "";
        public string RequestId = "";
        public string Scope = "";
        public LifecycleOperationKind Kind;
        public LifecycleOrigin Origin;
        public LifecycleOutcome Outcome;
        public long StartedAtMs;
        public long DeadlineMs;
        public long EndedAtMs;
        public string Reason = "";
        public string PredecessorOperationId = "", SuccessorRequestId = "", SuccessorOperationId = "";
        public bool HardRestart;
        public bool LaunchDispatched;
        public bool StopDispatched;
        public bool ResetActivityDispatched;
        public bool CleanupDispatched;
        public string PendingFailure = "";
        public LifecycleProcessReceipt Process;
        public LifecycleUpdateSpec Update;
        public bool UpdateApplicationVerified;
        public bool UpdateVersionVerified;
        public string UpdateReloadDomainId = "", UpdateStartRequestId = "";
        public LifecycleRepairSpec Repair;
        public bool RepairVerified;
        public string RepairedRuntimeContext = "";
        public bool Active => Outcome == LifecycleOutcome.Running;
        internal LifecycleOperationSnapshot Copy()
        {
            var result = (LifecycleOperationSnapshot)MemberwiseClone();
            result.Process = Process?.Copy();
            result.Update = Update?.Copy();
            result.Repair = Repair?.Copy();
            return result;
        }
    }

    [Serializable]
    public sealed class LifecycleRequestReceipt
    {
        public LifecycleRequest Request;
        public string OperationId = "";
        public LifecycleOutcome Outcome;
        public long DeadlineMs;
        public string Reason = "";
        public string PredecessorOperationId = "", SuccessorRequestId = "", SuccessorOperationId = "";
        internal LifecycleRequestReceipt Copy() => new LifecycleRequestReceipt {
            Request = Request?.Copy(), OperationId = OperationId, Outcome = Outcome,
            DeadlineMs = DeadlineMs, Reason = Reason,
            PredecessorOperationId = PredecessorOperationId,
            SuccessorRequestId = SuccessorRequestId, SuccessorOperationId = SuccessorOperationId
        };
    }

    [Serializable]
    public sealed class LifecycleActionEvidence
    {
        public string OperationId = "";
        public LifecycleAction Action;
        public long DispatchedAtMs;
        public bool Completed;
        public long CompletedAtMs;
        internal LifecycleActionEvidence Copy() => (LifecycleActionEvidence)MemberwiseClone();
    }

    [Serializable]
    public sealed class LifecycleSnapshot
    {
        public int SchemaVersion = 4;
        public string EditorSessionId = "";
        public string ServiceLifetime = "";
        public string Scope = "";
        public LifecycleState State;
        public bool EditorBlocked, ResumeExistingAfterEditor;
        public string EditorBlockReason = "", PendingConnectionRequestId = "";
        public long PendingConnectionTimeoutMs;
        public LifecycleOperationKind PendingConnectionKind;
        public LifecycleState EditorResumeState;
        public long Generation;
        public long Sequence;
        public long CapturedAtMs;
        public LifecycleOperationSnapshot Operation;
        public LifecycleRequestReceipt[] Requests = Array.Empty<LifecycleRequestReceipt>();
        public LifecycleActionEvidence[] Effects = Array.Empty<LifecycleActionEvidence>();
        public bool HasPendingEffects => Array.Exists(Effects, effect => !effect.Completed);
        public bool IsReady => State == LifecycleState.Ready && Operation?.Outcome == LifecycleOutcome.Succeeded;
        public long RemainingMs => Operation?.Active == true ? Math.Max(0, Operation.DeadlineMs - CapturedAtMs) : 0;
        public LifecycleOrigin? CurrentOrigin => Operation == null ? (LifecycleOrigin?)null : Operation.Origin;
        internal LifecycleSnapshot Copy() => new LifecycleSnapshot {
            SchemaVersion = SchemaVersion, EditorSessionId = EditorSessionId, Scope = Scope,
            ServiceLifetime = ServiceLifetime, State = State, Generation = Generation,
            EditorBlocked = EditorBlocked, EditorBlockReason = EditorBlockReason,
            PendingConnectionRequestId = PendingConnectionRequestId, PendingConnectionTimeoutMs = PendingConnectionTimeoutMs,
            PendingConnectionKind = PendingConnectionKind, ResumeExistingAfterEditor = ResumeExistingAfterEditor,
            EditorResumeState = EditorResumeState,
            Sequence = Sequence, CapturedAtMs = CapturedAtMs, Operation = Operation?.Copy(),
            Requests = Array.ConvertAll(Requests ?? Array.Empty<LifecycleRequestReceipt>(), item => item?.Copy()),
            Effects = Array.ConvertAll(Effects ?? Array.Empty<LifecycleActionEvidence>(), item => item?.Copy())
        };
    }

    public readonly struct LifecycleLease
    {
        public readonly string MachineId;
        public readonly string OperationId;
        public readonly long Generation;
        public readonly LifecycleState State;
        internal LifecycleLease(string machineId, string operationId, long generation, LifecycleState state)
        { MachineId = machineId; OperationId = operationId; Generation = generation; State = state; }
    }

    public sealed class LifecycleAdmission
    {
        public LifecycleAdmissionKind Kind { get; }
        public string Reason { get; }
        public string OperationId { get; }
        public LifecycleOutcome Outcome { get; }
        public long DeadlineMs { get; }
        public LifecycleLease Lease { get; }
        public bool Accepted => Kind == LifecycleAdmissionKind.Accepted || Kind == LifecycleAdmissionKind.Merged || Kind == LifecycleAdmissionKind.Duplicate;
        // Detached command result: the endpoint owner can report pre-admission rejection or
        // an existing receipt across assembly boundaries without committing any FSM state.
        public LifecycleAdmission(LifecycleAdmissionKind kind, string reason, string id,
            LifecycleOutcome outcome, long deadline, LifecycleLease lease)
        { Kind = kind; Reason = reason; OperationId = id; Outcome = outcome; DeadlineMs = deadline; Lease = lease; }
    }

    public sealed class LifecycleChanged
    {
        public long Sequence { get; }
        public LifecycleState PreviousState { get; }
        public string Reason { get; }
        public LifecycleSnapshot Snapshot { get; }
        internal LifecycleChanged(long sequence, LifecycleState previousState, string reason, LifecycleSnapshot snapshot)
        { Sequence = sequence; PreviousState = previousState; Reason = reason; Snapshot = snapshot; }
        public LifecycleChanged DetachedCopy() => new LifecycleChanged(Sequence, PreviousState, Reason, Snapshot?.Copy());
    }
}
