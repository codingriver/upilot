using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>UPilot JSON/1 serialization only; FlowJsonCodec is the sole JSON parser.</summary>
    public static class FlowCanonicalJson
    {
        public const string Format = "upilot-flow-plan-json/1";
        private static readonly Regex Number = new("^(-?)(0|[1-9][0-9]*)(?:\\.([0-9]+))?(?:[eE]([+-]?[0-9]+))?$", RegexOptions.CultureInvariant);
        private static readonly UTF8Encoding Utf8 = new(false, true);

        public static string Canonicalize(string json)
        { RequireUnicodeText(json); return Write(FlowJsonCodec.ParseArtifactJson(json)); }

        internal static void RequireUnicodeText(string text)
        {
            if (text == null) throw new FormatException("JSON text is missing.");
            for (int index = 0; index < text.Length; index++)
            {
                char current = text[index];
                if (char.IsHighSurrogate(current))
                {
                    if (index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1])) throw new FormatException("Unpaired surrogate.");
                    index++;
                }
                else if (char.IsLowSurrogate(current)) throw new FormatException("Unpaired surrogate.");
            }
        }
        public static string Hash(string canonicalJson)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(Utf8.GetBytes(canonicalJson)).Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
        }
        public static string Write(XElement value)
        { var text = new StringBuilder(); Append(text, value); return text.ToString(); }

        private static void Append(StringBuilder text, XElement value)
        {
            switch ((string)value.Attribute("type"))
            {
                case "object":
                    text.Append('{'); bool first = true;
                    var properties = value.Elements().OrderBy(FlowJsonSchema.Name, StringComparer.Ordinal).ToArray();
                    if (properties.Select(FlowJsonSchema.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
                        throw new FormatException("Duplicate canonical property.");
                    foreach (var property in properties)
                    {
                        if (!first) text.Append(','); first = false;
                        String(text, FlowJsonSchema.Name(property)); text.Append(':'); Append(text, property);
                    }
                    text.Append('}'); break;
                case "array":
                    text.Append('['); bool firstItem = true;
                    foreach (var child in value.Elements())
                    { if (!firstItem) text.Append(','); firstItem = false; Append(text, child); }
                    text.Append(']'); break;
                case "string": String(text, value.Value); break;
                case "number": text.Append(NormalizeNumber(value.Value)); break;
                case "boolean":
                    if (value.Value != "true" && value.Value != "false") throw new FormatException("Invalid boolean.");
                    text.Append(value.Value); break;
                case "null": text.Append("null"); break;
                default: throw new FormatException("Unsupported canonical value type.");
            }
        }

        // Exact decimal normalization preserves integers beyond double's exact range.
        // Finite-double admission bounds magnitude; no arithmetic rounding is used.
        private static string NormalizeNumber(string raw)
        {
            var match = Number.Match(raw);
            if (!match.Success || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                || double.IsNaN(number) || double.IsInfinity(number)) throw new FormatException("Non-finite JSON number.");
            string fraction = match.Groups[3].Value;
            BigInteger exponent = match.Groups[4].Success ? BigInteger.Parse(match.Groups[4].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : BigInteger.Zero;
            string digits = (match.Groups[2].Value + fraction).TrimStart('0');
            if (digits.Length == 0) return "0";
            BigInteger power = exponent - fraction.Length;
            string trimmed = digits.TrimEnd('0'); power += digits.Length - trimmed.Length; digits = trimmed;
            BigInteger scientific = power + digits.Length - 1;
            string sign = match.Groups[1].Value;
            if (scientific >= -6 && scientific < 21)
            {
                int point = (int)(digits.Length + power);
                if (point <= 0) return sign + "0." + new string('0', -point) + digits;
                if (point >= digits.Length) return sign + digits + new string('0', point - digits.Length);
                return sign + digits.Substring(0, point) + "." + digits.Substring(point);
            }
            return sign + digits[0] + (digits.Length > 1 ? "." + digits.Substring(1) : "") + "e" + scientific.ToString(CultureInfo.InvariantCulture);
        }

        private static void String(StringBuilder text, string value)
        {
            text.Append('"');
            for (int index = 0; index < value.Length; index++)
            {
                char current = value[index];
                switch (current)
                {
                    case '"': text.Append("\\\""); break;
                    case '\\': text.Append("\\\\"); break;
                    case '\b': text.Append("\\b"); break;
                    case '\f': text.Append("\\f"); break;
                    case '\n': text.Append("\\n"); break;
                    case '\r': text.Append("\\r"); break;
                    case '\t': text.Append("\\t"); break;
                    default:
                        if (current < 0x20) text.Append("\\u" + ((int)current).ToString("x4", CultureInfo.InvariantCulture));
                        else if (char.IsHighSurrogate(current))
                        {
                            if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1])) throw new FormatException("Unpaired surrogate.");
                            text.Append(current).Append(value[++index]);
                        }
                        else if (char.IsLowSurrogate(current)) throw new FormatException("Unpaired surrogate.");
                        else text.Append(current);
                        break;
                }
            }
            text.Append('"');
        }
    }
}
