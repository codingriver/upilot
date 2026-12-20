using System;
namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.capture_snapshot", Subtitle = "采集并验证截图证据", Description = "采集并验证属于本次运行的视觉证据。", TimeoutSeconds = 20)]
    public sealed class CaptureSnapshotStep : FlowResourceStepBase, IFlowStepMetadataProvider
    {
        public FlowStepMetadata DescribeMetadata() => new() { argumentEncoding = "json", argumentSchema = "{\"type\":\"object\"}",  };
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { FlowStepServices.Current.ValidateSnapshotRequest(arguments); return ValidationOk(); }
            catch (Exception ex) { return ValidationError("STEP_SNAPSHOT_ARGUMENT_INVALID", ex.Message); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments) =>
            BeginSnapshotJson(runId, instanceId, "snapshot", arguments);
        public override string Poll(string runId, string instanceId, string contextJson, string arguments) =>
            PollSnapshotJson(runId, instanceId, "snapshot");
        public override void Cancel(string runId, string instanceId, string contextJson, string arguments) =>
            CancelSnapshotJson(runId, instanceId, "snapshot");
        public override string GetError(string runId, string instanceId, string contextJson, string errorCode, string arguments) =>
            SnapshotErrorJson(runId, instanceId, "snapshot");
        public override string Restore(string runId, string instanceId, string contextJson, string arguments)
        {
            PollSnapshotJson(runId, instanceId, "snapshot");
            return "{\"status\":\"Restored\"}";
        }
    }
}
