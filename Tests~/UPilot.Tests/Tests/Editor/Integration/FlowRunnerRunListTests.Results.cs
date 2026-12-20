using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
    public sealed partial class FlowRunnerRunListTests
    {
        private static FlowExecutionService.CurrentSnapshot FinishedResults(string id) => new() {
            initialized = true, suite = new FlowStepSuiteRun { operationId = id, suiteRunId = id + "-suite", serviceLifecycleId = "life",
                terminal = true, status = "Failed", finishedAtUtcMs = 3200, caseRuns = new[] {
                    new FlowStepSuiteCaseResult { caseId = "map", displayName = "载入地图", rowId = "标准", status = "Succeeded",
                        caseInstanceId = "first", runId = "run-first", startedAtUtcMs = 1000, finishedAtUtcMs = 1700 },
                    new FlowStepSuiteCaseResult { caseId = "map", displayName = "载入地图", rowId = "空图", status = "TimedOut", detail = "超出时间",
                        caseInstanceId = "second", runId = "run-second", startedAtUtcMs = 1800, finishedAtUtcMs = 3000 }
                } } };

        [Test]
        public void ResultEligibilityRequiresTheLatestKnownIdleTerminalOwner()
        {
            var current = FinishedResults("one"); var session = FlowManagementWindow.BuildRunSession(current, null, _root);
            bool Eligible() => FlowManagementWindow.IsResultSession(current, session, null);
            Assert.That(Eligible(), Is.True);
            Assert.That(FlowManagementWindow.IsResultSession(current, session, session.key), Is.False);
            current.requestPending = true; Assert.That(Eligible(), Is.False); current.requestPending = false;
            current.busy = true; Assert.That(Eligible(), Is.False); current.busy = false;
            current.suite.terminal = false;
            foreach (string stage in new[] { "Preparing", "Paused", "Cleaning", "Finalizing" })
            { current.suite.stage = stage; Assert.That(Eligible(), Is.False, stage); }
            current = FinishedResults("another"); Assert.That(Eligible(), Is.False);
            current = new FlowExecutionService.CurrentSnapshot { initialized = true };
            Assert.That(Eligible(), Is.True, "A known idle window can restore its last recorded session.");
            current.error = "not observable"; Assert.That(Eligible(), Is.False); current.error = "";
            current.initialized = false; Assert.That(Eligible(), Is.False); current.initialized = true;
            session.cleared = true; Assert.That(Eligible(), Is.False);
            current = FinishedResults("older"); current.sourceBatch = new FlowSourceBatchCheckpoint { serviceLifecycleId = "life", operationId = "new",
                batchId = "prepare-only", terminal = true, startedAtUtcMs = 4500, finishedAtUtcMs = 4600, items = Array.Empty<FlowSourceBatchItem>() };
            var empty = FlowManagementWindow.BuildRunSession(current, session, _root);
            Assert.That(empty.key, Does.EndWith(":batch:prepare-only")); Assert.That(FlowRunnerResultOverview.Build(empty, CancellationToken.None), Is.Null);
            var raw = new FlowExecutionService.CurrentSnapshot { initialized = true, run = new FlowStepRun { runId = "direct", operationId = "raw", serviceLifecycleId = "life",
                terminal = true, status = "Canceled", startedAtUtcMs = 1000, finishedAtUtcMs = 3000 } };
            var rawResult = FlowRunnerResultOverview.Build(FlowManagementWindow.BuildRunSession(raw, null, _root), CancellationToken.None);
            Assert.That(rawResult.Rows.Single().Outcome, Is.EqualTo("已取消")); Assert.That(rawResult.Finished, Is.EqualTo(3000));
        }

        [Test]
        public async Task ResultCacheRoundTripPreservesOccurrencesAndDoesNotCountSourceFailuresAsCases()
        {
            var snapshot = Batch(Item("a", true), Item("prep", true)); Activate(snapshot, 0, true, 4);
            var cases = snapshot.suite.caseRuns;
            cases[0].originalStatus = "Failed"; cases[0].expectedFailureMatched = true;
            cases[1].rowId = "other"; cases[1].status = "TimedOut"; cases[1].detail = "two lines\nwith detail";
            cases[2].status = "NotRun"; cases[2].runId = ""; cases[2].startedAtUtcMs = cases[2].finishedAtUtcMs = 0;
            cases[3].status = "Canceled";
            var observed = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
            snapshot.suite = null; snapshot.busy = false; snapshot.sourceBatch.terminal = true; snapshot.sourceBatch.finishedAtUtcMs = 4900;
            snapshot.sourceBatch.items[1].status = "Failed"; snapshot.sourceBatch.items[1].detail = "准备失败";
            var session = FlowManagementWindow.BuildRunSession(snapshot, observed, _root);
            var cache = new FlowRunSessionCache(_root);
            try
            {
                await cache.SaveAsync(session); var restored = await cache.LoadAsync(CancellationToken.None);
                var result = FlowRunnerResultOverview.Build(restored, CancellationToken.None);
                Assert.That(result.Key, Is.EqualTo(session.key)); Assert.That(result.Finished, Is.EqualTo(4900));
                Assert.That(result.Rows.Select(row => row.Outcome), Is.EqualTo(new[] { "通过（符合预期）", "已超时", "未执行", "已取消", "失败" }));
                Assert.That(result.Rows[1].title, Is.Not.EqualTo(result.Rows[0].title)); Assert.That(result.Rows[1].Elapsed, Is.EqualTo("1 s"));
                Assert.That(result.Rows[1].detail, Does.Contain("with detail")); Assert.That(result.Rows[2].Elapsed, Is.EqualTo("—"));
                Assert.That(result.Failures.Where(r => !r.sourceOnly).Single(), Is.SameAs(result.Rows[1]));
                Assert.That(result.Rows.Last().sourceOnly, Is.True); Assert.That(result.Rows.Last().detail, Does.Contain("准备失败"));
                Assert.That(result.Summary, Does.Contain("已记录测试项 4").And.Contain("失败 1").And.Contain("来源说明 1"));
            }
            catch (OperationCanceledException) { Assert.Fail("The cache round-trip unexpectedly canceled."); }
        }

        [Test]
        public async Task ResultsReadUnobservedSuiteFromItsVerifiedRangeNotItsSourceStatus()
        {
            var snapshot = Batch(Item("a", true)); Activate(snapshot, 0, true, 2);
            var suite = snapshot.suite; suite.caseRuns[0].rowId = "first"; suite.caseRuns[1].rowId = "last";
            suite.caseRuns[1].status = "Failed"; suite.reportOutcome = "Written"; suite.status = "Failed";
            var item = snapshot.sourceBatch.items[0]; item.status = "Failed"; var path = Path.Combine(_root, "report-batch.jsonl");
            var bytes = Encoding.UTF8.GetBytes("{\"recordVersion\":1,\"recordId\":\"commit:suiteResult:\",\"recordType\":\"suiteResult\",\"executionCommit\":\"commit\",\"suiteRunId\":\"suite-0\",\"runId\":\"\",\"value\":" + JsonUtility.ToJson(suite) + "}\n");
            var prefix = Encoding.UTF8.GetBytes("{\"other\":true}\n");
            item.summary = new FlowReportArtifact { kind = "suiteSummary", referenceVersion = 1, recordType = "suiteResult", recordId = "commit:suiteResult:",
                executionCommit = "commit", runId = "", suiteRunId = "suite-0", path = path, offset = prefix.Length, bytes = bytes.Length, sha256 = FlowResultEvidence.Hash(bytes) };
            snapshot.suite = null; snapshot.sourceBatch.terminal = true; snapshot.busy = false;
            var session = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
            try
            {
                var result = await Task.Run(() => { Directory.CreateDirectory(_root); File.WriteAllBytes(path, prefix.Concat(bytes).ToArray()); return FlowRunnerResultOverview.Build(session, CancellationToken.None); });
                Assert.That(result.Rows.Select(r => r.status), Is.EqualTo(new[] { "Succeeded", "Failed" }));
                Assert.That(result.Failures.Single().title, Does.Contain("last")); Assert.That(result.Rows.Any(r => r.sourceOnly), Is.False);
                try { await Task.Run(() => FlowRunnerResultOverview.ReadSuite(_root, item, "other-operation/a", CancellationToken.None)); Assert.Fail("Foreign operation accepted."); }
                catch (InvalidDataException) { }
                item.summary.sha256 = new string('0', 64);
                try { await Task.Run(() => FlowRunnerResultOverview.ReadSuite(_root, item, "batch-op/a", CancellationToken.None)); Assert.Fail("Bad hash accepted."); }
                catch (InvalidDataException) { }
            }
            catch (OperationCanceledException) { Assert.Fail("The report read unexpectedly canceled."); }
        }

        [Test]
        public async Task LegacySourceSummaryRetainsProvableRowsWithoutInventingTheMissingOnes()
        {
            var snapshot = Batch(Item("legacy", true)); Activate(snapshot, 0, true, 2);
            var suite = snapshot.suite; suite.caseRuns[1].status = "";
            var bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(suite)); var path = Path.Combine(_root, "summary.json");
            var item = snapshot.sourceBatch.items[0]; item.summary = new FlowReportArtifact { kind = "suiteSummary", path = path,
                referenceVersion = 0, sha256 = FlowResultEvidence.Hash(bytes), bytes = bytes.Length };
            snapshot.suite = null; snapshot.busy = false; snapshot.sourceBatch.terminal = true;
            var session = FlowManagementWindow.BuildRunSession(snapshot, null, _root);
            try
            {
                var result = await Task.Run(() => { Directory.CreateDirectory(_root); File.WriteAllBytes(path, bytes); return FlowRunnerResultOverview.Build(session, CancellationToken.None); });
                Assert.That(result.Rows.Where(r => !r.sourceOnly).Single().status, Is.EqualTo("Succeeded"));
                Assert.That(result.Rows.Single(r => r.sourceOnly).detail, Does.Contain("不完整")); Assert.That(result.Failures, Is.Empty);
                Assert.That(result.Summary, Does.Contain("已记录测试项 1").And.Contain("来源说明 1"));
            }
            catch (OperationCanceledException) { Assert.Fail("The legacy result read unexpectedly canceled."); }
        }

        [Test]
        public async Task LateResultReadCannotReenableTheButtonForAnotherSubmission()
        {
            var began = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var deadline = Task.Delay(TimeSpan.FromSeconds(8)); Task pending = null; CancellationToken oldToken = default;
            _window.ReadResultOverview = async (session, token) => {
                oldToken = token; began.TrySetResult(true); await release.Task; // Deliberately return the old value even after cancellation.
                return FlowRunnerResultOverview.Build(session, CancellationToken.None);
            };
            try
            {
                var old = FinishedResults("late-read"); Accept(old); pending = _window.RefreshResultOverviewAsync(old);
                await Task.WhenAny(began.Task, deadline); Assert.That(began.Task.IsCompleted, Is.True); Assert.That(pending.IsCompleted, Is.False);
                var live = Batch(Item("next", false)); Accept(live);
                Assert.That(oldToken.IsCancellationRequested, Is.True); Assert.That(_window.CanViewResults(live), Is.False);
                release.TrySetResult(true); await Task.WhenAny(pending, deadline); Assert.That(pending.IsCompleted, Is.True); await pending;
                Assert.That(_window.CanViewResults(live), Is.False); Assert.That(_window.CanViewResults(old), Is.False);
            }
            catch (OperationCanceledException) { Assert.Fail("The presentation task unexpectedly escaped cancellation."); }
            finally
            {
                release.TrySetResult(true);
                if (pending != null) { await Task.WhenAny(pending, deadline); Assert.That(pending.IsCompleted, Is.True, "Result reader did not terminate."); }
            }
        }

        [UnityTest]
        public IEnumerator ResultButtonShowsOnlyTheRightPaneAndReturnsToProgressOnTheNextRun()
        {
            var current = FinishedResults("ui-finished"); Accept(current);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            _window.InspectCatalogItem("Assets/example.flow.json", preferDefinition: true);
            string selection = _window.InspectedCatalogKey; var rects = new Dictionary<string, Rect>();
            var values = new Dictionary<string, string>(); var rows = new List<string>();
            _window.ObserveGui = (label, value, rect) => { if (label == null) { rows.Clear(); rects.Clear(); values.Clear(); }
                else { rects[label] = rect; values[label] = value; if (label == "测试项结果") rows.Add(value); } };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 800, 520); double deadline = EditorApplication.timeSinceStartup + 15;
            IEnumerator Paint(Func<bool> predicate)
            {
                rects.Clear(); _window.Repaint();
                while ((!rects.ContainsKey("底部状态栏") || !predicate()) && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(rects.ContainsKey("底部状态栏") && predicate(), Is.True, "Expected a complete matching repaint: " + string.Join(",", values));
            }
            void Click(string key)
            {
                var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(rects[key].center);
                foreach (var type in new[] { EventType.MouseDown, EventType.MouseUp })
                    _window.SendEvent(new Event { type = type, button = 0, clickCount = 1, mousePosition = point });
            }
            yield return Paint(() => values["查看结果"] == "True" && values["结果入口标签"] == "结果"); Click("查看结果");
            yield return Paint(() => rows.Count == 2 && values["详情标题"] == "结果");
            Assert.That(values.ContainsKey("结果汇总"), Is.True);
            Assert.That(values["结果时间"], Does.Contain("耗时").And.Contain("开始").And.Contain("结束"));
            Assert.That(_window.CurrentRunnerPane, Is.EqualTo(FlowManagementWindow.RunnerPane.Catalog)); Assert.That(_window.InspectedCatalogKey, Is.EqualTo(selection));
            Click("结果仅失败"); yield return Paint(() => rows.Count == 1); Assert.That(rows[0], Does.Contain("空图").And.Contain("超时"));
            var next = Batch(Item("new", false)); Accept(next);
            yield return Paint(() => values["查看结果"] == "True" && values["结果入口标签"] == "详情"
                && values["详情标题"] == "运行详情" && !values.ContainsKey("结果汇总"));
            Click("查看结果"); yield return Paint(() => values["详情标题"] == "详情" && rows.Count == 0 && !values.ContainsKey("结果汇总"));
            Assert.That(_window.CurrentRunnerPane, Is.EqualTo(FlowManagementWindow.RunnerPane.Run));
        }
    }
}
