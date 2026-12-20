using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Detached observations of terminal checks, never a grant to start or a lifecycle state.</summary>
    [Serializable]
    public sealed class FlowHandoffDiagnostic
    {
        public string contract = "upilot.flow.handoff-diagnostic/2";
        public string code = "", detail = "";
        public string predecessorSuiteRunId = "", predecessorOperationId = "", predecessorCommitId = "";
        public string serviceLifecycleId = "", editorIdentity = "", predecessorStatus = "";
        public long predecessorRevision;
        public bool terminalChecksSatisfied, executionSafetySatisfied, checkpointIntegritySatisfied, reportCompletenessSatisfied;
        // Completeness is a task result. Only current execution/ownership facts block a successor.
        public bool blocksSuccessor;
        public int issueCount;
        public bool issuesTruncated;
        public FlowHandoffIssue[] issues = Array.Empty<FlowHandoffIssue>();

        public FlowHandoffDiagnostic DetachedCopy()
        {
            var copy = (FlowHandoffDiagnostic)MemberwiseClone();
            copy.issues = Array.ConvertAll(issues ?? Array.Empty<FlowHandoffIssue>(), item => item?.DetachedCopy());
            return copy;
        }
    }

    [Serializable]
    public sealed class FlowHandoffIssue
    {
        public string category, code, field, actual, expected;
        public string caseId = "", caseRunId = "";
        public FlowHandoffIssue DetachedCopy() => (FlowHandoffIssue)MemberwiseClone();
    }

    public interface IFlowHandoffDiagnostics
    {
        // Checks the current accepted snapshot only. A passing result does not attest
        // worker termination, file hashes, runtime admission, or grant a successor.
        FlowHandoffDiagnostic GetHandoffDiagnostic();
    }

    public sealed class FlowHandoffRejectedException : InvalidOperationException, IFlowStepFailure
    {
        private readonly FlowHandoffDiagnostic _diagnostic;
        public string Code => _diagnostic.code;
        public FlowHandoffDiagnostic Diagnostic => _diagnostic.DetachedCopy();
        public FlowHandoffRejectedException(FlowHandoffDiagnostic diagnostic)
            : base((diagnostic ?? throw new ArgumentNullException(nameof(diagnostic))).code)
        { _diagnostic = diagnostic.DetachedCopy(); }
        public override string ToString() => base.ToString() + Environment.NewLine + _diagnostic.detail;
    }
}
