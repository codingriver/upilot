using System;
using System.Linq;
using System.Xml.Linq;
namespace CodingRiver.UPilot.Flow
{
    internal static class FlowTargetJson
    {
        internal static FlowObjectSelector Selector(XElement root)
        {
            if (root == null) throw new FormatException("target is required.");
            FlowCapabilityJson.Fields(root, "scenePath", "sceneGuid", "sceneHandle", "hierarchy", "hierarchyPath", "globalObjectId", "instanceId");
            foreach (var name in new[] { "scenePath", "sceneGuid", "sceneHandle", "hierarchyPath", "globalObjectId", "instanceId" })
                if (root.Element(name) != null) FlowCapabilityJson.String(root, name, required: true);
            var selector = new FlowObjectSelector { scenePath = FlowCapabilityJson.String(root, "scenePath"), sceneGuid = FlowCapabilityJson.String(root, "sceneGuid"),
                sceneHandle = FlowCapabilityJson.String(root, "sceneHandle"), hierarchyPath = FlowCapabilityJson.String(root, "hierarchyPath"),
                globalObjectId = FlowCapabilityJson.String(root, "globalObjectId"), instanceId = FlowCapabilityJson.String(root, "instanceId") };
            var hierarchy = root.Element("hierarchy");
            if (hierarchy != null)
            {
                FlowStepJsonCodec.RequireType(hierarchy, "array");
                selector.hierarchy = hierarchy.Elements().Select(n => { FlowStepJsonCodec.RequireType(n, "string"); return n.Value; }).ToArray();
            }
            FlowTargetService.ValidateSelector(selector);
            return selector;
        }
    }
}
