using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using static CodingRiver.UPilot.Flow.FlowPlanBuilder;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowRunnerReportExportTests
    {
        private string _root, _source, _project;
        private FlowReportArtifact _footer, _second;

        [SetUp]
        public void SetUp()
        {
            _project = UPilotProjectConfig.ProjectRoot;
            _root = Path.Combine(_project, "Temp", "flow-export-" + Guid.NewGuid().ToString("N"));
            string run = Path.Combine(_root, "run"); Directory.CreateDirectory(run);
            _source = Path.Combine(run, "report-batch.jsonl");
            var summary = new FlowReportSummary { runId = "case1", operationId = "op/a", performance = new FlowPerformanceSnapshot {
                segmentId = "perf1", samples = new[] { new FlowPerformanceSample { runId = "case1", name = "call", count = 1 } } } };
            var result = Append("one", "one/3", "caseResult", "case1", FlowStepJsonCodec.ParseObject(JsonUtility.ToJson(summary))); result.kind = "summary";
            var suite = new FlowStepSuiteRun { terminal = true, reportOutcome = "Written", status = "Succeeded", suiteRunId = "one", operationId = "op/a",
                reportDirectory = run, caseRuns = new[] { new FlowStepSuiteCaseResult { caseId = "first-case", runId = "case1", startCommitted = true,
                    status = "Succeeded", artifacts = new[] { result } } } };
            var first = Append("one", "one/4", "suiteResult", "", FlowStepJsonCodec.ParseObject(JsonUtility.ToJson(suite)));
            suite.suiteRunId = "two"; suite.operationId = "op/b"; suite.caseRuns = Array.Empty<FlowStepSuiteCaseResult>();
            _second = Append("two", "two/4", "suiteResult", "", FlowStepJsonCodec.ParseObject(JsonUtility.ToJson(suite)));
            object Entry(string id, FlowReportArtifact r) => Object(("id", id), ("suiteRunId", r.suiteRunId), ("title", "同名 Suite"), ("status", "Succeeded"),
                ("suiteResult", Object(("recordId", r.recordId), ("offset", r.offset), ("bytes", r.bytes), ("sha256", r.sha256))));
            _footer = Append("", "batch", "batchResult", "", Object(("version", 3), ("batchId", "batch"), ("operationId", "op"),
                ("status", "Failed"), ("reportOutcome", "Written"), ("items", new[] { Entry("a", first), Entry("b", _second),
                    Object(("id", "c"), ("title", "未启动条目"), ("status", "NotRun"), ("errorCode", "PREP_ERROR")) })));
        }
        private FlowReportArtifact Append(string suite, string commit, string type, string run, object value)
        {
            string id = commit + ":" + type + ":" + run;
            byte[] row = Encoding.UTF8.GetBytes(Json(Object(("recordVersion", 1), ("recordType", type), ("recordId", id), ("batchId", "batch"),
                ("suiteRunId", suite), ("executionCommit", commit), ("runId", run), ("value", value))) + "\n");
            using var file = new FileStream(_source, FileMode.Append); long offset = file.Position; file.Write(row, 0, row.Length);
            using var sha = SHA256.Create(); return new FlowReportArtifact { path = _source, projectRelativePath = Path.GetRelativePath(_project, _source),
                offset = offset, bytes = row.Length, sha256 = BitConverter.ToString(sha.ComputeHash(row)).Replace("-", "").ToLowerInvariant(), referenceVersion = 1,
                suiteRunId = suite, executionCommit = commit, recordType = type, recordId = id, runId = run };
        }
        [TearDown] public void TearDown() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        private Task<string[]> Export(FlowReportArtifact r, string path, bool manifest = false, bool csv = false) =>
            UPilotFlowReportService.ExportRecordedAsync(r, path, manifest, csv, CancellationToken.None);

        [Test]
        public async Task BatchAndSuiteExportsKeepTheirScopeAndOnlyWriteSelectedFiles()
        {
            try
            {
                string output = Path.Combine(_root, "default"), extra = Path.Combine(_root, "extras"), single = Path.Combine(_root, "suite");
                var plain = await Export(_footer, output);
                var files = await Export(_footer, extra, true, true);
                var selected = await Export(_second, single, csv: true);
                await Task.Run(() => {
                    Assert.That(Directory.GetFiles(output), Is.EqualTo(plain)); Assert.That(plain.Select(Path.GetFileName), Is.EqualTo(new[] { "report.md" }));
                    string md = File.ReadAllText(plain[0]); Assert.That(md.Split(new[] { "同名 Suite" }, StringSplitOptions.None).Length - 1, Is.EqualTo(2));
                    Assert.That(md, Does.Contain("Suite: one").And.Contain("Suite: two").And.Contain("未启动条目").And.Contain("PREP_ERROR"));
                    Assert.That(files.Select(Path.GetFileName), Is.EquivalentTo(new[] { "report.md", "performance.csv", "report-artifacts.json" }));
                    Assert.That(File.ReadAllText(Path.Combine(extra, "performance.csv")), Does.Contain("perf1").And.Contain("case1"));
                    Assert.That(File.ReadAllText(Path.Combine(extra, "report-artifacts.json")), Is.EqualTo("[\"performance.csv\",\"report.md\"]"));
                    Assert.That(selected.Select(Path.GetFileName), Is.EqualTo(new[] { "report.md" }));
                    Assert.That(File.ReadAllText(selected[0]), Does.Contain("Suite: two").And.Not.Contain("Suite: one"));
                });
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected export cancellation: " + error); }
        }

        [Test]
        public async Task ConflictsAndChangedEvidenceCannotOverwriteOrPartiallyExport()
        {
            try
            {
                string output = Path.Combine(_root, "occupied"); Directory.CreateDirectory(output);
                string existing = Path.Combine(output, "report-artifacts.json"); File.WriteAllText(existing, "keep");
                try { await Export(_footer, output, manifest: true); Assert.Fail("Existing manifest accepted"); } catch (IOException) { }
                Assert.That(File.ReadAllText(existing), Is.EqualTo("keep")); Assert.That(Directory.GetFiles(output), Is.EqualTo(new[] { existing }));
                try { await Export(_second, Path.GetDirectoryName(_source)); Assert.Fail("Suite wrote into batch directory"); } catch (IOException) { }
                Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(_source), "report.md")), Is.False);
                using (var source = File.OpenWrite(_source)) { source.Position = _second.offset; source.WriteByte((byte)'!'); }
                string corrupt = Path.Combine(_root, "bad");
                try { await Export(_footer, corrupt); Assert.Fail("Unverified Suite accepted"); } catch (InvalidDataException) { }
                Assert.That(Directory.Exists(corrupt), Is.False);
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected export cancellation: " + error); }
        }
    }
}
