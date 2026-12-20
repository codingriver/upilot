using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowRunnerProgressTests
    {
        [TestCase("Failed", "Succeeded")]
        [TestCase("TimedOut", "Succeeded")]
        [TestCase("Failed", "SucceededWithWarnings")]
        public void ExpectedResultPresentationKeepsOriginalOutcomeAndCountsAsPassed(string original, string status)
        {
            var row = new FlowStepSuiteCaseResult { status = status, originalStatus = original,
                businessOutcome = original, expectedFailureMatched = true, finishedAtUtcMs = 1 };
            Assert.That(FlowManagementWindow.CaseOutcomeText(row), Is.EqualTo("通过（符合预期）"));
            var progress = FlowManagementWindow.SummarizeCatalogProgress(1, new[] { row });
            Assert.That(progress.Passed, Is.EqualTo(1));
            Assert.That(progress.Failed, Is.Zero);
            Assert.That(progress.Tooltip, Does.Contain("符合预期 1"));
            Assert.That(row.originalStatus, Is.EqualTo(original));
            row.expectedFailureMatched = false;
            Assert.That(FlowManagementWindow.CaseOutcomeText(row), Is.EqualTo(status == "SucceededWithWarnings" ? "通过（有警告）" : "通过"));
        }

        private FlowManagementWindow _window;
        [SetUp] public void SetUp()
        {
            _window = ScriptableObject.CreateInstance<FlowManagementWindow>();
            _window.RestoreCatalogOnOpen = false;
            _window.CatalogCache = new FlowSourceCatalogCache(Path.Combine(Path.GetTempPath(), "upilot-progress-" + Guid.NewGuid().ToString("N")));
            _window.WriteSourceCache = _ => Task.CompletedTask;
            _window.ReadScanOptions = () => new UPilotFlowRunnerConfig();
        }
        [TearDown] public void TearDown() => EditorWindowTestCleanup.Close(_window);

        private static FlowAction Action(string id) => new(id, "step." + id, "type", "revision", "{}", "json", "{}", "{}", 1000, 1000, 10, false);
        private static FlowCase Definition(FlowNode normal = null, FlowNode final = null) => new("case", "{}", "{}",
            normal ?? new FlowSequence("normal", new[] { Action("one"), Action("two") }, 1000), final ?? Action("finally"), 10000);
        private static FlowSourceCatalogFile File(string path = "Assets/progress.flow.json") => FlowExecutionService.PresentationFile(path,
            FlowExecutionService.DescribeFlowSourcePreview("{\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":[{\"stepId\":\"one\"},{\"stepId\":\"two\"}],"
                + "\"finally\":[{\"stepId\":\"finally\"}]}],\"selection\":[{\"caseId\":\"case\",\"selectionId\":\"a\"},{\"caseId\":\"case\",\"selectionId\":\"b\"}]}", false, default));

        private static FlowExecutionService.CurrentSnapshot Snapshot(string path, FlowCase definition = null)
        {
            var plan = new FlowPlan("progress", new[] { definition ?? Definition() },
                new FlowSuite(new[] { new FlowCaseSelection("a", "case", "{}", 1000), new FlowCaseSelection("b", "case", "{}", 1000) }),
                "{}", "{}", "{\"selection[0]\":{\"sourcePath\":\"" + path + "\"},\"selection[1]\":{\"sourcePath\":\"" + path + "\"}}",
                10000, 10000, "{}", "hash");
            return new FlowExecutionService.CurrentSnapshot {
                initialized = true, busy = true, acceptedPlan = plan,
                suite = new FlowStepSuiteRun { suiteRunId = "suite", operationId = "op", planHash = "hash", serviceLifecycleId = "life",
                    caseRuns = new[] {
                        new FlowStepSuiteCaseResult { caseId = "case", rowId = "a", runId = "first", status = "Succeeded", startedAtUtcMs = 1, finishedAtUtcMs = 2 },
                        new FlowStepSuiteCaseResult { caseId = "case", rowId = "b", runId = "second", status = "Running", startedAtUtcMs = 3 }
                    }, cursor = 1 },
                run = new FlowStepRun { runId = "second", operationId = "op", serviceLifecycleId = "life", status = "Running", steps = new List<FlowStepRecord> {
                    new() { instanceId = "one", stage = "Completed", outcome = FlowStepStatus.Succeeded, startedAtUtcMs = 3, finishedAtUtcMs = 4 },
                    new() { instanceId = "two", stage = "Cleaning", outcome = FlowStepStatus.Succeeded, startedAtUtcMs = 5 }
                } },
                occurrences = new[] { new FlowOccurrenceSnapshot("one", "one", 0), new FlowOccurrenceSnapshot("two", "two", 1) }
            };
        }

        [Test]
        public void GroupCountsIncludeCollapsedChildrenAndMatchOnlyTheOriginalSource()
        {
            var file = File(); var tree = FlowManagementWindow.BuildCatalogTree(file, FlowManagementWindow.CatalogViewMode.Suites); var snapshot = Snapshot(file.sourcePath);
            var progress = _window.CatalogNodeProgress(file, tree, snapshot);
            Assert.That(progress.CatalogTotal, Is.EqualTo(2));
            Assert.That(progress.CountText, Is.EqualTo("2 个执行项 · 实例 1/2"));
            Assert.That(progress.Icon, Is.EqualTo(FlowManagementWindow.ProgressIcon.Running));
            Assert.That(progress.Passed, Is.EqualTo(1));
            var running = _window.CatalogNodeProgress(file, tree.Children.Last(), snapshot);
            Assert.That(running.CountText, Is.EqualTo("1 个实例 · 实例 0/1"));
            Assert.That(running.Icon, Is.EqualTo(FlowManagementWindow.ProgressIcon.Running));
            var leaf = _window.CatalogNodeProgress(file, tree.Children.First(item => !item.DefaultCase), snapshot);
            Assert.That(leaf.CountText, Is.EqualTo("1 个实例 · 实例 1/1"));
            Assert.That(leaf.Icon, Is.EqualTo(FlowManagementWindow.ProgressIcon.Passed));
            var defaults = _window.CatalogNodeProgress(file, FlowManagementWindow.BuildCatalogTree(file).Children[0], snapshot);
            Assert.That(defaults.Icon, Is.EqualTo(FlowManagementWindow.ProgressIcon.NotRun));
            Assert.That(defaults.Total, Is.Zero, "Default Case rows cannot aggregate their Suite configurations.");
            var other = File("Assets/other.flow.json");
            Assert.That(_window.CatalogNodeProgress(other, FlowManagementWindow.BuildCatalogTree(other), snapshot).Completed, Is.Zero);
            snapshot.suite.planHash = "mismatch";
            Assert.That(_window.CatalogNodeProgress(file, tree, snapshot).Scope, Is.EqualTo("暂无运行记录"));
        }

        [Test]
        public void PartialRunShowsItsOwnDenominatorAndTheFullCatalogCount()
        {
            var p = FlowManagementWindow.SummarizeCatalogProgress(10, new[] {
                new FlowStepSuiteCaseResult { status = "Succeeded", finishedAtUtcMs = 2 },
                new FlowStepSuiteCaseResult { status = "Running" }
            });
            Assert.That(p.CountText, Is.EqualTo("10 个用例 · 实例 1/2"));
            Assert.That(p.Tooltip, Does.Contain("用例定义数：10").And.Contain("本次运行：实例已完成 1/2"));
        }

        [TestCase("Failed", "Failed")]
        [TestCase("TimedOut", "Failed")]
        [TestCase("Aborted", "Failed")]
        [TestCase("Canceled", "Canceled")]
        [TestCase("Skipped", "Skipped")]
        [TestCase("SucceededWithWarnings", "Warning")]
        public void FinishedDoesNotImplyPassed(string status, string expected)
        {
            var p = FlowManagementWindow.SummarizeCatalogProgress(1, new[] { new FlowStepSuiteCaseResult { status = status, finishedAtUtcMs = 1 } });
            Assert.That(p.Completed, Is.EqualTo(1)); Assert.That(p.Icon.ToString(), Is.EqualTo(expected));
            Assert.That(p.CountText, Is.EqualTo("1 个用例 · 实例 1/1"));
            if (status != "SucceededWithWarnings") Assert.That(p.Passed, Is.Zero);
        }

        [Test]
        public void UngeneratedSourcesRemainUnknownWithoutInvokingFactoriesAndEmptyGroupsRemainZero()
        {
            var file = new FlowSourceCatalogFile { sourcePath = "csharp:Type/Build", pending = true,
                csharpSource = new FlowCSharpPlanSource { displayName = "Code" } };
            var p = _window.CatalogNodeProgress(file, FlowManagementWindow.BuildCatalogTree(file), null);
            Assert.That(p.CatalogTotal, Is.Null); Assert.That(p.CountText, Is.EqualTo("待生成"));
            file = File(); file.preview.conciseYaml = true; file.selection = Array.Empty<FlowSourceSelectionStatus>();
            p = _window.CatalogNodeProgress(file, FlowManagementWindow.BuildCatalogTree(file), null);
            Assert.That(p.CatalogTotal, Is.EqualTo(1));
            file.preview.conciseYaml = false;
            p = _window.CatalogNodeProgress(file, FlowManagementWindow.BuildCatalogTree(file), null);
            Assert.That(p.CatalogTotal, Is.EqualTo(1), "A definition without Selection remains a visible definition.");
            file.preview = FlowExecutionService.DescribeFlowSourcePreview("{\"caseDefinitions\":[]}", false, default);
            p = _window.CatalogNodeProgress(file, FlowManagementWindow.BuildCatalogTree(file), null);
            Assert.That(p.CatalogTotal, Is.Zero); Assert.That(p.Icon, Is.EqualTo(FlowManagementWindow.ProgressIcon.NotRun));
        }

        [TestCase("")]
        [TestCase(",\"data\":{\"from_csv\":\"missing.csv\"}")]
        [TestCase(",\"data\":{\"from_json\":\"missing.json\"}")]
        [TestCase(",\"data\":{\"rows\":[{},{}]}")]
        public void ConciseYamlCountsTheDefinitionWithoutExpandingData(string data)
        {
            var file = FlowExecutionService.PresentationFile("Assets/one.flow.yaml",
                FlowExecutionService.DescribeFlowSourcePreview("{\"name\":\"login\",\"steps\":[]" + data + "}", true, default));
            var p = _window.CatalogNodeProgress(file, FlowManagementWindow.BuildCatalogTree(file), null);
            Assert.That(p.CatalogTotal, Is.EqualTo(1));
            Assert.That(p.CountText, Is.EqualTo("1 个用例"));
            Assert.That(file.selection, Is.Empty);
            Assert.That(file.validation, Is.Null);
        }

        [Test]
        public void MalformedDefinitionsRemainCountedButMissingReferencePlaceholdersDoNot()
        {
            var file = FlowExecutionService.PresentationFile("Assets/invalid.flow.json",
                FlowExecutionService.DescribeFlowSourcePreview("{\"caseDefinitions\":[{}, {\"caseId\":\"dup\"},{\"caseId\":\"dup\"}],"
                    + "\"selection\":[{\"caseId\":\"missing\",\"selectionId\":\"s\"}]}", false, default));
            var tree = FlowManagementWindow.BuildCatalogTree(file);
            Assert.That(tree.Children, Has.Length.EqualTo(3), "Invalid author rows and the missing reference remain visible.");
            Assert.That(_window.CatalogNodeProgress(file, tree, null).CatalogTotal, Is.EqualTo(3));
            foreach (var node in tree.Children.Where(item => item.DefaultCase))
                Assert.That(_window.CatalogNodeProgress(file, node, null).CatalogTotal, Is.EqualTo(1));
            Assert.That(_window.CatalogNodeProgress(file, FlowManagementWindow.BuildCatalogTree(file, FlowManagementWindow.CatalogViewMode.Suites).Children.Single(), null).CatalogTotal, Is.Zero);
            Assert.That(FlowManagementWindow.BuildCatalogTree(file, FlowManagementWindow.CatalogViewMode.Suites).Children.Single().Title, Does.Contain("缺少用例定义"));
        }

        [Test]
        public void SyntaxFailureIsUnknownAndRuntimeRowsNeverBecomeDefinitions()
        {
            var file = File();
            file.preview = new FlowSourcePreview { diagnostics = new[] { new FlowSourceDiagnostic { severity = "error" } } };
            var p = _window.CatalogNodeProgress(file, FlowManagementWindow.BuildCatalogTree(file), Snapshot(file.sourcePath));
            Assert.That(p.CatalogTotal, Is.Null);
            Assert.That(p.CountText, Is.EqualTo("数量未知"));
            file.preview = null; file.csharpSource = new FlowCSharpPlanSource { displayName = "Code" }; file.pending = true;
            p = _window.CatalogNodeProgress(file, FlowManagementWindow.BuildCatalogTree(file), Snapshot(file.sourcePath));
            Assert.That(p.CatalogTotal, Is.Null);
            Assert.That(p.CountText, Does.StartWith("待生成"));
        }

        [Test]
        public void HistoryDenominatorCountsRecordedInstancesInsteadOfDefinitions()
        {
            var p = FlowManagementWindow.SummarizeCatalogProgress(10, new[] {
                new FlowStepSuiteCaseResult { status = "Succeeded", finishedAtUtcMs = 1 },
                new FlowStepSuiteCaseResult { status = "Succeeded", finishedAtUtcMs = 2 }
            }, "上次记录");
            Assert.That(p.Total, Is.EqualTo(2));
            Assert.That(p.CountText, Is.EqualTo("10 个用例 · 上次实例 2/2"));
        }

        [Test]
        public void FooterSeparatesFileDefinitionsFromCSharpEntries()
        {
            var json = Enumerable.Range(0, 8).Select(i => File("Assets/" + i + ".flow.json")).ToArray();
            json[0].preview = FlowExecutionService.DescribeFlowSourcePreview("{\"caseDefinitions\":[{},{}]}", false, default);
            var yaml = Enumerable.Range(0, 10).Select(i => FlowExecutionService.PresentationFile("Assets/" + i + ".flow.yaml",
                FlowExecutionService.DescribeFlowSourcePreview("{\"steps\":[],\"data\":{\"from_json\":\"missing.json\"}}", true, default)));
            var code = Enumerable.Range(0, 8).Select(i => new FlowSourceCatalogFile { sourcePath = "csharp:" + i,
                csharpSource = new FlowCSharpPlanSource(), pending = true });
            Assert.That(FlowManagementWindow.CatalogSummary(json.Concat(yaml).Concat(code).ToArray()),
                Is.EqualTo("26 个来源（JSON 8、YAML 10、C# 入口 8） · 文件用例定义 19 个 · 8 个 C# 入口暂无数量（待生成或生成失败）"));
        }

        [Test]
        public void UnknownSnapshotNeverReusesSuccessAsCurrentProgress()
        {
            var file = File(); var snapshot = Snapshot(file.sourcePath); snapshot.error = "unavailable";
            var p = _window.CatalogNodeProgress(file, FlowManagementWindow.BuildCatalogTree(file), snapshot);
            Assert.That(p.Completed, Is.Zero); Assert.That(p.Icon, Is.EqualTo(FlowManagementWindow.ProgressIcon.Unknown));
        }

        [Test]
        public void StepsCountNormalAndFinallyAndWaitForCleanupCompletion()
        {
            var definition = Definition(); var snapshot = Snapshot("Assets/progress.flow.json", definition);
            var p = FlowManagementWindow.DescribeStepProgress(definition, snapshot.run);
            Assert.That(p.Total, Is.EqualTo(3)); Assert.That(p.Completed, Is.EqualTo(1));
            Assert.That(p.Text, Does.Contain("1/3"));
            snapshot.run.steps[1].stage = "Completed"; snapshot.run.steps[1].outcome = FlowStepStatus.Failed;
            snapshot.run.steps.Add(new FlowStepRecord { stage = "Completed", outcome = FlowStepStatus.Skipped });
            p = FlowManagementWindow.DescribeStepProgress(definition, snapshot.run);
            Assert.That(p.Completed, Is.EqualTo(3)); Assert.That(p.Failed, Is.EqualTo(1)); Assert.That(p.Skipped, Is.EqualTo(1));
            Assert.That(p.Text, Does.Contain("仍在收尾")); Assert.That(p.Icon, Is.EqualTo(FlowManagementWindow.ProgressIcon.Running));
            snapshot.run.terminal = true; snapshot.run.status = "Failed";
            Assert.That(FlowManagementWindow.DescribeStepProgress(definition, snapshot.run).Icon, Is.EqualTo(FlowManagementWindow.ProgressIcon.Failed));
        }

        [Test]
        public void LoopsCountOccurrencesInsteadOfDefinitionsAndDoNotInventAFixedTotal()
        {
            var definition = Definition(new FlowBoundedLoop("loop", 10, "{}", Action("probe"), Action("body"), 10000));
            var run = new FlowStepRun { status = "Running" };
            for (int i = 0; i < 5; i++) run.steps.Add(new FlowStepRecord { instanceId = "occurrence-" + i, stage = "Completed", outcome = FlowStepStatus.Succeeded });
            var p = FlowManagementWindow.DescribeStepProgress(definition, run);
            Assert.That(p.Definitions, Is.EqualTo(3)); Assert.That(p.Completed, Is.EqualTo(5)); Assert.That(p.Total, Is.Null);
            Assert.That(p.Text, Does.Contain("5/待确定").And.Contain("已生成 5")); Assert.That(p.Fraction, Is.Zero);
            run.terminal = true; run.status = "Canceled";
            p = FlowManagementWindow.DescribeStepProgress(definition, run);
            Assert.That(p.Total, Is.EqualTo(5)); Assert.That(p.Icon, Is.EqualTo(FlowManagementWindow.ProgressIcon.Canceled));
        }

        [Test]
        public void EndedCaseWithoutStepRecordsDoesNotClaimZeroCompletedOrFullCompletion()
        {
            var p = FlowManagementWindow.DescribeStepProgress(Definition(), null,
                new FlowStepSuiteCaseResult { status = "Succeeded", finishedAtUtcMs = 10 });
            Assert.That(p.Text, Does.Contain("请查看上次运行").And.Not.Contain("0/3").And.Not.Contain("3/3"));
        }

        [TestCase("STEP_TIMEOUT", "Case", "TimedOut")]
        [TestCase("FLOW_CASE_TIMEOUT", "Case", "TimedOut")]
        [TestCase("FLOW_SUITE_TIMEOUT", "Suite", "TimedOut")]
        [TestCase("ASSERTION_FAILED", "Case", "Failed")]
        [TestCase("STEP_TIMEOUT", "Executor", "Canceled")]
        [TestCase("STEP_CANCELED", "Case", "Canceled")]
        [TestCase("", "Case", "Canceled")]
        public void BatchSummaryShowsChildFailureWithoutOverwritingCancellation(string code, string scope, string expected)
        {
            var item = new FlowSourceBatchItem { status = "Canceled", faults = new[] {
                new FlowFailureAttribution { ownerScope = scope, code = code }
            } };
            var batch = new FlowSourceBatchCheckpoint { terminal = true, status = "Canceled", items = new[] {
                new FlowSourceBatchItem { status = "Succeeded" }, item
            } };
            Assert.That(FlowManagementWindow.SourceBatchItemDisplayOutcome(item), Is.EqualTo(expected));
            string summary = FlowManagementWindow.SourceBatchSummary(batch);
            Assert.That(summary, Does.Contain("执行项已结束 2/2").And.Contain("成功 1"));
            if (expected == "TimedOut")
                Assert.That(summary, Does.Contain("取消（含超时）").And.Contain("超时 1").And.Not.Contain(" · 取消 1"));
            else if (expected == "Failed")
                Assert.That(summary, Does.Contain("取消（含失败）").And.Contain("失败 1").And.Not.Contain(" · 取消 1"));
            else Assert.That(summary, Does.Contain(" · 取消 1").And.Not.Contain("含超时").And.Not.Contain("含失败"));
            Assert.That(item.status, Is.EqualTo("Canceled"));
            Assert.That(batch.status, Is.EqualTo("Canceled"));
            Assert.That(FlowProgressProjection.Batch(batch).canceled, Is.EqualTo(1), "Display text must not rewrite authoritative batch progress.");
        }

        [TestCase("Executing")]
        [TestCase("SucceededWithWarnings")]
        [TestCase("Skipped")]
        public void BatchDisplayDoesNotReclassifyActiveOrAllowedOutcomes(string status)
        {
            var item = new FlowSourceBatchItem { status = status, faults = new[] {
                new FlowFailureAttribution { ownerScope = "Case", code = "STEP_TIMEOUT" }
            } };
            Assert.That(FlowManagementWindow.SourceBatchItemDisplayOutcome(item), Is.EqualTo(status));
        }

        [Test]
        public void BatchVerificationSummarySeparatesBusinessAndVerificationOutcomes()
        {
            var batch = new FlowSourceBatchCheckpoint { terminal = true, items = new[] {
                new FlowSourceBatchItem { suiteRunId = "failed", status = "Failed", cleanupOutcome = "Verified", evidenceOutcome = "NotRequired", reportOutcome = "Written" },
                new FlowSourceBatchItem { suiteRunId = "unverified", status = "Succeeded", cleanupOutcome = "Unverified", evidenceOutcome = "Unverified", reportOutcome = "Unverified" }
            } };
            Assert.That(FlowManagementWindow.SourceBatchVerificationSummary(batch), Is.EqualTo("清理未核验 1 · 证据未核验 1 · 子报告未核验 1"));
            Assert.That(batch.items[0].status, Is.EqualTo("Failed"));
            Assert.That(batch.items[1].status, Is.EqualTo("Succeeded"));
            batch.items = batch.items.Take(1).ToArray();
            Assert.That(FlowManagementWindow.SourceBatchVerificationSummary(batch), Is.EqualTo("清理已核验 · 证据已核验 · 子报告已写入"));
        }

        [Test]
        public void LegacyBatchVerificationShowsUnknownAndExcludesUnexecutedItems()
        {
            var batch = new FlowSourceBatchCheckpoint { terminal = true, items = new[] {
                new FlowSourceBatchItem { suiteRunId = "historical", status = "Failed" },
                new FlowSourceBatchItem { status = "Skipped" }, new FlowSourceBatchItem { status = "Failed" }
            } };
            Assert.That(FlowManagementWindow.SourceBatchVerificationSummary(batch), Is.EqualTo("清理未知 1 · 证据未知 1 · 子报告未知 1"));
            batch.items = batch.items.Skip(1).ToArray();
            Assert.That(FlowManagementWindow.SourceBatchVerificationSummary(batch), Is.Empty);
        }

        [Test]
        public void BatchVerificationSummaryKeepsPendingResultsVisible()
        {
            var batch = new FlowSourceBatchCheckpoint { items = new[] {
                new FlowSourceBatchItem { suiteRunId = "pending", status = "Executing", cleanupOutcome = "Verified", evidenceOutcome = "Pending", reportOutcome = "Pending" }
            } };
            Assert.That(FlowManagementWindow.SourceBatchVerificationSummary(batch), Is.EqualTo("清理已核验 · 证据待确认 1 · 子报告待确认 1"));
        }

        [UnityTest]
        public IEnumerator TreeAndCurrentDetailRenderProgressWithoutSourceReads()
        {
            var file = File(); var other = File("Assets/other.flow.json");
            var snapshot = Snapshot(Path.GetFullPath(file.sourcePath).Replace('\\', '/'));
            _window.DiscoverSources = (root, progress, token, stop) => Task.FromResult(new FlowSourceDiscoveryResult { complete = true, files = new[] { file, other } });
            var scan = _window.ScanFlowSourcesAsync("Assets");
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 20;
            while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.IsCompleted && !scan.IsFaulted && !scan.IsCanceled, Is.True);
            _window.ReadSourcePreview = (path, token) => throw new Exception("Progress must not read sources");
            _window.ReadCSharpCatalog = () => throw new Exception("Progress must not construct/discover C#");
            _window.ReadCurrent = () => new FlowExecutionService.CurrentSnapshot { initialized = true };
            _window.AcceptSnapshot(_window.ReadCurrent());
            Assert.That(_window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Suites), Is.True);
            _window.ReadCurrent = () => snapshot; _window.AcceptSnapshot(snapshot);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            _window.InspectCaseRun(snapshot, snapshot.suite.caseRuns[snapshot.suite.cursor]);
            var values = new Dictionary<string, string>(); var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (label, value, rect) => { if (label != null) { values[label] = value; rects[label] = rect; } };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 900, 700);
            string rootProgress = "catalog-progress:" + file.sourcePath;
            string otherProgress = "catalog-progress:" + other.sourcePath;
            while ((!values.ContainsKey(rootProgress) || !values.ContainsKey(otherProgress) || !values.ContainsKey("步骤进度")) && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(values[rootProgress], Is.EqualTo("Running / 2 个执行项 · 实例 1/2"));
            Assert.That(values[otherProgress], Is.EqualTo("NotRun / 2 个执行项"), "Identical Case/Selection IDs in another source must not inherit this run.");
            Assert.That(values["步骤进度"], Does.Contain("1/3"));
            Assert.That(values.ContainsKey("进度图例"), Is.False, "The removed standalone legend must not return.");
            Assert.That(rects[rootProgress].width, Is.GreaterThan(45));
            Assert.That(file.validation, Is.Null);
            _window.InspectCatalogItem(FlowManagementWindow.BuildCatalogTree(file, FlowManagementWindow.CatalogViewMode.Suites).Children[0].InspectKey, "case");
            _window.ChooseDetail("definition");
            Assert.That(_window.ViewingExecution, Is.False, "Manual browsing keeps the chosen definition while execution continues.");
            snapshot.busy = false; snapshot.suite.terminal = true; snapshot.run.terminal = true;
            _window.AcceptSnapshot(snapshot);
            _window.InspectCatalogItem(FlowManagementWindow.BuildCatalogTree(file, FlowManagementWindow.CatalogViewMode.Suites).Children[0].InspectKey, "case");
            _window.ChooseDetail("definition");
            values.Clear(); rects.Clear(); _window.Repaint();
            while (!values.ContainsKey("步骤表头") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(values.ContainsKey("步骤表头"), Is.True, "Observe a fresh source frame before asserting absence.");
            Assert.That(values.ContainsKey("步骤进度"), Is.False);
            Assert.That(values["step-group:preview:" + _window.InspectedCatalogKey + ":normal"], Is.EqualTo("主流程 · 2 个步骤"));
            Assert.That(values["step-group:preview:" + _window.InspectedCatalogKey + ":finally"], Is.EqualTo("收尾流程 · 1 个步骤"));
        }
    }
}
