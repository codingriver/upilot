using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using System.Text;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private Task<(FlowReportArtifact report, string fileHash)> _sourceBatchReport;
        private long _sourceBatchReportStartedTimestamp;
        private void BeginSourceBatchReport()
        {
            _sourceBatchReportStartedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            _sourceBatch.reportPath = Path.Combine(string.IsNullOrEmpty(_sourceBatch.outputDirectory) ? Path.Combine(_host.FlowReportsDirectory, "batch-" + _sourceBatch.batchId) : _sourceBatch.outputDirectory,
                _sourceBatch.outputLayoutVersion >= FlowRunOutput.SharedBatchLayout ? FlowRunOutput.SharedBatchFile : "summary.json");
            _sourceBatch.reportOutcome = "Pending";
            _sourceBatch.reportDeadlineUtcMs = Math.Min(_sourceBatch.deadlineUtcMs,
                checked(_clock() + (_sourceBatch.reportTimeoutMs > 0 ? _sourceBatch.reportTimeoutMs : 5000)));
            if (_clock() >= _sourceBatch.reportDeadlineUtcMs)
            {
                _sourceBatch.reportOutcome = "Unverified";
                ReportSourceBatchStorageFailure(new TimeoutException("FLOW_SOURCE_BATCH_REPORT_TIMEOUT"),
                    "原报告期限已耗尽，未派发报告写入。");
                SaveSourceBatchReportConclusion(); return;
            }
            // Export the result inventory, not a second raw-source or dependency cache.
            if (_sourceBatch.outputLayoutVersion == 6) FlowRunOutput.NameBatchReports(_sourceBatch.items);
            var summary = SourceBatch;
            summary.reportOutcome = "Written";
            summary.reportJson = null;
            foreach (var item in summary.items) { item.payloadJson = null; item.preparedPlan = null; }
            _sourceBatch.reportJson = summary.outputLayoutVersion >= 6 ? FlowRunOutput.BatchSummary(summary) : SourceBatchHost.EncodeSourceBatch(summary);
            SaveSourceBatch(); // Dispatch intent precedes the one physical write.
            DispatchSourceBatchReport(false);
        }
        private void DispatchSourceBatchReport(bool observeOnly)
        {
            string path = _sourceBatch.reportPath, json = _sourceBatch.reportJson, root = _evidenceProjectRoot;
            string batchId = _sourceBatch.batchId;
            long deadline = _sourceBatch.reportDeadlineUtcMs;
            var clock = _clock;
            var eligible = V2Host.CaptureWorkerEligibility(_sourceBatch.serviceLifecycleId, _sourceBatch.editorIdentity);
            var frozen = SourceBatch; var reports = _v2Reports;
            var gate = _v2StorageStageGate;
            _sourceBatchReport = Task.Run(async () => {
                void Guard()
                {
                    if (!eligible() || _suiteStorageDisposed || clock() >= deadline)
                        throw new InvalidOperationException("FLOW_SOURCE_BATCH_REPORT_OBSERVATION_EXPIRED");
                }
                if (gate != null) await gate(FlowStorageStage.BeforeWrite).ConfigureAwait(false);
                Guard();
                bool combined = frozen.outputLayoutVersion >= FlowRunOutput.SharedBatchLayout;
                bool junitRequested = !frozen.omitJUnit && !string.IsNullOrEmpty(frozen.outputDirectory);
                bool markdownRequested = combined && frozen.exportMarkdown && !string.IsNullOrEmpty(frozen.outputDirectory);
                void Export(string name, string kind, string content)
                {
                    string output = Path.Combine(frozen.outputDirectory, name);
                    if (!observeOnly) FlowV2ReportFiles.Write(output, kind, content, root, batchId, Guard);
                    else
                    {
                        var actual = new FlowCheckpointFileStore(output).Read(Guard);
                        if (!new FlowPreparedCheckpoint(output, batchId, new UTF8Encoding(false, true).GetBytes(content)).Matches(actual))
                            throw new InvalidDataException(kind == "junit" ? "FLOW_SOURCE_BATCH_JUNIT_UNVERIFIED" : "FLOW_SOURCE_BATCH_MARKDOWN_UNVERIFIED");
                    }
                }
                if (junitRequested || markdownRequested)
                {
                    var suites = junitRequested ? new XElement("testsuites") : null;
                    var tables = new TimingTables();
                    var markdown = markdownRequested ? new StringBuilder("# Flow batch report\n") : null;
                    foreach (var item in frozen.items)
                    {
                        Guard();
                        if (item.summary != null)
                        {
                            var value = FlowJsonCodec.ParseObject(FlowReportStream.ReadValue(item.summary, Guard));
                            // Public report names differ from private journal aliases.
                            foreach (var member in value.DescendantsAndSelf().ToArray())
                            {
                                string name = FlowJsonSchema.Name(member);
                                if (name == "status" || name == "outcome" || name == "stage")
                                {
                                    member.Attribute("item")?.Remove();
                                    member.Name = name == "stage" ? "state" : "result";
                                }
                            }
                            var suite = FlowExecutionJournal.Decode<FlowStepSuiteRun>(value);
                            suites?.Add(XDocument.Parse(FlowV2ReportFiles.SuiteJUnit(suite, item.displayName)).Root.Elements());
                            markdown?.Append('\n').Append(FlowV2PolicyReportFiles.SingleSuite(suite, item.reportTitle ?? item.displayName, root,tables,Guard));
                        }
                        else
                        {
                            markdown?.Append("\n## ").Append(item.displayName ?? item.id).Append(": ").Append(item.status).Append('\n');
                            suites?.Add(new XElement("testsuite", new XAttribute("name", item.displayName ?? item.id),
                                new XAttribute("tests", 1), new XAttribute("errors", 1),
                                new XElement("testcase", new XAttribute("name", item.id), new XElement("error",
                                    new XAttribute("type", item.errorCode ?? "FLOW_SOURCE_NOT_RUN"), item.detail ?? item.status))));
                        }
                    }
                    if (junitRequested) Export("junit.xml", "junit", new XDocument(suites).ToString());
                    if (tables.DetailCsv!=null) Export(tables.DetailFile,"roundTimings",tables.DetailCsv);
                    if (markdownRequested) Export("report.md", "suiteMarkdown", markdown.ToString());
                }
                if (combined)
                {
                    if (!junitRequested && !markdownRequested)
                        foreach (var item in frozen.items) if (item.summary != null) FlowReportStream.Read(item.summary, Guard);
                    var footer = reports.FinishBatch(path, batchId, json, root, Guard, observeOnly);
                    string fileHash = FlowReportStream.SealedHash(footer, Guard);
                    if (!observeOnly && !string.IsNullOrEmpty(frozen.outputDirectory) && frozen.items.All(i => i.status == "NotRun"
                        || HandoffVerified(i.cleanupOutcome) && HandoffVerified(i.evidenceOutcome)))
                        UPilotOutputRetention.Complete(root, "flow-batch/" + batchId, frozen.finishedAtUtcMs, new[] { frozen.outputDirectory }, Array.Empty<string>());
                    return (footer, fileHash);
                }
                if (frozen.outputLayoutVersion >= 6)
                {
                    // Freeze the route table before the first move. Held Case ranges stay valid during publication.
                    string pendingIndex = Path.Combine(frozen.outputDirectory, FlowRunOutput.PublishingIndex);
                    FlowReportArtifact receipt = null;
                    if (!observeOnly) receipt = FlowV2ReportFiles.Write(pendingIndex, "sourceBatchSummary", json, root, batchId, Guard);
                    foreach (var item in frozen.items.Where(i => i.summary != null))
                    {
                        Guard(); var published = FlowRunOutput.PublishedReference(item.summary, item.reportFile);
                        UPilotOutputRetention.RequireSafePath(published.path);
                        if (!observeOnly)
                        {
                            FlowReportStream.Read(item.summary, Guard);
                            File.Move(item.summary.path, published.path);
                        }
                        FlowReportStream.Read(published, Guard);
                    }
                    if (!observeOnly)
                    {
                        Guard(); File.Move(pendingIndex, path); receipt.path = path;
                        receipt.projectRelativePath = Path.GetRelativePath(root, path).Replace('\\', '/');
                        if (frozen.items.All(i => i.status == "NotRun" || HandoffVerified(i.cleanupOutcome) && HandoffVerified(i.evidenceOutcome)))
                            UPilotOutputRetention.Complete(root, "flow-batch/" + batchId, frozen.finishedAtUtcMs, new[] { frozen.outputDirectory }, Array.Empty<string>());
                        return (receipt, receipt.sha256);
                    }
                }
                if (!observeOnly)
                {
                    var result = FlowV2ReportFiles.Write(path, "sourceBatchSummary", json, root, batchId, Guard);
                    if (!string.IsNullOrEmpty(frozen.outputDirectory) && frozen.items.All(item => item.status == "NotRun"
                        || (HandoffVerified(item.cleanupOutcome) && HandoffVerified(item.evidenceOutcome))))
                        UPilotOutputRetention.Complete(root, "flow-batch/" + batchId, frozen.finishedAtUtcMs,
                            new[] { frozen.outputDirectory }, Array.Empty<string>());
                    return (result, result.sha256);
                }
                // Reload observes the original intent bytes. Never replay an uncertain write.
                var bytes = new FlowCheckpointFileStore(path).Read(Guard);
                var expected = new FlowPreparedCheckpoint(path, batchId, new UTF8Encoding(false, true).GetBytes(json));
                if (!expected.Matches(bytes)) throw new InvalidDataException("FLOW_SOURCE_BATCH_REPORT_UNVERIFIED");
                return (new FlowReportArtifact { path = path, sha256 = bytes.Sha256, bytes = bytes.ByteCount }, bytes.Sha256);
            });
        }
        private void TickSourceBatchReport()
        {
            if (_sourceBatch?.terminal != true || _sourceBatch.reportOutcome != "Pending") return;
            if (_clock() >= _sourceBatch.reportDeadlineUtcMs)
            {
                if (_sourceBatchReport != null) RetainIsolatedWork(_sourceBatchReport);
                _sourceBatchReport = null;
                _sourceBatch.reportOutcome = "Unverified";
                _sourceBatch.status = _sourceBatch.status == "Canceled" ? "Canceled" : "Failed";
                if (string.IsNullOrEmpty(_sourceBatch.errorCode)) _sourceBatch.errorCode = "FLOW_SOURCE_BATCH_REPORT_TIMEOUT";
                ReportSourceBatchStorageFailure(new TimeoutException("FLOW_SOURCE_BATCH_REPORT_TIMEOUT"),
                    "批次报告超过原期限，批次已结束；报告未验证，迟到结果不会更改终态。");
                SaveSourceBatchReportConclusion(); return;
            }
            if (_sourceBatchReport == null) { DispatchSourceBatchReport(true); return; }
            if (!_sourceBatchReport.IsCompleted) return;
            try
            {
                var result = _sourceBatchReport.GetAwaiter().GetResult(); // proven complete
                if (_sourceBatch.outputLayoutVersion >= FlowRunOutput.SharedBatchLayout) _sourceBatch.reportSummary = result.report;
                _sourceBatch.reportSha256 = result.fileHash; _sourceBatch.reportOutcome = "Written";
            }
            catch (Exception error)
            {
                _sourceBatch.reportOutcome = "Unverified";
                if (_sourceBatch.status != "Canceled") _sourceBatch.status = "Failed";
                ReportSourceBatchStorageFailure(error, "无法确认 Flow 批次报告：" + _sourceBatch.reportPath);
            }
            finally { _sourceBatchReport = null; SaveSourceBatchReportConclusion(); }
        }

        private void SaveSourceBatchReportConclusion()
        {
            var batch = _sourceBatch;
            long previous = batch.reportFinalizedAtUtcMs;
            if (previous == 0) batch.reportFinalizedAtUtcMs = _clock();
            try { SaveSourceBatch(); }
            catch { batch.reportFinalizedAtUtcMs = previous; throw; }
        }
    }
}
