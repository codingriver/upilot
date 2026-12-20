namespace CodingRiver.UPilot.Flow
{
    /// <summary>Read-only authoring services from the existing, single package provider binding.</summary>
    public static class FlowAuthoringServices
    {
        /// <summary>Strict JSON, schema, catalog and definition compilation services.</summary>
        public static IFlowDefinitionServices Definitions => FlowServiceBinding.DefinitionServices;

        /// <summary>Decode an external JSON boundary with the existing strict parser; internal Steps share the returned value.</summary>
        public static FlowJsonValue ParseValue(string json)
        {
            Definitions.ValidateArtifactJson(json);
            return FlowJsonValue.FromNode(Definitions.ParseJson(json));
        }

        /// <summary>Prepare native YAML without starting an execution.</summary>
        public static IFlowYamlPlanImportService YamlPlanImport => FlowServiceBinding.RequireService<IFlowYamlPlanImportService>();

        /// <summary>Prepare YAML against an already discovered official catalog; never validates runtime admission or starts a run.</summary>
        public static IFlowYamlPreparedPlanImport PrepareYaml(FlowYamlPlanImportRequest request, FlowStepDiscovery discovery)
        {
            if (discovery == null) throw new System.ArgumentNullException(nameof(discovery));
            return YamlPlanImport.Prepare(request, discovery.CoreRegistry);
        }
    }
}
