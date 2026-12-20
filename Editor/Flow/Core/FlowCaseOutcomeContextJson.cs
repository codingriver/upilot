using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Detached projection of the original committed child. No inferred outcomes or control writes.</summary>
    internal static class FlowCaseOutcomeContextJson
    {
        internal static string Append(string contextJson, FlowRunCheckpointV2 child)
        {
            var root = FlowJsonCodec.ParseObject(contextJson); AppendTo(root, child); return FlowCanonicalJson.Write(root);
        }
        internal static void AppendTo(XElement root, FlowRunCheckpointV2 child)
        {
            if (child?.header == null || child.control == null || child.occurrences == null)
                throw new InvalidOperationException("FLOW_CASE_OUTCOME_CONTEXT_MISSING");
            var header = child.header;
            if (header.cursor < 0 || header.cursor >= header.steps.Count) throw new InvalidOperationException("FLOW_CASE_OUTCOME_CURSOR_INVALID");
            var failures = child.occurrences.Where(occurrence => occurrence.phase == "Normal")
                .Select(occurrence => (Occurrence: occurrence, Record: header.steps[occurrence.recordIndex]))
                .Where(item => item.Record.stage == "Completed" && item.Record.finishedAtUtcMs > 0
                    && (item.Record.outcome == FlowStepStatus.Failed || item.Record.outcome == FlowStepStatus.TimedOut)).ToArray();
            var value = FlowJsonCodec.ParseObject("{}");
            void Text(string name, string text) => FlowJsonCodec.SetProperty(value, name,
                new XElement("root", new XAttribute("type", "string"), text ?? ""));
            void Flag(string name, bool flag) => FlowJsonCodec.SetProperty(value, name,
                new XElement("root", new XAttribute("type", "boolean"), flag ? "true" : "false"));
            Text("contract", "upilot.flow.case-outcome-context/1"); Text("runId", header.runId); Text("operationId", header.operationId);
            Text("instanceId", header.steps[header.cursor].instanceId); Text("phase", child.control.phase);
            Text("caseErrorCode", header.error?.code);
            // A control/predicate/loop failure can enter Finally without creating a failed Action record.
            bool controlFailed = child.control.phase == "Finally" && !string.IsNullOrEmpty(header.error?.code) && header.error.code != "STEP_CANCELED";
            Flag("normalFailed", failures.Length > 0 || controlFailed);
            Flag("normalTimedOut", failures.Any(item => item.Record.outcome == FlowStepStatus.TimedOut) || header.error?.code == "FLOW_LOOP_TIMEOUT");
            var records = new XElement("root", new XAttribute("type", "array"));
            foreach (var item in failures)
            {
                var record = FlowJsonCodec.ParseObject("{}");
                void Field(string key, string text) => FlowJsonCodec.SetProperty(record, key,
                    new XElement("root", new XAttribute("type", "string"), text ?? ""));
                Field("instanceId", item.Record.instanceId); Field("nodeId", item.Occurrence.nodeId);
                Field("status", item.Record.outcome.ToString()); Field("errorCode", item.Record.error?.code);
                FlowJsonCodec.SetProperty(record, "finishedAtUtcMs", FlowJsonCodec.ParseJson(item.Record.finishedAtUtcMs.ToString(CultureInfo.InvariantCulture)));
                records.Add(new XElement("item", record.Attributes(), record.Nodes()));
            }
            FlowJsonCodec.SetProperty(value, "normalFailures", records);
            FlowJsonCodec.SetProperty(root, "caseExecution", value);
        }
    }
}
