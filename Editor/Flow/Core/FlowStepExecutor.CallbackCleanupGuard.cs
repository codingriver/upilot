using System;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor : IFlowCallbackCleanupGuard, IFlowPluginResourceReleaseGuard
    {
        public void RequirePluginResourceRelease(string runId, string instanceId)
        {
            RequireOwnerThread();
            if (_suiteStorageDisposed || _v2SafetyStop || _v2FinallyRevoked || _v2Failure != null
                || _acceptedV2?.suite.terminal != false || V2Child?.header.runId != runId
                || V2Child.header.terminal || V2Child.header.finallyFailureAtUtcMs > 0
                || V2Record?.instanceId != instanceId
                || V2Record.stage != "Executing" && V2Record.stage != "Cleaning")
                throw new InvalidOperationException("FLOW_PLUGIN_RESOURCE_OWNER_REVOKED");
            if (_clock() >= V2CurrentDeadline)
                throw new TimeoutException("FLOW_PLUGIN_RESOURCE_ORIGINAL_DEADLINE_EXPIRED");
            // Cancellation revokes new business effects, but not bounded release of acquired resources.
            V2RequireAdmission(false);
        }

        public void RequireOriginalCleanup(string runId, string instanceId)
        {
            var scope = V2RequireWritable(runId, instanceId);
            bool cleanup = scope.Purpose == "Cleanup" || scope.Purpose == "CommittedPhase"
                && scope.Parent.activeChild.phaseReceipts.Any(receipt => receipt.ticketId == scope.ActiveTicket
                    && receipt.occurrenceId == instanceId && receipt.purpose == FlowPhasePurpose.Cleanup.ToString());
            if (!cleanup || scope.Record.stage != "Cleaning" || scope.Record.cleanupStartedAtUtcMs <= 0
                || scope.Parent.activeChild.header.finallyFailureAtUtcMs > 0)
                throw new InvalidOperationException("FLOW_ORIGINAL_CLEANUP_CALLBACK_REQUIRED");
            V2RequireAdmission(true);
        }
    }
}
