using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowLastRunCacheTests
    {
        private string _project;
        private FlowLastRunCache _cache;
        private DateTime _deadline;

        [SetUp]
        public void SetUp()
        {
            _deadline = DateTime.UtcNow.AddSeconds(20);
            _project = Path.Combine(Path.GetTempPath(), "upilot-last-run-" + Guid.NewGuid().ToString("N"));
            _cache = new FlowLastRunCache(_project);
        }

        [TearDown]
        public async Task TearDown()
        {
            await Within(Task.Run(() => {
                if (Directory.Exists(_project)) Directory.Delete(_project, true);
            }));
        }

        private async Task Within(Task pending)
        {
            var remaining = _deadline - DateTime.UtcNow;
            Assert.That(remaining, Is.GreaterThan(TimeSpan.Zero), "The original test deadline expired.");
            await Task.WhenAny(pending, Task.Delay(remaining));
            Assert.That(pending.IsCompleted, Is.True, "The operation did not finish within the original test deadline.");
            try { await pending; }
            catch (OperationCanceledException) { Assert.Fail("Unexpected cancellation of cache IO."); }
        }

        private async Task<T> Within<T>(Task<T> pending)
        {
            await Within((Task)pending);
            return await pending;
        }

        private FlowLastRunRecord Record(string runId = "original", long finished = 2000) => new() {
            sourcePath = "Assets/legacy.flow.json", caseId = "case", selectionId = "case/default",
            selectionKey = FlowLastRunCache.SelectionKey(_project, "Assets/legacy.flow.json", "case", "case/default"),
            suite = new FlowStepSuiteRun {
                suiteRunId = "suite-" + runId, operationId = "op-" + runId, terminal = true,
                caseRuns = new[] { new FlowStepSuiteCaseResult {
                    caseId = "case", rowId = "case/default", caseInstanceId = runId + "/case", runId = runId,
                    status = "Failed", originalStatus = "Failed", finishedAtUtcMs = finished,
                    reportDirectory = "Reports/" + runId, summarySha256 = new string('a', 64),
                    executionBlocker = "FLOW_EXECUTOR_RESOURCE_NOT_ISOLATED: original-resource",
                    faults = new[] { new FlowFailureAttribution {
                        faultId = "Case:" + runId + ":E", ownerScope = "Case", ownerId = runId,
                        code = "E", message = "original failure", phase = "Normal",
                        caseRunId = runId, stepId = "original-step", occurrenceId = runId + "/1", blocksExecutor = true
                    } }
                } }
            }
        };

        private async Task<(string path, byte[] bytes)> SavePointer(string missing, bool mismatchedIdentity = false)
        {
            await Within(_cache.SaveAsync(Record()));
            return await Within(Task.Run(() => {
                string path = Directory.GetFiles(Path.Combine(_project, "Logs", "UPilot", "Flow", "Cache", "last-results"), "*.json").Single();
                var json = FlowStepJsonCodec.ParseObject(File.ReadAllText(path));
                var result = json.Element("suite").Element("caseRuns").Elements().Single();
                foreach (string name in missing.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    Assert.That(result.Element(name), Is.Not.Null, "The fixture must remove a real serialized field.");
                    result.Element(name).Remove();
                }
                if (mismatchedIdentity) json.Element("selectionKey").Value = "unrelated-selection";
                File.WriteAllText(path, FlowStepJsonCodec.WriteJson(json));
                return (path, File.ReadAllBytes(path));
            }));
        }

        [TestCase("")]
        [TestCase("executionBlocker")]
        [TestCase("faults")]
        [TestCase("executionBlocker faults")]
        public async Task PointerPreservesPresentReceiptsAndLeavesMissingReceiptsUnknown(string missing)
        {
            var pointer = await SavePointer(missing);
            var expected = Record();
            var loaded = await Within(_cache.LoadAsync(expected.selectionKey, CancellationToken.None));
            Assert.That(loaded.Result.runId, Is.EqualTo(expected.Result.runId));
            Assert.That(loaded.suite.operationId, Is.EqualTo(expected.suite.operationId));
            Assert.That(loaded.Result.status, Is.EqualTo("Failed"));
            Assert.That(loaded.Result.reportDirectory, Is.EqualTo(expected.Result.reportDirectory));
            Assert.That(loaded.Result.summarySha256, Is.EqualTo(expected.Result.summarySha256));
            Assert.That(loaded.Result.executionBlocker, Is.EqualTo(missing.Contains("executionBlocker") ? null : expected.Result.executionBlocker));
            if (missing.Contains("faults")) Assert.That(loaded.Result.faults, Is.Null, "Missing diagnostics are unknown, not an empty verified result.");
            else
            {
                Assert.That(loaded.Result.faults.Single().occurrenceId, Is.EqualTo("original/1"));
                Assert.That(loaded.Result.faults.Single().message, Is.EqualTo("original failure"));
                Assert.That(loaded.Result.faults.Single().blocksExecutor, Is.True);
            }
            Assert.That(await Within(Task.Run(() => File.ReadAllBytes(pointer.path))), Is.EqualTo(pointer.bytes), "Reading legacy pointers must not rewrite history.");
        }

        [Test]
        public async Task PublicGroupContextSurvivesCacheWithoutSerializingExecutablePlan()
        {
            var record = Record();
            record.request = new FlowManagementWindow.HistoryRequest { projectRoot = _project,
                publicGroups = new[] { new FlowManagementWindow.PublicStepMembership { nodeId = "group/action",
                    groups = new[] { new FlowManagementWindow.PublicStepGroup { nodeId = "group",
                        sourcePath = "Assets/frozen.stepgroup.yaml", sequence = new FlowSequence("group", Array.Empty<FlowNode>(), 1000) } } } } };
            await Within(_cache.SaveAsync(record));
            var loaded = await Within(_cache.LoadAsync(record.selectionKey, CancellationToken.None));
            var membership = loaded.request.publicGroups.Single();
            Assert.That(membership.nodeId, Is.EqualTo("group/action"));
            Assert.That(membership.groups.Single().sourcePath, Is.EqualTo("Assets/frozen.stepgroup.yaml"));
            Assert.That(membership.groups.Single().sequence, Is.Null, "History stores presentation provenance, never executable objects.");
        }

        [Test]
        public async Task LegacyHistoryWithoutPublicGroupContextRemainsReadable()
        {
            var record = Record();
            record.request = new FlowManagementWindow.HistoryRequest { projectRoot = _project };
            await Within(_cache.SaveAsync(record));
            await Within(Task.Run(() => {
                string path = Directory.GetFiles(Path.Combine(_project, "Logs", "UPilot", "Flow", "Cache", "last-results"), "*.json").Single();
                var json = FlowStepJsonCodec.ParseObject(File.ReadAllText(path));
                json.Element("request").Element("publicGroups").Remove();
                File.WriteAllText(path, FlowStepJsonCodec.WriteJson(json));
            }));
            var loaded = await Within(_cache.LoadAsync(record.selectionKey, CancellationToken.None));
            Assert.That(loaded.request.publicGroups, Is.Null, "Legacy provenance remains unknown without consulting current source files.");
        }

        [Test]
        public async Task SavingOlderResultPreservesNewerLegacyPointer()
        {
            var pointer = await SavePointer("executionBlocker faults");
            await Within(_cache.SaveAsync(Record("older", 1000)));
            var loaded = await Within(_cache.LoadAsync(Record().selectionKey, CancellationToken.None));
            Assert.That(loaded.Result.runId, Is.EqualTo("original"));
            Assert.That(await Within(Task.Run(() => File.ReadAllBytes(pointer.path))), Is.EqualTo(pointer.bytes));
        }

        [Test]
        public async Task LegacyPointerStillRejectsMismatchedSelectionIdentity()
        {
            var pointer = await SavePointer("executionBlocker faults", mismatchedIdentity: true);
            InvalidDataException failure = null;
            try { await Within(_cache.LoadAsync(Record().selectionKey, CancellationToken.None)); }
            catch (InvalidDataException error) { failure = error; }
            Assert.That(failure, Is.Not.Null, "Legacy compatibility must preserve identity checks.");
            Assert.That(await Within(Task.Run(() => File.ReadAllBytes(pointer.path))), Is.EqualTo(pointer.bytes));
        }
    }
}
