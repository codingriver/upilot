using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        [Test]
        public async Task FormatFiveParentRestoresThroughLifetimeStorageSelection()
        {
            await WithFixture(async fixture => {
                fixture.Owner.Dispose();
                string suiteId = null;
                await WithStorageOwner(fixture, true, async (core, owner) => {
                    owner.RestoreStored();
                    await fixture.UntilOwner(owner, () => !core.InitialRecoveryPending && !core.Busy, "Bind current lifetime storage before admission");
                    Assert.That(core.InitialRecoveryError, Is.Empty);
                    ((IFlowV2Executor)core).StartAccepted(fixture.Artifact, "format-five-lifetime");
                    await fixture.UntilOwner(owner, () => core.SuiteState?.terminal == true && !core.Busy, "Current format 5 terminal");
                    suiteId = core.SuiteState.suiteRunId;
                });
                await WithStorageOwner(fixture, true, async (core, owner) => {
                    owner.RestoreStored();
                    await fixture.UntilOwner(owner, () => !core.InitialRecoveryPending && !core.Busy, "Same lifetime format 5 restore");
                    Assert.That(core.InitialRecoveryError, Is.Empty);
                    Assert.That(core.SuiteState.suiteRunId, Is.EqualTo(suiteId));
                    Assert.That(core.SuiteState.terminal, Is.True);
                });
            }, request: PlanRequest(Case("case", Sequence("empty-normal"))));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task FormatFiveHistoryRetainsCasesAfterSubsequentRun(bool useLifetimeStorage)
        {
            await WithFixture(async fixture => {
                fixture.Owner.Dispose();
                await WithStorageOwner(fixture, useLifetimeStorage, async (core, owner) => {
                    owner.RestoreStored();
                    await fixture.UntilOwner(owner, () => !core.InitialRecoveryPending && !core.Busy, "Bind original history storage");
                    Assert.That(core.InitialRecoveryError, Is.Empty);
                    ((IFlowV2Executor)core).StartAccepted(fixture.Artifact, "history-first");
                    await fixture.UntilOwner(owner, () => core.SuiteState?.terminal == true && !core.Busy, "First Suite archived");
                    var original = core.SuiteState;
                    Assert.That(original.status, Is.EqualTo("Succeeded"));
                    ((IFlowV2Executor)core).StartAccepted(fixture.Artifact, "history-second");
                    await fixture.UntilOwner(owner, () => core.SuiteState?.terminal == true && !core.Busy, "Subsequent Suite archived");
                    Assert.That(core.SuiteState.suiteRunId, Is.Not.EqualTo(original.suiteRunId));
                    var historical = core.HistoricalSuite(original.suiteRunId, original.operationId);
                    await fixture.UntilOwner(owner, () => {
                        historical = core.HistoricalSuite(original.suiteRunId, original.operationId);
                        return !historical.storageWorkPending && historical.stage != "LoadingHistory";
                    }, "Original Suite history worker completed");
                    Assert.That(historical.status, Is.EqualTo("Succeeded"), historical.errorCode + ": " + historical.detail);
                    Assert.That(historical.terminal, Is.True);
                    Assert.That(historical.caseRuns.Length, Is.EqualTo(1));
                    Assert.That(historical.caseRuns[0].runId, Is.EqualTo(original.caseRuns[0].runId));
                    var summary = historical.caseRuns[0].artifacts.Single(item => item.kind == "summary");
                    Assert.That(summary.referenceVersion, Is.EqualTo(1));
                    string report = await Task.Run(() => FlowReportStream.ReadValue(summary, () => { }));
                    Assert.That(report, Does.Contain(original.caseRuns[0].runId));
                });
            }, request: PlanRequest(Case("case", Sequence("empty-normal"))));
        }

        [Test]
        public async Task LegacyAcceptedSourceBatchKeepsItsOriginalOutputLayout()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                fixture.Host.PrepareSource = (payload, token) => Task.FromResult(fixture.Artifact);
                ((IFlowSourceBatchExecutor)fixture.Executor).StartSourceBatch(Batch(fixture));
                var historical = FlowJsonCodec.ParseObject(fixture.Host.OnlySessionValue);
                FlowJsonSchema.Property(historical, "outputDirectory").Remove();
                FlowJsonSchema.Property(historical, "outputLayoutVersion").Remove();
                fixture.Host.ReplaceOnlySessionValue(FlowCanonicalJson.Write(historical));
                fixture.Owner.Dispose();
                IFlowExecutorOwner owner = null;
                try
                {
                    var restored = FlowStepExecutor.Create(fixture.Registry, fixture.StorePath, fixture.Host, out owner, () => fixture.Now);
                    var batch = (IFlowSourceBatchExecutor)restored;
                    await fixture.UntilOwner(owner, () => batch.SourceBatch?.terminal == true && batch.SourceBatch.reportOutcome != "Pending", "Historical batch terminal");
                    Assert.That(batch.SourceBatch.status, Is.EqualTo("Succeeded"), string.Join("\n", fixture.Host.Failures));
                    Assert.That(batch.SourceBatch.outputDirectory, Is.Null.Or.Empty);
                    Assert.That(batch.SourceBatch.items.All(item => !string.IsNullOrEmpty(item.reportDirectory)), Is.True);
                    Assert.That(await Task.Run(() => Directory.GetFiles(fixture.Host.ProjectRoot, "report-*.jsonl", SearchOption.AllDirectories)), Is.Empty);
                }
                finally { owner?.Dispose(); }
            }, request: PlanRequest(Case("case", Sequence("empty-normal"))));
        }

        [Test]
        public async Task OutputRouteReplayRetainsDirectoryAndRestoresMissingDiagnosticFile()
        {
            await WithFixture(async fixture => {
                await Task.Run(() => {
                    string parent = Path.Combine(fixture.Host.ProjectRoot, "Logs", "UPilot");
                    string first = FlowRunOutput.Allocate(fixture.Host.ProjectRoot, parent, fixture.Now, "route-owner", () => { });
                    File.Delete(Path.Combine(first, "flow.log"));
                    string replay = FlowRunOutput.Allocate(fixture.Host.ProjectRoot, parent, fixture.Now, "route-owner", () => { });
                    Assert.That(replay, Is.EqualTo(first));
                    Assert.That(File.Exists(Path.Combine(first, "flow.log")), Is.True);
                    Assert.That(Directory.GetDirectories(parent).Length, Is.EqualTo(1));
                });
            });
        }

        [Test]
        public async Task ReportReplayObservesOriginalRangeAndRejectsConflictingRecord()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Original report terminal");
                var parent = new FlowSuiteCheckpointV2 { suite = fixture.Executor.SuiteState, commitId = "test-commit", storageFormatVersion = 5 };
                await Task.Run(() => {
                    var first = new FlowReportStream().Append(parent, "test", "replay", "case", "[1.25,true]", fixture.Host.ProjectRoot, () => { });
                    long size = new FileInfo(first.path).Length;
                    var observed = new FlowReportStream().Append(parent, "test", "replay", "case", "[1.25,true]", fixture.Host.ProjectRoot, () => { });
                    Assert.That(observed.offset, Is.EqualTo(first.offset));
                    Assert.That(new FileInfo(first.path).Length, Is.EqualTo(size));
                    Assert.That(FlowReportStream.ReadValue(first, () => { }), Is.EqualTo("[1.25,true]"));
                    Assert.Throws<InvalidDataException>(() => new FlowReportStream().Append(parent, "test", "replay", "case", "{}", fixture.Host.ProjectRoot, () => { }));
                });
            });
        }

        [Test]
        public async Task CombinedCaseReportRangeRemainsValidAfterLaterSuiteRecords()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.caseRuns[0].startCommitted == true
                    && fixture.Executor.SuiteState.caseRuns[0].artifacts?.Any(item => item.kind == "summary") == true,
                    "Original Case publication");
                var declaration = fixture.Executor.SuiteState.caseRuns[0].artifacts.Single(item => item.kind == "summary");
                Assert.That(declaration.referenceVersion, Is.EqualTo(1));
                string original = await Task.Run(() => FlowReportStream.ReadValue(declaration, () => { }));
                await fixture.Until(() => fixture.Executor.SuiteState.terminal && !fixture.Executor.Busy, "Later Suite records");
                string observed = await Task.Run(() => FlowReportStream.ReadValue(declaration, () => { }));
                Assert.That(observed, Is.EqualTo(original));
                var suite = fixture.Executor.SuiteState;
                var checkpoint = suite.caseRuns[0].artifacts.Single(item => item.kind == "executionCheckpoint");
                await Task.Run(() => {
                    string resourcePath = Path.Combine(suite.reportDirectory, "execution", suite.suiteRunId, "resources.jsonl");
                    var resourceRows = File.ReadLines(resourcePath).Select(FlowJsonCodec.ParseObject).ToArray();
                    Assert.That(resourceRows.Count(row => FlowJsonSchema.Property(row, "resourceId").Value.Contains("/report-draft/")), Is.EqualTo(1));
                    var reference = FlowReportStream.ReadValue(checkpoint, () => { });
                    var restored = FlowCheckpointEvidenceStore.Read(reference, fixture.Host.ProjectRoot, () => { });
                    Assert.That(restored.activeChild.header.reportCommitJson, Does.Contain(suite.caseRuns[0].runId));
                });
                Assert.That(await Task.Run(() => new FileInfo(declaration.path).Length), Is.GreaterThan(declaration.offset + declaration.bytes));
                await Task.Run(() => {
                    using var stream = new FileStream(declaration.path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                    stream.Position = declaration.offset; stream.WriteByte((byte)'!');
                });
                InvalidDataException failure = null;
                try { await Task.Run(() => FlowReportStream.ReadValue(declaration, () => { })); }
                catch (InvalidDataException error) { failure = error; }
                Assert.That(failure?.Message, Is.EqualTo("FLOW_REPORT_RECORD_HASH_MISMATCH"));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SourceBatchSharesOneRunDirectoryAndOneRootJUnit(bool omitJUnit)
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                fixture.Host.PrepareSource = (payload, token) => Task.FromResult(fixture.Artifact);
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                var request = Batch(fixture); request.omitJUnit = omitJUnit;
                executor.StartSourceBatch(request);
                request.omitJUnit = !omitJUnit;
                await fixture.Until(() => executor.SourceBatch.items[0].summary != null, "First Suite original range");
                var first = executor.SourceBatch.items[0].summary;
                var firstCase = fixture.Executor.SuiteState.caseRuns[0].artifacts.Single(a => a.kind == "summary");
                string early = await Task.Run(() => FlowReportStream.ReadValue(firstCase, () => { }));
                await fixture.Until(() => executor.SourceBatch.terminal && executor.SourceBatch.reportOutcome != "Pending", "Original batch report");
                var batch = executor.SourceBatch;
                Assert.That(batch.reportOutcome, Is.EqualTo("Written"), string.Join("\n", fixture.Host.Failures));
                Assert.That(batch.items.All(item => item.reportDirectory == batch.outputDirectory && item.reportFile == "report-batch.jsonl"), Is.True);
                Assert.That(batch.items.Select(item => item.suiteRunId).Distinct().Count(), Is.EqualTo(2));
                Assert.That(batch.reportPath, Is.EqualTo(Path.Combine(batch.outputDirectory, "report-batch.jsonl")));
                var files = await Task.Run(() => Directory.GetFiles(batch.outputDirectory, "*", SearchOption.AllDirectories));
                await Task.Run(() => {
                    Assert.That(batch.reportSummary.path, Is.EqualTo(first.path).And.EqualTo(firstCase.path));
                    Assert.That(FlowReportStream.ReadValue(firstCase, () => { }), Is.EqualTo(early));
                    var rows = File.ReadLines(first.path).Select(FlowJsonCodec.ParseObject).ToArray();
                    var headers = rows.Where(row => FlowJsonSchema.Property(row, "recordType").Value == "suiteHeader")
                        .Select(row => FlowJsonSchema.Property(row, "value")).ToArray();
                    Assert.That(headers.Select(h => FlowJsonSchema.Property(h, "ordinal").Value), Is.EqualTo(new[] { "1", "2" }));
                    Assert.That(headers.Select(h => FlowJsonSchema.Property(h, "title").Value), Is.EqualTo(batch.items.Select(i => i.reportTitle)));
                    Assert.That(rows.All(row => FlowJsonSchema.Property(row, "batchId").Value == batch.batchId), Is.True);
                    Assert.That(FlowJsonSchema.Property(rows.Last(), "recordType").Value, Is.EqualTo("batchResult"));
                    var footer = FlowJsonCodec.ParseObject(FlowReportStream.ReadValue(batch.reportSummary, () => { }));
                    var entries = FlowJsonSchema.Property(footer, "items").Elements().ToArray();
                    foreach (var item in batch.items)
                    {
                        Assert.That(item.summary.path, Is.EqualTo(batch.reportPath));
                        Assert.That(FlowJsonSchema.Property(FlowJsonCodec.ParseObject(FlowReportStream.ReadValue(item.summary, () => { })), "suiteRunId").Value,
                            Is.EqualTo(item.suiteRunId));
                        var bound = entries.Single(entry => FlowJsonSchema.Property(entry, "suiteRunId").Value == item.suiteRunId);
                        Assert.That(FlowJsonSchema.Property(FlowJsonSchema.Property(bound, "suiteResult"), "sha256").Value, Is.EqualTo(item.summary.sha256));
                    }
                    using var hash = System.Security.Cryptography.SHA256.Create();
                    Assert.That(string.Concat(hash.ComputeHash(File.ReadAllBytes(batch.reportPath)).Select(b => b.ToString("x2"))), Is.EqualTo(batch.reportSha256));
                });
                Assert.That(files.Count(path => Path.GetFileName(path).StartsWith("report-")), Is.EqualTo(1));
                Assert.That(files.Any(path => Path.GetFileName(path) == "summary.json" || Path.GetFileName(path) == "report.pending"), Is.False);
                Assert.That(batch.omitJUnit, Is.EqualTo(omitJUnit));
                Assert.That(files.Count(path => Path.GetFileName(path) == "junit.xml"), Is.EqualTo(omitJUnit ? 0 : 1));
                Assert.That(files.Length, Is.EqualTo(omitJUnit ? 8 : 9));
                if (!omitJUnit)
                    Assert.That(await Task.Run(() => System.Xml.Linq.XDocument.Load(Path.Combine(batch.outputDirectory, "junit.xml"))
                        .Descendants("testcase").Count()), Is.EqualTo(2));
            });
        }

        [Test]
        public async Task AcceptedLayoutSixStillPublishesNamedFilesAndResolvesEarlyReferences()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                fixture.Host.PrepareSource = (payload, token) => Task.FromResult(fixture.Artifact);
                ((IFlowSourceBatchExecutor)fixture.Executor).StartSourceBatch(Batch(fixture));
                var legacy = FlowJsonCodec.ParseObject(fixture.Host.OnlySessionValue);
                FlowJsonSchema.Property(legacy, "outputLayoutVersion").Value = "6";
                FlowJsonSchema.Property(legacy, "reportSummary").Remove(); FlowJsonSchema.Property(legacy, "exportMarkdown").Remove();
                fixture.Host.ReplaceOnlySessionValue(FlowCanonicalJson.Write(legacy)); fixture.Owner.Dispose();
                IFlowExecutorOwner owner = null;
                try
                {
                    var core = (IFlowSourceBatchExecutor)FlowStepExecutor.Create(fixture.Registry, fixture.StorePath, fixture.Host, out owner, () => fixture.Now);
                    await fixture.UntilOwner(owner, () => core.SourceBatch?.items[0].summary != null, "Historical first Suite");
                    var early = core.SourceBatch.items[0].summary;
                    var original = await Task.Run(() => FlowReportStream.ReadValue(early, () => { }));
                    await fixture.UntilOwner(owner, () => core.SourceBatch.terminal && core.SourceBatch.reportOutcome != "Pending", "Historical batch published");
                    var batch = core.SourceBatch;
                    Assert.That(batch.reportOutcome, Is.EqualTo("Written")); Assert.That(Path.GetFileName(batch.reportPath), Is.EqualTo("summary.json"));
                    Assert.That(batch.items.Select(i => i.reportFile), Is.EqualTo(new[] { "report-" + FlowRunOutput.SafeTitle(batch.items[0].reportTitle) + "-01.jsonl",
                        "report-" + FlowRunOutput.SafeTitle(batch.items[1].reportTitle) + "-02.jsonl" }));
                    Assert.That(await Task.Run(() => FlowReportStream.ReadValue(early, () => { })), Is.EqualTo(original));
                }
                finally { owner?.Dispose(); }
            });
        }

        [Test]
        public async Task SharedBatchReportReopensWithOriginalOwnerAndNeverReplaysAMissingFooter()
        {
            await WithFixture(async fixture => await Task.Run(() => {
                string root = fixture.Host.ProjectRoot, id = Guid.NewGuid().ToString("N"), path = Path.Combine(root, "report-batch.jsonl");
                FlowSuiteCheckpointV2 Parent(string suite, string batch) => new() { storageFormatVersion = 5, commitId = suite + "/1",
                    suite = new FlowStepSuiteRun { suiteRunId = suite, reportDirectory = root }, acceptedPlan = new FlowAcceptedPlanCheckpoint {
                        executionSettingsJson = "{\"flowBatchReport\":true,\"flowReportBatchId\":\"" + batch + "\"}" } };
                var first = new FlowReportStream().Append(Parent("one", id), "summary", "caseResult", "a", "{}", root, () => { });
                var writer = new FlowReportStream();
                var second = writer.Append(Parent("two", id), "summary", "caseResult", "b", "{}", root, () => { });
                Assert.That(first.path, Is.EqualTo(second.path)); Assert.That(second.offset, Is.GreaterThanOrEqualTo(first.offset + first.bytes));
                Assert.Throws<InvalidDataException>(() => new FlowReportStream().Append(Parent("two", Guid.NewGuid().ToString("N")), "summary", "caseResult", "c", "{}", root, () => { }));
                long before = new FileInfo(path).Length;
                Assert.Throws<InvalidDataException>(() => new FlowReportStream().FinishBatch(path, id, "{}", root, () => { }, true));
                Assert.That(new FileInfo(path).Length, Is.EqualTo(before));
                var footer = writer.FinishBatch(path, id, "{}", root, () => { }, false);
                var observed = new FlowReportStream().FinishBatch(path, id, "{}", root, () => { }, true);
                Assert.That(observed.offset, Is.EqualTo(footer.offset)); Assert.That(observed.sha256, Is.EqualTo(footer.sha256));
                Assert.That(FlowReportStream.ReadValue(first, () => { }), Is.EqualTo("{}"));
                Assert.Throws<InvalidDataException>(() => writer.Append(Parent("three", id), "summary", "caseResult", "c", "{}", root, () => { }));
                Assert.Throws<InvalidDataException>(() => writer.FinishBatch(path, id, "{\"changed\":true}", root, () => { }, true));
            }));
        }

        [Test]
        public async Task SourceBatchExportsOneRequestedMarkdownForAllSuites()
        {
            string request = FlowExecutionPolicyTestData.Attach(PlanRequest(Case("case", Sequence("empty"))), change: options =>
                FlowExecutionPolicyTestData.Set(options, "GenerateSingleReport", "true"));
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.Host.PrepareSource = (payload, token) => Task.FromResult(fixture.Artifact);
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                var batchRequest = Batch(fixture); batchRequest.omitJUnit = true; executor.StartSourceBatch(batchRequest);
                await fixture.Until(() => executor.SourceBatch.terminal && executor.SourceBatch.reportOutcome != "Pending", "Batch Markdown finished");
                var batch = executor.SourceBatch; Assert.That(batch.reportOutcome, Is.EqualTo("Written"), string.Join("\n", fixture.Host.Failures));
                await Task.Run(() => {
                    Assert.That(Directory.GetFiles(batch.outputDirectory, "*.md").Select(Path.GetFileName), Is.EquivalentTo(new[] { "report.md" }));
                    var text = File.ReadAllText(Path.Combine(batch.outputDirectory, "report.md"));
                    foreach (var item in batch.items) Assert.That(text, Does.Contain(item.suiteRunId));
                });
            }, request: request);
        }

        [Test]
        public async Task FrozenRunnerMarkdownIncludesSourcesThatNeverStarted()
        {
            await WithFixture(async fixture => {
                fixture.Host.PrepareSource = (_, __) => throw new InvalidDataException("invalid source");
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                var request = Batch(fixture, continueOnFailure: false); request.omitJUnit = true; request.exportMarkdown = true;
                executor.StartSourceBatch(request); request.exportMarkdown = false;
                await fixture.Until(() => executor.SourceBatch.terminal && executor.SourceBatch.reportOutcome == "Written", "Batch preparation failure report");
                var batch = executor.SourceBatch;
                Assert.That(batch.items.All(item => item.summary == null), Is.True);
                await Task.Run(() => {
                    var text = File.ReadAllText(Path.Combine(batch.outputDirectory, "report.md"));
                    foreach (var item in batch.items) Assert.That(text, Does.Contain((item.displayName ?? item.id) + ": " + item.status));
                    Assert.That(File.Exists(Path.Combine(batch.outputDirectory, "junit.xml")), Is.False);
                });
            });
        }

        [Test]
        public async Task MissingRunDirectoryStillSealsFailureWithoutExportingMarkdown()
        {
            await WithFixture(async fixture => {
                await Task.Run(() => {
                    string logs = Path.Combine(fixture.DirectoryPath, "Logs"); Directory.CreateDirectory(logs);
                    File.WriteAllText(Path.Combine(logs, "UPilot"), "occupied");
                });
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                var request = Batch(fixture); request.exportMarkdown = true; executor.StartSourceBatch(request);
                await fixture.Until(() => executor.SourceBatch.terminal && executor.SourceBatch.reportOutcome != "Pending", "Batch output allocation failure");
                var batch = executor.SourceBatch;
                Assert.That(batch.status, Is.EqualTo("Failed")); Assert.That(batch.outputDirectory, Is.Null.Or.Empty);
                Assert.That(batch.reportOutcome, Is.EqualTo("Written"), string.Join("\n", fixture.Host.Failures));
                Assert.That(batch.reportSummary.recordType, Is.EqualTo("batchResult"));
                Assert.That(await Task.Run(() => Directory.GetFiles(Path.GetDirectoryName(batch.reportPath)).Select(Path.GetFileName).ToArray()),
                    Is.EquivalentTo(new[] { "report-batch.jsonl" }));
            });
        }

        [Test]
        public async Task LocalSingleSuitePublishesOneNamedReportWithoutJUnit()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                fixture.Artifact.omitJUnitForAdmission = true;
                fixture.Start();
                fixture.Artifact.omitJUnitForAdmission = false;
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Local single Suite report");
                var suite = fixture.Executor.SuiteState;
                Assert.That(suite.reportOutcome, Is.EqualTo("Written"));
                Assert.That(suite.artifacts.Any(file => file.kind == "suiteSummary"), Is.True);
                Assert.That(suite.artifacts.Any(file => file.kind == "junit"), Is.False);
                var declared = suite.artifacts.Single(file => file.kind == "suiteSummary");
                Assert.That(declared.recordType, Is.EqualTo("suiteResult"));
                Assert.That(await Task.Run(() => File.Exists(Path.Combine(suite.reportDirectory, "summary.json"))), Is.False);
                Assert.That(Path.GetFileName(declared.path), Does.StartWith("report-").And.Not.Contain(suite.suiteRunId));
                Assert.That(await Task.Run(() => File.Exists(Path.Combine(suite.reportDirectory, "junit.xml"))), Is.False);
            });
        }

        [Test]
        public void BatchReportNamesHandleSanitizedCollisionsAndUnusedSelections()
        {
            FlowSourceBatchItem Item(string title, string id) => new() { reportTitle = title, suiteRunId = id, summary = new FlowReportArtifact() };
            var items = new[] { Item("A/B", "1"), Item("a:b", "2"), Item("A_B-01", "3"), Item("正常", "4"), Item("正常", null) };
            FlowRunOutput.NameBatchReports(items);
            Assert.That(items.Select(i => i.reportFile), Is.EqualTo(new[] { "report-A_B-01.jsonl", "report-A_B-02.jsonl", "report-A_B-01-01.jsonl", "report-正常.jsonl", null }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task PerformanceDetailIsFrozenIndependentlyOfLogLevel(bool details)
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.Host.Settings = "{\"flowLogLevel\":\"Info\",\"flowPerformanceDetails\":" + (details ? "true" : "false") + "}"; fixture.Start();
                fixture.Host.Settings = "{\"flowPerformanceDetails\":" + (!details ? "true" : "false") + "}";
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Info execution");
                Assert.That(fixture.Host.Journal.Any(item => item.eventType == "checkpoint.performance" || item.eventType == "execution.performance"), Is.False);
                var step = fixture.Host.Journal.Single(item => item.eventType == "step.started");
                Assert.That(step.level, Is.EqualTo("DEBUG"));
                Assert.That(step.argumentsJson, Is.Null, "Filtered context updates do not prepare verbose payloads.");
                Assert.That(step.inputsJson, Is.Null);
                var declaration = fixture.Executor.SuiteState.caseRuns[0].artifacts.Single(item => item.kind == "summary");
                string summary = await Task.Run(() => FlowReportStream.ReadValue(declaration, () => { }));
                Assert.That(FlowJsonSchema.Property(FlowJsonCodec.ParseObject(summary), "performance") != null, Is.EqualTo(details));
                Assert.That(fixture.Executor.SuiteState.artifacts.Any(a => a.kind == "suitePerformance"), Is.EqualTo(details));
                var stepRows = FlowJsonSchema.Property(FlowJsonCodec.ParseObject(summary), "cases").Elements();
                Assert.That(stepRows.All(r => FlowJsonSchema.Property(r, "arguments") == null && FlowJsonSchema.Property(r, "errorCode") == null), Is.True);
                Assert.That(fixture.Host.Journal.Where(e => e.eventType == "case.phase").All(e => e.level == "DEBUG"), Is.True);
            });
        }
    }
}
