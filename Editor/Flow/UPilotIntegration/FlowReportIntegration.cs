using System.Collections.Generic;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration : IFlowReportServices
    {
        public IFlowReportWriter CreateReport(FlowReportCreateRequest request, string projectRoot, IFlowReportCodec codec) =>
            FlowReportWriter.Create(request, projectRoot, codec);
        public IFlowReportWriter OpenReport(string outputDirectory, string expectedRunId, string projectRoot, IFlowReportCodec codec) =>
            FlowReportWriter.OpenExisting(outputDirectory, expectedRunId, projectRoot, codec);
        public FlowReportArtifact GetArtifactMetadata(string kind, string path, string projectRoot) => FlowReportWriter.GetArtifactMetadata(kind, path, projectRoot);
        public void PrepareArtifactDirectory(string directory, string projectRoot) => FlowReportWriter.PrepareArtifactDirectory(directory, projectRoot);
        public string ExportReportText(FlowReportSummary summary) => FlowReportExport.Text(summary);
        public string ExportReportTiming(FlowReportSummary summary) => FlowReportExport.Timing(summary);
        public FlowLogPolicyResult EvaluateLogPolicy(IEnumerable<FlowConsoleRecord> records, IEnumerable<FlowLogInterval> intervals,
            IEnumerable<FlowLogRule> rules, FlowLogEvidence evidence, string diagnosticObservationSource) => FlowLogPolicy.Evaluate(records, intervals, rules, evidence, diagnosticObservationSource);
        public string LogFingerprint(FlowConsoleRecord record) => FlowLogPolicy.Fingerprint(record);
    }
}
