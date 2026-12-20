// SPDX-License-Identifier: MIT
using System;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.MemoryExplorer
{
    [FlowStep("upilot.memory.analyze", Subtitle = "内存快照分析", Description = "显式导入或一次Editor采集；冻结预算，发布来源/覆盖与规范快照，不将部分引用图视为泄漏证明。")]
    public sealed class MemoryAnalyzeStep : FlowObjectStepBase, IFlowStepMetadataProvider
    {
        private string _id, _owner, _snapshot, _lease;
        private PackageOperationFailures _failures;
        protected override bool OwnsTransientResource => true;
        protected override string PhasePrefix => "memory.analyze";
        FlowStepMetadata IFlowStepMetadataProvider.DescribeMetadata()
        {
            var metadata = base.DescribeMetadata();
            metadata.focus = new FlowFocusMetadata { osForeground = "notRequired", unityView = "notRequired", control = "notRequired",
                inputPath = "snapshot-file-or-explicit-profiler-api", replayPolicy = "never-repeat-capture", recoveryLimit = 0,
                notes = "No focus acquisition or physical input. Capture verifies the explicitly selected Editor Profiler target; interruption observes the original task and does not replay native capture." };
            return metadata;
        }
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema()
            .String("kind", "import", allowed: new[] { "import", "capture" }).String("path", "")
            .String("target", "Editor", allowed: new[] { "Editor" }).Integer("timeoutSeconds", 600, 60, 7200);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("taskId").String("sourceHash").String("artifactPath").String("coverage").String("resultJson", maxLength: 1048576);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            _id = Guid.NewGuid().ToString("D"); _owner = "flow:" + context.RunId + ":" + context.InstanceId;
            var request = new MemoryRequest(); JsonUtility.FromJsonOverwrite(context.Arguments.ToJson(), request); request.requestId = _id;
            request.timeoutSeconds = Math.Min(request.timeoutSeconds, Math.Max(0, UPilotEditorWorkAdmission.CaptureFlowAuthorization(context.RunId, context.InstanceId).RemainingMilliseconds / 1000.0));
            if (request.timeoutSeconds < 60) throw new InvalidOperationException("Original Flow action has less than the minimum memory-task budget remaining.");
            _failures = new PackageOperationFailures(FlowStepDiagnostics.Capture(context.InstanceId).Exception);
            MemoryExplorerIntegration.StartFlow(request, context.RunId, context.InstanceId, _owner, _failures);
            context.SaveCheckpoint(FlowJsonValue.EmptyObject.With("taskId", FlowJsonValue.From(_id)));
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            var status = MemoryPluginRuntime.Status(_id); if (!status.terminal || status.workerPending) return;
            _snapshot = status.snapshotId; _lease = status.leaseId;
            void Publish()
            {
                context.PublishOutput("taskId", _id); context.PublishOutput("sourceHash", status.sourceHash);
                context.PublishOutput("artifactPath", status.artifactPath); context.PublishOutput("coverage", status.coverage);
                context.PublishOutput("resultJson", JsonUtility.ToJson(status));
            }
            if (status.status == "completed" && status.cleanup == "verified") { Publish(); Succeed(); return; }
            TrySaveFailureReceipt(context.InstanceId, "Publish memory analysis failure receipt", Publish);
            var error = _failures?.Failure;
            Fail("MEMORY_ANALYSIS_INCOMPLETE", status.error, JsonUtility.ToJson(status), error, _failures?.WasReported(error) == true);
        }
        public override void Cancel(FlowStepContext context) { if (_id != null) MemoryPluginRuntime.Cancel(_id, _owner); base.Cancel(context); }
        public override string Cleanup(FlowStepContext context)
        {
            if (_id != null && MemoryPluginRuntime.Status(_id).workerPending) { MemoryPluginRuntime.Cancel(_id, _owner); return ResultJson("Running"); }
            return base.Cleanup(context);
        }
        protected override void Release(FlowCommittedPhase phase)
        {
            if (_id == null) return;
            var status = MemoryPluginRuntime.Status(_id);
            if (!string.IsNullOrEmpty(status.snapshotId)) MemoryPluginRuntime.Close(status.snapshotId, status.leaseId, _owner);
            if (status.workerPending || status.cleanup != "verified") throw new InvalidOperationException("Memory worker/native capture termination is unverified.");
        }
    }
}
