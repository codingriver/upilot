using System;
using System.IO;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private static FlowAcceptanceOrigin NewAcceptanceOrigin(FlowStepSuiteRun suite, string commitId) => new FlowAcceptanceOrigin {
            suiteRunId = suite.suiteRunId, operationId = suite.operationId, commitId = commitId,
            serviceLifecycleId = suite.serviceLifecycleId, editorIdentity = suite.editorIdentity, deadlineUtcMs = suite.deadlineUtcMs };

        private static FlowAcceptanceOrigin InheritAcceptanceOrigin(FlowAcceptanceOrigin origin, FlowStepSuiteRun suite)
        {
            if (origin == null) return null; // Historical receipt cannot prove the original commit.
            if (origin.suiteRunId != suite.suiteRunId || origin.operationId != suite.operationId
                || origin.serviceLifecycleId != suite.serviceLifecycleId || origin.editorIdentity != suite.editorIdentity
                || origin.deadlineUtcMs != suite.deadlineUtcMs)
                throw new InvalidDataException("FLOW_ACCEPTANCE_ORIGIN_SUITE_MISMATCH");
            return new FlowAcceptanceOrigin { version = origin.version, suiteRunId = origin.suiteRunId,
                operationId = origin.operationId, commitId = origin.commitId, serviceLifecycleId = origin.serviceLifecycleId,
                editorIdentity = origin.editorIdentity, deadlineUtcMs = origin.deadlineUtcMs };
        }

        private static FlowStartReceipt OriginalAcceptanceReceipt(FlowStartStatus status, FlowV2SessionFence fence, string error = "") =>
            OriginalAcceptanceReceipt(status, fence.suiteRunId, fence.operationId, fence.acceptanceOrigin, error);
        private static FlowStartReceipt OriginalAcceptanceReceipt(FlowStartStatus status, string suite, string operation,
            FlowAcceptanceOrigin origin, string error) => new FlowStartReceipt(origin == null ? FlowStartStatus.Unverified : status,
                suite, operation, origin?.commitId ?? "", origin == null && string.IsNullOrEmpty(error) ? "FLOW_ACCEPTANCE_ORIGIN_UNAVAILABLE" : error);
    }
}
