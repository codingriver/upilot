using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    internal sealed partial class FlowUnityExecutorHost : IFlowOptionalScreenshotHost
    {
        [Serializable] private sealed class ScreenshotReceipt
        {
            public string status = "skipped", reason = "", selector, instanceId, domainGeneration;
            public string[] outputPaths = Array.Empty<string>();
            public bool saved; // Reservation is not completed pixel acquisition.
        }
        public string SubmitOptionalScreenshot(string selector, string path, string runId, string instanceId,
            string contextJson, long deadlineUtcMs, Action requireOriginalOwner)
        {
            var receipt = new ScreenshotReceipt { selector = selector };
            var services = FlowStepServices.Current;
            if (!services.IsAcceptedCallback) throw new InvalidOperationException("FLOW_SCREENSHOT_ORIGINAL_CALLBACK_REQUIRED");
            string lifetime = services.CurrentFlowServiceLifetime;
            var diagnostics = FlowStepDiagnostics.Capture(instanceId);
            void Owner()
            {
                if (!_resetEligible() || FlowStepServices.Current.CurrentFlowServiceLifetime != lifetime)
                    throw new OperationCanceledException("Original screenshot service owner ended.");
                requireOriginalOwner();
            }
            try
            {
                Owner();
                var target = new FastCaptureTarget { Kind = selector, Channels = new[] { "color" } };
                if (selector != "gameView")
                {
                    EditorWindow window;
                    if (selector == "fixtureHost")
                    {
                        var fixture = FlowAuthoringServices.ParseValue(contextJson).Property("fixture");
                        if (fixture == null || fixture.IsNull) { receipt.reason = "fixtureHostUnavailable"; return JsonUtility.ToJson(receipt); }
                        window = services.ResolveReadyFlowUiHost(runId, instanceId, contextJson);
                    }
                    else
                    {
                        string type = selector == "sceneView" ? typeof(SceneView).FullName : selector.Substring(13);
                        var matches = Resources.FindObjectsOfTypeAll<EditorWindow>().Where(w => w != null && w.GetType().FullName == type).ToArray();
                        if (matches.Length != 1)
                        {
                            receipt.reason = matches.Length == 0 ? "targetNotFound" : "targetAmbiguous";
                            return JsonUtility.ToJson(receipt);
                        }
                        window = matches[0];
                    }
                    if (window == null) { receipt.reason = "fixtureHostUnavailable"; return JsonUtility.ToJson(receipt); }
                    target.Kind = window is SceneView ? "sceneView" : "editorWindow";
                    target.InstanceId = UPilotEntityIds.ToWireId(window).ToString(CultureInfo.InvariantCulture);
                    target.DomainGeneration = UPilotWindowDiagnostics.DomainReloadEpoch.ToString(CultureInfo.InvariantCulture);
                    target.FullTypeName = window.GetType().FullName;
                    receipt.instanceId = target.InstanceId; receipt.domainGeneration = target.DomainGeneration;
                }
                var request = new FastCaptureRequest { Targets = new[] { target }, OutputFilePath = path,
                    ExecutionConstraints = new FastCaptureExecutionConstraints { DeadlineUtcMs = deadlineUtcMs, CheckOriginalOwner = Owner,
                        ReturnFailuresToCaller = true } };
                var task = FastCapture.CaptureAndSaveAsync(request, out receipt.outputPaths);
                receipt.status = task.IsCompleted ? task.GetAwaiter().GetResult().Code.ToString() : "pending";
                if (task.IsCompleted) receipt.reason = task.GetAwaiter().GetResult().Message;
                _ = ObserveOptionalScreenshot(task, runId, instanceId, diagnostics);
            }
            catch (Exception error)
            {
                receipt.reason = error.ToString();
                diagnostics.Warning("[UPilot Flow] Optional screenshot target " + instanceId + ": " + error);
            }
            return JsonUtility.ToJson(receipt);
        }
        private static async Task ObserveOptionalScreenshot(Task<FastCaptureResult> task, string runId, string instanceId, FlowStepDiagnostics diagnostics)
        {
            try
            {
                var result = await task;
                if (result.OriginalFailure != null)
                    diagnostics.Warning("[UPilot Flow] Optional screenshot " + runId + "/" + instanceId + " ended " + result.Code + ": " + result.OriginalFailure);
                else if (result.Code == FastCaptureResultCode.Cancelled)
                    diagnostics.Info("[UPilot Flow] Optional screenshot " + runId + "/" + instanceId + " cancelled: " + result.Message);
                else if (result.Cleanup.ResourcesReleased && result.Code != FastCaptureResultCode.Success)
                    diagnostics.Warning("[UPilot Flow] Optional screenshot " + runId + "/" + instanceId + " ended " + result.Code + ": " + result.Message);
                if (!result.Cleanup.ResourcesReleased)
                    diagnostics.Exception(result.Cleanup.OriginalFailure, "[UPilot Flow] Screenshot release unverified " + runId + "/" + instanceId + ": " + JsonUtility.ToJson(result.Cleanup));
            }
            catch (Exception error) { diagnostics.Exception(error); }
        }
    }
}
