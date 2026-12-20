using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.fast_capture", Subtitle = "截图并等待保存", Description = "直接调用 FastCapture，等待原截图任务保存并释放资源；支持显式相机、窗口、区域和彩色/深度通道。")]
    public sealed class FastCaptureStep : FlowObjectStepBase
    {
        private Task<FastCaptureResult> _capture;
        private CancellationTokenSource _cancel;
        protected override bool OwnsTransientResource => true;
        protected override string FailureCode => "FLOW_FASTCAPTURE_FAILED";
        // PascalCase deliberately matches the public FastCaptureRequest DTO and Bridge request.
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema()
            .Integer("ContractVersion", 1, min: 1, max: 1)
            .ObjectArray("Targets", new FlowArgumentSchema()
                .String("TargetId").String("Kind", "camera")
                .String("InstanceId").String("DomainGeneration").String("FullTypeName").String("Title")
                .String("HierarchyPath").String("ExactName").String("CameraName")
                .Integer("TargetDisplay", 0, min: 0).Integer("Width", 1280, min: 1).Integer("Height", 720, min: 1)
                .StringArray("Channels", new[] { "color" }, minItems: 1, maxItems: 3)
                .Boolean("DepthPreview", false).Boolean("RequireContentRect", false), 1, 16, required: true)
            .String("CompletionPolicy", "allOrNothing", allowed: new[] { "allOrNothing", "bestEffort" })
            .Object("Region", new FlowArgumentSchema().Integer("X", 0, min: 0).Integer("Y", 0, min: 0)
                .Integer("Width", min: 1, required: true).Integer("Height", min: 1, required: true))
            .String("OutputFilePath").String("OutputDirectory")
            .Object("PixelPolicy", new FlowArgumentSchema().Boolean("RequireVerifiedPixels", true)
                .Boolean("AllowFallback", false).Boolean("AllowOcclusionSensitive", false).Boolean("AllowStaleFrame", false)
                .Integer("MaxStaleFrameAgeMs", 0, min: 0));
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema()
            .String("resultCode").StringArray("savedPaths", maxItems: 64).String("resultJson", maxLength: 1048576).Boolean("resourcesReleased");
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var args = context.Arguments;
            var request = JsonUtility.FromJson<FastCaptureRequest>(args.ToJson());
            // JsonUtility can materialize omitted optional reference fields; omission is meaningful.
            if (!args.Contains("Region")) request.Region = null;
            if (!args.Contains("PixelPolicy")) request.PixelPolicy = new FastCapturePixelPolicy();
            var services = FlowStepServices.Current;
            var owner = services as IFlowAsyncOwnerServices
                ?? throw new InvalidOperationException("FLOW_ASYNC_OWNER_UNAVAILABLE");
            request.ExecutionConstraints = new FastCaptureExecutionConstraints {
                DeadlineUtcMs = services.CallbackExecutionDeadlineUtcMs,
                CheckOriginalOwner = owner.CaptureOriginalOwner(phase.RunId, phase.InstanceId),
                ReturnFailuresToCaller = true
            };
            _cancel = new CancellationTokenSource();
            var diagnostics = FlowStepDiagnostics.Capture(phase.InstanceId);
            _capture = ObserveCaptureFaults(FastCapture.CaptureAndSaveAsync(request, out _, _cancel.Token), diagnostics);
            SaveCheckpoint(phase.RunId, phase.InstanceId, "{\"submitted\":true}");
        }
        // After a deadline or a hard Finally failure, the executor may never call Observe or Release.
        // This observer only reports the original result and carries its frozen occurrence coordinates.
        private static async Task<FastCaptureResult> ObserveCaptureFaults(Task<FastCaptureResult> capture, FlowStepDiagnostics diagnostics)
        {
            var result = await capture;
            if (result.OriginalFailure != null)
                diagnostics.Exception(result.OriginalFailure, "FLOW_FASTCAPTURE_" + result.Code.ToString().ToUpperInvariant());
            if (result.Cleanup.OriginalFailure != null)
                diagnostics.Exception(result.Cleanup.OriginalFailure, "FLOW_FASTCAPTURE_FAILED: Screenshot release unverified.");
            return result;
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (_capture == null) throw new FlowStepException("FLOW_FASTCAPTURE_TASK_UNKNOWN", "Original capture task cannot be replayed.");
            if (!_capture.IsCompleted) return;
            var result = _capture.GetAwaiter().GetResult();
            string json = JsonUtility.ToJson(result);
            void PublishResult()
            {
                SaveCheckpoint(phase.RunId, phase.InstanceId, json);
                Output(phase, "resultCode", result.Code.ToString());
                OutputJson(phase, "savedPaths", FlowPlanBuilder.Json(result.SavedPaths));
                Output(phase, "resultJson", json);
                Output(phase, "resourcesReleased", result.Cleanup.ResourcesReleased);
            }
            if (result.Code == FastCaptureResultCode.Success && result.Cleanup.ResourcesReleased) { PublishResult(); Succeed(); }
            else
            {
                TrySaveFailureReceipt(phase.InstanceId, "Persisting the failed FastCapture result", PublishResult);
                var error = result.OriginalFailure ?? result.Cleanup.OriginalFailure;
                Fail("FLOW_FASTCAPTURE_" + result.Code.ToString().ToUpperInvariant(), result.Message, json, error, reported: error != null);
            }
        }
        public override void Cancel(FlowStepContext context) { _cancel?.Cancel(); base.Cancel(context); }
        public override string Cleanup(FlowStepContext context)
        {
            _cancel?.Cancel();
            if (_capture != null && !_capture.IsCompleted) return ResultJson("Running");
            return base.Cleanup(context);
        }
        protected override void Release(FlowCommittedPhase phase)
        {
            _cancel?.Cancel();
            if (_capture != null)
            {
                if (!_capture.IsCompleted) throw new InvalidOperationException("FastCapture task release is pending.");
                var result = _capture.GetAwaiter().GetResult();
                if (!result.Cleanup.ResourcesReleased)
                    FailRelease(FailureCode, JsonUtility.ToJson(result.Cleanup), result.Cleanup.OriginalFailure,
                        reported: result.Cleanup.OriginalFailure != null);
            }
            _cancel?.Dispose(); _cancel = null;
        }
    }
}
