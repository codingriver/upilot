using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    public sealed class FlowValue
    {
        public string type, valueJson;
        public static FlowValue FromJson(string type, string valueJson)
        {
            var value = new FlowValue { type = type, valueJson = valueJson };
            FlowValueComparer.Validate(value); return value;
        }
        public static FlowValue Boolean(bool value) => FromJson("boolean", value ? "true" : "false");
        public static FlowValue String(string value)
        {
            var node = new XElement("root", new XAttribute("type", "string"), value ?? "");
            return FromJson("string", FlowStepJsonCodec.WriteJson(node));
        }
        public static FlowValue Integer(long value) => FromJson("integer", value.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Typed, finite, culture-independent comparisons. No reflection or arbitrary predicates.</summary>
    public static class FlowValueComparer
    {
        public static void Validate(FlowValue value)
        {
            if (value == null) throw new FormatException("A typed value is required.");
            FlowStepJsonCodec.ValidateArtifactJson(value.valueJson);
            var node = FlowStepJsonCodec.ParseJson(value.valueJson);
            switch (value.type)
            {
                case "boolean": FlowStepJsonCodec.RequireType(node, "boolean"); break;
                case "string": case "enum": FlowStepJsonCodec.RequireType(node, "string"); break;
                case "integer":
                    FlowStepJsonCodec.RequireType(node, "number");
                    if (!long.TryParse(node.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                        throw new FormatException("Expected a signed 64-bit integer.");
                    break;
                case "number": ReadNumber(node); break;
                case "vector2": case "vector3": case "vector4": case "color": case "quaternion":
                    FlowStepJsonCodec.RequireType(node, "array");
                    int count = value.type == "vector2" ? 2 : value.type == "vector3" ? 3 : 4;
                    if (node.Elements().Count() != count) throw new FormatException("Wrong value component count.");
                    foreach (var component in node.Elements()) ReadNumber(component);
                    break;
                case "assetReference":
                    if ((string)node.Attribute("type") == "null") break;
                    FlowCapabilityJson.Fields(node, "guid", "localFileId");
                    var guid = FlowCapabilityJson.String(node, "guid", required: true);
                    if (guid.Length != 32 || guid.Any(c => !Uri.IsHexDigit(c)))
                        throw new FormatException("GUID must contain exactly 32 hexadecimal characters.");
                    if (!long.TryParse(FlowCapabilityJson.String(node, "localFileId", required: true),
                        NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) throw new FormatException("Invalid localFileId.");
                    break;
                default: throw new FormatException("Unsupported valueType: " + value.type);
            }
        }

        public static void ValidateComparison(FlowValue expected, string op, double tolerance)
        {
            Validate(expected);
            if (!FlowJson.Finite(tolerance) || tolerance < 0) throw new FormatException("tolerance must be finite and nonnegative.");
            if (op == "eq") { if (tolerance != 0) throw new FormatException("Use approx for a tolerance."); return; }
            if (op == "contains" && expected.type == "string" && tolerance == 0) return;
            if (new[] { "gt", "gte", "lt", "lte" }.Contains(op)
                && (expected.type == "integer" || expected.type == "number") && tolerance == 0) return;
            if (op == "approx" && (expected.type == "number" || expected.type == "vector2" || expected.type == "vector3"
                || expected.type == "vector4" || expected.type == "color" || expected.type == "quaternion")) return;
            throw new FormatException("Comparator is not supported for this value type.");
        }

        public static bool Matches(FlowValue actual, FlowValue expected, string op = "eq", double tolerance = 0)
        {
            Validate(actual); ValidateComparison(expected, op, tolerance);
            if (actual.type != expected.type) throw new FormatException("Observed and expected value types differ.");
            var a = FlowStepJsonCodec.ParseJson(actual.valueJson); var b = FlowStepJsonCodec.ParseJson(expected.valueJson);
            if (op == "contains") return a.Value.Contains(b.Value);
            if (actual.type == "integer")
            {
                long left = long.Parse(a.Value, CultureInfo.InvariantCulture), right = long.Parse(b.Value, CultureInfo.InvariantCulture);
                return Order(left.CompareTo(right), op);
            }
            if (actual.type == "number")
            {
                double left = ReadNumber(a), right = ReadNumber(b);
                return op == "approx" ? Math.Abs(left - right) <= tolerance : Order(left.CompareTo(right), op);
            }
            if ((string)a.Attribute("type") == "array")
                return a.Elements().Zip(b.Elements(), (x, y) => op == "approx"
                    ? Math.Abs(ReadNumber(x) - ReadNumber(y)) <= tolerance : ReadNumber(x) == ReadNumber(y)).All(x => x);
            if (actual.type == "assetReference")
            {
                if ((string)a.Attribute("type") == "null" || (string)b.Attribute("type") == "null")
                    return (string)a.Attribute("type") == (string)b.Attribute("type");
                return string.Equals(a.Element("guid").Value, b.Element("guid").Value, StringComparison.OrdinalIgnoreCase)
                    && long.Parse(a.Element("localFileId").Value, CultureInfo.InvariantCulture)
                    == long.Parse(b.Element("localFileId").Value, CultureInfo.InvariantCulture);
            }
            return string.Equals(a.Value, b.Value, StringComparison.Ordinal);
        }
        private static bool Order(int order, string op) => op switch
        { "eq" => order == 0, "gt" => order > 0, "gte" => order >= 0, "lt" => order < 0, "lte" => order <= 0, _ => false };
        internal static double ReadNumber(XElement node)
        {
            FlowStepJsonCodec.RequireType(node, "number");
            if (!double.TryParse(node.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                || !FlowJson.Finite(number)) throw new FormatException("Expected a finite number.");
            return number;
        }
    }
}
