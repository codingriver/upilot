using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
namespace CodingRiver.UPilot.Flow
{
    internal static class FlowOptionalScreenshot
    {
        [Serializable] internal sealed class Receipt
        {
            public string[] outputPaths = Array.Empty<string>();
            public string status, operationId, instanceId;
            public bool saved; // false at dispatch; this receipt is never rewritten after Step completion.
        }
        internal static Receipt Submit(EditorWindow window, string instanceId, CancellationToken token)
        {
            var services = FlowStepServices.Current;
            if (!services.IsAcceptedCallback) throw new InvalidOperationException("FLOW_SCREENSHOT_ORIGINAL_CALLBACK_REQUIRED");
            string operationId = services.CallbackOperationId, lifetime = services.CurrentFlowServiceLifetime;
            var diagnostics = FlowStepDiagnostics.Capture(instanceId);
            var receipt = new Receipt { operationId = operationId, instanceId = instanceId, status = "unavailable" };
            if (window == null) return receipt;
            var request = new FastCaptureRequest { Targets = new[] { new FastCaptureTarget { Kind = "editorWindow",
                InstanceId = UPilotEntityIds.ToWireId(window).ToString(CultureInfo.InvariantCulture),
                DomainGeneration = UPilotWindowDiagnostics.DomainReloadEpoch.ToString(CultureInfo.InvariantCulture), FullTypeName = window.GetType().FullName } },
                ExecutionConstraints = new FastCaptureExecutionConstraints { DeadlineUtcMs = services.CallbackExecutionDeadlineUtcMs,
                    CheckOriginalOwner = () => { if (FlowStepServices.Current.CurrentFlowServiceLifetime != lifetime) throw new OperationCanceledException("Original service lifetime ended."); },
                    ReturnFailuresToCaller = true } };
            var task = FastCapture.CaptureAndSaveAsync(request, out receipt.outputPaths, token);
            receipt.status = receipt.outputPaths.Length == 0 ? (task.IsCompleted ? task.GetAwaiter().GetResult().Code.ToString() : "unavailable") : "pending";
            _ = Observe(task, diagnostics);
            return receipt;
        }
        private static async Task Observe(Task<FastCaptureResult> task, FlowStepDiagnostics diagnostics)
        {
            try
            {
                var result = await task;
                if (result.OriginalFailure != null)
                    diagnostics.Warning("[UPilot Flow] Optional screenshot ended " + result.Code + ": " + result.OriginalFailure);
                else if (result.Cleanup.ResourcesReleased && result.Code != FastCaptureResultCode.Success && result.Code != FastCaptureResultCode.Cancelled)
                    diagnostics.Warning("[UPilot Flow] Optional screenshot ended " + result.Code + ": " + result.Message);
                if (!result.Cleanup.ResourcesReleased)
                    diagnostics.Exception(result.Cleanup.OriginalFailure, "[UPilot Flow] Screenshot release unverified: " + JsonUtility.ToJson(result.Cleanup));
            }
            catch (Exception error) { diagnostics.Warning("[UPilot Flow] Optional screenshot observer: " + error); }
        }
    }
}
