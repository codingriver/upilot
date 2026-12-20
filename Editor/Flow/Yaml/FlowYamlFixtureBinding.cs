using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow.Yaml
{
    /// <summary>
    /// Caller-authored declaration for one definition's complete row interval. This value creates no host,
    /// session, CLR SharedBag or lease and is not evidence of runtime support or current native identity.
    /// Existing immutable fixture contracts are reused; FlowPlanCompiler alone validates their semantics.
    /// </summary>
    public sealed class FlowYamlFixtureBinding
    {
        public string GroupId { get; }
        public FlowFixtureHost Host { get; }
        public string UiSessionProviderId { get; }
        public string SharedStateSchemaJson { get; }
        public string SharedStateDefaultsJson { get; }
        public long AcquireMs { get; }
        public long ReleaseMs { get; }
        public FlowFixtureLifecyclePolicy LifecyclePolicy { get; }

        public FlowYamlFixtureBinding(string groupId, FlowFixtureHost host, string uiSessionProviderId,
            string sharedStateSchemaJson, string sharedStateDefaultsJson, long acquireMs, long releaseMs,
            FlowFixtureLifecyclePolicy lifecyclePolicy)
        {
            GroupId = groupId; Host = host; UiSessionProviderId = uiSessionProviderId;
            SharedStateSchemaJson = sharedStateSchemaJson; SharedStateDefaultsJson = sharedStateDefaultsJson;
            AcquireMs = acquireMs; ReleaseMs = releaseMs; LifecyclePolicy = lifecyclePolicy;
        }
    }

    // Definition conversion only. No registry/provider factory, IO, admission or execution references.
    internal static class FlowYamlFixtureBindingLowering
    {
        internal const string OptionPath = "$options.FixtureBinding";

        // Raw JSON strings stay lossless in normalized metadata, even if Core later rejects their meaning.
        internal static object Metadata(FlowYamlFixtureBinding binding) => Map(
            ("contractVersion", FlowFixtureGroup.RuntimeContractVersion), ("groupId", binding.GroupId),
            ("host", Host(binding.Host)), ("uiSessionProviderId", binding.UiSessionProviderId),
            ("sharedStateSchemaJson", binding.SharedStateSchemaJson), ("sharedStateDefaultsJson", binding.SharedStateDefaultsJson),
            ("acquireMs", binding.AcquireMs), ("releaseMs", binding.ReleaseMs),
            ("lifecyclePolicy", Lifecycle(binding.LifecyclePolicy)));

        internal static string AddGroup(string requestJson, FlowYamlFixtureBinding binding, IEnumerable<string> selectionIds)
        {
            var group = FlowJsonCodec.ParseJson(Json(Map(
                ("contractVersion", FlowFixtureGroup.RuntimeContractVersion), ("groupId", binding.GroupId),
                ("selectionIds", selectionIds.ToArray()), ("host", Host(binding.Host)),
                ("uiSession", Map(("providerId", binding.UiSessionProviderId))),
                ("budget", Map(("acquireMs", binding.AcquireMs), ("releaseMs", binding.ReleaseMs))))));
            FlowJsonCodec.SetProperty(group, "sharedStateSchema", ReadJson(binding.SharedStateSchemaJson, "SharedStateSchemaJson"));
            FlowJsonCodec.SetProperty(group, "sharedStateDefaults", ReadJson(binding.SharedStateDefaultsJson, "SharedStateDefaultsJson"));
            if (binding.LifecyclePolicy != null)
            {
                var policy = binding.LifecyclePolicy;
                var lifecycle = FlowJsonCodec.ParseJson(Json(Map(("version", policy.Version), ("providerId", policy.ProviderId))));
                FlowJsonCodec.SetProperty(lifecycle, "acquire", Operations(policy.Acquire, "Acquire"));
                FlowJsonCodec.SetProperty(lifecycle, "release", Operations(policy.Release, "Release"));
                FlowJsonCodec.SetProperty(group, "lifecyclePolicy", lifecycle);
            }
            var root = FlowJsonCodec.ParseJson(requestJson);
            FlowJsonCodec.SetProperty(root, "fixtureGroups", Array(new[] { group }));
            return FlowCanonicalJson.Canonicalize(FlowJsonCodec.WriteJson(root));
        }

        private static XElement Operations(IReadOnlyList<FlowFixtureOperationTemplate> operations, string name) =>
            Array(operations.Select((operation, index) => {
                string path = "LifecyclePolicy." + name + "[" + index.ToString(CultureInfo.InvariantCulture) + "]";
                if (operation == null)
                    throw new FlowYamlImportFailure("FLOW_YAML_FIXTURE_OPERATION_NULL", OptionPath + "." + path,
                        "An explicit fixture operation cannot be null.");
                var value = FlowJsonCodec.ParseJson(Json(Map(("key", operation.Key), ("resource", operation.Resource.ToString()),
                    ("operation", operation.Operation.ToString()))));
                FlowJsonCodec.SetProperty(value, "arguments", ReadJson(operation.ArgumentsJson, path + ".ArgumentsJson"));
                return value;
            }));

        private static XElement ReadJson(string json, string field)
        {
            try { return FlowJsonCodec.ParseJson(FlowCanonicalJson.Canonicalize(json)); }
            catch (Exception exception) when (exception is ArgumentException || exception is FormatException || exception is System.Xml.XmlException)
            {
                throw new FlowYamlImportFailure("FLOW_YAML_FIXTURE_JSON_INVALID", OptionPath + "." + field,
                    "Explicit fixture JSON is invalid; original exception is retained.", inner: exception);
            }
        }

        private static object Host(FlowFixtureHost host)
        {
            if (host == null) return null;
            var value = Map(("kind", "EditorWindow"), ("typeName", host.TypeName),
                ("acquisitionPolicy", host.AcquisitionPolicy), ("closePolicy", host.ClosePolicy));
            if (host.WindowHandle != null) value.Add("windowHandle", host.WindowHandle);
            return value;
        }
        private static object Lifecycle(FlowFixtureLifecyclePolicy policy) => policy == null ? null : Map(
            ("version", policy.Version), ("providerId", policy.ProviderId),
            ("acquire", policy.Acquire.Select(OperationMetadata).ToArray()), ("release", policy.Release.Select(OperationMetadata).ToArray()));
        private static object OperationMetadata(FlowFixtureOperationTemplate operation) => operation == null ? null : Map(
            ("key", operation.Key), ("resource", operation.Resource.ToString()), ("operation", operation.Operation.ToString()),
            ("argumentsJson", operation.ArgumentsJson));
        private static XElement Array(IEnumerable<XElement> items) => new("root", new XAttribute("type", "array"),
            items.Select(item => new XElement("item", new XAttribute("type", (string)item.Attribute("type")), item.Nodes())));
        private static Dictionary<string, object> Map(params (string Key, object Value)[] values) =>
            values.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        private static string Json(object value) => FlowCanonicalJson.Canonicalize(new FlowYamlCodec().SerializeJsonCompatible(value));
    }
}
