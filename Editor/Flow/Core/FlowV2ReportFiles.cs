using System;
using System.IO;
using System.Linq;
using System.Text;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>File-only derived exports, called by the original parent storage worker.</summary>
    internal static class FlowV2ReportFiles
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        internal static FlowReportArtifact Write(string path, string kind, string content, string projectRoot, string commitId, Action guard)
        {
            guard();
            path = Path.GetFullPath(path);
            string root = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, comparison)) throw new InvalidDataException("FLOW_V2_EXPORT_OUTSIDE_PROJECT");
            byte[] bytes = Utf8.GetBytes(content);
            guard();
            var store = new FlowCheckpointFileStore(path);
            var previous = store.Read(guard);
            var prepared = new FlowPreparedCheckpoint(path, commitId + ":" + kind, bytes);
            if (previous.Exists)
            {
                // A derived export may be observed, never overwritten or used to prove execution.
                if (!prepared.Matches(previous)) throw new IOException("FLOW_V2_EXPORT_CONTENT_CONFLICT");
            }
            else previous = store.WritePrepared(prepared, previous, guard);
            guard();
            return new FlowReportArtifact { kind = kind, path = path,
                projectRelativePath = path.Substring(root.Length + 1).Replace('\\', '/'),
                bytes = previous.ByteCount, sha256 = previous.Sha256 };
        }
        internal static void VerifyAll(System.Collections.Generic.IEnumerable<FlowReportArtifact> declarations, Action guard, Func<FlowReportArtifact,bool> alreadyVerified = null, Action<FlowReportArtifact,long,long> captureRead = null)
        {
            // A manifest/summary alias shares physical bytes; different record identities must each verify.
            foreach (var group in declarations.GroupBy(a => (a.path, a.bytes, a.sha256, a.referenceVersion, a.offset,
                a.recordId, a.recordType, a.runId, a.suiteRunId, a.executionCommit, a.firstLine, a.lastLine, a.projectRelativePath,
                rangeKind: a.referenceVersion == 2 ? a.kind : null)))
            {
                guard(); var artifact = group.First(); long started = System.Diagnostics.Stopwatch.GetTimestamp();
                if (alreadyVerified?.Invoke(artifact) == true)
                {
                    if (artifact.referenceVersion == 2) captureRead?.Invoke(artifact, 0, System.Diagnostics.Stopwatch.GetTimestamp() - started);
                    continue;
                }
                if (artifact.referenceVersion == 2)
                {
                    UPilotOutputRetention.RequireSafePath(artifact.path);
                    FlowUnityLogFormat.VerifyFull(artifact, guard, stage: "reportCommit", reason: "unverifiedReference",
                        observed: captureRead == null ? null : (read, ticks) => captureRead(artifact, read, ticks));
                }
                else Verify(artifact, guard);
            }
        }
        internal static void Verify(FlowReportArtifact artifact, Action guard)
        {
            guard();
            if (artifact.referenceVersion == 2) { UPilotOutputRetention.RequireSafePath(artifact.path); FlowUnityLogFormat.VerifyFull(artifact, guard, stage: "reportVerify", reason: "unverifiedReference"); return; }
            if (artifact.referenceVersion == 1) { FlowReportStream.Read(artifact, guard); return; }
            UPilotOutputRetention.RequireSafePath(artifact.path);
            using var stream = new FileStream(FlowFileStreamPath.ForIO(artifact.path), FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.SequentialScan);
            FlowCheckpointEvidenceStore.VerifyStream(stream, artifact.bytes, artifact.sha256, guard);
            guard();
        }
        internal static string SuiteText(FlowStepSuiteRun suite, string name)
        {
            var text = new StringBuilder();
            text.AppendLine("Flow: " + name).AppendLine("suiteRunId: " + suite.suiteRunId)
                .AppendLine("operationId: " + suite.operationId).AppendLine("outcome: " + suite.status);
            foreach (var row in suite.caseRuns) text.AppendLine(row.caseId + " [" + row.rowId + "]: " + row.status
                + " (original " + row.originalStatus + ") " + row.errorCode + " " + row.detail);
            return text.ToString();
        }
        internal static string SuiteJUnit(FlowStepSuiteRun suite, string name)
        {
            string Safe(string value) => new((value ?? "").Where(System.Xml.XmlConvert.IsXmlChar).ToArray());
            var rows = suite.caseRuns.Select(row => {
                var item = new System.Xml.Linq.XElement("testcase", new System.Xml.Linq.XAttribute("classname", Safe(name)),
                    new System.Xml.Linq.XAttribute("name", Safe(row.caseId + "[" + row.rowId + "]")));
                if (row.status == "NotRun") item.Add(new System.Xml.Linq.XElement("skipped"));
                else if (row.status != "Succeeded" && row.status != "SucceededWithWarnings")
                    item.Add(new System.Xml.Linq.XElement(row.status == "Failed" ? "failure" : "error",
                        new System.Xml.Linq.XAttribute("type", Safe(row.errorCode)), Safe(row.detail)));
                return item;
            }).ToList();
            if (suite.status != "Succeeded" && suite.status != "SucceededWithWarnings"
                && !rows.Any(row => row.Element("failure") != null || row.Element("error") != null))
                rows.Add(new System.Xml.Linq.XElement("testcase", new System.Xml.Linq.XAttribute("name", "Flow finalization"),
                    new System.Xml.Linq.XElement("error", new System.Xml.Linq.XAttribute("type", Safe(suite.errorCode)), Safe(suite.detail))));
            return new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement("testsuites",
                new System.Xml.Linq.XElement("testsuite", new System.Xml.Linq.XAttribute("name", Safe(name)),
                    new System.Xml.Linq.XAttribute("tests", rows.Count),
                    new System.Xml.Linq.XAttribute("failures", rows.Count(row => row.Element("failure") != null)),
                    new System.Xml.Linq.XAttribute("errors", rows.Count(row => row.Element("error") != null)), rows))).ToString();
        }
    }
}
