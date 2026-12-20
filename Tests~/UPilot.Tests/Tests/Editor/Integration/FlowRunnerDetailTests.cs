using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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
    public sealed class FlowRunnerDetailTests
    {
        private FlowManagementWindow _window;
        private string _path;
        private double _deadline;
        private FlowExecutionService.CurrentSnapshot _current;
        private readonly Dictionary<string, string> _values = new();
        private readonly Dictionary<string, Rect> _rects = new();

        [SetUp]
        public void SetUp()
        {
            _deadline = EditorApplication.timeSinceStartup + 30;
            _path = "Assets/unified-detail-" + Guid.NewGuid().ToString("N") + ".flow.json";
            _window = ScriptableObject.CreateInstance<FlowManagementWindow>();
            _window.RestoreCatalogOnOpen = false;
            _window.CatalogCache = new FlowSourceCatalogCache(Path.Combine(Path.GetTempPath(), "upilot-detail-" + Guid.NewGuid().ToString("N")));
            _window.WriteSourceCache = _ => Task.CompletedTask;
            _window.ReadScanOptions = () => new UPilotFlowRunnerConfig();
            _window.ReadCSharpCatalog = () => Array.Empty<FlowSourceCatalogFile>();
            _window.ReadSourcePreview = (path, token) => throw new Exception("Detail navigation must use cached source presentation.");
            _window.ReadLatestRun = (key, token) => Task.FromResult<FlowLastRunRecord>(null);
            _window.ReadHistory = (request, token) => Task.FromResult(Summary(request));
            _current = new FlowExecutionService.CurrentSnapshot { initialized = true };
            _window.ReadCurrent = () => _current;
            _window.AcceptSnapshot(_current);
            _window.ObserveGui = (label, value, rect) => { if (label != null) { _values[label] = value; _rects[label] = rect; } };
        }

        [TearDown] public void TearDown() => EditorWindowTestCleanup.Close(_window);

        private IEnumerator LoadCatalog()
        {
            var file = FlowExecutionService.PresentationFile(_path, FlowExecutionService.DescribeFlowSourcePreview(@"{
              ""caseDefinitions"":[{""caseId"":""case"",""parameterDefaults"":{""value"":""source""},""normal"":[{""stepId"":""source.step""}]},
                {""caseId"":""other"",""normal"":[{""stepId"":""other.step""}]}],
              ""selection"":[{""selectionId"":""row"",""caseId"":""case""},{""selectionId"":""row-other"",""caseId"":""other""}]}", false, default));
            _window.DiscoverSources = (root, progress, token, stop) => Task.FromResult(new FlowSourceDiscoveryResult { complete = true, files = new[] { file } });
            var scan = _window.ScanFlowSourcesAsync("Assets");
            while (!scan.IsCompleted && EditorApplication.timeSinceStartup < _deadline) yield return null;
            Assert.That(scan.IsCompleted && !scan.IsFaulted && !scan.IsCanceled, Is.True);
            Assert.That(_window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Suites), Is.True);
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 950);
        }

        private FlowExecutionService.CurrentSnapshot Snapshot(string id, bool completed, long time = 1000)
        {
            string inputs = "{\"value\":\"" + id + "\"}";
            var plan = new FlowPlan("plan", new[] { new FlowCase("case", "{}", "{}",
                new FlowAction("node", "frozen." + id, "type", "revision", "{}", "json", "{}", "{}", 1000, 1000, 10, false), null, 9000) },
                new FlowSuite(new[] { new FlowCaseSelection("row", "case", inputs, 9000) }), "{}", "{}",
                "{\"selection[0]\":{\"sourcePath\":\"" + _path + "\"}}", 9000, 9000, "{}", "hash-" + id);
            var item = new FlowStepSuiteCaseResult {
                caseId = "case", rowId = "row", caseInstanceId = id + "/case", runId = id,
                status = completed ? "Succeeded" : "Running", originalStatus = completed ? "Succeeded" : "NotRun",
                startedAtUtcMs = time, finishedAtUtcMs = completed ? time + 100 : 0,
                summarySha256 = new string('a', 64), reportDirectory = "frozen-reports/" + id,
                artifacts = new[] { new FlowReportArtifact { kind = "summary", instanceId = id + "/case/", bytes = 100,
                    path = "frozen-reports/" + id + "/summary.json", projectRelativePath = "frozen-reports/" + id + "/summary.json", sha256 = new string('a', 64) } }
            };
            return new FlowExecutionService.CurrentSnapshot {
                initialized = true, busy = !completed, acceptedPlan = plan,
                suite = new FlowStepSuiteRun { suiteRunId = "suite-" + id, operationId = "op-" + id, serviceLifecycleId = "life",
                    planHash = plan.PlanHash, terminal = completed, status = item.status, caseRuns = new[] { item } },
                run = new FlowStepRun { runId = id, operationId = "op-" + id, serviceLifecycleId = "life", terminal = completed, status = item.status,
                    steps = new List<FlowStepRecord> { new() { instanceId = id + "/1", stage = "Completed", outcome = FlowStepStatus.Succeeded,
                        startedAtUtcMs = time, finishedAtUtcMs = time + 50 } } },
                occurrences = new[] { new FlowOccurrenceSnapshot("node", id + "/1", 0) }
            };
        }

        private static FlowManagementWindow.HistorySummary Summary(FlowManagementWindow.HistoryRequest request) => new() {
            runId = request.runId, operationId = request.operationId,
            steps = new[] { new FlowReportCase { id = request.runId + "/1", nodeId = "node", stepId = request.steps.Single().stepId,
                phaseId = "Normal", outcome = "Succeeded", startedAtUtcMs = 1000, finishedAtUtcMs = 1050, arguments = request.parametersJson } }
        };

        private void Accept(FlowExecutionService.CurrentSnapshot snapshot) { _current = snapshot; _window.AcceptSnapshot(snapshot); }

        private IEnumerator Paint(Func<bool> ready = null)
        {
            _values.Clear(); _rects.Clear(); _window.Repaint();
            while ((!_values.ContainsKey("查看目标") || ready != null && !ready()) && EditorApplication.timeSinceStartup < _deadline) yield return null;
            Assert.That(_values.ContainsKey("查看目标") && (ready == null || ready()), Is.True, "A fresh matching detail frame is required.");
        }

        private void Click(string label)
        {
            var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(_rects[label].center);
            _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = point });
            _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = point });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task MissingHistoryFilesRemainUnavailableWhileExistingFilesAreVerified(bool caseDirectoryExists)
        {
            var pending = Task.Run(() => {
                string root = Path.Combine(Path.GetTempPath(), "upilot-missing-history-" + Guid.NewGuid().ToString("N"));
                string directory = Path.Combine(root, "case"), path = Path.Combine(directory, "summary.json");
                try
                {
                    Directory.CreateDirectory(root);
                    if (caseDirectoryExists) Directory.CreateDirectory(directory);
                    byte[] bytes = Encoding.UTF8.GetBytes("{\"version\":1,\"runId\":\"run\",\"operationId\":\"op\",\"cases\":[]}");
                    using var hash = SHA256.Create();
                    var request = new FlowManagementWindow.HistoryRequest {
                        projectRoot = root, reportDirectory = directory, path = path, relativePath = "case/summary.json",
                        runId = "run", operationId = "op", native = true, steps = Array.Empty<FlowStepItem>(),
                        bytes = bytes.Length, sha256 = string.Concat(hash.ComputeHash(bytes).Select(value => value.ToString("x2")))
                    };
                    var missing = FlowManagementWindow.ReadHistoryFile(request, default);
                    Assert.That(missing.unavailable, Is.True);
                    Assert.That(missing.runId, Is.EqualTo("run"));
                    Assert.That(missing.steps, Is.Empty);
                    Assert.That(File.Exists(path), Is.False, "Reading must not reconstruct missing reports.");
                    request.relativePath = "case/unrelated.json";
                    Assert.Throws<InvalidDataException>(() => FlowManagementWindow.ReadHistoryFile(request, default), "Path declarations remain strict even when reports are absent.");
                    request.relativePath = "case/summary.json";
                    Directory.CreateDirectory(directory);
                    Directory.CreateDirectory(path);
                    Assert.Throws<IOException>(() => FlowManagementWindow.ReadHistoryFile(request, default), "A directory cannot masquerade as an unavailable report file.");
                    Directory.Delete(path);
                    File.WriteAllBytes(path, bytes);
                    Assert.That(FlowManagementWindow.ReadHistoryFile(request, default).unavailable, Is.False);
                    File.WriteAllBytes(path, Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("\"run\"", "\"bad\"")));
                    var failure = Assert.Throws<InvalidDataException>(() => FlowManagementWindow.ReadHistoryFile(request, default));
                    Assert.That(failure.Message, Does.Contain("SHA256"));
                }
                finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
            });
            await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(Math.Max(.001, _deadline - EditorApplication.timeSinceStartup))));
            Assert.That(pending.IsCompleted, Is.True, "History IO must finish within the original test deadline.");
            try { await pending; }
            catch (OperationCanceledException) { Assert.Fail("Unexpected cancellation of history IO."); }
        }

        [UnityTest]
        public IEnumerator BrowsingCatalogShowsDefinitionButKeepsTheExactRecordAvailable()
        {
            yield return LoadCatalog(); Accept(Snapshot("retained", true));
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            _window.SelectCatalogRows(new[] { _path + "\nrow" });
            yield return Paint(() => _values.TryGetValue("查看内容", out string text) && text == "用例定义");
            Assert.That(_values.ContainsKey("复制结果"), Is.False, "Definition is not an execution result.");
            var record = _window.DetailChoices().Single(choice => choice.record?.Result.runId == "retained");
            _window.ChooseDetail(record.key);
            yield return Paint(() => _values.ContainsKey("step:retained/1"));
            Assert.That(_values["复制结果"], Is.EqualTo("True"));
        }

        [UnityTest]
        public IEnumerator UnavailableHistoryKeepsRunSummaryAndAllowsExplicitReload()
        {
            yield return LoadCatalog();
            bool available = false;
            int reads = 0;
            _window.ReadHistory = (request, token) => {
                reads++;
                return Task.FromResult(available ? Summary(request) : new FlowManagementWindow.HistorySummary {
                    runId = request.runId, operationId = request.operationId, unavailable = true, steps = Array.Empty<FlowReportCase>()
                });
            };
            Accept(Snapshot("missing", true));
            _window.InspectCatalogItem(_path + "\nrow", "case");
            yield return Paint(() => _values.ContainsKey("历史报告状态"));
            string target = _window.DetailTarget;
            Assert.That(_values["历史报告状态"], Is.EqualTo("不可用"));
            Assert.That(_window.HistoryUnavailable, Is.True);
            Assert.That(_window.History, Is.Null, "An unavailable report never becomes verified history.");
            Assert.That(_window.HistoryNotice, Does.Contain("运行摘要仍保留"));
            Assert.That(_values.ContainsKey("step:missing/1"), Is.False);
            Assert.That(_values["查看选择器"], Is.EqualTo("True"));
            Assert.That(_values["复制结果"], Is.EqualTo("True"));
            int previousReads = reads;
            yield return Paint();
            Assert.That(reads, Is.EqualTo(previousReads), "Repainting must not repeatedly read an unavailable report.");
            Click("重新加载");
            yield return Paint(() => _values.ContainsKey("历史报告状态"));
            Assert.That(reads, Is.EqualTo(previousReads + 1));
            available = true;
            Click("重新加载");
            yield return Paint(() => _values.ContainsKey("step:missing/1"));
            Assert.That(_window.DetailTarget, Is.EqualTo(target));
            Assert.That(_window.HistoryUnavailable, Is.False);
            Assert.That(_window.History, Is.Not.Null);
            Assert.That(_values.ContainsKey("历史报告状态"), Is.False);
            Assert.That(_values.ContainsKey("步骤进度"), Is.False);
        }

        [UnityTest]
        public IEnumerator SwitchingDetailsCollapsesExtrasAndExpandsStepGroups()
        {
            yield return LoadCatalog();
            _window.ReadHistory = (request, token) => {
                var summary = Summary(request);
                summary.steps[0].outcome = "Failed";
                summary.steps[0].checkpointJson = "{\"actual\":1}";
                return Task.FromResult(summary);
            };
            var firstSnapshot = Snapshot("first", true);
            Accept(firstSnapshot);
            _window.InspectCatalogItem(_path + "\nrow", "case");
            yield return Paint(() => _values.ContainsKey("step:first/1"));
            string first = _window.DetailTarget;
            string phase = "step-group:run-phase:first:case:normal";
            Assert.That(_values.ContainsKey("Instance ID"), Is.False, "Loading even a failed report must leave all steps collapsed.");
            Assert.That(_values.ContainsKey("已接受 Selection 输入"), Is.False);
            Click("suite-foldout:last-outcomes");
            yield return Paint(() => _values.ContainsKey("Run ID"));
            Click(_values.Keys.Single(key => key.StartsWith("input-group:run:")));
            yield return Paint(() => _values.ContainsKey("已接受 Selection 输入"));
            Click("step:first/1");
            yield return Paint(() => _values.ContainsKey("Instance ID"));
            Click("suite-foldout:evidence:checkpoint");
            yield return Paint(() => _values.ContainsKey("Checkpoint"));
            Click(phase);
            yield return Paint();
            Assert.That(_values.ContainsKey("step:first/1"), Is.False);

            Accept(Snapshot("second", true, 2000));
            var second = _window.DetailChoices().Single(choice => choice.record?.Result.runId == "second");
            _window.ChooseDetail(second.key);
            yield return Paint(() => _values.ContainsKey("step:second/1"));
            Assert.That(_values.ContainsKey("Instance ID"), Is.False);
            Assert.That(_values.ContainsKey("已接受 Selection 输入"), Is.False);
            Assert.That(_values.ContainsKey("Run ID"), Is.False);
            _window.ChooseDetail(first);
            yield return Paint(() => _values.ContainsKey("step:first/1"));
            Assert.That(_values.ContainsKey("已接受 Selection 输入"), Is.False);
            Assert.That(_values.ContainsKey("Run ID"), Is.False);
            Assert.That(_values.ContainsKey("Instance ID"), Is.False);
            Click("step:first/1");
            yield return Paint(() => _values.ContainsKey("Instance ID"));
            Assert.That(_values["suite-foldout:evidence:checkpoint"], Is.EqualTo("False"));
            Assert.That(_values.ContainsKey("Checkpoint"), Is.False, "Nested evidence also resets when returning to a record.");
            _window.ChooseDetail("definition");
            yield return Paint(() => _values.ContainsKey("源码详情状态"));
            Assert.That(_values.ContainsKey("Case 默认输入"), Is.False);
            _window.ChooseDetail(first);
            yield return Paint(() => _values.ContainsKey("step:first/1"));
            Assert.That(_values.ContainsKey("Instance ID"), Is.False);

            Click(_values.Keys.Single(key => key.StartsWith("input-group:run:")));
            yield return Paint(() => _values.ContainsKey("已接受 Selection 输入"));
            Click("step:first/1");
            yield return Paint(() => _values.ContainsKey("Instance ID"));
            Accept(Snapshot("third", false, 3000));
            yield return Paint(() => _values.ContainsKey("step:third/1"));
            Assert.That(_values.ContainsKey("Instance ID"), Is.False, "A new active run starts compact as well.");
            Assert.That(_values.ContainsKey("Case 输入（已接受计划）"), Is.False);
        }

        [UnityTest]
        public IEnumerator CompletionKeepsRunInputsPhaseExpansionAndSelectedOccurrence()
        {
            yield return LoadCatalog();
            var gate = new TaskCompletionSource<FlowManagementWindow.HistorySummary>(TaskCreationOptions.RunContinuationsAsynchronously);
            FlowManagementWindow.HistoryRequest pending = null;
            _window.ReadHistory = (request, token) => { pending = request; return gate.Task; };
            try
            {
                Accept(Snapshot("first", false));
                _window.InspectCatalogItem(_path + "\nrow", "case");
                Assert.That(_window.InspectedRunId, Is.EqualTo("first"), "A matching active run is the initial detail.");
                string target = _window.DetailTarget;
                yield return Paint(() => _values.ContainsKey("step:first/1"));
                Click(_values.Keys.Single(key => key.StartsWith("input-group:run:")));
                yield return Paint(() => _values.ContainsKey("Case 输入（已接受计划）"));
                Click("step:first/1");
                yield return Paint(() => _values.ContainsKey("Instance ID"));
                string phase = "step-group:run-phase:first:case:normal";
                Click(phase);
                yield return Paint();
                Assert.That(_values.ContainsKey("step:first/1"), Is.False);
                Accept(Snapshot("first", false));
                yield return Paint();
                Assert.That(_values.ContainsKey("Case 输入（已接受计划）"), Is.True, "Refreshing the same run preserves manual expansion.");
                Assert.That(_values.ContainsKey("step:first/1"), Is.False);
                Accept(Snapshot("first", true));
                Assert.That(pending, Is.Not.Null);
                Assert.That(gate.Task.IsCompleted, Is.False, "The report read must actually suspend.");
                Assert.That(_window.DetailTarget, Is.EqualTo(target));
                yield return Paint();
                Assert.That(_values.ContainsKey("运行结果"), Is.False);
                Assert.That(_values.ContainsKey("源码详情状态"), Is.False);
                gate.SetResult(Summary(pending));
                yield return Paint(() => _values.ContainsKey("已接受 Selection 输入"));
                Assert.That(_window.DetailTarget, Is.EqualTo(target));
                Assert.That(_window.ViewingExecution, Is.True);
                Assert.That(_values["已接受 Selection 输入"], Is.EqualTo("{\"value\":\"first\"}"));
                Assert.That(_values.ContainsKey("step:first/1"), Is.False, "The phase stays collapsed across the report handoff.");
                Click(phase);
                yield return Paint(() => _values.ContainsKey("Instance ID"));
                Assert.That(_values["Instance ID"], Is.EqualTo("first/1"), "The selected occurrence survives without another click.");
            }
            finally { gate.TrySetResult(pending == null ? new FlowManagementWindow.HistorySummary() : Summary(pending)); }
        }

        [UnityTest]
        public IEnumerator NewRunsDefaultToFollowWhileManualDetailBrowsingRemainsAvailable()
        {
            yield return LoadCatalog();
            var firstSnapshot = Snapshot("first", true, 1000);
            Accept(firstSnapshot);
            _window.InspectCatalogItem(_path + "\nrow", "case");
            yield return Paint(() => _values.ContainsKey("step:first/1"));
            string first = _window.DetailTarget;
            Accept(Snapshot("second", false, 2000));
            yield return Paint(() => _values.ContainsKey("step:second/1"));
            string active = _window.DetailTarget;
            Assert.That(active, Is.Not.EqualTo(first));
            Assert.That(_values["查看选择器"], Is.EqualTo("True"));
            Assert.That(_values["查看内容"], Does.StartWith("当前运行"));
            Assert.That(_values.ContainsKey("跟随执行"), Is.False);
            Assert.That(_window.DetailChoices().Length, Is.GreaterThan(1));
            _window.ChooseDetail("definition");
            yield return Paint(() => _values.ContainsKey("源码详情状态"));
            Assert.That(_window.ViewingExecution, Is.False);
            Accept(Snapshot("second", false, 2000));
            Assert.That(_window.ViewingExecution, Is.False, "Progress from the same run must not steal browsing focus.");
            _window.ChooseDetail(first);
            _window.InspectCatalogItem(_path + "\nrow-other", "other");
            _window.InspectCaseRun(firstSnapshot, firstSnapshot.suite.caseRuns.Single());
            yield return Paint(() => _values.ContainsKey("step:first/1"));
            Assert.That(_window.DetailTarget, Is.EqualTo(first));
            Assert.That(_values.ContainsKey("step:second/1"), Is.False);
            Accept(Snapshot("second", true, 2000));
            var second = _window.DetailChoices().Single(choice => choice.record?.Result.runId == "second");
            _window.ChooseDetail(second.key);
            yield return Paint(() => _values.ContainsKey("step:second/1") && _values["查看选择器"] == "True");
            Assert.That(second.label, Does.StartWith("最近一次运行"));
            Assert.That(_window.DetailChoices().Count(choice => choice.record?.Result.runId == "first"), Is.EqualTo(1));
            _window.ChooseDetail("definition");
            yield return Paint(() => _values.ContainsKey("源码详情状态"));
            Assert.That(_values["查看内容"], Is.EqualTo("用例定义"));
            Assert.That(_values.ContainsKey("步骤进度"), Is.False);
            Assert.That(_window.ViewingExecution, Is.False);
            _window.ChooseDetail(second.key);
            yield return Paint(() => _values.ContainsKey("step:second/1"));
            Accept(Snapshot("fourth", true, 4000));
            yield return Paint();
            Assert.That(_window.DetailTarget, Is.EqualTo(second.key));
            Assert.That(_values.ContainsKey("step:second/1"), Is.True);
            _window.ChooseDetail(first);
            yield return Paint(() => _values.ContainsKey("step:first/1"));
            Assert.That(_window.CreateDetailMenu().GetItemCount(), Is.EqualTo(_window.DetailChoices().Length));
            Assert.That(_window.DetailChoices().Select(choice => choice.key).Distinct().Count(), Is.EqualTo(_window.DetailChoices().Length));
            Accept(Snapshot("third", false, 5000));
            yield return Paint(() => _values.ContainsKey("step:third/1"));
            Assert.That(_window.InspectedRunId, Is.EqualTo("third"));
            Assert.That(_values["查看选择器"], Is.EqualTo("True"));
        }

        [UnityTest]
        public IEnumerator HardResetFreezesRetainedStepsAcrossWindowsWithoutChangingEvidence()
        {
            yield return LoadCatalog();
            int sequence = 0;
            foreach (string stage in new[] { "Executing", "Cleaning", "ResourceCleaning" })
            foreach (bool toolbar in new[] { true, false })
            {
                string id = "reset-" + sequence++;
                var active = Snapshot(id, false);
                active.observedAtUtcMs = 3000;
                active.flowReset = new FlowResetSnapshot { serviceLifecycleId = "life", generation = "before-" + id };
                active.hasResettableWork = true;
                var step = active.run.steps.Single();
                step.stage = stage; step.finishedAtUtcMs = 0;
                Accept(active);
                yield return Paint(() => _values.ContainsKey("step:" + id + "/1"));
                Assert.That(_values.ContainsKey("步骤进度"), Is.True);
                string target = _window.DetailTarget;
                var idle = new FlowExecutionService.CurrentSnapshot {
                    initialized = true, observedAtUtcMs = 9000,
                    flowReset = new FlowResetSnapshot { serviceLifecycleId = "life", generation = "after-" + id }
                };
                if (toolbar)
                {
                    _window.ResetAllFlows = () => {
                        _current = idle;
                        return new FlowExecutionService.StopReply { changed = true, executionRevoked = true, status = "stopped" };
                    };
                    _window.HardResetFlows();
                }
                else Accept(idle); // A reset made by another window or MCP is observed from the same owner boundary.
                yield return Paint(() => _values.ContainsKey("执行快照状态"));
                string row = _values["step:" + id + "/1"];
                Assert.That(_values["执行快照状态"], Is.EqualTo("已撤销"));
                Assert.That(row, Does.Contain("已停止（保留快照）").And.Contain("2.000 s"));
                Assert.That(_values["查看内容"], Does.Contain("已停止"));
                Assert.That(_values.ContainsKey("步骤进度"), Is.False);
                Assert.That(_values.ContainsKey("当前 Step 剩余"), Is.False);
                Assert.That(FlowManagementWindow.CanHardReset(_window.Latest), Is.False);
                idle.observedAtUtcMs = 19000;
                Accept(idle);
                yield return Paint();
                Assert.That(_values["step:" + id + "/1"], Is.EqualTo(row), "Later observation and repaint cannot advance a retained timer.");
                _window.ChooseDetail(target);
                yield return Paint(() => _values.ContainsKey("step:" + id + "/1"));
                Assert.That(_values["step:" + id + "/1"], Is.EqualTo(row), "Reselecting a retained snapshot cannot restart its clock.");
                Assert.That(step.stage, Is.EqualTo(stage));
                Assert.That(step.finishedAtUtcMs, Is.Zero, "Presentation cannot fabricate an execution completion timestamp.");
                Assert.That(active.run.terminal, Is.False, "Retained evidence remains the original owner snapshot.");
            }
        }

        [UnityTest]
        public IEnumerator MissingLiveObservationFreezesTimeWithoutClaimingStop()
        {
            yield return LoadCatalog();
            var active = Snapshot("unknown", false);
            active.observedAtUtcMs = 3000;
            active.run.steps.Single().stage = "Executing";
            active.run.steps.Single().finishedAtUtcMs = 0;
            Accept(active);
            yield return Paint(() => _values.ContainsKey("步骤进度"));
            Accept(new FlowExecutionService.CurrentSnapshot());
            yield return Paint(() => _values.ContainsKey("执行快照状态"));
            Assert.That(_values["执行快照状态"], Is.EqualTo("未确认"));
            Assert.That(_values["step:unknown/1"], Does.Contain("状态未知（保留快照）").And.Contain("2.000 s"));
            Assert.That(_values.ContainsKey("步骤进度"), Is.False);
            Accept(active);
            yield return Paint(() => _values.ContainsKey("步骤进度"));
            Assert.That(_values.ContainsKey("执行快照状态"), Is.False);
            Assert.That(_values["step:unknown/1"], Does.Contain("执行中／等待 Poll"));
        }

        [UnityTest]
        public IEnumerator HistoryToolbarKeepsActionsOnOneRowAndOmitsSummaryFields()
        {
            yield return LoadCatalog();
            int reads = 0;
            _window.ReadHistory = (request, token) => { reads++; return Task.FromResult(Summary(request)); };
            Accept(Snapshot("first", true));
            _window.InspectCatalogItem(_path + "\nrow", "case");
            foreach (int width in new[] { 640, 980 })
            {
                _window.position = new Rect(100, 100, width, 950);
                yield return Paint(() => _values.ContainsKey("step:first/1"));
                Assert.That(_values["查看选择器"], Is.EqualTo("True"));
                foreach (string label in new[] { "重新加载", "用例报告目录", "复制结果" })
                    Assert.That(_rects[label].y, Is.EqualTo(_rects["查看选择器"].y).Within(1), label);
                Assert.That(_rects["重新加载"].xMax, Is.LessThanOrEqualTo(_rects["用例报告目录"].xMin));
                Assert.That(_rects["用例报告目录"].xMax, Is.LessThanOrEqualTo(_rects["复制结果"].xMin));
                Assert.That(_rects["复制结果"].xMax, Is.LessThanOrEqualTo(width));
                foreach (string label in new[] { "跟随执行", "运行结果", "开始时间", "结束时间", "总耗时" })
                    Assert.That(_values.ContainsKey(label), Is.False, label);
            }
            string clipboard = EditorGUIUtility.systemCopyBuffer;
            try
            {
                Click("复制结果");
                Assert.That(EditorGUIUtility.systemCopyBuffer, Does.Contain("first").And.Contain("Succeeded"));
            }
            finally { EditorGUIUtility.systemCopyBuffer = clipboard; }
            int beforeReload = reads;
            Click("重新加载");
            yield return Paint(() => reads == beforeReload + 1 && _values.ContainsKey("step:first/1"));
        }

        [UnityTest]
        public IEnumerator InputParametersScrollWithPhasesBelowFixedHeader()
        {
            yield return LoadCatalog();
            _window.position = new Rect(100, 100, 980, 650);
            _window.ReadHistory = (request, token) => Task.FromResult(new FlowManagementWindow.HistorySummary {
                runId = request.runId, operationId = request.operationId,
                steps = Enumerable.Range(1, 40).Select(index => new FlowReportCase {
                    id = request.runId + "/" + index, nodeId = "node", stepId = request.steps.Single().stepId,
                    phaseId = "Normal", outcome = "Succeeded"
                }).ToArray()
            });
            Accept(Snapshot("scroll", true));
            _window.InspectCatalogItem(_path + "\nrow", "case");
            yield return Paint(() => _values.ContainsKey("step:scroll/1"));
            string input = _values.Keys.Single(key => key.StartsWith("input-group:run:"));
            string phase = "step-group:run-phase:scroll:case:normal";
            Rect header = _rects["步骤表头"];
            Assert.That(header.yMax, Is.LessThanOrEqualTo(_rects[input].yMin));
            Assert.That(_rects[input].yMax, Is.LessThanOrEqualTo(_rects[phase].yMin));
            Assert.That(_rects[input].xMin, Is.EqualTo(_rects[phase].xMin).Within(1));
            Click(input);
            yield return Paint(() => _values.ContainsKey("已接受 Selection 输入"));
            Assert.That(_rects["步骤表头"].y, Is.EqualTo(header.y).Within(1));
            Assert.That(_rects["已接受 Selection 输入"].yMax, Is.LessThan(_rects[phase].yMin));
            float inputY = _rects[input].y, phaseY = _rects[phase].y;
            var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(_rects["step:scroll/1"].center);
            _window.SendEvent(new Event { type = EventType.ScrollWheel, mousePosition = point, delta = new Vector2(0, 3) });
            yield return Paint(() => _rects.ContainsKey(phase) && _rects[phase].y < phaseY - 1);
            Assert.That(_rects["步骤表头"].y, Is.EqualTo(header.y).Within(1), "The column header stays fixed while content scrolls.");
            Assert.That(inputY - _rects[input].y, Is.EqualTo(phaseY - _rects[phase].y).Within(1), "Inputs and phases share the same scroll offset.");
            yield return Paint();
            Assert.That(_values.ContainsKey("已接受 Selection 输入"), Is.True, "Repainting preserves input expansion.");
            _window.ChooseDetail("definition");
            yield return Paint(() => _values.Keys.Any(key => key.StartsWith("input-group:source:")));
            string sourceInput = _values.Keys.Single(key => key.StartsWith("input-group:source:"));
            Assert.That(_rects[sourceInput].yMin, Is.GreaterThanOrEqualTo(_rects["步骤表头"].yMax));
            Assert.That(_rects[sourceInput].yMin - _rects["步骤表头"].yMax, Is.LessThan(10), "Switching details resets the scroll offset.");
            Assert.That(_values.ContainsKey("Case 默认输入"), Is.False, "Switching details collapses inputs.");
        }

        [UnityTest]
        public IEnumerator DelayedRecentLookupCannotReplaceNewActiveRun()
        {
            yield return LoadCatalog();
            var saved = Snapshot("saved", true);
            var record = new FlowLastRunRecord {
                sourcePath = _path, caseId = "case", selectionId = "row", suite = saved.suite,
                request = FlowManagementWindow.CreateHistoryRequest(saved.suite, saved.suite.caseRuns.Single(), Path.GetTempPath(), saved.acceptedPlan)
            };
            var gate = new TaskCompletionSource<FlowLastRunRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool started = false;
            _window.ReadLatestRun = (key, token) => { started = true; record.selectionKey = key; return gate.Task; };
            try
            {
                _window.InspectCatalogItem(_path + "\nrow", "case");
                Assert.That(started && !gate.Task.IsCompleted, Is.True);
                Accept(Snapshot("active", false));
                gate.SetResult(record);
                var pending = typeof(FlowManagementWindow).GetField("_lastRunCancellation", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                yield return Paint(() => pending.GetValue(_window) == null && _values.ContainsKey("step:active/1"));
                Assert.That(_window.InspectedRunId, Is.EqualTo("active"));
                Assert.That(_values["查看内容"], Does.StartWith("当前运行"));
                Assert.That(_values["查看选择器"], Is.EqualTo("True"));
                Assert.That(_values.ContainsKey("step:saved/1"), Is.False);
            }
            finally { gate.TrySetResult(record); }
        }

        [UnityTest]
        public IEnumerator RepeatedSelectionRetainsDefaultIntentDuringRecentLookup()
        {
            yield return LoadCatalog();
            var saved = Snapshot("saved", true);
            var record = new FlowLastRunRecord {
                sourcePath = _path, caseId = "case", selectionId = "row", suite = saved.suite,
                request = FlowManagementWindow.CreateHistoryRequest(saved.suite, saved.suite.caseRuns.Single(), Path.GetTempPath(), saved.acceptedPlan)
            };
            var gate = new TaskCompletionSource<FlowLastRunRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            _window.ReadLatestRun = (key, token) => { reads++; record.selectionKey = key; return gate.Task; };
            try
            {
                _window.InspectCatalogItem(_path + "\nrow", "case");
                Assert.That(reads == 1 && !gate.Task.IsCompleted, Is.True);
                _window.InspectCatalogItem(_path + "\nrow", "case");
                Assert.That(reads, Is.EqualTo(1), "Reuse the original bounded read for the same selection.");
                gate.SetResult(record);
                yield return Paint(() => _values.ContainsKey("step:saved/1"));
                Assert.That(_values["查看内容"], Does.StartWith("最近一次运行"));
            }
            finally { gate.TrySetResult(record); }
        }

        [UnityTest]
        public IEnumerator DelayedRecentLookupRespectsManualChoiceAndCaseIsolation()
        {
            yield return LoadCatalog();
            var saved = Snapshot("saved", true);
            var item = saved.suite.caseRuns.Single();
            var record = new FlowLastRunRecord {
                sourcePath = _path, caseId = "case", selectionId = "row", suite = saved.suite,
                request = FlowManagementWindow.CreateHistoryRequest(saved.suite, item, Path.GetTempPath(), saved.acceptedPlan)
            };
            var gate = new TaskCompletionSource<FlowLastRunRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool started = false;
            _window.ReadLatestRun = (key, token) => {
                if (!key.EndsWith("\ncase\nrow", StringComparison.Ordinal)) return Task.FromResult<FlowLastRunRecord>(null);
                started = true; record.selectionKey = key; return gate.Task;
            };
            try
            {
                _window.InspectCatalogItem(_path + "\nrow", "case");
                Assert.That(started && !gate.Task.IsCompleted, Is.True);
                _window.ChooseDetail("definition");
                gate.SetResult(record);
                yield return Paint(() => _window.DetailChoices().Any(choice => choice.record != null));
                Assert.That(_values["查看内容"], Is.EqualTo("用例定义"), "A late pointer cannot override an explicit choice.");
                _window.InspectCatalogItem(_path + "\nrow", "case");
                yield return Paint(() => _values.ContainsKey("step:saved/1"));
                Assert.That(_values["查看内容"], Does.StartWith("最近一次运行"));
                _window.InspectCatalogItem(_path + "\nrow-other", "other");
                yield return Paint(() => _values.ContainsKey("源码详情状态"));
                Assert.That(_window.DetailChoices().Any(choice => choice.record != null), Is.False);
                Assert.That(_values.ContainsKey("step:saved/1"), Is.False);
                _window.InspectCatalogItem(_path);
                yield return Paint(() => _values.ContainsKey("文件概览"));
                Assert.That(_window.DetailChoices().Length, Is.EqualTo(1));
                Assert.That(_values.Keys.Any(key => key.StartsWith("step:")), Is.False);
            }
            finally { gate.TrySetResult(record); }
        }
    }
}
