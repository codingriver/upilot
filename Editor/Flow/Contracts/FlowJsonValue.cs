using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Immutable JSON value. Containers share immutable children; number tokens retain their precision.</summary>
    public sealed class FlowJsonValue
    {
        private readonly string _scalar;
        private readonly IReadOnlyDictionary<string, FlowJsonValue> _properties;
        private readonly IReadOnlyList<FlowJsonValue> _items;
        private string _json;
        private XElement _node;
        public string Kind { get; }
        public bool IsNull => Kind == "null";
        public IReadOnlyDictionary<string, FlowJsonValue> Properties
        { get { Require("object"); return _properties; } }
        public IReadOnlyList<FlowJsonValue> Items
        { get { Require("array"); return _items; } }
        public static FlowJsonValue Null { get; } = new FlowJsonValue("null", "");
        public static FlowJsonValue EmptyObject { get; } = Object(Array.Empty<KeyValuePair<string, FlowJsonValue>>());
        private FlowJsonValue(string kind, string scalar = null,
            IReadOnlyDictionary<string, FlowJsonValue> properties = null, IReadOnlyList<FlowJsonValue> items = null)
        { Kind = kind; _scalar = scalar; _properties = properties; _items = items; }

        public static FlowJsonValue From(string value)
        {
            if (value == null) return Null;
            new UTF8Encoding(false, true).GetByteCount(value);
            return new FlowJsonValue("string", value);
        }
        public static FlowJsonValue From(bool value) => new FlowJsonValue("boolean", value ? "true" : "false");
        public static FlowJsonValue From(long value) => new FlowJsonValue("number", value.ToString(CultureInfo.InvariantCulture));
        public static FlowJsonValue From(ulong value) => new FlowJsonValue("number", value.ToString(CultureInfo.InvariantCulture));
        public static FlowJsonValue From(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) throw new FormatException("A finite JSON number is required.");
            return new FlowJsonValue("number", value.ToString("R", CultureInfo.InvariantCulture));
        }
        public static FlowJsonValue Object(IEnumerable<KeyValuePair<string, FlowJsonValue>> properties)
        {
            if (properties == null) throw new ArgumentNullException(nameof(properties));
            var copy = new Dictionary<string, FlowJsonValue>(StringComparer.Ordinal);
            foreach (var pair in properties)
            {
                if (pair.Key == null || pair.Value == null) throw new ArgumentException("JSON properties require names and values; use Null for explicit null.");
                new UTF8Encoding(false, true).GetByteCount(pair.Key);
                copy.Add(pair.Key, pair.Value);
            }
            return new FlowJsonValue("object", properties: new ReadOnlyDictionary<string, FlowJsonValue>(copy));
        }
        public static FlowJsonValue ArrayValue(params FlowJsonValue[] values)
        {
            if (values == null || values.Any(item => item == null)) throw new ArgumentException("Array values cannot be missing.");
            return new FlowJsonValue("array", items: Array.AsReadOnly((FlowJsonValue[])values.Clone()));
        }
        public FlowJsonValue Property(string name)
        { Require("object"); return _properties.TryGetValue(name, out var value) ? value : null; }
        public bool Contains(string name) => Property(name) != null;
        public FlowJsonValue With(string name, FlowJsonValue value)
        {
            var copy = new Dictionary<string, FlowJsonValue>(Properties, StringComparer.Ordinal);
            copy[name] = value ?? throw new ArgumentNullException(nameof(value));
            return Object(copy);
        }
        public FlowJsonValue Without(string name)
        {
            var copy = new Dictionary<string, FlowJsonValue>(Properties, StringComparer.Ordinal);
            copy.Remove(name); return Object(copy);
        }
        public string String() { Require("string"); return _scalar; }
        public bool Boolean() { Require("boolean"); return _scalar == "true"; }
        public string NumberToken { get { Require("number"); return _scalar; } }
        public long Integer()
        {
            Require("number");
            if (!long.TryParse(_scalar, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
                throw new FormatException("Expected an Int64 JSON token.");
            return value;
        }
        public double Number()
        {
            Require("number");
            if (!double.TryParse(_scalar, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                || double.IsNaN(value) || double.IsInfinity(value)) throw new FormatException("Expected a finite number.");
            return value;
        }
        public string String(string name, string fallback = "") => Property(name)?.String() ?? fallback;
        public long Integer(string name, long fallback = 0) => Property(name)?.Integer() ?? fallback;
        public double Number(string name, double fallback = 0) => Property(name)?.Number() ?? fallback;
        public bool Boolean(string name, bool fallback = false) => Property(name)?.Boolean() ?? fallback;
        public string ToJson() => _json ??= WriteNode(Node);
        private void Require(string kind)
        { if (Kind != kind) throw new FormatException("Expected JSON " + kind + "."); }

        // Only the package codec constructs values from parsed nodes. No mutable node escapes to callers.
        internal static FlowJsonValue FromNode(XElement node)
        {
            if (node == null) throw new ArgumentNullException(nameof(node));
            string kind = (string)node.Attribute("type");
            if (kind == "object") return Object(node.Elements().Select(item =>
                new KeyValuePair<string, FlowJsonValue>((string)item.Attribute("item") ?? item.Name.LocalName, FromNode(item))));
            if (kind == "array") return ArrayValue(node.Elements().Select(FromNode).ToArray());
            if (kind == "null") return Null;
            if (kind == "string") return From(node.Value);
            if (kind != "number" && kind != "boolean") throw new FormatException("Invalid JSON value kind.");
            return new FlowJsonValue(kind, node.Value);
        }
        internal XElement Node
        {
            get
            {
                if (_node != null) return _node;
                var root = new XElement("root", new XAttribute("type", Kind));
                if (Kind == "object")
                    foreach (var field in _properties)
                        root.Add(new XElement(XName.Get("item", "item"), new XAttribute("item", field.Key),
                            new XAttribute("type", field.Value.Kind), field.Value.Node.Nodes()));
                else if (Kind == "array")
                    foreach (var item in _items) root.Add(new XElement("item", new XAttribute("type", item.Kind), item.Node.Nodes()));
                else if (Kind != "null") root.Add(_scalar);
                return _node = root;
            }
        }
        // This is the existing framework writer, shared by Core and object values; parsing remains in Core.
        internal static string WriteNode(XElement element)
        {
            if (element == null) throw new ArgumentNullException(nameof(element));
            var root = new XElement(element) { Name = "root" };
            root.Attribute("item")?.Remove();
            using var stream = new MemoryStream();
            using (var writer = JsonReaderWriterFactory.CreateJsonWriter(stream, Encoding.UTF8, false))
            { root.WriteTo(writer); writer.Flush(); }
            return Encoding.UTF8.GetString(stream.ToArray());
        }
    }
}
