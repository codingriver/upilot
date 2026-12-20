using System;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    internal static class FlowTextStrategy
    {
        internal const string Schema = "\"strategy\":{\"type\":\"string\",\"enum\":[\"keyboard\",\"focus_set\",\"set\"],\"default\":\"keyboard\"}";

        internal static string Parse(XElement root)
        {
            var value = root.Element("strategy");
            if (value == null) return "keyboard";
            FlowStepJsonCodec.RequireType(value, "string");
            if (value.Value == "keyboard" || value.Value == "focus_set" || value.Value == "set") return value.Value;
            throw new FormatException("strategy must be keyboard, focus_set or set.");
        }
    }
}
