using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Derived exports executed only by the existing parent finalization worker.</summary>
    internal static class FlowV2PolicyReportFiles
    {
        private static string Contained(string path, string projectRoot)
        {
            string root = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            path = Path.GetFullPath(path);
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, comparison)) throw new InvalidDataException("FLOW_POLICY_EXPORT_OUTSIDE_PROJECT");
            return path;
        }

        internal static FlowReportArtifact[] ExportScreenshots(FlowStepRun run, string screenshotRoot, string suiteRunId,
            string projectRoot, string commitId, Action guard)
        {
            var images = run.registeredArtifacts.Where(artifact => artifact.kind == "snapshot.file"
                && Path.GetExtension(artifact.path).Equals(".png", StringComparison.OrdinalIgnoreCase)).ToArray();
            var result = new List<FlowReportArtifact>();
            foreach (var image in images)
            {
                guard();
                string source = Contained(image.path, projectRoot);
                var observed = new FlowCheckpointFileStore(source).Read(guard);
                if (!observed.Exists || observed.ByteCount != image.bytes || observed.Sha256 != image.sha256)
                    throw new IOException("FLOW_POLICY_SCREENSHOT_SOURCE_CHANGED");
                // Reports reference the verified original capture. Only an explicit user export copies bytes.
                string path = source;
                if (!string.IsNullOrWhiteSpace(screenshotRoot))
                {
                    path = Contained(Path.Combine(screenshotRoot, suiteRunId, run.runId, image.sha256 + ".png"), projectRoot);
                    var store = new FlowCheckpointFileStore(path);
                    var before = store.Read(guard);
                    var prepared = new FlowPreparedCheckpoint(path, commitId + ":ui.screenshot:" + image.sha256, observed.GetBytes());
                    if (before.Exists) {
                        if (!prepared.Matches(before)) throw new IOException("FLOW_POLICY_SCREENSHOT_EXPORT_CONFLICT");
                    }
                    else store.WritePrepared(prepared, before, guard);
                }
                guard();
                string root = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                result.Add(new FlowReportArtifact { kind = "ui.screenshot", instanceId = image.instanceId, path = path,
                    projectRelativePath = path.Substring(root.Length + 1).Replace('\\', '/'), bytes = observed.ByteCount, sha256 = observed.Sha256 });
            }
            return result.ToArray();
        }

        internal static string SingleCase(FlowReportSummary summary, IEnumerable<FlowReportArtifact> screenshots)
        {
            var text = new StringBuilder("# Flow case report\n\n```text\n");
            text.Append(FlowReportExport.Text(summary)).Append("\n```\n").Append(FlowReportExport.TimingDiagnostics(summary));
            foreach (var image in screenshots) text.Append("\nScreenshot: ").Append(image.projectRelativePath)
                .Append(" (SHA256 ").Append(image.sha256).Append(")\n");
            return text.ToString();
        }

        internal static string SingleSuite(FlowStepSuiteRun suite, string name, string projectRoot, TimingTables tables, Action guard)
        {
            var text = new StringBuilder("# Flow suite report\n\n```text\n");
            text.Append(FlowV2ReportFiles.SuiteText(suite, name)).Append("\n```\n");
            foreach (var row in suite.caseRuns)
            {
                text.Append("\n## ").Append(row.caseId).Append(" [").Append(row.rowId).Append("]\n")
                    .Append("\nOutcome: ").Append(row.status).Append("; cleanup: ").Append(row.cleanupOutcome)
                    .Append("; evidence: ").Append(row.evidenceOutcome).Append("; report: ").Append(row.reportOutcome).Append('\n');
                var record = row.artifacts.SingleOrDefault(a=>a.kind=="summary" && a.referenceVersion==1 && a.recordType=="caseResult");
                if(record!=null) {
                    guard();
                    var summary = FlowExecutionJournal.Decode<FlowReportSummary>(FlowEvidenceJson.Parse(FlowReportStream.ReadValue(record,guard)));
                    if(summary.runId!=row.runId || summary.operationId!=suite.operationId)throw new InvalidDataException("Timing Case identity mismatch.");
                    text.Append(FlowReportExport.TimingDiagnostics(summary));
                }
                foreach (var artifact in row.artifacts.Where(a=>TimingEvidence.Supported(a.kind)))
                    text.Append(TimingEvidence.RenderFile(tables,projectRoot,artifact.path ?? artifact.projectRelativePath,artifact.bytes,
                        artifact.sha256,artifact.kind,row.runId,guard));
                foreach (var artifact in row.artifacts) text.Append("\n").Append(artifact.kind).Append(": ")
                    .Append(artifact.projectRelativePath).Append(" (SHA256 ").Append(artifact.sha256).Append(")\n");
            }
            return text.ToString();
        }
    }
}
