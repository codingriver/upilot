using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Typed inputs are resolved by the original compiler/executor, including occurrence provenance.</summary>
    public abstract class OutputAssertionStep : FlowReadOnlyStepBase, IFlowReadOnlyStep, IFlowStepMetadataProvider
    {
        protected abstract string ValueType { get; }
        public FlowStepMetadata DescribeMetadata() => new() {
            allowedModes = new[] { "edit", "play", "pause" }, requirements = new[] { "authoritativeEditor" },
            supportsBoundInputs = true, readOnly = true,
            argumentSchema = "{\"type\":\"object\",\"required\":[\"op\"],\"properties\":{\"op\":{\"type\":\"string\",\"enum\":[\"eq\",\"ne\",\"lt\",\"le\",\"gt\",\"ge\",\"contains\",\"approx\"]},\"tolerance\":{\"type\":\"number\"},\"message\":{\"type\":\"string\"}},\"additionalProperties\":false}",
            inputSchema = "{\"type\":\"object\",\"required\":[\"actual\",\"expected\"],\"properties\":{\"actual\":{\"type\":\"" + ValueType + "\"},\"expected\":{\"type\":\"" + ValueType + "\"}},\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"properties\":{\"matched\":{\"type\":\"boolean\"}},\"required\":[\"matched\"],\"additionalProperties\":false}",
        };
        private (string op, double tolerance, string message) Parse(string json)
        {
            var root = FlowCapabilityJson.Object(json, "op", "tolerance", "message");
            string op = FlowCapabilityJson.String(root, "op", required: true);
            var toleranceNode = FlowSchemaApi.Property(root, "tolerance");
            double tolerance = 0;
            if (toleranceNode != null)
            {
                FlowStepJsonCodec.RequireType(toleranceNode, "number");
                if (!double.TryParse(toleranceNode.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out tolerance)
                    || double.IsInfinity(tolerance) || double.IsNaN(tolerance) || tolerance < 0) throw new FormatException("Finite nonnegative tolerance required.");
            }
            if (op == "approx" && toleranceNode == null) throw new FormatException("approx requires explicit tolerance.");
            if (op != "approx" && toleranceNode != null) throw new FormatException("tolerance is only valid for approx.");
            bool numeric = ValueType == "integer" || ValueType == "number";
            if (!(op == "eq" || op == "ne" || ValueType == "string" && op == "contains"
                || numeric && new[] { "lt", "le", "gt", "ge", "approx" }.Contains(op))) throw new FormatException("Comparator is unsupported for " + ValueType);
            string message = FlowCapabilityJson.String(root, "message");
            if (message.Length > 1024) throw new FormatException("message exceeds 1024 characters.");
            return (op, tolerance, message);
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (FormatException error) { return ValidationError("FLOW_ASSERT_ARGUMENTS_INVALID", error.Message); }
        }
        public static bool Compare(string type, string actualJson, string expectedJson, string op, double tolerance = 0)
        {
            if (type == "null")
            {
                FlowStepJsonCodec.RequireType(FlowStepJsonCodec.ParseJson(actualJson), "null");
                FlowStepJsonCodec.RequireType(FlowStepJsonCodec.ParseJson(expectedJson), "null");
                if (op != "eq" && op != "ne") throw new FormatException("null supports eq/ne only.");
                return op == "eq";
            }
            var actual = FlowValue.FromJson(type, actualJson); var expected = FlowValue.FromJson(type, expectedJson);
            if ((type == "integer" || type == "number") && op != "approx")
            {
                int order = Core.FlowPredicateEvaluator.CompareNumbers(actualJson, expectedJson);
                return op switch { "eq" => order == 0, "ne" => order != 0, "lt" => order < 0,
                    "le" => order <= 0, "gt" => order > 0, "ge" => order >= 0, _ => throw new FormatException("Unsupported numeric comparator.") };
            }
            if (type == "integer" && op == "approx")
            {
                decimal left = decimal.Parse(actualJson, CultureInfo.InvariantCulture), right = decimal.Parse(expectedJson, CultureInfo.InvariantCulture);
                return tolerance >= (double)decimal.MaxValue || Math.Abs(left - right) <= (decimal)tolerance;
            }
            string normalized = op == "ge" ? "gte" : op == "le" ? "lte" : op == "ne" ? "eq" : op;
            bool matches = FlowValueComparer.Matches(actual, expected, normalized, tolerance);
            return op == "ne" ? !matches : matches;
        }

        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            var spec = Parse(arguments); var inputs = FlowStepJsonCodec.ParseObject(ReadInputsJson(contextJson));
            var actual = FlowSchemaApi.Property(inputs, "actual"); var expected = FlowSchemaApi.Property(inputs, "expected");
            if (actual == null || expected == null) throw new FlowStepException("FLOW_ASSERT_INPUT_MISSING", "actual and expected bindings are required; missing is different from null.");
            string Json(XElement value) => FlowStepJsonCodec.WriteJson(new XElement("root", value.Attributes().Where(a => a.Name.LocalName == "type"), value.Nodes()));
            bool matched = Compare(ValueType, Json(actual), Json(expected), spec.op, spec.tolerance);
            PublishOutput(runId, instanceId, "matched", matched ? "true" : "false");
            if (matched) Succeed();
            else Fail("FLOW_ASSERT_OUTPUT_MISMATCH", spec.message.Length == 0 ? "Typed output assertion failed (" + ValueType + "/" + spec.op + ")." : spec.message);
        }
    }
    /// <summary>Object callback opt-in for built-in assertions; legacy OutputAssertionStep overrides stay supported.</summary>
    public abstract class ObjectOutputAssertionStep : OutputAssertionStep, IFlowObjectStep
    {
        string IFlowObjectStep.Validate(FlowStepContext context)
        {
            try { ObjectSpec(context.Arguments); return ValidationOk(); }
            catch (FormatException error) { return ValidationError("FLOW_ASSERT_ARGUMENTS_INVALID", error.Message); }
        }
        private (string op, double tolerance, string message) ObjectSpec(FlowJsonValue args)
        {
            string op = args.String("op");
            double tolerance = args.Number("tolerance");
            if (tolerance < 0 || op == "approx" && !args.Contains("tolerance")
                || op != "approx" && args.Contains("tolerance")) throw new FormatException("Invalid tolerance for comparator.");
            bool numeric = ValueType == "integer" || ValueType == "number";
            if (!(op == "eq" || op == "ne" || ValueType == "string" && op == "contains"
                || numeric && new[] { "lt", "le", "gt", "ge", "approx" }.Contains(op)))
                throw new FormatException("Comparator is unsupported for " + ValueType);
            string message = args.String("message");
            if (message.Length > 1024) throw new FormatException("message exceeds 1024 characters.");
            return (op, tolerance, message);
        }
        void IFlowObjectStep.Execute(FlowStepContext context)
        {
            var spec = ObjectSpec(context.Arguments);
            var actual = context.Arguments.Property("actual"); var expected = context.Arguments.Property("expected");
            if (actual == null || expected == null) throw new FlowStepException("FLOW_ASSERT_INPUT_MISSING", "actual and expected bindings are required.");
            bool matched;
            if (ValueType == "boolean") matched = spec.op == "eq" ? actual.Boolean() == expected.Boolean() : actual.Boolean() != expected.Boolean();
            else if (ValueType == "string") matched = spec.op == "contains" ? actual.String().Contains(expected.String())
                : spec.op == "eq" ? actual.String() == expected.String() : actual.String() != expected.String();
            else if (ValueType == "null") matched = actual.IsNull && expected.IsNull && spec.op == "eq";
            else if (spec.op != "approx")
            {
                int order = Core.FlowPredicateEvaluator.CompareNumbers(actual.NumberToken, expected.NumberToken);
                matched = spec.op switch { "eq" => order == 0, "ne" => order != 0, "lt" => order < 0,
                    "le" => order <= 0, "gt" => order > 0, "ge" => order >= 0, _ => throw new FormatException("Unsupported comparator.") };
            }
            else matched = Compare(ValueType, actual.NumberToken, expected.NumberToken, spec.op, spec.tolerance);
            context.PublishOutput("matched", matched);
            if (matched) Succeed();
            else Fail("FLOW_ASSERT_OUTPUT_MISMATCH", spec.message.Length == 0 ? "Typed output assertion failed (" + ValueType + "/" + spec.op + ")." : spec.message);
        }
        string IFlowObjectStep.Poll(FlowStepContext context) => Poll(context.RunId, context.InstanceId, "", "");
        string IFlowObjectStep.GetError(FlowStepContext context, string errorCode) => GetError(context.RunId, context.InstanceId, "", errorCode, "");
        void IFlowObjectStep.Cancel(FlowStepContext context) => Cancel(context.RunId, context.InstanceId, "", "");
        string IFlowObjectStep.Cleanup(FlowStepContext context) => Cleanup(context.RunId, context.InstanceId, "", "");
        string IFlowObjectStep.Restore(FlowStepContext context) => Restore(context.RunId, context.InstanceId, "", "");

    }
    [FlowStep("upilot.assert_output.string", Subtitle = "验证字符串输出", Description = "比较绑定的字符串，支持 eq、ne 和 contains。")]
    public sealed class StringOutputAssertionStep : ObjectOutputAssertionStep { protected override string ValueType => "string"; }
    [FlowStep("upilot.assert_output.boolean", Subtitle = "验证布尔输出", Description = "比较绑定的布尔值，支持 eq 和 ne。")]
    public sealed class BooleanOutputAssertionStep : ObjectOutputAssertionStep { protected override string ValueType => "boolean"; }
    [FlowStep("upilot.assert_output.integer", Subtitle = "验证整数输出", Description = "比较绑定的有符号 64 位整数。")]
    public sealed class IntegerOutputAssertionStep : ObjectOutputAssertionStep { protected override string ValueType => "integer"; }
    [FlowStep("upilot.assert_output.number", Subtitle = "验证数值输出", Description = "比较绑定的有限数值；使用 approx 时必须提供 tolerance。")]
    public sealed class NumberOutputAssertionStep : ObjectOutputAssertionStep { protected override string ValueType => "number"; }
    [FlowStep("upilot.assert_output.null", Subtitle = "验证空值输出", Description = "验证显式 null 值；缺失输入会被拒绝。")]
    public sealed class NullOutputAssertionStep : ObjectOutputAssertionStep { protected override string ValueType => "null"; }
}
