using System;
namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.console_capture_start", Subtitle = "开始采集控制台日志", Description = "启动属于本次运行的控制台日志采集，由执行器在 Finally 之后停止。", TimeoutSeconds = 20)]
    public sealed class ConsoleCaptureStartStep : FlowResourceStepBase, IFlowStepMetadataProvider
    {
        public FlowStepMetadata DescribeMetadata() => new() { argumentEncoding = "json", argumentSchema = "{\"type\":\"object\",\"properties\":{\"verification\":{\"type\":\"string\",\"enum\":[\"auto\",\"full\"]}},\"additionalProperties\":false}" };
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try
            {
                string mode = FlowCapabilityJson.String(FlowCapabilityJson.Object(arguments, "verification"), "verification", "auto");
                return mode == "auto" || mode == "full" ? ValidationOk() : ValidationError("STEP_ARGUMENTS_INVALID", "verification must be auto or full.");
            }
            catch (FormatException error) { return ValidationError("STEP_ARGUMENTS_INVALID", error.Message); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        { FlowStepServices.Current.StartRunCapture(runId, instanceId); Succeed(); }
        public override string Restore(string runId, string instanceId, string contextJson, string arguments)
        { FlowStepServices.Current.ObserveRunCapture(runId, instanceId); Succeed(); return "{\"status\":\"Restored\"}"; }
    }
}
