using System;
using System.Globalization;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.wait_seconds", Subtitle = "等待指定时长", Description = "按编辑器时间进行非阻塞等待。", ArgumentsExample = "{\"seconds\":1.5}")]
    public sealed class WaitSecondsStep : FlowReadOnlyStepBase, IFlowStepMetadataProvider
    {
        public FlowStepMetadata DescribeMetadata() => new() { argumentEncoding = "json", argumentSchema = "{\"type\":\"object\",\"properties\":{\"seconds\":{\"type\":\"number\",\"minimum\":0}},\"required\":[\"seconds\"],\"additionalProperties\":false}",  };
        [Serializable] private sealed class Checkpoint { public double until; public bool initialized; }
        private static bool Parse(string arguments, out double seconds)
        {
            seconds = 0;
            try
            {
                var root = FlowStepJsonCodec.ParseObject(arguments);
                var value = FlowSchemaApi.Property(root, "seconds");
                FlowStepJsonCodec.RequireType(value, "number");
                return double.TryParse(value.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
                    && FlowJson.Finite(seconds) && seconds >= 0 && FlowJson.Finite(EditorApplication.timeSinceStartup + seconds);
            }
            catch (FormatException) { return false; }
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments) =>
            Parse(arguments, out _) ? ValidationOk()
                : ValidationError("STEP_ARGUMENTS_INVALID", "Expected nonnegative finite seconds.");
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!Parse(arguments, out double seconds)) throw new FlowStepException("STEP_ARGUMENTS_INVALID", "Invalid seconds.");
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(new Checkpoint
                { until = EditorApplication.timeSinceStartup + seconds, initialized = true }));
        }
        public override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!IsRunning) return base.Poll(runId, instanceId, contextJson, arguments);
            var checkpoint = ReadCheckpoint(contextJson);
            return ResultJson(EditorApplication.timeSinceStartup >= checkpoint.until ? "Succeeded" : "Running");
        }
        public override string Restore(string runId, string instanceId, string contextJson, string arguments)
        {
            try { ReadCheckpoint(contextJson); return "{\"status\":\"Restored\"}"; }
            catch { return "{\"status\":\"Unsupported\"}"; }
        }
        private static Checkpoint ReadCheckpoint(string contextJson)
        {
            string json = FlowStepContextJson.Checkpoint(contextJson);
            var root = FlowStepJsonCodec.ParseObject(json);
            FlowStepJsonCodec.RequireType(root.Element("until"), "number");
            FlowStepJsonCodec.RequireType(root.Element("initialized"), "boolean");
            var value = JsonUtility.FromJson<Checkpoint>(json);
            if (!value.initialized || !FlowJson.Finite(value.until) || value.until < 0)
                throw new InvalidOperationException("STEP_CHECKPOINT_INVALID");
            return value;
        }
    }
}
