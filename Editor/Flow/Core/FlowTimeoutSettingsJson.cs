using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>执行计划中的一次性默认值快照，不增加逐步检查点字段。</summary>
    public static class FlowTimeoutSettingsJson
    {
        public static FlowRuntimeTimeouts ReadRuntime(XElement node, FlowRuntimeTimeouts fallback = null)
        {
            var result = (fallback ?? new FlowRuntimeTimeouts()).Copy();
            if (node == null) return result;
            FlowJsonCodec.RequireType(node, "object");
            foreach (var item in node.Elements()) result.Set(FlowJsonSchema.Name(item), Positive(item));
            return result;
        }
        public static XElement WriteRuntime(FlowRuntimeTimeouts value)
        {
            var node = FlowJsonCodec.ParseObject("{}");
            foreach (var item in value.Copy().Values()) FlowJsonCodec.SetProperty(node, item.Key, Number(item.Value));
            return node;
        }
        public static Dictionary<string, int> ReadSteps(XElement node)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            if (node == null) return result;
            FlowJsonCodec.RequireType(node, "object");
            foreach (var item in node.Elements())
            {
                string key = FlowJsonSchema.Name(item);
                if (string.IsNullOrWhiteSpace(key)) throw new FormatException("Flow Step ID is required.");
                result.Add(key, Positive(item));
            }
            return result;
        }
        private static int Positive(XElement node)
        {
            if ((string)node.Attribute("type") != "number" || !int.TryParse(node.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value <= 0)
                throw new FormatException("Flow timeout must be a positive integer in milliseconds.");
            return value;
        }
        private static XElement Number(int value) => new("root", new XAttribute("type", "number"), value.ToString(CultureInfo.InvariantCulture));
    }
}
