using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowRunnerPreparationTests
    {
        private const string Plan = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"budget\":{\"totalMs\":500000},"
            + "\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":[]},"
            + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],"
            + "\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{}}]}";
        private static int _builds;
        public static string Build() { _builds++; return Plan; }
        private static FlowPlanSourceDiscovery Discovery() => new(new[] {
            new KeyValuePair<MethodInfo, FlowPlanSourceAttribute>(typeof(FlowRunnerPreparationTests).GetMethod(nameof(Build)),
                new FlowPlanSourceAttribute("isolated-preparation-test"))
        });

        private static int _captures, _captureThread, _buildThread;
        public static string CaptureCurrent()
        { _captures++; _captureThread = Thread.CurrentThread.ManagedThreadId; return "current-capture"; }
        public static string BuildCaptured(string captured)
        {
            _builds++; _buildThread = Thread.CurrentThread.ManagedThreadId;
            if (captured != "current-capture") throw new InvalidOperationException("Current capture was not used.");
            return Plan;
        }
        private static FlowPlanSourceDiscovery CapturedDiscovery(string capture = nameof(CaptureCurrent)) => new(new[] {
            new KeyValuePair<MethodInfo, FlowPlanSourceAttribute>(typeof(FlowRunnerPreparationTests).GetMethod(nameof(BuildCaptured)),
                new FlowPlanSourceAttribute("isolated-current-preparation-test") { CaptureMethod = capture })
        });

        [TestCase(FlowPreparationTiming.BeforeRun)]
        [TestCase(FlowPreparationTiming.BeforeCase)]
        public async Task StaleCSharpPreviewUsesCurrentSourceAtPreparationAndPersistsItsRevision(FlowPreparationTiming timing)
        {
            _builds = _captures = 0;
            int mainThread = Thread.CurrentThread.ManagedThreadId, discoveries = 0;
            var current = CapturedDiscovery().Catalog().Single();
            var cached = CapturedDiscovery().Catalog().Single();
            string oldRevision = Guid.NewGuid().ToString("D");
            cached.implementationRevision = oldRevision;
            cached.captureMethod = "obsolete-capture";
            cached.valid = false;
            FlowPlanSourceDiscovery Discover() { discoveries++; return CapturedDiscovery(); }
            try
            {
                var batch = await FlowExecutionService.FreezeRunnerSourceBatchAsync("current-source-test",
                    new[] { new FlowSourceCatalogFile { sourcePath = cached.sourceKey, sourceFormat = "csharp", csharpSource = cached } },
                    new string[][] { null }, FlowPreparationTiming.BeforeCase, timing, FlowExecutionService.CaptureFlowRunnerPolicy(1),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3600000, 60000, null, CancellationToken.None, Discover);
                Assert.That(discoveries, Is.EqualTo(timing == FlowPreparationTiming.BeforeRun ? 1 : 0),
                    "Deferred preparation must discover at its own boundary, not at the batch click.");
                var item = batch.items.Single();
                var artifact = item.preparedPlan ?? await FlowExecutionService.PrepareRunnerSourceItemAsync(
                    item.payloadJson, null, CancellationToken.None, Discover);
                Assert.That(discoveries, Is.EqualTo(1));
                Assert.That(_captures, Is.EqualTo(1)); Assert.That(_builds, Is.EqualTo(1));
                Assert.That(_captureThread, Is.EqualTo(mainThread)); Assert.That(_buildThread, Is.EqualTo(mainThread));
                var source = CodingRiver.UPilot.Flow.Core.FlowJsonCodec.ParseJson(artifact.sourceJson);
                string Value(string name) => CodingRiver.UPilot.Flow.Core.FlowJsonSchema.Property(source, name)?.Value;
                Assert.That(Value("format"), Is.EqualTo("csharp"));
                Assert.That(Value("path"), Is.EqualTo(current.sourceKey));
                Assert.That(Value("implementationRevision"), Is.EqualTo(current.implementationRevision));
                Assert.That(Value("sha256"), Is.EqualTo(CodingRiver.UPilot.Flow.Core.FlowCanonicalJson.Hash(Plan)));
                Assert.That(artifact.sourceJson, Does.Not.Contain(oldRevision));
                var restored = new CodingRiver.UPilot.Flow.Core.FlowCompiledPlanReader().Read(artifact.canonicalJson,
                    artifact.hashFormat, artifact.sha256, artifact.sourceJson, artifact.sourceMapJson);
                Assert.That(restored.Ok, Is.True, string.Join("; ", restored.Diagnostics.Select(d => d.Message)));
                Assert.That(restored.Plan.SourceJson, Is.EqualTo(artifact.sourceJson), "Execution-plan provenance must survive restore.");
                Assert.That(cached.implementationRevision, Is.EqualTo(oldRevision), "Preparation must not mutate caller-owned display data.");
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected source preparation cancellation: " + error); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task CurrentSourceMissingOrInvalidRejectsBeforeCaptureAndBuild(bool invalid)
        {
            _builds = _captures = 0;
            var cached = CapturedDiscovery().Catalog().Single();
            cached.implementationRevision = Guid.NewGuid().ToString("D");
            try
            {
                var batch = await FlowExecutionService.FreezeRunnerSourceBatchAsync("missing-current-source-test",
                    new[] { new FlowSourceCatalogFile { sourcePath = cached.sourceKey, sourceFormat = "csharp", csharpSource = cached } },
                    new string[][] { null }, FlowPreparationTiming.BeforeCase, FlowPreparationTiming.BeforeCase,
                    FlowExecutionService.CaptureFlowRunnerPolicy(1), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3600000,
                    60000, null, CancellationToken.None, () => CapturedDiscovery());
                FlowArgumentValidationException failure = null;
                try
                {
                    await FlowExecutionService.PrepareRunnerSourceItemAsync(batch.items.Single().payloadJson, null,
                        CancellationToken.None, () => invalid ? CapturedDiscovery("missing-capture")
                            : new FlowPlanSourceDiscovery(Array.Empty<KeyValuePair<MethodInfo, FlowPlanSourceAttribute>>()));
                }
                catch (FlowArgumentValidationException error) { failure = error; }
                Assert.That(failure, Is.Not.Null);
                Assert.That(failure.Code, Is.EqualTo(invalid ? "FLOW_CSHARP_SOURCE_INVALID" : "FLOW_CSHARP_SOURCE_MISSING"));
                Assert.That(failure.Message, Does.Contain(cached.sourceKey));
                Assert.That(_captures, Is.Zero); Assert.That(_builds, Is.Zero);
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected source preparation cancellation: " + error); }
        }

        [Test]
        public async Task RunnerEntryCompletesTwoUnitsThroughProductionOwnerAndWritesReport()
        {
            string relative = "Assets/flow-runner-entry-" + Guid.NewGuid().ToString("N") + ".flow.json";
            string absolute = Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..")), relative);
            string operation = "runner-entry-test-" + Guid.NewGuid().ToString("N");
            string batchId = null;
            var deadline = DateTime.UtcNow.AddSeconds(90);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            try
            {
                var before = FlowExecutionService.GetCurrentSnapshot();
                Assert.That(before.initialized && !before.busy, Is.True, before.error);
                string two = Plan.Replace("\"selection\":[", "\"selection\":[{\"selectionId\":\"other\",\"caseId\":\"case\",\"inputs\":{}},");
                await Task.Run(() => File.WriteAllText(absolute, two));
                var batch = await FlowExecutionService.StartRunnerSourceBatchAsync(operation,
                    new[] { new FlowSourceCatalogFile { sourcePath = relative, sourceFormat = "json" } },
                    new string[][] { null }, null, cancellation.Token);
                batchId = batch.batchId;
                while (!batch.terminal || batch.reportOutcome == "Pending")
                {
                    if (DateTime.UtcNow >= deadline.AddSeconds(-15)) Assert.Fail("Runner entry observation expired: " + JsonUtility.ToJson(batch));
                    await Task.Delay(25);
                    batch = FlowExecutionService.GetCurrentSnapshot().sourceBatch;
                    Assert.That(batch?.batchId, Is.EqualTo(batchId));
                }
                Assert.That(batch.status, Is.EqualTo("Succeeded"), JsonUtility.ToJson(batch));
                Assert.That(batch.items.Length, Is.EqualTo(2));
                Assert.That(batch.items.All(item => item.status == "Succeeded"), Is.True);
                Assert.That(batch.items.Select(item => item.suiteRunId).Distinct().Count(), Is.EqualTo(2));
                Assert.That(batch.reportOutcome, Is.EqualTo("Written"));
                Assert.That(Path.GetFileName(batch.reportPath), Is.EqualTo("report-batch.jsonl"));
                string report = await Task.Run(() => FlowExecutionService.ReadFlowReportRecordValue(batch.reportSummary, cancellation.Token.ThrowIfCancellationRequested));
                Assert.That(report, Does.Contain(operation));
                var inventory = JsonUtility.FromJson<FlowSourceBatchCheckpoint>(report);
                Assert.That(inventory.items.All(item => string.IsNullOrEmpty(item.payloadJson)
                    && string.IsNullOrEmpty(item.preparedPlan?.canonicalJson)), Is.True);
                Debug.Log("Runner entry acceptance: " + JsonUtility.ToJson(batch));
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected Runner entry cancellation: " + error); }
            finally
            {
                var current = FlowExecutionService.GetCurrentSnapshot().sourceBatch;
                if (batchId != null && current?.batchId == batchId && !current.terminal)
                {
                    FlowExecutionService.CancelRunnerSourceBatch(batchId);
                    while (DateTime.UtcNow < deadline && FlowExecutionService.GetCurrentSnapshot().busy)
                        await Task.Delay(25);
                }
                await Task.Run(() => { File.Delete(absolute); File.Delete(absolute + ".meta"); });
            }
        }

        [TestCase(FlowPreparationTiming.BeforeRun, FlowPreparationTiming.BeforeRun)]
        [TestCase(FlowPreparationTiming.BeforeRun, FlowPreparationTiming.BeforeCase)]
        [TestCase(FlowPreparationTiming.BeforeCase, FlowPreparationTiming.BeforeRun)]
        [TestCase(FlowPreparationTiming.BeforeCase, FlowPreparationTiming.BeforeCase)]
        public async Task FourModesFreezeFileButGenerateCSharpAtChosenBoundary(FlowPreparationTiming fileTiming, FlowPreparationTiming csharpTiming)
        {
            string relative = "Assets/flow-preparation-" + Guid.NewGuid().ToString("N") + ".flow.json";
            string absolute = Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..")), relative);
            var before = FlowExecutionService.GetCurrentSnapshot();
            _builds = 0;
            try
            {
                await Task.Run(() => File.WriteAllText(absolute, Plan));
                var descriptor = Discovery().Catalog().Single();
                var batch = await FlowExecutionService.FreezeRunnerSourceBatchAsync("test-freeze", new[] {
                    new FlowSourceCatalogFile { sourcePath = relative, sourceFormat = "json" },
                    new FlowSourceCatalogFile { sourcePath = descriptor.sourceKey, sourceFormat = "csharp", csharpSource = descriptor }
                }, new string[][] { null, null }, fileTiming, csharpTiming, FlowExecutionService.CaptureFlowRunnerPolicy(2),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3600000, 60000, null, CancellationToken.None, Discovery);
                Assert.That(batch.items.Length, Is.EqualTo(2));
                Assert.That(batch.items[0].preparedPlan != null, Is.EqualTo(fileTiming == FlowPreparationTiming.BeforeRun));
                Assert.That(batch.items[1].preparedPlan != null, Is.EqualTo(csharpTiming == FlowPreparationTiming.BeforeRun));
                Assert.That(_builds, Is.EqualTo(csharpTiming == FlowPreparationTiming.BeforeRun ? 1 : 0));
                await Task.Run(() => File.WriteAllText(absolute, "not a valid plan anymore"));
                foreach (var item in batch.items.Where(item => item.preparedPlan == null))
                    item.preparedPlan = await FlowExecutionService.PrepareRunnerSourceItemAsync(item.payloadJson, null, CancellationToken.None, Discovery);
                Assert.That(batch.items.All(item => !string.IsNullOrEmpty(item.preparedPlan.sha256)), Is.True);
                foreach (var item in batch.items)
                {
                    string compact = CodingRiver.UPilot.Flow.Core.FlowSourceMapStorage.Compact(item.preparedPlan.sourceMapJson);
                    Assert.That(CodingRiver.UPilot.Flow.Core.FlowSourceMapStorage.Expand(compact), Is.EqualTo(item.preparedPlan.sourceMapJson));
                }
                Assert.That(_builds, Is.EqualTo(1));
                var after = FlowExecutionService.GetCurrentSnapshot();
                Assert.That(after.suite?.suiteRunId, Is.EqualTo(before.suite?.suiteRunId), "Preparation creates no execution.");
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected preparation cancellation: " + error); }
            finally
            {
                await Task.Run(() => { File.Delete(absolute); File.Delete(absolute + ".meta"); });
            }
        }

        [Test]
        public void NativeIndependentRowsSplitButSharedFixtureAndCrossCaseOutputsStayTogether()
        {
            string two = Plan.Replace("\"selection\":[", "\"selection\":[{\"selectionId\":\"other\",\"caseId\":\"case\",\"inputs\":{}},");
            Assert.That(FlowExecutionService.SplitRunnerNativeUnits(two, null).Length, Is.EqualTo(2));
            var catalog = new[] { new FlowSourceSelectionSummary { selectionId = "row", caseId = "case", tier = 2000 } };
            var stale = Assert.Throws<FlowSourceSelectionChangedException>(() => FlowExecutionService.SplitRunnerNativeUnits(two, new[] { "row" }, catalog, "Assets/test.flow.json"));
            Assert.That(stale.Message, Does.Contain(FlowSourceSelectionChangedException.ErrorCode).And.Contain("row").And.Contain("Assets/test.flow.json"));
            string fixture = two.Replace("\"selection\":[", "\"fixtureGroups\":[{\"groupId\":\"shared\",\"selectionIds\":[\"other\",\"row\"]}],\"selection\":[");
            Assert.That(FlowExecutionService.SplitRunnerNativeUnits(fixture, null).Length, Is.EqualTo(1));
            string dependent = two.Replace("\"inputs\":{}", "\"inputs\":{\"reference\":{\"scope\":\"currentRun\"}}");
            Assert.That(FlowExecutionService.SplitRunnerNativeUnits(dependent, null).Length, Is.EqualTo(1));
            Assert.That(FlowExecutionService.SplitRunnerNativeUnits(two, new[] { "row" }).Single().Json, Does.Not.Contain("other"));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task ExternalYamlDataIsCapturedAtPreparationAndIndexedSelectionCannotDrift(bool deferred, bool selectedRow)
        {
            string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string directory = "Assets/flow-data-" + Guid.NewGuid().ToString("N");
            string absolute = Path.Combine(root, directory);
            string yaml = directory + "/case.flow.yaml";
            const string content = "schemaVersion: 2\nname: late-data\ndata:\n  from_csv: data.csv\nsteps:\n  - action: wait\n    duration: '{{ value }}'\n";
            try
            {
                await Task.Run(() => {
                    Directory.CreateDirectory(absolute);
                    File.WriteAllText(Path.Combine(absolute, "case.flow.yaml"), content);
                    File.WriteAllText(Path.Combine(absolute, "data.csv"), "value\n1ms\n");
                });
                var before = await FlowExecutionService.ValidateFlowSourceAsync(new FlowSourceValidationRequest {
                    sourceFormat = "yaml", sourcePath = yaml });
                Assert.That(before.ok, Is.True, string.Join("; ", before.diagnostics.Select(d => d.message)));
                string[] selected = selectedRow ? new[] { before.document.selection[0].selectionId } : null;
                var batch = await FlowExecutionService.FreezeRunnerSourceBatchAsync("data-freeze",
                    new[] { new FlowSourceCatalogFile { sourcePath = yaml, sourceFormat = "yaml", validation = before } },
                    new[] { selected }, deferred ? FlowPreparationTiming.BeforeCase : FlowPreparationTiming.BeforeRun,
                    FlowPreparationTiming.BeforeCase, FlowExecutionService.CaptureFlowRunnerPolicy(1),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3600000, 60000, null, CancellationToken.None);
                await Task.Run(() => File.WriteAllText(Path.Combine(absolute, "data.csv"), "value\n2ms\n"));
                var artifact = batch.items[0].preparedPlan;
                if (deferred)
                {
                    Exception failure = null;
                    try { artifact = await FlowExecutionService.PrepareRunnerSourceItemAsync(batch.items[0].payloadJson, null, CancellationToken.None); }
                    catch (InvalidOperationException error) { failure = error; }
                    if (selectedRow)
                    {
                        Assert.That(failure, Is.Not.Null);
                        Assert.That(failure, Is.TypeOf<FlowSourceSelectionChangedException>());
                        Assert.That(failure.Message, Does.Contain(FlowSourceSelectionChangedException.ErrorCode).And.Contain(yaml));
                        return;
                    }
                    Assert.That(failure, Is.Null);
                }
                Assert.That(artifact.canonicalJson, Does.Contain(deferred ? "\"seconds\":0.002" : "\"seconds\":0.001"));
                Assert.That(artifact.canonicalJson, Does.Not.Contain(deferred ? "\"seconds\":0.001" : "\"seconds\":0.002"));
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected preparation cancellation: " + error); }
            finally
            {
                await Task.Run(() => { if (Directory.Exists(absolute)) Directory.Delete(absolute, true); File.Delete(absolute + ".meta"); });
            }
        }
    }
}
