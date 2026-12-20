using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        private static volatile FlowResetScope s_resetScope;
        private static FlowResetScope ResetScope
        {
            get
            {
                RequireMainThread();
                string lifetime = UPilotServiceLifetime.Id;
                if (s_resetScope == null || s_resetScope.ServiceLifetime != lifetime)
                {
                    string key = "UPilot.Flow.ResetGeneration:" + lifetime;
                    string generation = SessionState.GetString(key, "0");
                    s_resetScope = new FlowResetScope(lifetime, generation, value => {
                        SessionState.SetString(key, value);
                        if (SessionState.GetString(key, "") != value) throw new InvalidOperationException("FLOW_RESET_PERSISTENCE_UNVERIFIED");
                    }, SessionState.GetString(key + ":" + generation, "").Split('\n'), (current, ids) => {
                        string raw = string.Join("\n", ids);
                        SessionState.SetString(key + ":" + current, raw);
                        if (SessionState.GetString(key + ":" + current, "") != raw) throw new InvalidOperationException("FLOW_INTENT_PERSISTENCE_UNVERIFIED");
                    });
                }
                return s_resetScope;
            }
        }
        internal static FlowResetSnapshot ObserveResetBoundary()
        {
            var scope = s_resetScope;
            return scope == null ? null : new FlowResetSnapshot { serviceLifecycleId = scope.ServiceLifetime, generation = scope.Generation };
        }
        internal static string CurrentResetGeneration => ResetScope.Generation;
        internal static Func<bool> CaptureResetEligibility()
        {
            var scope = ResetScope; string generation = scope.Generation;
            return () => scope.Generation == generation && UPilotServiceLifetime.Id == scope.ServiceLifetime;
        }
        internal static void RequireResetEligibility(Func<bool> eligible)
        {
            RequireMainThread();
            if (!eligible()) throw new OperationCanceledException("FLOW_HARD_RESET");
        }
        internal static IDisposable BeginPendingFlow(string id)
        {
            var scope = ResetScope; scope.Begin(id, scope.Generation);
            return new PendingFlow(scope, id);
        }
        private sealed class PendingFlow : IDisposable
        {
            private readonly FlowResetScope _scope;
            private readonly string _id, _generation;
            internal PendingFlow(FlowResetScope scope, string id) { _scope = scope; _id = id; _generation = scope.Generation; }
            public void Dispose() => _scope.End(_id, _generation);
        }
        [Serializable] private sealed class FlowIntentReply
        { public bool ok = true; public string generation, serviceLifecycleId; }
        private static string FlowIntentJson(string action, string id, string generation)
        {
            var scope = ResetScope;
            if (action == "intent_begin") scope.Begin(id, generation);
            else scope.End(id, generation);
            return JsonUtility.ToJson(new FlowIntentReply { generation = scope.Generation, serviceLifecycleId = scope.ServiceLifetime });
        }
        internal static bool HasResettableFlowWork => s_resetScope?.PendingCount > 0
            || FlowUnityNativeResources.HasServiceCaptureIntent
            || !string.IsNullOrEmpty(s_initializationError)
            || (s_executor?.CoreExecutor as IFlowResettableExecutor)?.HasResettableWork == true;

        private static async System.Threading.Tasks.Task PublishFlowResetAsync()
        {
            try { await UPilotBridge.Instance.PublishExecutionStateAsync("flow_hard_reset", System.Threading.CancellationToken.None); }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); } // Heartbeats carry the same committed boundary on reconnect.
        }
        internal static StopReply HardResetAllFlows()
        {
            RequireMainThread();
            var scope = ResetScope;
            var before = ReadResetTarget();
            if (!HasResettableFlowWork) return new StopReply { status = "not_found", targetBefore = before, targetAfter = before,
                executorInitialized = s_executor != null && !s_executor.InitialRecoveryPending && string.IsNullOrEmpty(s_executor.InitialRecoveryError),
                executorError = s_initializationError ?? "" };
            scope.Reset();
            var previous = s_executor;
            s_executor = null;
            s_publishedPresentationRun = "";
            RemoveUpdateSubscription();
            // No Abort/Cancel/Finally/Cleanup and no dependency on the old owner's health.
            var errors = new List<FlowResetResourceError>();
            void Attempt(string stage, Action action)
            {
                try { action(); }
                catch (Exception error)
                {
                    CodingRiver.UPilot.Logger.LogException(error);
                    errors.Add(new FlowResetResourceError { stage = stage, exceptionType = error.GetType().FullName, message = error.Message });
                }
            }
            Attempt("dispose_executor", () => previous?.Dispose());
            Attempt("interrupt_owned_jobs", RuntimeUiAutomationService.InterruptOwnedJobs);
            Attempt("release_owned_resources", () => {
                if (previous != null) previous.ReleaseHardResetResources();
                else FlowUnityNativeResources.ReleaseServiceCaptureIntent();
            });
            try { Attempt("create_executor", () => CreateExecutor(false)); }
            finally { RefreshUpdateSubscription(); }
            _ = PublishFlowResetAsync();
            return new StopReply { changed = true, executionRevoked = true, businessCleanup = "Skipped",
                pendingCaptureSessionId = UPilotConsoleCaptureService.PendingFlowStop,
                status = errors.Count == 0 ? "stopped" : "stopped_with_resource_errors", technicalReleaseErrors = errors.ToArray(),
                targetBefore = before, targetAfter = ReadResetTarget(),
                executorInitialized = s_executor != null && !s_executor.InitialRecoveryPending && string.IsNullOrEmpty(s_executor.InitialRecoveryError),
                executorError = s_initializationError ?? "" };
        }
    }
}
