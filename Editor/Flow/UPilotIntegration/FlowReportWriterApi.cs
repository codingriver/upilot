using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{




















    /// <summary>Compatibility facade over the single Core report commit owner.</summary>
    public sealed class FlowReportWriterApi
    {
        internal const string ConsolePolicyFileName = "console-policy.json";
        internal const string TextReportFileName = "report.txt";
        internal const string TimingFileName = "timing.csv";
        internal const int BlockingSampleLimit = 10;
        internal const int RuleSummaryLimit = 10;
        internal const int DiagnosticLimit = 10;
        internal const int MessageLimit = 2048;
        private readonly CodingRiver.UPilot.Flow.IFlowReportWriter _writer;
        private FlowReportWriterApi(CodingRiver.UPilot.Flow.IFlowReportWriter writer) { _writer = writer; }
        public string RunId => _writer.RunId;
        public string DirectoryPath => _writer.DirectoryPath;
        public bool IsComplete => _writer.IsComplete;
        private static CodingRiver.UPilot.Flow.IFlowReportServices Services => FlowServiceBinding.ReportServices;
        private static string ProjectRoot() => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        public static FlowReportWriterApi Create(FlowReportCreateRequest request) => new(Services.CreateReport(
            FlowJson.Copy(request), ProjectRoot(), FlowUnityReportCodec.Instance));
        public static FlowReportWriterApi OpenExisting(string outputDirectory, string expectedRunId) => new(Services.OpenReport(
            outputDirectory, expectedRunId, ProjectRoot(), FlowUnityReportCodec.Instance));
        public FlowReportEvent Append(FlowReportEvent item) => FlowJson.Copy(
            _writer.Append(FlowJson.Copy(item)));
        public FlowReportSummary Complete(FlowReportSummary requested) => FlowJson.Copy(
            _writer.Complete(FlowJson.Copy(requested)));
        public FlowReportArtifact[] GetArtifacts() => _writer.GetArtifacts().Select(FlowJson.Copy).ToArray();
        internal FlowReportLogSummary WriteConsolePolicy(string sessionId, long from, long to,
            FlowLogPolicyResult policy, long lostRecordCount) => FlowJson.Copy(
                _writer.WriteConsolePolicy(sessionId, from, to, FlowJson.Copy(policy), lostRecordCount));
        public static FlowReportArtifact GetArtifactMetadata(string kind, string path) => GetArtifactMetadata(kind, path, ProjectRoot());
        internal static FlowReportArtifact GetArtifactMetadata(string kind, string path, string projectRoot) =>
            FlowJson.Copy(Services.GetArtifactMetadata(kind, path, projectRoot));
        internal static void PrepareArtifactDirectory(string directory) => PrepareArtifactDirectory(directory, ProjectRoot());
        internal static void PrepareArtifactDirectory(string directory, string projectRoot) => Services.PrepareArtifactDirectory(directory, projectRoot);
    }
}
