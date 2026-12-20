using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Mode = CodingRiver.UPilot.Flow.FlowManagementWindow.CatalogViewMode;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed partial class FlowRunnerViewModeTests
    {
        private FlowManagementWindow _window;
        private FlowSourceCatalogCache _cache;
        private FlowExecutionService.CurrentSnapshot _snapshot;
        private static readonly FieldInfo Search = typeof(FlowManagementWindow).GetField("_sourceSearch", BindingFlags.Instance | BindingFlags.NonPublic);
        private const string Plan = "{\"caseDefinitions\":[{\"caseId\":\"A\",\"subtitle\":\"用例甲\"},{\"caseId\":\"B\",\"subtitle\":\"用例乙\"}],"
            + "\"suite\":[{\"selectionId\":\"admin\",\"caseId\":\"A\",\"subtitle\":\"管理员\"},{\"selectionId\":\"user\",\"caseId\":\"A\"}]}";

        private static FlowSourceCatalogFile Source(string json = Plan) => FlowExecutionService.PresentationFile("Assets/login.flow.json",
            FlowExecutionService.DescribeFlowSourcePreview(json, false, default));

        private static FlowSourceCatalogFile GroupedSource(string path, string group) => FlowExecutionService.PresentationFile(path,
            FlowExecutionService.DescribeFlowSourcePreview(Plan.Replace("\"suite\":[", "\"suite\":{\"group\":\"" + group + "\",\"items\":[")[..^1] + "}}", false, default));

        [SetUp] public void SetUp()
        {
            _cache = new FlowSourceCatalogCache(Path.Combine(Path.GetTempPath(), "upilot-view-modes-" + Guid.NewGuid().ToString("N")));
            _snapshot = new FlowExecutionService.CurrentSnapshot { initialized = true };
            _window = NewWindow();
        }

        private FlowManagementWindow NewWindow()
        {
            var window = ScriptableObject.CreateInstance<FlowManagementWindow>();
            window.RestoreCatalogOnOpen = false; window.CatalogCache = _cache;
            window.ReadCSharpCatalog = () => Array.Empty<FlowSourceCatalogFile>();
            window.ReadScanOptions = () => new UPilotFlowRunnerConfig();
            window.ReadCatalogRoot = () => "Assets";
            window.ReadCurrent = () => _snapshot;
            window.ReadLatestRun = (key, token) => Task.FromResult<FlowLastRunRecord>(null);
            window.AcceptSnapshot(_snapshot);
            return window;
        }

        [TearDown] public async Task TearDown()
        {
            EditorWindowTestCleanup.Close(_window);
            await _cache.PendingWrites;
            await Task.Run(() => { if (Directory.Exists(_cache.ProjectRoot)) Directory.Delete(_cache.ProjectRoot, true); });
        }

        private async Task Load(params FlowSourceCatalogFile[] files)
        {
            _window.DiscoverSources = (root, progress, token, stop) => Task.FromResult(new FlowSourceDiscoveryResult { complete = true, files = files });
            try { await _window.ScanFlowSourcesAsync("Assets"); }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected catalog cancellation: " + error); }
        }

        [Test]
        public void FreshCatalogDefaultsToSuites()
        {
            Assert.That(_window.CatalogMode, Is.EqualTo(Mode.Suites));
        }

        [Test]
        public void CatalogScopeMenusExposeTheOtherViewAndKeepScopeOptions()
        {
            var file = Source();
            _window.SwitchCatalogView(Mode.Suites);
            var suites = _window.CreateSuiteTierScopeMenu();
            Assert.That(MenuLabels(suites), Does.Contain("套件视图（执行项与参数）").And.Contain("用例视图（定义，默认参数）")
                .And.Contain("全量（含未定级）").And.Contain("常规回归（含冒烟）").And.Contain("冒烟"));
            InvokeMenu(suites, "用例视图（定义，默认参数）");
            Assert.That(_window.CatalogMode, Is.EqualTo(Mode.Cases));

            var cases = _window.CreateCaseSuiteScopeMenu(new[] { file });
            Assert.That(MenuLabels(cases), Does.Contain("用例视图（定义，默认参数）").And.Contain("全部用例"));
            InvokeMenu(cases, "套件视图（执行项与参数）");
            Assert.That(_window.CatalogMode, Is.EqualTo(Mode.Suites));
        }

        private static readonly BindingFlags MenuFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static IList MenuItems(UnityEditor.GenericMenu menu) => typeof(UnityEditor.GenericMenu).GetFields(MenuFlags)
            .Select(field => field.GetValue(menu)).OfType<IList>().Single();
        private static string[] MenuLabels(UnityEditor.GenericMenu menu) => MenuItems(menu).Cast<object>()
            .Select(item => ((GUIContent)item.GetType().GetField("content", MenuFlags).GetValue(item)).text).ToArray();
        private static void InvokeMenu(UnityEditor.GenericMenu menu, string label)
        {
            var item = MenuItems(menu).Cast<object>().Single(row =>
                ((GUIContent)row.GetType().GetField("content", MenuFlags).GetValue(row)).text == label);
            ((Delegate)item.GetType().GetField("func", MenuFlags).GetValue(item)).DynamicInvoke();
        }

        [Test]
        public async Task FilesAndLeavesExecuteOnlyTheCurrentViewAndNeverBorrowTheOtherSelection()
        {
            var file = Source(); await Load(file);
            _window.SwitchCatalogView(Mode.Cases);
            var cases = FlowManagementWindow.BuildCatalogTree(file);
            var suite = FlowManagementWindow.BuildCatalogTree(file, Mode.Suites);
            Assert.That(cases.Children.Select(node => node.Title), Is.EqualTo(new[] { "用例甲", "用例乙" }));
            Assert.That(suite.Children.Select(node => node.Title), Is.EqualTo(new[] { "管理员 · 用例甲", "user · 用例甲" }));
            Assert.That(suite.Children.Select(node => node.ListTitle), Is.EqualTo(new[] { "管理员", "user" }));
            Assert.That(cases.Children.Concat(suite.Children).All(node => node.Children.Length == 0), Is.True);
            _window.SelectCatalogRows(new[] { cases.Children[1].Key });
            var single = _window.CaptureCatalogRunTargets().Single();
            Assert.That(single.DefaultCaseIds, Is.EqualTo(new[] { "B" }));
            Assert.That(single.SelectionIds, Is.Empty);
            _window.SelectCatalogRows(new[] { file.sourcePath, cases.Children[1].Key });
            var all = _window.CaptureCatalogRunTargets().Single();
            Assert.That(all.DefaultCaseIds, Is.EqualTo(new[] { "A", "B" }));
            Assert.That(all.SelectionIds, Is.Empty);
            var projected = FlowExecutionService.ProjectRunnerChoices(Plan, all.SelectionIds, all.DefaultCaseIds);
            Assert.That(FlowExecutionService.DescribeFlowSourcePreview(projected, false, default).document.selection.Select(row => row.selectionId),
                Is.EqualTo(new[] { "case-default:A", "case-default:B" }));
            Assert.That(_window.SwitchCatalogView(Mode.Suites), Is.True);
            Assert.That(_window.CatalogSelectedKeys, Is.Empty);
            _window.SelectCatalogRows(new[] { suite.Children[0].Key });
            Assert.That(_window.CaptureCatalogRunTargets(), Is.Empty);
            _window.SetSuiteRowChecked(suite.Children[0].Key, true);
            Assert.That(_window.CaptureCatalogRunTargets().Single().SelectionIds, Is.EqualTo(new[] { "admin" }));
            _window.SelectCatalogRows(new[] { file.sourcePath, suite.Children[0].Key });
            _window.CheckHighlightedMatches();
            all = _window.CaptureCatalogRunTargets().Single();
            Assert.That(all.SelectionIds, Is.EqualTo(new[] { "admin", "user" }));
            Assert.That(all.DefaultCaseIds, Is.Null);
            Assert.That(_window.SwitchCatalogView(Mode.Cases), Is.True);
            Assert.That(_window.CaptureCatalogRunTargets().Single().DefaultCaseIds, Is.EqualTo(new[] { "A", "B" }));
        }

        [Test]
        public async Task GroupScopesMatchCaseInsensitivelyAndNeverBorrowUnreferencedCases()
        {
            var upper = GroupedSource("Assets/first.flow.json", " 冒烟 Smoke ");
            var lower = GroupedSource("Assets/second.flow.json", "冒烟 smoke");
            var other = Source();
            await Load(upper, lower, other);
            Assert.That(FlowManagementWindow.GroupCatalogSuites(new[] { upper, lower, other }).Select(group => group.Count()),
                Is.EqualTo(new[] { 2, 1 }));
            _window.SwitchCatalogView(Mode.Cases);
            _window.SelectCatalogRows(new[] { upper.sourcePath, other.sourcePath });
            _window.SetCaseSuiteGroupScope(FlowManagementWindow.SuiteGroupKey(upper));
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { upper.sourcePath }));
            Assert.That(_window.CaptureCatalogRunTargets().Single().DefaultCaseIds, Is.EqualTo(new[] { "A" }));
            Assert.That(_window.CaptureCatalogRunTargets(true).SelectMany(target => target.DefaultCaseIds), Is.EqualTo(new[] { "A", "A" }));
            Assert.That(_window.CaptureCatalogRunTargets(true, "用例乙"), Is.Empty);
            await _window.FlushSourceCacheAsync();
            EditorWindowTestCleanup.Close(_window);
            _window = NewWindow();
            await _window.RestoreSourceCatalogAsync("Assets");
            Assert.That(_window.CaptureCatalogRunTargets(true).Select(target => target.File.sourcePath), Is.EqualTo(new[] { upper.sourcePath, lower.sourcePath }));
            Assert.That(_window.SwitchCatalogView(Mode.Suites), Is.True);
            var suite = _window.CaptureCatalogRunTargets(true, "first.flow.json").Single();
            Assert.That(suite.SelectionIds, Is.EqualTo(new[] { "admin", "user" }));
            Assert.That(suite.DefaultCaseIds, Is.Null);
        }

        [Test]
        public async Task SuiteGroupMixingUnionsRowsPerSourceWithoutBorrowingOtherSuites()
        {
            var first = GroupedSource("Assets/first.flow.json", "冒烟");
            var second = GroupedSource("Assets/second.flow.json", "冒烟");
            var third = GroupedSource("Assets/third.flow.json", "回归");
            var fourth = GroupedSource("Assets/fourth.flow.json", "回归");
            var smoke = FlowManagementWindow.SuiteGroupKey(first);
            var regression = FlowManagementWindow.SuiteGroupKey(third);
            var leaf = FlowManagementWindow.BuildCatalogTree(first, Mode.Suites).Children[0].Key;
            await Load(first, second, third, fourth);
            _window.SwitchCatalogView(Mode.Suites);
            _window.SelectCatalogRows(new[] { third.sourcePath, leaf, first.sourcePath, smoke });
            Assert.That(_window.CaptureCatalogRunTargets(), Is.Empty);
            _window.CheckHighlightedMatches();
            var targets = _window.CaptureCatalogRunTargets();
            Assert.That(targets.Select(t => t.File), Is.EqualTo(new[] { first, second, third }));
            Assert.That(targets.All(t => t.DefaultCaseIds == null && t.SelectionIds.SequenceEqual(new[] { "admin", "user" })), Is.True);
            Assert.That(_window.CreateCatalogSelectionContext(_snapshot).sources, Is.EqualTo(new[] { first, second, third }));

            _window.SelectCatalogRows(new[] { regression, leaf, smoke, first.sourcePath });
            _window.CheckHighlightedMatches();
            Assert.That(_window.CaptureCatalogRunTargets().Select(t => t.File), Is.EqualTo(new[] { first, second, third, fourth }));
            _window.SelectCatalogRows(new[] { regression, leaf, first.sourcePath });
            Assert.That(_window.CaptureCatalogRunTargets().Select(t => t.File), Is.EqualTo(new[] { first, second, third, fourth }), "Highlight changes do not rewrite the run list.");
            _window.SwitchCatalogView(Mode.Cases);
            _window.SelectCatalogRows(new[] { smoke });
            Assert.That(_window.CaptureCatalogRunTargets(), Is.Empty);
        }

        [Test]
        public async Task MixedTiersIntersectSearchAndNeverRecheckRemovedRows()
        {
            var file = Source(Plan.Replace("\"admin\",", "\"admin\",\"tier\":2000,").Replace("\"user\",", "\"user\",\"tier\":1000,"));
            var ungraded = GroupedSource("Assets/ungraded.flow.json", "未分级");
            await Load(file, ungraded); _window.SwitchCatalogView(Mode.Suites);
            _window.SetSuiteTierScope(1000); _window.SelectCatalogRows(new[] { file.sourcePath }); _window.CheckHighlightedMatches();
            Assert.That(_window.CaptureCatalogRunTargets().Single().SelectionIds, Is.EqualTo(new[] { "admin", "user" }));
            _window.SetSuiteTierScope(2000);
            Assert.That(_window.CaptureCatalogRunTargets().Single().SelectionIds, Is.EqualTo(new[] { "admin" }));
            Assert.That(_window.CaptureCatalogRunTargets(true, "user"), Is.Empty);
            Assert.That(_window.CaptureCatalogRunTargets(true).Single().File, Is.SameAs(file));
            _window.SetSuiteTierScope(0);
            Assert.That(_window.CaptureCatalogRunTargets(true), Has.Length.EqualTo(2));
            Assert.That(_window.CaptureCatalogRunTargets().Single().SelectionIds, Is.EqualTo(new[] { "admin" }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RescanningDropsWholeGroupSelectionWithoutRetargetingNewMembers(bool browseCases)
        {
            var first = GroupedSource("Assets/first.flow.json", "冒烟");
            var newer = GroupedSource("Assets/new.flow.json", "冒烟");
            string smoke = FlowManagementWindow.SuiteGroupKey(first);
            await Load(first);
            _window.SwitchCatalogView(Mode.Suites);
            _window.SelectCatalogRows(new[] { smoke, first.sourcePath });
            _window.CheckHighlightedMatches();
            if (browseCases) _window.SwitchCatalogView(Mode.Cases);
            await Load(first, newer);
            _window.SwitchCatalogView(Mode.Suites);
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { first.sourcePath }));
            Assert.That(_window.CaptureCatalogRunTargets(), Is.Empty);
            Assert.That(_window.CaptureCatalogRunTargets(true).Select(t => t.File), Is.EqualTo(new[] { first, newer }));
        }

        [TestCase("")]
        [TestCase(",\"suite\":[]")]
        public async Task MissingOrEmptySuiteIsAbsentAndCannotFallBackToRunningCases(string suite)
        {
            var file = Source("{\"caseDefinitions\":[{\"caseId\":\"B\"}]" + suite + "}");
            await Load(file);
            _window.SwitchCatalogView(Mode.Cases);
            Assert.That(_window.CaptureCatalogRunTargets(true).Single().DefaultCaseIds, Is.EqualTo(new[] { "B" }));
            Assert.That(_window.SwitchCatalogView(Mode.Suites), Is.True);
            Assert.That(FlowManagementWindow.CatalogVisible(file, Mode.Suites), Is.False);
            _window.SelectCatalogRows(new[] { file.sourcePath });
            Assert.That(_window.CaptureCatalogRunTargets(), Is.Empty);
            Assert.That(_window.CaptureCatalogRunTargets(true), Is.Empty);
        }

        [Test]
        public void ErrorsAndMissingReferencesRemainVisibleWithoutInventingSuiteItems()
        {
            var file = new FlowSourceCatalogFile { sourcePath = "Assets/broken.flow.json",
                preview = new FlowSourcePreview { diagnostics = new[] { new FlowSourceDiagnostic { severity = "error", message = "Invalid JSON" } } } };
            Assert.That(FlowManagementWindow.CatalogVisible(file, Mode.Suites), Is.True);
            Assert.That(FlowManagementWindow.BuildCatalogTree(file, Mode.Suites).Children, Is.Empty);
            file = Source("{\"caseDefinitions\":[],\"suite\":[{\"caseId\":\"absent\",\"selectionId\":\"row\"}]}");
            Assert.That(FlowManagementWindow.BuildCatalogTree(file).Children, Is.Empty);
            Assert.That(FlowManagementWindow.BuildCatalogTree(file, Mode.Suites).Children.Single().Title, Does.Contain("缺少用例定义"));
            file.preview.conciseYaml = true;
            Assert.That(FlowManagementWindow.CatalogVisible(file, Mode.Suites), Is.False);
        }

        [TestCase("busy")]
        [TestCase("pending")]
        [TestCase("batchBetweenCases")]
        [TestCase("paused")]
        [TestCase("stopping")]
        [TestCase("unknown")]
        [TestCase("error")]
        public void ExternalExecutionAndUnknownStateAllowBrowsingAndKeepRunAdmissionLocked(string state)
        {
            // Leave the window snapshot idle, then change the freshly read owner observation.
            _snapshot = new FlowExecutionService.CurrentSnapshot { initialized = true };
            if (state == "pending") _snapshot.requestPending = true;
            else if (state == "batchBetweenCases") _snapshot.sourceBatch = new FlowSourceBatchCheckpoint { terminal = false };
            else if (state == "unknown") _snapshot.initialized = false;
            else if (state == "error") _snapshot.error = "unavailable";
            else _snapshot.busy = true;
            Assert.That(_window.SwitchCatalogView(Mode.Suites), Is.True);
            Assert.That(_window.CatalogMode, Is.EqualTo(Mode.Suites));
            Assert.That(FlowManagementWindow.RunSelectionBlockedReason(_snapshot, false, false, 1), Is.Not.Empty);
            _snapshot = new FlowExecutionService.CurrentSnapshot { initialized = true };
            _window.AcceptSnapshot(_snapshot);
            Assert.That(_window.CatalogMode, Is.EqualTo(Mode.Suites));
            Assert.That(_window.SwitchCatalogView(Mode.Cases), Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ModesRestoreIndependentSelectionSearchAndExpansionWithoutSourceReads(bool forgetMemory)
        {
            var file = Source(); await Load(file);
            _window.SwitchCatalogView(Mode.Cases);
            var cases = FlowManagementWindow.BuildCatalogTree(file);
            var suite = FlowManagementWindow.BuildCatalogTree(file, Mode.Suites);
            _window.SelectCatalogRows(new[] { cases.Children[1].Key });
            _window.SetCatalogExpanded(file.sourcePath, false); Search.SetValue(_window, "用例乙");
            _window.ReadSourcePreview = (path, token) => throw new Exception("Switch must not read source");
            _window.ReadCSharpPreview = (source, token) => throw new Exception("Switch must not build C#");
            Assert.That(_window.SwitchCatalogView(Mode.Suites), Is.True);
            Assert.That(_window.InspectedCatalogKey, Is.Null.Or.Empty);
            _window.SelectCatalogRows(new[] { suite.Children[0].Key });
            _window.SetCatalogExpanded(file.sourcePath, true); Search.SetValue(_window, "管理员");
            await _window.FlushSourceCacheAsync();
            EditorWindowTestCleanup.Close(_window); await _cache.PendingWrites;
            if (forgetMemory) _cache.ForgetMemory();
            _window = NewWindow();
            _window.ReadSourcePreview = (path, token) => throw new Exception("Reopen must use display cache");
            await _window.RestoreSourceCatalogAsync("Assets");
            Assert.That(_window.CatalogMode, Is.EqualTo(Mode.Suites));
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { suite.Children[0].Key }));
            Assert.That(Search.GetValue(_window), Is.EqualTo("管理员"));
            Assert.That(_window.IsCatalogExpanded(file.sourcePath, false), Is.True);
            Assert.That(_window.SwitchCatalogView(Mode.Cases), Is.True);
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { cases.Children[1].Key }));
            Assert.That(_window.InspectedCatalogKey, Is.EqualTo(cases.Children[1].Key));
            Assert.That(Search.GetValue(_window), Is.EqualTo("用例乙"));
            Assert.That(_window.IsCatalogExpanded(file.sourcePath, true), Is.False);
            Assert.That(FlowManagementWindow.CatalogMatches(file, "管理员", Mode.Cases), Is.False);
            Assert.That(FlowManagementWindow.CatalogMatches(file, "管理员", Mode.Suites), Is.True);
            Assert.That(FlowManagementWindow.CatalogMatches(file, "用例乙", Mode.Suites), Is.False);
        }

        [Test]
        public async Task SearchFiltersChildrenAndRunTargetsWithoutChangingManualSelection()
        {
            var file = Source(); await Load(file);
            foreach (var mode in new[] { Mode.Cases, Mode.Suites })
            {
                _window.SwitchCatalogView(mode);
                var root = FlowManagementWindow.BuildCatalogTree(file, mode);
                _window.SelectCatalogRows(new[] { root.Children[1].Key });
                if (mode == Mode.Suites) _window.SetSuiteRowChecked(root.Children[1].Key, true);
                string search = mode == Mode.Cases ? " 用例甲 " : " ADMIN ";
                Assert.That(FlowManagementWindow.FilterCatalogChildren(file, root, search, mode),
                    Is.EqualTo(new[] { root.Children[0] }));
                var target = _window.CaptureCatalogRunTargets(true, search).Single();
                Assert.That(target.DefaultCaseIds, mode == Mode.Cases ? Is.EqualTo(new[] { "A" }) : Is.Null);
                Assert.That(target.SelectionIds, Is.EqualTo(mode == Mode.Cases ? Array.Empty<string>() : new[] { "admin" }));
                Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { root.Children[1].Key }));
                var manual = _window.CaptureCatalogRunTargets().Single();
                Assert.That(mode == Mode.Cases ? manual.DefaultCaseIds : manual.SelectionIds,
                    Is.EqualTo(new[] { mode == Mode.Cases ? "B" : "user" }));
                Assert.That(FlowManagementWindow.FilterCatalogChildren(file, root, " LOGIN ", mode), Is.EqualTo(root.Children));
                var all = _window.CaptureCatalogRunTargets(true, "login").Single();
                Assert.That(mode == Mode.Cases ? all.DefaultCaseIds : all.SelectionIds,
                    Is.EqualTo(mode == Mode.Cases ? new[] { "A", "B" } : new[] { "admin", "user" }));
                Assert.That(_window.CaptureCatalogRunTargets(true, "no-match"), Is.Empty);
                if (mode == Mode.Suites)
                    Assert.That(_window.CaptureCatalogRunTargets(true, "用例甲").Single().SelectionIds, Is.EqualTo(new[] { "admin", "user" }));
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task AutomaticRunPaneSwitchPreservesCurrentCatalogView(bool suiteMode, bool fromSnapshot)
        {
            var file = Source(); await Load(file);
            // A newly enabled window can already be inspecting the project's retained run.
            // The action under test is specifically a switch *from* the catalog.
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            Assert.That(_window.CurrentRunnerPane, Is.EqualTo(FlowManagementWindow.RunnerPane.Catalog));
            _window.SwitchCatalogView(suiteMode ? Mode.Suites : Mode.Cases);
            var root = FlowManagementWindow.BuildCatalogTree(file, _window.CatalogMode);
            string selected = root.Children[1].Key;
            string search = suiteMode ? "user" : "用例乙";
            _window.SelectCatalogRows(new[] { selected });
            Search.SetValue(_window, search);
            _window.SetCatalogExpanded(file.sourcePath, false);
            if (fromSnapshot)
            {
                _snapshot = new FlowExecutionService.CurrentSnapshot { initialized = true, busy = true,
                    sourceBatch = new FlowSourceBatchCheckpoint { batchId = "view-switch", operationId = "view-switch-op",
                        serviceLifecycleId = "view-switch-life", items = new[] { new FlowSourceBatchItem { id = "item", status = "Waiting" } } } };
                _window.AcceptSnapshot(_snapshot);
            }
            else _window.InspectCurrentExecution();
            Assert.That(_window.CurrentRunnerPane, Is.EqualTo(FlowManagementWindow.RunnerPane.Run));
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            Assert.That(Search.GetValue(_window), Is.EqualTo(search));
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { selected }));
            Assert.That(_window.IsCatalogExpanded(file.sourcePath, true), Is.False);
        }

        [Test]
        public async Task WholeSuiteContextFreezesAllItemsAndRechecksAdmissionWhenInvoked()
        {
            var file = Source(); await Load(file);
            _window.SwitchCatalogView(Mode.Suites); Search.SetValue(_window, "管理员");
            _window.SelectCatalogRows(new[] { file.sourcePath });
            var context = _window.CreateCatalogSelectionContext(_snapshot);
            Assert.That(context.runWholeSuiteBlockedReason, Is.Empty);
            Assert.That(context.wholeSuiteTargets.Single().SelectionIds, Is.EqualTo(new[] { "admin", "user" }));
            Assert.That(_window.CaptureCatalogRunTargets(true, "管理员").Single().SelectionIds, Is.EqualTo(new[] { "admin" }));
            _window.SwitchCatalogView(Mode.Cases); Search.SetValue(_window, "用例乙");
            Assert.That(context.wholeSuiteTargets.Single().SelectionIds, Is.EqualTo(new[] { "admin", "user" }));
            int starts = 0;
            _window.StartCatalogBatch = (operation, files, selections, progress, token, requestedAt, defaults) => {
                starts++;
                return Task.FromResult(new FlowSourceBatchCheckpoint { batchId = operation });
            };
            _snapshot.busy = true;
            context.runWholeSuite();
            Assert.That(starts, Is.Zero, "A menu opened while idle must recheck fresh execution admission.");
        }

        [Test]
        public void FilterConfirmationMenuContainsOneActionAndShowsTheKnownCount()
        {
            void Expect(Mode mode, int? count, string expected)
            {
                _window.SwitchCatalogView(mode);
                var menu = _window.CreateFilteredRunMenu("Assets", Array.Empty<FlowManagementWindow.CatalogRunTarget>(), count);
                Assert.That(menu.GetItemCount(), Is.EqualTo(1));
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var items = typeof(UnityEditor.GenericMenu).GetFields(flags).Select(field => field.GetValue(menu)).OfType<IList>().Single();
                var item = items[0];
                Assert.That(((GUIContent)item.GetType().GetField("content", flags).GetValue(item)).text, Is.EqualTo(expected));
                Assert.That(item.GetType().GetField("func", flags).GetValue(item), Is.Not.Null, "The only row is the confirmation action, not a disabled summary.");
            }
            Expect(Mode.Suites, 4, "确认运行这 4 个测试项");
            Expect(Mode.Cases, 2, "确认运行这 2 个用例");
            Expect(Mode.Suites, null, "确认运行这些筛选结果");
        }

        [Test]
        public async Task FilterConfirmationFreezesScopeAndNeverRunsUncheckedRowsImplicitly()
        {
            try
            {
                var file = Source(); await Load(file); _window.SwitchCatalogView(Mode.Suites);
                var targets = _window.CaptureCatalogRunTargets(true, "管理员");
                Assert.That(_window.CaptureCatalogRunTargets(), Is.Empty);
                int starts = 0; string[] received = null;
                _window.StartCatalogBatch = (operation, sources, selections, progress, token, at, defaults) => {
                    starts++; received = selections.Single(); return Task.FromResult(new FlowSourceBatchCheckpoint { batchId = operation }); };
                var confirm = _window.ConfirmFilteredTargets("Assets", targets);
                _window.SetCatalogSearch("");
                await _window.RunCatalogSelectionAsync();
                Assert.That(starts, Is.Zero, "No selection and opening a filtered confirmation must not submit anything.");
                _window.ReadCatalogRoot = () => "Packages"; await confirm(); Assert.That(starts, Is.Zero);
                _window.ReadCatalogRoot = () => "Assets"; await confirm();
                Assert.That(starts, Is.EqualTo(1)); Assert.That(received, Is.EqualTo(new[] { "admin" }));
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected catalog cancellation: " + error); }
        }

        [UnityTest]
        public IEnumerator SearchExpandsOnlyMatchingChildrenAndRestoresBaselineFoldingInBothViews()
        {
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 30;
            var file = Source(); var loading = Load(file);
            while (!loading.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(loading.IsCompleted && !loading.IsFaulted && !loading.IsCanceled, Is.True);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            _window.ReadSourcePreview = (path, token) => throw new Exception("Search must only use display cache");
            var values = new Dictionary<string, string>(); var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (key, value, rect) => { if (key != null) { values[key] = value; rects[key] = rect; } };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 700);
            IEnumerator Render()
            {
                values.Clear(); rects.Clear(); _window.Repaint();
                while (!values.ContainsKey("运行全部") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(values.ContainsKey("运行全部"), Is.True, "Catalog repaint exceeded the fixed deadline.");
            }
            void Click(string key, EventModifiers modifiers = EventModifiers.None)
            {
                var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(rects[key].center);
                _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = point, modifiers = modifiers });
                _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = point, modifiers = modifiers });
            }
            var additive = Application.platform == RuntimePlatform.OSXEditor ? EventModifiers.Command : EventModifiers.Control;
            string[][] submittedIds = null, submittedDefaults = null;
            _window.StartCatalogBatch = (operation, files, ids, progress, token, requestedAt, defaults) => {
                submittedIds = ids; submittedDefaults = defaults;
                return Task.FromResult(new FlowSourceBatchCheckpoint { batchId = "selection-test", items = Array.Empty<FlowSourceBatchItem>() });
            };
            foreach (var mode in new[] { Mode.Cases, Mode.Suites })
            {
                _window.SwitchCatalogView(mode);
                var root = FlowManagementWindow.BuildCatalogTree(file, mode);
                int hit = mode == Mode.Cases ? 1 : 0;
                string hitKey = root.Children[hit].Key, hiddenKey = root.Children[1 - hit].Key;
                _window.SetCatalogExpanded(file.sourcePath, false);
                _window.SelectCatalogRows(new[] { hiddenKey });
                Search.SetValue(_window, mode == Mode.Cases ? "用例乙" : "管理员");
                yield return Render();
                Assert.That(values["catalog-foldout:" + file.sourcePath], Is.EqualTo("True"));
                Assert.That(values.ContainsKey("catalog-row:" + hitKey), Is.True);
                Assert.That(values.ContainsKey("catalog-row:" + hiddenKey), Is.False);
                Assert.That(values["catalog-progress:" + file.sourcePath], Does.EndWith("命中 1/2"));
                Assert.That(values["运行所选"], Does.Contain("（1）"));
                Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { hiddenKey }), "Changing the query alone retains selection.");
                Assert.That(values["状态栏目录"], Does.Contain("已高亮 1"));
                if (mode == Mode.Cases) Assert.That(values["catalog-progress:" + hitKey], Does.Not.Contain("1 个实例"));
                Click("catalog-row:" + hitKey, additive);
                Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { hitKey, hiddenKey }));
                yield return Render();
                Assert.That(values["运行所选"], Does.StartWith("运行全部（2）"));
                Assert.That(values["状态栏目录"], Does.Contain("已高亮 2"));
                Click("catalog-row:" + hitKey, additive);
                Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { hiddenKey }), "Ctrl/Cmd can remove the visible row while retaining hidden selection.");
                Click("catalog-row:" + hitKey, additive);
                Click("catalog-row:" + hitKey);
                Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { hitKey }), "An ordinary click replaces hidden selection even when the visible row was already selected.");
                yield return Render();
                Assert.That(values["运行所选"], Does.StartWith("运行全部（1）"));
                Assert.That(values["状态栏目录"], Does.Not.Contain("筛选隐藏"));
                var submission = _window.RunCatalogSelectionAsync();
                while (!submission.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(submission.IsCompleted && !submission.IsFaulted && !submission.IsCanceled, Is.True);
                Assert.That(mode == Mode.Cases ? submittedDefaults.Single() : submittedIds.Single(),
                    Is.EqualTo(new[] { mode == Mode.Cases ? "B" : "admin" }), "The production submission path must freeze only the clicked item.");
                // Submission navigates to the run pane. Return before testing catalog keyboard/folding behavior.
                _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
                Search.SetValue(_window, mode == Mode.Cases ? "用例乙" : "管理员");
                yield return Render();
                Click("catalog-row:" + hitKey);
                Click("catalog-row:" + file.sourcePath, additive);
                Assert.That(_window.CatalogSelectedKeys, Does.Not.Contain(hiddenKey));
                yield return Render();
                Assert.That(values["运行所选"], Does.StartWith("运行全部（"));
                Assert.That(values["状态栏目录"], Does.Contain("已高亮"));
                string scopeBeforeFold = values["运行所选"];
                Click("catalog-foldout:" + file.sourcePath);
                // Native TreeView may animate the fold before committing its expanded state.
                do { yield return Render(); }
                while ((values["catalog-foldout:" + file.sourcePath] != "False" || values.ContainsKey("catalog-row:" + hitKey))
                    && UnityEditor.EditorApplication.timeSinceStartup < deadline);
                Assert.That(values["catalog-foldout:" + file.sourcePath], Is.EqualTo("False"), "Search-time folding in " + mode);
                Assert.That(values.ContainsKey("catalog-row:" + hitKey), Is.False);
                Assert.That(values["运行所选"], Is.EqualTo(scopeBeforeFold), "Folding must not change the highlighted execution scope.");
                Assert.That(_window.IsCatalogExpanded(file.sourcePath, true), Is.False);
                var selected = _window.CatalogSelectedKeys;
                Search.SetValue(_window, ""); yield return Render();
                Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(selected));
                Assert.That(values["状态栏目录"], Does.Not.Contain("筛选隐藏"));
                Assert.That(values["catalog-foldout:" + file.sourcePath], Is.EqualTo("False"));
                Assert.That(values.ContainsKey("catalog-row:" + hitKey), Is.False);
                Assert.That(values["运行所选"], Does.Contain("（2）"));
            }
        }

        [UnityTest]
        public IEnumerator NativeSuiteGroupMultiSelectFlattensSearchAndSubmitsEachRowOnce()
        {
            var first = GroupedSource("Assets/first.flow.json", "冒烟");
            var second = GroupedSource("Assets/second.flow.json", "冒烟");
            var regression = GroupedSource("Assets/regression.flow.json", "回归");
            string smoke = FlowManagementWindow.SuiteGroupKey(first), other = FlowManagementWindow.SuiteGroupKey(regression);
            string leaf = FlowManagementWindow.BuildCatalogTree(first, Mode.Suites).Children[0].Key;
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 30;
            var load = Load(first, second, regression);
            while (!load.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(load.IsCompleted && !load.IsFaulted && !load.IsCanceled, Is.True, load.Exception?.ToString());
            _window.SwitchCatalogView(Mode.Suites);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            _window.SetCatalogExpanded(smoke, false);
            _window.SetCatalogExpanded(other, false);
            _window.SetCatalogExpanded(first.sourcePath, true);
            var values = new Dictionary<string, string>(); var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (key, value, rect) => { if (key != null) { values[key] = value; rects[key] = rect; } };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 700);
            IEnumerator Render()
            {
                values.Clear(); rects.Clear(); _window.Repaint();
                while (!values.ContainsKey("运行所选") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(values.ContainsKey("运行所选"), Is.True);
            }
            void Click(string key, EventModifiers mods = EventModifiers.None)
            {
                var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(rects[key].center);
                _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = point, modifiers = mods });
                _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = point, modifiers = mods });
            }
            var additive = Application.platform == RuntimePlatform.OSXEditor ? EventModifiers.Command : EventModifiers.Control;
            yield return Render();
            Click("catalog-group:" + smoke);
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { smoke }));
            Click("catalog-group:" + other, additive);
            Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { smoke, other }));
            Click("catalog-group:" + smoke);
            Click("catalog-group:" + other, EventModifiers.Shift);
            Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { smoke, other }));
            var groupContext = _window.CreateCatalogSelectionContext(_snapshot);
            Assert.That(groupContext.selectedCount, Is.EqualTo(2));
            Assert.That(groupContext.runSelected, Is.Not.Null);
            Assert.That(groupContext.runSelectedLabel, Does.StartWith("运行全部"));
            yield return Render();
            Assert.That(values["运行所选"], Does.StartWith("运行全部").And.Not.Contain("（0）"));
            Click("catalog-foldout:" + smoke);
            Rect previous = default;
            string leafRow = "catalog-row:" + leaf;
            // Observe layout through the native fold animation, rather than clicking the
            // first transitional rect (which may still overlap the neighboring group).
            while (UnityEditor.EditorApplication.timeSinceStartup < deadline)
            {
                yield return Render();
                if (rects.TryGetValue(leafRow, out var current) && current.yMax <= rects["catalog-group:" + other].yMin)
                {
                    if (current == previous) break;
                    previous = current;
                }
            }
            Assert.That(rects.ContainsKey(leafRow) && rects[leafRow].yMax <= rects["catalog-group:" + other].yMin, Is.True);
            Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { smoke, other }), "Foldout is not a selection gesture.");
            Click("catalog-row:" + first.sourcePath, additive);
            Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { smoke, other, first.sourcePath }));
            yield return Render();
            Click(leafRow, additive);
            Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { smoke, other, first.sourcePath, leaf }));
            yield return Render();
            Assert.That(values["运行所选"], Does.StartWith("运行全部").And.Not.Contain("（0）"),
                "Group, Suite and leaf overlap must not inflate the count.");
            _window.SelectCatalogRows(new[] { other, first.sourcePath, leaf });

            _window.SetCatalogSearch("regression.flow.json");
            yield return Render();
            Assert.That(values.Keys.Any(key => key.StartsWith("catalog-group:", StringComparison.Ordinal)), Is.False);
            Assert.That(values.ContainsKey("catalog-row:" + regression.sourcePath), Is.True);
            Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { first.sourcePath, leaf }));
            Assert.That(values["状态栏目录"], Does.Contain("已高亮 2"));
            Assert.That(values["运行所选"], Does.StartWith("运行全部"));
            _window.SetCatalogSearch("");
            yield return Render();
            Assert.That(values.ContainsKey("catalog-group:" + smoke), Is.True);
            Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { first.sourcePath, leaf }));

            Click("catalog-group:" + other, additive);
            Click("catalog-group:" + smoke, additive);
            var submissions = 0;
            FlowSourceCatalogFile[] files = null; string[][] rowIds = null;
            _window.StartCatalogBatch = (id, sources, ids, progress, token, time, defaults) => {
                submissions++; files = sources; rowIds = ids;
                return Task.FromResult(new FlowSourceBatchCheckpoint { batchId = "suite-group-selection-test", items = Array.Empty<FlowSourceBatchItem>() });
            };
            var submission = _window.RunCatalogSelectionAsync();
            while (!submission.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(submission.IsCompleted && !submission.IsFaulted && !submission.IsCanceled, Is.True, submission.Exception?.ToString());
            Assert.That(submissions, Is.EqualTo(1));
            Assert.That(files, Is.EqualTo(new[] { first, second, regression }));
            Assert.That(rowIds[0], Is.EqualTo(new[] { "admin", "user" }), "The highlighted smoke group runs every member in the file.");
            Assert.That(rowIds.Skip(1).All(ids => ids.SequenceEqual(new[] { "admin", "user" })), Is.True);
        }

        [Test]
        public async Task LegacySuiteFocusMigratesWithoutMovingCaseSelectionIntoSuiteRuns()
        {
            var file = Source();
            var cases = FlowManagementWindow.BuildCatalogTree(file);
            var suite = FlowManagementWindow.BuildCatalogTree(file, Mode.Suites);
            await _cache.SaveAsync(new FlowSourceCatalogCache.Snapshot {
                schemaVersion = 2, rootDirectory = "Assets", scanComplete = true,
                files = new[] { FlowSourceCatalogCache.Entry.From(file) },
                selectedKeys = new[] { cases.Children[1].Key, suite.Children[0].Key }, focusedKey = suite.Children[0].Key
            });
            await _window.RestoreSourceCatalogAsync("Assets");
            Assert.That(_window.CatalogMode, Is.EqualTo(Mode.Suites));
            Assert.That(_window.CatalogSelectedKeys, Does.Contain(suite.Children[0].Key));
            Assert.That(_window.CaptureCatalogRunTargets(), Is.Empty, "Legacy focus never authorizes execution.");
            Assert.That(_window.SwitchCatalogView(Mode.Cases), Is.True);
            Assert.That(_window.CaptureCatalogRunTargets().Single().DefaultCaseIds, Is.EqualTo(new[] { "B" }));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public Task FileScopeCompletesThroughTheProductionOwnerUsingOnlyItsView(bool suiteMode, bool filtered) =>
            RunFileScopeAsync(suiteMode, filtered, grouped: false);

        [TestCase(false)]
        [TestCase(true)]
        public Task GroupedSuitePreservesSelectedRowsThroughTheProductionOwner(bool filtered) =>
            RunFileScopeAsync(suiteMode: true, filtered: filtered, grouped: true);

        private async Task RunFileScopeAsync(bool suiteMode, bool filtered, bool grouped)
        {
            // Case-ID search must not accidentally match a random 'b' in the source name.
            string relative = "Assets/flow-view-run-" + Guid.NewGuid().ToString("N").Replace('b', 'x') + ".flow.json";
            string absolute = Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..")), relative);
            string Case(string id) => "{\"caseId\":\"" + id + "\",\"caseTimeoutMs\":1000,\"finallyTimeoutMs\":1000,"
                + "\"parametersSchema\":{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"string\"}},\"required\":[\"value\"]},"
                + "\"parameterDefaults\":{\"value\":\"default\"},\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"n-" + id + "\",\"children\":[]},"
                + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"f-" + id + "\",\"children\":[]}}";
            string json = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"view-run\",\"budget\":{\"totalMs\":500000},"
                + "\"caseDefinitions\":[" + Case("A") + "," + Case("B") + "],\"suite\":["
                + "{\"selectionId\":\"admin\",\"caseId\":\"A\",\"inputs\":{\"value\":\"admin\"}},"
                + "{\"selectionId\":\"user\",\"caseId\":\"A\",\"inputs\":{\"value\":\"user\"}}]}";
            if (grouped) json = json.Replace("\"suite\":[", "\"suite\":{\"group\":\"冒烟\",\"items\":[")[..^1] + "}}";
            string batchId = null;
            DateTime deadline = DateTime.UtcNow.AddSeconds(90);
            try
            {
                Assert.That(FlowExecutionService.GetCurrentSnapshot().busy, Is.False);
                await Task.Run(() => File.WriteAllText(absolute, json));
                var file = Source(json); file.sourcePath = relative;
                await Load(file);
                Assert.That(_window.SwitchCatalogView(suiteMode ? Mode.Suites : Mode.Cases), Is.True);
                _window.SelectCatalogRows(new[] { relative });
                if (suiteMode && !filtered) _window.CheckHighlightedMatches();
                await _window.RunCatalogSelectionAsync(filtered, filtered ? (suiteMode ? "user" : "B") : null);
                var batch = FlowExecutionService.GetCurrentSnapshot().sourceBatch;
                Assert.That(batch?.items.Any(item => item.displayName.Contains(relative)), Is.True, _window.CatalogNotice);
                batchId = batch.batchId;
                EditorWindowTestCleanup.Close(_window);
                while (!batch.terminal || batch.reportOutcome == "Pending")
                {
                    Assert.That(DateTime.UtcNow, Is.LessThan(deadline.AddSeconds(-15)), "View run exceeded its observation deadline.");
                    await Task.Delay(25);
                    batch = FlowExecutionService.GetCurrentSnapshot().sourceBatch;
                    Assert.That(batch?.batchId, Is.EqualTo(batchId));
                }
                Assert.That(batch.status, Is.EqualTo("Succeeded"), JsonUtility.ToJson(batch));
                int expectedCount = filtered ? 1 : 2;
                Assert.That(batch.items.Length, Is.EqualTo(expectedCount));
                Assert.That(batch.items.All(item => item.status == "Succeeded"), Is.True);
                Assert.That(batch.reportOutcome, Is.EqualTo("Written"));
                while ((FlowManagementWindow.RecordedRunSession?.batch?.batchId != batchId
                    || FlowManagementWindow.RecordedRunSession.records.Length != expectedCount) && DateTime.UtcNow < deadline.AddSeconds(-15)) await Task.Delay(25);
                var inventory = FlowManagementWindow.RecordedRunSession;
                Assert.That(inventory.batch.batchId, Is.EqualTo(batchId));
                Assert.That(inventory.records, Has.Length.EqualTo(expectedCount), "Closed windows still retain every internal Suite result.");
                Assert.That(inventory.nodes.Count(row => row.group), Is.EqualTo(suiteMode ? 1 : 0));
                Assert.That(inventory.nodes.Count(row => !row.group), Is.EqualTo(expectedCount));
                Assert.That(inventory.nodes.Where(row => !row.group).Select(row => row.title), Is.EqualTo(suiteMode
                    ? (filtered ? new[] { "A · user" } : new[] { "A · admin", "A · user" })
                    : (filtered ? new[] { "B" } : new[] { "A", "B" })));
                _window = NewWindow(); _window.AcceptSnapshot(FlowExecutionService.GetCurrentSnapshot());
                Assert.That(_window.RunListSession.records, Has.Length.EqualTo(expectedCount));
                // Presentation checkpoints omit prepared plans. Read the owner's committed report
                // reference (shared batch stream) or the standalone artifact for legacy layouts.
                var reportText = await Task.Run(() => batch.items.Select(item => item.summary?.referenceVersion == 1
                    ? FlowExecutionService.ReadFlowReportRecordValue(item.summary, () => {
                        if (DateTime.UtcNow >= deadline) throw new TimeoutException("Suite report test budget exceeded.");
                    }) : File.ReadAllText(Path.Combine(item.reportDirectory, "suite-summary.json"))).ToArray());
                var reports = reportText.Select(JsonUtility.FromJson<FlowStepSuiteRun>).ToArray();
                Assert.That(reports.Select(report => report.suiteRunId), Is.EqualTo(batch.items.Select(item => item.suiteRunId)));
                Assert.That(reports.All(report => report.terminal && report.status == "Succeeded"
                    && report.caseRuns.All(row => row.status == "Succeeded")), Is.True);
                var actual = reports.SelectMany(report => report.caseRuns).ToArray();
                Assert.That(actual.Select(row => row.rowId), Is.EqualTo(suiteMode
                    ? (filtered ? new[] { "user" } : new[] { "admin", "user" })
                    : (filtered ? new[] { "case-default:B" } : new[] { "case-default:A", "case-default:B" })));
                Assert.That(actual.Select(row => row.caseId), Is.EqualTo(filtered ? new[] { suiteMode ? "A" : "B" }
                    : suiteMode ? new[] { "A", "A" } : new[] { "A", "B" }));
                var last = FlowExecutionService.GetCurrentSnapshot();
                Assert.That(last.suite.suiteRunId, Is.EqualTo(reports.Last().suiteRunId));
                Assert.That(last.acceptedPlan.PlanHash, Is.EqualTo(reports.Last().planHash));
                Assert.That(last.acceptedPlan.Suite.Selection.Single().InputsJson,
                    Is.EqualTo(suiteMode ? "{\"value\":\"user\"}" : "{\"value\":\"default\"}"));
                Assert.That(await Task.Run(() => File.ReadAllText(absolute)), Is.EqualTo(json));
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected view run cancellation: " + error); }
            finally
            {
                var current = FlowExecutionService.GetCurrentSnapshot().sourceBatch;
                if (batchId != null && current?.batchId == batchId && !current.terminal)
                {
                    FlowExecutionService.CancelRunnerSourceBatch(batchId);
                    while (DateTime.UtcNow < deadline && FlowExecutionService.GetCurrentSnapshot().busy) await Task.Delay(25);
                    Assert.That(FlowExecutionService.GetCurrentSnapshot().busy, Is.False, "Owned view run did not release before cleanup deadline.");
                }
                await Task.Run(() => { File.Delete(absolute); File.Delete(absolute + ".meta"); });
            }
        }

        [UnityTest]
        public IEnumerator CatalogHeaderFitsTwoRowsAtCompactAndWideWidths()
        {
            const string root = "Assets/VeryLongFlowRunnerSourceDirectoryNameForCatalogHeaderLayoutTesting";
            const string group = "保留完整提示的长套件分组名称用于验证窄清单下拉不会挤占搜索框的位置";
            var sample = GroupedSource(root + "/sample.flow.json", group);
            _window.ReadCatalogRoot = () => root;
            _window.DiscoverSources = (path, progress, token, stop) => Task.FromResult(new FlowSourceDiscoveryResult { complete = true, files = new[] { sample } });
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 30;
            var loading = _window.ScanFlowSourcesAsync(root);
            while (!loading.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(loading.IsCompletedSuccessfully, Is.True);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            var rects = new Dictionary<string, Rect>(); var values = new Dictionary<string, string>();
            _window.ObserveGui = (key, value, rect) => { if (key != null) { rects[key] = rect; values[key] = value; } };
            _window.ShowUtility();
            IEnumerator Render(float width)
            {
                rects.Clear(); values.Clear(); _window.Repaint();
                while ((!rects.ContainsKey("目录树") || Mathf.Abs(rects["全局工具栏"].width - width) > 2)
                    && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(rects.ContainsKey("目录树"), Is.True, "Catalog did not repaint before the deadline.");
                Assert.That(rects["全局工具栏"].width, Is.EqualTo(width).Within(2));
            }
            foreach (float width in new[] { 640f, 980f })
            {
                _window.position = new Rect(100, 100, width, 580);
                _window.SwitchCatalogView(Mode.Cases); _window.SetCaseSuiteGroupScope(null);
                yield return Render(width);
                Assert.That(values["范围下拉文案"], Is.EqualTo("范围：全部用例"));
                Assert.That(values["目录视图"], Is.EqualTo("Cases / True"));
                var directory = rects["扫描目录"]; var scan = rects["扫描按钮"]; var types = rects["用例类型"];
                var mode = rects["目录视图"]; var scope = rects["范围下拉文案"];
                var search = rects["用例筛选"]; var tree = rects["目录树"];
                var divider = rects["工作区分割线"];
                Assert.That(directory.xMax, Is.LessThanOrEqualTo(scan.xMin + 1));
                Assert.That(scan.xMax, Is.LessThanOrEqualTo(types.xMin + 1));
                Assert.That(directory.center.y, Is.EqualTo(scan.center.y).Within(2));
                Assert.That(types.center.y, Is.EqualTo(scan.center.y).Within(2));
                Assert.That(scope.yMin, Is.GreaterThanOrEqualTo(scan.yMax - 1));
                Assert.That(search.yMin, Is.GreaterThanOrEqualTo(scan.yMax - 1));
                Assert.That(mode, Is.EqualTo(scope), "The view indicator and range dropdown are one control now.");
                Assert.That(scope.width, Is.GreaterThan(64));
                Assert.That(search.width, Is.GreaterThan(60));
                Assert.That(scope.xMax, Is.LessThanOrEqualTo(divider.xMin + 1));
                Assert.That(search.xMin, Is.EqualTo(tree.xMin).Within(4));
                Assert.That(search.xMax, Is.LessThanOrEqualTo(scope.xMin + 1));
                Assert.That(scope.center.y, Is.EqualTo(search.center.y).Within(3));
                Assert.That(search.width + scope.width, Is.EqualTo(tree.width).Within(12));
                Assert.That(tree.yMin, Is.EqualTo(Mathf.Max(search.yMax, scope.yMax)).Within(5), "Normally no controls interrupt the search and its results.");
                Assert.That(values["搜索占位"], Is.EqualTo("搜索当前清单…"));
                Assert.That(values["扫描目录"], Is.EqualTo(root));
                Assert.That(values["扫描目录标题"], Does.StartWith("目录：").And.EndWith("…"));

                _window.SetCaseSuiteGroupScope(FlowManagementWindow.SuiteGroupKey(sample)); yield return Render(width);
                Assert.That(values["范围下拉显示"], Does.StartWith("用例 · ").And.EndWith("…"));
                Assert.That(values["套件分组范围"], Is.EqualTo("范围：" + group));
                _window.SwitchCatalogView(Mode.Suites); _window.SetSuiteTierScope(FlowSuiteSource.RegressionTier); yield return Render(width);
                Assert.That(values["范围下拉文案"], Is.EqualTo("范围：常规回归"));
                Assert.That(values["测试范围"], Is.EqualTo("常规回归（含冒烟）"));
                Assert.That(values["目录视图"], Is.EqualTo("Suites / True"));
            }
        }

        [UnityTest]
        public IEnumerator ToolbarKeepsCatalogBrowsingAvailableWhileRunningOrStopping()
        {
            var file = Source(); var loading = Load(file);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 30;
            while (!loading.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(loading.IsCompleted && !loading.IsFaulted && !loading.IsCanceled, Is.True);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            _window.SetCatalogExpanded(file.sourcePath, true);
            var values = new Dictionary<string, string>(); var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (key, value, rect) => { if (key != null) { values[key] = value; rects[key] = rect; } };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 700);
            IEnumerator Render(string expected)
            {
                values.Clear(); _window.Repaint();
                while ((!values.TryGetValue("目录视图", out var mode) || mode != expected)
                    && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(values["目录视图"], Is.EqualTo(expected));
            }
            yield return Render("Suites / True");
            Assert.That(values["catalog-row:" + FlowManagementWindow.BuildCatalogTree(file, Mode.Suites).Children[0].Key], Is.EqualTo("管理员"));
            Assert.That(values.Values, Does.Not.Contain("用例乙"));
            Assert.That(_window.CatalogMode, Is.EqualTo(Mode.Suites));
            _window.SetCatalogExpanded(file.sourcePath, true);

            Assert.That(_window.SwitchCatalogView(Mode.Cases), Is.True);
            _window.SetCatalogExpanded(file.sourcePath, true);
            yield return Render("Cases / True");
            Assert.That(values.Values, Does.Contain("用例乙"));
            Assert.That(_window.SwitchCatalogView(Mode.Suites), Is.True);
            yield return Render("Suites / True");

            _snapshot.busy = true; _window.AcceptSnapshot(_snapshot);
            yield return Render("Suites / True");
            Assert.That(_window.SwitchCatalogView(Mode.Cases), Is.True, "Browsing must stay available while the executor is busy.");
            yield return Render("Cases / True");
            Assert.That(_window.CatalogMode, Is.EqualTo(Mode.Cases));

            _snapshot.busy = false; _snapshot.sourceBatch = new FlowSourceBatchCheckpoint { terminal = false, items = Array.Empty<FlowSourceBatchItem>() };
            _window.AcceptSnapshot(_snapshot); yield return Render("Cases / True");
            Assert.That(_window.SwitchCatalogView(Mode.Suites), Is.True, "Browsing must stay available while a batch is still stopping.");
            yield return Render("Suites / True");
            Assert.That(_window.CatalogMode, Is.EqualTo(Mode.Suites));

            _snapshot.sourceBatch.terminal = true; _window.AcceptSnapshot(_snapshot);
            yield return Render("Suites / True");
            Assert.That(_window.SwitchCatalogView(Mode.Cases), Is.True);
            yield return Render("Cases / True");
        }
    }
}
