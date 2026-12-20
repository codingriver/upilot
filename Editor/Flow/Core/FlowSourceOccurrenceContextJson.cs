using System;
using System.Linq;
using System.Xml.Linq;
namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Read-only mapping of already dispatched occurrences in this exact Case.</summary>
    public static class FlowSourceOccurrenceContextJson
    {
        public static string Append(string contextJson, FlowRunCheckpointV2 child)
        {
            var root = FlowJsonCodec.ParseObject(contextJson); AppendTo(root, child); return FlowJsonCodec.WriteJson(root);
        }
        internal static void AppendTo(XElement root, FlowRunCheckpointV2 child)
        {
            if (child == null) throw new ArgumentNullException(nameof(child));
            var value = FlowJsonCodec.ParseObject("{}");
            void Text(XElement target, string name, string text) => FlowJsonCodec.SetProperty(target, name,
                new XElement("root", new XAttribute("type", "string"), text ?? ""));
            Text(value, "contract", "upilot.flow.source-occurrences/1");
            Text(value, "runId", child.header.runId);
            var entries = new XElement("root", new XAttribute("type", "array"));
            foreach (var occurrence in child.occurrences.Where(x => x.recordIndex < child.header.cursor)) {
                var item = FlowJsonCodec.ParseObject("{}");
                Text(item, "nodeId", occurrence.nodeId); Text(item, "instanceId", occurrence.occurrenceId);
                entries.Add(new XElement("item", item.Attributes(), item.Nodes()));
            }
            FlowJsonCodec.SetProperty(value, "entries", entries);
            FlowJsonCodec.SetProperty(root, "sourceOccurrences", value);
        }
    }
}
