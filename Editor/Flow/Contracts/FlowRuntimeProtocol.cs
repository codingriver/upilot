using System;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Explicit effect dispatch. Execute/planning propose work; Poll/Restore only observe.</summary>
    public interface IFlowPhasedStep : IFlowStep
    {
        void ExecuteCommittedPhase(FlowCommittedPhase phase);
    }

    /// <summary>Read-only verification of the built-in final exit after a compiler failure.</summary>
    public interface IFlowFinalEditModeObservation
    {
        void VerifyExit(string committedPayloadJson, out string compilationDiagnostic);
    }

    public interface IFlowFinalExitStorage
    {
        bool WritingFinalEvidence { get; }
    }

    /// <summary>Planning after a committed Running observation. It may propose a continuation, never perform it.</summary>
    public interface IFlowPhaseContinuationStep : IFlowPhasedStep
    {
        void PlanNextPhase(FlowPhaseContinuation continuation);
    }

    public sealed class FlowPhaseContinuation
    {
        public FlowCommittedPhase PreviousPhase { get; }
        public string ContextJson => _contextJson ?? PreviousPhase.ContextJson;
        private readonly string _contextJson;
        public string Arguments { get; }
        public FlowStepContext StepContext => PreviousPhase.StepContext;
        public long ObservationRevision { get; }
        public FlowPhaseContinuation(FlowCommittedPhase previousPhase, string contextJson, string arguments, long observationRevision)
        { PreviousPhase = previousPhase; _contextJson = contextJson; Arguments = arguments; ObservationRevision = observationRevision; }
    }

    /// <summary>Optional transient presentation attached to this Step instance. Never persisted or restored.</summary>
    public interface IFlowStepPresentation
    {
        bool WaitingForPresentation { get; }
        void ReleasePresentation();
    }

    public enum FlowPhasePurpose { Business, Cancellation, Cleanup }
    public enum FlowStartStatus { Rejected, PendingAcceptance, Accepted, Unverified }
    public enum FlowControlCommandKind { Pause, Resume, SingleStep }

    public sealed class FlowPhaseRequest
    {
        public string PhaseKey { get; }
        public string Operation { get; }
        public string PayloadJson { get; }
        public string PredecessorTicketId { get; }
        public FlowPhasePurpose Purpose { get; }
        public FlowPhaseRequest(string phaseKey, string operation, string payloadJson = "{}",
            FlowPhasePurpose purpose = FlowPhasePurpose.Business, string predecessorTicketId = "")
        { PhaseKey = phaseKey; Operation = operation; PayloadJson = payloadJson; Purpose = purpose; PredecessorTicketId = predecessorTicketId ?? ""; }
    }

    /// <summary>A local proposal receipt. It grants no native mutation permission.</summary>
    public sealed class FlowPhaseRequestReceipt
    {
        public string TicketId { get; }
        public bool PendingCommit { get; }
        public FlowPhaseRequestReceipt(string ticketId, bool pendingCommit) { TicketId = ticketId; PendingCommit = pendingCommit; }
    }

    public sealed class FlowCommittedPhase
    {
        private readonly Action<Action> _afterObservation;
        public string RunId { get; }
        public string OperationId { get; }
        public string InstanceId { get; }
        public string OccurrenceId { get; }
        public string TicketId { get; }
        public string PhaseKey { get; }
        public FlowPhasePurpose Purpose { get; }
        public string Operation { get; }
        public string PayloadJson { get; }
        private string _contextJson;
        private Func<string> _contextFactory;
        public string ContextJson => _contextJson ??= _contextFactory?.Invoke();
        public FlowStepContext StepContext { get; internal set; }
        public string Arguments { get; }
        public long DeadlineUtcMs { get; }
        public FlowCommittedPhase(string runId, string operationId, string instanceId, string occurrenceId,
            string ticketId, string phaseKey, FlowPhasePurpose purpose, string operation, string payloadJson,
            string contextJson, string arguments, long deadlineUtcMs, Action<Action> afterObservation = null)
        {
            RunId = runId; OperationId = operationId; InstanceId = instanceId; OccurrenceId = occurrenceId;
            TicketId = ticketId; PhaseKey = phaseKey; Purpose = purpose; Operation = operation;
            PayloadJson = payloadJson; _contextJson = contextJson; Arguments = arguments; DeadlineUtcMs = deadlineUtcMs;
            _afterObservation = afterObservation;
        }

        internal System.Collections.Generic.IReadOnlyList<string> ExpectedBusinessErrorCodes { get; set; }

        internal void SetContextFactory(Func<string> factory) => _contextFactory = factory;

        /// <summary>Dispatch once after this callback's observation is durable. Never restored or replayed.</summary>
        public void AfterObservation(Action effect)
        {
            if (effect == null) throw new ArgumentNullException(nameof(effect));
            if (_afterObservation == null) throw new InvalidOperationException("FLOW_PHASE_OBSERVATION_CALLBACK_UNAVAILABLE");
            _afterObservation(effect);
        }
    }

    public sealed class FlowStartReceipt
    {
        public FlowStartStatus Status { get; }
        public string SuiteRunId { get; }
        public string OperationId { get; }
        public string CommitId { get; }
        public string ErrorCode { get; }
        public FlowStartReceipt(FlowStartStatus status, string suiteRunId, string operationId, string commitId, string errorCode = "")
        { Status = status; SuiteRunId = suiteRunId; OperationId = operationId; CommitId = commitId; ErrorCode = errorCode ?? ""; }
    }

    /// <summary>执行器故障的只读副本；历史关联信息不代表活动任务或恢复授权。</summary>
    [Serializable] public sealed class FlowExecutorFailureSnapshot
    {
        public string suiteRunId, operationId, commitId, storagePhase, errorCode, detail, reportDirectory;
    }

    /// <summary>只观察原执行器的故障事实，不读取磁盘或推进恢复。</summary>
    public interface IFlowFailureSnapshotSource
    {
        FlowExecutorFailureSnapshot ReadFailureSnapshot();
    }

    public sealed class FlowControlReceipt
    {
        public string CommandId { get; }
        public bool PendingCommit { get; }
        public FlowControlReceipt(string commandId, bool pendingCommit) { CommandId = commandId; PendingCommit = pendingCommit; }
    }

    /// <summary>Optional capabilities of the same executor. A v1 run never becomes v2 by a cast.</summary>
    public interface IFlowV2Executor
    {
        bool IsV2Execution { get; }
        FlowStartReceipt StartAccepted(FlowAcceptedPlanCheckpoint acceptedPlan, string operationId);
        FlowStartReceipt StartReceipt { get; }
        FlowPhaseRequestReceipt RequestPhase(string runId, string instanceId, FlowPhaseRequest request);
        FlowControlReceipt RequestControl(string commandId, FlowControlCommandKind command);
        FlowResourceRequestReceipt RequestResource(string runId, string instanceId, FlowNativeResourceKind kind, string key, string payloadJson);
        FlowResourceRequestReceipt RequestResourceOperation(string runId, string instanceId, string resourceId, FlowNativeResourceOperation operation);
        FlowNativeResourceObservation ObserveResource(string runId, string instanceId, string resourceId);
        void SaveFixtureSharedValue(string runId, string instanceId, string activationId,
            long expectedRevision, string key, string valueJson);
    }

    public enum FlowStorageStage { BeforePrepare, PreparedBeforePermit, BeforeWrite, AfterWriteBeforeComplete }

    /// <summary>A diagnostic/test gate on the real worker, never a substitute completion Task.</summary>
    public interface IFlowV2ExecutorOwner
    {
        Func<FlowStorageStage, Task> StorageStageGate { get; set; }
        bool StorageWorkPending { get; }
        // Domain-local unaccepted native evidence retained after a failed original Task.
        // This is neither execution result nor permission, and contains no credential/Task.
        FlowNativeResourceObservation UnverifiedNativeObservation { get; }
    }

    /// <summary>Closed resource operations selected and owned by Core, never a business operation string.</summary>
    public enum FlowNativeResourceKind { Capture = 0, Snapshot = 1, Gizmos = 2, Artifact = 3, AssetTransfer = 4, Host = 5, UiSession = 6, UnityTestRun = 7, Workspace = 8, MethodTiming = 9, MethodTrace = 10 }
    public enum FlowNativeResourceOperation {
        Prepare = 0, Acquire = 1, Observe = 2, Release = 3, Verify = 4, Import = 5,
        CloseFrozen = 6, Create = 7, Show = 8, Focus = 9, Bind = 10, Detach = 11, CloseOwned = 12,
        InputSetUp = 13, CreateDevices = 14, EventSetUp = 15, FrameUpdate = 16, Dispose = 17,
        EventTearDown = 18, DestroyDevices = 19, InputTearDown = 20, TestExecute = 21, TestCancel = 22,
        MenuFixtureCreate = 23, MenuInitialize = 24, MenuSetUp = 25, MenuTearDown = 26, MenuShutdown = 27, MenuFixtureDispose = 28
    }

    public sealed class FlowResourceRequestReceipt
    {
        public string ResourceId { get; }
        public bool PendingCommit { get; }
        public FlowResourceRequestReceipt(string resourceId, bool pendingCommit) { ResourceId = resourceId; PendingCommit = pendingCommit; }
    }

    public sealed class FlowNativeResourceRequest
    {
        public string RunId { get; }
        public string OperationId { get; }
        public string InstanceId { get; }
        public string ResourceId { get; }
        public FlowNativeResourceKind Kind { get; }
        public string PayloadJson { get; }
        public long DeadlineUtcMs { get; }
        public FlowNativeResourceRequest(string runId, string operationId, string instanceId, string resourceId,
            FlowNativeResourceKind kind, string payloadJson, long deadlineUtcMs)
        { RunId = runId; OperationId = operationId; InstanceId = instanceId; ResourceId = resourceId; Kind = kind; PayloadJson = payloadJson; DeadlineUtcMs = deadlineUtcMs; }
    }

    /// <summary>Immutable plain native observations; the parent remains the only accepted resource authority.</summary>
    public sealed class FlowNativeResourceObservation
    {
        public string ResourceId { get; }
        public string FactsJson { get; }
        public bool Terminal { get; }
        public bool Verified { get; }
        public string ErrorCode { get; }
        // Transient diagnostic transport only. It is never serialized into parent/session data.
        public Exception NativeError { get; }
        public FlowNativeResourceObservation(string resourceId, string factsJson, bool terminal, bool verified, string errorCode = "", Exception nativeError = null)
        { ResourceId = resourceId; FactsJson = factsJson; Terminal = terminal; Verified = verified; ErrorCode = errorCode ?? ""; NativeError = nativeError; }
    }

    public sealed class FlowCommittedResourcePhase
    {
        public FlowNativeResourceRequest Resource { get; }
        public FlowNativeResourceOperation Operation { get; }
        public string TicketId { get; }
        public string OwnedFactsJson { get; }
        public FlowCommittedResourcePhase(FlowNativeResourceRequest resource, FlowNativeResourceOperation operation,
            string ticketId, string ownedFactsJson)
        { Resource = resource; Operation = operation; TicketId = ticketId; OwnedFactsJson = ownedFactsJson; }
    }

    public interface IFlowV2NativeResources
    {
        // Read-only. Preparation freezes exact native identities/baselines; no Start/Set/Create/Cancel/IO writes.
        FlowNativeResourceObservation Prepare(FlowNativeResourceRequest request);
        FlowNativeResourceObservation Observe(FlowNativeResourceRequest request, string ownedFactsJson);
        // Called solely inside an owner-issued short committed resource scope.
        FlowNativeResourceObservation ExecuteCommitted(FlowCommittedResourcePhase phase, Action checkOriginalOwner);
    }

    /// <summary>Disable recording after original authority expires; does not uninstall or dispatch a new effect.</summary>
    public interface IFlowTraceInstallStep { }

    public interface IFlowV2MethodTimingRevocation
    {
        void DisarmMethodTiming(string caseRunId);
    }

    /// <summary>Frozen file-only resource IO on the original parent's worker. Never calls Unity or Session APIs.</summary>
    public interface IFlowV2NativeResourceWorker
    {
        FlowNativeResourceObservation ExecuteFrozen(FlowCommittedResourcePhase phase, Action checkOriginalOwner);
    }

    public interface IFlowV2NativeResourceAsync
    {
        // The original storage slot retains this actual native Task until termination.
        // The main-thread guard preserves the original owner/fence/deadline through observation awaits.
        // UTF native effects additionally call the strict action guard immediately before dispatch;
        // a Runner-owned mode transition can admit receipts/evidence without admitting new effects.
        // The optional worker guard belongs to this same original slot and fixed phase
        // deadline; only frozen file IO may use it, never Unity or Session APIs.
        // The separate guard permits only exact temporary handles/baselines already owned by
        // this Acquire to be released. It grants no capture, selection, file IO or replay.
        Task<FlowNativeResourceObservation> ExecuteCommittedAsync(FlowCommittedResourcePhase phase,
            Action checkOriginalOwner, Action checkOwnedRelease, Action checkOriginalWorkerOwner = null,
            Action checkOriginalActionAdmission = null);
    }

    /// <summary>Read-only projection of the existing lifecycle owner for one original restore.
    /// Pending retains the original worker slot and deadline; it authorizes no callbacks or replay.</summary>
    public interface IFlowV2RestoreAdmissionHost
    {
        string CheckAcceptedRestoreAdmission(IFlowExecutor executor, FlowPlan plan,
            string expectedServiceLifetime, out bool pending);
    }

    public interface IFlowV2ExecutorHost : IFlowExecutorHost
    {
        string CheckAcceptedPlanAdmission(IFlowExecutor executor, FlowPlan plan);
        string CheckAcceptedObservationAdmission(IFlowExecutor executor, FlowPlan plan);
        string CheckAcceptedActionAdmission(IFlowExecutor executor, FlowAction action, FlowStepMetadata metadata, bool restoring);
        // Captured on the main thread; the returned delegate reads only an explicitly
        // thread-safe projection of the canonical lifecycle owner, never Unity/Session APIs.
        Func<bool> CaptureWorkerEligibility(string serviceLifecycleId, string editorIdentity);
        string EncodeV2SessionFence(FlowV2SessionFence fence);
        FlowV2SessionFence DecodeV2SessionFence(string json);
        IFlowV2NativeResources NativeResources { get; }
    }

    /// <summary>Strict optional acceptance receipt extension implemented by the existing Flow integration.</summary>
    public interface IFlowAcceptanceSessionServices
    {
        string EncodeAcceptanceSession(string baseJson, FlowV2SessionFence fence);
        FlowV2SessionFence DecodeAcceptanceSession(string json, FlowV2SessionFence fence);
    }

    /// <summary>Optional intent in the original acceptance Session receipt; no second cancellation owner.</summary>
    [Serializable] public sealed class FlowAcceptanceCancelIntent
    {
        public int version = 1;
        public string intentId, operationId, suiteRunId, commitId;
        public long deadlineUtcMs, requestedAtUtcMs;
    }

    /// <summary>Immutable origin of the first acceptance, carried in the original Session fence.</summary>
    [Serializable] public sealed class FlowAcceptanceOrigin
    {
        public int version = 1;
        public string suiteRunId, operationId, commitId, serviceLifecycleId, editorIdentity;
        public long deadlineUtcMs;
    }

    /// <summary>Version branch of the original Session key; never decode it through the v1 fence.</summary>
    [Serializable] public sealed class FlowV2SessionFence
    {
        public int storageFormatVersion = 2, phaseProtocolVersion = 1;
        public string suiteRunId, operationId, serviceLifecycleId, editorIdentity;
        public string commitId, predecessorCommitId, storageWorkId, storagePhase;
        public long revision, deadlineUtcMs;
        public string storePath, planHash, predecessorSha256;
        public int predecessorByteCount;
        public bool predecessorExists, prepareDispatched, writePermitted;
        public string preparedSha256;
        public int preparedByteCount;
        public bool storagePending, writeDispatched, storageFailed;
        public string workerIdentity, terminationReceiptId;
        public string callbackClaimId, callbackCommitId, callbackOccurrenceId, callbackPurpose, phaseTicketId;
        public bool callbackDispatched;
        public string errorCode, detail;
        // The codec appends this optional field. No-intent Session bytes keep their old encoding.
        [NonSerialized] public FlowAcceptanceCancelIntent acceptanceCancel;
        [NonSerialized] public FlowAcceptanceOrigin acceptanceOrigin;
        [NonSerialized] public FlowStorageAbortReceipt storageAbort;
        [NonSerialized] public FlowTaskTerminationReceipt taskTermination;
    }

    // Owner-committed logical termination over exact checkpoint bytes. It grants no
    // resource release, retry, callback replay, or renewed IO budget.
    [Serializable] public sealed class FlowTaskTerminationReceipt
    {
        public int version = 1, observedByteCount;
        public string scope, code, detail, status, observedCommitId, observedSha256;
        public string writerIsolation = "Terminated";
        public long observedRevision, finishedAtUtcMs;
    }

    // Optional evidence for abort-only recovery of an interrupted checkpoint transaction.
    // The enclosing fence retains the original attempted commit/work/worker identities.
    [Serializable] public sealed class FlowStorageAbortReceipt
    {
        public int version = 1;
        public string code, observedCommitId, observedSha256;
        public long requestedAtUtcMs, releaseDeadlineUtcMs, reportDeadlineUtcMs;
        public long observedRevision, terminatedAtUtcMs;
        public int observedByteCount;
    }
}
