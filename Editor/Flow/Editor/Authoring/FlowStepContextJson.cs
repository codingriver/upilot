using System;
using System.Xml.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Detached snapshots only. Persistence goes through the guarded service callbacks.</summary>
    internal static class FlowStepContextJson
    {
        internal static string Create(FlowStepRun run, int index, bool validation = false)
        {
            if (!validation) FlowServiceBinding.RequireService<IFlowExecutorServices>().VerifyFrozenInputEvidence(run.steps[index]);
            var root = FlowStepJsonCodec.ParseObject("{}");
            FlowStepJsonCodec.SetProperty(root, "checkpoint",
                FlowStepJsonCodec.ParseObject(run.steps[index].checkpointJson));
            FlowStepJsonCodec.SetProperty(root, "shared",
                FlowStepJsonCodec.ParseObject(run.sharedCheckpointJson));
            FlowStepJsonCodec.SetProperty(root, "inputs",
                FlowStepJsonCodec.ParseObject(run.steps[index].boundInputsJson ?? "{}"));
            FlowStepJsonCodec.SetProperty(root, "inputSources",
                FlowStepJsonCodec.ParseObject(run.steps[index].boundInputSourcesJson ?? "{}"));
            FlowStepJsonCodec.SetProperty(root, "inputsSha256", FlowStepJsonCodec.ParseJson(
                FlowValue.String(run.steps[index].boundInputsSha256).valueJson));
            FlowStepJsonCodec.SetProperty(root, "inputSourcesSha256", FlowStepJsonCodec.ParseJson(
                FlowValue.String(run.steps[index].boundInputSourcesSha256).valueJson));
            if (validation)
                FlowStepJsonCodec.SetProperty(root, "plan",
                    FlowStepJsonCodec.ParseObject(JsonUtility.ToJson(run.plan)));
            return FlowStepJsonCodec.WriteJson(root);
        }
        internal static string Checkpoint(string contextJson)
        {
            var root = FlowStepJsonCodec.ParseObject(contextJson);
            var checkpoint = root.Element("checkpoint");
            if (checkpoint == null || (string)checkpoint.Attribute("type") != "object")
                throw new InvalidOperationException("STEP_CHECKPOINT_INVALID");
            return FlowStepJsonCodec.WriteJson(new XElement("root", checkpoint.Attributes(), checkpoint.Nodes()));
        }
    }
}
