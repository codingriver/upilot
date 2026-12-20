using System;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration : IFlowYamlPlanImportService
    {
        public IFlowYamlPreparedPlanImport Prepare(FlowYamlPlanImportRequest request, IFlowStepRegistry registry) =>
            new FlowNativeYamlPlanImporter(request ?? throw new ArgumentNullException(nameof(request)), registry,
                string.IsNullOrEmpty(request.ProjectRoot) ? null : json => new FlowStepGroupExpander(request.ProjectRoot, default, registry, request.ResolvePackageGroup).Expand(json));
    }
}
