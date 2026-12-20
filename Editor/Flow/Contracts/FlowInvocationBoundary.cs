using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Current-call eligibility only; not another execution or service state.</summary>
    public enum FlowInvocationDisposition
    {
        NotRequired = 0, Authorized = 1, Deferred = 2, Revoked = 3,
        // The owned native caller failed and its physical release is not verified.
        ReleaseUnverified = 4
    }

    /// <summary>Immutable copy of identities owned by the original parent. Not persistent authority.</summary>
    public sealed class FlowInvocationIdentity
    {
        public string SuiteRunId { get; }
        public string OperationId { get; }
        public string PlanHash { get; }
        public string ServiceLifecycleId { get; }
        public string EditorIdentity { get; }
        public long DeadlineUtcMs { get; }
        public FlowInvocationIdentity(FlowStepSuiteRun suite)
        {
            if (suite == null) throw new ArgumentNullException(nameof(suite));
            SuiteRunId = suite.suiteRunId; OperationId = suite.operationId; PlanHash = suite.planHash;
            ServiceLifecycleId = suite.serviceLifecycleId; EditorIdentity = suite.editorIdentity; DeadlineUtcMs = suite.deadlineUtcMs;
        }
        public bool Matches(FlowInvocationIdentity other) => other != null && SuiteRunId == other.SuiteRunId
            && OperationId == other.OperationId && PlanHash == other.PlanHash && ServiceLifecycleId == other.ServiceLifecycleId
            && EditorIdentity == other.EditorIdentity && DeadlineUtcMs == other.DeadlineUtcMs;
    }

    /// <summary>Optional host capability; Core does not classify provider IDs or read framework contexts.</summary>
    public interface IFlowInvocationHost
    {
        void BindAcceptedInvocation(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity);
        FlowInvocationDisposition CheckAcceptedInvocation(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity);
    }
    /// <summary>
    /// Optional native caller resource adapter. Only the original executor advances it;
    /// queries cannot launch a Runner. Fixture snapshots and deadlines remain Core-owned.
    /// </summary>
    public interface IFlowManagedInvocationHost : IFlowInvocationHost
    {
        void AdvanceAcceptedInvocation(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity,
            FlowFixtureSnapshot fixtures, bool ending, long now, Action continueOriginalOwner);
        FlowInvocationDisposition CheckScopedInvocation(IFlowExecutor executor, FlowPlan plan,
            FlowInvocationIdentity identity, FlowFixtureSnapshot fixtures);
    }
    public sealed class FlowContinuationObservation
    {
        public FlowStartReceipt Receipt { get; }
        public bool Terminal { get; }
        public string Status { get; }
        public string ErrorCode { get; }
        public bool Unverified => Receipt?.Status == FlowStartStatus.Unverified;
        public FlowContinuationObservation(FlowStartReceipt receipt, bool terminal, string status, string errorCode)
        { Receipt = receipt; Terminal = terminal; Status = status ?? ""; ErrorCode = errorCode ?? ""; }
    }
    /// <summary>Existing public Start and original owner calls only; owns no schedule or deadline.</summary>
    public interface IFlowContinuationClient
    {
        FlowContinuationObservation StartOnce();
        FlowContinuationObservation ContinueOriginal();
        FlowContinuationObservation ObserveOriginal();
    }
}
