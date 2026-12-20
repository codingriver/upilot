using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Explicit offline export of a supplied result snapshot.
    /// Native executor reports remain the only authoritative execution artifacts.
    /// </summary>
    public sealed partial class UPilotFlowReportService
    {
        private readonly JsonResultWriter _jsonWriter = new JsonResultWriter();

        public async Task WriteSuiteAsync(
            FlowRunResult suite,
            FlowRunOptions options,
            string suiteName = null,
            bool writeArtifactManifest = true, CancellationToken cancellationToken = default, bool exportPerformanceCsv = false)
        {
            if (suite == null)
            {
                throw new ArgumentNullException(nameof(suite));
            }

            FlowRunOptions resolved = UPilotFlowConfigurationService.Resolve(options);
            string project = UPilotProjectConfig.ProjectRoot;
            resolved.ReportOutputPath = UPilotOutputPaths.Resolve(resolved.ReportOutputPath, project);
            if (!string.IsNullOrWhiteSpace(resolved.ScreenshotPath))
                resolved.ScreenshotPath = UPilotOutputPaths.Resolve(resolved.ScreenshotPath, project);
            var snapshot = suite.ReadSuiteSnapshot();
            if (resolved.ReportOutputPath == UPilotOutputPaths.Resolve(UPilotOutputPaths.Root, project)
                || resolved.ReportOutputPath == UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports, project)
                || resolved.ReportOutputPath == UPilotOutputPaths.Resolve(UPilotOutputPaths.LegacyFlowReports, project))
                resolved.ReportOutputPath = snapshot?.reportDirectory
                    ?? throw new InvalidDataException("FLOW_EXPORT_RUN_DIRECTORY_REQUIRED");
            await ExportSuiteAsync(suite, project, resolved.ReportOutputPath, writeArtifactManifest, exportPerformanceCsv, cancellationToken);
        }

        private static async Task<string[]> ExportSuiteAsync(FlowRunResult suite, string project, string directory,
            bool manifest, bool performanceCsv, CancellationToken token)
        {
            var evidence = new List<(FlowCaseRunResult item, FlowCaseEvidence detail)>();
            foreach (var item in suite.Cases.Where(item => item.Started))
                evidence.Add((item, await item.ReadEvidenceAsync(token).ConfigureAwait(false)));
            return await Task.Run(() => {
                if (File.Exists(Path.Combine(directory, "report-batch.jsonl")))
                    throw new IOException("此目录属于原生批次，请为单个 Suite 选择其他导出目录。");
                var csv = performanceCsv ? new StringBuilder() : null;
                if (csv != null) foreach (var item in evidence)
                {
                    token.ThrowIfCancellationRequested();
                    AppendPerformance(csv, item.detail.ReadSummarySnapshot().performance);
                }
                var tables = new TimingTables();
                return SaveExport(project, directory, MarkdownReporter.CombinedText(suite, evidence,tables), csv, manifest, token,tables);
            }, token).ConfigureAwait(false);
        }

        public void WriteArtifactManifest(string reportRootPath)
            => WriteArtifactManifest(reportRootPath, new[] { "report.md", "performance.csv", "full_reports.md" }
                .Select(name => Path.Combine(reportRootPath, name)).Where(File.Exists));

        public void WriteArtifactManifest(string reportRootPath, IEnumerable<string> declaredExports)
        {
            string fullRoot = Path.GetFullPath(reportRootPath);
            if (!Directory.Exists(fullRoot))
            {
                throw new UPilotFlowException(ErrorCodes.CliReportPathInvalid, $"报告目录不可写：{reportRootPath}");
            }

            List<string> artifacts = declaredExports
                .Select(Path.GetFullPath)
                .Select(path => UPilotOutputRetention.IsInside(path, fullRoot) && File.Exists(path) ? path
                    : throw new InvalidDataException("FLOW_EXPORT_DECLARATION_INVALID"))
                .Select(path => UPilotFlowUtility.EnsureRelativeTo(fullRoot, path))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            _jsonWriter.WriteArtifactManifest(artifacts, Path.Combine(fullRoot, "report-artifacts.json"));
        }
    }
}
