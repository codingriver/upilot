using System;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        /// <summary>Checks the current original Cleanup callback before each owned technical-resource change.</summary>
        public static void RequireOriginalFlowCleanup(string runId, string instanceId, string serviceLifetime)
        {
            RequireMainThread();
            if (!IsAcceptedCallback || !(s_callback?.Executor is IFlowCallbackCleanupGuard owner))
                throw new InvalidOperationException("FLOW_ORIGINAL_CLEANUP_OWNER_REQUIRED");
            var lifecycle = UPilotMcpServerManager.Instance.LifecycleSnapshot;
            if (!lifecycle.IsReady || lifecycle.ServiceLifetime != serviceLifetime)
                throw new InvalidOperationException("FLOW_SERVICE_LIFETIME_CHANGED");
            owner.RequireOriginalCleanup(runId, instanceId);
            UPilotEditorAutomationService.RequireMutationAllowed();
        }
    }
}
