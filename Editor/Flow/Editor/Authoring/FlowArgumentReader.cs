using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Immutable strict JSON arguments. Missing fields may use defaults; explicit null never does.</summary>
    public sealed class FlowArgumentReader
    {
        private readonly XElement _root;
        private readonly XElement _schema;
        private readonly FlowFieldLimits _limits = FlowFieldLimits.Current;
        private int FieldLimit(string name, string constraint, int fallback) =>
            int.TryParse(FlowArgumentSchema.Property(FieldSchema(name), constraint)?.Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out var bound) ? bound : fallback;
        private FlowArgumentReader(XElement root, XElement schema) { _root = new XElement(root); _schema = schema; }

        /// <summary>Parse a strict, bounded JSON object through the official definition service.</summary>
        public static FlowArgumentReader Read(string json, FlowArgumentSchema schema = null, int maxLength = FlowFieldLimits.Inherit, int maxDepth = FlowFieldLimits.Inherit)
        {
            FlowInputJsonLimits.Resolve(ref maxLength, ref maxDepth);
            if (string.IsNullOrWhiteSpace(json) || json.Length > maxLength) throw new FormatException("Expected a bounded JSON object.");
            CheckDepthBudget(json, maxDepth);
            var services = FlowServiceBinding.DefinitionServices;
            services.ValidateArtifactJson(json);
            var root = services.ParseObject(json);
            var snapshot = schema?.Snapshot();
            if (snapshot != null) { services.ValidateSchema(root, snapshot); ValidateTyped(root, snapshot); }
            return new FlowArgumentReader(root, snapshot);
        }

        /// <summary>Read a prepared immutable object without reparsing; cache its encoding for the existing resource budgets.</summary>
        public static FlowArgumentReader Read(FlowJsonValue value, FlowArgumentSchema schema = null, int maxLength = FlowFieldLimits.Inherit, int maxDepth = FlowFieldLimits.Inherit)
        {
            FlowInputJsonLimits.Resolve(ref maxLength, ref maxDepth);
            if (value == null || value.Kind != "object") throw new FormatException("Expected a JSON object.");
            string json = value.ToJson();
            if (json.Length > maxLength) throw new FormatException("Expected a bounded JSON object.");
            CheckDepthBudget(json, maxDepth);
            var shape = schema?.Snapshot();
            if (shape != null) { FlowServiceBinding.DefinitionServices.ValidateSchema(value.Node, shape); ValidateTyped(value.Node, shape); }
            return new FlowArgumentReader(value.Node, shape, true);
        }
        private FlowArgumentReader(XElement root, XElement schema, bool immutable) { _root = root; _schema = schema; }

        /// <summary>Merge executor-resolved input values over arguments, then validate the immutable result.</summary>
        public static FlowArgumentReader Merge(string arguments, string inputs, FlowArgumentSchema schema, int maxLength = FlowFieldLimits.Inherit, int maxDepth = FlowFieldLimits.Inherit)
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            FlowInputJsonLimits.Resolve(ref maxLength, ref maxDepth);
            var a = Read(arguments, maxLength: maxLength, maxDepth: maxDepth);
            var b = Read(inputs, maxLength: maxLength, maxDepth: maxDepth);
            var shape = schema.Snapshot();
            // Required values may be supplied by bindings; unknown/wrongly typed source fields still fail before replacement.
            FlowArgumentSchema.Property(shape, "required")?.Remove();
            foreach (var source in new[] { a._root, b._root })
            { FlowServiceBinding.DefinitionServices.ValidateSchema(source, shape); ValidateTyped(source, shape); }
            var merged = new XElement(a._root);
            foreach (var field in b._root.Elements())
                FlowServiceBinding.DefinitionServices.SetProperty(merged, FlowServiceBinding.DefinitionServices.SchemaName(field), new XElement(field));
            var complete = schema.Snapshot();
            FlowServiceBinding.DefinitionServices.ValidateSchema(merged, complete); ValidateTyped(merged, complete);
            // Preserve the combined size/depth budget without encoding and reparsing the merged tree.
            if (FlowServiceBinding.DefinitionServices.WriteJson(merged).Length > maxLength) throw new FormatException("Expected a bounded JSON object.");
            return new FlowArgumentReader(merged, complete, true);
        }

        /// <summary>Whether the original object explicitly supplies a field, including null.</summary>
        public bool Contains(string name) => FlowArgumentSchema.Property(_root, name) != null;
        /// <summary>Whether an explicitly supplied field is JSON null.</summary>
        public bool IsNull(string name) => (string)FlowArgumentSchema.Property(_root, name)?.Attribute("type") == "null";
        /// <summary>Original object JSON, without materializing defaults or exposing mutable nodes.</summary>
        public string ToJson() => FlowServiceBinding.DefinitionServices.WriteJson(_root);
        /// <summary>Read a Boolean without string coercion.</summary>
        public bool Boolean(string name, bool fallback = false)
        { var node = Value(name); if (node == null) return fallback; Require(node, "boolean"); return node.Value == "true"; }
        /// <summary>Read an Int64 token without decimal/exponent coercion or precision loss.</summary>
        public long Integer(string name, long fallback = 0, long min = long.MinValue, long max = long.MaxValue)
        {
            var node = Value(name); long value = node == null ? fallback : Int64(node);
            if (value < min || value > max) throw new FormatException(name + " is outside integer bounds.");
            return value;
        }
        /// <summary>Read a finite double with optional inclusive bounds.</summary>
        public double Number(string name, double fallback = 0, double min = -double.MaxValue, double max = double.MaxValue)
        {
            var node = Value(name); double value = fallback;
            if (node != null) { Require(node, "number"); if (!double.TryParse(node.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) throw new FormatException(name + " must be numeric."); }
            if (!FlowArgumentSchema.Finite(value) || value < min || value > max) throw new FormatException(name + " is outside finite numeric bounds.");
            return value;
        }
        /// <summary>Read a string without coercion; optionally require non-whitespace text and exact choices.</summary>
        public string String(string name, string fallback = "", bool nonempty = false, int maxLength = int.MaxValue, params string[] allowed)
        {
            var node = Value(name); if (node != null) Require(node, "string");
            string value = node?.Value ?? fallback;
            if (value != null && value.Length > maxLength)
                throw new FormatException($"{name} is outside length bounds: actual={value.Length}, maxLength={maxLength}.");
            if (value == null || nonempty && string.IsNullOrWhiteSpace(value) || allowed.Length > 0 && !allowed.Contains(value, StringComparer.Ordinal))
                throw new FormatException(name + " is outside string bounds.");
            return value;
        }
        /// <summary>Read nonblank text under the declared field bound or the captured project default.</summary>
        public string Text(string name, string fallback, params string[] allowed) => String(name, fallback, true, FieldLimit(name, "maxLength", _limits.StringLength), allowed);
        /// <summary>Read a bounded array of strict Int64 values; returns an independent copy.</summary>
        public long[] Integers(string name, long[] fallback = null, int maxItems = FlowFieldLimits.Inherit)
        {
            var node = ArrayField(name, maxItems, fallback?.Length ?? 0);
            if (node == null) return (long[])(fallback ?? Array.Empty<long>()).Clone();
            return node.Elements().Select(Int64).ToArray();
        }
        /// <summary>Read a bounded string array without coercion; returns an independent copy.</summary>
        public string[] Strings(string name, string[] fallback = null, int maxItems = FlowFieldLimits.Inherit)
        {
            var node = ArrayField(name, maxItems, fallback?.Length ?? 0);
            if (node == null) return (string[])(fallback ?? Array.Empty<string>()).Clone();
            return node.Elements().Select(v => { Require(v, "string"); return v.Value; }).ToArray();
        }
        private XElement ArrayField(string name, int maxItems, int fallbackCount)
        {
            if (maxItems == FlowFieldLimits.Inherit) maxItems = FieldLimit(name, "maxItems", _limits.ArrayItems);
            var node = Value(name);
            if (node != null) Require(node, "array");
            int count = node == null ? fallbackCount : node.Elements().Count();
            if (count > maxItems) throw new FormatException($"{name} has too many items: actual={count}, maxItems={maxItems}.");
            return node;
        }
        private XElement Value(string name) => FlowArgumentSchema.Property(_root, name) ?? FlowArgumentSchema.Property(FieldSchema(name), "default");
        private XElement FieldSchema(string name) => FlowArgumentSchema.Property(FlowArgumentSchema.Property(_schema, "properties"), name);
        private static void Require(XElement node, string type) => FlowServiceBinding.DefinitionServices.RequireType(node, type);
        private static long Int64(XElement node)
        {
            Require(node, "number");
            if (!long.TryParse(node.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value)) throw new FormatException("Expected an Int64 JSON token.");
            return value;
        }
        // A resource budget before the shared parser, not an alternate JSON grammar implementation.
        private static void CheckDepthBudget(string json, int maxDepth)
        {
            int depth = 0; bool quoted = false, escaped = false;
            foreach (char value in json)
            {
                if (quoted)
                {
                    if (escaped) escaped = false;
                    else if (value == '\\') escaped = true;
                    else if (value == '"') quoted = false;
                }
                else if (value == '"') quoted = true;
                else if (value == '{' || value == '[')
                { if (++depth > maxDepth) throw new FormatException("Argument nesting limit exceeded."); }
                else if (value == '}' || value == ']') depth--;
            }
        }
        internal static void ValidateTyped(XElement value, XElement schema)
        {
            string type = FlowArgumentSchema.Property(schema, "type")?.Value;
            if (type == "integer") Int64(value);
            if ((string)value.Attribute("type") == "object")
                foreach (var field in value.Elements())
                {
                    var declaration = FlowArgumentSchema.Property(FlowArgumentSchema.Property(schema, "properties"), FlowServiceBinding.DefinitionServices.SchemaName(field));
                    if (declaration != null) ValidateTyped(field, declaration);
                }
            if ((string)value.Attribute("type") == "array" && FlowArgumentSchema.Property(schema, "items") is XElement items)
                foreach (var item in value.Elements()) ValidateTyped(item, items);
        }
    }
}
