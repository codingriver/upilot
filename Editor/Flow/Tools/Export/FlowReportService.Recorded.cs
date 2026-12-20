using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class UPilotFlowReportService
    {
        internal static FlowReportArtifact BatchSuiteReference(XElement item, string path, string relativePath, long footerOffset)
        {
            var range = FlowSchemaApi.Property(item, "suiteResult");
            if (range == null) return null;
            string Field(string name) => FlowSchemaApi.Property(range, name)?.Value;
            const string suffix = ":suiteResult:";
            string recordId = Field("recordId");
            if (recordId == null || !recordId.EndsWith(suffix, StringComparison.Ordinal)) throw new InvalidDataException("无效的 Suite 结果引用。");
            var child = new FlowReportArtifact { kind = "suiteSummary", referenceVersion = 1, path = path, projectRelativePath = relativePath?.Replace('\\', '/'),
                recordId = recordId, executionCommit = recordId.Substring(0, recordId.Length - suffix.Length), recordType = "suiteResult",
                runId = "", suiteRunId = FlowSchemaApi.Property(item, "suiteRunId")?.Value, sha256 = Field("sha256"),
                offset = long.Parse(Field("offset"), CultureInfo.InvariantCulture), bytes = long.Parse(Field("bytes"), CultureInfo.InvariantCulture) };
            if (child.offset < 0 || child.bytes <= 0 || checked(child.offset + child.bytes) > footerOffset) throw new InvalidDataException("Suite 结果超出批次报告范围。");
            return child;
        }

        // The result window retains original record references. Never enumerate a run directory or select by title.
        internal static Task<string[]> ExportRecordedAsync(FlowReportArtifact record, string directory, bool manifest,
            bool performanceCsv, CancellationToken token)
        {
            string project = UPilotProjectConfig.ProjectRoot;
            return Task.Run(async () => {
                token.ThrowIfCancellationRequested();
                if (record == null || record.referenceVersion != 1 || !Path.IsPathRooted(record.path)
                    || !UPilotOutputRetention.IsInside(record.path, project)) throw new InvalidDataException("无效的 Flow 报告引用。");
                string value = FlowExecutionService.ReadFlowReportRecordValue(record, token.ThrowIfCancellationRequested);
                if (record.recordType == "suiteResult")
                {
                    if (SameDirectory(directory, Path.GetDirectoryName(record.path)))
                        throw new IOException("请为 Suite 导出选择运行目录以外的目标目录。");
                    return await ExportSuiteAsync(ReadSuite(value, record, project), project, directory, manifest, performanceCsv, token).ConfigureAwait(false);
                }
                if (record.recordType != "batchResult") throw new InvalidDataException("所选记录不是批次或 Suite 结果。");
                var footer = FlowStepJsonCodec.ParseObject(value);
                string Field(XElement node, string key) => FlowSchemaApi.Property(node, key)?.Value;
                string batchId = Field(footer, "batchId"), operation = Field(footer, "operationId");
                var rows = FlowSchemaApi.Property(footer, "items");
                if (Field(footer, "version") != "3" || Field(footer, "reportOutcome") != "Written" || string.IsNullOrEmpty(operation)
                    || string.IsNullOrEmpty(batchId) || batchId != record.executionCommit || record.recordId != batchId + ":batchResult:"
                    || rows == null || new FileInfo(record.path).Length != checked(record.offset + record.bytes))
                    throw new InvalidDataException("批次报告未封口或与所选执行不一致。");
                var text = new StringBuilder("# Flow batch report\n\n").Append("Batch: ").AppendLine(batchId)
                    .Append("Status: ").AppendLine(Field(footer, "status"));
                var tables = new TimingTables();
                var csv = performanceCsv ? new StringBuilder() : null;
                foreach (var item in rows.Elements())
                {
                    token.ThrowIfCancellationRequested();
                    string title = Field(item, "title"), id = Field(item, "id"), status = Field(item, "status");
                    var child = BatchSuiteReference(item, record.path, record.projectRelativePath, record.offset);
                    if (child == null)
                    {
                        text.Append("\n## ").AppendLine(title ?? id).Append("Status: ").AppendLine(status)
                            .AppendLine(Field(item, "errorCode")).AppendLine(Field(item, "detail"));
                        continue;
                    }
                    var suite = ReadSuite(FlowExecutionService.ReadFlowReportRecordValue(child, token.ThrowIfCancellationRequested), child, project);
                    if (suite.OperationId != operation + "/" + id || suite.Status != status) throw new InvalidDataException("Suite 与批次条目的身份或结果不一致。");
                    text.Append('\n').Append(MarkdownReporter.SuiteText(suite, "## " + (title ?? id)));
                    foreach(var row in suite.Cases) text.Append(MarkdownReporter.Timings(row,tables));
                    foreach (var row in suite.Cases.Where(c => c.Started))
                    {
                        token.ThrowIfCancellationRequested();
                        var summary = row.ReadSnapshot().artifacts?.SingleOrDefault(a => a.kind == "summary");
                        if (summary == null) continue; // No frozen Case result, and hence no exportable samples.
                        var result = JsonUtility.FromJson<FlowReportSummary>(FlowResultEvidence.ReadText(summary, project));
                        if (result?.runId != row.RunId || result.operationId != suite.OperationId) throw new InvalidDataException("性能记录与 Case 身份不一致。");
                        text.Append(FlowExecutionService.ExportFlowTimingDiagnostics(result));
                        if(csv!=null) AppendPerformance(csv, result.performance);
                    }
                }
                return SaveExport(project, directory, text.ToString(), csv, manifest, token,tables);
            }, token);
        }

        private static FlowRunResult ReadSuite(string value, FlowReportArtifact reference, string project)
        {
            var suite = JsonUtility.FromJson<FlowStepSuiteRun>(value);
            if (suite == null || !suite.terminal || suite.reportOutcome != "Written" || string.IsNullOrEmpty(suite.suiteRunId) || suite.suiteRunId != reference.suiteRunId)
                throw new InvalidDataException("所选 Suite 的报告未完成或引用不匹配。");
            return FlowRunResult.FromTerminalJson(JsonUtility.ToJson(new FlowClientState { ok = true, terminal = true,
                operationId = suite.operationId, suiteRunId = suite.suiteRunId, status = suite.status, domain = suite }), project);
        }
        private static bool SameDirectory(string first, string second) => string.Equals(Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        private static void AppendPerformance(StringBuilder csv, FlowPerformanceSnapshot performance)
        {
            if (string.IsNullOrEmpty(performance?.segmentId)) return;
            string value = FlowExecutionService.ExportFlowPerformanceTiming(performance);
            csv.Append(csv.Length == 0 ? value : value.Substring(value.IndexOf('\n') + 1));
        }
        private static string[] SaveExport(string project, string directory, string markdown, StringBuilder csv, bool manifest, CancellationToken token, TimingTables tables)
        {
            token.ThrowIfCancellationRequested();
            directory = Path.GetFullPath(directory);
            UPilotOutputRetention.RequireSafePath(directory);
            var outputs = new List<(string name, string content)> { ("report.md", markdown) };
            if (tables.DetailCsv != null) outputs.Insert(0,(tables.DetailFile,tables.DetailCsv));
            if (csv?.Length > 0) outputs.Add(("performance.csv", csv.ToString()));
            if (manifest) outputs.Add(("report-artifacts.json", FlowPlanBuilder.Json(outputs.Select(item => item.name).OrderBy(name => name, StringComparer.Ordinal).ToArray())));
            foreach (var item in outputs)
            {
                string path = Path.Combine(directory, item.name);
                UPilotOutputRetention.RequireSafePath(path);
                if (File.Exists(path) || Directory.Exists(path)) throw new IOException("导出目标已存在：" + path + "。请选择其他目录。");
            }
            Directory.CreateDirectory(directory);
            var created = new List<string>();
            try
            {
                foreach (var item in outputs)
                {
                    token.ThrowIfCancellationRequested();
                    string path = Path.Combine(directory, item.name);
                    using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    created.Add(path);
                    using var writer = new StreamWriter(stream, new UTF8Encoding(false)); writer.Write(item.content);
                }
                if(tables.DetailCsv != null && File.ReadAllText(Path.Combine(directory,tables.DetailFile))!=tables.DetailCsv)
                    throw new IOException("明细导出失败：CSV 回读不一致");
                token.ThrowIfCancellationRequested();
            }
            catch
            {
                foreach (var path in created) try { File.Delete(path); }
                    catch (Exception error) { CodingRiver.UPilot.Logger.LogException(new IOException("清理未完成的 Flow 导出：" + path, error)); }
                throw;
            }
            string[] files = outputs.OrderBy(x => x.name == "report.md" ? 0 : 1).Select(x => Path.Combine(directory,x.name)).ToArray();
            UPilotOutputRetention.Complete(project, "flow-export/" + Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                directories: Array.Empty<string>(), files: files);
            return files;
        }
    }
}
