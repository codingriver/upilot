// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Flow;
using Codingriver.AssetProbe.Editor;
using UnityEngine;
using UnityEditor;

namespace CodingRiver.UPilot.AssetProbe
{
    public abstract class AssetProbeFlowStepBase : FlowObjectStepBase, IFlowStepMetadataProvider
    {
        private PackageOperationFailures _failures;
        protected string TaskId;
        protected bool SpriteTask;
        protected string[] FrozenPaths = Array.Empty<string>();
        protected string FrozenParametersJson = "";
        protected override bool OwnsTransientResource => true;
        protected override string[] AllowedModes => new[] { "edit" };
        protected override string[] Requirements => new[] { "authoritativeEditor", "writeAccess" };
        protected override string PhasePrefix => "assetprobe.operation";
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("taskId").String("planId").String("token").String("summaryJson", maxLength: 65536)
            .StringArray("paths", maxItems: 20000).String("parametersJson", maxLength: 65536);
        FlowStepMetadata IFlowStepMetadataProvider.DescribeMetadata()
        {
            var metadata = DescribeMetadata();
            metadata.focus = new FlowFocusMetadata { osForeground = "notRequired", unityView = "notRequired", control = "notRequired", inputPath = "explicit-assets-api",
                replayPolicy = "none", recoveryLimit = 0, notes = "Frozen explicit asset scope. Original Flow authorization and operation deadline; no replay, recovery or mode switch." };
            return metadata;
        }
        protected static AssetOperationAuthorization Authorization(FlowStepContext context)
        {
            var owner = UPilotEditorWorkAdmission.CaptureFlowAuthorization(context.RunId, context.InstanceId);
            var release = UPilotEditorWorkAdmission.CaptureFlowResourceRelease(context.RunId, context.InstanceId);
            return new AssetOperationAuthorization { ownerId = "flow:" + context.RunId + ":" + context.InstanceId, parentScope = context.RunId,
                admissionGuard = owner.RequireNoOtherHostWork, businessGuard = owner.RequireNoOtherHostWork,
                releaseGuard = release, remainingSeconds = () => owner.RemainingMilliseconds / 1000d };
        }
        protected AssetOperationAuthorization AuthorizeOperation(FlowStepContext context)
        {
            var authorization = Authorization(context);
            _failures = new PackageOperationFailures(FlowStepDiagnostics.Capture(context.InstanceId).Exception);
            authorization.failures = _failures;
            return authorization;
        }
        protected void Remember(FlowStepContext context, AssetOperationStatus status)
        {
            TaskId = status.operationTaskId;
            context.SaveCheckpoint(FlowJsonValue.EmptyObject.With("operationTaskId", FlowJsonValue.From(TaskId)));
        }
        private AssetOperationStatus Status() => SpriteTask ? SpriteReplaceService.Status(TaskId) : AssetOperationService.Status(TaskId);
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            var status = Status(); if (!status.terminal || status.cleanupPending) return;
            if (status.status != "completed" && status.status != "no_op")
            {
                var error = _failures?.Failure;
                Fail("ASSETPROBE_OPERATION_FAILED", status.error ?? status.status, AssetExecutionJson.Write(status), error, _failures?.WasReported(error) == true);
                return;
            }
            context.PublishOutput("taskId", TaskId); context.PublishOutput("planId", status.planId ?? ""); context.PublishOutput("token", status.token ?? "");
            context.PublishOutput("summaryJson", AssetExecutionJson.Write(status));
            context.PublishOutput("paths", FlowJsonValue.ArrayValue(FrozenPaths.Select(FlowJsonValue.From).ToArray()));
            context.PublishOutput("parametersJson", FrozenParametersJson);
            Succeed();
        }
        public override void Cancel(FlowStepContext context)
        {
            CancelOriginal(); base.Cancel(context);
        }
        private void CancelOriginal()
        {
            if (TaskId == null) return;
            if (SpriteTask) SpriteReplaceService.Cancel(TaskId); else AssetOperationService.Cancel(TaskId);
        }
        public override string Cleanup(FlowStepContext context)
        {
            if (TaskId != null)
            {
                var status = Status();
                if (!status.terminal) { CancelOriginal(); return ResultJson("Running"); }
                if (status.cleanupPending) return ResultJson("Running");
            }
            return base.Cleanup(context);
        }
        protected override void Release(FlowCommittedPhase phase)
        {
            if (TaskId != null && (!Status().terminal || Status().cleanupPending))
                FailRelease(FailureCode, "AssetProbe owned work/resource termination is unverified.", _failures?.Cleanup, _failures?.WasReported(_failures.Cleanup) == true);
        }
        protected static FlowArgumentSchema SpriteArguments() => new FlowArgumentSchema()
            .StringArray("paths", minItems: 1, maxItems: 20000, required: true).Boolean("recursive", true)
            .Object("source", new FlowArgumentSchema().String("guid", required: true).String("localFileId", required: true), true)
            .Object("target", new FlowArgumentSchema().String("guid", required: true).String("localFileId", required: true), true);

        // Resolve the original in-memory receipt; a caller-provided flag is never evidence of a successful no-op.
        protected bool UseOriginalSpriteNoOp(FlowStepContext context, bool verifyScope = false)
        {
            string id = context.Arguments.String("previewTaskId");
            if (string.IsNullOrEmpty(id)) return false;
            var original = SpriteReplaceService.Status(id);
            if (original.kind != "sprite_replace_preview" || !original.terminal || original.cleanupPending)
                throw new InvalidOperationException("Original Sprite preview is not a verified terminal preview.");
            if (original.status != "no_op") return false;
            if (verifyScope)
            {
                var request = AssetExecutionJson.Read<AssetVerificationParameters>(context.Arguments.Without("previewTaskId").ToJson());
                SpriteReplaceService.RequireNoOpPreview(id, context.RunId, request.paths, request.source, request.target);
            }
            else
            {
                if (!string.IsNullOrEmpty(context.Arguments.String("planId")) || !string.IsNullOrEmpty(context.Arguments.String("token")))
                    throw new InvalidOperationException("A no-op receipt cannot replace a non-empty apply plan/token.");
                SpriteReplaceService.RequireNoOpPreview(id, context.RunId);
            }
            AuthorizeOperation(context).businessGuard(); SpriteTask = true; Remember(context, original); return true;
        }
    }

    [FlowStep("upilot.assetprobe.sprite_preview", Subtitle = "预览 Sprite 引用替换", Description = "在真实父 Flow 授权下固定明确 Prefab 范围；只预览一次。")]
    public sealed class AssetProbeSpritePreviewStep : AssetProbeFlowStepBase
    {
        protected override FlowArgumentSchema Arguments => SpriteArguments();
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var request = AssetExecutionJson.Read<SpriteReplaceRequest>(context.Arguments.ToJson());
            request.requestId = Guid.NewGuid().ToString("N"); SpriteTask = true;
            var authorization = AuthorizeOperation(context); authorization.businessGuard();
            FrozenPaths = AssetOperationAssets.Expand(request.paths, request.recursive, p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
            request.paths = FrozenPaths; request.recursive = false;
            Remember(context, SpriteReplaceService.Preview(request, authorization));
        }
    }
    [FlowStep("upilot.assetprobe.sprite_apply", Subtitle = "执行冻结 Sprite 替换", Description = "消费原预览 token；失败不恢复、重试或重新预览。")]
    public sealed class AssetProbeSpriteApplyStep : AssetProbeFlowStepBase
    {
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("planId", "").String("token", "").String("previewTaskId", "");
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            SpriteTask = true;
            if (UseOriginalSpriteNoOp(context)) return;
            Remember(context, SpriteReplaceService.Apply(new SpriteReplaceApplyRequest { requestId = Guid.NewGuid().ToString("N"),
                planId = context.Arguments.String("planId"), token = context.Arguments.String("token") }, AuthorizeOperation(context)));
        }
    }
    [FlowStep("upilot.assetprobe.texture_importer_preview", Subtitle = "预览 TextureImporter 修改", Description = "类型化变更掩码；apply 包含一次原重导入。")]
    public sealed class AssetProbeTextureImporterPreviewStep : AssetProbeFlowStepBase
    {
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().StringArray("paths", minItems: 1, maxItems: 20000, required: true).Boolean("recursive", true)
            .Object("changes", new FlowArgumentSchema().Boolean("setMaxSize", false).Integer("maxSize", 2048, 32, 16384)
                .Boolean("setCompression", false).String("compression", "Compressed", allowed: new[] { "Uncompressed", "Compressed", "CompressedHQ", "CompressedLQ" })
                .Boolean("setMipMap", false).Boolean("mipMap", true).Boolean("setReadWrite", false).Boolean("readWrite", false), true)
            .ObjectArray("platforms", new FlowArgumentSchema().String("platform", required: true).Boolean("setMaxSize", false).Integer("maxSize", 2048, 32, 16384)
                .Boolean("setFormat", false).String("format", "Automatic").Boolean("setCompression", false).String("compression", "Compressed")
                .Boolean("setCompressionQuality", false).Integer("compressionQuality", 50, 0, 100), 0, 32);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var parameters = AssetExecutionJson.Read<TextureImporterParameters>(context.Arguments.ToJson());
            var authorization = AuthorizeOperation(context); authorization.businessGuard();
            FrozenPaths = AssetOperationAssets.Expand(parameters.paths, parameters.recursive, p => AssetImporter.GetAtPath(p) is TextureImporter);
            parameters.paths = FrozenPaths; parameters.recursive = false;
            FrozenParametersJson = AssetExecutionJson.Write(parameters);
            Remember(context, AssetOperationService.Preview(new AssetOperationRequest { requestId = Guid.NewGuid().ToString("N"), operationId = "texture_importer", parametersJson = FrozenParametersJson }, authorization));
        }
    }
    [FlowStep("upilot.assetprobe.apply", Subtitle = "执行冻结资源计划", Description = "对前置步骤发布的具体计划执行一次；不增加通用代码执行入口。")]
    public sealed class AssetProbeApplyStep : AssetProbeFlowStepBase
    {
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("planId", "").String("token", "")
            .String("previewTaskId", "").String("expectedOperationId", "").String("previewParametersJson", "", maxLength: 65536);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var authorization = AuthorizeOperation(context);
            string previewId = context.Arguments.String("previewTaskId");
            if (!string.IsNullOrEmpty(previewId) && AssetOperationService.Status(previewId).status == "no_op")
            {
                if (!string.IsNullOrEmpty(context.Arguments.String("planId")) || !string.IsNullOrEmpty(context.Arguments.String("token")))
                    throw new InvalidOperationException("A no-op receipt cannot replace a non-empty apply plan/token.");
                Remember(context, AssetOperationService.RequireNoOpPreview(previewId, context.RunId, context.Arguments.String("expectedOperationId"), context.Arguments.String("previewParametersJson")));
                return;
            }
            Remember(context, AssetOperationService.Apply(new AssetOperationApplyRequest { requestId = Guid.NewGuid().ToString("N"),
                planId = context.Arguments.String("planId"), token = context.Arguments.String("token") }, authorization));
        }
    }
    [FlowStep("upilot.assetprobe.verify_sprite", Subtitle = "显式验证 Sprite 替换结果", Description = "读取当前 Prefab 支持字段，验证源引用已消失且目标存在；不保存或再次替换。")]
    public sealed class AssetProbeVerifySpriteStep : AssetProbeFlowStepBase
    {
        protected override FlowArgumentSchema Arguments => SpriteArguments().String("previewTaskId", "");
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (UseOriginalSpriteNoOp(context, verifyScope: true)) return;
            var request = AssetExecutionJson.Read<AssetVerificationParameters>(context.Arguments.Without("previewTaskId").ToJson()); request.mode = "sprite_replacement";
            Remember(context, AssetOperationService.Preview(new AssetOperationRequest { requestId = Guid.NewGuid().ToString("N"), operationId = "asset_verify", parametersJson = AssetExecutionJson.Write(request) }, AuthorizeOperation(context)));
        }
    }
    [FlowStep("upilot.assetprobe.verify_subassets", Subtitle = "显式验证导入后子资源", Description = "读取明确资源集合的GUID/fileId/类型；不重导入或推断外部引用安全。")]
    public sealed class AssetProbeVerifySubassetsStep : AssetProbeFlowStepBase
    {
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().StringArray("paths", minItems: 1, maxItems: 20000, required: true).Boolean("recursive", true);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var request = AssetExecutionJson.Read<AssetVerificationParameters>(context.Arguments.ToJson());
            Remember(context, AssetOperationService.Preview(new AssetOperationRequest { requestId = Guid.NewGuid().ToString("N"), operationId = "asset_verify", parametersJson = AssetExecutionJson.Write(request) }, AuthorizeOperation(context)));
        }
    }
    [FlowStep("upilot.assetprobe.report", Subtitle = "导出本次资源配方报告", Description = "使用原 Flow Artifact 资源写入并验证报告；记录原子操作身份，不提供续作状态。")]
    public sealed class AssetProbeReportStep : FlowObjectStepBase, IFlowStepMetadataProvider
    {
        private string _artifactId, _path;
        FlowStepMetadata IFlowStepMetadataProvider.DescribeMetadata()
        {
            var metadata = DescribeMetadata();
            metadata.focus = new FlowFocusMetadata { osForeground = "notRequired", unityView = "notRequired", control = "notRequired", inputPath = "explicit-assets-api",
                replayPolicy = "none", recoveryLimit = 0, notes = "Writes the original Flow-owned report artifact; no window, foreground activation, replay or recovery." };
            return metadata;
        }
        protected override string[] AllowedModes => new[] { "edit" };
        protected override string[] Requirements => new[] { "authoritativeEditor", "writeAccess" };
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("operationSummary", "{}", maxLength: 65536).String("verificationSummary", "{}", maxLength: 65536);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("artifactId").String("path");
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var report = FlowJsonValue.EmptyObject.With("runId", FlowJsonValue.From(context.RunId))
                .With("operation", FlowAuthoringServices.ParseValue(context.Arguments.String("operationSummary")))
                .With("verification", FlowAuthoringServices.ParseValue(context.Arguments.String("verificationSummary")))
                .With("failurePolicy", FlowJsonValue.From("stop_and_log_no_retry"));
            _path = Path.GetFullPath(Path.Combine(Application.dataPath, "../Logs/UPilot/AssetProbe", context.RunId, "recipe-report.json"));
            _artifactId = ProposeJsonArtifact(context.RunId, context.InstanceId, "assetprobe-report", "assetprobeRecipe", _path, report.ToJson()).ResourceId;
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            var observation = ObserveResource(context.RunId, context.InstanceId, _artifactId);
            if (!string.IsNullOrEmpty(observation.ErrorCode)) throw new FlowStepException(observation.ErrorCode, observation.NativeError?.Message ?? "AssetProbe report failed.", observation.NativeError);
            if (!observation.Terminal) return;
            if (!observation.Verified) throw new InvalidOperationException("AssetProbe report artifact is unverified.");
            context.PublishOutput("artifactId", _artifactId); context.PublishOutput("path", _path); Succeed();
        }
    }
}
