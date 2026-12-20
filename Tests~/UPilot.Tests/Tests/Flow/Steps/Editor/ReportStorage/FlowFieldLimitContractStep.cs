using System;
using System.Linq;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Tests
{
    [FlowStep("acceptance.flow_field_limits", Subtitle = "参数上限、已接纳规则与输出诊断")]
    public sealed class FlowFieldLimitContractStep : FlowObjectStepBase
    {
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().String("evidence", required: true).Boolean("verified", required: true);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var action = (FlowAction)((FlowSequence)context.Case.Definition.Normal).Children[0];
            var accepted = FlowCompiledPlanReader.ReadActionMetadata(action);
            var active = FlowFieldLimits.Current;
            Check(accepted.defaultStringLength == active.StringLength && accepted.defaultArrayItems == active.ArrayItems, "accepted bounds");
            VerifyLiveInputJsonLimits();
            // Change only this synchronous authoring scope, never the developer's settings file.
            using (new FlowFieldLimits(1024, 32).Enter())
            {
                var initial = new FlowArgumentSchema().String("s").IntegerArray("ids");
                using (new FlowFieldLimits(2048, 64).Enter())
                {
                    var custom = new FlowArgumentSchema().String("s").String("code", maxLength: 128).String("long", maxLength: 4096)
                        .IntegerArray("ids").StringArray("names", maxItems: 1);
                    Check(initial.Read(Text("s", 1024), maxLength: 16384, maxDepth: 16).Text("s", "").Length == 1024, "old reader");
                    Reject(() => initial.Read(Text("s", 1025), maxLength: 16384, maxDepth: 16), "maxLength=1024");
                    Check(custom.Read(Text("s", 2048), maxLength: 16384, maxDepth: 16).Text("s", "").Length == 2048, "new default");
                    Reject(() => custom.Read(Text("s", 2049), maxLength: 16384, maxDepth: 16), "maxLength=2048");
                    Reject(() => custom.Read(Text("code", 129), maxLength: 16384, maxDepth: 16), "maxLength=128");
                    Check(custom.Read(Text("long", 4096), maxLength: 16384, maxDepth: 16).Text("long", "").Length == 4096, "explicit longer than default");
                    var ids = "{\"ids\":[" + string.Join(",", Enumerable.Repeat("1", 64)) + "]}";
                    Check(custom.Read(ids, maxLength: 16384, maxDepth: 16).Integers("ids").Length == 64, "array reader");
                    Reject(() => initial.Read(ids, maxLength: 16384, maxDepth: 16), "maxItems=32");
                    Reject(() => custom.Read("{\"names\":[\"a\",\"b\"]}", maxLength: 16384, maxDepth: 16), "maxItems=1");
                }
            }
            // Restoration compares the complete frozen schema, not just the two limits.
            Check(FlowCompiledPlanReader.MatchesActionMetadata(action, accepted), "frozen metadata roundtrip");
            var changed = accepted.Copy(); changed.outputSchema = "{}";
            Check(!FlowCompiledPlanReader.MatchesActionMetadata(action, changed), "schema drift was accepted");
            Check(FlowFieldLimits.Current == active, "scope restoration");
            // An actual executor publication, not a direct invocation of the Step validator.
            // Avoid allocating unbounded payloads when run in a project with a very large custom cap.
            if (active.StringLength <= 4096)
                Reject(() => context.PublishOutput("evidence", new string('X', active.StringLength + 1)),
                    "acceptance.flow_field_limits.output.evidence", "actual=" + (active.StringLength + 1), "maxLength=" + active.StringLength);
            context.PublishOutput("evidence", new string('E', Math.Min(4096, active.StringLength)));
            context.PublishOutput("verified", true); Succeed();
        }
        private static void VerifyLiveInputJsonLimits()
        {
            var saved = FlowInputJsonLimits.Current;
            var settings = UPilotFlowProjectSettings.instance;
            Check(saved.Length == settings.InputJsonMaxLength && saved.Depth == settings.InputJsonMaxDepth, "saved project defaults were not loaded");
            var schema = new FlowArgumentSchema().Integer("a").Integer("b");
            const string one = "{\"a\":1}", two = "{\"b\":2}", nested = "{\"a\":[1]}";
            var value = FlowAuthoringServices.ParseValue(nested);
            // Use the same in-memory publication as SaveSettings; do not overwrite any real project asset.
            try
            {
                FlowInputJsonLimits.SetProject(one.Length, 1);
                var previous = schema.Read(one);
                FlowInputJsonLimits.SetProject(2, 1);
                Check(previous.Integer("a") == 1, "an already-read input was revalidated");
                FlowArgumentReader.Read("{}");
                ExpectBudgetError(() => schema.Read(one), "bounded JSON object");
                Check(schema.Read(one, maxLength: one.Length).Integer("a") == 1, "explicit length override");
                ExpectBudgetError(() => FlowArgumentReader.Read(value, maxLength: 128), "nesting limit");
                FlowInputJsonLimits.SetProject(value.ToJson().Length, 2);
                FlowArgumentReader.Read(value);
                FlowArgumentReader.Read(nested, maxLength: 128);
                ExpectBudgetError(() => FlowArgumentReader.Read(value, maxDepth: 1), "nesting limit");
                FlowInputJsonLimits.SetProject(value.ToJson().Length - 1, 2);
                ExpectBudgetError(() => FlowArgumentReader.Read(value), "bounded JSON object");
                int mergedSize = FlowArgumentReader.Merge(one, two, schema, maxLength: 128, maxDepth: 1).ToJson().Length;
                FlowInputJsonLimits.SetProject(mergedSize - 1, 1);
                ExpectBudgetError(() => FlowArgumentReader.Merge(one, two, schema), "bounded JSON object");
                FlowInputJsonLimits.SetProject(mergedSize, 1);
                Check(FlowArgumentReader.Merge(one, two, schema).Integer("b") == 2, "merge at exact live limit");
                FlowInputJsonLimits.SetProject(2, 1);
                FlowArgumentReader.Read(value, maxLength: 16384, maxDepth: 16); // Explicit old defaults stay explicit.
            }
            finally { FlowInputJsonLimits.SetProject(saved.Length, saved.Depth); }
        }
        private static void ExpectBudgetError(Action read, string fragment)
        {
            try { read(); }
            catch (FormatException ex) when (ex.Message.Contains(fragment)) { return; }
            throw new InvalidOperationException("Expected input JSON limit: " + fragment);
        }
        private static string Text(string key, int length) => "{\"" + key + "\":\"" + new string('a', length) + "\"}";
        private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
        private static void Reject(Action call, params string[] fragments)
        {
            try { call(); }
            catch (FlowArgumentValidationException ex) when (ex.Code == "FLOW_ARGUMENT_SCHEMA_INVALID" && fragments.All(ex.Message.Contains)) { return; }
            throw new InvalidOperationException("Expected rejection: " + string.Join(", ", fragments));
        }
    }
}
