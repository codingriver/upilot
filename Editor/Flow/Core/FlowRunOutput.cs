using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using static CodingRiver.UPilot.Flow.Core.FlowEvidenceJson;
using System.IO;
using System.Text;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Worker-only output allocation. Receipts are private routing state, never reports.</summary>
    internal static class FlowRunOutput
    {
        private static readonly object Gate = new();
        internal static string Allocate(string project, string parent, long startedAt, string owner, Action guard, string statePath = UPilotOutputPaths.FlowState)
        {
            guard();
            string receipt = Path.Combine(project, statePath, "output-routes", owner + ".txt");
            UPilotOutputRetention.RequireSafePath(receipt);
            lock (Gate)
            {
                if (File.Exists(receipt))
                {
                    string saved = File.ReadAllText(receipt);
                    if (!UPilotOutputRetention.IsInside(saved, parent)) throw new InvalidDataException("FLOW_OUTPUT_ROUTE_INVALID");
                    UPilotOutputRetention.RequireSafePath(saved);
                    Directory.CreateDirectory(saved);
                    using (File.Open(Path.Combine(saved, "flow.log"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)) { }
                    guard(); return saved;
                }
                string stem = "Flow-" + DateTimeOffset.FromUnixTimeMilliseconds(startedAt).ToLocalTime()
                    .ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
                UPilotOutputRetention.RequireSafePath(parent);
                Directory.CreateDirectory(parent);
                string directory = Path.Combine(parent, stem);
                for (int suffix = 2; Directory.Exists(directory) || File.Exists(directory); suffix++)
                { guard(); directory = Path.Combine(parent, stem + "-" + suffix.ToString("D2", CultureInfo.InvariantCulture)); }
                Directory.CreateDirectory(directory);
                Directory.CreateDirectory(Path.GetDirectoryName(receipt));
                using (var stream = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                {
                    byte[] bytes = new UTF8Encoding(false, true).GetBytes(directory);
                    stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
                }
                // A run has one diagnostic file even when its selected level emits no events.
                using (File.Open(Path.Combine(directory, "flow.log"), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite)) { }
                guard(); return directory;
            }
        }
        internal static bool Slim(FlowSuiteCheckpointV2 parent) => parent.storageFormatVersion >= 5 &&
            FlowJsonSchema.Property(FlowJsonCodec.ParseObject(parent.acceptedPlan?.executionSettingsJson ?? "{}"), "flowReportTitle") != null;
        internal static string CaseBody(string json, bool performance)
        {
            var body = FlowJsonCodec.ParseObject(json);
            if (!performance) FlowJsonSchema.Property(body, "performance")?.Remove();
            foreach (var step in FlowJsonSchema.Property(body, "cases").Elements())
            {
                // Static arguments belong to the frozen plan. Runtime bindings and published values remain evidence.
                FlowJsonSchema.Property(step, "arguments")?.Remove();
                foreach (string key in new[] { "errorCode", "detail", "errorDiagnostic", "boundInputsSha256", "boundInputSourcesSha256", "outputsSha256", "checkpointJson", "boundInputSourcesJson", "boundInputsJson" })
                {
                    var field = FlowJsonSchema.Property(step, key);
                    bool signed = key == "boundInputsJson" && !string.IsNullOrEmpty(Property(step, "boundInputsSha256")?.Value)
                        || key == "boundInputSourcesJson" && !string.IsNullOrEmpty(Property(step, "boundInputSourcesSha256")?.Value);
                    if (field != null && !signed && (string.IsNullOrEmpty(field.Value) || (key.EndsWith("Json", StringComparison.Ordinal) && field.Value == "{}"))) field.Remove();
                }
            }
            return FlowCanonicalJson.Write(body);
        }
        internal static string ExecutionDirectory(FlowSuiteCheckpointV2 parent) => parent.storageFormatVersion >= 5
            ? Path.Combine(parent.suite.reportDirectory, "execution", parent.suite.suiteRunId) : parent.suite.reportDirectory;
        internal static string ReportTitle(FlowPlan plan) => !string.IsNullOrWhiteSpace(plan.Subtitle) ? plan.Subtitle
            : !string.IsNullOrWhiteSpace(plan.Name) ? plan.Name : "Flow";
        internal const int SharedBatchLayout = 7;
        internal const int TextConsoleBatchLayout = 8;
        internal const string SharedBatchFile = "report-batch.jsonl";
        internal const string PendingStream = "report.pending";
        internal const string PublishingIndex = ".summary-publishing.json";
        internal static string SafeTitle(string title)
        {
            var text = new StringBuilder(); int bytes = 0;
            var elements = StringInfo.GetTextElementEnumerator((title ?? "").Trim().Normalize());
            while (elements.MoveNext())
            {
                string value = elements.GetTextElement();
                if (value.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c))) value = "_";
                bytes += Encoding.UTF8.GetByteCount(value); if (bytes > 128) break;
                text.Append(value);
            }
            string clean = text.ToString().Trim().TrimEnd('.', ' ');
            return clean.Length == 0 ? "Flow" : clean;
        }
        internal static string ReportPath(FlowSuiteCheckpointV2 parent, out string batchId)
        {
            var settings = Parse(parent.acceptedPlan?.executionSettingsJson ?? "{}");
            batchId = Property(settings, "flowReportBatchId")?.Value;
            if (batchId != null)
            {
                if (!Guid.TryParseExact(batchId, "N", out _) || Property(settings, "flowBatchReport")?.Value != "true")
                    throw new InvalidDataException("FLOW_REPORT_BATCH_OWNER_INVALID");
                return Path.Combine(parent.suite.reportDirectory, SharedBatchFile);
            }
            var title = Property(settings, "flowReportTitle");
            if (title == null) return Path.Combine(parent.suite.reportDirectory, "report-" + parent.suite.suiteRunId + ".jsonl");
            return Property(settings, "flowBatchReport")?.Value == "true" ? Path.Combine(ExecutionDirectory(parent), PendingStream)
                : Path.Combine(parent.suite.reportDirectory, "report-" + SafeTitle(title.Value) + ".jsonl");
        }
        // Only accepted Suite instances count. A deferred builder is never called merely to predict its title.
        internal static void NameBatchReports(FlowSourceBatchItem[] items)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in items.Where(i => !string.IsNullOrEmpty(i.suiteRunId)).GroupBy(i => SafeTitle(i.reportTitle), StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count() > 1))
            {
                int ordinal = group.Count() > 1 ? 1 : 0;
                foreach (var item in group)
                {
                    string candidate;
                    do { candidate = "report-" + group.Key + (ordinal == 0 ? "" : "-" + ordinal.ToString("D2", CultureInfo.InvariantCulture)) + ".jsonl"; ordinal++; }
                    while (!used.Add(candidate));
                    if (item.summary != null) item.reportFile = candidate;
                }
            }
        }
        internal static FlowReportArtifact PublishedReference(FlowReportArtifact reference, string name)
        {
            if (reference == null || string.IsNullOrEmpty(name)) return reference;
            var output = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(reference.path)));
            var relative = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(reference.projectRelativePath)));
            return new FlowReportArtifact { kind = reference.kind, path = Path.Combine(output, name),
                projectRelativePath = Path.Combine(relative, name).Replace('\\', '/'), bytes = reference.bytes, sha256 = reference.sha256,
                offset = reference.offset, referenceVersion = reference.referenceVersion, instanceId = reference.instanceId, recordType = reference.recordType,
                recordId = reference.recordId, runId = reference.runId, suiteRunId = reference.suiteRunId, executionCommit = reference.executionCommit };
        }
        private static XElement CompileDiagnosticJson(FlowSourceCompileDiagnostic diagnostic)
        {
            var result = Object(("id", Text(diagnostic.id)));
            void Field(string name, string value)
            {
                if (!string.IsNullOrEmpty(value)) FlowJsonCodec.SetProperty(result, name, Text(value));
            }
            if (string.IsNullOrEmpty(diagnostic.compileOperationId)) Field("unityCompileCycleId", diagnostic.unityCompileCycleId);
            else Field("compileOperationId", diagnostic.compileOperationId);
            Field("unavailableReason", diagnostic.unavailableReason);
            if (diagnostic.hasErrorCount) FlowJsonCodec.SetProperty(result, "errorCount", Number(diagnostic.errorCount));
            if (diagnostic.errorsTruncated) FlowJsonCodec.SetProperty(result, "errorsTruncated", FlowEvidenceJson.Boolean(true));
            if (diagnostic.errors != null) FlowJsonCodec.SetProperty(result, "errors", FlowEvidenceJson.Array(diagnostic.errors.Select(error => {
                var row = Object(("message", Text(error.message)));
                if (!string.IsNullOrEmpty(error.code)) FlowJsonCodec.SetProperty(row, "code", Text(error.code));
                if (!string.IsNullOrEmpty(error.file)) FlowJsonCodec.SetProperty(row, "file", Text(error.file));
                if (error.line > 0) FlowJsonCodec.SetProperty(row, "line", Number(error.line));
                if (error.column > 0) FlowJsonCodec.SetProperty(row, "column", Number(error.column));
                if (error.messageTruncated) FlowJsonCodec.SetProperty(row, "messageTruncated", FlowEvidenceJson.Boolean(true));
                return row;
            })));
            return result;
        }

        internal static string BatchSummary(FlowSourceBatchCheckpoint batch)
        {
            if (batch.outputLayoutVersion >= SharedBatchLayout)
            {
                var result = Object(("version", Number(3)), ("batchId", Text(batch.batchId)), ("operationId", Text(batch.operationId)),
                    ("status", Text(batch.status)), ("errorCode", Text(batch.errorCode)), ("reportOutcome", Text("Written")),
                    ("startedAtUtcMs", Number(batch.startedAtUtcMs)), ("finishedAtUtcMs", Number(batch.finishedAtUtcMs)),
                    ("items", FlowEvidenceJson.Array(batch.items.Select(item => {
                        var row = Object(("id", Text(item.id)), ("title", Text(item.reportTitle ?? item.displayName)),
                            ("suiteRunId", Text(item.suiteRunId)), ("status", Text(item.status)), ("errorCode", Text(item.errorCode)),
                            ("cleanupOutcome", Text(item.cleanupOutcome)), ("evidenceOutcome", Text(item.evidenceOutcome)), ("reportOutcome", Text(item.reportOutcome)));
                        if (!string.IsNullOrEmpty(item.detail) && item.summary == null) FlowJsonCodec.SetProperty(row, "detail", Text(item.detail));
                        if (!string.IsNullOrEmpty(item.compileDiagnosticRef)) FlowJsonCodec.SetProperty(row, "compileDiagnosticRef", Text(item.compileDiagnosticRef));
                        if (!string.IsNullOrEmpty(item.compileDiagnosticUnavailableReason)) FlowJsonCodec.SetProperty(row, "compileDiagnosticUnavailableReason", Text(item.compileDiagnosticUnavailableReason));
                        var r = item.summary;
                        if (r != null) FlowJsonCodec.SetProperty(row, "suiteResult", Object(("recordId", Text(r.recordId)), ("offset", Number(r.offset)),
                            ("bytes", Number(r.bytes)), ("sha256", Text(r.sha256))));
                        return row;
                    }))));
                if (batch.compileDiagnostics?.Length > 0)
                    FlowJsonCodec.SetProperty(result, "compileDiagnostics", FlowEvidenceJson.Array(batch.compileDiagnostics.Select(CompileDiagnosticJson)));
                return FlowCanonicalJson.Write(result);
            }
            var doc = Object(("version", Number(2)), ("batchId", Text(batch.batchId)), ("operationId", Text(batch.operationId)),
                ("status", Text(batch.status)), ("errorCode", Text(batch.errorCode)), ("reportOutcome", Text("Written")),
                ("startedAtUtcMs", Number(batch.startedAtUtcMs)), ("finishedAtUtcMs", Number(batch.finishedAtUtcMs)),
                ("items", FlowEvidenceJson.Array(batch.items.Select(i => Object(("id", Text(i.id)), ("suiteRunId", Text(i.suiteRunId)),
                    ("title", Text(i.reportTitle ?? i.displayName)), ("status", Text(i.status)), ("errorCode", Text(i.errorCode)),
                    ("cleanupOutcome", Text(i.cleanupOutcome)), ("evidenceOutcome", Text(i.evidenceOutcome)), ("reportOutcome", Text(i.reportOutcome)),
                    ("reportFile", Text(i.reportFile)), ("summary", FlowExecutionJournal.Encode(PublishedReference(i.summary, i.reportFile))))))));
            return FlowCanonicalJson.Write(doc);
        }
        internal static string ResolveRecordPath(FlowReportArtifact reference)
        {
            string path = reference.path;
            if (Path.GetFileName(path) != PendingStream || File.Exists(path)) return path;
            string suite = Path.GetDirectoryName(path), execution = Path.GetDirectoryName(suite), run = Path.GetDirectoryName(execution);
            if (Path.GetFileName(suite) != reference.suiteRunId || Path.GetFileName(execution) != "execution") throw new InvalidDataException("FLOW_REPORT_ROUTE_IDENTITY");
            // The publishing index moves only from temporary to final. An open reader must allow that rename.
            foreach (string index in new[] { PublishingIndex, "summary.json" })
            {
                string manifest = Path.Combine(run, index); UPilotOutputRetention.RequireSafePath(manifest);
                string json;
                try
                {
                    using var indexStream = new FileStream(FlowFileStreamPath.ForIO(manifest), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (indexStream.Length > FlowCheckpointJsonPreflight.MaximumUtf8Bytes) throw new InvalidDataException("FLOW_REPORT_ROUTE_INVALID");
                    using var reader = new StreamReader(indexStream, new UTF8Encoding(false, true)); json = reader.ReadToEnd();
                }
                catch (FileNotFoundException) { continue; }
                var row = Items(Parse(json), "items").SingleOrDefault(i => Property(i, "suiteRunId")?.Value == reference.suiteRunId);
                string file = row == null ? null : Property(row, "reportFile")?.Value;
                if (string.IsNullOrEmpty(file) || !file.StartsWith("report-", StringComparison.Ordinal) || !file.EndsWith(".jsonl", StringComparison.Ordinal)
                    || file.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c))) throw new InvalidDataException("FLOW_REPORT_ROUTE_INVALID");
                string target = Path.Combine(run, file); UPilotOutputRetention.RequireSafePath(target); return target;
            }
            return path;
        }
    }
}
