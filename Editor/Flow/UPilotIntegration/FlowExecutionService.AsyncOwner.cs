using System;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        internal static string RequirePluginCallback(string runId, string instanceId)
        {
            RequireMainThread();
            var executor = WritableExecutor();
            if (!IsAcceptedCallback || s_executor == null || !ReferenceEquals(executor, s_executor.CoreExecutor))
                throw new InvalidOperationException("FLOW_PLUGIN_ORIGINAL_CALLBACK_REQUIRED");
            var state = executor.State;
            if (string.IsNullOrEmpty(runId) || string.IsNullOrEmpty(instanceId) || state == null || state.terminal
                || state.cancelRequested || state.runId != runId || state.cursor < 0 || state.cursor >= state.steps.Count
                || state.steps[state.cursor].instanceId != instanceId || state.steps[state.cursor].stage != "Executing")
                throw new InvalidOperationException("FLOW_PLUGIN_OCCURRENCE_MISMATCH");
            // Check the same original deadline/lifetime guard used by asynchronous Step continuations.
            CaptureOriginalAsyncOwner(runId, instanceId)();
            var activity = GetCurrentSnapshot();
            if (!activity.initialized || !activity.busy || activity.run == null || activity.run.runId != runId)
                throw new InvalidOperationException("FLOW_PLUGIN_ACTIVITY_MISMATCH");
            return runId;
        }

        internal static Action CaptureOriginalAsyncOwner(string runId, string instanceId)
        {
            RequireMainThread();
            if (!IsAcceptedCallback) throw new InvalidOperationException("FLOW_ORIGINAL_CALLBACK_REQUIRED");
            var original = s_callback.Executor;
            string operation = original.OperationId, lifetime = CurrentFlowServiceLifetime;
            long deadline = original.ExecutionDeadlineUtcMs;
            var eligible = CaptureResetEligibility();
            return () => {
                RequireMainThread();
                if (!eligible() || CurrentFlowServiceLifetime != lifetime || original.OperationId != operation)
                    throw new OperationCanceledException("Original asynchronous Flow owner was revoked.");
                if (deadline <= 0 || ClockNow >= deadline)
                    throw new TimeoutException("Original asynchronous Flow deadline expired.");
                var state = original.State;
                if (state == null || state.runId != runId || state.terminal || state.cancelRequested
                    || state.cursor < 0 || state.cursor >= state.steps.Count || state.steps[state.cursor].instanceId != instanceId
                    || state.steps[state.cursor].stage != "Executing")
                    throw new OperationCanceledException("Original asynchronous Flow occurrence ended.");
            };
        }

        internal static long RemainingPluginMilliseconds(string runId, string instanceId)
        {
            RequirePluginCallback(runId, instanceId);
            return Math.Max(0, s_callback.Executor.ExecutionDeadlineUtcMs - ClockNow);
        }

        internal static Action CapturePluginResourceRelease(string runId, string instanceId)
        {
            RequirePluginCallback(runId, instanceId);
            var original = s_callback.Executor;
            var guard = original as IFlowPluginResourceReleaseGuard
                ?? throw new InvalidOperationException("FLOW_PLUGIN_RESOURCE_GUARD_UNAVAILABLE");
            string operation = original.OperationId, lifetime = CurrentFlowServiceLifetime;
            var eligible = CaptureResetEligibility();
            return () => {
                RequireMainThread();
                if (!eligible() || CurrentFlowServiceLifetime != lifetime || original.OperationId != operation)
                    throw new InvalidOperationException("FLOW_PLUGIN_RESOURCE_OWNER_REVOKED");
                guard.RequirePluginResourceRelease(runId, instanceId);
            };
        }
    }
}
namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration : CodingRiver.UPilot.Flow.IFlowAsyncOwnerServices
    {
        public Action CaptureOriginalOwner(string runId, string instanceId) =>
            CodingRiver.UPilot.Flow.FlowExecutionService.CaptureOriginalAsyncOwner(runId, instanceId);
    }
}
