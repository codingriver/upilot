using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>The documented finite JSON-schema subset; unsupported keywords fail explicitly.</summary>
    public static class FlowJsonSchema
    {
        public static XElement Property(XElement parent, string name) => parent?.Elements()
            .FirstOrDefault(p => ((string)p.Attribute("item") ?? p.Name.LocalName) == name);
        public static string Name(XElement node) => (string)node.Attribute("item") ?? node.Name.LocalName;
        public static XElement Parse(string json)
        {
            var schema = FlowJsonCodec.ParseArtifactJson(json);
            FlowJsonCodec.RequireType(schema, "object");
            CheckSchema(schema, 0);
            return schema;
        }
        private static void CheckSchema(XElement schema, int depth)
        {
            if (depth > 32) throw new FormatException("Schema nesting exceeds 32 levels.");
            FlowJsonCodec.RequireType(schema, "object");
            foreach (var field in schema.Elements())
            {
                switch (Name(field))
                {
                    case "type":
                        FlowJsonCodec.RequireType(field, "string");
                        if (!new[] { "object", "array", "string", "boolean", "number", "integer", "null" }.Contains(field.Value))
                            throw new FormatException("Unsupported schema type: " + field.Value);
                        break;
                    case "properties":
                        FlowJsonCodec.RequireType(field, "object");
                        foreach (var child in field.Elements()) CheckSchema(child, depth + 1);
                        break;
                    case "items": CheckSchema(field, depth + 1); break;
                    case "required":
                        FlowJsonCodec.RequireType(field, "array");
                        foreach (var item in field.Elements()) FlowJsonCodec.RequireType(item, "string");
                        if (field.Elements().Select(p => p.Value).Distinct(StringComparer.Ordinal).Count() != field.Elements().Count())
                            throw new FormatException("Duplicate required schema key.");
                        break;
                    case "additionalProperties": case "uniqueItems": FlowJsonCodec.RequireType(field, "boolean"); break;
                    case "enum": FlowJsonCodec.RequireType(field, "array"); break;
                    case "minimum": case "maximum": FlowJsonCodec.RequireType(field, "number"); break;
                    case "minLength": case "maxLength": case "minItems": case "maxItems":
                        FlowJsonCodec.RequireType(field, "number");
                        if (!int.TryParse(field.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int length) || length < 0)
                            throw new FormatException("Schema length must be a nonnegative Int32.");
                        break;
                    case "default": break; // Annotation only; readers decide how missing values use defaults.
                    case "description": case "title": FlowJsonCodec.RequireType(field, "string"); break;
                    default: throw new FormatException("Unsupported schema keyword: " + Name(field));
                }
            }
        }
        public static void Validate(XElement value, XElement schema, string path = "$")
        {
            var expected = Property(schema, "type")?.Value;
            string actual = (string)value.Attribute("type");
            if (expected == "integer")
            {
                if (actual != "number" || !decimal.TryParse(value.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || decimal.Truncate(n) != n)
                    throw Invalid(path, "must be an integer.");
            }
            else if (expected != null && actual != expected) throw Invalid(path, "must be " + expected + ".");
            var choices = Property(schema, "enum");
            if (choices != null && !choices.Elements().Any(c => Equivalent(c, value)))
                throw Invalid(path, "is not an allowed value.");
            if (actual == "number")
            {
                if (Property(schema, "minimum") is XElement min && CompareNumbers(value.Value, min.Value) < 0
                    || Property(schema, "maximum") is XElement max && CompareNumbers(value.Value, max.Value) > 0)
                    throw Invalid(path, "is outside numeric bounds.");
            }
            if (actual == "string") ValidateLength(value.Value.Length, schema, "minLength", "maxLength", path);
            if (actual == "array") ValidateLength(value.Elements().Count(), schema, "minItems", "maxItems", path);
            if (actual == "array" && Property(schema, "uniqueItems")?.Value == "true")
            {
                var seen = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
                int index = 0;
                foreach (var item in value.Elements())
                {
                    if (!seen.Add(FlowCanonicalJson.Write(item)))
                        throw Invalid(path + "[" + index + "]", "duplicates an earlier array item.");
                    index++;
                }
            }
            if (actual == "object")
            {
                var properties = Property(schema, "properties");
                foreach (var required in Property(schema, "required")?.Elements() ?? Enumerable.Empty<XElement>())
                    if (Property(value, required.Value) == null) throw Invalid(path + "." + required.Value, "is required.");
                foreach (var field in value.Elements())
                {
                    var fieldSchema = Property(properties, Name(field));
                    if (fieldSchema != null) Validate(field, fieldSchema, path + "." + Name(field));
                    else if (Property(schema, "additionalProperties")?.Value == "false")
                        throw Invalid(path + "." + Name(field), "is not declared.");
                }
            }
            else if (actual == "array" && Property(schema, "items") is XElement items)
            {
                int index = 0;
                foreach (var child in value.Elements()) Validate(child, items, path + "[" + index++ + "]");
            }
        }
        private static void ValidateLength(int count, XElement schema, string minimum, string maximum, string path)
        {
            if (Property(schema, minimum) is XElement min && count < int.Parse(min.Value, CultureInfo.InvariantCulture))
                throw Invalid(path, $"is outside length bounds: actual={count}, {minimum}={min.Value}.");
            if (Property(schema, maximum) is XElement max && count > int.Parse(max.Value, CultureInfo.InvariantCulture))
                throw Invalid(path, $"is outside length bounds: actual={count}, {maximum}={max.Value}.");
        }
        private static FlowArgumentValidationException Invalid(string path, string message) =>
            new("FLOW_ARGUMENT_SCHEMA_INVALID", path, path + " " + message);
        // Compare decimal tokens exactly without binary64 rounding or allocating exponent-sized integers.
        private static int CompareNumbers(string a, string b)
        {
            var left = NumericKey(a); var right = NumericKey(b);
            int signLeft = left.digits == "0" ? 0 : left.digits[0] == '-' ? -1 : 1;
            int signRight = right.digits == "0" ? 0 : right.digits[0] == '-' ? -1 : 1;
            if (signLeft != signRight) return signLeft.CompareTo(signRight);
            if (signLeft == 0) return 0;
            string x = left.digits.TrimStart('-'), y = right.digits.TrimStart('-');
            int magnitude = (left.power + x.Length).CompareTo(right.power + y.Length);
            if (magnitude != 0) return signLeft * magnitude;
            int width = Math.Max(x.Length, y.Length);
            return signLeft * string.CompareOrdinal(x.PadRight(width, '0'), y.PadRight(width, '0'));
        }
        private static bool Equivalent(XElement a, XElement b)
        {
            if ((string)a.Attribute("type") != (string)b.Attribute("type")) return false;
            if ((string)a.Attribute("type") == "object")
                return a.Elements().Count() == b.Elements().Count()
                    && a.Elements().All(p => Property(b, Name(p)) is XElement other && Equivalent(p, other));
            if ((string)a.Attribute("type") == "array")
                return a.Elements().Count() == b.Elements().Count() && a.Elements().Zip(b.Elements(), Equivalent).All(v => v);
            if ((string)a.Attribute("type") == "number")
                return NumericKey(a.Value).Equals(NumericKey(b.Value));
            return a.Value == b.Value;
        }
        // JSON enum equality is exact, including Int64 values beyond binary64 precision.
        private static (string digits, System.Numerics.BigInteger power) NumericKey(string value)
        {
            int exponentIndex = value.IndexOfAny(new[] { 'e', 'E' });
            var power = exponentIndex < 0 ? System.Numerics.BigInteger.Zero
                : System.Numerics.BigInteger.Parse(value.Substring(exponentIndex + 1), CultureInfo.InvariantCulture);
            string mantissa = exponentIndex < 0 ? value : value.Substring(0, exponentIndex);
            bool negative = mantissa[0] == '-';
            if (negative) mantissa = mantissa.Substring(1);
            int dot = mantissa.IndexOf('.');
            if (dot >= 0) { power -= mantissa.Length - dot - 1; mantissa = mantissa.Remove(dot, 1); }
            mantissa = mantissa.TrimStart('0');
            if (mantissa.Length == 0) return ("0", System.Numerics.BigInteger.Zero);
            string digits = mantissa.TrimEnd('0');
            power += mantissa.Length - digits.Length;
            return ((negative ? "-" : "") + digits, power);
        }
    }
}
