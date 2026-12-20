using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace CodingRiver.UPilot.Flow
{
    public interface IFlowYamlPreparedDataEvidence
    {
        string[] FrozenDataSha256 { get; }
    }
    /// <summary>One source import pipeline. This service never admits or executes a plan.</summary>
    public interface IFlowYamlAggregatePlanImportService
    {
        // Worker thread: parse exact supplied source bytes and freeze external-file reads.
        IFlowYamlAggregateSourcePreparation PrepareSources(FlowYamlAggregatePlanImportRequest request, CancellationToken cancellationToken = default);
        // Main thread: reject an authoring profile whose project defaults changed before admission.
        string CheckStartConfiguration(FlowPlan plan);
    }

    public interface IFlowYamlAggregateSourcePreparation
    {
        // Main thread, read only: snapshot project defaults and exact existing host handles.
        string CaptureConfiguration();
        // Worker thread: lower every source, namespace identities and produce one complete input.
        IFlowYamlPreparedAggregatePlanImport Prepare(string configurationJson, IFlowStepRegistry registry, CancellationToken cancellationToken = default);
    }

    public interface IFlowYamlPreparedAggregatePlanImport
    {
        bool CanCompile { get; }
        FlowPlanRequest Request { get; }
        // Main thread: exactly one call to the existing semantic compiler.
        FlowYamlAggregatePlanImportResult Compile(IFlowPlanCompilerService compiler, IFlowPlanValidationHost host);
    }

    public sealed class FlowYamlAggregateSource
    {
        private readonly byte[] _bytes;
        public string SourcePath { get; }
        public string ExpectedSha256 { get; }
        public FlowYamlPlanExternalData ExternalData { get; }
        public int ByteLength => _bytes.Length;
        public byte[] GetBytes() => (byte[])_bytes.Clone();
        public FlowYamlAggregateSource(byte[] bytes, string path, string expectedSha256, FlowYamlPlanExternalData externalData = null)
        {
            _bytes = (byte[])(bytes ?? throw new ArgumentNullException(nameof(bytes))).Clone();
            SourcePath = path ?? ""; ExpectedSha256 = expectedSha256; ExternalData = externalData;
        }
    }

    public sealed class FlowYamlAggregatePlanImportRequest
    {
        public IReadOnlyList<FlowYamlAggregateSource> Sources { get; }
        public string OptionsJson { get; }
        public string ProjectRoot { get; }
        public FlowYamlAggregatePlanImportRequest(IEnumerable<FlowYamlAggregateSource> sources, string optionsJson, string projectRoot)
        {
            Sources = Array.AsReadOnly((sources ?? throw new ArgumentNullException(nameof(sources))).ToArray());
            OptionsJson = optionsJson ?? throw new ArgumentNullException(nameof(optionsJson));
            ProjectRoot = projectRoot ?? throw new ArgumentNullException(nameof(projectRoot));
        }
    }

    public sealed class FlowYamlAggregateSourceReceipt
    {
        public string SourcePath { get; }
        public FlowYamlPlanImportResult Import { get; }
        public FlowYamlAggregateSourceReceipt(string sourcePath, FlowYamlPlanImportResult import)
        { SourcePath = sourcePath; Import = import ?? throw new ArgumentNullException(nameof(import)); }
    }

    public sealed class FlowYamlAggregatePlanImportResult
    {
        public bool EmptySelection { get; }
        public bool Ok => Diagnostics.All(diagnostic => diagnostic.Severity != "error") && (EmptySelection || Compilation?.Ok == true);
        public IReadOnlyList<FlowYamlAggregateSourceReceipt> Sources { get; }
        public FlowPlanRequest Request { get; }
        public FlowCompileResult Compilation { get; }
        public string EffectiveOptionsJson { get; }
        public string SelectionJson { get; }
        public IReadOnlyList<FlowYamlPlanImportDiagnostic> Diagnostics { get; }
        public FlowYamlAggregatePlanImportResult(IEnumerable<FlowYamlAggregateSourceReceipt> sources, FlowPlanRequest request,
            FlowCompileResult compilation, string effectiveOptionsJson, string selectionJson, bool emptySelection,
            IEnumerable<FlowYamlPlanImportDiagnostic> diagnostics)
        {
            Sources = Array.AsReadOnly(sources.ToArray()); Request = request; Compilation = compilation;
            EffectiveOptionsJson = effectiveOptionsJson; SelectionJson = selectionJson; EmptySelection = emptySelection;
            Diagnostics = Array.AsReadOnly(diagnostics.ToArray());
        }
    }
}
