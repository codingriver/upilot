using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    // The evidence formats share the existing strict parser and canonical writer.
    internal static class FlowEvidenceJson
    {
        internal static XElement Object(params (string name, XElement value)[] fields)
        {
            var value = new XElement("root", new XAttribute("type", "object"));
            foreach (var field in fields) FlowJsonCodec.SetProperty(value, field.name, field.value);
            return value;
        }
        internal static XElement Array(IEnumerable<XElement> values)
        {
            var result = new XElement("root", new XAttribute("type", "array"));
            foreach (var value in values) { var item = new XElement(value) { Name = "item" }; result.Add(item); }
            return result;
        }
        internal static XElement Text(string value) => value == null
            ? new XElement("root", new XAttribute("type", "null"))
            : new XElement("root", new XAttribute("type", "string"), value);
        internal static XElement Number(long value) => new("root", new XAttribute("type", "number"), value.ToString(CultureInfo.InvariantCulture));
        internal static XElement Boolean(bool value) => new("root", new XAttribute("type", "boolean"), value ? "true" : "false");
        internal static XElement Property(XElement value, string name) => FlowJsonSchema.Property(value, name);
        internal static string Kind(XElement value) => (string)value?.Attribute("type");
        internal static XElement Parse(string json)
        {
            var result = ParseValue(json);
            Require(Kind(result) == "object", "OBJECT_REQUIRED");
            return result;
        }
        internal static XElement ParseValue(string json)
        {
            FlowCheckpointJsonPreflight.Validate(json);
            FlowCanonicalJson.RequireUnicodeText(json);
            var result = FlowJsonCodec.ParseArtifactJson(json);
            Require(!result.DescendantsAndSelf().Attributes().Any(item => item.Name.LocalName == "__type"), "TYPE_METADATA");
            return result;
        }
        internal static void Exact(XElement value, string required, string optional = "")
        {
            Require(Kind(value) == "object", "OBJECT_REQUIRED");
            var names = value.Elements().Select(FlowJsonSchema.Name).ToArray();
            var requiredNames = required.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var allowed = requiredNames.Concat(optional.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)).ToArray();
            Require(requiredNames.All(name => names.Contains(name)) && names.All(name => allowed.Contains(name))
                && names.Distinct(StringComparer.Ordinal).Count() == names.Length, "FIELD_SET");
        }
        internal static string String(XElement value, string name, bool nullable = false)
        {
            var item = Property(value, name);
            if (nullable && Kind(item) == "null") return null;
            Require(Kind(item) == "string", "STRING_REQUIRED:" + name);
            return item.Value;
        }
        internal static long Integer(XElement value, string name)
        {
            var item = Property(value, name);
            Require(Kind(item) == "number" && long.TryParse(item.Value, NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out _), "INTEGER_REQUIRED:" + name);
            return long.Parse(item.Value, CultureInfo.InvariantCulture);
        }
        internal static bool Bool(XElement value, string name)
        {
            var item = Property(value, name);
            Require(Kind(item) == "boolean" && (item.Value == "true" || item.Value == "false"), "BOOLEAN_REQUIRED:" + name);
            return item.Value == "true";
        }
        internal static XElement[] Items(XElement value, string name)
        {
            var item = Property(value, name);
            Require(Kind(item) == "array", "ARRAY_REQUIRED:" + name);
            var result = item.Elements().ToArray();
            Require(result.Length <= FlowCheckpointJsonPreflight.MaximumCollection, "COLLECTION_LIMIT");
            return result;
        }
        internal static XElement Reference(FlowEvidenceReference value) => value == null ? Text(null)
            : Object(("path", Text(value.path)), ("bytes", Number(value.bytes)), ("sha256", Text(value.sha256)));
        internal static FlowEvidenceReference ReadReference(XElement value)
        {
            Exact(value, "path bytes sha256");
            var result = new FlowEvidenceReference { path = String(value, "path"), bytes = Integer(value, "bytes"), sha256 = String(value, "sha256") };
            ValidateReference(result); return result;
        }
        internal static void ValidateReference(FlowEvidenceReference value)
        {
            Require(value != null && !string.IsNullOrWhiteSpace(value.path) && !Path.IsPathRooted(value.path)
                && !value.path.Contains('\\') && !value.path.Contains(':')
                && value.path.Split('/').All(part => part.Length > 0 && part != "." && part != "..")
                && value.bytes >= 0
                && IsHash(value.sha256), "REFERENCE_INVALID");
        }
        internal static bool IsHash(string value) => value != null && value.Length == 64
            && value.All(item => item >= '0' && item <= '9' || item >= 'a' && item <= 'f');
        internal static XElement Metadata(object value)
        {
            Require(value is FlowDiagnostic || value is FlowLogRuleSummary, "METADATA_TYPE");
            return Object(FlowV2CheckpointSchema.Fields(value.GetType()).Select(field => {
                object item = field.GetValue(value);
                return (field.Name, field.FieldType == typeof(string) ? Text((string)item)
                    : field.FieldType == typeof(bool) ? Boolean((bool)item) : Number(Convert.ToInt64(item, CultureInfo.InvariantCulture)));
            }).ToArray());
        }
        internal static T ReadMetadata<T>(XElement value) where T : new()
        {
            Require(typeof(T) == typeof(FlowDiagnostic) || typeof(T) == typeof(FlowLogRuleSummary), "METADATA_TYPE");
            var fields = FlowV2CheckpointSchema.Fields(typeof(T));
            Exact(value, string.Join(" ", fields.Select(field => field.Name)));
            var result = new T();
            foreach (var field in fields)
            {
                object item;
                if (field.FieldType == typeof(string)) item = String(value, field.Name, true);
                else if (field.FieldType == typeof(bool)) item = Bool(value, field.Name);
                else if (field.FieldType == typeof(int)) item = checked((int)Integer(value, field.Name));
                else item = Integer(value, field.Name);
                field.SetValue(result, item);
            }
            return result;
        }
        internal static void Require(bool condition, string code)
        { if (!condition) throw new InvalidDataException("FLOW_EVIDENCE_" + code); }
    }
}
