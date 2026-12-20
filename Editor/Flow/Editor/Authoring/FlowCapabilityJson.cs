using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    internal static class FlowCapabilityJson
    {
        internal static XElement Object(string json, params string[] allowed)
        {
            FlowStepJsonCodec.ValidateArtifactJson(json);
            var root = FlowStepJsonCodec.ParseObject(json);
            Fields(root, allowed);
            return root;
        }
        internal static void Fields(XElement root, params string[] allowed)
        {
            FlowStepJsonCodec.RequireType(root, "object");
            foreach (var field in root.Elements())
                if (!allowed.Contains((string)field.Attribute("item") ?? field.Name.LocalName, StringComparer.Ordinal))
                    throw new FormatException("Unknown argument: " + field.Name.LocalName);
        }
        internal static string String(XElement root, string key, string fallback = "", bool required = false)
        {
            var node = root.Element(key);
            if (node == null) { if (required) throw new FormatException(key + " is required."); return fallback; }
            FlowStepJsonCodec.RequireType(node, "string");
            if (required && string.IsNullOrWhiteSpace(node.Value)) throw new FormatException(key + " must be nonempty.");
            return node.Value;
        }
        internal static bool Boolean(XElement root, string key, bool fallback = false)
        {
            var node = root.Element(key); if (node == null) return fallback;
            FlowStepJsonCodec.RequireType(node, "boolean"); return node.Value == "true";
        }
        internal static double Number(XElement root, string key, double fallback = 0)
        {
            var node = root.Element(key); if (node == null) return fallback;
            FlowStepJsonCodec.RequireType(node, "number");
            if (!double.TryParse(node.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                || !FlowJson.Finite(value)) throw new FormatException(key + " must be finite.");
            return value;
        }
        internal static int Integer(XElement root, string key, int fallback = -1)
        {
            var node = root.Element(key); if (node == null) return fallback;
            FlowStepJsonCodec.RequireType(node, "number");
            if (!int.TryParse(node.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
                throw new FormatException(key + " must be an integer.");
            return value;
        }
        internal static string Json(XElement node)
        {
            if (node == null) throw new FormatException("A JSON value is required.");
            // An escaped property (for example a run/occurrence key) carries XML namespace and
            // member-name attributes. They belong to its parent, not to the extracted JSON value.
            return FlowStepJsonCodec.WriteJson(new XElement("root", node.Attribute("type"), node.Nodes()));
        }
    }
}
