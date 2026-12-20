using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Exports original snapshots without introducing a second execution-result schema.</summary>
    public sealed class JsonResultWriter
    {
        public void WriteCaseJson(FlowCaseEvidence evidence, string path) => Write(path, evidence.SummaryJson);
        public void WriteSuiteJson(FlowRunResult result, string path) => Write(path, result.StateJson);
        public void WriteArtifactManifest(IEnumerable<string> paths, string path) => Write(path, FlowPlanBuilder.Json(paths.ToArray()));
        private static void Write(string path, string json)
        {
            string parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.WriteAllText(path, json, new UTF8Encoding(false));
        }
    }

    /// <summary>Explicit offline presentation of original run and verified case evidence.</summary>
    public sealed class MarkdownReporter
    {
        private readonly ReporterOptions _options;
        private readonly ReportPathBuilder _paths = new ReportPathBuilder();
        private readonly JsonResultWriter _json = new JsonResultWriter();
        public MarkdownReporter(ReporterOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            Directory.CreateDirectory(_options.ReportRootPath);
        }
        public void WriteCaseReport(FlowCaseRunResult result, FlowCaseEvidence evidence)
        {
            _json.WriteCaseJson(evidence, _paths.BuildCaseJsonPath(_options.ReportRootPath, result.RunId));
            string path = _paths.BuildCaseMarkdownPath(_options.ReportRootPath, result.RunId);
            var tables = new TimingTables(result.RunId); WriteReport(path, CaseText(result, evidence, tables), tables);
        }
        private static string CaseText(FlowCaseRunResult result, FlowCaseEvidence evidence, TimingTables tables)
        {
            var summary = evidence.ReadSummarySnapshot();
            if (summary.runId != result.RunId) throw new InvalidDataException("FLOW_EXPORT_CASE_IDENTITY_MISMATCH");
            var text = new StringBuilder("# Flow Case\n\n");
            text.AppendLine("Run: " + Cell(result.RunId));
            text.AppendLine("Case: " + Cell(result.CaseId) + " / " + Cell(result.RowId));
            text.AppendLine("Status: " + Cell(result.Status));
            text.AppendLine("Business: " + Cell(result.BusinessOutcome) + "; Cleanup: " + Cell(result.CleanupOutcome)
                + "; Evidence: " + Cell(result.EvidenceOutcome) + "; Report: " + Cell(result.ReportOutcome));
            text.AppendLine("\n| Node | Instance | Step | Phase | Outcome | Error |\n| --- | --- | --- | --- | --- | --- |");
            foreach (var occurrence in evidence.Occurrences)
            {
                var step = occurrence.ReadSnapshot();
                text.AppendLine("| " + string.Join(" | ", new[] { occurrence.NodeId, occurrence.InstanceId, step.stepId,
                    occurrence.Phase, step.outcome, step.errorCode + " " + step.detail }.Select(Cell)) + " |");
            }
            text.AppendLine("\nArtifacts:\n");
            foreach (var artifact in result.ReadSnapshot().artifacts ?? Array.Empty<FlowReportArtifact>())
                text.AppendLine("- " + Cell(artifact.kind) + ": " + Cell(artifact.path ?? artifact.projectRelativePath)
                    + "; SHA256=" + Cell(artifact.sha256));
            text.Append(Timings(result, tables)).Append(FlowExecutionService.ExportFlowTimingDiagnostics(summary));
            return text.ToString();
        }
        internal static string Timings(FlowCaseRunResult row, TimingTables tables)
        {
            var body = new StringBuilder();
            foreach (var a in row.ReadSnapshot().artifacts ?? Array.Empty<FlowReportArtifact>())
                if (TimingEvidence.Supported(a.kind)) body.Append(TimingEvidence.RenderFile(tables,row.EvidenceProjectRoot,
                    a.path ?? a.projectRelativePath,a.bytes,a.sha256,a.kind,row.RunId,null));
            return body.ToString();
        }
        private static void WriteReport(string path,string text,TimingTables tables)
        {
            if(tables.DetailCsv != null) {
                string csv = Path.Combine(Path.GetDirectoryName(path),tables.DetailFile);
                UPilotOutputRetention.RequireSafePath(csv);
                File.WriteAllText(csv,tables.DetailCsv,new UTF8Encoding(false));
                if(File.ReadAllText(csv)!=tables.DetailCsv) throw new IOException("明细导出失败："+csv);
            }
            File.WriteAllText(path,text,new UTF8Encoding(false));
        }
        public void WriteSuiteReport(FlowRunResult result)
        {
            _json.WriteSuiteJson(result, _paths.BuildSuiteJsonPath(_options.ReportRootPath, _options.SuiteName));
            var tables = new TimingTables(result.SuiteRunId);
            WriteReport(_paths.BuildSuiteMarkdownPath(_options.ReportRootPath, _options.SuiteName), SuiteText(result) +
                string.Concat(result.Cases.Select(row=>Timings(row,tables))),tables);
        }
        public string WriteCombinedReport(FlowRunResult result, IEnumerable<(FlowCaseRunResult item, FlowCaseEvidence detail)> cases)
        {
            string path = Path.Combine(_options.ReportRootPath, "report.md");
            var tables = new TimingTables(); WriteReport(path, CombinedText(result, cases, tables),tables);
            return path;
        }
        internal static string CombinedText(FlowRunResult result, IEnumerable<(FlowCaseRunResult item, FlowCaseEvidence detail)> cases, TimingTables tables)
        {
            var text = new StringBuilder(SuiteText(result));
            foreach (var item in cases) text.Append("\n\n---\n\n").Append(CaseText(item.item, item.detail, tables));
            return text.ToString();
        }
        internal static string SuiteText(FlowRunResult result, string heading = "# Flow Run")
        {
            var text = new StringBuilder(heading).Append("\n\n");
            text.AppendLine("Suite: " + Cell(result.SuiteRunId));
            text.AppendLine("Operation: " + Cell(result.OperationId));
            text.AppendLine("Status: " + Cell(result.Status));
            text.AppendLine("Business: " + Cell(result.BusinessOutcome) + "; Cleanup: " + Cell(result.CleanupOutcome)
                + "; Evidence: " + Cell(result.EvidenceOutcome) + "; Report: " + Cell(result.ReportOutcome));
            if (!string.IsNullOrWhiteSpace(result.ErrorCode)) text.AppendLine("Error: " + Cell(result.ErrorCode) + " " + Cell(result.Detail));
            text.AppendLine("\n| Case | Row | Run | Status | Cleanup | Evidence | Report |\n| --- | --- | --- | --- | --- | --- | --- |");
            foreach (var item in result.Cases)
                text.AppendLine("| " + string.Join(" | ", new[] { item.CaseId, item.RowId, item.RunId, item.Status,
                    item.CleanupOutcome, item.EvidenceOutcome, item.ReportOutcome }.Select(Cell)) + " |");
            return text.ToString();
        }
        private static string Cell(string value) => (value ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
    }
}
