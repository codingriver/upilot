using System;
using System.Globalization;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [FlowStep("upilot.tracer_status", Subtitle = "读取方法追踪状态", Description = "读取现有方法追踪计数器，不启用 Hook，也不消费事件。")]
    public sealed class FlowTracerStatusStep : FlowReadOnlyStepBase, IFlowReadOnlyStep, IFlowStepMetadataProvider
    {
        public FlowStepMetadata DescribeMetadata() => new() {
            allowedModes = new[] { "edit", "play", "paused" }, requirements = new[] { "authoritativeEditor" }, readOnly = true,
            argumentSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\"},\"droppedCount\":{\"type\":\"integer\"},\"failureCount\":{\"type\":\"integer\"}},\"additionalProperties\":false}",
        };
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            PublishOutput(runId, instanceId, "count", UPilotMonoHookTelemetry.Count.ToString(CultureInfo.InvariantCulture));
            PublishOutput(runId, instanceId, "droppedCount", UPilotMonoHookTelemetry.DroppedCount.ToString(CultureInfo.InvariantCulture));
            PublishOutput(runId, instanceId, "failureCount", UPilotMonoHookTelemetry.TraceFailureCount.ToString(CultureInfo.InvariantCulture)); Succeed();
        }
    }
    [FlowStep("upilot.tracer_events", Subtitle = "读取方法追踪事件", Description = "对现有方法追踪事件生成快照，最多读取 256 条；不启用 Hook，也不消费缓冲区。")]
    public sealed class FlowTracerEventsStep : FlowReadOnlyStepBase, IFlowReadOnlyStep, IFlowStepMetadataProvider
    {
        [Serializable] private sealed class Events { public UPilotMonoHookEvent[] events; }
        public FlowStepMetadata DescribeMetadata() => new() {
            allowedModes = new[] { "edit", "play", "paused" }, requirements = new[] { "authoritativeEditor" }, readOnly = true,
            argumentSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\"},\"eventsJson\":{\"type\":\"string\"}},\"additionalProperties\":false}",
        };
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            var events = UPilotMonoHookTelemetry.Snapshot(256);
            PublishOutput(runId, instanceId, "count", events.Count.ToString(CultureInfo.InvariantCulture));
            PublishOutput(runId, instanceId, "eventsJson", FlowValue.String(JsonUtility.ToJson(new Events { events = events.ToArray() })).valueJson); Succeed();
        }
    }
}
