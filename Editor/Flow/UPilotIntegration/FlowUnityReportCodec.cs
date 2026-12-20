using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    internal sealed class FlowUnityReportCodec : IFlowReportCodec
    {
        internal static readonly FlowUnityReportCodec Instance = new();
        [Serializable] private sealed class ConsolePolicyDocument
        {
            public int version = 1;
            public string runId;
            public string sessionId;
            public long fromSequenceInclusive;
            public long toSequenceExclusive;
            public FlowLogPolicyResult policy;
        }
        public string EncodeEvent(FlowReportEvent value) => JsonUtility.ToJson(FlowJson.Copy(value));
        public FlowReportEvent DecodeEvent(string json) => FlowJson.Copy(JsonUtility.FromJson<FlowReportEvent>(json));
        public string EncodeSummary(FlowReportSummary value, bool pretty)
        {
            string json = JsonUtility.ToJson(FlowJson.Copy(value), pretty);
            if (value == null || !Missing(value.captureRange) && (value.cases == null || value.cases.All(s => s != null && !Missing(s.captureRange)))) return json;
            // Unity serializes inline null classes as default objects, including a nonexistent line 0.
            // Omit only that optional member. A verified empty Capture has an ID and is retained.
            var root = FlowJsonCodec.ParseObject(json);
            void DropAbsent(XElement row)
            {
                var range = FlowJsonSchema.Property(row, "captureRange");
                if (string.IsNullOrEmpty(FlowJsonSchema.Property(range, "captureSessionId")?.Value)) range?.Remove();
            }
            DropAbsent(root);
            var steps = FlowJsonSchema.Property(root, "cases");
            if (steps != null) foreach (var step in steps.Elements()) DropAbsent(step);
            using var data = new MemoryStream();
            using (var writer = JsonReaderWriterFactory.CreateJsonWriter(data, Encoding.UTF8, false, pretty)) root.WriteTo(writer);
            return Encoding.UTF8.GetString(data.ToArray());
        }
        private static bool Missing(FlowCaptureRange range) => string.IsNullOrEmpty(range?.captureSessionId);
        public FlowReportSummary DecodeSummary(string json)
        {
            var result = FlowJson.Copy(JsonUtility.FromJson<FlowReportSummary>(json));
            if (result == null) return null;
            if (Missing(result.captureRange)) result.captureRange = null;
            if (result.cases != null) foreach (var step in result.cases) if (step != null && Missing(step.captureRange)) step.captureRange = null;
            return result;
        }
        public string EncodeConsolePolicy(FlowConsolePolicyDocument value) => JsonUtility.ToJson(new ConsolePolicyDocument
        {
            version = value.version, runId = value.runId, sessionId = value.sessionId,
            fromSequenceInclusive = value.fromSequenceInclusive, toSequenceExclusive = value.toSequenceExclusive,
            policy = FlowJson.Copy(value.policy),
        });
    }
}
