using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>A finite object declaration shared by metadata and strict argument validation.</summary>
    public sealed class FlowArgumentSchema
    {
        private readonly FlowFieldLimits _limits = FlowFieldLimits.Current;
        private readonly XElement _schema = FlowServiceBinding.DefinitionServices.ParseObject("{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}");

        /// <summary>Declare an optional or required Boolean, with an optional default.</summary>
        public FlowArgumentSchema Boolean(string name, bool? defaultValue = null, bool required = false) =>
            Add(name, Scalar("boolean", defaultValue.HasValue ? Node("default", "boolean", defaultValue.Value ? "true" : "false") : null), required);

        /// <summary>Declare a strict Int64, inclusive bounds and an optional default.</summary>
        public FlowArgumentSchema Integer(string name, long? defaultValue = null, long min = long.MinValue, long max = long.MaxValue, bool required = false) =>
            Add(name, IntegerNode(defaultValue, min, max), required);

        /// <summary>Declare a finite double, inclusive bounds and an optional default.</summary>
        public FlowArgumentSchema Number(string name, double? defaultValue = null, double min = -double.MaxValue, double max = double.MaxValue, bool required = false)
        {
            if (!Finite(min) || !Finite(max) || min > max || defaultValue.HasValue && !Finite(defaultValue.Value)) throw new ArgumentException("Invalid numeric declaration.");
            return Add(name, Scalar("number", Numeric("minimum", min), Numeric("maximum", max), defaultValue.HasValue ? Numeric("default", defaultValue.Value) : null), required);
        }

        /// <summary>Declare a string, UTF-16 length bounds, optional default and exact ordinal choices.</summary>
        public FlowArgumentSchema String(string name, string defaultValue = null, int minLength = 0, int maxLength = FlowFieldLimits.Inherit, bool required = false, params string[] allowed)
        {
            if (maxLength == FlowFieldLimits.Inherit) maxLength = _limits.StringLength;
            Lengths(minLength, maxLength);
            var field = Scalar("string", Numeric("minLength", minLength), Numeric("maxLength", maxLength), defaultValue == null ? null : Node("default", "string", defaultValue));
            if (allowed == null || allowed.Any(v => v == null)) throw new ArgumentException("Invalid string choices.");
            if (allowed.Length > 0) field.Add(new XElement("enum", new XAttribute("type", "array"), allowed.Select(v => Node("item", "string", v))));
            return Add(name, field, required);
        }

        /// <summary>Declare a nested, closed argument object; retain an independent snapshot of its schema.</summary>
        public FlowArgumentSchema Object(string name, FlowArgumentSchema members, bool required = false) =>
            Add(name, (members ?? throw new ArgumentNullException(nameof(members))).Snapshot(), required);

        /// <summary>Declare an Int64 array with item bounds and a bounded item count.</summary>
        public FlowArgumentSchema IntegerArray(string name, long[] defaultValue = null, int minItems = 0, int maxItems = FlowFieldLimits.Inherit,
            long min = long.MinValue, long max = long.MaxValue, bool required = false, bool uniqueItems = false) =>
            AddArray(name, IntegerNode(null, min, max), defaultValue?.Select(v => Numeric("item", v)).ToArray(), minItems, maxItems, required, uniqueItems);

        /// <summary>Declare a string array with a bounded item count.</summary>
        public FlowArgumentSchema StringArray(string name, string[] defaultValue = null, int minItems = 0, int maxItems = FlowFieldLimits.Inherit, bool required = false, bool uniqueItems = false) =>
            AddArray(name, Scalar("string"), defaultValue?.Select(v => Node("item", "string", v ?? throw new ArgumentException("Null array default."))).ToArray(), minItems, maxItems, required, uniqueItems);

        /// <summary>Declare a bounded array of closed argument objects.</summary>
        public FlowArgumentSchema ObjectArray(string name, FlowArgumentSchema members, int minItems, int maxItems, bool required = false) =>
            AddArray(name, (members ?? throw new ArgumentNullException(nameof(members))).Snapshot(), null, minItems, maxItems, required, false);

        /// <summary>Serialize the same declaration used by Read; default is annotation, never a replacement for explicit null.</summary>
        public string ToJson() => FlowServiceBinding.DefinitionServices.WriteJson(_schema);

        /// <summary>Parse and validate a bounded JSON object, snapshotting this declaration.</summary>
        public FlowArgumentReader Read(string json, int maxLength = FlowFieldLimits.Inherit, int maxDepth = FlowFieldLimits.Inherit) => FlowArgumentReader.Read(json, this, maxLength, maxDepth);

        internal XElement Snapshot(bool includeRequired = true)
        {
            var snapshot = new XElement(_schema);
            if (!includeRequired) Property(snapshot, "required")?.Remove();
            return snapshot;
        }
        internal static XElement Property(XElement value, string name) => FlowServiceBinding.DefinitionServices.SchemaProperty(value, name);
        internal static XElement Node(string name, string type, string value) => new XElement(name, new XAttribute("type", type), value);
        internal static XElement Numeric(string name, long value) => Node(name, "number", value.ToString(CultureInfo.InvariantCulture));
        internal static XElement Numeric(string name, double value) => Node(name, "number", value.ToString("R", CultureInfo.InvariantCulture));
        internal static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        private static XElement Scalar(string type, params XElement[] constraints) => new XElement("root", new XAttribute("type", "object"), Node("type", "string", type), constraints.Where(v => v != null));
        private static XElement IntegerNode(long? value, long min, long max)
        {
            if (min > max) throw new ArgumentException("Invalid integer bounds.");
            return Scalar("integer", Numeric("minimum", min), Numeric("maximum", max), value.HasValue ? Numeric("default", value.Value) : null);
        }
        private static void Lengths(int min, int max)
        { if (min < 0 || max < min) throw new ArgumentException("Invalid length bounds."); }
        private FlowArgumentSchema AddArray(string name, XElement items, XElement[] defaults, int min, int max, bool required, bool uniqueItems)
        {
            if (max == FlowFieldLimits.Inherit) max = _limits.ArrayItems;
            Lengths(min, max); items.Name = "items";
            return Add(name, Scalar("array", items, Numeric("minItems", min), Numeric("maxItems", max), uniqueItems ? Node("uniqueItems", "boolean", "true") : null,
                defaults == null ? null : new XElement("default", new XAttribute("type", "array"), defaults)), required);
        }
        private FlowArgumentSchema Add(string name, XElement field, bool required)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Argument name is required.");
            var properties = Property(_schema, "properties");
            if (Property(properties, name) != null) throw new ArgumentException("Duplicate argument: " + name);
            var services = FlowServiceBinding.DefinitionServices;
            services.ParseSchema(services.WriteJson(field));
            var fallback = Property(field, "default");
            if (fallback != null) { services.ValidateSchema(fallback, field); FlowArgumentReader.ValidateTyped(fallback, field); }
            services.SetProperty(properties, name, field);
            if (required)
            {
                var keys = Property(_schema, "required");
                if (keys == null) { keys = new XElement("required", new XAttribute("type", "array")); _schema.Add(keys); }
                keys.Add(Node("item", "string", name));
            }
            return this;
        }
    }
}
