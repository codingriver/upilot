using System;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Detached snapshots only. Persistence goes through the guarded service callbacks.</summary>
    public static class FlowStepContextJson
    {
        public static string Create(FlowStepRun run, int index) => FlowJsonCodec.WriteJson(CreateNode(run, index));
        internal static XElement CreateNode(FlowStepRun run, int index)
        {
            FlowStepExecutor.VerifyFrozenInputEvidence(run.steps[index]);
            var root = FlowJsonCodec.ParseObject("{}");
            FlowJsonCodec.SetProperty(root, "checkpoint",
                FlowJsonCodec.ParseObject(run.steps[index].checkpointJson));
            FlowJsonCodec.SetProperty(root, "shared",
                FlowJsonCodec.ParseObject(run.sharedCheckpointJson));
            FlowJsonCodec.SetProperty(root, "inputs",
                FlowJsonCodec.ParseObject(run.steps[index].boundInputsJson ?? "{}"));
            FlowJsonCodec.SetProperty(root, "inputSources",
                FlowJsonCodec.ParseObject(run.steps[index].boundInputSourcesJson ?? "{}"));
            FlowJsonCodec.SetProperty(root, "inputsSha256", new XElement("root", new XAttribute("type", "string"), run.steps[index].boundInputsSha256 ?? ""));
            FlowJsonCodec.SetProperty(root, "inputSourcesSha256", new XElement("root", new XAttribute("type", "string"), run.steps[index].boundInputSourcesSha256 ?? ""));
            return root;
        }
        public static string ValueJson(XElement node)
        {
            if (node == null) throw new FormatException("A JSON value is required.");
            return FlowJsonCodec.WriteJson(new XElement("root", node.Attributes(), node.Nodes()));
        }
        public static string Checkpoint(string contextJson)
        {
            var root = FlowJsonCodec.ParseObject(contextJson);
            var checkpoint = root.Element("checkpoint");
            if (checkpoint == null || (string)checkpoint.Attribute("type") != "object")
                throw new InvalidOperationException("STEP_CHECKPOINT_INVALID");
            return FlowJsonCodec.WriteJson(new XElement("root", checkpoint.Attributes(), checkpoint.Nodes()));
        }
    }
}
