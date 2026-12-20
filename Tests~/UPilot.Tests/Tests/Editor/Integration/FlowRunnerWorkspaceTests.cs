using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowRunnerWorkspaceTests
    {
        private FlowManagementWindow _window;
        private string _cacheProject;

        [SetUp] public void SetUp()
        {
            _cacheProject = Path.Combine(Path.GetTempPath(), "upilot-runner-cache-" + Guid.NewGuid().ToString("N"));
            CreateTestWindow(new FlowSourceCatalogCache(_cacheProject));
        }

        private void CreateTestWindow(FlowSourceCatalogCache cache)
        {
            _window = ScriptableObject.CreateInstance<FlowManagementWindow>();
            _window.RestoreCatalogOnOpen = false;
            _window.CatalogCache = cache;
            _window.ReadCSharpCatalog = () => Array.Empty<FlowSourceCatalogFile>();
            _window.ReadScanOptions = () => new UPilotFlowRunnerConfig();
            _window.ReadCatalogRoot = () => "Assets";
            _window.ReadLatestRun = (key, token) => Task.FromResult<FlowLastRunRecord>(null);
        }
        [TearDown] public async Task TearDown()
        {
            var cache = _window.CatalogCache;
            EditorWindowTestCleanup.Close(_window);
            await cache.PendingWrites;
            await Task.Run(() => { if (Directory.Exists(_cacheProject)) Directory.Delete(_cacheProject, true); });
        }

        [Test]
        public void WorkspaceMetaDeleteRetriesTransientIoFailureAndStopsAtItsBudget()
        {
            int transient = 0;
            FlowUnityNativeResources.DeleteFileWithRetry("unused", () => { }, (path, guard) => {
                transient++;
                if (transient < 3) throw new IOException("locked");
            }, attempts: 4, delayMs: 0);
            Assert.That(transient, Is.EqualTo(3));

            int persistent = 0;
            Assert.Throws<IOException>(() => FlowUnityNativeResources.DeleteFileWithRetry("unused", () => { }, (path, guard) => {
                persistent++;
                throw new IOException("locked");
            }, attempts: 4, delayMs: 0));
            Assert.That(persistent, Is.EqualTo(4));
        }

        private static FlowExecutionService.CurrentSnapshot Snapshot(string run, string suite = "suite") => new() {
            initialized = true, busy = true,
            run = new FlowStepRun { runId = run, operationId = "op", serviceLifecycleId = "life" },
            suite = new FlowStepSuiteRun { suiteRunId = suite, operationId = "op", serviceLifecycleId = "life",
                caseRuns = new[] { new FlowStepSuiteCaseResult { caseId = "case", runId = run } } }
        };

        [Test]
        public void FollowTracksCaseChangesAndNewSubmissionRestoresDefaultFollow()
        {
            _window.AcceptSnapshot(Snapshot("first"));
            _window.AcceptSnapshot(Snapshot("second"));
            Assert.That(_window.InspectedRunId, Is.EqualTo("second"));
            _window.InspectCatalogItem("Assets/other.flow.json\nrow", "other");
            _window.AcceptSnapshot(Snapshot("third"));
            Assert.That(_window.InspectedCatalogKey, Is.EqualTo("Assets/other.flow.json\nrow"));
            _window.AcceptSnapshot(Snapshot("new-run", "new-suite"));
            Assert.That(_window.ViewingExecution, Is.True);
            Assert.That(_window.InspectedRunId, Is.EqualTo("new-run"));
        }

        [Test]
        public void BrowsingDefinitionsKeepsTheActiveExecutionIndependent()
        {
            _window.AcceptSnapshot(Snapshot("running"));
            _window.InspectCatalogItem("Assets/other.flow.yaml");
            Assert.That(_window.ViewingExecution, Is.False);
            Assert.That(_window.InspectedCatalogKey, Is.EqualTo("Assets/other.flow.yaml"));
            Assert.That(_window.FollowingRun, Is.False);
        }

        private void UseSuiteView()
        {
            _window.ReadCurrent = () => new FlowExecutionService.CurrentSnapshot { initialized = true };
            _window.AcceptSnapshot(_window.ReadCurrent());
            Assert.That(_window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Suites), Is.True);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
        }

        private static FlowManagementWindow.CatalogTreeNode SuiteTree(FlowSourceCatalogFile file) =>
            FlowManagementWindow.BuildCatalogTree(file, FlowManagementWindow.CatalogViewMode.Suites);

        private static FlowSourceCatalogFile File(string path, params string[] ids) => new() {
            sourcePath = path, validation = new FlowSourceValidationResult(),
            selection = ids.Select(id => new FlowSourceSelectionStatus {
                ok = true, executionSupported = true, selection = new FlowSourceSelectionSummary { selectionId = id, caseId = "case" }
            }).ToArray()
        };

        private Task LoadCatalog(params FlowSourceCatalogFile[] files) => LoadCatalogUnder("Assets", files);
        private async Task LoadCatalogUnder(string sourceRoot, params FlowSourceCatalogFile[] files)
        {
            _window.DiscoverSources = (root, progress, token, stop) => Task.FromResult(new FlowSourceDiscoveryResult {
                complete = true, files = files });
            await _window.ScanFlowSourcesAsync(sourceRoot);
        }

        [Test]
        public async Task FilteredRunIncludesInvalidSourcesAndPreservesHiddenRowSelection()
        {
            var hidden = File("Assets/hidden.flow.json", "hidden");
            var visible = File("Assets/visible.flow.yaml", "valid", "duplicate", "duplicate");
            await LoadCatalog(hidden, visible); UseSuiteView();
            _window.SelectCatalogRows(new[] { hidden.sourcePath, visible.sourcePath });
            _window.CheckHighlightedMatches();
            var filtered = _window.CaptureCatalogRunTargets(true, "visible");
            Assert.That(filtered.Select(target => target.File), Is.EqualTo(new[] { visible }));
            Assert.That(filtered[0].SelectionIds, Is.EqualTo(new[] { "valid", "duplicate", "duplicate" }));
            Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { hidden.sourcePath, visible.sourcePath }));
            Assert.That(_window.CaptureCatalogRunTargets().Select(target => target.File), Is.EqualTo(new[] { hidden, visible }));
        }

        private (string Label, bool Checked, UnityEditor.GenericMenu.MenuFunction Action)[] SourceTypeMenuItems()
        {
            var menu = _window.CreateSourceTypesMenu();
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var items = typeof(UnityEditor.GenericMenu).GetFields(flags).Select(field => field.GetValue(menu)).OfType<IList>().Single();
            return items.Cast<object>().Select(item => (
                Label: ((GUIContent)item.GetType().GetField("content", flags).GetValue(item)).text,
                Checked: (bool)item.GetType().GetField("on", flags).GetValue(item),
                Action: (UnityEditor.GenericMenu.MenuFunction)item.GetType().GetField("func", flags).GetValue(item)))
                .Where(item => !string.IsNullOrEmpty(item.Label)).ToArray();
        }

        [Test]
        public void TypeMenuContainsScanTypesPrefixOptionAndRefresh()
        {
            var options = new UPilotFlowRunnerConfig();
            _window.ReadScanOptions = () => options;
            int saves = 0;
            _window.SaveScanOptions = value => { saves++; options = value; return Task.CompletedTask; };
            _window.DiscoverSources = (root, progress, token, stop) => throw new Exception("Menu must not scan");
            var items = SourceTypeMenuItems();
            Assert.That(items.Select(item => item.Label), Is.EqualTo(new[] { "JSON、YAML 用例", "C# 用例", "类型前缀", "刷新" }));
            Assert.That(items.Take(2).All(item => item.Checked), Is.True);
            items[0].Action();
            Assert.That(saves, Is.EqualTo(1));
            Assert.That(options.scanJsonYaml, Is.False);
            Assert.That(options.scanCSharp, Is.True);
            Assert.That(_window.CatalogBusy, Is.False);
            Assert.That(_window.CatalogFiles, Is.Empty);
        }

        [UnityTest]
        public IEnumerator TypePrefixMenuDefaultsOnAndRepaintsBothCatalogViewsWithoutScanning()
        {
            var json = File("Assets/prefix-json.flow.json", "json");
            var yaml = File("Assets/prefix-yaml.flow.yaml", "yaml");
            var code = File("csharp:Type/Build", "code");
            code.csharpSource = new FlowCSharpPlanSource { displayName = "prefix-csharp", valid = true };
            var files = new[] { json, yaml, code };
            string[] rowKeys = files.Select(file => "catalog-row:" + file.sourcePath).ToArray();
            string[] titles = { "prefix-json.flow.json", "prefix-yaml.flow.yaml", "prefix-csharp" };
            string[] prefixes = { "[JSON] ", "[YAML] ", "[C#] " };
            string preferenceKey = "upilot.test.FlowRunner.TypePrefix." + Guid.NewGuid().ToString("N");
            var painted = new Dictionary<string, string>();
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 25;
            try
            {
                _window.LoadCatalogTypePrefixPreference(preferenceKey);
                var initial = SourceTypeMenuItems().Single(item => item.Label == "类型前缀");
                Assert.That(initial.Checked, Is.True);
                Assert.That(UnityEditor.EditorPrefs.HasKey(preferenceKey), Is.False);
                Task scan = LoadCatalog(files);
                while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(scan.Status, Is.EqualTo(TaskStatus.RanToCompletion));
                int sourceCalls = 0;
                int optionSaves = 0;
                _window.DiscoverSources = (root, progress, token, stop) => {
                    sourceCalls++;
                    return Task.FromResult(new FlowSourceDiscoveryResult { complete = true, files = files });
                };
                _window.ReadSourcePreview = (path, token) => { sourceCalls++; return Task.FromResult<FlowSourcePreview>(null); };
                _window.ReadCSharpCatalog = () => { sourceCalls++; return Array.Empty<FlowSourceCatalogFile>(); };
                _window.SaveScanOptions = options => { optionSaves++; return Task.CompletedTask; };
                UseSuiteView();
                _window.ObserveGui = (label, value, rect) => { if (label != null) painted[label] = value; };
                _window.ShowUtility();
                _window.position = new Rect(100, 100, 900, 700);

                foreach (var mode in new[] { FlowManagementWindow.CatalogViewMode.Suites, FlowManagementWindow.CatalogViewMode.Cases })
                {
                    _window.SwitchCatalogView(mode);
                    _window.SetCatalogSearch("prefix-");
                    var selectedRow = FlowManagementWindow.BuildCatalogTree(json, mode).Children.Single();
                    _window.SelectCatalogRows(new[] { selectedRow.Key }, inspectFocused: false);
                    if (mode == FlowManagementWindow.CatalogViewMode.Suites) _window.SetSuiteRowChecked(selectedRow.Key, true);
                    void AssertSelection()
                    {
                        Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { selectedRow.Key }));
                        var target = _window.CaptureCatalogRunTargets().Single();
                        Assert.That(target.File, Is.SameAs(json));
                        if (mode == FlowManagementWindow.CatalogViewMode.Suites)
                            Assert.That(target.SelectionIds, Is.EqualTo(new[] { "json" }));
                        else Assert.That(target.DefaultCaseIds, Is.EqualTo(new[] { "case" }));
                        Assert.That(_window.CaptureCatalogRunTargets(true, "prefix-").Select(item => item.File), Is.EquivalentTo(files));
                        Assert.That(sourceCalls, Is.Zero);
                        Assert.That(optionSaves, Is.Zero);
                    }

                    for (int state = 0; state < 3; state++)
                    {
                        bool show = state != 1;
                        var option = SourceTypeMenuItems().Single(item => item.Label == "类型前缀");
                        if (state != 0) option.Action();
                        Assert.That(SourceTypeMenuItems().Single(item => item.Label == "类型前缀").Checked, Is.EqualTo(show));
                        if (state != 0) Assert.That(UnityEditor.EditorPrefs.GetBool(preferenceKey, !show), Is.EqualTo(show));
                        painted.Clear();
                        _window.Repaint();
                        while (!rowKeys.All(painted.ContainsKey) && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                        Assert.That(rowKeys.All(painted.ContainsKey), Is.True, "Expected all three source rows in " + mode);
                        Assert.That(rowKeys.Select(key => painted[key]), Is.EqualTo(titles.Select((title, i) => show ? prefixes[i] + title : title)));
                        AssertSelection();
                        if (!show)
                        {
                            _window.LoadCatalogTypePrefixPreference(preferenceKey);
                            Assert.That(SourceTypeMenuItems().Single(item => item.Label == "类型前缀").Checked, Is.False);
                        }
                    }
                }
            }
            finally { UnityEditor.EditorPrefs.DeleteKey(preferenceKey); }
        }

        [Test]
        public void ScanDirectoryMenuExplainsRegisteredUpmRootsAndRestoresDefault()
        {
            var menu = _window.CreateScanDirectoryMenu("Assets");
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var items = typeof(UnityEditor.GenericMenu).GetFields(flags).Select(field => field.GetValue(menu)).OfType<IList>().Single();
            var labels = items.Cast<object>().Select(item => ((GUIContent)item.GetType().GetField("content", flags).GetValue(item)).text).ToArray();
            Assert.That(labels, Does.Contain("Assets 外仅支持已注册 UPM 包（Packages/<包名>）内的目录"));
            Assert.That(labels, Does.Contain("恢复为默认（Assets）"));
        }

        private const string MultiCasePreview = "{\"caseDefinitions\":[{\"caseId\":\"one\"},{\"caseId\":\"two\"}],"
            + "\"selection\":[{\"caseId\":\"one\",\"selectionId\":\"a\"},{\"caseId\":\"one\",\"selectionId\":\"b\"},"
            + "{\"caseId\":\"two\",\"selectionId\":\"c\"},{\"caseId\":\"missing\",\"selectionId\":\"orphan\"}]}";

        private static FlowSourceCatalogFile PreviewCatalog(string path, string json) => FlowExecutionService.PresentationFile(path,
            FlowExecutionService.DescribeFlowSourcePreview(json, false, default));

        private static FlowManagementWindow.CatalogTreeNode[] SuiteItems(FlowManagementWindow.CatalogTreeNode tree) =>
            tree.Children.Where(item => !item.DefaultCase && !item.SourceLeaf).ToArray();

        [TestCase("json", null, "sample.flow.json")]
        [TestCase("json", "", "sample.flow.json")]
        [TestCase("json", "  ", "sample.flow.json")]
        [TestCase("json", "  登录流程 😀  ", "登录流程 😀")]
        [TestCase("yaml", null, "sample.flow.yaml")]
        [TestCase("yaml", "  ", "sample.flow.yaml")]
        [TestCase("yaml", "  登录流程 😀  ", "登录流程 😀")]
        public void FileSubtitleReplacesListNameWithoutChangingSelectionOrSearch(string format, string subtitle, string expected)
        {
            string json = "{\"name\":\"technical-name\",\"caseDefinitions\":[{\"caseId\":\"one\"}],"
                + "\"selection\":[{\"caseId\":\"one\",\"selectionId\":\"row\"}]}";
            if (subtitle != null) json = json.Insert(1, "\"subtitle\":\"" + subtitle + "\",");
            var preview = FlowExecutionService.DescribeFlowSourcePreview(json, format == "yaml", default);
            var file = FlowExecutionService.PresentationFile("Assets/sample.flow." + format, preview);
            var node = FlowManagementWindow.BuildCatalogTree(file);
            Assert.That(node.Title, Is.EqualTo("[" + format.ToUpperInvariant() + "] " + expected));
            Assert.That(node.Key, Is.EqualTo(file.sourcePath));
            Assert.That(node.SelectionId, Is.Null);
            Assert.That(SuiteItems(SuiteTree(file)).Single().SelectionId, Is.EqualTo("row"));
            Assert.That(FlowManagementWindow.CatalogMatches(file, "sample.flow"), Is.True);
            Assert.That(FlowManagementWindow.CatalogMatches(file, "technical-name"), Is.True);
            Assert.That(FlowManagementWindow.CatalogMatches(file, expected), Is.True);
        }

        [Test]
        public async Task SingleCaseKeepsSeparateFileOverviewAndUngeneratedSourcesHaveNoFakeChildren()
        {
            var file = PreviewCatalog("Assets/single.flow.json", "{\"caseDefinitions\":[{\"caseId\":\"one\"}],"
                + "\"selection\":[{\"caseId\":\"one\",\"selectionId\":\"only\"}]}");
            var node = FlowManagementWindow.BuildCatalogTree(file);
            Assert.That(node.Children, Has.Length.EqualTo(1));
            Assert.That(node.Children[0].Title, Is.EqualTo("one"));
            Assert.That(node.Key, Is.EqualTo(file.sourcePath));
            Assert.That(node.Title, Does.StartWith("[JSON] ").And.Not.Contain("○"));
            Assert.That(node.InspectKey, Is.EqualTo(file.sourcePath));
            Assert.That(SuiteItems(SuiteTree(file)).Single().InspectKey, Is.EqualTo(file.sourcePath + "\n" + file.selection.Single().selection.catalogKey));
            Assert.That(SuiteItems(SuiteTree(file)).Single().SelectionId, Is.EqualTo("only"));
            Assert.That(SuiteItems(SuiteTree(file)).Single().Title, Is.EqualTo("only · one"), "Each leaf names its exact Suite item and Case.");

            var yaml = new FlowSourceCatalogFile { sourcePath = "Assets/concise.flow.yaml", sourceFormat = "yaml", unvalidated = true,
                preview = new FlowSourcePreview { conciseYaml = true,
                    cases = new[] { new FlowSourcePreviewCase { key = "case:one", caseId = "one", title = "one" } } } };
            node = FlowManagementWindow.BuildCatalogTree(yaml);
            Assert.That(node.Title, Does.StartWith("[YAML] "));
            Assert.That(node.Children, Has.Length.EqualTo(1));
            Assert.That(node.Children.Single().CaseId, Is.EqualTo("one"));
            Assert.That(yaml.selection, Is.Empty);

            var code = new FlowSourceCatalogFile { sourcePath = "csharp:Type/Build", sourceFormat = "csharp", pending = true,
                csharpSource = new FlowCSharpPlanSource { displayName = "Code", valid = false } };
            node = FlowManagementWindow.BuildCatalogTree(code);
            Assert.That(node.Children, Is.Empty);
            Assert.That(node.Title, Does.StartWith("[C#] ").And.Contain("尚无展示计划，请刷新"));
            Assert.That(node.RunIds, Is.EqualTo(new[] { "" }));
            await LoadCatalog(file, yaml, code);
            _window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Cases);
            _window.SelectCatalogRows(new[] { file.sourcePath, yaml.sourcePath, code.sourcePath });
            Assert.That(_window.CaptureCatalogRunTargets().Length, Is.EqualTo(3));
            Assert.That(_window.CaptureCatalogRunTargets().Single(target => target.File == yaml).SelectionIds, Is.Null);
            Assert.That(_window.CaptureCatalogRunTargets().Single(target => target.File == file).DefaultCaseIds, Is.EqualTo(new[] { "one" }));

        }

        [TestCase("suite")]
        [TestCase("selection")]
        public void CaseAndSelectionSubtitlesUseDisplayLabelsAndKeepIndependentKeys(string suiteField)
        {
            var file = PreviewCatalog("Assets/suite.flow.json", "{\"subtitle\":\" 套件 \",\"caseDefinitions\":["
                + "{\"caseId\":\"first\",\"subtitle\":\" 第一个用例 \"},{\"caseId\":\"second\",\"subtitle\":\"第二个用例\"}],"
                + "\"" + suiteField + "\":[{\"caseId\":\"first\",\"selectionId\":\"one\",\"subtitle\":\"数据行\"},"
                + "{\"caseId\":\"first\",\"selectionId\":\"two\",\"subtitle\":\"数据行\"},{\"caseId\":\"second\",\"selectionId\":\"three\",\"subtitle\":\"  \"}]}");
            var tree = FlowManagementWindow.BuildCatalogTree(file);
            Assert.That(tree.Title, Is.EqualTo("[JSON] 套件"));
            Assert.That(tree.Children.Select(item => item.Title), Is.EqualTo(new[] {
                "第一个用例", "第二个用例" }));
            Assert.That(tree.Children.Select(item => item.Key).Distinct().Count(), Is.EqualTo(2));
            Assert.That(SuiteTree(file).Children.Select(item => item.Title), Is.EqualTo(new[] { "数据行 · 第一个用例", "数据行 · 第一个用例", "three · 第二个用例" }));
            Assert.That(SuiteTree(file).Children.Select(item => item.ListTitle), Is.EqualTo(new[] { "数据行", "数据行", "three" }));
            Assert.That(FlowManagementWindow.FilterCatalogChildren(file, SuiteTree(file), "two",
                FlowManagementWindow.CatalogViewMode.Suites).Single().SelectionId, Is.EqualTo("two"));
            Assert.That(tree.Children.All(item => item.Children.Length == 0), Is.True);
            Assert.That(FlowManagementWindow.CatalogMatches(file, "第一个用例"), Is.True);
            Assert.That(FlowManagementWindow.CatalogMatches(file, "数据行", FlowManagementWindow.CatalogViewMode.Suites), Is.True);
            Assert.That(FlowManagementWindow.CatalogMatches(file, "first"), Is.True);
        }

        [Test]
        public async Task DailySmokeScopeHasFourRowsAndOnlyRunsExplicitChecks()
        {
            const string root = "Packages/io.github.codingriver.upilot.tests/Tests/Flow/";
            var paths = FlowSourcePaths.Capture();
            var files = new List<FlowSourceCatalogFile>();
            foreach (string source in new[] { "Cases/Core/framework-smoke.flow.json", "Suites/NativeSmoke.flow.yaml", "Suites/IMGUI/IMGUI-Editor.flow.json",
                "Suites/UIToolkit/UIToolkit-Editor.flow.json" })
            {
                string path = root + source;
                string json = await Task.Run(() => CodingRiver.UPilot.Flow.Yaml.FlowPlanSourceReader.ReadPreviewJson(
                    System.IO.File.ReadAllBytes(paths.Resolve(path)), path));
                files.Add(PreviewCatalog(path, json));
            }
            await LoadCatalogUnder(root.TrimEnd('/'), files.ToArray()); UseSuiteView();
            _window.SetSuiteTierScope(FlowSuiteSource.SmokeTier);
            Assert.That(_window.SelectedCatalogRequests(), Is.Empty, "Changing scope must not check any rows.");
            Assert.That(_window.CaptureCatalogRunTargets(true).SelectMany(target => target.SelectionIds),
                Is.EquivalentTo(new[] { "scene-loaded/default", "case_inputs", "file_workspace", "console_query" }));
            var scene = SuiteItems(SuiteTree(files[0])).Single(row => row.SelectionId == "scene-loaded/default");
            _window.SetSuiteRowChecked(scene.Key, true);
            Assert.That(_window.SelectedCatalogRequests().Single().selectionIds, Is.EqualTo(new[] { "scene-loaded/default" }));
            _window.SetSuiteTierScope(FlowSuiteSource.RegressionTier);
            var focus = _window.CaptureCatalogRunTargets(true).Where(target => files.Skip(2).Contains(target.File));
            Assert.That(focus.SelectMany(target => target.SelectionIds), Is.EquivalentTo(new[] {
                "save/default", "form/default", "form/default", "fields/default", "pointer/default", "cross-window/default", "fixture/default" }));
        }

        [Test]
        public async Task SuiteItemsDeduplicateOverlapAndKeepDeclarationOrderWithoutValidation()
        {
            var file = PreviewCatalog("Assets/multiple.flow.yaml", MultiCasePreview);
            var tree = SuiteTree(file);
            Assert.That(tree.DefaultExpanded, Is.False);
            Assert.That(_window.IsCatalogExpanded(tree.Key, tree.DefaultExpanded), Is.False);
            Assert.That(tree.Children, Has.Length.EqualTo(4), "Every authored item, including unknown Case references, remains visible.");
            Assert.That(tree.Children.All(item => item.Children.Length == 0), Is.True);
            Assert.That(SuiteItems(tree)[3].SelectionId, Is.EqualTo("orphan"));
            Assert.That(SuiteItems(tree)[3].Title, Does.Contain("缺少用例定义"));
            await LoadCatalog(file); UseSuiteView();
            _window.SelectCatalogRows(new[] { SuiteItems(tree)[1].Key });
            _window.CheckHighlightedMatches();
            Assert.That(_window.SelectedCatalogRequests().Single().selectionIds, Is.EqualTo(new[] { "b" }));
            _window.SelectCatalogRows(new[] { SuiteItems(tree)[1].Key, SuiteItems(tree)[0].Key, SuiteItems(tree)[1].Key });
            _window.CheckHighlightedMatches();
            Assert.That(_window.SelectedCatalogRequests().Single().selectionIds, Is.EqualTo(new[] { "a", "b" }));
            var frozen = _window.CaptureCatalogRunTargets();
            _window.SelectCatalogRows(new[] { tree.Key, SuiteItems(tree)[0].Key });
            _window.CheckHighlightedMatches();
            Assert.That(_window.SelectedCatalogRequests().Single().selectionIds, Is.EqualTo(new[] { "a", "b", "c", "orphan" }));
            Assert.That(frozen.Single().SelectionIds, Is.EqualTo(new[] { "a", "b" }));
            _window.SelectCatalogRows(new[] { SuiteItems(tree)[3].Key, SuiteItems(tree)[1].Key });
            _window.SetSuiteRowChecked(SuiteItems(tree)[0].Key, false);
            _window.SetSuiteRowChecked(SuiteItems(tree)[2].Key, false);
            Assert.That(_window.SelectedCatalogRequests().Single().selectionIds, Is.EqualTo(new[] { "b", "orphan" }));
            Assert.That(file.validation, Is.Null, "Selecting never creates a validation receipt.");
            _window.SetCatalogExpanded(tree.Key, true);
            Assert.That(_window.IsCatalogExpanded(tree.Key, tree.DefaultExpanded), Is.True);
            _window.SetCatalogExpanded(tree.Key, false);
            Assert.That(_window.IsCatalogExpanded(tree.Key, true), Is.False);
        }

        [Test]
        public async Task UnreferencedCaseRunsItsDefaultsAndDoesNotSelectItsSibling()
        {
            var file = PreviewCatalog("Assets/empty.flow.json", "{\"caseDefinitions\":[{\"caseId\":\"empty\"},{\"caseId\":\"other\"}],"
                + "\"selection\":[{\"caseId\":\"other\",\"selectionId\":\"row\"}]}");
            await LoadCatalog(file);
            _window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Cases);
            var empty = FlowManagementWindow.BuildCatalogTree(file).Children.First(node => node.CaseId == "empty");
            _window.SelectCatalogRows(new[] { empty.Key });
            Assert.That(_window.SelectedCatalogRequests().Single().selectionIds, Is.Empty);
            Assert.That(_window.CaptureCatalogRunTargets().Single().DefaultCaseIds, Is.EqualTo(new[] { "empty" }));
            _window.SelectCatalogRows(new[] { empty.Key, file.sourcePath });
            Assert.That(_window.SelectedCatalogRequests().Single().selectionIds, Is.Empty);
            Assert.That(_window.CaptureCatalogRunTargets().Single().DefaultCaseIds, Is.EqualTo(new[] { "empty", "other" }));
        }

        [Test]
        public async Task ReplacingCatalogPrunesVanishedRowsWithoutChangingFrozenRunTargets()
        {
            var file = PreviewCatalog("Assets/replaced.flow.json", MultiCasePreview);
            await LoadCatalog(file); UseSuiteView();
            string key = SuiteTree(file).Children.First(item => !item.DefaultCase).Key;
            _window.SelectCatalogRows(new[] { key });
            _window.CheckHighlightedMatches();
            var frozen = _window.CaptureCatalogRunTargets();
            var replacement = PreviewCatalog(file.sourcePath, MultiCasePreview.Replace("\"selectionId\":\"a\"", "\"selectionId\":\"new\""));
            await LoadCatalog(replacement);
            Assert.That(_window.CatalogSelectedKeys, Is.Empty);
            Assert.That(_window.CaptureCatalogRunTargets(), Is.Empty);
            Assert.That(frozen.Single().SelectionIds, Is.EqualTo(new[] { "a" }), "The original run must still validate the vanished authored ID.");
        }

        [Test]
        public async Task GeneratedCSharpRowsUseTheSameStableKeysAsPreviewAndReopen()
        {
            var file = PreviewCatalog("csharp:Type/Build", MultiCasePreview);
            file.csharpSource = new FlowCSharpPlanSource { sourceKey = file.sourcePath, displayName = "Code", valid = true };
            file.sourceFormat = "csharp";
            // Validation summaries do not carry preview case/catalog keys.
            file.selection = file.selection.Select(row => new FlowSourceSelectionStatus { selection = new FlowSourceSelectionSummary {
                selectionId = row.selection.selectionId, caseId = row.selection.caseId } }).ToArray();
            var presentation = FlowManagementWindow.PreparedCSharpPresentation(file);
            await LoadCatalog(presentation); UseSuiteView();
            var group = SuiteTree(presentation).Children.First(node => node.CaseId == "one" && !node.DefaultCase);
            Assert.That(group.Children, Is.Empty);
            _window.SelectCatalogRows(new[] { group.Key });
            _window.CheckHighlightedMatches();
            Assert.That(_window.CaptureCatalogRunTargets().Single().SelectionIds, Is.EqualTo(new[] { "a" }));
            Assert.That(presentation.validation, Is.Null);
            Assert.That(presentation.csharpSource, Is.SameAs(file.csharpSource));
        }

        [UnityTest]
        public IEnumerator NativeTreeSupportsClickCtrlShiftFoldoutAndSelectAllWithoutSourceReads()
        {
            var multiple = PreviewCatalog("Assets/multiple.flow.json", MultiCasePreview);
            var single = File("Assets/single.flow.yaml", "only");
            var code = new FlowSourceCatalogFile { sourcePath = "csharp:Type/Build", sourceFormat = "csharp", pending = true,
                csharpSource = new FlowCSharpPlanSource { sourceKey = "csharp:Type/Build", displayName = "Code", valid = true } };
            Task scan = LoadCatalog(multiple, single, code);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 25;
            while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.IsCompleted && !scan.IsFaulted && !scan.IsCanceled, Is.True);
            _window.ReadSourcePreview = (path, token) => throw new Exception("Browsing must not reread files");
            _window.ReadCSharpCatalog = () => throw new Exception("Browsing must not rediscover C#");
            _window.ReadCurrent = () => new FlowExecutionService.CurrentSnapshot { initialized = true };
            // OnEnable can restore a retained run before this fixture injects its idle snapshot.
            // These gestures target the catalog, not whichever pane is open in the user's Editor.
            _window.AcceptSnapshot(_window.ReadCurrent());
            _window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Cases);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            var values = new Dictionary<string, string>();
            var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (label, value, rect) => { if (label != null) { values[label] = value; rects[label] = rect; } };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 900, 700);
            string rootRow = "catalog-row:" + multiple.sourcePath;
            string singleRow = "catalog-row:" + single.sourcePath;
            string codeRow = "catalog-row:" + code.sourcePath;
            while (!rects.ContainsKey(codeRow) && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(rects.ContainsKey(codeRow), Is.True);
            Assert.That(values["catalog-foldout:" + multiple.sourcePath], Is.EqualTo("False"));
            Assert.That(values.Keys.Any(key => key.StartsWith("catalog-check:")), Is.False);
            Assert.That(values.ContainsKey("勾选匹配项"), Is.False, "Highlighting is the run scope; there is no bulk-check action.");
            var monitor = _window.rootVisualElement.Q<IMGUIContainer>();
            _window.Focus();
            yield return null;
            void Click(string label, EventModifiers modifiers = EventModifiers.None)
            {
                Vector2 point = monitor.LocalToWorld(rects[label].center);
                _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = point, modifiers = modifiers });
                _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = point, modifiers = modifiers });
            }
            Click(rootRow);
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { multiple.sourcePath }));
            Click(codeRow, EventModifiers.Control);
            Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { multiple.sourcePath, code.sourcePath }));
            Click(codeRow, EventModifiers.Control);
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { multiple.sourcePath }));
            Click(rootRow); Click(codeRow, EventModifiers.Shift);
            Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { multiple.sourcePath, single.sourcePath, code.sourcePath }
                .Concat(FlowManagementWindow.BuildCatalogTree(single).Children.Select(item => item.Key))));
            Assert.That(_window.InspectedCatalogKey, Is.EqualTo(code.sourcePath));
            Click(codeRow); Click(rootRow, EventModifiers.Control); Click(singleRow, EventModifiers.Control | EventModifiers.Shift);
            Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { multiple.sourcePath, single.sourcePath, code.sourcePath }));
            var contexts = new List<FlowManagementWindow.NodeContext>();
            _window.OpenNodeContext = context => contexts.Add(context);
            string focused = _window.InspectedCatalogKey;
            Vector2 rightPoint = monitor.LocalToWorld(rects[rootRow].center);
            _window.SendEvent(new Event { type = EventType.MouseDown, button = 1, mousePosition = rightPoint });
            _window.SendEvent(new Event { type = EventType.MouseUp, button = 1, mousePosition = rightPoint });
            Assert.That(contexts.Count, Is.EqualTo(1));
            Assert.That(contexts[0].sources.Length, Is.EqualTo(3));
            Assert.That(contexts[0].runSelected, Is.Not.Null);
            Assert.That(contexts[0].runSelectedLabel, Does.StartWith("运行全部"));
            Assert.That(contexts[0].selectedCount, Is.EqualTo(3));
            var contextMenu = FlowManagementWindow.CreateNodeContextMenu(contexts[0]);
            var menuFlags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var menuItems = typeof(UnityEditor.GenericMenu).GetFields(menuFlags).Select(field => field.GetValue(contextMenu)).OfType<IList>().Single();
            var menuLabels = menuItems.Cast<object>()
                .Select(item => ((GUIContent)item.GetType().GetField("content", menuFlags).GetValue(item)).text).ToArray();
            Assert.That(menuLabels, Has.Some.StartsWith("运行全部"));
            Assert.That(_window.CatalogSelectedKeys.Length, Is.EqualTo(3));
            Assert.That(_window.InspectedCatalogKey, Is.EqualTo(focused));
            Click(singleRow);
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { single.sourcePath }));
            Click("catalog-foldout:" + multiple.sourcePath);
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { single.sourcePath }), "Folding must not select the row.");
            _window.Repaint();
            yield return null;
            Assert.That(values["目录树"], Is.EqualTo("True"), "The tree must own keyboard focus before SelectAll.");
            _window.SendEvent(new Event { type = EventType.ExecuteCommand, commandName = "SelectAll" });
            Assert.That(_window.CatalogSelectedKeys, Does.Contain(multiple.sourcePath).And.Contain(code.sourcePath));
            Assert.That(_window.CaptureCatalogRunTargets().Length, Is.EqualTo(3));
            var searchField = typeof(FlowManagementWindow).GetField("_sourceSearch", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            searchField.SetValue(_window, "single");
            _window.Repaint();
            while ((!values.TryGetValue("运行全部", out string allLabel) || !allLabel.StartsWith("运行全部 / "))
                && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(_window.CaptureCatalogRunTargets().Length, Is.EqualTo(3), "Filtering must retain hidden selections.");
            _window.SendEvent(new Event { type = EventType.ExecuteCommand, commandName = "SelectAll" });
            Assert.That(_window.CatalogSelectedKeys, Does.Not.Contain(multiple.sourcePath).And.Not.Contain(code.sourcePath),
                "SelectAll replaces selection with visible rows; changing the search alone preserves hidden rows.");
            Assert.That(_window.CaptureCatalogRunTargets().Select(target => target.File), Is.EqualTo(new[] { single }));
            Assert.That(_window.CaptureCatalogRunTargets(true, "single").Select(target => target.File), Is.EqualTo(new[] { single }));
            Assert.That(values.ContainsKey("运行所选") && values.ContainsKey("运行全部"), Is.True);
            Assert.That(multiple.validation, Is.Null);
        }

        [UnityTest]
        public IEnumerator CatalogShowsIndividualSuiteItemsAndOnlySelectedInputsInTheRightPane()
        {
            var file = PreviewCatalog("Assets/depth.flow.json", @"{
              ""caseDefinitions"":[{""caseId"":""one"",""subtitle"":""中文用例"",""parameterDefaults"":{""value"":""default""},""normal"":{
                ""kind"":""Sequence"",""nodeId"":""root"",""children"":[
                  {""kind"":""Action"",""nodeId"":""step"",""stepId"":""unregistered.step""}]}}],
              ""selection"":[{""caseId"":""one"",""selectionId"":""a"",""subtitle"":""输入甲"",""inputs"":{""value"":""a""}},
                {""caseId"":""one"",""selectionId"":""b"",""subtitle"":""输入乙"",""inputs"":{""value"":""b""}}]}" );
            Task scan = LoadCatalog(file);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 20;
            while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.IsCompleted && !scan.IsFaulted && !scan.IsCanceled, Is.True);
            _window.ReadCurrent = () => new FlowExecutionService.CurrentSnapshot { initialized = true };
            UseSuiteView();
            var tree = SuiteTree(file);
            Assert.That(tree.Children.Length, Is.EqualTo(2));
            _window.SetCatalogExpanded(tree.Key, true);
            var values = new Dictionary<string, string>();
            var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (label, value, rect) => { if (label != null) { values[label] = value; rects[label] = rect; } };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 700);
            foreach (var leaf in tree.Children)
            {
                _window.SetCatalogExpanded(leaf.Key, true); // Obsolete saved expansions cannot add a third level.
                _window.SelectCatalogRows(new[] { leaf.Key });
                foreach (var row in tree.Children) _window.SetSuiteRowChecked(row.Key, row.Key == leaf.Key);
                values.Clear(); _window.Repaint();
                string inputKey = "input-group:source:" + leaf.Key;
                while (!values.ContainsKey(inputKey) && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(values.ContainsKey(inputKey), Is.True);
                Assert.That(values.Keys.Where(key => key.StartsWith("catalog-row:")), Is.EquivalentTo(
                    new[] { "catalog-row:" + tree.Key }.Concat(tree.Children.Select(item => "catalog-row:" + item.Key))));
                Assert.That(values.ContainsKey("catalog-foldout:" + leaf.Key), Is.False);
                Assert.That(values["catalog-row:" + leaf.Key], Is.EqualTo((leaf.SelectionId == "a" ? "输入甲" : "输入乙") + " · 中文用例"));
                Assert.That(values.ContainsKey("输入方案"), Is.False);
                Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { leaf.Key }));
                var target = _window.CaptureCatalogRunTargets().Single();
                Assert.That(target.SelectionIds, Is.EqualTo(leaf.DefaultCase ? Array.Empty<string>() : new[] { leaf.SelectionId }));
                Assert.That(target.DefaultCaseIds, Is.EqualTo(leaf.DefaultCase ? new[] { "one" } : null));
                Assert.That(values[inputKey], Does.Contain(leaf.DefaultCase ? "默认 · 1 项" : "覆盖 1 项"));
                var monitor = _window.rootVisualElement.Q<IMGUIContainer>();
                Vector2 point = monitor.LocalToWorld(rects[inputKey].center);
                _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = point });
                _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = point });
                values.Clear(); _window.Repaint();
                string valueKey = leaf.DefaultCase ? "Case 默认输入" : "Selection 覆盖输入";
                while (!values.ContainsKey(valueKey) && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(values[valueKey], Does.Contain("\"" + (leaf.DefaultCase ? "default" : leaf.SelectionId) + "\""));
                if (leaf.DefaultCase) Assert.That(values.ContainsKey("Selection 覆盖输入"), Is.False);
            }
        }

        [Test]
        public async Task DefaultAndSuiteRowsReadIndependentLastRunKeys()
        {
            var file = PreviewCatalog("Assets/default-history.flow.json", MultiCasePreview);
            await LoadCatalog(file);
            _window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Cases);
            _window.ReadCurrent = () => new FlowExecutionService.CurrentSnapshot { initialized = true };
            var keys = new List<string>();
            _window.ReadLatestRun = (key, token) => { keys.Add(key); return Task.FromResult<FlowLastRunRecord>(null); };
            var tree = FlowManagementWindow.BuildCatalogTree(file);
            var defaults = tree.Children.First(node => node.DefaultCase && node.CaseId == "one");
            var configured = SuiteTree(file).Children.First(node => !node.DefaultCase && node.SelectionId == "a");
            _window.SelectCatalogRows(new[] { defaults.Key });
            Assert.That(keys.Last(), Does.EndWith("\none\ncase-default:one"));
            string first = keys.Last();
            UseSuiteView();
            _window.SelectCatalogRows(new[] { configured.Key });
            Assert.That(keys.Last(), Does.EndWith("\none\na"));
            Assert.That(keys.Last(), Is.Not.EqualTo(first));
            Assert.That(_window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Cases), Is.True);
            _window.SelectCatalogRows(new[] { defaults.Key });
            Assert.That(keys.Last(), Is.EqualTo(first));
        }

        [Test]
        public async Task RunTargetsStayFrozenWhileValidationIsSuspended()
        {
            var first = PreviewCatalog("Assets/first.flow.json", MultiCasePreview);
            var second = File("Assets/second.flow.json", "b");
            var other = File("Assets/other.flow.json", "c");
            await LoadCatalog(first, second, other);
            UseSuiteView();
            var tree = SuiteTree(first);
            var leaves = SuiteItems(tree);
            _window.SelectCatalogRows(new[] { second.sourcePath, leaves[1].Key });
            _window.CheckHighlightedMatches();
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            _window.StartCatalogBatch = async (operation, files, selections, progress, token, requestedAt, defaultCases) => {
                calls++;
                using var registration = token.Register(() => gate.TrySetCanceled(token));
                entered.TrySetResult(true);
                await gate.Task;
                Assert.That(files.Select(file => file.sourcePath), Is.EqualTo(new[] { first.sourcePath, second.sourcePath }));
                Assert.That(selections[0], Is.EqualTo(new[] { "b" }), "The clicked leaf must never expand to all siblings.");
                Assert.That(selections[1], Is.EqualTo(new[] { "b" }), "A selected source includes this view's items.");
                Assert.That(defaultCases[0], Is.Null, "Suite mode cannot run default Cases.");
                Assert.That(requestedAt, Is.GreaterThan(0));
                return new FlowSourceBatchCheckpoint { batchId = operation, policyDescription = "isolated test" };
            };
            Task deadline = Task.Delay(20000);
            Task run = _window.RunCatalogSelectionAsync();
            try
            {
                Assert.That(await Task.WhenAny(entered.Task, deadline), Is.SameAs(entered.Task));
                Assert.That(run.IsCompleted, Is.False);
                Assert.That(_window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Cases), Is.True, "Preparation freezes targets while browsing remains available.");
                Assert.That(_window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Suites), Is.True);
                _window.SelectCatalogRows(new[] { leaves[0].Key, other.sourcePath });
                _window.CheckHighlightedMatches();
                gate.TrySetResult(true);
                Assert.That(await Task.WhenAny(run, deadline), Is.SameAs(run));
                await run;
                Assert.That(calls, Is.EqualTo(1));
                Assert.That(_window.CatalogSelectedKeys, Is.EquivalentTo(new[] { leaves[0].Key, other.sourcePath }));
            }
            catch (OperationCanceledException) { Assert.Fail("Unexpected cancellation of the frozen-target test."); }
            finally
            {
                gate.TrySetResult(true);
                if (!run.IsCompleted) await Task.WhenAny(run, deadline);
                Assert.That(run.IsCompleted, Is.True, "Frozen-target cleanup exceeded the original deadline.");
            }
        }

        private static FlowAction Action(string node, long timeout, string subtitle = "") => new(node, "step", "type", "revision", "{}", "json", "{}", "{}", timeout, 9000, 10, false,
            null, 0, "", "", subtitle);

        [UnityTest]
        public IEnumerator RightMouseGestureSelectsUnselectedCatalogRowsAndPreservesRuntimeBrowsing()
        {
            var file = File("Assets/rightclick.flow.json", "row", "row2", "other");
            file.selection[2].selection.caseId = "other";
            file.validation.document = new FlowSourceDocumentSummary { caseIds = new[] { "case", "other" } };
            _window.SetCatalogExpanded(file.sourcePath, true);
            file.validation.ok = true;
            UseSuiteView();
            _window.SetCatalogExpanded(file.sourcePath, true);
            var snapshot = Snapshot("child");
            snapshot.busy = true;
            snapshot.suite.caseRuns[0].rowId = "row";
            _window.ReadCurrent = () => snapshot;
            _window.AcceptSnapshot(snapshot);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            _window.DiscoverSources = (root, progress, token, scanToken) => Task.FromResult(new FlowSourceDiscoveryResult {
                complete = true, rootDirectory = root, files = new[] { file }
            });
            var scan = _window.ScanFlowSourcesAsync("Assets");
            double scanDeadline = UnityEditor.EditorApplication.timeSinceStartup + 15;
            while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < scanDeadline) yield return null;
            Assert.That(scan.IsCompleted, Is.True);
            Assert.That(scan.IsFaulted || scan.IsCanceled, Is.False);
            _window.SetCatalogExpanded(file.sourcePath, true);
            var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (label, value, rect) => { if (label != null) rects[label] = rect; };
            var opened = new List<FlowManagementWindow.NodeContext>();
            _window.OpenNodeContext = context => opened.Add(context);
            _window.ShowUtility();
            _window.position = new Rect(100, 100, 640, 600);
            string[] labels = { "catalog-row:" + file.sourcePath, "catalog-row:" + file.sourcePath + "\nrow", "当前运行" };
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 15;
            while (labels.Any(label => !rects.ContainsKey(label)) && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            var monitor = _window.rootVisualElement.Q<IMGUIContainer>();
            Assert.That(monitor, Is.Not.Null);
            var inputTrace = new List<string>();
            var draw = monitor.onGUIHandler;
            monitor.onGUIHandler = () => {
                if (Event.current.isMouse || Event.current.type == EventType.ContextClick)
                    inputTrace.Add(Event.current.type + " button=" + Event.current.button + " position=" + Event.current.mousePosition);
                draw();
            };
            foreach (string label in labels)
            {
                Assert.That(rects.ContainsKey(label), Is.True, "Missing rendered target: " + label);
                int before = opened.Count;
                Vector2 point = monitor.LocalToWorld(rects[label].center);
                // Enter through the Editor host's event pipeline, as native window input does.
                // Sending pooled UITK events alone can skip the host's IMGUI forwarding path.
                _window.SendEvent(new Event { type = EventType.MouseDown, button = 1, mousePosition = point });
                _window.SendEvent(new Event { type = EventType.MouseUp, button = 1, mousePosition = point });
                while (opened.Count == before && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(opened.Count, Is.EqualTo(before + 1), "Right mouse must open exactly one menu for " + label
                    + " at " + point + "; delivered IMGUI events: " + string.Join("; ", inputTrace));
                Assert.That(opened.Last().path, Is.Not.Empty);
                if (label.StartsWith("catalog-row:"))
                    Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { label.Substring("catalog-row:".Length) }));
            }
            Assert.That(opened[0].path, Is.EqualTo(file.sourcePath));
            Assert.That(opened[1].path, Does.EndWith("Case: case / Selection: row"));
            Assert.That(opened[2].path, Does.Contain("Suite: suite"));
        }

        [UnityTest]
        public IEnumerator ScanButtonStopsDiscoveryContinuesValidationAndRejectsOldOperationProgress()
        {
            var firstGate = new TaskCompletionSource<FlowSourceDiscoveryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondGate = new TaskCompletionSource<FlowSourceDiscoveryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstFile = File("Assets/wanted.flow.json", "wanted");
            var secondFile = File("Assets/new.flow.yaml", "new");
            firstFile.validation.ok = secondFile.validation.ok = true;
            var pending = new FlowSourceCatalogFile { sourcePath = firstFile.sourcePath, sourceFormat = "json", validationPending = true };
            var invalid = new FlowSourceCatalogFile { sourcePath = "Assets/invalid.flow.yaml", sourceFormat = "yaml",
                validation = new FlowSourceValidationResult { diagnostics = new[] {
                    new FlowSourceDiagnostic { severity = "error", code = "INVALID_TEST_SOURCE", message = "Invalid YAML" } } } };
            IProgress<FlowSourceDiscoveryProgress> oldProgress = null;
            CancellationToken firstToken = default, firstScanToken = default;
            int calls = 0;
            _window.DiscoverSources = (root, progress, token, scanToken) => {
                bool first = ++calls == 1;
                if (first) { oldProgress = progress; firstToken = token; firstScanToken = scanToken; }
                progress.Report(new FlowSourceDiscoveryProgress { discoveredFiles = 2, processedFiles = 0,
                    currentPath = first ? pending.sourcePath : secondFile.sourcePath, file = first ? pending : secondFile });
                if (first) progress.Report(new FlowSourceDiscoveryProgress { discoveredFiles = 2,
                    file = new FlowSourceCatalogFile { sourcePath = invalid.sourcePath, sourceFormat = "yaml", validationPending = true } });
                return first ? firstGate.Task : secondGate.Task;
            };
            _window.ReadCurrent = () => new FlowExecutionService.CurrentSnapshot { initialized = true };
            // OnEnable can restore a retained run before this fixture injects its idle snapshot.
            // These gestures target the catalog, not whichever pane is open in the user's Editor.
            _window.AcceptSnapshot(_window.ReadCurrent());
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
            string scanButton = null;
            _window.ObserveGui = (label, value, rect) => { if (label == "扫描按钮") scanButton = value; };
            _window.ShowUtility();
            _window.position = new Rect(100, 100, 640, 500);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 15;
            Task firstScan = null, secondScan = null;
            try
            {
                firstScan = _window.ScanFlowSourcesAsync("Assets");
                while ((_window.CatalogFiles.Count != 2 || scanButton != "停止扫描 / True")
                    && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(scanButton, Is.EqualTo("停止扫描 / True"), "The stop button must stay enabled while scanning.");
                Assert.That(_window.CatalogFiles.First(), Is.SameAs(pending), "Discovery must be visible before parsing completes.");
                Assert.That(firstScan.IsCompleted, Is.False);
                _window.StopSourceScan();
                Assert.That(firstScanToken.IsCancellationRequested, Is.True);
                Assert.That(firstToken.IsCancellationRequested, Is.False, "Stop discovery must not cancel parsing/validation.");
                Assert.That(_window.ScanningSources, Is.False);
                Assert.That(_window.CatalogBusy, Is.True, "The original validation queue must retain ownership until drained.");
                Assert.That(firstScan.IsCompleted, Is.False);
                Assert.That(_window.CatalogFiles, Has.Count.EqualTo(2));
                Assert.That(_window.CatalogNotice, Does.Contain("扫描已停止").And.Contain("继续读取"));
                _window.Repaint();
                while (scanButton != "读取中… / False" && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(scanButton, Is.EqualTo("读取中… / False"));
                oldProgress.Report(new FlowSourceDiscoveryProgress { discoveredFiles = 2, processedFiles = 1,
                    currentPath = firstFile.sourcePath, file = firstFile, discoveryComplete = true });
                oldProgress.Report(new FlowSourceDiscoveryProgress { discoveredFiles = 2, processedFiles = 2,
                    currentPath = invalid.sourcePath, file = invalid, discoveryComplete = true });
                while (_window.CatalogFiles.Any(file => file.validationPending)
                    && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(_window.CatalogFiles.First(), Is.SameAs(firstFile), "Completed parsing must replace the existing placeholder after Stop.");
                Assert.That(_window.CatalogFiles.Last(), Is.SameAs(invalid), "Invalid sources remain visible with their failure.");
                Assert.That(firstScan.IsCompleted, Is.False);
                firstGate.TrySetResult(new FlowSourceDiscoveryResult { scanStopped = true, files = new[] { firstFile, invalid } });
                while (!firstScan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(firstScan.IsCompleted, Is.True);
                Assert.That(firstScan.IsFaulted || firstScan.IsCanceled, Is.False);
                Assert.That(_window.CatalogBusy, Is.False);
                Assert.That(_window.CatalogNotice, Does.Contain("读取完成").And.Contain("不完整"));
                _window.SelectCatalogRows(new[] { firstFile.sourcePath });
                Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { firstFile.sourcePath }));
                _window.Repaint();
                while (scanButton != "扫描用例 / True" && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(scanButton, Is.EqualTo("扫描用例 / True"));

                secondScan = _window.ScanFlowSourcesAsync("Assets");
                oldProgress.Report(new FlowSourceDiscoveryProgress { file = File("Assets/late.flow.json", "late") });
                while (_window.CatalogFiles.Count == 0 && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                yield return null;
                Assert.That(_window.CatalogFiles, Is.EqualTo(new[] { firstFile, invalid }), "A replacement scan keeps the published snapshot until completion.");
                Assert.That(_window.ScanningSources, Is.True);
                Assert.That(secondScan.IsCompleted, Is.False);
                secondGate.TrySetResult(new FlowSourceDiscoveryResult { complete = true, files = new[] { secondFile } });
                while (!secondScan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(secondScan.IsCompleted, Is.True);
                Assert.That(secondScan.IsFaulted || secondScan.IsCanceled, Is.False);
                Assert.That(_window.CatalogFiles.Single(), Is.SameAs(secondFile), "Only the current scan can publish its replacement; old progress must not add late rows.");
                Assert.That(_window.CatalogBusy, Is.False);
                Assert.That(_window.CatalogNotice, Does.Contain("用例读取完成"));
            }
            finally
            {
                _window.StopSourceScan();
                firstGate.TrySetResult(new FlowSourceDiscoveryResult());
                secondGate.TrySetResult(new FlowSourceDiscoveryResult());
            }
        }

        private sealed class DirectProgress : IProgress<FlowSourceDiscoveryProgress>
        {
            private readonly Action<FlowSourceDiscoveryProgress> _report;
            internal DirectProgress(Action<FlowSourceDiscoveryProgress> report) => _report = report;
            public void Report(FlowSourceDiscoveryProgress value) => _report(value);
        }

        [Test]
        public async Task StoppedDiscoveryDrainsEveryDiscoveredFileWithTheLiveValidationToken()
        {
            string project = Path.Combine(Path.GetTempPath(), "upilot-flow-discovery-" + Guid.NewGuid().ToString("N"));
            using var operationCts = new CancellationTokenSource();
            using var scanCts = new CancellationTokenSource();
            using var deadlineCts = new CancellationTokenSource();
            var deadline = Task.Delay(15000, deadlineCts.Token);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource<FlowSourceCatalogFile>(TaskCreationOptions.RunContinuationsAsynchronously);
            var discovered = new ConcurrentQueue<string>();
            var inspected = new List<string>();
            var reports = new ConcurrentQueue<FlowSourceDiscoveryProgress>();
            Task<FlowSourceDiscoveryResult> operation = null;
            int codeDiscoveryCalls = 0;
            try
            {
                await Task.Run(() => {
                    Directory.CreateDirectory(Path.Combine(project, "Assets"));
                    foreach (string name in new[] { "one.flow.json", "two.flow.yaml", "three.flow.json", "ordinary.yaml" })
                        System.IO.File.WriteAllText(Path.Combine(project, "Assets", name), "{}");
                });
                var progress = new DirectProgress(item => {
                    reports.Enqueue(item);
                    if (item.file?.validationPending != true) return;
                    discovered.Enqueue(item.file.sourcePath);
                    if (discovered.Count == 2) scanCts.Cancel();
                });
                operation = FlowExecutionService.DiscoverFlowSourcesAsyncCore(project, "Assets", progress, operationCts.Token,
                    scanCts.Token, (path, token) => {
                        Assert.That(token.IsCancellationRequested, Is.False);
                        inspected.Add(path);
                        if (inspected.Count == 1) { started.TrySetResult(true); return gate.Task; }
                        // A failed source is still a processed source and must remain in the catalog.
                        return Task.FromResult(new FlowSourceCatalogFile { sourcePath = path,
                            validation = new FlowSourceValidationResult { ok = false } });
                    }, () => { codeDiscoveryCalls++; return Array.Empty<FlowSourceCatalogFile>(); });
                await Task.WhenAny(started.Task, deadline);
                Assert.That(started.Task.IsCompleted, Is.True, "The real discovery pipeline must reach a suspended inspection.");
                Assert.That(scanCts.IsCancellationRequested, Is.True);
                Assert.That(operationCts.IsCancellationRequested, Is.False);
                Assert.That(operation.IsCompleted, Is.False, "Stop discovery must not terminate the suspended parser.");
                Assert.That(discovered, Has.Count.EqualTo(2));
                Assert.That(codeDiscoveryCalls, Is.Zero, "Stop must also prevent new C# declaration discovery.");
                gate.TrySetResult(File(inspected[0], "row"));
                await Task.WhenAny(operation, deadline);
                Assert.That(operation.IsCompleted, Is.True, "Parsing must drain within the original observation budget.");
                var result = await operation;
                Assert.That(result.scanStopped, Is.True);
                Assert.That(result.complete, Is.False);
                Assert.That(inspected, Is.EquivalentTo(discovered));
                Assert.That(result.files.Select(file => file.sourcePath), Is.EquivalentTo(discovered));
                Assert.That(result.files.All(file => !file.validationPending), Is.True);
                Assert.That(result.files.Last().validation.ok, Is.False);
                Assert.That(reports.Last().processedFiles, Is.EqualTo(2));
            }
            finally
            {
                gate.TrySetResult(File("released", "row"));
                operationCts.Cancel();
                if (operation != null) await Task.WhenAny(operation, deadline);
                if (operation == null || operation.IsCompleted)
                    await Task.Run(() => { if (Directory.Exists(project)) Directory.Delete(project, true); });
                else Debug.LogError("Flow discovery test did not terminate; retained temporary sources: " + project);
                deadlineCts.Cancel();
            }
        }

        [Test]
        public async Task WholeOperationCancellationStillCancelsSuspendedSourceInspection()
        {
            string project = Path.Combine(Path.GetTempPath(), "upilot-flow-cancel-" + Guid.NewGuid().ToString("N"));
            using var operationCts = new CancellationTokenSource();
            using var deadlineCts = new CancellationTokenSource();
            var deadline = Task.Delay(15000, deadlineCts.Token);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource<FlowSourceCatalogFile>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancellation = operationCts.Token.Register(() => gate.TrySetCanceled());
            Task<FlowSourceDiscoveryResult> operation = null;
            try
            {
                await Task.Run(() => {
                    Directory.CreateDirectory(Path.Combine(project, "Assets"));
                    System.IO.File.WriteAllText(Path.Combine(project, "Assets", "cancel.flow.json"), "{}");
                });
                operation = FlowExecutionService.DiscoverFlowSourcesAsyncCore(project, "Assets", null,
                    operationCts.Token, CancellationToken.None, (path, token) => {
                        started.TrySetResult(true); return gate.Task;
                    }, () => Array.Empty<FlowSourceCatalogFile>());
                await Task.WhenAny(started.Task, deadline);
                Assert.That(started.Task.IsCompleted, Is.True);
                Assert.That(operation.IsCompleted, Is.False);
                operationCts.Cancel();
                await Task.WhenAny(operation, deadline);
                Assert.That(operation.IsCompleted, Is.True);
                bool canceled = false;
                try { await operation; }
                catch (OperationCanceledException) { canceled = true; }
                Assert.That(canceled, Is.True, "Closing/canceling the entire owner must still terminate parsing.");
            }
            finally
            {
                operationCts.Cancel();
                if (operation != null) await Task.WhenAny(operation, deadline);
                if (operation == null || operation.IsCompleted)
                    await Task.Run(() => { if (Directory.Exists(project)) Directory.Delete(project, true); });
                else Debug.LogError("Flow cancellation test did not terminate; retained temporary sources: " + project);
                deadlineCts.Cancel();
            }
        }

        private static FlowPlan ContextPlan(string hash, params (string Case, string Row)[] selections) => new("clipboard",
            selections.Select(row => row.Case).Distinct().Select(id => new FlowCase(id, "{}", "{}", null, null, 1000)),
            new FlowSuite(selections.Select(row => new FlowCaseSelection(row.Row, row.Case, "{}", 1000))),
            "{}", "{}", "{}", 10000, 10000, "{}", hash);

        [Test]
        public void CatalogContextSeparatesSourcesCasesAndSelectionsAndFreezesFailureDetails()
        {
            var first = File("Assets/first.flow.json", "one", "two");
            var second = File("Assets/second.flow.yaml", "one");
            var sourceOne = new FlowSourceValidationResult { sourcePath = first.sourcePath,
                compiledPlan = ContextPlan("first", ("case", "one"), ("case", "two")) };
            var sourceTwo = new FlowSourceValidationResult { sourcePath = second.sourcePath,
                compiledPlan = ContextPlan("second", ("case", "one")) };
            var merged = new FlowSourceValidationResult { compiledPlan = ContextPlan("merged",
                ("file0000_case", "file0000_one"), ("file0000_case", "file0000_two"), ("file0001_case", "file0001_one")) };
            _window.RememberCatalogRunSources("op", merged, new[] { sourceOne, sourceTwo });
            var snapshot = Snapshot("child");
            snapshot.acceptedPlan = merged.compiledPlan; snapshot.suite.planHash = "merged";
            snapshot.suite.caseRuns = new[] {
                new FlowStepSuiteCaseResult { caseId = "file0000_case", rowId = "file0000_one", runId = "child",
                    finishedAtUtcMs = 20, status = "Failed", errorCode = "ASSERT", detail = "Expected 3, actual 2" },
                new FlowStepSuiteCaseResult { caseId = "file0000_case", rowId = "file0000_two", runId = "two",
                    finishedAtUtcMs = 30, status = "Succeeded" },
                new FlowStepSuiteCaseResult { caseId = "file0001_case", rowId = "file0001_one", runId = "other",
                    finishedAtUtcMs = 40, status = "Failed", detail = "Other file failure" }
            };
            snapshot.run.terminal = true;
            snapshot.run.error = new FlowStepError { code = "ASSERT", diagnostic = "Original stack trace" };
            snapshot.run.steps.Add(new FlowStepRecord { instanceId = "child/0", stage = "Completed", outcome = FlowStepStatus.Failed,
                error = new FlowStepError { code = "ASSERT", message = "Expected 3, actual 2", diagnostic = "Step stack trace" } });
            var leaf = _window.CreateCatalogContext(first, "case", "one", snapshot);
            Assert.That(leaf.path, Is.EqualTo("Assets/first.flow.json / Case: case / Selection: one"));
            Assert.That(leaf.resultJson, Does.Contain("Expected 3, actual 2").And.Contain("Original stack trace").And.Contain("Step stack trace"));
            Assert.That(leaf.resultJson, Does.Not.Contain("Other file failure").And.Not.Contain("file0000_two"));
            var group = _window.CreateCatalogContext(first, "case", null, snapshot);
            Assert.That(group.resultJson, Does.Contain("file0000_two").And.Not.Contain("Other file failure"));
            Assert.That(_window.CreateCatalogContext(second, "case", "one", snapshot).resultJson, Does.Contain("Other file failure"));
            snapshot.suite.caseRuns[0].detail = "Changed after menu opened";
            Assert.That(leaf.resultJson, Does.Not.Contain("Changed after menu opened"));
            snapshot.suite.operationId = "another-operation";
            Assert.That(_window.CreateCatalogContext(first, "case", "one", snapshot).resultJson, Is.Null,
                "An old submission's source association must never be used for another operation.");
        }

        [Test]
        public void ContextDisablesMissingRunningAndUnknownResultsButKeepsTerminalSuiteFailure()
        {
            var file = File("Assets/unrun.flow.json", "row");
            Assert.That(_window.CreateCatalogContext(file, "case", "row", null).resultJson, Is.Null);
            var snapshot = Snapshot("child");
            Assert.That(_window.CreateRuntimeContext(snapshot, snapshot.suite.caseRuns[0]).resultJson, Is.Null);
            snapshot.suite.terminal = true; snapshot.suite.status = "Failed";
            snapshot.suite.errorCode = "BEFORE_FIRST_CASE"; snapshot.suite.detail = "Could not initialize fixture";
            Assert.That(_window.CreateRuntimeContext(snapshot).resultJson, Does.Contain("BEFORE_FIRST_CASE").And.Contain("Could not initialize fixture"));
            snapshot.error = "snapshot unavailable";
            Assert.That(_window.CreateRuntimeContext(snapshot).resultJson, Is.Null);
        }

        [Test]
        public void ContextUsesAcceptedSourceMapAfterWindowReopensWithoutConfusingIdenticalCaseIds()
        {
            var file = File("Assets/second.flow.yaml", "row");
            var snapshot = Snapshot("child");
            snapshot.acceptedPlan = new FlowPlan("merged", new[] { new FlowCase("file0001_case", "{}", "{}", null, null, 1000) },
                new FlowSuite(new[] { new FlowCaseSelection("file0001_row", "file0001_case", "{}", 1000) }), "{}", "{}",
                "{\"selection[0]\":{\"sourcePath\":\"Assets/second.flow.yaml\"}}", 1000, 1000, "{}", "hash");
            snapshot.suite.planHash = "hash";
            var item = snapshot.suite.caseRuns[0]; item.caseId = "file0001_case"; item.rowId = "file0001_row";
            item.status = "TimedOut"; item.finishedAtUtcMs = 30; item.detail = "Step deadline exceeded";
            Assert.That(_window.CreateCatalogContext(file, "case", "row", snapshot).resultJson, Does.Contain("Step deadline exceeded"));
            Assert.That(_window.CreateCatalogContext(File("Assets/first.flow.json", "row"), "case", "row", snapshot).resultJson, Is.Null);
            var runtime = _window.CreateRuntimeContext(snapshot, item);
            Assert.That(runtime.path, Does.StartWith(file.sourcePath + " / Case: case / Selection: row"));
            Assert.That(runtime.sources.Single().sourcePath, Is.EqualTo(file.sourcePath));
        }

        [Test]
        public void CSharpContextKeepsDeclarationIdentityWithoutConstructingAPlan()
        {
            var source = new FlowSourceCatalogFile { sourcePath = "csharp:Assembly/Type/Build()", pending = true,
                csharpSource = new FlowCSharpPlanSource { typeName = "Type", methodName = "Build", assemblyName = "Assembly" } };
            var context = _window.CreateCatalogContext(source, "", null, null);
            Assert.That(context.path, Is.EqualTo(source.sourcePath));
            Assert.That(context.sources.Single().csharpSource.methodName, Is.EqualTo("Build"));
            Assert.That(context.resultJson, Is.Null);
            Assert.That(FlowManagementWindow.AbsoluteSourceFilePath(Path.GetTempPath(), "Assets/case.flow.json"),
                Is.EqualTo(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Assets/case.flow.json"))));
        }

        [TestCase("FLOW_V2_SAFETY_RELEASE_UNVERIFIED")]
        [TestCase("FLOW_V2_RESTORE_UNVERIFIED")]
        public void RunSelectionShowsExecutorFailureWithoutWeakeningAdmission(string error)
        {
            var snapshot = new FlowExecutionService.CurrentSnapshot { error = error, busy = true };
            Assert.That(FlowManagementWindow.RunSelectionBlockedReason(snapshot, false, false, 1), Does.Contain(error));
            Assert.That(FlowManagementWindow.ExecutionStatusContent(snapshot).text, Does.Contain("执行器异常"));
            Assert.That(FlowManagementWindow.ExecutionStatusContent(snapshot).tooltip, Does.Contain(error));
            snapshot.error = "";
            Assert.That(FlowManagementWindow.RunSelectionBlockedReason(snapshot, false, false, 1), Does.Contain("初始化"));
            snapshot.initialized = true;
            Assert.That(FlowManagementWindow.RunSelectionBlockedReason(snapshot, false, false, 1), Does.Contain("忙碌"));
            snapshot.busy = false;
            Assert.That(FlowManagementWindow.RunSelectionBlockedReason(snapshot, false, false, 1), Is.Empty);
            Assert.That(FlowManagementWindow.RunSelectionBlockedReason(snapshot, false, false, 0), Does.Contain("选择"));
            Assert.That(FlowManagementWindow.RunSelectionBlockedReason(snapshot, false, true, 1), Does.Contain("根目录"));
            Assert.That(FlowManagementWindow.RunSelectionBlockedReason(snapshot, true, false, 1), Does.Contain("加载测试用例"));
        }

        [UnityTest]
        public IEnumerator GlobalExecutionStatusAndTabFollowTheSnapshotBelowBothPanes()
        {
            var running = Snapshot("running");
            var canceling = Snapshot("canceling");
            canceling.suite.cancelRequested = true;
            var passed = Snapshot("passed");
            passed.busy = false; passed.suite.terminal = true; passed.suite.status = "Succeeded";
            var failed = Snapshot("failed");
            failed.busy = false; failed.suite.terminal = true; failed.suite.status = "Failed";
            var states = new[] {
                (Snapshot: new FlowExecutionService.CurrentSnapshot { initialized = true }, Text: "执行器空闲"),
                (Snapshot: new FlowExecutionService.CurrentSnapshot { error = "STEP_SERVICE_INITIALIZING" }, Text: "正在读取状态"),
                (Snapshot: new FlowExecutionService.CurrentSnapshot { initialized = true, error = "read failed", hasResettableWork = true, suite = running.suite }, Text: "运行状态未知"),
                (Snapshot: new FlowExecutionService.CurrentSnapshot { initialized = true, busy = true }, Text: "执行器忙碌 · 暂无活动用例"),
                (Snapshot: running, Text: "运行中 · case"),
                (Snapshot: canceling, Text: "取消并清理中 · case"),
                (Snapshot: passed, Text: "执行器空闲 · 上次运行：通过"),
                (Snapshot: failed, Text: "执行器空闲 · 上次运行：失败")
            };
            var current = states[0].Snapshot;
            _window.ReadCurrent = () => current;
            string rowText = null, tab = null;
            Rect statusRect = default, searchRect = default, bar = default, split = default, title = default, toolbar = default, primary = default;
            string primaryState = null;
            _window.ObserveGui = (label, value, rect) => {
                if (label == "当前运行") { rowText = value; statusRect = rect; }
                if (label == "用例筛选") searchRect = rect;
                if (label == "运行页签") tab = value;
                if (label == "底部状态栏") bar = rect;
                if (label == "工作区分割线") split = rect;
                if (label == "详情标题") title = rect;
                if (label == "全局工具栏") toolbar = rect;
                if (label == "执行主按钮") { primary = rect; primaryState = value; }
            };
            _window.ShowUtility();
            _window.position = new Rect(100, 100, 640, 500);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 15;
            foreach (var state in states)
            {
                current = state.Snapshot;
                _window.AcceptSnapshot(current);
                _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog);
                rowText = null;
                _window.Repaint();
                while ((rowText == null || !rowText.Contains(state.Text)) && UnityEditor.EditorApplication.timeSinceStartup < deadline)
                    yield return null;
                Assert.That(rowText, Does.Contain(state.Text));
                Assert.That(statusRect.height, Is.InRange(1, UnityEditor.EditorGUIUtility.singleLineHeight + 4));
                Assert.That(tab, Is.EqualTo(ReferenceEquals(current, running) ? "运行中" : "本次运行"), "Browsing the catalog must not name the run tab.");
                Assert.That(statusRect.yMin, Is.GreaterThan(searchRect.yMax));
                Assert.That(toolbar.xMin, Is.EqualTo(0).Within(1)); Assert.That(toolbar.yMin, Is.EqualTo(0).Within(1));
                Assert.That(toolbar.width, Is.EqualTo(bar.width).Within(1));
                float nativeHeight = UnityEditor.EditorStyles.toolbar.fixedHeight;
                Assert.That(toolbar.height, Is.EqualTo(Mathf.CeilToInt(nativeHeight > 0 ? nativeHeight : UnityEditor.EditorGUIUtility.singleLineHeight + 2)));
                Assert.That(bar.height, Is.EqualTo(24f));
                Assert.That(split.yMin, Is.EqualTo(toolbar.yMax).Within(1));
                Assert.That(title.yMin, Is.InRange(toolbar.yMax - 1, toolbar.yMax + 6));
                Assert.That(primary.x, Is.InRange(0f, 6f)); Assert.That(primary.yMax, Is.LessThanOrEqualTo(toolbar.yMax + 1));
                Assert.That(primaryState, Does.Match("^(RunSelected|RunFiltered|Preparing|StopRun|StopBatch|Reset|Busy) / (True|False)$"));
                if (ReferenceEquals(current, states[2].Snapshot)) Assert.That(primaryState, Is.EqualTo("Reset / True"));
                if (ReferenceEquals(current, states[3].Snapshot)) Assert.That(primaryState, Is.EqualTo("Busy / False"));
                if (ReferenceEquals(current, states[4].Snapshot)) Assert.That(primaryState, Is.EqualTo("StopRun / True"));
                Assert.That(bar.xMin, Is.EqualTo(0).Within(1));
                Assert.That(bar.width, Is.EqualTo(_window.rootVisualElement.Q<IMGUIContainer>().contentRect.width).Within(1));
                Assert.That(split.yMax, Is.EqualTo(bar.yMin).Within(1));
                Assert.That(FlowManagementWindow.CanInspectExecution(current), Is.EqualTo(state.Snapshot.suite != null && string.IsNullOrEmpty(state.Snapshot.error)));
            }
            Assert.That(_window.InspectedRunId, Is.Empty, "Global status must not replace the catalog browsing selection.");
        }

        [Test]
        public void TabDoesNotMistakePendingCleanupOrRetainedHistoryForRunning()
        {
            var snapshot = Snapshot("live");
            Assert.That(FlowManagementWindow.ShowRunningTab(snapshot), Is.True);
            snapshot.requestPending = true;
            Assert.That(FlowManagementWindow.ShowRunningTab(snapshot), Is.False);
            snapshot.requestPending = false; snapshot.suite.stage = "Finalizing";
            Assert.That(FlowManagementWindow.ShowRunningTab(snapshot), Is.False);
            snapshot = new FlowExecutionService.CurrentSnapshot { initialized = true, sourceBatch = new FlowSourceBatchCheckpoint { batchId = "between-cases" } };
            Assert.That(FlowManagementWindow.ShowRunningTab(snapshot), Is.True, "An active batch between instances is still running.");
            snapshot.sourceBatch.cancelRequested = true;
            Assert.That(FlowManagementWindow.ShowRunningTab(snapshot), Is.False);
            snapshot.sourceBatch.cancelRequested = false; snapshot.sourceBatch.terminal = true;
            Assert.That(FlowManagementWindow.ShowRunningTab(snapshot), Is.False);
            snapshot.sourceBatch.terminal = false; snapshot.responsibility = new FlowResponsibilitySnapshot { executionBlocked = true };
            Assert.That(FlowManagementWindow.ShowRunningTab(snapshot), Is.False);
            snapshot.responsibility = null; snapshot.error = "unavailable";
            Assert.That(FlowManagementWindow.ShowRunningTab(snapshot), Is.False);
        }

        [UnityTest]
        public IEnumerator ExecutionSlotFallsBackToFilteredScopeAndStopsGracefully()
        {
            var file = PreviewCatalog("Assets/execution-slot.flow.json", MultiCasePreview);
            Task scan = LoadCatalog(file);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 20;
            while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.IsCompleted && !scan.IsFaulted && !scan.IsCanceled, Is.True);
            _window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Cases);
            var idle = new FlowExecutionService.CurrentSnapshot { initialized = true };
            var running = Snapshot("slot-running");
            _window.ReadCurrent = () => idle;
            _window.AcceptSnapshot(idle);
            var values = new Dictionary<string, string>(); var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (key, value, rect) => { if (key != null) { values[key] = value; rects[key] = rect; } };
            UnityEditor.GenericMenu shown = null; Rect anchor = default;
            _window.ShowToolbarMenu = (menu, rect) => { shown = menu; anchor = rect; };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 700);
            IEnumerator Paint()
            {
                values.Clear(); rects.Clear(); _window.Repaint();
                while (!rects.ContainsKey("执行主按钮") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(rects.ContainsKey("执行主按钮"), Is.True);
            }
            void Click(string key)
            {
                var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(rects[key].center);
                _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = point });
                _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = point });
            }
            yield return Paint();
            Assert.That(values["执行主按钮"], Does.StartWith("RunFiltered / True"), "An empty selection falls back to the filtered scope.");
            Assert.That(values["运行所选"], Does.StartWith("运行全部 / False"));
            Click("执行主按钮");
            Assert.That(shown, Is.Not.Null, "The fallback primary asks for confirmation instead of starting immediately.");
            Assert.That(anchor, Is.EqualTo(rects["执行主按钮"]));
            var tree = FlowManagementWindow.BuildCatalogTree(file);
            _window.SelectCatalogRows(new[] { tree.Children[0].Key });
            yield return Paint();
            Assert.That(values["执行主按钮"], Does.StartWith("RunSelected / True"), "A selection takes precedence over the filtered scope.");
            _window.ReadCurrent = () => running;
            _window.AcceptSnapshot(running);
            yield return Paint();
            Assert.That(values["执行主按钮"], Is.EqualTo("StopRun / True"));
            int cancels = 0;
            _window.SubmitCancel = (suite, operation) => { cancels++; return ""; };
            Click("执行主按钮");
            Assert.That(cancels, Is.EqualTo(1), "The primary stop requests the graceful cancel path, not the hard reset.");
        }

        [UnityTest]
        public IEnumerator DividerDragsAndResetsWithoutChangingRunOrItsTitle()
        {
            var active = Snapshot("layout");
            _window.ReadCurrent = () => active; _window.AcceptSnapshot(active);
            var rects = new Dictionary<string, Rect>(); var values = new Dictionary<string, string>();
            _window.ObserveGui = (key, text, rect) => { if (key != null) { rects[key] = rect; values[key] = text; } };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 600);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 15;
            IEnumerator Paint()
            {
                rects.Clear(); values.Clear(); _window.Repaint();
                while (!rects.ContainsKey("底部状态栏") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(rects.ContainsKey("底部状态栏"), Is.True, "Expected a complete workspace repaint.");
            }
            void Mouse(EventType type, Vector2 at, int clicks = 1) => _window.SendEvent(new Event {
                type = type, mousePosition = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(at), button = 0, clickCount = clicks });
            yield return Paint();
            var origin = rects["工作区分割线"]; var bar = rects["底部状态栏"]; var tab = rects["运行页签"];
            var fixedControls = new[] { "执行主按钮", "执行菜单", "查看结果", "全局更多" };
            var originalControls = fixedControls.Select(key => rects[key]).ToArray();
            for (int i = 1; i < originalControls.Length; i++) Assert.That(originalControls[i].xMin, Is.GreaterThanOrEqualTo(originalControls[i - 1].xMax));
            var toolbar = rects["全局工具栏"];
            Assert.That(originalControls.Select(r => r.width), Is.EqualTo(new float[] { 144, 22, 82, 51 }));
            Assert.That(originalControls.All(r => r.yMin == toolbar.yMin && r.yMax == toolbar.yMax), Is.True);
            for (int i = 0; i < originalControls.Length - 1; i++)
                Assert.That(originalControls[i].xMax, Is.EqualTo(originalControls[i + 1].xMin),
                    $"{fixedControls[i]} and {fixedControls[i + 1]} must share a boundary, without a gap revealing two borders.");
            var style = _window.GlobalToolbarButtonStyle;
            var native = UnityEditor.EditorStyles.toolbarButton;
            Assert.That(style, Is.Not.SameAs(native));
            Assert.That(style.fontSize, Is.EqualTo(12));
            var caption = style.CalcSize(new GUIContent("查看结果"));
            Assert.That(caption.x, Is.LessThanOrEqualTo(originalControls[2].width));
            Assert.That(caption.y, Is.LessThanOrEqualTo(toolbar.height));
            var aboveSplit = new Vector2(origin.center.x, toolbar.center.y);
            Mouse(EventType.MouseDown, aboveSplit); Mouse(EventType.MouseDrag, aboveSplit + Vector2.right * 80);
            Mouse(EventType.MouseUp, aboveSplit + Vector2.right * 80); yield return Paint();
            Assert.That(rects["工作区分割线"], Is.EqualTo(origin), "The divider is not interactive over the toolbar.");
            Mouse(EventType.MouseDown, origin.center); Mouse(EventType.MouseDrag, origin.center + Vector2.right * 80);
            Mouse(EventType.MouseUp, origin.center + Vector2.right * 80); yield return Paint();
            Assert.That(rects["工作区分割线"].x, Is.EqualTo(origin.x + 80).Within(2));
            Assert.That(fixedControls.Select(key => rects[key]), Is.EqualTo(originalControls));
            Assert.That(rects["底部状态栏"], Is.EqualTo(bar));
            var handle = rects["工作区分割线"].center;
            Mouse(EventType.MouseDown, handle, 2); Mouse(EventType.MouseUp, handle, 2); yield return Paint();
            Assert.That(rects["工作区分割线"].x, Is.EqualTo(origin.x).Within(1));
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog); yield return Paint();
            Assert.That(values["运行页签"], Is.EqualTo("运行中"));
            Mouse(EventType.MouseDown, tab.center); Mouse(EventType.MouseUp, tab.center); yield return Paint();
            Assert.That(_window.CurrentRunnerPane, Is.EqualTo(FlowManagementWindow.RunnerPane.Run));
            active.busy = false; active.suite.terminal = true; active.suite.status = "Succeeded"; _window.AcceptSnapshot(active); yield return Paint();
            Assert.That(values["运行页签"], Is.EqualTo("本次运行"));
            Assert.That(rects["运行页签"].width, Is.EqualTo(tab.width));
            Assert.That(_window.CurrentRunnerPane, Is.EqualTo(FlowManagementWindow.RunnerPane.Run));
            active.responsibility = new FlowResponsibilitySnapshot { executionBlocked = true, blockingReason = "fixture-block" };
            _window.AcceptSnapshot(active); yield return Paint();
            Assert.That(values["阻塞原因"], Is.EqualTo("fixture-block"));
            Assert.That(values["执行主按钮"], Does.StartWith("RunSelected / False"));
            Assert.That(values.ContainsKey("停止按钮"), Is.False);
            active.hasResettableWork = true; _window.AcceptSnapshot(active); yield return Paint();
            Assert.That(values["执行主按钮"], Does.StartWith("Reset / True"));
            Assert.That(values["停止按钮"], Is.EqualTo("True"));
            var resetControls = fixedControls.Select(key => rects[key]).ToArray();
            Assert.That(resetControls[0].position, Is.EqualTo(originalControls[0].position));
            Assert.That(resetControls[0].width, Is.EqualTo(144), "The execution slot keeps its width across run, stop and reset states.");
            var diagnosis = rects["诊断中心入口"].center;
            Mouse(EventType.MouseDown, diagnosis); Mouse(EventType.MouseUp, diagnosis); yield return Paint();
            Assert.That(values["详情标题"], Is.EqualTo("诊断中心"));
            var status = rects["当前运行"].center;
            Mouse(EventType.MouseDown, status); Mouse(EventType.MouseUp, status); yield return Paint();
            Assert.That(values["详情标题"], Is.EqualTo("诊断中心"),
                "The status text is informational and must not open run details.");
            Assert.That(rects["运行详情入口"].width, Is.GreaterThan(1));
            var runDetails = rects["运行详情入口"].center;
            Mouse(EventType.MouseDown, runDetails); Mouse(EventType.MouseUp, runDetails); yield return Paint();
            Assert.That(values["详情标题"], Is.EqualTo("运行详情"));
            Assert.That(values["执行主按钮"], Does.StartWith("Reset / True"));
            Assert.That(fixedControls.Select(key => rects[key]), Is.EqualTo(resetControls));
            Assert.That(rects["底部状态栏"], Is.EqualTo(bar));
        }

        [Test]
        public void ToolbarReportUsesTheWholeSubmissionNeverAChildOrPreviousResult()
        {
            var snapshot = Snapshot("child");
            var suite = snapshot.suite; suite.terminal = true; suite.reportOutcome = "Written"; suite.reportDirectory = "suite-dir";
            var suiteReport = new FlowReportArtifact { referenceVersion = 1, recordType = "suiteResult", suiteRunId = suite.suiteRunId, path = "suite-file" };
            suite.artifacts = new[] { suiteReport };
            var batch = snapshot.sourceBatch = new FlowSourceBatchCheckpoint { batchId = "batch", operationId = "parent", outputDirectory = "batch-dir",
                reportPath = "batch-file", reportOutcome = "Pending", items = Array.Empty<FlowSourceBatchItem>() };
            suite.operationId = "parent/item";
            FlowManagementWindow.ToolbarReport Target() => FlowManagementWindow.CurrentToolbarReport(snapshot);
            Assert.That(Target().DirectoryPath, Is.EqualTo("batch-dir")); Assert.That(Target().HasDeclaredFile, Is.False); Assert.That(Target().Export, Is.Null);
            batch.terminal = true; batch.reportOutcome = "Unverified";
            Assert.That(Target().FilePath, Is.Null, "An unverified batch must not expose the written child Suite.");
            batch.reportOutcome = "Written";
            var footer = batch.reportSummary = new FlowReportArtifact { referenceVersion = 1, recordType = "batchResult", executionCommit = "batch", path = "batch-file" };
            Assert.That(Target().FilePath, Is.EqualTo("batch-file")); Assert.That(Target().Export, Is.SameAs(footer));
            footer.executionCommit = "other"; Assert.That(Target().Export, Is.Null);
            suite.operationId = "unrelated"; Assert.That(Target().Export, Is.SameAs(suiteReport)); Assert.That(Target().FilePath, Is.EqualTo("suite-file"));
            Assert.That(FlowManagementWindow.CurrentToolbarReport(snapshot, FlowManagementWindow.RunSessionKey(snapshot)).HasDeclaredFile, Is.False);
            snapshot.requestPending = true; Assert.That(Target().HasDeclaredFile, Is.False, "Do not advertise the last report for a new pending submission.");
            snapshot.requestPending = false; suiteReport.suiteRunId = "foreign"; Assert.That(Target().FilePath, Is.Null);
            suite.artifacts = new[] { new FlowReportArtifact { kind = "suiteSummary", path = "legacy.json" } };
            Assert.That(Target().FilePath, Is.EqualTo("legacy.json")); Assert.That(Target().Export, Is.Null);
            snapshot.suite = null; snapshot.sourceBatch = null; snapshot.run.terminal = true; snapshot.run.reportOutcome = "Written";
            snapshot.run.artifacts = new[] { new FlowReportArtifact { kind = "summary", path = "standalone.json" } };
            Assert.That(Target().FilePath, Is.EqualTo("standalone.json")); Assert.That(Target().Export, Is.Null);
            snapshot.error = "read failed"; Assert.That(Target().HasDeclaredFile, Is.False);
        }

        [Test]
        public async Task ToolbarReportLocationOpensOnlyExistingDeclaredFilesAndDirectories()
        {
            await Task.Run(() => {
                string dir = Path.Combine(_cacheProject, "run"), file = Path.Combine(dir, "report.jsonl");
                var report = new FlowManagementWindow.ToolbarReport("fixture", "run", "run/report.jsonl", null);
                (string path, bool file) Find(FlowManagementWindow.ReportCommand action) => FlowManagementWindow.FindReportLocation(_cacheProject, report, action);
                Assert.That(Find(FlowManagementWindow.ReportCommand.AllRuns).path, Is.Null);
                Assert.That(Find(FlowManagementWindow.ReportCommand.Open).path, Is.Null); Assert.That(Directory.Exists(dir), Is.False);
                Directory.CreateDirectory(dir);
                Assert.That(Find(FlowManagementWindow.ReportCommand.Open).path, Is.Null, "A directory alone cannot enable or open the primary action.");
                Assert.That(Find(FlowManagementWindow.ReportCommand.CopyPath).path, Is.Null);
                Assert.That(Find(FlowManagementWindow.ReportCommand.Export).path, Is.Null);
                System.IO.File.WriteAllText(file, "fixture");
                Assert.That(Find(FlowManagementWindow.ReportCommand.Open), Is.EqualTo((file, true)));
                Assert.That(Find(FlowManagementWindow.ReportCommand.CopyPath).path, Is.EqualTo(file));
                System.IO.File.Delete(file);
                Assert.That(Find(FlowManagementWindow.ReportCommand.Open).path, Is.Null, "Retention must not redirect the current button to a folder.");
                string history = Directory.CreateDirectory(Path.Combine(_cacheProject, UPilotOutputPaths.FlowReports)).FullName;
                Assert.That(Find(FlowManagementWindow.ReportCommand.AllRuns), Is.EqualTo((history, false)));
                report = new FlowManagementWindow.ToolbarReport("fixture", "run", "../unrelated.json", null);
                Assert.Throws<InvalidDataException>(() => Find(FlowManagementWindow.ReportCommand.Open));
                report = new FlowManagementWindow.ToolbarReport("fixture", "run", "run/not-a-report.cmd", null);
                Assert.Throws<InvalidDataException>(() => Find(FlowManagementWindow.ReportCommand.Open));
            });
        }

        [Test]
        public async Task RecentToolbarReportFindsLastCompletedFileOrOpensAnExistingDirectory()
        {
            await Task.Run(() => {
                string root = UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports, _cacheProject);
                var current = default(FlowManagementWindow.ToolbarReport);
                (string path, bool file) Recent() => FlowManagementWindow.FindReportLocation(_cacheProject, current, FlowManagementWindow.ReportCommand.Latest);
                string Write(string dir, string file, string contents, int minutes)
                {
                    string path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, dir)).FullName, file);
                    System.IO.File.WriteAllText(path, contents);
                    System.IO.File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(minutes));
                    return path;
                }
                Assert.That(Recent(), Is.EqualTo((root, false))); Assert.That(Directory.Exists(root), Is.True);
                string allocated = Directory.CreateDirectory(Path.Combine(root, "Flow-current")).FullName;
                current = new FlowManagementWindow.ToolbarReport("批次", allocated, null, null);
                Assert.That(Recent(), Is.EqualTo((allocated, false)));
                const string suite = "{\"recordType\":\"suiteResult\",\"recordVersion\":1,\"suiteRunId\":\"suite\"}\n";
                const string batch = "{\"recordType\":\"batchResult\",\"recordVersion\":1,\"batchId\":\"batch\",\"executionCommit\":\"batch\"}\n";
                string older = Write("Flow-old", "summary.json", "{\"batchId\":\"legacy\",\"finishedAtUtcMs\":1}", 1);
                string single = Write("Flow-single", "report-batch.jsonl", suite, 2); // A standalone Suite can be titled 'batch'.
                string latest = Write("Flow-batch", "report-batch.jsonl", suite + batch, 3);
                Write("Flow-incomplete", "report-batch.jsonl", "{\"recordType\":\"suiteResult\",\"recordVersion\":1,\"batchId\":\"active\",\"suiteRunId\":\"child\"}\n", 5);
                Write("Flow-current", "report-child.jsonl", suite, 7);
                Write("Flow-cut", "report-new.jsonl", batch.TrimEnd(), 8);
                Write("Flow-batch", "report.md", "export", 9); Write("Flow-old", "flow.log", "log", 10);
                Assert.That(Recent(), Is.EqualTo((latest, true)));
                System.IO.File.Delete(latest); Assert.That(Recent(), Is.EqualTo((single, true)));
                System.IO.File.Delete(single); Assert.That(Recent(), Is.EqualTo((older, true)));
                System.IO.File.Delete(older); Assert.That(Recent(), Is.EqualTo((allocated, false)));
            });
        }

        [Test]
        public async Task ToolbarAvailabilityIgnoresLateFileCheckAndReflectsRemoval()
        {
            var old = new FlowManagementWindow.ToolbarReport("old", "old", "old/summary.json", null);
            var next = new FlowManagementWindow.ToolbarReport("next", "next", "next/summary.json", null);
            var started = new TaskCompletionSource<bool>();
            var gate = new TaskCompletionSource<(string path, bool file)>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool present = true;
            _window.ResolveToolbarReport = (r, _) => {
                if (r.FilePath != old.FilePath) return Task.FromResult((present ? r.FilePath : null, present));
                started.TrySetResult(true); return gate.Task;
            };
            var pending = _window.RefreshToolbarFileAsync(old);
            try
            {
                Assert.That(started.Task.IsCompleted, Is.True); Assert.That(pending.IsCompleted, Is.False);
                Assert.That(_window.CanOpenToolbarReport(old), Is.False);
                await _window.RefreshToolbarFileAsync(next); Assert.That(_window.CanOpenToolbarReport(next), Is.True);
                present = false; await _window.RefreshToolbarFileAsync(next);
                Assert.That(_window.CanOpenToolbarReport(next), Is.False);
                gate.TrySetResult((old.FilePath, true)); await pending;
                Assert.That(_window.CanOpenToolbarReport(old), Is.False); Assert.That(_window.CanOpenToolbarReport(next), Is.False);
            }
            finally { gate.TrySetResult((null, false)); await pending; }
        }

        [UnityTest]
        public IEnumerator GlobalToolbarClickUsesWholeReportAndHardResetStillRequiresConfirmation()
        {
            var current = new FlowExecutionService.CurrentSnapshot { initialized = true };
            var rects = new Dictionary<string, Rect>(); var values = new Dictionary<string, string>();
            _window.ReadCurrent = () => current; _window.AcceptSnapshot(current);
            _window.ObserveGui = (key, text, rect) => { if (key != null) { rects[key] = rect; values[key] = text; } };
            UnityEditor.GenericMenu menu = null; Rect anchor = default;
            _window.ShowToolbarMenu = (shown, rect) => { menu = shown; anchor = rect; };
            int resets = 0; _window.ResetAllFlows = () => { resets++; return new FlowExecutionService.StopReply(); };
            string opened = null; bool openedFile = false;
            _window.OpenToolbarLocation = (path, file) => { opened = path; openedFile = file; };
            _window.ResolveToolbarReport = (report, command) => Task.Run(() => FlowManagementWindow.FindReportLocation(_cacheProject, report, command));
            _window.ShowUtility(); _window.position = new Rect(100, 100, 640, 500);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 20;
            IEnumerator Paint()
            {
                rects.Clear(); _window.Repaint();
                while (!rects.ContainsKey("底部状态栏") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(rects.ContainsKey("全局更多"), Is.True);
            }
            void Click(string key)
            {
                // Hit the newly added area, outside the old button height (and width for left-anchored controls).
                var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(rects[key].max - Vector2.one * 2);
                foreach (var type in new[] { EventType.MouseDown, EventType.MouseUp })
                    _window.SendEvent(new Event { type = type, button = 0, clickCount = 1, mousePosition = point });
            }
            UnityEditor.GenericMenu.MenuFunction Command(string name)
            {
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                var items = typeof(UnityEditor.GenericMenu).GetFields(flags).Select(field => field.GetValue(menu)).OfType<IList>().Single();
                var item = items.Cast<object>().Single(i => ((GUIContent)i.GetType().GetField("content", flags).GetValue(i))?.text == name);
                return (UnityEditor.GenericMenu.MenuFunction)item.GetType().GetField("func", flags).GetValue(item);
            }
            yield return Paint(); Assert.That(values["报告可用"], Is.EqualTo("False"));
            Click("执行主按钮"); Assert.That(menu, Is.Null); Click("全局更多"); Assert.That(menu, Is.Not.Null);
            Assert.That(Command("打开报告"), Is.Null);
            Assert.That(Command("打开所有运行目录"), Is.Not.Null); Assert.That(Command("复制报告文件路径"), Is.Null);
            Assert.That(Command("导出可读报告（Markdown）…"), Is.Null);
            Assert.That(anchor, Is.EqualTo(rects["全局更多"]));
            Command("打开最近一份报告")(); // Always available, even without a current submission or any report.
            while (opened == null && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(opened, Is.EqualTo(UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowReports, _cacheProject))); Assert.That(openedFile, Is.False);
            opened = null;
            Click("全局更多"); Assert.That(Command("Flow 设置"), Is.Not.Null); Assert.That(anchor, Is.EqualTo(rects["全局更多"]));
            Assert.That(Command("诊断中心"), Is.Not.Null);
            Command("诊断中心")(); yield return Paint();
            Assert.That(values["详情标题"], Is.EqualTo("诊断中心"));
            current = Snapshot("first"); current.hasResettableWork = true; _window.AcceptSnapshot(current); yield return Paint();
            menu = null; Click("执行菜单"); Assert.That(menu, Is.Not.Null); Assert.That(resets, Is.Zero);
            Assert.That(anchor, Is.EqualTo(rects["执行菜单"]));
            var stale = Command("确认重置全部 Flow");
            current = Snapshot("successor", "new-suite"); current.hasResettableWork = true; _window.AcceptSnapshot(current);
            stale(); Assert.That(resets, Is.Zero, "An old confirmation must never stop the successor.");
            yield return Paint(); Click("执行菜单"); Command("确认重置全部 Flow")(); Assert.That(resets, Is.EqualTo(1)); // injected reset only

            // Isolated custom output. A declaration without a file must not open even its existing directory.
            string expected = Path.Combine(_cacheProject, "custom", "summary.json");
            current.suite.reportDirectory = "custom"; current.suite.terminal = true; current.suite.reportOutcome = "Written";
            current.busy = false; current.hasResettableWork = false;
            current.suite.artifacts = new[] { new FlowReportArtifact { kind = "suiteSummary", path = "custom/summary.json" } };
            _window.AcceptSnapshot(current); _window.SetRunListFilters("no-match", true);
            _window.SwitchRunnerPane(FlowManagementWindow.RunnerPane.Catalog); _window.InspectCatalogItem("Assets/unrelated.flow.json");
            yield return Paint(); Assert.That(values["报告可用"], Is.EqualTo("False"));
            Click("全局更多"); Assert.That(Command("打开报告"), Is.Null); Assert.That(opened, Is.Null);
            var written = Task.Run(() => { Directory.CreateDirectory(Path.GetDirectoryName(expected)); System.IO.File.WriteAllText(expected, "{}"); });
            while (!written.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(written.Status, Is.EqualTo(TaskStatus.RanToCompletion));
            _window.AcceptSnapshot(current);
            do { yield return Paint(); } while (values["报告可用"] != "True" && UnityEditor.EditorApplication.timeSinceStartup < deadline);
            Assert.That(values["报告可用"], Is.EqualTo("True"));
            Click("全局更多"); Assert.That(Command("打开报告"), Is.Not.Null);
            opened = null; Command("打开报告")();
            while (opened == null && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(opened, Is.EqualTo(expected)); Assert.That(openedFile, Is.True);
            menu = null; Click("全局更多"); Assert.That(menu, Is.Not.Null);
            opened = null; Command("打开最近一份报告")();
            while (opened == null && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(opened, Is.EqualTo(expected)); Assert.That(openedFile, Is.True);
            string oldClipboard = UnityEditor.EditorGUIUtility.systemCopyBuffer;
            try
            {
                UnityEditor.EditorGUIUtility.systemCopyBuffer = "toolbar-fixture"; Command("复制报告文件路径")();
                while (UnityEditor.EditorGUIUtility.systemCopyBuffer != expected && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(UnityEditor.EditorGUIUtility.systemCopyBuffer, Is.EqualTo(expected));
            }
            finally { UnityEditor.EditorGUIUtility.systemCopyBuffer = oldClipboard; }
        }

        [UnityTest]
        public IEnumerator NativeRunWithoutLegacyPlanRendersAtCompactAndWideSizes()
        {
            const string subtitle = "冻结的中文副标题 😀，较长说明应省略显示并保留完整提示，不能挤占状态与耗时列";
            var snapshot = Snapshot("run");
            snapshot.run.steps.Add(new FlowStepRecord { instanceId = "run/1", stage = "Completed", startedAtUtcMs = 1000, finishedAtUtcMs = 1750,
                outcome = FlowStepStatus.Succeeded });
            snapshot.occurrences = new[] { new FlowOccurrenceSnapshot("node", "run/1", 0) };
            _window.ReadCurrent = () => snapshot;
            _window.AcceptSnapshot(snapshot);
            _window.InspectCurrentExecution();
            string rendered = null;
            string renderedTitle = null, tooltip = null;
            Rect titleRect = default;
            bool secondaryLine = false;
            _window.ObserveGui = (label, value, rect) => {
                if (label == "step:run/1") rendered = value;
                if (label == "step-title:run/1") { renderedTitle = value; titleRect = rect; }
                if (label == "step-tooltip:run/1") tooltip = value;
                if (label == "step-subtitle:run/1") secondaryLine = true;
            };
            _window.ShowUtility();
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 20;
            foreach (string configured in new[] { null, "", "  \t ", "  等待指定时长  ", subtitle })
            foreach (int width in new[] { 640, 980 })
            {
                snapshot.acceptedPlan = new FlowPlan("plan", new[] { new FlowCase("case", "{}", "{}", Action("node", 1200, configured), null, 99999) },
                    new FlowSuite(new[] { new FlowCaseSelection("row", "case", "{}", 99999) }), "{}", "{}", "{}", 99999, 99999, "{}", "hash");
                _window.AcceptSnapshot(snapshot);
                rendered = null;
                renderedTitle = tooltip = null;
                _window.position = new Rect(100, 100, width, 500);
                _window.Repaint();
                while (rendered == null && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(rendered, Does.Contain("0.750 s / 1200"), "Native run must render frozen execution timeout and recorded duration at width " + width);
                string expected = string.IsNullOrWhiteSpace(configured) ? "step" : configured.Trim();
                Assert.That(renderedTitle, Is.EqualTo(expected));
                Assert.That(rendered, Does.StartWith(expected + " / "));
                Assert.That(tooltip, Does.Contain("step").And.Contain("run/1"));
                if (!string.IsNullOrWhiteSpace(configured)) Assert.That(tooltip, Does.Contain(expected));
                Assert.That(secondaryLine, Is.False, "The subtitle must replace the name rather than appear twice.");
                Assert.That(titleRect.height, Is.EqualTo(UnityEditor.EditorGUIUtility.singleLineHeight));
                Assert.That(titleRect.xMax, Is.LessThan(width - 200), "The name must leave the state and timing columns available.");
            }
        }

        [UnityTest]
        public IEnumerator SourcePreviewRendersDeclaredSubtitleAndKeepsStableSelectionKey()
        {
            var preview = FlowExecutionService.DescribeFlowSourcePreview("{\"caseDefinitions\":[{\"caseId\":\"case\","
                + "\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":["
                + "{\"kind\":\"Action\",\"nodeId\":\"wait\",\"stepId\":\"upilot.wait_seconds\",\"arguments\":{\"seconds\":1}},"
                + "{\"kind\":\"Action\",\"nodeId\":\"wait-again\",\"stepId\":\"upilot.wait_seconds\",\"arguments\":{\"seconds\":2}},"
                + "{\"kind\":\"Action\",\"nodeId\":\"unknown\",\"stepId\":\"unregistered.step\"}]},"
                + "\"finally\":{\"kind\":\"Action\",\"nodeId\":\"final-wait\",\"stepId\":\"upilot.wait_seconds\",\"arguments\":{\"seconds\":1}}}],"
                + "\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{}}]}", false, default);
            var file = FlowExecutionService.PresentationFile("Assets/subtitle.flow.json", preview);
            var scan = LoadCatalog(file);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 10;
            while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.IsCompleted && !scan.IsFaulted && !scan.IsCanceled, Is.True);
            _window.InspectCatalogItem(file.sourcePath + "\nrow", "case");
            var values = new Dictionary<string, string>();
            var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (label, value, rect) => {
                if (label != null) { values[label] = value; rects[label] = rect; }
            };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 700); _window.Repaint();
            var last = preview.steps.Last();
            while (!values.ContainsKey("step-title:" + last.location) && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            foreach (var step in preview.steps)
            {
                if (step.kind == "Sequence")
                {
                    Assert.That(values.Keys, Does.Not.Contain("step-title:" + step.location), "Control groups are not Step rows.");
                    continue;
                }
                string expected = "  "
                    + (step.stepId == "upilot.wait_seconds" ? "等待指定时长" : step.title);
                Assert.That(values["step-title:" + step.location], Is.EqualTo(expected));
                Assert.That(rects["step-title:" + step.location].height, Is.EqualTo(UnityEditor.EditorGUIUtility.singleLineHeight));
                Assert.That(values.Keys, Does.Not.Contain("step-subtitle:" + step.location));
            }
            foreach (var step in preview.steps.Where(item => item.nodeId == "wait" || item.nodeId == "wait-again"))
            {
                var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(rects["step-title:" + step.location].center);
                _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = point });
                _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = point });
                values.Remove("Node ID"); _window.Repaint();
                while (!values.ContainsKey("Node ID") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(values["Node ID"], Is.EqualTo(step.nodeId), "Repeated captions must still select separate occurrences.");
                Assert.That(values["step-tooltip:" + step.location], Does.Contain(step.stepId).And.Contain(step.location));
            }
            Assert.That(preview.steps.Single(item => item.nodeId == "wait").stepId, Is.EqualTo("upilot.wait_seconds"));
            Assert.That(_window.PreviewStepSubtitle("unregistered.step"), Is.Empty);
        }

        [UnityTest]
        public IEnumerator SharedUiSuitesRetainOrderAndTiersAfterScanRefreshAndReopen()
        {
            const string root = "Packages/io.github.codingriver.upilot.tests/Tests/Flow";
            const string suites = root + "/Suites/";
            _window.ReadCatalogRoot = () => root;
            UseSuiteView();
            Rect scan = default;
            _window.ObserveGui = (label, value, rect) => {
                if (label == "扫描按钮" && value == "扫描用例 / True") scan = rect;
            };
            _window.ShowUtility();
            _window.position = new Rect(100, 100, 980, 650);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 60;
            while (scan.width == 0 && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.width, Is.Positive);
            var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(scan.center);
            _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = point });
            _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = point });
            while (_window.CatalogBusy && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(_window.CatalogNotice, Does.StartWith("用例读取完成："));
            CheckSuites();

            // The menu uses the last painted busy state. Wait for the scan button to become available again.
            scan = default;
            _window.Repaint();
            while (scan.width == 0 && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.width, Is.Positive);
            SourceTypeMenuItems().Single(item => item.Label == "刷新").Action();
            while (_window.CatalogBusy && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(_window.CatalogNotice, Does.StartWith("用例读取完成："));
            CheckSuites();

            var cache = _window.CatalogCache;
            EditorWindowTestCleanup.Close(_window);
            CreateTestWindow(cache);
            _window.ReadCatalogRoot = () => root;
            _window.ShowUtility();
            var restore = _window.RestoreSourceCatalogAsync(root);
            while (!restore.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(restore.IsCompletedSuccessfully, Is.True);
            _window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Suites);
            CheckSuites();

            void CheckSuites()
            {
                foreach (int tier in new[] { FlowSuiteSource.RegressionTier, 0 })
                {
                    _window.SetSuiteTierScope(tier);
                    var targets = _window.CaptureCatalogRunTargets(true)
                        .Where(target => target.File.sourcePath.StartsWith(suites + "UGUI/", StringComparison.Ordinal)
                            || target.File.sourcePath.StartsWith(suites + "UIToolkit/", StringComparison.Ordinal)
                            || target.File.sourcePath.StartsWith(suites + "IMGUI/", StringComparison.Ordinal))
                        .ToDictionary(target => Path.GetFileName(target.File.sourcePath), target => target.SelectionIds);
                    Assert.That(targets.Count, Is.EqualTo(4), _window.CatalogNotice);
                    Assert.That(targets["UGUI.flow.json"], Is.EqualTo(tier == 0
                        ? new[] { "ugui/layout/default", "ambiguous/default", "missing/default", "ugui/runtime/default", "tmp/tmp/default", "ugui/negative/default" }
                        : new[] { "ugui/layout/default", "ugui/runtime/default" }));
                    Assert.That(targets["UIToolkit-Runtime.flow.json"].Length, Is.EqualTo(tier == 0 ? 3 : 1));
                    Assert.That(targets["UIToolkit-Editor.flow.json"].Length, Is.EqualTo(tier == 0 ? 9 : 5));
                    Assert.That(targets["IMGUI-Editor.flow.json"], Is.EqualTo(tier == 0
                        ? new[] { "save/default", "form/default", "pointer/default", "keyboard/default" }
                        : new[] { "save/default", "form/default" }));
                    Assert.That(targets.Values.Sum(ids => ids.Length), Is.EqualTo(tier == 0 ? 22 : 10));
                }
            }
        }

        [UnityTest]
        public IEnumerator EditorAutomationSourcePreviewUsesChineseNamesForEveryStep()
        {
            const string path = "Packages/io.github.codingriver.upilot.tests/Tests/Flow/Suites/IMGUI/IMGUI-Editor.flow.json";
            var read = FlowExecutionService.ReadFlowSourcePreviewAsync(path, CancellationToken.None);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 15;
            while (!read.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(read.IsCompleted && !read.IsFaulted && !read.IsCanceled, Is.True);
            var file = FlowExecutionService.PresentationFile(path, read.GetAwaiter().GetResult());
            _window.DiscoverSources = (root, progress, token, stop) => Task.FromResult(new FlowSourceDiscoveryResult {
                complete = true, files = new[] { file } });
            var scan = _window.ScanFlowSourcesAsync("Packages/io.github.codingriver.upilot.tests/Tests/Flow");
            while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.IsCompleted && !scan.IsFaulted && !scan.IsCanceled, Is.True);
            _window.ReadSourcePreview = (source, token) => throw new Exception("Rendering must not reread or execute the source.");
            var values = new Dictionary<string, string>();
            _window.ObserveGui = (label, value, rect) => { if (label != null) values[label] = value; };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 900);
            foreach (var selection in file.selection)
            {
                var steps = file.preview.steps.Where(step => step.caseKey == selection.selection.caseKey && step.kind == "Action").ToArray();
                Assert.That(steps, Is.Not.Empty);
                _window.InspectCatalogItem(path + "\n" + selection.selection.selectionId, selection.selection.caseId);
                _window.ChooseDetail("definition");
                values.Clear(); _window.Repaint();
                while (!values.ContainsKey("step-title:" + steps.Last().location) && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                foreach (var step in steps)
                {
                    string subtitle = _window.PreviewStepSubtitle(step.stepId);
                    Assert.That(subtitle.Any(character => character >= '\u4e00' && character <= '\u9fff'), Is.True, step.stepId);
                    Assert.That(values["step-title:" + step.location].Trim(), Is.EqualTo(subtitle), step.stepId);
                    Assert.That(values["step-tooltip:" + step.location], Does.Contain(step.stepId).And.Contain(step.location));
                }
            }
        }

        [UnityTest]
        public IEnumerator FileOverviewIsolatesCasesAndPrepareGroupsCollapseLocally()
        {
            var file = PreviewCatalog("Assets/groups.flow.json", @"{
              ""caseDefinitions"": [
                {""caseId"":""one"",""parameterDefaults"":{""owner"":""one""},""normal"":{
                  ""kind"":""Sequence"",""nodeId"":""root"",""children"":[
                    {""kind"":""Action"",""nodeId"":""prepare"",""stepId"":""unregistered.prepare"",""prepare"":""check"",""onMatchStartAt"":""nested""},
                    {""kind"":""Sequence"",""nodeId"":""nested"",""children"":[
                      {""kind"":""Action"",""nodeId"":""inside"",""stepId"":""unregistered.inside""}]}]},
                  ""finally"":{""kind"":""Action"",""nodeId"":""cleanup"",""stepId"":""unregistered.cleanup""}},
                {""caseId"":""two"",""parameterDefaults"":{""owner"":""two""},""normal"":{
                  ""kind"":""Action"",""nodeId"":""other"",""stepId"":""unregistered.other""}},
                {""caseId"":""empty""}],
              ""selection"":[{""selectionId"":""row-one"",""caseId"":""one"",""inputs"":{""owner"":""override""}},
                {""selectionId"":""row-two"",""caseId"":""two""}]}" );
            var scan = LoadCatalog(file);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 20;
            while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.IsCompleted && !scan.IsFaulted && !scan.IsCanceled, Is.True);
            _window.ReadSourcePreview = (path, token) => throw new Exception("Browsing must reuse syntax-only presentation.");
            var values = new Dictionary<string, string>();
            var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (label, value, rect) => { if (label != null) { values[label] = value; rects[label] = rect; } };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 900);
            IEnumerator Paint()
            {
                values.Clear(); rects.Clear(); _window.Repaint();
                while (!values.ContainsKey("源码详情状态") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(values.ContainsKey("源码详情状态"), Is.True, "A fresh GUI frame must render before asserting absence.");
            }
            void Click(string label)
            {
                var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(rects[label].center);
                _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = point });
                _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = point });
            }
            string Location(string node) => file.preview.steps.Single(step => step.nodeId == node).location;
            _window.InspectCatalogItem(file.sourcePath);
            yield return Paint();
            Assert.That(values["文件概览"], Does.Contain("3 个用例定义"));
            Assert.That(values.Keys.Any(key => key.StartsWith("step:")), Is.False);
            Assert.That(values.ContainsKey("Case 默认输入"), Is.False);

            _window.InspectCatalogItem(file.sourcePath + "\nrow-one", "one");
            yield return Paint();
            string inputOne = "input-group:source:" + file.sourcePath + "\nrow-one";
            Assert.That(values[inputOne], Does.Contain("默认 1 项").And.Contain("覆盖 1 项"));
            Assert.That(values.ContainsKey("Case 默认输入"), Is.False, "Inputs start collapsed.");
            Assert.That(values.ContainsKey("步骤进度"), Is.False, "Source preview shows phase counts without an execution progress bar.");
            string mainGroup = "step-group:preview:" + file.sourcePath + "\nrow-one:normal";
            Assert.That(rects["步骤表头"].yMax, Is.LessThanOrEqualTo(rects[inputOne].yMin));
            Assert.That(rects[inputOne].yMax, Is.LessThanOrEqualTo(rects[mainGroup].yMin));
            Assert.That(rects[inputOne].xMin, Is.EqualTo(rects[mainGroup].xMin).Within(1), "Inputs and phases are peer groups.");
            float headerY = rects["步骤表头"].y;
            Click(inputOne);
            yield return Paint();
            Assert.That(values["Case 默认输入"], Does.Contain("one"));
            Assert.That(values["Selection 覆盖输入"], Does.Contain("override"));
            Assert.That(values.ContainsKey("合并后 Case 输入（静态）"), Is.False, "Syntax browsing cannot invent merged inputs.");
            Assert.That(rects["Case 默认输入"].yMax, Is.LessThan(rects["Selection 覆盖输入"].yMin));
            Assert.That(rects["Selection 覆盖输入"].yMax, Is.LessThan(rects[mainGroup].yMin));
            Assert.That(rects["步骤表头"].y, Is.EqualTo(headerY).Within(1), "Expanding inputs cannot push down the fixed header.");
            Assert.That(values["step-group:preview:" + file.sourcePath + "\nrow-one:normal"], Is.EqualTo("主流程 · 2 个步骤"));
            Assert.That(values["step-group-tooltip:preview:" + file.sourcePath + "\nrow-one:normal"], Does.Contain("实际执行实例在运行时确定"));
            Assert.That(values.ContainsKey("step:" + Location("other")), Is.False);
            Assert.That(values.ContainsKey("step:" + Location("inside")), Is.True);
            Assert.That(values["prepare:" + Location("root")], Does.Contain("待判定"));
            Assert.That(values.Keys.Any(key => key.StartsWith("prepare-rule:")), Is.False);
            Click("prepare-rules:preview:" + file.sourcePath + "\n" + Location("root"));
            yield return Paint();
            Assert.That(values["prepare-rule:" + Location("prepare")], Does.Contain("prepare → nested").And.Contain("仅检查"));
            Click("step-group:preview:" + file.sourcePath + "\n" + Location("nested"));
            yield return Paint();
            Assert.That(values.ContainsKey("step:" + Location("inside")), Is.False);
            Assert.That(values.ContainsKey("step:" + Location("prepare")), Is.True);
            Assert.That(values.ContainsKey("step:" + Location("cleanup")), Is.True);
            Click("step-group:preview:" + file.sourcePath + "\nrow-one:normal");
            yield return Paint();
            Assert.That(values.ContainsKey("step:" + Location("prepare")), Is.False);
            Assert.That(values.ContainsKey("step:" + Location("cleanup")), Is.True);

            _window.InspectCatalogItem(file.sourcePath + "\nrow-two", "two");
            yield return Paint();
            string inputTwo = "input-group:source:" + file.sourcePath + "\nrow-two";
            Assert.That(values.ContainsKey("Case 默认输入"), Is.False, "Switching selections collapses input details.");
            Click(inputTwo);
            yield return Paint();
            Assert.That(values["Case 默认输入"], Does.Contain("two"));
            Assert.That(values["Selection 覆盖输入"], Is.EqualTo("无覆盖参数"));
            Assert.That(values.ContainsKey("step:" + Location("other")), Is.True);
            Assert.That(values.ContainsKey("step:" + Location("cleanup")), Is.False);
            _window.InspectCatalogItem(file.sourcePath + "\ncase:empty", "empty");
            yield return Paint();
            string inputEmpty = "input-group:source:" + file.sourcePath + "\ncase:empty";
            Assert.That(values[inputEmpty], Is.EqualTo("输入参数 · 无参数"));
            Click(inputEmpty);
            yield return Paint();
            Assert.That(values.ContainsKey("Case 默认输入"), Is.False, "An empty group has no expandable content.");
            Assert.That(values.ContainsKey("Selection 覆盖输入"), Is.False, "A Case has no selected override row.");
            Assert.That(values.Keys.Any(key => key.StartsWith("step:")), Is.False);
            Assert.That(values.ContainsKey("源文件内容"), Is.False, "Empty Cases must not expose sibling source details.");
            _window.InspectCatalogItem(file.sourcePath + "\nrow-one", "one");
            yield return Paint();
            Assert.That(values.ContainsKey("Case 默认输入"), Is.False, "Returning to a Case starts with compact details.");
            Assert.That(values.ContainsKey("Selection 覆盖输入"), Is.False);
            Assert.That(values.Keys.Any(key => key.StartsWith("prepare-rule:")), Is.False);
            Assert.That(values.ContainsKey("step:" + Location("prepare")), Is.True, "The main phase reopens on selection.");
            Assert.That(values.ContainsKey("step:" + Location("inside")), Is.True, "Nested structural groups also reopen.");
            Assert.That(values.ContainsKey("step:" + Location("cleanup")), Is.True);
            _window.InspectCatalogItem(file.sourcePath);
            yield return Paint();
            Assert.That(values.ContainsKey("文件概览"), Is.True);
            Assert.That(values.ContainsKey("Case 默认输入"), Is.False);
            Assert.That(values.Keys.Any(key => key.StartsWith("input-group:")), Is.False);
        }

        [UnityTest]
        public IEnumerator ConciseConditionalActionsRemainVisibleInPhaseGroups()
        {
            var preview = FlowExecutionService.DescribeFlowSourcePreview(@"{""name"":""concise"",""steps"":[
                {""action"":""unregistered.guarded"",""if"":""ready""},
                {""action"":""unregistered.repeated"",""repeat_while"":{""condition"":""ready""}}]}", true, default);
            var file = FlowExecutionService.PresentationFile("Assets/concise.flow.yaml", preview);
            var scan = LoadCatalog(file);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 10;
            while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.IsCompleted && !scan.IsFaulted && !scan.IsCanceled, Is.True);
            var values = new Dictionary<string, string>();
            _window.ObserveGui = (label, value, rect) => { if (label != null) values[label] = value; };
            _window.InspectCatalogItem(file.sourcePath + "\ncase:concise", "concise");
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 700); _window.Repaint();
            while (!values.ContainsKey("step:$.steps[1]") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(values["step:$.steps[0]"], Does.Contain("unregistered.guarded").And.Contain("条件步骤"));
            Assert.That(values["step:$.steps[1]"], Does.Contain("unregistered.repeated").And.Contain("循环步骤"));
            Assert.That(values["step-group:preview:" + file.sourcePath + "\ncase:concise:normal"], Is.EqualTo("主流程 · 2 个步骤"));
            Assert.That(values["step-group-tooltip:preview:" + file.sourcePath + "\ncase:concise:normal"], Does.Contain("简写 YAML"));
            Assert.That(values.ContainsKey("步骤进度"), Is.False);
        }

        [UnityTest]
        public IEnumerator PublicGroupsShowHierarchyAndKeepFrozenContextInHistory()
        {
            const string source = "Assets/Groups/environment.stepgroup.yaml";
            var prepare = new FlowAction("env/prepare", "prepare.step", "type", "revision", "{}", "json", "{}", "{}",
                1000, 1000, 10, false, null, 0, "true", "env/run", "打开场景");
            var group = new FlowSequence("env", new FlowNode[] { prepare, Action("env/run", 1000, "进入运行模式"),
                new FlowSequence("env/nested", new FlowNode[] { Action("env/nested/step", 1000) }, 3000),
                new FlowIf("env/branch", "true", Action("env/conditional", 1000), Action("env/otherwise", 1000), 3000),
                new FlowIf("env/later", "true", Action("env/later/step", 1000), null, 3000),
                new FlowBoundedLoop("env/loop", 2, "true", Action("env/probe", 1000), Action("env/body", 1000), 5000),
                new FlowSequence("env/inner", new FlowNode[] { Action("env/inner/step", 1000) }, 3000) }, 20000);
            var cleanup = new FlowSequence("cleanup", new[] { Action("cleanup/step", 1000) }, 2000);
            var reused = new FlowSequence("reused", new[] { Action("reused/step", 1000) }, 3000);
            var definition = new FlowCase("case", "{}", "{}", new FlowSequence("root", new FlowNode[] {
                Action("before", 1000), group, reused, Action("after", 1000) }, 30000), cleanup, 99999,
                "[]", new[] { "EXPECTED_STEP_TIMEOUT" });
            string map = "{\"env\":{\"sourcePath\":\"" + source + "\"},\"env/nested\":{\"sourcePath\":\"" + source
                + "\"},\"env/inner\":{\"sourcePath\":\"Assets/Groups/inner.stepgroup.json\"},"
                + "\"reused\":{\"sourcePath\":\"" + source + "\"},"
                + "\"cleanup\":{\"sourcePath\":\"Assets/Groups/cleanup.stepgroup.json\"}}";
            var snapshot = Snapshot("run");
            var result = snapshot.suite.caseRuns[0];
            result.rowId = "row"; result.caseInstanceId = "case-instance";
            snapshot.suite.planHash = "hash";
            snapshot.acceptedPlan = new FlowPlan("plan", new[] { definition },
                new FlowSuite(new[] { new FlowCaseSelection("row", "case", "{}", 99999),
                    new FlowCaseSelection("last", "case", "{}", 99999) }, true, Array.Empty<FlowFixtureGroup>(), true), "{}",
                "{\"path\":\"Assets/public.flow.json\"}", map, 99999, 99999, "{}", "hash");
            snapshot.control = new FlowControlSnapshot(new FlowSuiteCheckpointV2 { suite = snapshot.suite,
                pause = new FlowPauseCheckpoint(), activeChild = new FlowRunCheckpointV2 {
                    header = snapshot.run, predicateDecisions = Array.Empty<FlowPredicateDecisionCheckpoint>(),
                    prepareSelections = new[] { new FlowPrepareSelection { nodeId = "env", selected = 1 } } } });
            _window.ReadCurrent = () => snapshot;
            _window.AcceptSnapshot(snapshot); _window.InspectCurrentExecution();
            var values = new Dictionary<string, string>();
            var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (label, value, rect) => { if (label != null) { values[label] = value; rects[label] = rect; } };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 1100, 900);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 20;
            IEnumerator Paint(string last)
            {
                values.Clear(); rects.Clear(); _window.Repaint();
                while (!values.ContainsKey(last) && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(values.ContainsKey(last), Is.True, last + "; target=" + _window.DetailTarget
                    + "; history=" + _window.HistoryNotice + "; values=" + string.Join("; ", values.Select(pair => pair.Key + "=" + pair.Value)));
            }
            void Click(string label)
            {
                var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(rects[label].center);
                _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = point });
                _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = point });
            }
            yield return Paint("step:after");
            const string groupRow = "run-group:run:env";
            const string innerRow = "run-group:run:env/inner";
            const string cleanupRow = "run-group:run:cleanup";
            const string reusedRow = "run-group:run:reused";
            Assert.That(values["public-group-title:" + groupRow], Is.EqualTo("environment"));
            Assert.That(values["public-group-toggle:" + groupRow], Is.EqualTo("False"));
            Assert.That(values["public-group:" + groupRow], Is.EqualTo("environment / 未开始 / — / 预算 20 s"));
            Assert.That(values["public-group-status:" + cleanupRow], Is.EqualTo("已省略"));
            Assert.That(values["public-group-toggle:" + cleanupRow], Is.EqualTo("False"));
            Assert.That(values.ContainsKey("step:cleanup/step"), Is.False);

            var initialControl = snapshot.control;
            snapshot.control = new FlowControlSnapshot(new FlowSuiteCheckpointV2 { suite = snapshot.suite,
                pause = new FlowPauseCheckpoint { mode = "Paused" }, activeChild = new FlowRunCheckpointV2 {
                    header = snapshot.run, control = new FlowControlCheckpoint {
                        frames = new[] { new FlowControlFrameCheckpoint { nodeId = "env", stage = "PreparePending" } }
                    }
                } });
            _window.AcceptSnapshot(snapshot);
            yield return Paint("step:after");
            Assert.That(values["public-group-toggle:" + groupRow], Is.EqualTo("False"));
            Assert.That(values["public-group:" + groupRow], Is.EqualTo("environment / 已暂停 / — / 预算 20 s"));
            snapshot.control = initialControl;

            var first = new FlowStepRecord { instanceId = "run/1", stage = "Executing", startedAtUtcMs = 100 };
            snapshot.run.steps.Add(first);
            snapshot.occurrences = new[] { new FlowOccurrenceSnapshot("env/run", "run/1", 0) };
            _window.AcceptSnapshot(snapshot);
            yield return Paint("step:after");
            Assert.That(values["public-group-toggle:" + groupRow], Is.EqualTo("True"));
            Assert.That(values["public-group-title:" + innerRow], Is.EqualTo("inner"));
            Assert.That(values["public-group-toggle:" + innerRow], Is.EqualTo("False"));
            Assert.That(values["step-title:run/1"], Is.EqualTo("进入运行模式"));
            Assert.That(values["step-title:after"], Is.EqualTo("step"));
            Assert.That(values["step:env/prepare"], Does.Contain("已省略"));
            Assert.That(values["step-icon:env/prepare"], Is.EqualTo("虚线"));
            Assert.That(values["step-icon:env/conditional"], Is.Empty, "An undecided branch is still eligible.");
            Assert.That(values["step-icon:run/1"], Is.Empty);
            Assert.That(values["public-group-icon:" + groupRow], Is.Empty, "Only part of this group is omitted.");
            Assert.That(rects["step-icon:run/1"].x - rects["public-group-icon:" + groupRow].x, Is.GreaterThanOrEqualTo(24f));
            Assert.That(rects["step-status:run/1"].x, Is.EqualTo(rects["step-status:after"].x).Within(1));
            Assert.That(values["step-group:plan:run:env/nested"], Is.EqualTo("顺序组"));
            Assert.That(values["step-group:plan:run:env/branch"], Is.EqualTo("条件分支 [待判断]"));
            snapshot.control = new FlowControlSnapshot(new FlowSuiteCheckpointV2 { suite = snapshot.suite,
                pause = new FlowPauseCheckpoint(), activeChild = new FlowRunCheckpointV2 { header = snapshot.run,
                    prepareSelections = snapshot.control.PrepareSelections.ToArray(),
                    predicateDecisions = new[] { new FlowPredicateDecisionCheckpoint { nodeId = "env/branch", known = true, value = false,
                        loopAncestry = Array.Empty<FlowLoopCoordinateCheckpoint>() } } } });
            _window.AcceptSnapshot(snapshot);
            yield return Paint("step:after");
            Assert.That(values["step-group:plan:run:env/branch"], Is.EqualTo("条件分支"));
            Assert.That(values["step-icon:env/conditional"], Is.EqualTo("虚线"));
            Assert.That(values["step-icon:env/otherwise"], Is.Empty);
            Assert.That(values["step-group:plan:run:env/later"], Is.EqualTo("条件分支 [待判断]"));
            Assert.That(values["step-group:plan:run:env/loop"], Does.StartWith("循环"));
            Assert.That(rects["public-group-guide-end:" + groupRow].yMax,
                Is.EqualTo(rects["public-group-icon:" + innerRow].center.y + 1f).Within(.5f));
            Assert.That(values.ContainsKey("prepare:env"), Is.False, "Group metadata stays out of the step list.");

            first.stage = "Completed"; first.outcome = FlowStepStatus.Succeeded; first.finishedAtUtcMs = 1400;
            _window.AcceptSnapshot(snapshot);
            yield return Paint("step:after");
            Assert.That(values["public-group-toggle:" + groupRow], Is.EqualTo("False"));
            Assert.That(values["public-group:" + groupRow], Is.EqualTo("environment / 已执行 / 1.300 s / 预算 20 s"));
            Assert.That(values["public-group:" + reusedRow], Is.EqualTo("environment / 未开始 / — / 预算 3 s"));

            var second = new FlowStepRecord { instanceId = "run/2", stage = "Executing",
                startedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 200 };
            snapshot.run.steps.Add(second); snapshot.run.cursor = 1;
            snapshot.occurrences = snapshot.occurrences.Append(new FlowOccurrenceSnapshot("env/inner/step", "run/2", 1)).ToArray();
            _window.AcceptSnapshot(snapshot);
            yield return Paint("step:after");
            Assert.That(values["public-group-toggle:" + innerRow], Is.EqualTo("True"));
            Assert.That(rects["step-icon:run/2"].x - rects["public-group-icon:" + innerRow].x, Is.GreaterThanOrEqualTo(24f));
            Click("public-group-title:" + innerRow);
            yield return Paint("step:after");
            Assert.That(values["public-group-toggle:" + innerRow], Is.EqualTo("False"));
            Assert.That(values.ContainsKey("step:run/2"), Is.False);
            string observedLine = "public-group:" + innerRow;
            string firstTiming = values[observedLine];
            Assert.That(firstTiming, Does.Match(@"^inner / 运行中 / [0-9]+\.[0-9]{3} s / 预算 3 s$"));
            do { yield return null; yield return Paint(observedLine); }
            while (values[observedLine] == firstTiming && UnityEditor.EditorApplication.timeSinceStartup < deadline);
            double ElapsedSeconds(string line) => double.Parse(line.Split(" / ")[2].Split(' ')[0], CultureInfo.InvariantCulture);
            Assert.That(ElapsedSeconds(values[observedLine]), Is.GreaterThan(ElapsedSeconds(firstTiming)),
                "A manually collapsed group still updates its elapsed time.");
            Assert.That(values["public-group-toggle:" + innerRow], Is.EqualTo("False"));

            second.stage = "Completed"; second.outcome = FlowStepStatus.TimedOut; second.finishedAtUtcMs = second.startedAtUtcMs + 200;
            snapshot.run.steps.Add(new FlowStepRecord { instanceId = "run/3", stage = "Executing", startedAtUtcMs = second.finishedAtUtcMs });
            snapshot.run.cursor = 2;
            snapshot.occurrences = snapshot.occurrences.Append(new FlowOccurrenceSnapshot("after", "run/3", 2)).ToArray();
            _window.AcceptSnapshot(snapshot);
            yield return Paint("step:run/3");
            Assert.That(values["public-group-toggle:" + groupRow], Is.EqualTo("True"), "An enclosing group retains the failure after the active step moves away.");
            Assert.That(values["public-group-toggle:" + innerRow], Is.EqualTo("False"), "The manual override wins even after a timeout.");
            Assert.That(values[observedLine], Is.EqualTo("inner / 已超时 / 0.200 s / 预算 3 s"));
            Assert.That(values["public-group:" + groupRow], Is.EqualTo("environment / 已超时 / 1.500 s / 预算 20 s"));
            Click("public-group-toggle:" + innerRow);
            yield return Paint("step:run/2");
            Click("step:run/1");
            yield return Paint("公共组来源");
            Assert.That(values["公共组来源"], Is.EqualTo(source));
            Assert.That(values["prepare:env"], Is.EqualTo("命中 打开场景 → 进入运行模式"));

            result.finishedAtUtcMs = second.finishedAtUtcMs + 150;
            result.originalStatus = "TimedOut"; result.status = "Succeeded"; result.expectedFailureMatched = true;
            result.errorCode = "EXPECTED_STEP_TIMEOUT";
            result.summarySha256 = new string('a', 64);
            result.artifacts = new[] { new FlowReportArtifact { kind = "summary", instanceId = "case-instance/",
                sha256 = result.summarySha256, bytes = 1, path = "frozen-summary.json", projectRelativePath = "frozen-summary.json" } };
            snapshot.busy = false; snapshot.suite.terminal = true; snapshot.run.terminal = true;
            _window.ReadHistory = (request, token) => Task.FromResult(new FlowManagementWindow.HistorySummary {
                runId = request.runId, operationId = request.operationId,
                evaluatedPredicates = new HashSet<string> { "env/branch" },
                steps = new[] {
                    new FlowReportCase { id = "run/1", nodeId = "env/run", stepId = "step", subtitle = "进入运行模式",
                        phaseId = "Normal", outcome = "Succeeded", startedAtUtcMs = 100, finishedAtUtcMs = 1400 },
                    new FlowReportCase { id = "run/5", nodeId = "env/otherwise", stepId = "step", phaseId = "Normal", outcome = "Succeeded",
                        startedAtUtcMs = 1400, finishedAtUtcMs = 1500 },
                    new FlowReportCase { id = "run/2", nodeId = "env/inner/step", stepId = "step", phaseId = "Normal", outcome = "TimedOut",
                        startedAtUtcMs = second.startedAtUtcMs, finishedAtUtcMs = second.finishedAtUtcMs },
                    new FlowReportCase { id = "run/3", nodeId = "after", stepId = "step", phaseId = "Normal", outcome = "Succeeded" },
                    new FlowReportCase { id = "run/4", nodeId = "env/run", stepId = "step", phaseId = "Normal", outcome = "Succeeded" }
                },
                prepare = new[] { "env: frozen preparation" }, prepareDetails = new[] {
                    new FlowManagementWindow.HistoryPreparation { sequenceId = "env", description = "frozen preparation" } }
            });
            _window.AcceptSnapshot(snapshot);
            yield return Paint("准备入口（本次记录）");
            const string historyPhase = "history-group:run-phase:run:case:normal";
            Assert.That(values["step-group:" + historyPhase + ":run/5:env/branch"], Is.EqualTo("条件分支"));
            Assert.That(values["step-group:" + historyPhase + ":env/later:env/later"], Is.EqualTo("条件分支 [待判断]"));
            string historyGroup = historyPhase + ":run/1:env";
            string historyInner = historyPhase + ":run/2:env/inner";
            string laterGroup = historyPhase + ":run/4:env";
            Assert.That(values["public-group-title:" + historyGroup], Is.EqualTo("environment"));
            Assert.That(values["public-group-title:" + historyInner], Is.EqualTo("inner"));
            Assert.That(values["public-group-toggle:" + historyGroup], Is.EqualTo("True"));
            Assert.That(values["public-group-toggle:" + laterGroup], Is.EqualTo("False"));
            Assert.That(values.ContainsKey("step:run/4"), Is.False);
            Assert.That(values["public-group:" + laterGroup], Is.EqualTo("environment / 已执行 / — / 预算 20 s"));
            Assert.That(values["step:run/1"], Is.EqualTo("进入运行模式 / 通过 / 1.300 s / 1 s"));
            Assert.That(values["公共组来源"], Is.EqualTo(source));
            Assert.That(values["准备入口（本次记录）"], Is.EqualTo("frozen preparation"));
            Assert.That(rects["public-group-title:" + laterGroup].y, Is.GreaterThan(rects["step-title:run/3"].y));
            Assert.That(rects["step-status:run/2"].x, Is.EqualTo(rects["step-status:run/3"].x).Within(1));
            Assert.That(rects["public-group-guide-end:" + historyGroup].yMax,
                Is.EqualTo(rects["public-group-icon:" + historyInner].center.y + 1f).Within(.5f));
            Click("public-group-title:" + historyGroup);
            yield return Paint("public-group-toggle:" + laterGroup);
            Assert.That(values["public-group-toggle:" + historyGroup], Is.EqualTo("False"));
            Assert.That(values.ContainsKey("step:run/1"), Is.False);
            Assert.That(values.ContainsKey("step:run/2"), Is.False);
            Assert.That(values["public-group:" + historyGroup], Is.EqualTo("environment / 已超时 / 1.600 s / 预算 20 s"));
            yield return Paint("public-group:" + historyGroup);
            Assert.That(values["public-group:" + historyGroup], Is.EqualTo("environment / 已超时 / 1.600 s / 预算 20 s"));
            Click("public-group-title:" + laterGroup);
            yield return Paint("step:run/4");
        }

        [Test]
        public void LegacyPublicGroupHistoryWithoutABudgetDeserializesAsUnknown()
        {
            const string legacyJson = "{\"nodeId\":\"group\",\"sourcePath\":\"Assets/shared.stepgroup.json\"}";
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(legacyJson));
            var serializer = new DataContractJsonSerializer(typeof(FlowManagementWindow.PublicStepGroup));
            var group = (FlowManagementWindow.PublicStepGroup)serializer.ReadObject(stream);
            Assert.That(group.nodeId, Is.EqualTo("group"));
            Assert.That(group.worstCaseMs, Is.Zero);
        }

        [UnityTest]
        public IEnumerator SyntaxPreviewFlattensKnownGroupsWithoutExpandingExternalReferences()
        {
            var file = PreviewCatalog("Assets/public-preview.flow.json", @"{
              ""sourceMap"":{""group"":{""sourcePath"":""Assets/environment.stepgroup.yaml""}},
              ""caseDefinitions"":[{""caseId"":""case"",""normal"":{""kind"":""Sequence"",""nodeId"":""root"",""children"":[
                {""kind"":""Sequence"",""nodeId"":""group"",""children"":[
                  {""kind"":""Action"",""nodeId"":""group/step"",""stepId"":""unregistered.group.step""}]},
                {""kind"":""StepGroup"",""nodeId"":""external"",""path"":""Assets/missing.stepgroup.json""},
                {""kind"":""If"",""nodeId"":""branch"",""then"":{""kind"":""StepGroup"",""nodeId"":""nested"",""path"":""Assets/missing.stepgroup.json""}},
                {""kind"":""Action"",""nodeId"":""after"",""stepId"":""unregistered.after""}]},
                ""finally"":{""kind"":""StepGroup"",""nodeId"":""cleanup"",""path"":""Assets/battle-case-cleanup.stepgroup.yaml""}} ],
              ""selection"":[{""selectionId"":""row"",""caseId"":""case""}]}" );
            var scan = LoadCatalog(file);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 15;
            while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.IsCompleted && !scan.IsFaulted && !scan.IsCanceled, Is.True);
            _window.ReadSourcePreview = (path, token) => throw new Exception("Preview must use cached syntax only.");
            var values = new Dictionary<string, string>();
            var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (label, value, rect) => { if (label != null) { values[label] = value; rects[label] = rect; } };
            _window.InspectCatalogItem(file.sourcePath + "\nrow", "case");
            _window.ShowUtility(); _window.position = new Rect(100, 100, 1000, 700); _window.Repaint();
            string Location(string id) => file.preview.steps.Single(step => step.nodeId == id).location;
            while (!values.ContainsKey("public-group:" + Location("cleanup")) && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(values["step-title:" + Location("group/step")].Trim(), Is.EqualTo("unregistered.group.step（公共组：environment）"));
            Assert.That(values.ContainsKey("step-group:preview:" + file.sourcePath + "\n" + Location("group")), Is.False);
            Assert.That(values["public-group-reference:" + Location("external")], Is.EqualTo("Assets/missing.stepgroup.json"));
            Assert.That(values.ContainsKey("step:" + Location("external")), Is.False, "An unresolved reference is not an executable Step.");
            Assert.That(values["public-group:" + Location("external")].Trim(), Is.EqualTo("missing / 公共组 / — / —"));
            Assert.That(values["public-group-tooltip:" + Location("external")], Is.EqualTo("Assets/missing.stepgroup.json"));
            Assert.That(values["public-group-title:" + Location("nested")], Is.EqualTo(values["public-group-title:" + Location("external")]));
            Assert.That(values["public-group:" + Location("cleanup")].Trim(), Is.EqualTo("battle-case-cleanup / 公共组 / — / —"));
            Assert.That(values.Where(pair => pair.Key.StartsWith("step-group:preview:")).Select(pair => pair.Value),
                Does.Contain("主流程 · 2 个步骤 · 2 个公共组").And.Contain("收尾流程 · 1 个公共组"));
            Rect before = rects["step-title:" + Location("group/step")];
            Rect reference = rects["public-group-title:" + Location("external")];
            Rect nested = rects["public-group-title:" + Location("nested")];
            Rect after = rects["step-title:" + Location("after")];
            Assert.That(reference.y, Is.GreaterThan(before.y).And.LessThan(nested.y));
            Assert.That(after.y, Is.GreaterThan(nested.y));
            Assert.That(reference.x, Is.EqualTo(after.x).Within(1));
            Assert.That(reference.width, Is.EqualTo(after.width).Within(1));
            Assert.That(nested.x - reference.x, Is.GreaterThanOrEqualTo(24f));
            Assert.That(rects["public-group-status:" + Location("nested")].x,
                Is.EqualTo(rects["step-status:" + Location("after")].x).Within(1));
            Assert.That(values["step-title:" + Location("after")].Trim(), Is.EqualTo("unregistered.after"));
        }

        [UnityTest]
        public IEnumerator PublicGroupReferencesLoadOnClickAndKeepIndependentFoldouts()
        {
            const string group = "Assets/Groups/shared.stepgroup.json";
            const string nestedGroup = "Assets/Groups/nested.stepgroup.yaml";
            var file = PreviewCatalog("Assets/foldouts.flow.json", @"{
              ""caseDefinitions"":[{""caseId"":""case"",""normal"":{""kind"":""Sequence"",""nodeId"":""root"",""children"":[
                {""kind"":""StepGroup"",""nodeId"":""first"",""path"":""Assets/Groups/shared.stepgroup.json""},
                {""kind"":""Action"",""nodeId"":""between"",""stepId"":""unregistered.between""},
                {""kind"":""StepGroup"",""nodeId"":""second"",""path"":""Assets/Groups/shared.stepgroup.json""}]}}],
              ""selection"":[{""selectionId"":""row"",""caseId"":""case""}]}" );
            Directory.CreateDirectory(Path.Combine(_cacheProject, "Assets", "Groups"));
            System.IO.File.WriteAllText(Path.Combine(_cacheProject, group), @"{
              ""schema"":""upilot.flow.stepgroup"",""schemaVersion"":1,""steps"":[
                {""kind"":""Action"",""nodeId"":""child"",""stepId"":""unregistered.child"",""timeoutMs"":3000,
                  ""arguments"":{""example"":7},""bindings"":{""inputValue"":{""input"":{""name"":""example""}}}},
                {""kind"":""StepGroup"",""nodeId"":""nested"",""path"":""Assets/Groups/nested.stepgroup.yaml""}]}");
            System.IO.File.WriteAllText(Path.Combine(_cacheProject, nestedGroup), @"schema: upilot.flow.stepgroup
schemaVersion: 1
steps:
- kind: Action
  nodeId: inner
  stepId: unregistered.inner
  timeoutMs: 5000
- kind: StepGroup
  nodeId: cycle
  path: Assets/Groups/shared.stepgroup.json
");
            var delayFirstRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = new List<string>();
            _window.ReadPublicGroupPreview = async (path, token) => {
                reads.Add(path);
                using (token.Register(() => delayFirstRead.TrySetCanceled()))
                    await delayFirstRead.Task;
                return await Task.Run(() => FlowExecutionService.ReadStepGroupPreview(_cacheProject, path, token), token);
            };
            var scan = LoadCatalog(file);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 20;
            while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.IsCompletedSuccessfully, Is.True);
            var values = new Dictionary<string, string>();
            var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (label, value, rect) => {
                if (label == null) { values.Clear(); rects.Clear(); }
                else { values[label] = value; rects[label] = rect; }
            };
            _window.InspectCatalogItem(file.sourcePath + "\nrow", "case");
            _window.ShowUtility();
            _window.position = new Rect(100, 100, 1000, 700);

            string Location(string id) => file.preview.steps.Single(step => step.nodeId == id).location;
            string first = Location("first"), second = Location("second");
            string child = "/$.steps[0]", nested = "/$.steps[1]";
            IEnumerator Paint(string label, string expected = null)
            {
                _window.Repaint();
                bool Observed() => values.TryGetValue(label, out string actual) && (expected == null || actual == expected);
                while (!Observed() && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(Observed(), Is.True, label + "; saw " + string.Join("; ", values.Select(pair => pair.Key + "=" + pair.Value)));
            }
            void Click(string label, bool arrow = false)
            {
                var rect = rects[label];
                var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(
                    arrow ? new Vector2(rect.x + 6, rect.center.y) : rect.center);
                _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = point });
                _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = point });
                values.Clear();
                rects.Clear();
            }

            yield return Paint("public-group-toggle:" + second, "False");
            Assert.That(values["public-group-toggle:" + first], Is.EqualTo("False"));
            Assert.That(reads, Is.Empty);
            Click("public-group-toggle:" + first, arrow: true);
            yield return Paint("public-group-message:" + first, "正在读取公共组…");
            Assert.That(reads, Is.EqualTo(new[] { group }));
            Assert.That(values.ContainsKey("step:" + first + child), Is.False);
            delayFirstRead.SetResult(true);
            yield return Paint("step:" + first + child, "unregistered.child / 组内步骤 / — / 3000 ms");
            Assert.That(rects["step-icon:" + first + child].x - rects["public-group-icon:" + first].x, Is.GreaterThanOrEqualTo(24f));
            Assert.That(rects["step-status:" + first + child].x, Is.EqualTo(rects["public-group-status:" + first].x).Within(1));
            Assert.That(values["public-group-toggle:" + first + nested], Is.EqualTo("False"));
            Assert.That(rects["public-group-guide-end:" + first + "/"].yMax,
                Is.EqualTo(rects["public-group-icon:" + first + nested].center.y + 1f).Within(.5f));
            Assert.That(values["public-group-toggle:" + second], Is.EqualTo("False"));
            Assert.That(rects["step:" + first + child].y, Is.LessThan(rects["step:" + Location("between")].y));
            Assert.That(values.Values, Does.Contain("主流程 · 1 个步骤 · 2 个公共组"));

            Click("step-title:" + first + child);
            yield return Paint("参数绑定");
            Assert.That(values["Step ID"], Is.EqualTo("unregistered.child"));
            Assert.That(values["配置参数"], Does.Contain("example"));
            Assert.That(values["参数绑定"], Does.Contain("inputValue"));
            Click("step-title:" + first + child);
            yield return Paint("public-group-toggle:" + first + nested, "False");
            Click("public-group-title:" + first + nested);
            yield return Paint("step:" + first + nested + child);
            Assert.That(rects["step-icon:" + first + nested + child].x - rects["public-group-icon:" + first + nested].x,
                Is.GreaterThanOrEqualTo(24f));
            Assert.That(rects["step-status:" + first + nested + child].x, Is.EqualTo(rects["public-group-status:" + first].x).Within(1));
            Assert.That(reads, Is.EqualTo(new[] { group, nestedGroup }));
            string cycle = first + nested + nested;
            Assert.That(rects["public-group-guide-end:" + first + "/"].yMax,
                Is.EqualTo(rects["public-group-icon:" + first + nested].center.y + 1f).Within(.5f));
            Assert.That(rects["public-group-guide-end:" + first + nested + "/"].yMax,
                Is.EqualTo(rects["public-group-icon:" + cycle].center.y + 1f).Within(.5f));
            Click("public-group-title:" + cycle);
            yield return Paint("public-group-message:" + cycle,
                group + "\n循环引用：" + group + " → " + nestedGroup + " → " + group);

            Click("public-group-title:" + second);
            yield return Paint("step:" + second + child);
            Assert.That(values["public-group-toggle:" + second + nested], Is.EqualTo("False"));
            Click("public-group-title:" + first);
            yield return Paint("public-group-toggle:" + first, "False");
            Assert.That(values.ContainsKey("step:" + first + child), Is.False);
            Assert.That(values.ContainsKey("public-group-guide-end:" + first + "/"), Is.False);
            Assert.That(values.ContainsKey("step:" + second + child), Is.True);
            Assert.That(reads, Is.EqualTo(new[] { group, nestedGroup }));
        }

        [Test]
        public void PublicGroupPreviewRejectsMissingMalformedAndEscapingPaths()
        {
            const string path = "Assets/bad.stepgroup.json";
            Directory.CreateDirectory(Path.Combine(_cacheProject, "Assets"));
            Assert.Throws<FileNotFoundException>(() => FlowExecutionService.ReadStepGroupPreview(_cacheProject, path, default));
            System.IO.File.WriteAllText(Path.Combine(_cacheProject, path), "{\"schema\":\"upilot.flow.stepgroup\",\"schemaVersion\":1,\"steps\":{}}");
            Assert.Throws<FlowArgumentValidationException>(() => FlowExecutionService.ReadStepGroupPreview(_cacheProject, path, default));
            Assert.Throws<FlowArgumentValidationException>(() =>
                FlowExecutionService.ReadStepGroupPreview(_cacheProject, "../escaped.stepgroup.json", default));
        }

        [Test]
        public void OmissionProjectionUsesAcceptedSelectionAndCommittedRunFacts()
        {
            var final = new FlowSequence("cleanup", new FlowNode[] {
                new FlowSequence("restore", new[] { Action("reset", 1000) }, 2000), Action("exit", 1000) }, 4000);
            var branch = new FlowIf("choice", "true", Action("yes", 1000), Action("no", 1000), 2000);
            var nested = new FlowIf("repeated", "true", Action("left", 1000), Action("right", 1000), 2000);
            var normal = new FlowSequence("root", new FlowNode[] { branch,
                new FlowBoundedLoop("loop", 3, "true", null, nested, 9000) }, 11000);
            var definition = new FlowCase("case", "{}", "{}", normal, final, 20000);
            var first = new FlowCaseSelection("first", "case", "{}", 20000);
            var last = new FlowCaseSelection("last", "case", "{}", 20000);
            var suite = new FlowSuite(new[] { first, last }, true, Array.Empty<FlowFixtureGroup>(), true);
            var snapshot = Snapshot("run");
            var result = snapshot.suite.caseRuns[0];
            result.rowId = first.SelectionId;
            var child = new FlowRunCheckpointV2 { header = snapshot.run, predicateDecisions = new[] {
                new FlowPredicateDecisionCheckpoint { nodeId = "choice", known = true, value = true,
                    loopAncestry = Array.Empty<FlowLoopCoordinateCheckpoint>() },
                new FlowPredicateDecisionCheckpoint { nodeId = "repeated", known = true, value = false,
                    loopAncestry = new[] { new FlowLoopCoordinateCheckpoint { nodeId = "loop", iteration = 0 } } } } };
            snapshot.control = new FlowControlSnapshot(new FlowSuiteCheckpointV2 { suite = snapshot.suite,
                pause = new FlowPauseCheckpoint(), activeChild = child });
            var omitted = new Dictionary<string, string>();
            void Check(params string[] expected)
            {
                FlowManagementWindow.CollectPlanOmissions(omitted, definition, snapshot, result, suite);
                Assert.That(omitted.Keys, Is.EquivalentTo(expected));
            }
            Check("cleanup", "restore", "reset", "exit", "no");
            snapshot.occurrences = new[] { new FlowOccurrenceSnapshot("reset", "run/1", 0) };
            Check("exit", "no"); // A recorded child also protects both enclosing groups.
            result.rowId = last.SelectionId;
            Check("no");
            result.rowId = "unknown";
            Check("no");
            result.rowId = first.SelectionId;
            suite = new FlowSuite(new[] { first }, true, Array.Empty<FlowFixtureGroup>(), true);
            Check("no");
            result.runId = "different-run";
            Check();
        }

        [UnityTest]
        public IEnumerator RuntimePrepareDisplaysOnlyCommittedSelectionAndFrozenEntry()
        {
            var snapshot = Snapshot("run");
            FlowAction Candidate(string id, string mode, string target) => new(id, "step", "type", "revision", "{}", "json", "{}", "{}",
                1000, 1000, 10, false, null, 0, mode, target);
            var sequence = new FlowSequence("root", new FlowNode[] {
                Candidate("first", "true", "business"), Candidate("second", "check", "$end"), Action("business", 1000) }, 9000);
            snapshot.acceptedPlan = new FlowPlan("plan", new[] { new FlowCase("case", "{}", "{}", sequence, null, 99999) },
                new FlowSuite(new[] { new FlowCaseSelection("row", "case", "{}", 99999) }), "{}", "{}", "{}", 99999, 99999, "{}", "hash");
            _window.ReadCurrent = () => snapshot;
            _window.AcceptSnapshot(snapshot); _window.InspectCurrentExecution();
            var values = new Dictionary<string, string>();
            _window.ObserveGui = (label, value, rect) => { if (label != null) values[label] = value; };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 980, 700);
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 15;
            foreach (int selected in new[] { -1, 0, 1, 2 })
            {
                var parent = new FlowSuiteCheckpointV2 { suite = snapshot.suite, pause = new FlowPauseCheckpoint(),
                    activeChild = new FlowRunCheckpointV2 { header = snapshot.run, prepareSelections = selected < 0 ? Array.Empty<FlowPrepareSelection>()
                        : new[] { new FlowPrepareSelection { nodeId = "root", selected = selected } } } };
                snapshot.control = new FlowControlSnapshot(parent);
                if (selected >= 0) parent.activeChild.prepareSelections[0].selected = 0;
                _window.AcceptSnapshot(snapshot); values.Clear(); _window.Repaint();
                while (!values.ContainsKey("prepare:root") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(values["prepare:root"], Is.EqualTo(selected switch {
                    -1 => "尚无可确认的判定记录", 0 => "无匹配 → first", 1 => "命中 first → business", _ => "命中 second → $end" }));
                Assert.That(values.ContainsKey("step:root"), Is.False, "Sequence is a group, never an executable Step row.");
                Assert.That(values["step-icon:first"], Is.EqualTo(selected > 0 ? "虚线" : ""));
                Assert.That(values["step-icon:second"], Is.EqualTo(selected >= 0 ? "虚线" : ""));
                Assert.That(values["step-icon:business"], Is.Empty, "An unmarked Action still runs after a match to $end.");
                if (selected == 1) Assert.That(values["step:first"], Does.Contain("省略 / 命中"));
                if (selected == 2) Assert.That(values["step:second"], Does.Contain("命中"));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SyntaxPreviewRetainsDefaultInputsAndBindingsWithoutValidation(bool yaml)
        {
            string root = Path.Combine(Path.GetTempPath(), "upilot-detail-" + Guid.NewGuid().ToString("N"));
            string path = "Assets/case.flow." + (yaml ? "yaml" : "json");
            string json = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"preview\",\"caseDefinitions\":[{\"caseId\":\"case\","
                + "\"parameterDefaults\":{\"levelId\":10003},\"normal\":{\"nodeId\":\"fixture\",\"stepId\":\"unregistered.step\","
                + "\"arguments\":{\"emptySpawns\":true},\"bindings\":{\"levelId\":{\"input\":{\"name\":\"levelId\"}}}}}],"
                + "\"selection\":[{\"selectionId\":\"single_hero\",\"caseId\":\"case\",\"inputs\":{}}]}";
            // JSON is valid YAML; both source readers must preserve the authored values.
            try
            {
                var preview = await Task.Run(() => {
                    Directory.CreateDirectory(Path.Combine(root, "Assets"));
                    System.IO.File.WriteAllText(Path.Combine(root, path), json, new UTF8Encoding(false));
                    return FlowExecutionService.ReadFlowSourcePreview(root, path, CancellationToken.None);
                });
                Assert.That(preview.parameterDefaults["case"], Is.EqualTo("{\"levelId\":10003}"));
                Assert.That(preview.document.selection.Single().inputsJson, Is.EqualTo("{}"));
                var step = preview.steps.Single();
                Assert.That(step.nodeId, Is.EqualTo("fixture"));
                Assert.That(step.arguments, Is.EqualTo("{\"emptySpawns\":true}"));
                Assert.That(step.bindings, Is.EqualTo("{\"levelId\":{\"input\":{\"name\":\"levelId\"}}}"));
                Assert.That(step.stepId, Is.EqualTo("unregistered.step"), "Syntax preview must not execute parameter validation or require a registered Step.");
            }
            finally { await Task.Run(() => { if (Directory.Exists(root)) Directory.Delete(root, true); }); }
        }

        [Test]
        public void CorrespondingRunRequiresUniqueSourceCaseSelectionAndAcceptedIdentity()
        {
            var file = File("Assets/second.flow.yaml", "row");
            var snapshot = Snapshot("child");
            snapshot.acceptedPlan = new FlowPlan("merged", new[] { new FlowCase("file0001_case", "{}", "{}", null, null, 1000) },
                new FlowSuite(new[] { new FlowCaseSelection("file0001_row", "file0001_case", "{}", 1000) }), "{}", "{}",
                "{\"selection[0]\":{\"sourcePath\":\"Assets/second.flow.yaml\"}}", 1000, 1000, "{}", "hash");
            snapshot.suite.planHash = "hash";
            var item = snapshot.suite.caseRuns[0]; item.caseId = "file0001_case"; item.rowId = "file0001_row";
            Assert.That(_window.FindCatalogRun(snapshot, file, "case", "row"), Is.SameAs(item));
            Assert.That(_window.FindCatalogRun(snapshot, File("Assets/first.flow.yaml", "row"), "case", "row"), Is.Null);
            Assert.That(_window.FindCatalogRun(snapshot, file, "other", "row"), Is.Null);
            Assert.That(_window.FindCatalogRun(snapshot, file, "case", "other"), Is.Null);
            snapshot.suite.caseRuns = new[] { item, item };
            Assert.That(_window.FindCatalogRun(snapshot, file, "case", "row"), Is.Null, "Ambiguous submissions cannot select a run.");
            snapshot.suite.caseRuns = new[] { item };
            snapshot.suite.planHash = "other";
            Assert.That(_window.FindCatalogRun(snapshot, file, "case", "row"), Is.Null);
            snapshot.suite.planHash = "hash"; snapshot.error = "unknown";
            Assert.That(_window.FindCatalogRun(snapshot, file, "case", "row"), Is.Null);
        }

        [UnityTest]
        public IEnumerator SourcePreviewShowsDefaultsBindingsAndNoFakeInstanceThenShowsActiveFailure()
        {
            const string defaults = "{\"levelId\":10003}";
            const string acceptedInputs = "{\"levelId\":20004}";
            const string arguments = "{\"emptySpawns\":true}";
            const string bindings = "{\"levelId\":{\"input\":{\"name\":\"levelId\"}}}";
            var action = new FlowAction("node", "step", "type", "revision", arguments, "json", "{}", bindings, 1200, 9000, 10, false);
            var definition = new FlowCase("case", "{}", defaults, action, null, 99999);
            FlowPlan Plan(string inputs, string hash) => new("plan", new[] { definition },
                new FlowSuite(new[] { new FlowCaseSelection("row", "case", inputs, 99999) }), "{}", "{}",
                "{\"selection[0]\":{\"sourcePath\":\"Assets/detail.flow.yaml\"}}", 99999, 99999, "{}", hash);
            var file = File("Assets/detail.flow.yaml", "row");
            file.validation.ok = true; file.validation.compiledPlan = Plan(defaults, "preview");
            file.selection[0].selection.inputsJson = "{}";
            var snapshot = Snapshot("child");
            snapshot.busy = false; snapshot.suite.terminal = true; snapshot.suite.status = "Aborted";
            snapshot.acceptedPlan = Plan(acceptedInputs, "accepted"); snapshot.suite.planHash = "accepted";
            var result = snapshot.suite.caseRuns[0]; result.rowId = "row"; result.status = "Aborted"; result.finishedAtUtcMs = 1750;
            snapshot.run.terminal = true;
            snapshot.run.steps.Add(new FlowStepRecord { instanceId = "child/1", stage = "Completed", startedAtUtcMs = 1000, finishedAtUtcMs = 1750,
                outcome = FlowStepStatus.Failed, inputsFrozen = true, boundInputsJson = acceptedInputs,
                error = new FlowStepError { code = "STEP_EXECUTE_EXCEPTION", message = "Save scene changes before running this plan.", diagnostic = "original stack" } });
            snapshot.occurrences = new[] { new FlowOccurrenceSnapshot("node", "child/1", 0) };
            _window.ReadCurrent = () => snapshot;
            _window.AcceptSnapshot(snapshot);
            _window.DiscoverSources = (root, progress, token, scanToken) => Task.FromResult(new FlowSourceDiscoveryResult {
                complete = true, rootDirectory = root, files = new[] { file }
            });
            var scan = _window.ScanFlowSourcesAsync("Assets");
            double deadline = UnityEditor.EditorApplication.timeSinceStartup + 20;
            while (!scan.IsCompleted && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(scan.IsCompleted && !scan.IsFaulted && !scan.IsCanceled, Is.True);
            _window.InspectCatalogItem(file.sourcePath + "\nrow", "case");
            _window.ChooseDetail("definition");
            var values = new Dictionary<string, string>();
            var rects = new Dictionary<string, Rect>();
            _window.ObserveGui = (label, value, rect) => { if (label != null) { values[label] = value; rects[label] = rect; } };
            _window.ShowUtility(); _window.position = new Rect(40, 40, 980, 950);
            while (!rects.ContainsKey("step:node") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(values["源码详情状态"], Does.Contain("源码计划预览").And.Not.Contain("尚未执行"));
            Assert.That(values["step:node"], Does.Contain("计划预览"));
            Assert.That(values["查看内容"], Is.EqualTo("用例定义"));
            void Click(string label)
            {
                // Enter through the native host, including its UI Toolkit container offset.
                var point = _window.rootVisualElement.Q<IMGUIContainer>().LocalToWorld(rects[label].center);
                _window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = point });
                _window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = point });
            }
            Assert.That(values.ContainsKey("Case 默认输入"), Is.False);
            Click("input-group:source:" + file.sourcePath + "\nrow");
            values.Clear(); _window.Repaint();
            while (!values.ContainsKey("合并后 Case 输入（静态）") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(values["Selection 覆盖输入"], Is.EqualTo("无覆盖参数"));
            Assert.That(values["Case 默认输入"], Is.EqualTo(defaults));
            Assert.That(values["合并后 Case 输入（静态）"], Is.EqualTo(defaults));
            Assert.That(values.ContainsKey("步骤进度"), Is.False, "Validated source previews also omit execution progress.");
            Assert.That(rects["步骤表头"].yMax, Is.LessThan(rects["Case 默认输入"].yMin));
            Assert.That(rects["合并后 Case 输入（静态）"].yMax, Is.LessThan(rects["step-group:plan::case:Normal"].yMin));
            Click("step:node"); _window.Repaint();
            while (!values.ContainsKey("参数绑定") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(values["Node ID"], Is.EqualTo("node"));
            Assert.That(values["Instance ID"], Does.Contain("无可确认实例"));
            Assert.That(values["配置参数"], Is.EqualTo(arguments));
            Assert.That(values["参数绑定"], Is.EqualTo(bindings));
            Assert.That(values.ContainsKey("冻结输入"), Is.False, "Preview cannot invent runtime evidence.");
            // A new active run immediately replaces the source preview with its accepted plan.
            snapshot.busy = true; snapshot.suite.terminal = false; snapshot.run.terminal = false;
            result.finishedAtUtcMs = 0;
            _window.AcceptSnapshot(snapshot);
            values.Clear(); rects.Clear(); _window.Repaint();
            while (!rects.ContainsKey("step:child/1") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(_window.InspectedRunId, Is.EqualTo("child"));
            Assert.That(_window.ViewingExecution, Is.True);
            Assert.That(values["step:child/1"], Does.Contain("0.750 s"));
            Assert.That(values["step:child/1"], Does.Not.Contain("计划预览"));
            Assert.That(values["步骤进度"], Does.Contain("已完成"));
            string runtimeInputs = values.Keys.Single(key => key.StartsWith("input-group:run:"));
            Assert.That(rects["步骤表头"].yMax, Is.LessThanOrEqualTo(rects[runtimeInputs].yMin));
            Assert.That(rects[runtimeInputs].yMax, Is.LessThan(rects["step:child/1"].yMin));
            Assert.That(values[runtimeInputs], Does.Contain("本次运行输入").And.Contain("1 项"));
            Assert.That(values.ContainsKey("Case 输入（已接受计划）"), Is.False);
            Click(runtimeInputs); values.Clear(); _window.Repaint();
            while (!values.ContainsKey("Case 输入（已接受计划）") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(values["Case 输入（已接受计划）"], Is.EqualTo(acceptedInputs), "Execution must use its accepted plan, even when source changed.");
            Click("step:child/1"); _window.Repaint();
            while (!values.ContainsKey("步骤错误") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(values["Node ID"], Is.EqualTo("node"));
            Assert.That(values["Instance ID"], Is.EqualTo("child/1"));
            Assert.That(values["冻结输入"], Is.EqualTo(acceptedInputs));
            Assert.That(values["步骤错误"], Does.Contain("Save scene changes").And.Contain("original stack"));

            // The history reader seam supplies frozen evidence without touching actual reports.
            result.caseInstanceId = "case-instance"; result.finishedAtUtcMs = 1750;
            result.summarySha256 = new string('a', 64);
            result.artifacts = new[] { new FlowReportArtifact { kind = "summary", instanceId = "case-instance/",
                sha256 = result.summarySha256, bytes = 1, path = "frozen-summary.json", projectRelativePath = "frozen-summary.json" } };
            snapshot.busy = false; snapshot.suite.terminal = true; snapshot.run.terminal = true;
            _window.ReadHistory = (request, token) => Task.FromResult(new FlowManagementWindow.HistorySummary {
                runId = request.runId, operationId = request.operationId,
                steps = new[] { new FlowReportCase { id = "child/1", nodeId = "node", stepId = "step", phaseId = "Normal", outcome = "Failed" } }
            });
            _window.AcceptSnapshot(snapshot);
            values.Clear(); rects.Clear(); _window.Repaint();
            while (!values.ContainsKey("已接受 Selection 输入") && UnityEditor.EditorApplication.timeSinceStartup < deadline) yield return null;
            string historyInputs = values.Keys.Single(key => key.StartsWith("input-group:run:"));
            Assert.That(rects["步骤表头"].yMax, Is.LessThanOrEqualTo(rects[historyInputs].yMin));
            Assert.That(values[historyInputs], Does.Contain("本次运行输入").And.Contain("1 项"));
            Assert.That(values.ContainsKey("步骤进度"), Is.False, "History displays recorded results without a live progress bar.");
            Assert.That(values.ContainsKey("已接受 Selection 输入"), Is.True, "Input expansion survives completion of the same run.");
            Assert.That(values["已接受 Selection 输入"], Is.EqualTo(acceptedInputs));
            Assert.That(rects["已接受 Selection 输入"].yMax, Is.LessThan(rects["step:child/1"].yMin));
        }

        [TestCase("Executing")]
        [TestCase("Cleaning")]
        [TestCase("ResourceCleaning")]
        public void RetainedTimingUsesLastObservationAndDoesNotClaimCompletion(string stage)
        {
            var record = new FlowStepRecord { stage = stage, startedAtUtcMs = 1000 };
            FlowManagementWindow.GetStepTiming(record, out _, out var duration, 3000, live: false);
            Assert.That(duration.text, Is.EqualTo("2.000 s"));
            Assert.That(duration.tooltip, Does.Contain("截至快照").And.Contain("不表示步骤仍在运行").And.Not.Contain("耗时（进行中）"));
            Assert.That(record.finishedAtUtcMs, Is.Zero);
            FlowManagementWindow.GetStepTiming(record, out _, out var unknown, 0, live: false);
            Assert.That(unknown.text, Is.EqualTo("未知"), "A legacy snapshot without an observation timestamp cannot invent elapsed time.");
        }

        [Test]
        public void StepTimingUsesRecordedCompletionAndExecutionTimeoutRemainsSeparateFromCleanup()
        {
            var action = Action("action", 1200);
            var definition = new FlowCase("case", "{}", "{}", action, null, 99999);
            var record = new FlowStepRecord { stage = "Completed", startedAtUtcMs = 1000, finishedAtUtcMs = 1750 };
            FlowManagementWindow.GetStepTiming(record, out _, out var duration, 900000);
            Assert.That(duration.text, Is.EqualTo("0.750 s"));
            Assert.That(FlowManagementWindow.PlanActions(definition.Normal).Single().TimeoutMs, Is.EqualTo(1200));
            Assert.That(action.CleanupTimeoutMs, Is.EqualTo(9000));
            Assert.That(FlowManagementWindow.PlanActions(definition.Finally), Is.Empty);
        }

        [TestCase("node", "Normal", true, "历史中文副标题")]
        [TestCase("wrong", "Normal", false, "历史中文副标题")]
        [TestCase("node", "Finally", false, "历史中文副标题")]
        [TestCase("node", "Normal", true, null)]
        public void NativeHistoryChecksNodeAndPhaseAgainstFrozenAcceptedPlan(string node, string phase, bool valid, string subtitle)
        {
            string root = Path.Combine(Path.GetTempPath(), "upilot-flowrunner-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string path = Path.Combine(root, "summary.json");
                byte[] bytes = Encoding.UTF8.GetBytes("{\"version\":1,\"runId\":\"run\",\"operationId\":\"op\",\"cases\":[{\"id\":\"run/1\",\"nodeId\":\""
                    + node + "\",\"stepId\":\"step\"," + (subtitle == null ? "" : "\"subtitle\":\"" + subtitle + "\",")
                    + "\"phaseId\":\"" + phase + "\",\"outcome\":\"Succeeded\"}]}");
                System.IO.File.WriteAllBytes(path, bytes);
                using var hash = SHA256.Create();
                var request = new FlowManagementWindow.HistoryRequest {
                    native = true, projectRoot = root, reportDirectory = root, path = path, relativePath = "summary.json",
                    bytes = bytes.Length, sha256 = string.Concat(hash.ComputeHash(bytes).Select(b => b.ToString("x2"))),
                    runId = "run", operationId = "op",
                    steps = new[] { new FlowStepItem { instanceId = "node", stepId = "step", phase = "Normal" } }
                };
                // Reports live beneath the project; use a separate project root for containment verification.
                request.projectRoot = Path.GetDirectoryName(root);
                request.relativePath = Path.GetFileName(root) + "/summary.json";
                if (valid)
                {
                    var step = FlowManagementWindow.ReadHistoryFile(request, default).steps.Single();
                    Assert.That(step.nodeId, Is.EqualTo("node"));
                    Assert.That(step.subtitle, Is.EqualTo(subtitle), "Missing historical titles stay absent rather than borrowing current declarations.");
                }
                else Assert.Throws<InvalidDataException>(() => FlowManagementWindow.ReadHistoryFile(request, default));
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
