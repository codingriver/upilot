using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Only the existing v1 wire format. The Core owns normalization and commit policy.</summary>
    public interface IFlowReportCodec
    {
        string EncodeEvent(FlowReportEvent value);
        FlowReportEvent DecodeEvent(string json);
        string EncodeSummary(FlowReportSummary value, bool pretty);
        FlowReportSummary DecodeSummary(string json);
        string EncodeConsolePolicy(FlowConsolePolicyDocument value);
    }

    public interface IFlowReportWriter
    {
        string RunId { get; }
        string DirectoryPath { get; }
        bool IsComplete { get; }
        FlowReportEvent Append(FlowReportEvent item);
        FlowReportSummary Complete(FlowReportSummary requested);
        FlowReportArtifact[] GetArtifacts();
        FlowReportLogSummary WriteConsolePolicy(string sessionId, long from, long to, FlowLogPolicyResult policy, long lostRecordCount);
    }

    public interface IFlowReportServices
    {
        IFlowReportWriter CreateReport(FlowReportCreateRequest request, string projectRoot, IFlowReportCodec codec);
        IFlowReportWriter OpenReport(string outputDirectory, string expectedRunId, string projectRoot, IFlowReportCodec codec);
        FlowReportArtifact GetArtifactMetadata(string kind, string path, string projectRoot);
        void PrepareArtifactDirectory(string directory, string projectRoot);
        string ExportReportText(FlowReportSummary summary);
        string ExportReportTiming(FlowReportSummary summary);
        FlowLogPolicyResult EvaluateLogPolicy(IEnumerable<FlowConsoleRecord> records, IEnumerable<FlowLogInterval> intervals,
            IEnumerable<FlowLogRule> rules, FlowLogEvidence evidence, string diagnosticObservationSource);
        string LogFingerprint(FlowConsoleRecord record);
    }
}
