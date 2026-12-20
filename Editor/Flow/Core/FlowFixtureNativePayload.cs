using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    // Frozen same-protocol payload: exact prior adopted host/session facts, never a live object lookup.
    internal static class FlowFixtureNativePayload
    {
        internal static string Create(FlowFixtureGroup definition, FlowFixtureRuntimeCheckpoint runtime, int ordinal)
        {
            var template = definition.LifecyclePolicy.Acquire.Concat(definition.LifecyclePolicy.Release).ElementAt(ordinal);
            var root = FlowJsonCodec.ParseObject("{}"); var host = FlowJsonCodec.ParseObject("{}");
            void Text(XElement parent, string key, string value) => FlowJsonCodec.SetProperty(parent, key,
                value == null ? FlowJsonCodec.ParseJson("null") : new XElement("root", new XAttribute("type", "string"), value));
            Text(root, "providerId", definition.LifecyclePolicy.ProviderId); Text(root, "uiSessionProviderId", definition.UiSessionProviderId);
            Text(root, "templateKey", template.Key);
            FlowJsonCodec.SetProperty(root, "arguments", FlowJsonCodec.ParseObject(template.ArgumentsJson));
            FlowJsonCodec.SetProperty(root, "closeFrozenHandles", new XElement("root", new XAttribute("type", "array"),
                definition.LifecyclePolicy.Acquire.Where(item => item.Operation == FlowNativeResourceOperation.CloseFrozen)
                    .Select(item => new XElement("item", new XAttribute("type", "string"),
                        FlowJsonSchema.Property(FlowJsonCodec.ParseObject(item.ArgumentsJson), "windowHandle").Value))));
            Text(host, "typeName", definition.Host.TypeName); Text(host, "acquisitionPolicy", definition.Host.AcquisitionPolicy);
            Text(host, "closePolicy", definition.Host.ClosePolicy); Text(host, "windowHandle", definition.Host.WindowHandle);
            FlowJsonCodec.SetProperty(root, "host", host);
            foreach (string kind in new[] { "Host", "UiSession" })
            {
                string resourceId = runtime.resources.Single(r => r.kind == kind).resourceId;
                var prior = runtime.effects.Take(ordinal).LastOrDefault(e => e.resourceId == resourceId);
                FlowJsonCodec.SetProperty(root, kind == "Host" ? "hostFacts" : "uiSessionFacts",
                    FlowJsonCodec.ParseObject(prior?.observationJson ?? "{}"));
            }
            return FlowCanonicalJson.Write(root);
        }
    }
}
