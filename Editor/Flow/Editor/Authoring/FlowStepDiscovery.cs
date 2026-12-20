using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEditor;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Unity discovery and legacy API facade. Flow Core owns all registration state and policy.</summary>
    public sealed class FlowStepDiscovery
    {
        private readonly IFlowStepRegistry _core;
        internal IFlowStepRegistry CoreRegistry => _core;
        public IReadOnlyList<FlowDiagnostic> Diagnostics => Array.AsReadOnly(_core.Diagnostics
            .Select(FlowJson.Copy).ToArray());

        public FlowStepDiscovery() : this(TypeCache.GetTypesWithAttribute<FlowStepAttribute>()) { }
        internal FlowStepDiscovery(IEnumerable<Type> candidates) : this(candidates.Select(type =>
            new KeyValuePair<Type, FlowStepAttribute>(type,
                (FlowStepAttribute)Attribute.GetCustomAttribute(type, typeof(FlowStepAttribute), false)))) { }

        internal FlowStepDiscovery(IEnumerable<KeyValuePair<Type, FlowStepAttribute>> candidates)
        {
            _core = FlowServiceBinding.Create(candidates.Where(entry => entry.Value != null).Select(Describe),
                error => FlowStepDiagnostics.Capture().Exception(error, "Flow Step discovery failed"));
        }

        private static FlowStepRegistrationCandidate Describe(KeyValuePair<Type, FlowStepAttribute> entry)
        {
            var type = entry.Key;
            var attribute = entry.Value;
            bool contractValid = ConcreteStep(type);
            Func<FlowStepMetadata> readMetadata = typeof(IFlowStepMetadataProvider).IsAssignableFrom(type)
                ? () => ReadMetadata(type) : null;
            return new FlowStepRegistrationCandidate(type.FullName, new FlowStepDescriptor
            {
                supportsPrepare = typeof(IFlowPrepareStep).IsAssignableFrom(type),
                stepId = attribute.Id, subtitle = attribute.Subtitle?.Trim() ?? "", description = attribute.Description, argumentsExample = attribute.ArgumentsExample,
                typeIdentity = type.AssemblyQualifiedName, implementationRevision = type.Module.ModuleVersionId.ToString("D"),
                timeoutSeconds = attribute.TimeoutSeconds, usesProjectTimeout = !attribute.HasTimeoutOverride,
                pollIntervalSeconds = attribute.PollIntervalSeconds,
            }, contractValid, () => (IFlowStep)Activator.CreateInstance(type), readMetadata,
                typeof(IFlowPhasedStep).IsAssignableFrom(type) ? 1 : 0);
        }

        private static bool ConcreteStep(Type type) => type.IsClass && !type.IsAbstract && !type.IsGenericType && !type.ContainsGenericParameters
            && typeof(IFlowStep).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) != null;

        /// <summary>Declaration-only presentation snapshot. Does not construct Steps, read provider metadata or validate plans.</summary>
        public static IReadOnlyDictionary<string, string> ReadSubtitles() => ReadSubtitles(
            TypeCache.GetTypesWithAttribute<FlowStepAttribute>().Select(type => new KeyValuePair<Type, FlowStepAttribute>(type,
                (FlowStepAttribute)Attribute.GetCustomAttribute(type, typeof(FlowStepAttribute), false))));

        internal static IReadOnlyDictionary<string, string> ReadSubtitles(IEnumerable<KeyValuePair<Type, FlowStepAttribute>> candidates)
        {
            var titles = new Dictionary<string, string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in candidates)
            {
                var attribute = entry.Value;
                string id = attribute?.Id;
                if (string.IsNullOrWhiteSpace(id) || id != id.Trim()) continue;
                // Ambiguous declarations never supply a guessed display label.
                if (!seen.Add(id)) { titles.Remove(id); continue; }
                if (ConcreteStep(entry.Key) && !string.IsNullOrWhiteSpace(attribute.Subtitle))
                    titles.Add(id, attribute.Subtitle.Trim());
            }
            return new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(titles);
        }

        private static FlowStepMetadata ReadMetadata(Type type)
        {
            var metadata = ((IFlowStepMetadataProvider)Activator.CreateInstance(type)).DescribeMetadata();
            if (metadata == null || metadata.version != 1
                || metadata.argumentEncoding != "json")
                throw new FormatException("Invalid Step metadata contract.");
            FlowSchemaApi.Parse(metadata.argumentSchema);
            FlowSchemaApi.Parse(metadata.inputSchema);
            FlowSchemaApi.Parse(metadata.outputSchema);
            // Preserve the legacy provider's established JsonUtility snapshot normalization at its boundary.
            var flow = FlowJson.Copy(FlowJson.Copy(metadata));
            // Explicit type declaration on this exact registration. No factory invocation,
            // action-name inference or legacy DTO/schema mutation is used to identify probes.
            flow.defaultStringLength = FlowFieldLimits.Current.StringLength;
            flow.defaultArrayItems = FlowFieldLimits.Current.ArrayItems;
            flow.readOnly = typeof(IFlowReadOnlyStep).IsAssignableFrom(type);
            return flow;
        }

        public FlowStepDescriptor[] Catalog() => _core.Catalog().Select(source =>
        {
            var copy = FlowJson.Copy(FlowJson.Copy(source));
            if (!source.hasMetadata) copy.metadata = null;
            return copy;
        }).ToArray();

        internal bool TryGet(string id, out FlowStepDescriptor descriptor)
        {
            bool valid = _core.TryGet(id, out var source);
            descriptor = FlowJson.Copy(source);
            return valid;
        }

        internal IFlowStep Create(string id) => _core.Create(id);
    }
}
