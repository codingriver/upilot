// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Rendering
{
    /// <summary>Actual focus metadata for semantic APIs, explicit targets and offscreen rendering.</summary>
    public abstract class RenderingFlowStepBase : FlowObjectStepBase, IFlowStepMetadataProvider
    {
        protected static PackageOperationFailures CaptureFailures(FlowStepContext context)
        {
            var diagnostics = FlowStepDiagnostics.Capture(context.InstanceId);
            return new PackageOperationFailures(diagnostics.Exception, diagnostics.Error);
        }
        public new FlowStepMetadata DescribeMetadata()
        {
            var metadata = base.DescribeMetadata();
            metadata.focus = new FlowFocusMetadata { osForeground = "notRequired", unityView = "notRequired", control = "notRequired", recoveryLimit = 0,
                inputPath = "rendering-semantic-or-observation", replayPolicy = "none", notes = "Direct read-only facts or owned rendering APIs. Explicit camera/SceneView identity does not acquire OS, view or control focus. No keyboard input and no replay." };
            return metadata;
        }
        protected static FlowJsonValue RequestCheckpoint(string id, string lifetime) => FlowJsonValue.EmptyObject
            .With("requestId", FlowJsonValue.From(id)).With("serviceLifetime", FlowJsonValue.From(lifetime))
            .With("domainId", FlowJsonValue.From(RenderingFacts.DomainId));
        protected string RestoreInterrupted(FlowStepContext context, string code)
        {
            var checkpoint = context.Checkpoint;
            string requestId = checkpoint?.Kind == "object" ? checkpoint.String("requestId") : "";
            string lifetime = checkpoint?.Kind == "object" ? checkpoint.String("serviceLifetime") : "";
            string domain = checkpoint?.Kind == "object" ? checkpoint.String("domainId") : "";
            string reason = "Original rendering request cannot be restored; no Start, sampling or resource-release replay. requestId=" + requestId
                + "; serviceLifetime=" + lifetime + "; domainId=" + domain;
            Fail(code, reason, checkpoint?.ToJson() ?? "{}");
            return RestoreResultJson("Unsupported", code);
        }
    }
    internal static class RenderingFlowOwner
    {
        internal static RenderingAuthorization From(FlowStepContext context, string id, long deadline) => new() {
            parentRunId = context.RunId, caseActivation = context.Case.ActivationId, occurrenceId = context.InstanceId, resourceId = id, originalDeadlineUtcMs = deadline };
        internal static Action Cleanup(FlowStepContext context, string lifetime) => () => FlowStepServices.Current.RequireOriginalFlowCleanup(context.RunId, context.InstanceId, lifetime);
    }
    [FlowStep("upilot.rendering.scan", Subtitle = "只读渲染诊断", Description = "冻结明确范围，分帧采集共享资源事实与保守合批推断；不修改Renderer和资产。")]
    public sealed class RenderingScanStep : RenderingFlowStepBase
    {
        private PackageOperationFailures _failures;
        private string _id;
        private string _lifetime;
        protected override bool OwnsTransientResource => true;
        protected override string PhasePrefix => "rendering.scan";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema()
            .String("scope", "CurrentScene", allowed: new[] { "CurrentScene", "LoadedScenes", "SelectedRoot", "AssetFolder" }).String("folder", "Assets")
            .String("rootGlobalObjectId", "").String("rootWireId", "").String("domainId", "").String("cameraGlobalObjectId", "").String("cameraWireId", "")
            .Boolean("includeInactive", true).Boolean("includeDisabled", true).Integer("timeoutSeconds", 120, 30, 600)
            .Integer("maxCandidates", 10000, 1, 10000).Integer("maxFindings", 50000, 1, 50000).Boolean("requireComplete", true);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("requestId").String("snapshotId").String("coverage").Integer("rendererCount").Integer("meshCount").Integer("findingCount");
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            string id = Guid.NewGuid().ToString("D"); var request = new RenderingScanRequest(); JsonUtility.FromJsonOverwrite(context.Arguments.ToJson(), request);
            request.requestId = id; request.authorization = RenderingFlowOwner.From(context, id, phase.DeadlineUtcMs);
            request.timeoutSeconds = RenderingDiagnosticService.ClampOwnerBudget(request.authorization, request.timeoutSeconds, 30);
            _lifetime = FlowStepServices.Current.CurrentFlowServiceLifetime;
            _failures = CaptureFailures(context);
            RenderingDiagnosticService.Start(request, _failures); _id = id; context.SaveCheckpoint(RequestCheckpoint(_id, _lifetime));
        }
        public override string Restore(FlowStepContext context) => RestoreInterrupted(context, "RENDERING_SCAN_INTERRUPTED");
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            var status = RenderingDiagnosticService.Status(_id); if (!status.terminal) return;
            if (status.status != "completed" || status.cleanup != "verified" || context.Arguments.Boolean("requireComplete") && status.coverage != "complete")
            {
                var error = _failures.Failure;
                Fail("RENDERING_SCAN_INCOMPLETE", "Scan did not establish requested coverage and cleanup.", JsonUtility.ToJson(status), error,
                    _failures.WasReported(error) || _failures.TerminalErrorReported);
                return;
            }
            var snapshot = RenderingDiagnosticService.Snapshot(_id);
            context.PublishOutput("requestId", _id); context.PublishOutput("snapshotId", snapshot.snapshotId); context.PublishOutput("coverage", status.coverage);
            context.PublishOutput("rendererCount", status.rendererCount); context.PublishOutput("meshCount", status.meshCount); context.PublishOutput("findingCount", status.findingCount); Succeed();
        }
        public override void Cancel(FlowStepContext context) { if (_id != null) RenderingDiagnosticService.Cancel(_id); base.Cancel(context); }
        protected override void Release(FlowCommittedPhase phase)
        {
            if (_id != null && RenderingDiagnosticService.CleanupFlow(_id, RenderingFlowOwner.Cleanup(phase.StepContext, _lifetime)).cleanup != "verified")
                FailRelease(FailureCode, "Rendering scan cleanup unverified.", _failures.Cleanup, _failures.WasReported(_failures.Cleanup) || _failures.TerminalErrorReported);
        }
    }
    [FlowStep("upilot.rendering.assert", Subtitle = "渲染诊断结果断言", Description = "只读取原扫描快照，按规则/严重度计数；要求完整coverage，不重新扫描。")]
    public sealed class RenderingAssertStep : RenderingFlowStepBase, IFlowReadOnlyStep
    {
        protected override string PhasePrefix => "rendering.assert";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("requestId", required: true, minLength: 36, maxLength: 36)
            .String("ruleId", "").String("severity", "", allowed: new[] { "", "info", "warning", "error" }).Integer("maximumCount", 0, 0, 50000);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Integer("count").String("snapshotId");
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var data = RenderingDiagnosticService.Snapshot(context.Arguments.String("requestId"));
            if (data.status.status != "completed" || data.status.coverage != "complete" || data.status.cleanup != "verified") throw new InvalidOperationException("Assertion requires complete successful original scan coverage.");
            string rule = context.Arguments.String("ruleId"), severity = context.Arguments.String("severity");
            int count = data.findings.Count(x => (rule == "" || x.ruleId == rule) && (severity == "" || x.severity == severity));
            context.PublishOutput("count", count); context.PublishOutput("snapshotId", data.snapshotId);
            if (count <= context.Arguments.Integer("maximumCount")) Succeed(); else Fail("RENDERING_ASSERT_COUNT", "Finding count exceeded the explicit maximum.", count.ToString());
        }
    }
    [FlowStep("upilot.rendering.sample", Subtitle = "隔离渲染实验", Description = "在已经进入的PlayMode中建立自有样例，复用原Profiler owner；预热、采样、报告与释放受同一预算约束。")]
    public sealed class RenderingSampleStep : RenderingFlowStepBase
    {
        private PackageOperationFailures _failures;
        private string _id;
        private string _lifetime;
        protected override string[] AllowedModes => new[] { "play" };
        protected override bool OwnsTransientResource => true;
        protected override string PhasePrefix => "rendering.sample";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("mode", "instancing", allowed: new[] { "baseline", "static", "instancing" })
            .String("geometry", "triangle", allowed: new[] { "triangle", "quad" }).Integer("instanceCount", 100, 1, 5000).Integer("warmupFrames", 60, 1, 3600)
            .Integer("sampleFrames", 300, 1, 3600).Integer("rounds", 3, 1, 10).Integer("timeoutSeconds", 120, 30, 600).StringArray("markerNames", Array.Empty<string>(), maxItems: 64);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("requestId").String("resultJson", maxLength: 1048576).Boolean("resourcesReleased");
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            string id = Guid.NewGuid().ToString("D"); var request = new RenderingSampleRequest(); JsonUtility.FromJsonOverwrite(context.Arguments.ToJson(), request);
            request.requestId = id; request.authorization = RenderingFlowOwner.From(context, id, phase.DeadlineUtcMs);
            request.timeoutSeconds = RenderingDiagnosticService.ClampOwnerBudget(request.authorization, request.timeoutSeconds, 30);
            _lifetime = FlowStepServices.Current.CurrentFlowServiceLifetime;
            _failures = CaptureFailures(context);
            RenderingSampleService.Start(request, _failures); _id = id; context.SaveCheckpoint(RequestCheckpoint(_id, _lifetime));
        }
        public override string Restore(FlowStepContext context) => RestoreInterrupted(context, "RENDERING_SAMPLE_INTERRUPTED");
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            var status = RenderingSampleService.Status(_id); if (!status.terminal) return;
            void Publish()
            {
                context.PublishOutput("requestId", _id);
                context.PublishOutput("resultJson", JsonUtility.ToJson(status));
                context.PublishOutput("resourcesReleased", status.cleanup == "verified");
            }
            if (status.status == "completed" && status.cleanup == "verified") { Publish(); Succeed(); return; }
            TrySaveFailureReceipt(context.InstanceId, "Publish rendering sample failure receipt", Publish);
            var error = _failures?.Failure;
            Fail("RENDERING_SAMPLE_FAILED", status.reason, JsonUtility.ToJson(status), error,
                _failures?.WasReported(error) == true || _failures?.TerminalErrorReported == true);
        }
        public override void Cancel(FlowStepContext context) { if (_id != null) RenderingSampleService.Cancel(_id); base.Cancel(context); }
        public override string Cleanup(FlowStepContext context)
        {
            if (_id != null) { var value = RenderingSampleService.CleanupFlow(_id, RenderingFlowOwner.Cleanup(context, _lifetime)); if (!value.terminal) return ResultJson("Running"); }
            return base.Cleanup(context);
        }
        protected override void Release(FlowCommittedPhase phase)
        {
            if (_id != null && RenderingSampleService.Status(_id).cleanup != "verified")
                FailRelease(FailureCode, "Rendering sample release remains unverified.", _failures?.Cleanup,
                    _failures?.WasReported(_failures.Cleanup) == true || _failures?.TerminalErrorReported == true);
        }
    }
    [FlowStep("upilot.rendering.overlay", Subtitle = "捕获Bounds叠加", Description = "向明确SceneView显示历史Bounds，租约到期或清理时解除自己的回调；不修改全局Gizmos。")]
    public sealed class RenderingOverlayStep : RenderingFlowStepBase
    {
        private PackageOperationFailures _failures;
        private string _id;
        private string _lifetime;
        protected override bool OwnsTransientResource => true;
        protected override string PhasePrefix => "rendering.overlay";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("scanId", required: true, minLength: 36, maxLength: 36)
            .String("windowWireId", required: true, minLength: 1).String("domainId", required: true, minLength: 1).String("objectKey", "").Integer("timeoutSeconds", 60, 5, 300);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("overlayId").Boolean("resourcesReleased");
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            string id = Guid.NewGuid().ToString("D"); var request = new RenderingOverlayRequest();
            JsonUtility.FromJsonOverwrite(context.Arguments.ToJson(), request); request.requestId = id;
            request.authorization = RenderingFlowOwner.From(context, id, phase.DeadlineUtcMs);
            request.timeoutSeconds = RenderingDiagnosticService.ClampOwnerBudget(request.authorization, request.timeoutSeconds, 5);
            _lifetime = FlowStepServices.Current.CurrentFlowServiceLifetime;
            _failures = CaptureFailures(context);
            RenderingOverlayService.Start(request, _failures); _id = id;
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            var value = RenderingOverlayService.Status(_id); if (!value.terminal) return;
            void Publish() { context.PublishOutput("overlayId", _id); context.PublishOutput("resourcesReleased", value.cleanup == "verified"); }
            if (value.cleanup == "verified") { Publish(); Succeed(); return; }
            TrySaveFailureReceipt(context.InstanceId, "Publish rendering overlay release receipt", Publish);
            Fail("RENDERING_OVERLAY_RELEASE", value.reason, "", _failures.Cleanup, _failures.TerminalErrorReported || _failures.WasReported(_failures.Cleanup));
        }
        public override void Cancel(FlowStepContext context) { if (_id != null) RenderingOverlayService.Stop(_id); base.Cancel(context); }
        protected override void Release(FlowCommittedPhase phase)
        {
            if (_id != null && RenderingOverlayService.CleanupFlow(_id, RenderingFlowOwner.Cleanup(phase.StepContext, _lifetime)).cleanup != "verified")
                FailRelease(FailureCode, "Rendering overlay release unverified.", _failures.Cleanup, _failures.TerminalErrorReported || _failures.WasReported(_failures.Cleanup));
        }
    }
    [FlowStep("upilot.rendering.compare", Subtitle = "原测量兼容比较", Description = "在同一域中比较两个原sample；不重采样，不兼容环境或单位不给delta。")]
    public sealed class RenderingCompareStep : RenderingFlowStepBase, IFlowReadOnlyStep
    {
        protected override string PhasePrefix => "rendering.compare";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("firstRequestId", required: true, minLength: 36, maxLength: 36).String("secondRequestId", required: true, minLength: 36, maxLength: 36);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Boolean("comparable").String("resultJson", maxLength: 1048576);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var result = RenderingSampleComparison.Compare(new RenderingCompareRequest { firstRequestId = context.Arguments.String("firstRequestId"), secondRequestId = context.Arguments.String("secondRequestId") });
            context.PublishOutput("comparable", result.comparable); context.PublishOutput("resultJson", JsonUtility.ToJson(result));
            if (result.comparable) Succeed(); else Fail("RENDERING_COMPARISON_INCOMPATIBLE", string.Join(", ", result.mismatches), JsonUtility.ToJson(result));
        }
    }
    [FlowStep("upilot.rendering.associate", Subtitle = "关联原Capture证据", Description = "把同域已完成sample的原capture及measurement快照关联到原扫描；不重新扫描或采样。")]
    public sealed class RenderingAssociateStep : RenderingFlowStepBase
    {
        protected override string PhasePrefix => "rendering.associate";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("scanId", required: true, minLength: 36, maxLength: 36).String("sampleId", required: true, minLength: 36, maxLength: 36);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Integer("captureCount").String("resultJson", maxLength: 1048576);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            string id = Guid.NewGuid().ToString("D");
            var result = RenderingDiagnosticService.AssociateSample(id, context.Arguments.String("scanId"), context.Arguments.String("sampleId"), RenderingFlowOwner.From(context, id, phase.DeadlineUtcMs));
            context.PublishOutput("captureCount", result.captureIds.Length); context.PublishOutput("resultJson", JsonUtility.ToJson(result)); Succeed();
        }
    }
}
