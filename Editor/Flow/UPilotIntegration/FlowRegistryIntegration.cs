using System;
using System.Collections.Generic;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;

[assembly: CodingRiver.UPilot.Flow.FlowRegistryFactoryAssembly(typeof(CodingRiver.UPilot.Flow.Integration.FlowRegistryIntegration))]

namespace CodingRiver.UPilot.Flow.Integration
{
    /// <summary>Discovered explicitly by the legacy host; independent of InitializeOnLoad ordering.</summary>
    [FlowRegistryFactoryProvider]
    public sealed partial class FlowRegistryIntegration : IFlowStepRegistryFactory, IFlowDefinitionServices
    {
        public IFlowStepRegistry Create(IEnumerable<FlowStepRegistrationCandidate> candidates, Action<Exception> reportException) =>
            new FlowStepRegistry(candidates, reportException);

        public FlowCatalogValidationResult ValidateCatalog(FlowCatalogDescriptor catalog) => FlowCatalog.Validate(catalog);
        public FlowSelectionResult AnalyzeSelection(FlowCatalogDescriptor catalog, FlowSelectionRequest request) => FlowSelection.Analyze(catalog, request);
        public XElement ParseJson(string json) => FlowJsonCodec.ParseJson(json);
        public void ValidateArtifactJson(string json) => FlowJsonCodec.ValidateArtifactJson(json);
        public XElement ParseObject(string json) => FlowJsonCodec.ParseObject(json);
        public string WriteJson(XElement element) => FlowJsonCodec.WriteJson(element);
        public void SetProperty(XElement root, string key, XElement value) => FlowJsonCodec.SetProperty(root, key, value);
        public void RequireType(XElement element, string type) => FlowJsonCodec.RequireType(element, type);
        public string RequiredString(XElement root, string field, bool nonempty = true) => FlowJsonCodec.RequiredString(root, field, nonempty);
        public XElement SchemaProperty(XElement parent, string name) => FlowJsonSchema.Property(parent, name);
        public string SchemaName(XElement node) => FlowJsonSchema.Name(node);
        public XElement ParseSchema(string json) => FlowJsonSchema.Parse(json);
        public void ValidateSchema(XElement value, XElement schema, string path = "$") => FlowJsonSchema.Validate(value, schema, path);
        public void ValidateInputBindings(FlowStepPlan plan, IFlowStepRegistry registry, FlowStepInputBinding[] bindings) =>
            FlowStepInputBindingValidator.Validate(plan, registry, bindings);
    }
}
