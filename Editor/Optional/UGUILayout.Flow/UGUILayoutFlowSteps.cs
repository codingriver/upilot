// SPDX-License-Identifier: MIT
using System;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.UGUILayout
{
    public abstract class UGUILayoutFlowStepBase : FlowObjectStepBase, IFlowStepMetadataProvider
    {
        protected PackageOperationFailures Failures { get; private set; }
        protected IDisposable Authorize(FlowStepContext context)
        {
            var diagnostics = FlowStepDiagnostics.Capture(context.InstanceId);
            Failures = new PackageOperationFailures(diagnostics.Exception, diagnostics.Error);
            return UGUILayoutRuntime.AuthorizeOwnedWork(context.RunId, context.InstanceId, Failures);
        }

        protected async Task<T> ObserveTaskFailure<T>(Task<T> task, string operation)
        {
            var failures = Failures;
            try { return await task; }
            catch (Exception error) when (!(error is OperationCanceledException))
            { failures.Record(error, operation); throw; }
        }

        FlowStepMetadata IFlowStepMetadataProvider.DescribeMetadata()
        {
            var metadata = DescribeMetadata();
            metadata.focus = new FlowFocusMetadata { osForeground = "notRequired", unityView = "notRequired", control = "notRequired",
                inputPath = this is UGUILayoutCaptureStep ? "owned-preview-scene-camera" : "explicit-ugui-semantic-or-observation", replayPolicy = "none", recoveryLimit = 0,
                notes = "Explicit object identities and the original Flow owner; no Selection, keyboard events, focus acquisition or action replay." };
            return metadata;
        }
    }
    [FlowStep("upilot.ugui.preview", Subtitle = "UGUI 布局预览", Description = "冻结明确对象和布局参数；不修改业务对象。")]
    public sealed class UGUILayoutPreviewStep : UGUILayoutFlowStepBase
    {
        private Task<LayoutPlanView> task;
        protected override string[] AllowedModes => new[] { "edit" };
        protected override string PhasePrefix => "ugui.preview";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema()
            .StringArray("targets", Array.Empty<string>(), maxItems: 200)
            .String("operation", "align", allowed: new[] { "align", "distribute", "resize", "move" })
            .String("axis", "x", allowed: new[] { "x", "y", "both" }).String("edge", "min", allowed: new[] { "min", "center", "max" })
            .String("space", "parent", allowed: new[] { "parent", "canvas", "explicitRect" }).String("spaceId", "")
            .String("reference", "selectionBounds", allowed: new[] { "selectionBounds", "activeTarget", "explicitRect" }).String("referenceId", "")
            .String("mode", "centers").String("resizeAnchor", "pivot", allowed: new[] { "pivot", "min", "center", "max" })
            .Number("x", 0).Number("y", 0).Number("width", 100).Number("height", 100).Number("gap", 0)
            .Boolean("allowOverlap", false).String("persistencePolicy", "respectStage", allowed: new[] { "respectStage", "editOnly" });
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("planId").String("token").String("previewJson", maxLength: 1048576);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var json = context.Arguments.ToJson(); var request = JsonUtility.FromJson<LayoutRequest>(json);
            request.schemaVersion = 1; request.parameters = JsonUtility.FromJson<LayoutParameters>(json); request.requestId = Guid.NewGuid().ToString("D");
            using (Authorize(context)) task = ObserveTaskFailure(UGUILayoutRuntime.PreviewAsync(request), "UGUI preview");
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (task == null || !task.IsCompleted) return;
            if (task.IsCanceled || task.IsFaulted)
            {
                var error = Failures?.Failure ?? task.Exception?.GetBaseException();
                Fail("UGUI_PREVIEW_FAILED", error?.Message ?? "Preview cancelled", "", error, Failures?.WasReported(error) == true);
                return;
            }
            var result = task.Result; context.PublishOutput("planId", result.planId); context.PublishOutput("token", result.token); context.PublishOutput("previewJson", JsonUtility.ToJson(result)); Succeed();
        }
    }
    [FlowStep("upilot.ugui.apply", Subtitle = "应用冻结的 UGUI 计划", Description = "只提交一次原计划，不重新选择目标或重算参数。")]
    public sealed class UGUILayoutApplyStep : UGUILayoutFlowStepBase
    {
        private Task<LayoutResult> task;
        protected override string[] AllowedModes => new[] { "edit" };
        protected override string PhasePrefix => "ugui.apply";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("planId", required: true).String("token", required: true);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("requestId").String("resultJson", maxLength: 1048576);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var request = new LayoutApplyRequest { requestId = Guid.NewGuid().ToString("D"), planId = context.Arguments.String("planId"), token = context.Arguments.String("token") };
            context.SaveCheckpoint(FlowJsonValue.EmptyObject.With("requestId", FlowJsonValue.From(request.requestId)));
            using (Authorize(context)) task = ObserveTaskFailure(UGUILayoutRuntime.ApplyAsync(request), "UGUI apply");
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (task == null || !task.IsCompleted) return;
            if (task.IsCanceled || task.IsFaulted)
            {
                var error = Failures?.Failure ?? task.Exception?.GetBaseException();
                Fail("UGUI_APPLY_FAILED", error?.Message ?? "Apply cancelled", "", error,
                    Failures?.WasReported(error) == true || Failures?.TerminalErrorReported == true);
                return;
            }
            var result = task.Result;
            void Publish() { context.PublishOutput("requestId", result.requestId); context.PublishOutput("resultJson", JsonUtility.ToJson(result)); }
            if (result.status == "completed") { Publish(); Succeed(); return; }
            TrySaveFailureReceipt(context.InstanceId, "Publish UGUI apply failure receipt", Publish);
            var original = Failures?.Failure;
            Fail("UGUI_APPLY_FAILED", result.message, JsonUtility.ToJson(result), original,
                Failures?.WasReported(original) == true || Failures?.TerminalErrorReported == true);
        }
    }
    [FlowStep("upilot.ugui.assert_rect", Subtitle = "断言 UGUI 矩形", Description = "在明确参考矩形空间内校验目标四角 AABB，不按名称重查。")]
    public sealed class UGUILayoutAssertRectStep : UGUILayoutFlowStepBase, IFlowReadOnlyStep
    {
        protected override string PhasePrefix => "ugui.assert_rect";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("targetId", required: true).String("spaceId", required: true)
            .Number("x", 0).Number("y", 0).Number("width", 100).Number("height", 100).Number("tolerance", .01, 0, 100);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var a = context.Arguments; var actual = UGUILayoutGeometry.Bounds(UGUILayoutIdentity.Rect(a.String("targetId")), UGUILayoutIdentity.Rect(a.String("spaceId")));
            double tolerance = a.Number("tolerance");
            if (Math.Abs(actual.x - a.Number("x")) <= tolerance && Math.Abs(actual.y - a.Number("y")) <= tolerance && Math.Abs(actual.width - a.Number("width")) <= tolerance && Math.Abs(actual.height - a.Number("height")) <= tolerance) Succeed();
            else Fail("UGUI_RECT_MISMATCH", "Rectangle differs from expected AABB.", actual.ToString());
        }
    }
    [FlowStep("upilot.ugui.capture", Subtitle = "UGUI 离屏 PNG", Description = "在原 Flow owner 下调用 FastCapture，仅观察原请求并验证清理。")]
    public sealed class UGUILayoutCaptureStep : UGUILayoutFlowStepBase
    {
        private string id;
        protected override bool OwnsTransientResource => true;
        protected override string[] AllowedModes => new[] { "edit" };
        protected override string PhasePrefix => "ugui.capture";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("rootId", required: true).String("outputPath", "")
            .Integer("pixelWidth", 1024, 16, 4096).Integer("pixelHeight", 1024, 16, 4096);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("requestId").String("resultJson", maxLength: 1048576).Boolean("resourcesReleased");
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            id = Guid.NewGuid().ToString("D"); context.SaveCheckpoint(FlowJsonValue.EmptyObject.With("requestId", FlowJsonValue.From(id)));
            var request = new LayoutRequest { requestId = id, targets = new[] { context.Arguments.String("rootId") }, parameters = new LayoutParameters {
                outputPath = context.Arguments.String("outputPath"), pixelWidth = (int)context.Arguments.Integer("pixelWidth"), pixelHeight = (int)context.Arguments.Integer("pixelHeight") } };
            using (Authorize(context)) UGUILayoutRuntime.StartCapture(request, phase.DeadlineUtcMs);
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            var result = UGUILayoutRuntime.CaptureStatus(id); if (result.status == "running") return;
            void Publish()
            {
                context.PublishOutput("requestId", id);
                context.PublishOutput("resultJson", JsonUtility.ToJson(result));
                context.PublishOutput("resourcesReleased", result.cleanup == "verified");
            }
            if (result.status == "completed" && result.cleanup == "verified" && result.sha256.Length == result.paths.Length && result.paths.Length > 0)
            { Publish(); Succeed(); return; }
            TrySaveFailureReceipt(context.InstanceId, "Publish UGUI capture failure receipt", Publish);
            var error = Failures?.Failure;
            Fail("UGUI_CAPTURE_INCOMPLETE", result.message, JsonUtility.ToJson(result), error,
                Failures?.WasReported(error) == true || Failures?.TerminalErrorReported == true);
        }
        public override void Cancel(FlowStepContext context) { if (id != null) UGUILayoutRuntime.CancelCapture(id); base.Cancel(context); }
        public override string Cleanup(FlowStepContext context)
        { if (id != null && UGUILayoutRuntime.CancelCapture(id).status == "running") return ResultJson("Running"); return base.Cleanup(context); }
        protected override void Release(FlowCommittedPhase phase)
        {
            if (id != null && UGUILayoutRuntime.CaptureStatus(id).cleanup != "verified")
                FailRelease(FailureCode, "UGUI_CAPTURE_RELEASE_UNVERIFIED", Failures?.Cleanup, Failures?.WasReported(Failures.Cleanup) == true);
        }
    }
}
