using System;
namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor : IFlowControlSnapshotSource, IFlowInitialControlExecutor
    {
        public FlowControlSnapshot ReadControlSnapshot(string suiteRunId, string operationId)
        {
            RequireOwnerThread();
            if (string.IsNullOrEmpty(suiteRunId) || string.IsNullOrEmpty(operationId)
                || _acceptedV2?.suite.suiteRunId != suiteRunId || _acceptedV2.suite.operationId != operationId) return null;
            var failurePause = V2ActiveFailurePauseRecord();
            return new FlowControlSnapshot(_acceptedV2, failurePause?.finishedAtUtcMs ?? 0,
                V2FailurePauseDeadline(failurePause), failurePause == null ? "" : V2RunOptions.PauseTimeoutPolicy);
        }
    }
}
