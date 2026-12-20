using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Exports only committed data. Child summary.cases remains the legacy Step projection.</summary>
    public static class FlowSuiteReport
    {
        // Immutable plain DTO serialization and export preparation run on the report worker.
        public static FlowSuiteReportWork Prepare(FlowStepSuiteRun run, IFlowPersistenceCodec codec)
        {
            if (!run.terminal || run.finishedAtUtcMs <= 0) throw new InvalidOperationException("SUITE_REPORT_NOT_TERMINAL");
            var snapshot = codec.DeserializeSuiteRun(codec.SerializeSuiteRun(run, false));
            snapshot.reportOutcome = "Written";
            FlowOutcomes.StampSuiteOutcomes(snapshot);
            snapshot.artifacts = Array.Empty<FlowReportArtifact>();
            return new FlowSuiteReportWork { directory = snapshot.reportDirectory, summaryJson = codec.SerializeSuiteRun(snapshot, true), text = Text(snapshot),
                timing = Timing(snapshot), junit = JUnit(snapshot), children = snapshot.caseRuns.SelectMany(c => c.artifacts ?? Array.Empty<FlowReportArtifact>()).ToArray() };
        }
        // Pure managed worker: no Unity API, Step callback, new deadline, or directory scan.
        public static FlowReportArtifact[] Complete(FlowSuiteReportWork work, string projectRoot, CancellationToken cancellation, Action checkDeadline = null)
        {
            void Check() { cancellation.ThrowIfCancellationRequested(); checkDeadline?.Invoke(); }
            Check();
            FlowReportWriter.PrepareArtifactDirectory(work.directory, projectRoot);
            var artifacts = new List<FlowReportArtifact>();
            foreach (var child in work.children)
            {
                Check();
                var actual = FlowReportWriter.GetArtifactMetadata(child.kind, child.path, projectRoot);
                if (actual.bytes != child.bytes || actual.sha256 != child.sha256) throw new IOException("SUITE_CHILD_ARTIFACT_CHANGED: " + child.projectRelativePath);
                artifacts.Add(child);
            }
            void Export(string name, string kind, string content)
            {
                Check();
                Write(work.directory, name, content, projectRoot, Check);
                Check();
                artifacts.Add(FlowReportWriter.GetArtifactMetadata(kind, Path.Combine(work.directory, name), projectRoot));
            }
            Export(UPilotOutputPaths.Files.Report, "suiteReport", work.text);
            Export(UPilotOutputPaths.Files.Timing, "suiteTiming", work.timing);
            Export(UPilotOutputPaths.Files.JUnit, "junit", work.junit);
            var summary = FlowJsonCodec.ParseObject(work.summaryJson);
            var array = new XElement("root", new XAttribute("type", "array"));
            foreach (var artifact in artifacts)
            {
                var item = FlowJsonCodec.ParseObject("{}");
                void Value(string name, string value) => FlowJsonCodec.SetProperty(item, name,
                    new XElement("root", new XAttribute("type", "string"), value ?? ""));
                Value("kind", artifact.kind); Value("instanceId", artifact.instanceId); Value("path", artifact.path);
                Value("projectRelativePath", artifact.projectRelativePath); Value("sha256", artifact.sha256);
                FlowJsonCodec.SetProperty(item, "bytes", new XElement("root", new XAttribute("type", "number"), artifact.bytes.ToString(CultureInfo.InvariantCulture)));
                array.Add(new XElement("item", item.Attributes(), item.Nodes()));
            }
            FlowJsonCodec.SetProperty(summary, "artifacts", array);
            // Summary is the final export commit marker; partial exports are never a verified Suite report.
            Export(UPilotOutputPaths.Files.SuiteSummary, "suiteSummary", FlowJsonCodec.WriteJson(summary));
            Check();
            return artifacts.ToArray();
        }
        private static void Write(string directory, string fileName, string text, string projectRoot, Action check)
        {
            check();
            string path = Path.Combine(directory, fileName);
            if (File.Exists(path))
            {
                FlowReportWriter.GetArtifactMetadata("existingSuiteExport", path, projectRoot);
                if (File.ReadAllText(path, Encoding.UTF8) != text) throw new IOException("SUITE_REPORT_CONTENT_CONFLICT: " + fileName);
                return;
            }
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(text);
                    stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
                }
                check();
                try { File.Move(temporary, path); }
                catch (IOException) when (File.Exists(path))
                { if (File.ReadAllText(path, Encoding.UTF8) != text) throw; }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            if (File.ReadAllText(path, Encoding.UTF8) != text) throw new IOException("SUITE_REPORT_VERIFICATION_FAILED: " + fileName);
        }
        public static string Text(FlowStepSuiteRun run)
        {
            var text = new StringBuilder();
            text.AppendLine("UPilot Suite: " + run.plan.displayName).AppendLine("suiteRunId: " + run.suiteRunId)
                .AppendLine("operationId: " + run.operationId).AppendLine("outcome: " + run.status)
                .AppendLine("business=" + run.businessOutcome + " cleanup=" + run.cleanupOutcome + " evidence=" + run.evidenceOutcome + " report=" + run.reportOutcome)
                .AppendLine("error: " + run.errorCode + " " + run.detail);
            foreach (var item in run.caseRuns)
                text.AppendLine(item.caseId + " [" + item.rowId + "]: " + item.status + " business=" + item.businessOutcome + " cleanup=" + item.cleanupOutcome + " evidence=" + item.evidenceOutcome + " report=" + item.reportOutcome)
                    .AppendLine("  " + item.errorCode + " " + item.detail).AppendLine("  " + item.reportDirectory);
            return text.ToString();
        }
        public static string Timing(FlowStepSuiteRun run)
        {
            var text = new StringBuilder("caseId,rowId,caseInstanceId,runId,outcome,totalSeconds,businessOutcome,cleanupOutcome,evidenceOutcome,reportOutcome,errorCode\n");
            foreach (var item in run.caseRuns)
                text.AppendLine(string.Join(",", new[] { item.caseId, item.rowId, item.caseInstanceId, item.runId, item.status,
                    Seconds(item.startedAtUtcMs, item.finishedAtUtcMs), item.businessOutcome, item.cleanupOutcome, item.evidenceOutcome, item.reportOutcome, item.errorCode }.Select(Csv)));
            return text.ToString();
        }
        private static bool Passed(string status) => status == "Succeeded" || status == "SucceededWithWarnings";
        public static string JUnit(FlowStepSuiteRun run)
        {
            var cases = new List<XElement>();
            foreach (var item in run.caseRuns)
            {
                var node = new XElement("testcase", new XAttribute("classname", Xml(run.plan.suiteId)),
                    new XAttribute("name", Xml(item.caseId + "[" + item.rowId + "]")), new XAttribute("time", Seconds(item.startedAtUtcMs, item.finishedAtUtcMs)));
                if (item.status == "NotRun") node.Add(new XElement("skipped", new XAttribute("message", Xml(item.detail))));
                else if (!Passed(item.status)) node.Add(new XElement(item.status == "Failed" ? "failure" : "error",
                    new XAttribute("type", Xml(item.errorCode)), new XAttribute("message", Xml(item.detail))));
                node.Add(new XElement("system-out", Xml("runId=" + item.runId + "\nreport=" + item.reportDirectory + "\noriginalStatus=" + item.originalStatus
                    + "; expectedFailureMatched=" + item.expectedFailureMatched + "\nbusiness=" + item.businessOutcome + "; cleanup=" + item.cleanupOutcome + "; evidence=" + item.evidenceOutcome + "; report=" + item.reportOutcome)));
                cases.Add(node);
            }
            // A framework failure must make CI fail even when every business Case passed or was never run.
            if (!Passed(run.status) && !cases.Any(c => c.Element("failure") != null || c.Element("error") != null))
                cases.Add(new XElement("testcase", new XAttribute("classname", "UPilot.Infrastructure"), new XAttribute("name", "Suite finalization"),
                    new XElement("error", new XAttribute("type", Xml(run.errorCode)), new XAttribute("message", Xml(run.detail)))));
            var suite = new XElement("testsuite", new XAttribute("name", Xml(run.plan.displayName)), new XAttribute("tests", cases.Count),
                new XAttribute("failures", cases.Count(c => c.Element("failure") != null)), new XAttribute("errors", cases.Count(c => c.Element("error") != null)),
                new XAttribute("skipped", cases.Count(c => c.Element("skipped") != null)), new XAttribute("time", Seconds(run.startedAtUtcMs, run.finishedAtUtcMs)), cases);
            return new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement("testsuites", suite)).ToString();
        }
        private static string Seconds(long start, long end) => (start <= 0 || end < start ? 0 : (end - start) / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
        private static string Csv(string value)
        {
            value ??= "";
            if (value.Length > 0 && "=+-@\t\r".IndexOf(value[0]) >= 0) value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        private static string Xml(string value) => new string((value ?? "").Where(c => System.Xml.XmlConvert.IsXmlChar(c)).ToArray());
    }
}
