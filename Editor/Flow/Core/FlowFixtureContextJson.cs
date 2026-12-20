using System;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    internal static class FlowFixtureContextJson
    {
        internal static string Append(string context, FlowFixtureGroupCheckpoint group, FlowFixtureGroup definition)
        {
            var root = FlowJsonCodec.ParseObject(context); AppendTo(root, group, definition); return FlowCanonicalJson.Write(root);
        }
        internal static void AppendTo(XElement root, FlowFixtureGroupCheckpoint group, FlowFixtureGroup definition)
        {
            if (group.state != "Ready" || group.runtime == null) throw new InvalidOperationException("FLOW_FIXTURE_CONTEXT_NOT_READY");
            var fixture = FlowJsonCodec.ParseObject("{}");
            void Text(string key, string value) => FlowJsonCodec.SetProperty(fixture, key,
                new XElement("root", new XAttribute("type", "string"), value));
            Text("groupId", group.groupId); Text("activationId", group.runtime.activationId); Text("providerId", definition.LifecyclePolicy.ProviderId);
            Text("hostResourceId", group.runtime.resources.Single(r => r.kind == "Host").resourceId);
            Text("uiSessionResourceId", group.runtime.resources.Single(r => r.kind == "UiSession").resourceId);
            FlowJsonCodec.SetProperty(fixture, "sharedStateRevision", FlowJsonCodec.ParseJson(group.sharedStateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            FlowJsonCodec.SetProperty(fixture, "shared", FlowJsonCodec.ParseObject(group.sharedStateJson));
            FlowJsonCodec.SetProperty(root, "fixture", fixture);

        }
    }
}
