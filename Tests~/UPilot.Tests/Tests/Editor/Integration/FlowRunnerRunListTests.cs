using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed partial class FlowRunnerRunListTests
    {
        private FlowManagementWindow _window;
        private FlowExecutionService.CurrentSnapshot _snapshot;
        private string _root;

        [SetUp] public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "upilot-run-list-" + Guid.NewGuid().ToString("N"));
            _snapshot = new FlowExecutionService.CurrentSnapshot { initialized = true };
            _window = ScriptableObject.CreateInstance<FlowManagementWindow>();
            _window.RestoreCatalogOnOpen = false;
            _window.CatalogCache = new FlowSourceCatalogCache(_root);
            _window.WriteSourceCache = _ => Task.CompletedTask;
            _window.ReadLatestRun = (key, token) => Task.FromResult<FlowLastRunRecord>(null);
            _window.ReadCurrent = () => _snapshot;
            _window.AcceptSnapshot(_snapshot);
        }
        [TearDown] public async Task TearDown()
        {
            var cache = _window.CatalogCache;
            EditorWindowTestCleanup.Close(_window);
            await cache.PendingWrites;
            await Task.Run(() => { if (Directory.Exists(_root)) Directory.Delete(_root, true); });
        }

        private static FlowSourceBatchItem Item(string id, bool suite, string group = "source:0", bool dynamic = false) => new() {
            id = id, displayName = id, status = "Waiting",
            display = new FlowSourceRunDisplay { sourcePath = "Assets/example.flow.json", groupId = group,
                suite = suite, title = "登录套件", entries = dynamic ? Array.Empty<FlowSourceRunEntry>() : new[] {
                    new FlowSourceRunEntry { caseId = "login", selectionId = "admin", title = suite ? "登录 · 管理员" : "登录",
                        selectionSubtitle = suite ? "管理员" : null, shortTitle = suite ? "管理员" : "登录" }
                } }
        };
        private static FlowExecutionService.CurrentSnapshot Batch(params FlowSourceBatchItem[] items) => new() {
            initialized = true, busy = true, sourceBatch = new FlowSourceBatchCheckpoint {
                batchId = "batch", operationId = "batch-op", serviceLifecycleId = "life", status = "Executing", items = items }
        };
        private static void Activate(FlowExecutionService.CurrentSnapshot value, int index, bool terminal = false, int count = 1)
        {
            var item = value.sourceBatch.items[index];
            item.status = terminal ? "Succeeded" : "Executing"; item.suiteRunId = "suite-" + index;
            value.suite = new FlowStepSuiteRun {
                suiteRunId = item.suiteRunId, operationId = "batch-op/" + item.id, serviceLifecycleId = "life",
                terminal = terminal, status = terminal ? "Succeeded" : "Running",
                caseRuns = Enumerable.Range(0, count).Select(i => new FlowStepSuiteCaseResult {
                    caseId = "login", rowId = "admin", caseInstanceId = index + "/case/" + i,
                    runId = index + "/run/" + i, status = terminal ? "Succeeded" : "Running",
                    startedAtUtcMs = 1000, finishedAtUtcMs = terminal ? 2000 : 0
                }).ToArray()
            };
        }
        private void Accept(FlowExecutionService.CurrentSnapshot snapshot) { _snapshot = snapshot; _window.AcceptSnapshot(snapshot); }

        [Test]
        public void ExpectedResultRemainsVisibleAfterBatchAdvances()
        {
            var snapshot = Batch(Item("first", false), Item("second", false));
            Activate(snapshot, 0, true);
            var row = snapshot.suite.caseRuns[0];
            row.status = "SucceededWithWarnings"; row.originalStatus = "TimedOut"; row.expectedFailureMatched = true;
            snapshot.suite.status = snapshot.sourceBatch.items[0].status = row.status;
            var first = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
            Assert.That(first.nodes[0].expectedFailureMatched, Is.True);
            Activate(snapshot, 1);
            var next = FlowManagementWindow.BuildRunSession(snapshot, first, _root);
            Assert.That(next.nodes[0].expectedFailureMatched, Is.True);
            Assert.That(FlowManagementWindow.RunNodeStatus(next.nodes[0].status, next.nodes[0].expectedFailureMatched), Is.EqualTo("通过（符合预期）"));
            Assert.That(next.records.Single().Result.originalStatus, Is.EqualTo("TimedOut"));
        }

        [Test]
        public void DirectCasesStayFlatAndSuiteSourcesKeepTheirExecutionOrder()
        {
            var snapshot = Batch(Item("case", false), Item("first", true), Item("second", true), Item("other", true, "source:1"));
            var session = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
            Assert.That(session.nodes.Select(row => row.title), Is.EqualTo(new[] { "登录", "登录套件", "登录 · 管理员", "登录 · 管理员", "登录套件", "登录 · 管理员" }));
            Assert.That(session.nodes.Count(row => row.group), Is.EqualTo(2));
            Assert.That(session.nodes[0].parent, Is.Null);
            Assert.That(session.nodes[2].parent, Is.EqualTo(session.nodes[3].parent));
            Assert.That(session.nodes.Select(row => row.key).Distinct().Count(), Is.EqualTo(session.nodes.Length));
        }

        [Test]
        public void AcceptedTestItemsDisplayTheirSubtitleOrSelectionId()
        {
            var snapshot = Batch(Item("first", true));
            Activate(snapshot, 0, count: 3);
            var cases = new[] {
                new FlowCase("login", "{}", "{}", null, null, 1000, "[]", Array.Empty<string>(), 0, 0, "登录 · 验证"),
                new FlowCase("other", "{}", "{}", null, null, 1000)
            };
            var selections = new[] {
                new FlowCaseSelection("admin", "login", "{}", 1000, "管理员 · 重试"),
                new FlowCaseSelection("guest", "login", "{}", 1000),
                new FlowCaseSelection("anonymous", "other", "{}", 1000)
            };
            snapshot.acceptedPlan = new FlowPlan("suite", cases, new FlowSuite(selections), "{}", "{}", "{}", 3000, 3000, "{}", "hash");
            for (int i = 0; i < selections.Length; i++)
            {
                snapshot.suite.caseRuns[i].caseId = selections[i].CaseId;
                snapshot.suite.caseRuns[i].rowId = selections[i].SelectionId;
            }
            var session = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
            Assert.That(session.nodes.Where(node => !node.group).Select(node => node.ListTitle),
                Is.EqualTo(new[] { "管理员 · 重试", "guest", "anonymous" }));
            Assert.That(session.nodes[1].title, Is.EqualTo("登录 · 验证 · 管理员 · 重试"));
            snapshot.sourceBatch = null;
            var standalone = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
            Assert.That(standalone.nodes[1].ListTitle, Is.EqualTo("管理员 · 重试"));
            Assert.That(standalone.nodes[2].ListTitle, Is.EqualTo("guest"));
            Assert.That(standalone.nodes[1].title, Is.EqualTo("登录 · 验证 / 管理员 · 重试"));
        }

        [Test]
        public void InternalSuiteChangesPreserveAllOccurrencesAndFrozenResults()
        {
            var snapshot = Batch(Item("first", true), Item("second", true));
            Activate(snapshot, 0, true, 2);
            var first = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
            string[] keys = first.nodes.Where(row => row.itemId == "first").Select(row => row.key).ToArray();
            Activate(snapshot, 1);
            var next = FlowManagementWindow.BuildRunSession(snapshot, first, _root);
            Assert.That(next.key, Is.EqualTo(first.key));
            Assert.That(next.nodes.Where(row => row.itemId == "first").Select(row => row.key), Is.EqualTo(keys));
            Assert.That(next.records.Select(record => record.Result.runId), Is.EquivalentTo(new[] { "0/run/0", "0/run/1" }));
            Assert.That(next.nodes.Count(row => !row.group), Is.EqualTo(3), "Repeated Case/Selection identities are distinct occurrences.");
            Assert.That(next.nodes.First(row => row.group).status, Is.EqualTo("Running"));
            snapshot.sourceBatch.items[1].status = "Finalizing";
            snapshot.suite.caseRuns[0].status = "Succeeded";
            next = FlowManagementWindow.BuildRunSession(snapshot, next, _root);
            Assert.That(next.nodes.First(row => row.group).status, Is.EqualTo("Running"), "Case completion cannot finish Suite cleanup/reporting.");
        }

        [Test]
        public void TimingKeepsCasesIndependentAndAccumulatesOnlyMatchingSuiteRuns()
        {
            var snapshot = Batch(Item("first", true), Item("second", true), Item("future", true, "source:1"));
            Activate(snapshot, 0, terminal: true, count: 2);
            snapshot.observedAtUtcMs = 4000;
            snapshot.suite.startedAtUtcMs = 1000;
            snapshot.suite.finishedAtUtcMs = 3500;
            snapshot.suite.caseRuns[1].startedAtUtcMs = 2400;
            snapshot.suite.caseRuns[1].finishedAtUtcMs = 3400;
            snapshot.sourceBatch.items[0].suiteStartedAtUtcMs = snapshot.suite.startedAtUtcMs;
            snapshot.sourceBatch.items[0].suiteFinishedAtUtcMs = snapshot.suite.finishedAtUtcMs;
            var first = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
            Assert.That(first.nodes.Where(node => node.itemId == "first").Select(node => node.timing.milliseconds), Is.EqualTo(new[] { 1000L, 1000L }));
            Assert.That(first.nodes.First().timing.milliseconds, Is.EqualTo(2500));

            Activate(snapshot, 1);
            snapshot.suite.startedAtUtcMs = 6000;
            snapshot.suite.caseRuns[0].startedAtUtcMs = 7000;
            snapshot.observedAtUtcMs = 9000;
            var next = FlowManagementWindow.BuildRunSession(snapshot, first, _root);
            Assert.That(next.nodes.First().timing.milliseconds, Is.EqualTo(5500), "Ignore gaps between internal Suite runs.");
            Assert.That(next.nodes.First().timing.state, Is.EqualTo(FlowRunTimingState.Running));
            Assert.That(next.nodes.Single(node => node.itemId == "second").timing.milliseconds, Is.EqualTo(2000));
            Assert.That(next.nodes.Single(node => node.itemId == "future").timing.Text, Is.EqualTo("—"));
            Assert.That(next.nodes.Where(node => node.itemId == "first").All(node => node.timing.state == FlowRunTimingState.Recorded), Is.True);

            snapshot.suite.serviceLifecycleId = "other-lifetime";
            snapshot.observedAtUtcMs = 12000;
            var unconfirmed = FlowManagementWindow.BuildRunSession(snapshot, next, _root);
            Assert.That(unconfirmed.nodes.First().timing.milliseconds, Is.EqualTo(5500));
            Assert.That(unconfirmed.nodes.First().timing.state, Is.EqualTo(FlowRunTimingState.Frozen));
            Assert.That(unconfirmed.nodes.Single(node => node.itemId == "second").timing.state, Is.EqualTo(FlowRunTimingState.Frozen));
        }

        [Test]
        public void BatchProjectionContinuesThroughReportAndFreezesOnlyItsMatchingHistory()
        {
            var snapshot = Batch(Item("first", false));
            var batch = snapshot.sourceBatch;
            snapshot.sourceBatch = null;
            snapshot.requestPending = true;
            snapshot.observedAtUtcMs = 3000;
            Assert.That(FlowManagementWindow.ProjectBatchTiming(snapshot, null, 1000, null).FooterText, Is.EqualTo("批次 00:02"));

            snapshot.sourceBatch = batch;
            snapshot.requestPending = false;
            batch.startedAtUtcMs = 1000;
            batch.finishedAtUtcMs = 4000;
            batch.terminal = true;
            batch.status = "Succeeded";
            batch.reportOutcome = "Pending";
            snapshot.observedAtUtcMs = 6500;
            var reporting = FlowManagementWindow.ProjectBatchTiming(snapshot, null, 0, null);
            Assert.That(reporting.FooterText, Is.EqualTo("批次 00:05"));
            Assert.That(reporting.Stage, Is.EqualTo("报告收尾中"));

            var retained = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
            var missing = new FlowExecutionService.CurrentSnapshot {
                error = "fixture unavailable", observedAtUtcMs = 9000, sourceBatch = batch,
                flowReset = new FlowResetSnapshot { serviceLifecycleId = batch.serviceLifecycleId }
            };
            retained = FlowManagementWindow.BuildRunSession(missing, retained, _root);
            var frozen = FlowManagementWindow.ProjectBatchTiming(missing, retained, 0, null);
            Assert.That(frozen.timing.state, Is.EqualTo(FlowRunTimingState.Frozen));
            Assert.That(frozen.FooterText, Is.EqualTo(reporting.FooterText));
            batch.reportOutcome = "Unverified";
            batch.reportFinalizedAtUtcMs = 8000;
            snapshot.busy = false;
            Assert.That(FlowManagementWindow.ProjectBatchTiming(snapshot, retained, 0, null).FooterText, Is.EqualTo("耗时 00:07"));
            batch.reportFinalizedAtUtcMs = 0;
            Assert.That(FlowManagementWindow.ProjectBatchTiming(snapshot, retained, 0, null).FooterText, Is.EqualTo("耗时 —"));
            snapshot.run = new FlowStepRun { serviceLifecycleId = "life", operationId = "next", runId = "standalone" };
            snapshot.busy = true;
            Assert.That(FlowManagementWindow.ProjectBatchTiming(snapshot, retained, 0, null).ShowInFooter, Is.False);
        }

        [Test]
        public void DynamicSourcesReplaceUnknownPlaceholderOnlyAfterActualExpansion()
        {
            var snapshot = Batch(Item("dynamic", true, dynamic: true));
            snapshot.sourceBatch.items[0].status = "Preparing";
            var waiting = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
            Assert.That(waiting.nodes.Single(row => !row.group).pendingExpansion, Is.True);
            Activate(snapshot, 0, count: 3);
            var expanded = FlowManagementWindow.BuildRunSession(snapshot, waiting, _root);
            Assert.That(expanded.nodes.Count(row => !row.group), Is.EqualTo(3));
            Assert.That(expanded.nodes.All(row => !row.pendingExpansion), Is.True);
            Assert.That(expanded.nodes.Where(row => !row.group).Select(row => row.caseInstanceId).Distinct().Count(), Is.EqualTo(3));
        }

        [Test]
        public void TerminalBatchCannotClaimAnUnrelatedStandaloneSuite()
        {
            var snapshot = Batch(Item("first", false)); Activate(snapshot, 0, true);
            snapshot.sourceBatch.terminal = true;
            string batch = FlowManagementWindow.RunSessionKey(snapshot);
            snapshot.suite.operationId = "new-operation"; snapshot.suite.suiteRunId = "new-suite";
            Assert.That(FlowManagementWindow.RunSessionKey(snapshot), Is.Not.EqualTo(batch).And.Contain("new-suite"));
            snapshot.suite = null; snapshot.run = new FlowStepRun { runId = "raw-run", operationId = "new-operation" };
            Assert.That(FlowManagementWindow.RunSessionKey(snapshot), Is.Not.EqualTo(batch).And.Contain("raw-run"));
        }

        [TestCase("Canceled")]
        [TestCase("Skipped")]
        public void SuiteSummaryKeepsCanceledAndSkippedOutcomes(string status)
        {
            var snapshot = Batch(Item("first", true), Item("second", true));
            snapshot.sourceBatch.items[0].status = status == "Canceled" ? "Succeeded" : "Skipped";
            snapshot.sourceBatch.items[1].status = status;
            var session = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
            Assert.That(session.nodes.First(row => row.group).status, Is.EqualTo(status));
        }

        [Test]
        public void SuiteContextCollectsFinishedResultsAcrossInternalSuiteBoundaries()
        {
            var snapshot = Batch(Item("first", true), Item("second", true));
            Activate(snapshot, 0, true); Accept(snapshot);
            Activate(snapshot, 1, true); Accept(snapshot);
            var context = _window.CreateRunListContext(_window.RunListSession.nodes.First(row => row.group));
            Assert.That(context.resultJson, Does.Contain("0/run/0").And.Contain("1/run/0").And.Contain("sessionKey"));
        }

        [Test]
        public void ManualBrowsingSurvivesInternalTransitionsAndReturningDoesNotEnableFollow()
        {
            var snapshot = Batch(Item("first", true), Item("second", true)); Activate(snapshot, 0);
            Accept(snapshot);
            Assert.That(_window.CurrentRunnerPane, Is.EqualTo(FlowManagementWindow.RunnerPane.Run));
            Assert.That(_window.FollowingRun, Is.True);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            _window.InspectCatalogItem("Assets/other.flow.json", "other");
            Activate(snapshot, 1); Accept(snapshot);
            Assert.That(_window.CurrentRunnerPane, Is.EqualTo(FlowManagementWindow.RunnerPane.Catalog));
            Assert.That(_window.InspectedCatalogKey, Is.EqualTo("Assets/other.flow.json"));
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Run);
            Assert.That(_window.FollowingRun, Is.False);
            _window.LocateCurrentRun();
            Assert.That(_window.InspectedRunId, Is.EqualTo("1/run/0"));
            Assert.That(_window.FollowingRun, Is.False);
            _window.SetRunFollow(true);
            Assert.That(_window.FollowingRun, Is.True);
            var next = Batch(Item("next", false)); next.sourceBatch.batchId = "new-batch"; Activate(next, 0);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog); Accept(next);
            Assert.That(_window.CurrentRunnerPane, Is.EqualTo(FlowManagementWindow.RunnerPane.Run));
            Assert.That(_window.FollowingRun, Is.True);
        }

        [Test]
        public void ClearedTerminalRecordIsNotReconstructedUntilAnotherAcceptedIdentity()
        {
            var snapshot = Batch(Item("first", false)); snapshot.sourceBatch.terminal = true;
            var marker = new FlowRunListSession { key = FlowManagementWindow.RunSessionKey(snapshot), cleared = true };
            Assert.That(FlowManagementWindow.BuildRunSession(snapshot, marker, _root), Is.SameAs(marker));
            snapshot.sourceBatch.batchId = "new";
            Assert.That(FlowManagementWindow.BuildRunSession(snapshot, marker, _root).cleared, Is.False);
        }

        [Test]
        public void ManualBrowsingDoesNotRetargetCancellationAndStaleControlsCannotCancelSuccessors()
        {
            var snapshot = Batch(Item("first", false)); Activate(snapshot, 0); Accept(snapshot);
            var canceled = new List<string>();
            _window.SubmitCancel = (suite, operation) => { canceled.Add(suite + ":" + operation); return "queued"; };
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            _window.InspectCatalogItem("Assets/other.flow.json");
            _window.CancelExecution(snapshot);
            Assert.That(canceled, Is.EqualTo(new[] { "suite-0:batch-op/first" }));
            var successor = Batch(Item("next", false)); Activate(successor, 0);
            successor.suite.suiteRunId = "successor"; successor.suite.operationId = "new-operation";
            _window.ReadCurrent = () => successor;
            _window.CancelExecution(snapshot);
            Assert.That(canceled, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task CacheRoundTripPreservesInventoryAndIndependentViewingIntent()
        {
            try
            {
                var cache = new FlowRunSessionCache(_root);
                var snapshot = Batch(Item("first", true)); Activate(snapshot, 0, true);
                snapshot.suite.caseRuns[0].expectedFailureMatched = true;
                snapshot.suite.caseRuns[0].status = "SucceededWithWarnings";
                snapshot.suite.caseRuns[0].originalStatus = "Failed";
                var value = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
                value.view = new FlowRunListView { pane = 0, follow = false, failuresOnly = true, search = "管理员", selectedKey = value.nodes.Last().key,
                    expandedKeys = new[] { value.nodes[0].key }, scrollY = 42 };
                await cache.SaveAsync(value);
                var restored = await cache.LoadAsync(CancellationToken.None);
                Assert.That(restored.nodes.Select(row => row.key), Is.EqualTo(value.nodes.Select(row => row.key)));
                Assert.That(restored.records.Single().Result.runId, Is.EqualTo("0/run/0"));
                Assert.That(restored.nodes.Last().expectedFailureMatched, Is.True);
                Assert.That(restored.nodes.Last().timing.Text, Is.EqualTo("00:01"));
                Assert.That(restored.records.Single().Result.originalStatus, Is.EqualTo("Failed"));
                Assert.That(restored.view.follow, Is.False);
                Assert.That(restored.view.failuresOnly, Is.True);
                Assert.That(restored.view.search, Is.EqualTo("管理员"));
                Assert.That(restored.view.selectedKey, Is.EqualTo(value.view.selectedKey));
                Assert.That(restored.view.expandedKeys, Is.EqualTo(value.view.expandedKeys));
                Assert.That(restored.view.scrollY, Is.EqualTo(42));
                await cache.ClearAsync();
                Assert.That(await cache.LoadAsync(CancellationToken.None), Is.Null);
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cache cancellation: " + error); }
        }

        [TestCase("duplicate")]
        [TestCase("record")]
        [TestCase("root")]
        [TestCase("parent")]
        [TestCase("request-root")]
        public async Task InvalidCacheIsRejectedWithoutChangingExecution(string fault)
        {
            var originalPane = _window.CurrentRunnerPane;
            var originalSnapshot = _window.Latest;
            var cache = new FlowRunSessionCache(_root);
            var value = FlowManagementWindow.BuildRunSession(Batch(Item("first", false)), null, _root);
            if (fault == "duplicate") value.nodes = new[] { value.nodes[0], value.nodes[0] };
            if (fault == "record") value.records = new[] { new FlowLastRunRecord() };
            if (fault == "root") value.projectRoot = _root + "-other";
            if (fault == "parent") value.nodes[0].parent = "missing";
            if (fault == "request-root")
            {
                var snapshot = Batch(Item("first", false)); Activate(snapshot, 0, true);
                value = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
                value.records.Single().request = new FlowManagementWindow.HistoryRequest { projectRoot = _root + "-other" };
            }
            await cache.SaveAsync(value);
            Exception failure = null;
            try { await cache.LoadAsync(CancellationToken.None); }
            catch (InvalidDataException error) { failure = error; }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cache cancellation: " + error); }
            Assert.That(failure, Is.Not.Null);
            Assert.That(_window.CurrentRunnerPane, Is.EqualTo(originalPane));
            Assert.That(_window.Latest, Is.SameAs(originalSnapshot));
        }

        private readonly Dictionary<string, (string text, Rect rect)> _painted = new();
        private double _filterDeadline;
        private void OpenFilterView(FlowExecutionService.CurrentSnapshot snapshot)
        {
            Accept(snapshot);
            _window.ObserveGui = (key, text, rect) => { if (key != null) _painted[key] = (text, rect); };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 680, 570);
            _filterDeadline = EditorApplication.timeSinceStartup + 20;
        }
        private IEnumerator PaintRunTree()
        {
            _painted.Clear(); _window.Repaint();
            while (!_painted.ContainsKey("运行清单树") && EditorApplication.timeSinceStartup < _filterDeadline) yield return null;
            Assert.That(_painted.ContainsKey("运行清单树"), Is.True, "Expected a complete native run-list repaint.");
        }
        private void ClickFailureFilter()
        {
            var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(_painted["仅失败"].rect.center);
            _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, clickCount = 1, mousePosition = point });
            _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, clickCount = 1, mousePosition = point });
        }
        private void ClickPainted(string key)
        {
            var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(_painted[key].rect.center);
            _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, clickCount = 1, mousePosition = point });
            _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, clickCount = 1, mousePosition = point });
        }
        private FlowRunListNode ItemNode(string itemId) => _window.RunListSession.nodes.Single(node => node.itemId == itemId);
        private void AssertListed(params string[] keys)
        {
            const string prefix = "run-list-row:";
            Assert.That(_painted.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Select(key => key.Substring(prefix.Length)),
                Is.EquivalentTo(keys));
        }

        [UnityTest]
        public IEnumerator RuntimeClocksShareSamplesAndLeaveSpaceForStatusControls()
        {
            var snapshot = Batch(Item("current", true), Item("future", false));
            Activate(snapshot, 0);
            snapshot.sourceBatch.startedAtUtcMs = 1000;
            snapshot.suite.startedAtUtcMs = 2000;
            snapshot.suite.caseRuns[0].startedAtUtcMs = 3000;
            snapshot.observedAtUtcMs = 5000;
            OpenFilterView(snapshot);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Run);
            _window.LocateCurrentRun();
            string row = ItemNode("current").key;
            string suite = ItemNode("current").parent;
            yield return PaintRunTree();
            _window.SelectRunListNode(ItemNode("future").key);
            yield return PaintRunTree();

            Assert.That(_painted["批次进度"].text, Is.EqualTo("0/2"));
            Assert.That(_painted["批次计数"].text, Does.Contain("成功 0").And.Contain("失败 0"));
            string paintedKeys = string.Join(",", _painted.Keys);
            Assert.That(_painted.ContainsKey("批次成功"), Is.True, paintedKeys);
            Assert.That(_painted.ContainsKey("批次失败"), Is.True, paintedKeys);
            Assert.That(_painted.ContainsKey("批次跳过"), Is.True, paintedKeys);
            Assert.That(_painted["批次成功"].text, Is.EqualTo("0"));
            Assert.That(_painted["批次失败"].text, Is.EqualTo("0"));
            Assert.That(_painted["批次跳过"].text, Is.EqualTo("0"));
            Assert.That(_painted["批次阶段"].text, Is.EqualTo("进行中"));
            Assert.That(_painted["批次当前项"].text, Is.EqualTo("1/2 · current"));
            Assert.That(_painted["批次进度文本"].text, Is.EqualTo("测试项 1/2"));
            Assert.That(_painted["全局更多"].rect.xMax, Is.LessThan(_painted["全局工具栏"].rect.width * .7f),
                "刷新和更多留在左侧动作组，右侧空间用于批次进度。");
            Assert.That(_painted["批次进度"].rect.xMin, Is.GreaterThanOrEqualTo(_painted["全局更多"].rect.xMax));
            Assert.That(_painted["批次状态区"].rect.xMax, Is.GreaterThan(_painted["全局工具栏"].rect.width * .8f),
                "批次进度组右对齐。");
            Assert.That(_painted["批次进度条"].rect.width, Is.GreaterThanOrEqualTo(80),
                "进度条保持可读宽度：" + _painted["批次进度条"].rect.width + " / " + _painted["全局工具栏"].rect.width);
            Assert.That(_painted["批次进度条"].rect.height,
                Is.GreaterThanOrEqualTo(_painted["全局工具栏"].rect.height - 4), "进度条填满工具栏高度。");
            Assert.That(_painted["批次进度条"].rect.yMin, Is.GreaterThanOrEqualTo(_painted["全局工具栏"].rect.yMin));
            Assert.That(_painted["批次进度条"].rect.yMax, Is.LessThanOrEqualTo(_painted["全局工具栏"].rect.yMax));
            Assert.That(_painted["底栏批次概览"].text, Does.Contain("批次 00:04").And.Contain("进行中").And.Contain("回执 1 项待确认"));
            Assert.That(_painted.ContainsKey("批次总耗时"), Is.False, "Batch details stay collapsed until explicitly opened.");
            Assert.That(_painted["run-list-elapsed:" + suite].text, Is.EqualTo("耗时 00:03"));
            Assert.That(_painted["run-list-elapsed:" + row].text, Is.EqualTo("耗时 00:02"));
            Assert.That(_painted["run-list-elapsed:" + ItemNode("future").key].text, Is.EqualTo("耗时 —"));
            var stop = _painted["停止按钮"].rect;
            var footer = _painted["底栏批次概览"].rect;
            Assert.That(_painted["当前运行"].rect.xMax, Is.LessThan(footer.x));
            Assert.That(footer.xMax, Is.LessThan(_painted["运行详情入口"].rect.x));
            Assert.That(_painted["运行详情入口"].rect.xMax, Is.LessThan(_painted["诊断中心入口"].rect.x));

            int samples = 0;
            _window.ReadCurrent = () => { samples++; return _snapshot; };
            double sampleAt = EditorApplication.timeSinceStartup;
            _window.Refresh(sampleAt);
            snapshot.observedAtUtcMs = 6000;
            _window.RefreshIfDue(sampleAt + 0.99);
            Assert.That(samples, Is.EqualTo(1));
            _window.RefreshIfDue(sampleAt + 1);
            Assert.That(samples, Is.EqualTo(2));
            yield return PaintRunTree();
            Assert.That(_painted["底栏批次概览"].text, Does.Contain("批次 00:05"));
            Assert.That(_painted["run-list-elapsed:" + row].text, Is.EqualTo("耗时 00:03"));
            Assert.That(_painted["停止按钮"].rect, Is.EqualTo(stop));
            Assert.That(_painted["底栏批次概览"].rect.xMin, Is.EqualTo(footer.xMin).Within(1));
            Assert.That(_painted["底栏批次概览"].rect.width, Is.EqualTo(footer.width).Within(1));

            snapshot.sourceBatch.terminal = true;
            snapshot.sourceBatch.finishedAtUtcMs = 7000;
            snapshot.sourceBatch.reportOutcome = "Pending";
            snapshot.observedAtUtcMs = 8000;
            Accept(snapshot);
            yield return PaintRunTree();
            Assert.That(_painted["当前运行"].text, Does.Contain("正在写入并核验批次报告"));
            Assert.That(_painted["底栏批次概览"].text, Does.Contain("批次 00:07").And.Contain("报告收尾中").And.Contain("回执 1 项待确认"));
            Assert.That(_painted["批次阶段"].text, Is.EqualTo("报告收尾中"));
            Assert.That(_painted["批次当前项"].text, Is.Empty);
            Assert.That(_painted["批次进度文本"].text, Is.EqualTo("完成 0/2"));
            _window.ToggleBatchDetails();
            yield return PaintRunTree();
            Assert.That(_window.BatchDetailsOpen, Is.True);
            Assert.That(_painted["批次详情区"].text, Is.EqualTo("展开"));
            Assert.That(_painted["详情标题"].text, Is.EqualTo("详情"));
            Assert.That(_painted["批次总耗时"].text, Is.EqualTo("总耗时 00:07 · 报告收尾中"));
            Assert.That(_painted["批次汇总"].text, Does.Contain("报告收尾中"));
        }

        [UnityTest]
        public IEnumerator BatchDetailsShareTheRightPaneAndRestoreTheCaseDetail()
        {
            var snapshot = Batch(Item("current", true));
            Activate(snapshot, 0);
            snapshot.observedAtUtcMs = 5000;
            OpenFilterView(snapshot);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Run);
            _window.LocateCurrentRun();
            yield return PaintRunTree();

            string detailTitle = _painted["详情标题"].text;
            string runId = _window.InspectedRunId;
            Assert.That(runId, Is.Not.Empty);
            Assert.That(_painted.ContainsKey("查看内容"), Is.True);

            _window.ToggleBatchDetails();
            yield return PaintRunTree();
            Assert.That(_window.BatchDetailsOpen, Is.True);
            Assert.That(_painted["详情标题"].text, Is.EqualTo("详情"));
            Assert.That(_window.InspectedRunId, Is.EqualTo(runId));
            Assert.That(_painted.ContainsKey("查看内容"), Is.False, "The case-detail selector is replaced, not shown beside the batch.");
            Assert.That(_painted.ContainsKey("运行清单树"), Is.True, "Only the right pane changes; the run list remains.");
            Assert.That(_painted["工作区分割线"].rect.yMin, Is.EqualTo(_painted["全局工具栏"].rect.yMax).Within(1),
                "Batch details no longer reserve a full-width strip above the workspace.");

            ClickPainted("批次收起按钮");
            yield return PaintRunTree();
            Assert.That(_window.BatchDetailsOpen, Is.False);
            Assert.That(_painted["详情标题"].text, Is.EqualTo(detailTitle));
            Assert.That(_window.InspectedRunId, Is.EqualTo(runId));
            Assert.That(_painted.ContainsKey("查看内容"), Is.True);
        }

        [UnityTest]
        public IEnumerator BatchDetailsKeepThePreviousCaseUntilTheBatchChanges()
        {
            var snapshot = Batch(Item("first", true), Item("second", true));
            Activate(snapshot, 0);
            OpenFilterView(snapshot);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Run);
            _window.LocateCurrentRun();
            yield return PaintRunTree();
            string prior = _window.InspectedRunId;

            _window.ToggleBatchDetails();
            yield return PaintRunTree();
            Assert.That(_window.BatchDetailsOpen, Is.True);

            Activate(snapshot, 1);
            Accept(snapshot);
            yield return PaintRunTree();
            Assert.That(_window.BatchDetailsOpen, Is.True);
            Assert.That(_window.InspectedRunId, Is.EqualTo(prior),
                "Batch details suspend automatic retargeting of the hidden case detail.");

            _window.ToggleBatchDetails();
            yield return PaintRunTree();
            Assert.That(_window.BatchDetailsOpen, Is.False);
            Assert.That(_window.InspectedRunId, Is.EqualTo(prior),
                "Collapsing restores the detail that was visible before the batch opened.");

            _window.ToggleBatchDetails();
            yield return PaintRunTree();
            Assert.That(_window.BatchDetailsOpen, Is.True);
            _window.SelectRunListNode(_window.RunListSession.nodes.First(node => !node.group).key);
            yield return PaintRunTree();
            Assert.That(_window.BatchDetailsOpen, Is.False, "Selecting a run item leaves the batch view.");
            Assert.That(_painted["详情标题"].text, Does.Not.EqualTo("详情"));

            _window.ToggleBatchDetails();
            yield return PaintRunTree();
            Assert.That(_window.BatchDetailsOpen, Is.True);
            var next = Batch(Item("next", false));
            next.sourceBatch.batchId = "new-batch";
            Activate(next, 0);
            Accept(next);
            yield return PaintRunTree();
            Assert.That(_window.BatchDetailsOpen, Is.False, "A new batch must not keep the previous batch detail pinned.");
        }

        [UnityTest]
        public IEnumerator RunTreeKeepsDuplicateSubtitlesAndSearchesBySelectionId()
        {
            var snapshot = Batch(Item("one", true), Item("two", true), Item("other", true, "source:1"), Item("old", true, "source:1"));
            var second = snapshot.sourceBatch.items[1].display.entries[0];
            second.selectionId = "retry";
            var legacy = snapshot.sourceBatch.items[3].display.entries[0];
            legacy.selectionSubtitle = null; legacy.shortTitle = "登录"; legacy.title = "登录 · config/valid"; legacy.selectionId = "config/valid";
            OpenFilterView(snapshot);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Run);
            _window.SetRunListFilters("登录 ·", false);
            yield return PaintRunTree();
            string Label(string id) => _painted["run-list-row:" + ItemNode(id).key].text;
            Assert.That(Label("one"), Is.EqualTo("管理员 / 等待执行"));
            Assert.That(Label("two"), Is.EqualTo("管理员 / 等待执行"));
            Assert.That(Label("other"), Is.EqualTo("管理员 / 等待执行"));
            Assert.That(Label("old"), Is.EqualTo("config/valid / 等待执行"));
            _window.SetRunListFilters("retry", false);
            yield return PaintRunTree();
            AssertListed(ItemNode("two").parent, ItemNode("two").key);
            Assert.That(Label("two"), Is.EqualTo("管理员 / 等待执行"));
        }

        [UnityTest]
        public IEnumerator FailureFilterCombinesWithSearchAndKeepsOnlyRelevantGroups()
        {
            var snapshot = Batch(Item("bad", true), Item("warn", true), Item("timeout", true), Item("abort", false),
                Item("clean", true, "another"), Item("skipped", false), Item("expected", false), Item("canceled", false));
            var items = snapshot.sourceBatch.items;
            foreach (var item in items) item.display.entries[0].title = item.id;
            items[0].status = "Failed"; items[1].status = "SucceededWithWarnings"; items[2].status = "TimedOut";
            items[3].status = "Aborted"; items[4].status = "Succeeded"; items[5].status = "Skipped"; items[7].status = "Canceled";
            Activate(snapshot, 6, true);
            snapshot.suite.caseRuns[0].expectedFailureMatched = true;
            snapshot.suite.caseRuns[0].originalStatus = "Failed";
            OpenFilterView(snapshot); yield return PaintRunTree();
            Assert.That(_painted.ContainsKey("run-list-row:" + ItemNode("expected").key), Is.True);
            string inspected = _window.InspectedRunId;
            string group = ItemNode("bad").parent, bad = ItemNode("bad").key, timeout = ItemNode("timeout").key;
            ClickFailureFilter(); yield return PaintRunTree();
            Assert.That(_painted["仅失败"].text, Is.EqualTo("仅失败 3"));
            AssertListed(group, bad, timeout, ItemNode("abort").key);
            Assert.That(_window.InspectedRunId, Is.EqualTo(inspected), "Filtering must not select a different detail.");
            Assert.That(_window.FollowingRun, Is.False);
            _window.SetRunListFilters("登录套件", true); yield return PaintRunTree();
            AssertListed(group, bad, timeout); // A matching group must not reveal its successful siblings.
            _window.SetRunListFilters("TIMEOUT", true); yield return PaintRunTree();
            AssertListed(group, timeout);
            _window.SetRunListFilters("warn", true); yield return PaintRunTree();
            AssertListed(); Assert.That(_painted["失败筛选空状态"].text, Does.Contain("搜索"));
            ClickFailureFilter(); yield return PaintRunTree();
            AssertListed(group, ItemNode("warn").key); // Turning it off preserves the independent text search.
        }

        [UnityTest]
        public IEnumerator FailureFilterTracksLiveOutcomesAndClearsForLocateOrANewRun()
        {
            var snapshot = Batch(Item("first", false), Item("second", false), Item("current", false));
            Activate(snapshot, 2);
            OpenFilterView(snapshot); yield return PaintRunTree();
            ClickFailureFilter(); yield return PaintRunTree();
            AssertListed(); Assert.That(_painted["失败筛选空状态"].text, Does.Contain("暂无失败"));
            snapshot.sourceBatch.items[0].status = "Failed"; Accept(snapshot); yield return PaintRunTree();
            AssertListed(ItemNode("first").key);
            // Same tree keys and same failure count, but the effective outcomes have changed.
            snapshot.sourceBatch.items[0].status = "Succeeded"; snapshot.sourceBatch.items[1].status = "TimedOut";
            Accept(snapshot); yield return PaintRunTree();
            AssertListed(ItemNode("second").key);
            _window.LocateCurrentRun(); yield return PaintRunTree();
            AssertListed(ItemNode("first").key, ItemNode("second").key, ItemNode("current").key);
            Assert.That(_window.InspectedRunId, Is.EqualTo("2/run/0")); Assert.That(_window.FollowingRun, Is.False);
            ClickFailureFilter(); yield return PaintRunTree(); AssertListed(ItemNode("second").key);
            var next = Batch(Item("new", false)); next.sourceBatch.batchId = "new-batch"; Activate(next, 0);
            Accept(next); yield return PaintRunTree();
            AssertListed(ItemNode("new").key); Assert.That(_window.FollowingRun, Is.True);
        }

        [UnityTest]
        public IEnumerator NativeTreePreservesSuiteContextAndLocateSynchronizesSelectionAfterManualBrowsing()
        {
            var snapshot = Batch(Item("first", true), Item("second", true)); Activate(snapshot, 0);
            Accept(snapshot);
            var values = new Dictionary<string, string>(); var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (label, value, rect) => { if (label != null) { values[label] = value; rects[label] = rect; } };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 700);
            double deadline = EditorApplication.timeSinceStartup + 20;
            string key = _window.RunListSession.nodes.First(row => row.itemId == "first").key;
            while (!rects.ContainsKey("run-list-row:" + key) && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(values.ContainsKey("运行清单树"), Is.True);
            Assert.That(values["run-list-row:" + key], Does.Contain("管理员"));
            var opened = new List<FlowManagementWindow.NodeContext>(); _window.OpenNodeContext = opened.Add;
            var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(rects["run-list-row:" + key].center);
            _window.SendEvent(new Event { type = EventType.MouseDown, button = 1, mousePosition = point });
            _window.SendEvent(new Event { type = EventType.MouseUp, button = 1, mousePosition = point });
            Assert.That(opened, Has.Count.EqualTo(1));
            Assert.That(_window.FollowingRun, Is.False);
            Activate(snapshot, 1); Accept(snapshot);
            _window.LocateCurrentRun(); _window.Repaint();
            string currentKey = _window.RunListSession.nodes.First(row => row.itemId == "second").key;
            while ((!rects.ContainsKey("run-list-row:" + currentKey) || _window.InspectedRunId != "1/run/0")
                && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(_window.InspectedRunId, Is.EqualTo("1/run/0"));
            Assert.That(_window.FollowingRun, Is.False);
            // A second locate reuses the same rows; the native selection must still track it.
            _window.SelectRunListNode(key); _window.Repaint(); yield return null;
            _window.LocateCurrentRun(); _window.Repaint(); yield return null;
            var tree = typeof(FlowManagementWindow).GetField("_runTree", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(_window);
            var selection = (IList<int>)tree.GetType().GetMethod("GetSelection").Invoke(tree, null);
            Assert.That(selection.Count, Is.EqualTo(1));
            var ids = (Dictionary<string, int>)tree.GetType().GetField("_ids", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(tree);
            Assert.That(selection[0], Is.EqualTo(ids[currentKey]));
        }
    }
}
