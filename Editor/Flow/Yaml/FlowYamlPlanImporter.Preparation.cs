using System;

namespace CodingRiver.UPilot.Flow.Yaml
{
    public sealed partial class FlowYamlPlanImporter
    {
        /// <summary>Frozen pure lowering and original source mapper; owns no execution or service state.</summary>
        public sealed class PreparedImport
        {
            private readonly Func<FlowCompileResult, FlowYamlImportResult> _complete;
            public FlowYamlImportResult Initial { get; }
            public bool CanCompile => _complete != null && Initial.Request != null;
            public FlowPlanRequest Request => CanCompile ? Initial.Request : null;
            internal PreparedImport(FlowYamlImportResult initial, Func<FlowCompileResult, FlowYamlImportResult> complete)
            { Initial = initial; _complete = complete; }

            // No reparse, registry callback or compiler call. The caller supplies the unique Core result.
            public FlowYamlImportResult Complete(FlowCompileResult compilation)
            {
                if (!CanCompile)
                {
                    if (compilation != null) throw new InvalidOperationException("FLOW_YAML_PREPARATION_REJECTED");
                    return Initial;
                }
                return _complete(compilation ?? throw new ArgumentNullException(nameof(compilation)));
            }
        }
    }
}
