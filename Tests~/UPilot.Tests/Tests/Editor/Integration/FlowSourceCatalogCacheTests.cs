using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowSourceCatalogCacheTests
    {
        private string _project;
        private FlowSourceCatalogCache _cache;
        private FlowManagementWindow _window;
        private DateTime _deadline;
        private UPilotFlowRunnerConfig _options;

        [SetUp] public async Task SetUp()
        {
            _deadline = DateTime.UtcNow.AddSeconds(25);
            _project = Path.Combine(Path.GetTempPath(), "upilot-source-cache-" + Guid.NewGuid().ToString("N"));
            await Task.Run(() => Directory.CreateDirectory(Path.Combine(_project, "Assets")));
            _cache = new FlowSourceCatalogCache(_project);
            _options = new UPilotFlowRunnerConfig();
            _window = NewWindow();
        }

        private FlowManagementWindow NewWindow()
        {
            var window = ScriptableObject.CreateInstance<FlowManagementWindow>();
            window.RestoreCatalogOnOpen = false;
            window.CatalogCache = _cache;
            window.ReadScanOptions = () => _options;
            window.ReadCSharpCatalog = () => Array.Empty<FlowSourceCatalogFile>();
            window.ReadCurrent = () => new FlowExecutionService.CurrentSnapshot { initialized = true };
            window.ReadLatestRun = (key, token) => Task.FromResult<FlowLastRunRecord>(null);
            window.AcceptSnapshot(window.ReadCurrent());
            // This fixture isolates catalog cache restore from any retained run-session focus.
            window.InspectCatalogItem(null);
            return window;
        }

        [TearDown] public async Task TearDown()
        {
            if (_window != null) EditorWindowTestCleanup.Close(_window);
            await _cache.PendingWrites;
            _cache.ForgetMemory();
            FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.Preview");
            FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.Cache");
            await Task.Run(() => Directory.Delete(_project, true));
        }

        private async Task Within(Task work)
        {
            TimeSpan remaining = _deadline - DateTime.UtcNow;
            Assert.That(remaining, Is.GreaterThan(TimeSpan.Zero), "The original test deadline expired.");
            Assert.That(await Task.WhenAny(work, Task.Delay(remaining)), Is.SameAs(work));
            await work;
        }

        private async Task Until(Func<bool> predicate)
        {
            while (!predicate())
            {
                Assert.That(DateTime.UtcNow, Is.LessThan(_deadline));
                await Task.Delay(1);
            }
        }

        private Task Write(string path, string content) => Task.Run(() => {
            string absolute = Path.Combine(_project, path);
            Directory.CreateDirectory(Path.GetDirectoryName(absolute));
            File.WriteAllText(absolute, content);
        });

        private static TaskCompletionSource<T> Gate<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static FlowSourcePreview Preview(string json = Native) =>
            FlowExecutionService.DescribeFlowSourcePreview(json, false, default);
        private static FlowSourceCatalogFile Source(string path, FlowSourcePreview preview = null) =>
            FlowExecutionService.PresentationFile(path, preview ?? Preview());
        private Task Save(params FlowSourceCatalogFile[] files) => _cache.SaveAsync(new FlowSourceCatalogCache.Snapshot {
            rootDirectory = "Assets", scanComplete = true, lastScanUtcMs = 1000,
            paths = files.Where(file => file.csharpSource == null).Select(file => file.sourcePath).ToArray(),
            files = files.Select(FlowSourceCatalogCache.Entry.From).ToArray()
        });

        private const string Native = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"preview\","
            + "\"caseDefinitions\":[{\"caseId\":\"case\",\"parameterDefaults\":{\"value\":1},\"normal\":{\"kind\":\"Action\",\"nodeId\":\"n\","
            + "\"stepId\":\"unregistered.preview.step\",\"arguments\":{\"businessValue\":-10},\"bindings\":{\"value\":\"case.value\"},\"timeoutMs\":-5}}],"
            + "\"selection\":[{\"caseId\":\"case\",\"selectionId\":\"row\",\"inputs\":{\"value\":2}}]}";

        [Test]
        public async Task CompleteSnapshotRoundTripsWithoutValidationAuthorityOrSourceAccess()
        {
            const string path = "Assets/deleted.flow.json";
            var file = Source(path);
            file.preview.document.subtitle = "缓存副标题";
            file.preview.cases.Single().subtitle = "缓存用例";
            file.preview.document.selection.Single().subtitle = "缓存数据行";
            file.preview.steps.Single().prepare = "check";
            file.preview.steps.Single().onMatchStartAt = "$end";
            file.preview.steps.Single().parentLocation = "caseDefinitions[0].normal";
            file.validation = new FlowSourceValidationResult { ok = true, authoredPlanJson = "EXECUTION_RECEIPT_MUST_NOT_BE_STORED", planHash = "hash" };
            var failure = Source("Assets/broken.flow.yaml", new FlowSourcePreview { diagnostics = new[] {
                new FlowSourceDiagnostic { severity = "error", code = "SYNTAX", message = "unfinished source" }
            } });
            var code = new FlowSourceCatalogFile { sourcePath = "csharp:Assembly/Type/Build()", sourceFormat = "csharp", pending = true,
                csharpSource = new FlowCSharpPlanSource { sourceKey = "csharp:Assembly/Type/Build()", displayName = "code", valid = true },
                preview = Preview() };
            await Within(Save(file, failure, code));
            _cache.ForgetMemory();
            var snapshot = await _cache.LoadAsync("Assets");
            Assert.That(snapshot.files, Has.Length.EqualTo(3));
            Assert.That(snapshot.paths, Does.Contain(path), "Deleted files remain visible until an explicit reload.");
            var restored = snapshot.files[0].Restore();
            Assert.That(restored.preview.document.subtitle, Is.EqualTo("缓存副标题"));
            Assert.That(restored.preview.cases.Single().subtitle, Is.EqualTo("缓存用例"));
            Assert.That(restored.selection.Single().selection.subtitle, Is.EqualTo("缓存数据行"));
            Assert.That(FlowManagementWindow.BuildCatalogTree(restored).Title, Is.EqualTo("[JSON] 缓存副标题"));
            Assert.That(restored.validation, Is.Null);
            Assert.That(restored.unvalidated, Is.True);
            Assert.That(restored.preview.rawJson, Is.EqualTo(Native));
            Assert.That(restored.preview.parameterDefaults["case"], Is.EqualTo("{\"value\":1}"));
            Assert.That(restored.preview.cases.Single().key, Is.EqualTo(file.preview.cases.Single().key));
            Assert.That(restored.preview.steps.Single().bindings, Does.Contain("case.value"));
            Assert.That(restored.preview.steps.Single().prepare, Is.EqualTo("check"));
            Assert.That(restored.preview.steps.Single().onMatchStartAt, Is.EqualTo("$end"));
            Assert.That(restored.preview.steps.Single().parentLocation, Is.EqualTo("caseDefinitions[0].normal"));
            Assert.That(restored.selection.Single().selection.inputsJson, Is.EqualTo("{\"value\":2}"));
            Assert.That(restored.selection.Single().ok, Is.False);
            Assert.That(snapshot.files[1].Restore().preview.diagnostics.Single().code, Is.EqualTo("SYNTAX"));
            Assert.That(snapshot.files[2].Restore().preview.steps.Single().timeout, Is.EqualTo("-5 ms"));
            string raw = await Task.Run(() => File.ReadAllText(_cache.CachePath));
            Assert.That(raw, Does.Not.Contain("EXECUTION_RECEIPT_MUST_NOT_BE_STORED").And.Not.Contain("planHash"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task PublicGroupPreviewFieldsRoundTripAndRemainOptionalForLegacyCache(bool legacy)
        {
            var file = Source("Assets/groups.flow.json");
            file.preview.steps.Single().sourcePath = "Assets/environment.stepgroup.yaml";
            file.preview.steps.Single().stepGroupPath = "Assets/inner.stepgroup.json";
            await Within(Save(file));
            if (legacy)
                await Within(Task.Run(() => {
                    var json = FlowStepJsonCodec.ParseObject(File.ReadAllText(_cache.CachePath));
                    var step = json.Element("files").Elements().Single().Element("preview").Element("steps").Elements().Single();
                    step.Element("sourcePath").Remove(); step.Element("stepGroupPath").Remove();
                    File.WriteAllText(_cache.CachePath, FlowStepJsonCodec.WriteJson(json));
                }));
            var pending = _cache.LoadAsync("Assets");
            await Within(pending);
            var restored = (await pending).files.Single().Restore().preview.steps.Single();
            Assert.That(restored.sourcePath, Is.EqualTo(legacy ? null : "Assets/environment.stepgroup.yaml"));
            Assert.That(restored.stepGroupPath, Is.EqualTo(legacy ? null : "Assets/inner.stepgroup.json"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SuiteGroupRoundTripsAndIsOptionalForOldCatalogCaches(bool legacy)
        {
            var file = Source("Assets/grouped-suite.flow.json");
            file.preview.document.suiteGroup = "冒烟 Smoke";
            await Within(Save(file));
            if (legacy)
                await Within(Task.Run(() => {
                    var json = FlowStepJsonCodec.ParseObject(File.ReadAllText(_cache.CachePath));
                    json.Element("files").Elements().Single().Element("preview").Element("document").Element("suiteGroup").Remove();
                    File.WriteAllText(_cache.CachePath, FlowStepJsonCodec.WriteJson(json));
                }));
            var pending = _cache.LoadAsync("Assets");
            await Within(pending);
            Assert.That((await pending).files.Single().Restore().preview.document.suiteGroup,
                Is.EqualTo(legacy ? null : "冒烟 Smoke"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ReopeningUsesMemoryOrDiskSnapshotWithoutReadingSourcesOrDiscoveringCSharp(bool domainReload)
        {
            const string path = "Assets/one.flow.json";
            await Write(path, "{");
            await Save(Source(path));
            await _window.RestoreSourceCatalogAsync("Assets");
            EditorWindowTestCleanup.Close(_window);
            await _cache.PendingWrites;
            if (domainReload) _cache.ForgetMemory();
            _window = NewWindow();
            int reads = 0;
            _window.ReadSourcePreview = (source, token) => { reads++; throw new Exception("Source read during reopen"); };
            _window.ReadCSharpCatalog = () => { reads++; throw new Exception("Declaration scan during reopen"); };
            _window.DiscoverSources = (root, progress, token, stop) => { reads++; throw new Exception("Scan during reopen"); };
            using var sourceLock = new FileStream(Path.Combine(_project, path), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (domainReload) await Within(_window.RestoreSourceCatalogAsync("Assets"));
            else
            {
                using var cacheLock = new FileStream(_cache.CachePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                await Within(_window.RestoreSourceCatalogAsync("Assets"));
            }
            var file = _window.CatalogFiles.Single();
            _window.InspectCatalogItem(path);
            _window.SetCatalogExpanded(path, true);
            _window.InspectCatalogItem(path + "\nrow", "case");
            _window.Refresh(UnityEditor.EditorApplication.timeSinceStartup);
            Assert.That(reads, Is.Zero);
            Assert.That(file.preview.steps.Single().stepId, Is.EqualTo("unregistered.preview.step"));
        }

        [Test]
        public async Task RefreshReadsEachKnownSourceOnceAndScanDiscoversAdditions()
        {
            const string oldPath = "Assets/old.flow.json", newPath = "Assets/new.flow.yaml";
            await Write(oldPath, Native);
            await Save(Source(oldPath));
            await _window.RestoreSourceCatalogAsync("Assets");
            await Write(newPath, "name: added\nsteps: []");
            int reads = 0, scans = 0;
            _window.ReadSourcePreview = (path, token) => { reads++; return Task.Run(() => FlowExecutionService.ReadFlowSourcePreview(_project, path, token), token); };
            await Within(_window.RefreshFlowSourcesAsync("Assets"));
            Assert.That(reads, Is.EqualTo(1));
            Assert.That(_window.CatalogFiles.Select(file => file.sourcePath), Is.EqualTo(new[] { oldPath }));
            var current = _window.CatalogFiles.Single();
            _window.InspectCatalogItem(oldPath);
            _window.InspectCatalogItem(oldPath + "\nrow", "case");
            _window.SetCatalogExpanded(oldPath, false); _window.SetCatalogExpanded(oldPath, true);
            Assert.That(reads, Is.EqualTo(1), "Browsing is memory-only.");
            _window.DiscoverSources = (root, progress, token, stop) => {
                scans++;
                return FlowExecutionService.DiscoverFlowSourcesAsyncCore(_project, root, progress, token, stop,
                    async (path, ct) => Source(path, await _window.ReadSourcePreview(path, ct)), _window.ReadCSharpCatalog);
            };
            await Within(_window.ScanFlowSourcesAsync("Assets"));
            Assert.That(scans, Is.EqualTo(1));
            Assert.That(reads, Is.EqualTo(3), "Each discovered JSON/YAML source is read exactly once per scan.");
            Assert.That(_window.CatalogFiles.Select(file => file.sourcePath), Is.EquivalentTo(new[] { oldPath, newPath }));
            Assert.That(_window.CatalogFiles.All(file => file.validation == null && file.unvalidated), Is.True);
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async Task RefreshHonorsTypesAndChangingOptionsDoesNotInvalidateSnapshot(bool json, bool code)
        {
            await Save(Source("Assets/one.flow.json"));
            await _window.RestoreSourceCatalogAsync("Assets");
            int sourceReads = 0, codeReads = 0, saves = 0;
            var original = _window.CatalogFiles.Single();
            _window.ReadSourcePreview = (path, token) => { sourceReads++; return Task.FromResult(Preview()); };
            _window.ReadCSharpCatalog = () => { codeReads++; return Array.Empty<FlowSourceCatalogFile>(); };
            _window.SaveScanOptions = value => { saves++; _options = value; return Task.CompletedTask; };
            await _window.SetScanOptionsAsync(json, code);
            Assert.That(saves, Is.EqualTo(1));
            Assert.That(sourceReads + codeReads, Is.Zero);
            Assert.That(_window.CatalogFiles.Single(), Is.SameAs(original));
            await _window.RefreshFlowSourcesAsync("Assets");
            Assert.That(sourceReads, Is.EqualTo(json ? 1 : 0));
            Assert.That(codeReads, Is.EqualTo(code ? 1 : 0));
            Assert.That(_cache.ReadMemory().scanJsonYaml, Is.EqualTo(json));
            Assert.That(_cache.ReadMemory().scanCSharp, Is.EqualTo(code));
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task CSharpScanAndRefreshBuildOnceAndReopenUsesPresentationOnly(bool scan, bool disk)
        {
            _options = new UPilotFlowRunnerConfig { scanJsonYaml = false, scanCSharp = true };
            var source = new FlowCSharpPlanSource { sourceKey = "csharp:Preview/Build", valid = true,
                displayName = "Preview", backgroundSafe = true, captureMethod = "Capture" };
            var declaration = new FlowSourceCatalogFile { sourcePath = source.sourceKey, csharpSource = source, pending = true };
            await Save(declaration); await _window.RestoreSourceCatalogAsync("Assets");
            int builds = 0, discoveries = 0, captures = 0;
            int mainThread = Thread.CurrentThread.ManagedThreadId;
            _window.ReadCSharpCatalog = () => {
                Assert.That(Thread.CurrentThread.ManagedThreadId, Is.Not.EqualTo(mainThread));
                discoveries++; return new[] { declaration };
            };
            _window.ReadSourcePreview = (path, token) => throw new Exception("C# preview must not read source files");
            _window.ReadCSharpPreview = (item, token) => FlowExecutionService.ReadCSharpFlowSourcePreviewAsyncCore(item, (key, revision) => {
                Assert.That(Thread.CurrentThread.ManagedThreadId, Is.Not.EqualTo(mainThread)); builds++; return Native;
            }, token, () => { Assert.That(Thread.CurrentThread.ManagedThreadId, Is.EqualTo(mainThread)); captures++; });
            await Within(scan ? _window.ScanFlowSourcesAsync("Assets") : _window.RefreshFlowSourcesAsync("Assets"));
            var file = _window.CatalogFiles.Single();
            Assert.That(file.preview.cases, Has.Length.EqualTo(1));
            Assert.That(file.validation, Is.Null);
            Assert.That(file.unvalidated, Is.True);
            Assert.That(_window.CatalogNotice, Does.Contain("已生成 C# 用例定义 1 个"));
            _window.SelectCatalogRows(new[] { file.sourcePath });
            _window.InspectCatalogItem(file.sourcePath + "\nrow", "case");
            _window.SetCatalogExpanded(file.sourcePath, true);
            _window.Refresh(UnityEditor.EditorApplication.timeSinceStartup);
            Assert.That(builds, Is.EqualTo(1)); Assert.That(discoveries, Is.EqualTo(1)); Assert.That(captures, Is.EqualTo(1));
            EditorWindowTestCleanup.Close(_window); await Within(_cache.PendingWrites);
            if (disk) _cache.ForgetMemory();
            _window = NewWindow();
            _window.ReadCSharpCatalog = () => throw new Exception("Reopen must not discover declarations");
            _window.ReadCSharpPreview = (item, token) => throw new Exception("Reopen must not build plans");
            _window.ReadSourcePreview = (path, token) => throw new Exception("Reopen must not read sources");
            await Within(_window.RestoreSourceCatalogAsync("Assets"));
            file = _window.CatalogFiles.Single();
            Assert.That(file.preview.steps.Single().stepId, Is.EqualTo("unregistered.preview.step"));
            Assert.That(FlowManagementWindow.CatalogDefinitionCount(file), Is.EqualTo(1));
            Assert.That(file.validation?.ok, Is.Not.True);
            Assert.That(file.csharpSource.backgroundSafe, Is.True);
            Assert.That(file.csharpSource.captureMethod, Is.EqualTo("Capture"));
            Assert.That(builds, Is.EqualTo(1)); Assert.That(captures, Is.EqualTo(1));
        }

        [Test]
        public async Task CSharpFailureDoesNotHideSourceOrPreventLaterBuildersAndUncheckedTypeDoesNotBuild()
        {
            _options = new UPilotFlowRunnerConfig { scanJsonYaml = false, scanCSharp = true };
            var sources = new[] { "broken", "valid" }.Select(name => new FlowCSharpPlanSource {
                sourceKey = "csharp:cache-preview/" + name, valid = true, displayName = name }).ToArray();
            _window.ReadCSharpCatalog = () => sources.Select(item => new FlowSourceCatalogFile {
                sourcePath = item.sourceKey, csharpSource = item, pending = true }).ToArray();
            int builds = 0;
            _window.ReadCSharpPreview = (item, token) => FlowExecutionService.ReadCSharpFlowSourcePreviewAsyncCore(item, (key, revision) => {
                builds++; if (key == sources[0].sourceKey) throw new InvalidOperationException("cache preview failure"); return Native;
            }, token);
            LogAssert.Expect(LogType.Error, new Regex("生成 C# 展示内容：" + Regex.Escape(sources[0].sourceKey)));
            try
            {
                await Within(_window.ScanFlowSourcesAsync("Assets"));
                Assert.That(builds, Is.EqualTo(2));
                Assert.That(_window.CatalogFiles, Has.Count.EqualTo(2));
                Assert.That(_window.CatalogFiles.First().preview.diagnostics.Single().severity, Is.EqualTo("error"));
                Assert.That(_window.CatalogFiles.Last().preview.cases, Has.Length.EqualTo(1));
                _options = new UPilotFlowRunnerConfig { scanJsonYaml = true, scanCSharp = false };
                _window.DiscoverSources = (root, progress, token, stop) => FlowExecutionService.DiscoverFlowSourcesAsyncCore(
                    _project, root, progress, token, stop, (path, ct) => throw new Exception("No files expected"),
                    _window.ReadCSharpCatalog, true, false, _window.ReadCSharpPreview);
                await Within(_window.ScanFlowSourcesAsync("Assets"));
                Assert.That(builds, Is.EqualTo(2));
                Assert.That(_window.CatalogFiles, Is.Empty);
            }
            finally { FlowExecutionService.CloseFlowPresentationDiagnostics("FlowRunner.CSharpPreview:" + sources[0].sourceKey); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ClosingDuringCSharpWorkerPreservesSnapshotAndRejectsLateResult(bool discovery)
        {
            var source = new FlowCSharpPlanSource { sourceKey = "csharp:suspended/Build", valid = true, backgroundSafe = true };
            var declaration = new FlowSourceCatalogFile { sourcePath = source.sourceKey, csharpSource = source, preview = Preview() };
            await Save(declaration); await _window.RestoreSourceCatalogAsync("Assets");
            _options = new UPilotFlowRunnerConfig { scanJsonYaml = false, scanCSharp = true };
            var started = Gate<bool>();
            using var release = new ManualResetEventSlim(false);
            int mainThread = Thread.CurrentThread.ManagedThreadId, builds = 0;
            void SuspendWorker()
            {
                Assert.That(Thread.CurrentThread.ManagedThreadId, Is.Not.EqualTo(mainThread));
                started.TrySetResult(true);
                // This bounded worker-only wait has no main-thread continuation dependency.
                if (!release.Wait(_deadline - DateTime.UtcNow)) throw new TimeoutException("Test worker gate was not released.");
            }
            _window.ReadCSharpCatalog = () => { if (discovery) SuspendWorker(); return new[] { declaration }; };
            CancellationToken captured = default;
            _window.ReadCSharpPreview = (item, token) => {
                captured = token;
                return FlowExecutionService.ReadCSharpFlowSourcePreviewAsyncCore(item, (key, revision) => {
                    builds++; SuspendWorker(); return "{}";
                }, token);
            };
            Task work = _window.RefreshFlowSourcesAsync("Assets");
            try
            {
                await Within(started.Task); Assert.That(work.IsCompleted, Is.False);
                EditorWindowTestCleanup.Close(_window); await Within(_cache.PendingWrites);
                if (!discovery) Assert.That(captured.IsCancellationRequested, Is.True);
                Assert.That(work.IsCompleted, Is.False, "Cancellation must not claim the held worker already terminated.");
                _window = NewWindow(); await Within(_window.RestoreSourceCatalogAsync("Assets"));
                release.Set();
                await Within(work);
                Assert.That(builds, Is.EqualTo(discovery ? 0 : 1));
                Assert.That(_window.CatalogFiles.Single().preview.rawJson, Is.EqualTo(Native));
            }
            finally { release.Set(); await Within(work); }
        }

        [Test]
        public async Task BothTypesUncheckedKeepsSnapshotAndDoesNotLoad()
        {
            await Save(Source("Assets/one.flow.json"));
            await _window.RestoreSourceCatalogAsync("Assets");
            var original = _window.CatalogFiles.Single();
            _options = new UPilotFlowRunnerConfig { scanJsonYaml = false, scanCSharp = false };
            _window.DiscoverSources = (root, progress, token, stop) => throw new Exception("Unexpected scan");
            _window.ReadSourcePreview = (path, token) => throw new Exception("Unexpected read");
            await _window.ScanFlowSourcesAsync("Assets");
            await _window.RefreshFlowSourcesAsync("Assets");
            Assert.That(_window.CatalogFiles.Single(), Is.SameAs(original));
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        public async Task DiscoverySkipsUnselectedKindsWithoutInvokingTheirReaders(bool json, bool code)
        {
            await Write("Assets/one.flow.json", Native);
            int fileCalls = 0, codeCalls = 0;
            var result = await FlowExecutionService.DiscoverFlowSourcesAsyncCore(_project, "Assets", null, default, default,
                (path, token) => { fileCalls++; return Task.FromResult(Source(path)); },
                () => { codeCalls++; return Array.Empty<FlowSourceCatalogFile>(); }, json, code);
            Assert.That(fileCalls, Is.EqualTo(json ? 1 : 0));
            Assert.That(codeCalls, Is.EqualTo(code ? 1 : 0));
            Assert.That(result.files.Length, Is.EqualTo(fileCalls));
        }

        [Test]
        public async Task FirstOpenWithoutCacheLoadsOnceAndRootMismatchDoesNotOverwrite()
        {
            int calls = 0;
            _window.DiscoverSources = (root, progress, token, stop) => {
                calls++;
                return Task.FromResult(new FlowSourceDiscoveryResult { complete = true, files = new[] { Source("Assets/one.flow.json") } });
            };
            await _window.RestoreSourceCatalogAsync("Assets");
            Assert.That(calls, Is.EqualTo(1));
            await _window.RestoreSourceCatalogAsync("Assets");
            Assert.That(calls, Is.EqualTo(1));
            await _window.RestoreSourceCatalogAsync("Assets/Other");
            Assert.That(_window.CatalogNotice, Does.Contain("根目录已修改"));
            Assert.That((await _cache.LoadAsync("Assets")).rootDirectory, Is.EqualTo("Assets"));
        }

        [Test]
        public async Task MissingDuplicateAndCollidingIdsAndMalformedStepsRemainVisible()
        {
            const string json = "{\"format\":\"wrong\",\"schemaVersion\":-1,\"caseDefinitions\":["
                + "{\"normal\":[{}, {\"stepId\":\"unknown\"}]},{\"caseId\":\"dup\",\"normal\":{\"kind\":\"If\",\"then\":[{\"stepId\":\"nested\"}]}},{\"caseId\":\"dup\"}],"
                + "\"selection\":[{}, {\"selectionId\":\"dup\",\"caseId\":\"dup\"},{\"selectionId\":\"dup\"},{\"selectionId\":\"selection[0]\"},{\"selectionId\":\"case:dup\"}]}";
            var preview = await Task.Run(() => Preview(json));
            Assert.That(preview.cases.Length, Is.EqualTo(3));
            Assert.That(preview.cases.Select(item => item.key).Distinct().Count(), Is.EqualTo(3));
            Assert.That(preview.document.selection.Length, Is.EqualTo(5));
            Assert.That(preview.document.selection.Select(item => item.catalogKey).Distinct().Count(), Is.EqualTo(5));
            Assert.That(preview.steps.Length, Is.EqualTo(4));
            Assert.That(preview.steps.First().title, Is.EqualTo("未填写 Step"));
            Assert.That(preview.steps.Last().depth, Is.EqualTo(1));
            var file = Source("Assets/invalid.flow.json", preview);
            await Save(file); await _window.RestoreSourceCatalogAsync("Assets");
            file = _window.CatalogFiles.Single();
            _window.ReadCurrent = () => new FlowExecutionService.CurrentSnapshot { initialized = true };
            _window.AcceptSnapshot(_window.ReadCurrent());
            Assert.That(_window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Suites), Is.True);
            var missing = file.selection.First().selection;
            _window.SelectCatalogRows(new[] { file.sourcePath + "\n" + missing.catalogKey });
            _window.CheckHighlightedMatches();
            Assert.That(_window.SelectedCatalogRequests().Single().selectionIds, Is.EqualTo(new[] { "" }),
                "Presentation identities must never replace authored IDs in runtime validation.");
            var group = FlowManagementWindow.BuildCatalogTree(file, FlowManagementWindow.CatalogViewMode.Suites).Children.First(node => node.CaseId == "dup" && node.RunIds.Length > 0);
            _window.SelectCatalogRows(new[] { group.Key });
            _window.SetSuiteRowChecked(file.sourcePath + "\n" + missing.catalogKey, false);
            _window.CheckHighlightedMatches();
            Assert.That(_window.SelectedCatalogRequests().Single().selectionIds, Is.EqualTo(new[] { "dup" }),
                "Case rows must submit the original authored Selection ID, including ambiguous ones.");
            _window.SelectCatalogRows(new[] { file.sourcePath });
            _window.CheckHighlightedMatches();
            Assert.That(_window.SelectedCatalogRequests().Single().selectionIds, Is.EqualTo(file.selection.Select(row => row.selection.selectionId).ToArray()),
                "Select-all includes authored Suite identities, including malformed ones; validation is deferred to run time.");
        }

        [TestCase("json")]
        [TestCase("yaml")]
        public async Task NativePreviewReadsAuthoredStepsWithoutRegistryOrBusinessValidation(string format)
        {
            string path = "Assets/native.flow." + format;
            string text = format == "json" ? Native : "format: upilot.flow\nschemaVersion: 2\nname: preview\ncaseDefinitions:\n"
                + "- caseId: case\n  normal:\n    kind: Action\n    nodeId: n\n    stepId: unregistered.preview.step\n    arguments: {businessValue: -10}\n    timeoutMs: -5\n"
                + "selection:\n- {caseId: case, selectionId: row, inputs: {}}\n";
            await Write(path, text);
            var preview = await Task.Run(() => FlowExecutionService.ReadFlowSourcePreview(_project, path, default));
            Assert.That(preview.document.caseIds, Is.EqualTo(new[] { "case" }));
            Assert.That(preview.document.selection.Single().selectionId, Is.EqualTo("row"));
            Assert.That(preview.steps.Single().stepId, Is.EqualTo("unregistered.preview.step"));
            Assert.That(preview.steps.Single().arguments, Does.Contain("-10"));
            Assert.That(preview.steps.Single().timeout, Is.EqualTo("-5 ms"));
        }

        [Test]
        public async Task ConcisePreviewShowsControlNodesWithoutExternalDataOrFixturePreparation()
        {
            const string path = "Assets/concise.flow.yaml";
            await Write(path, "schemaVersion: 2\nname: concise\ndata: {from_json: missing.json}\nsteps:\n"
                + "- action: missing.business.action\n  value: -1\n  timeout: 3s\n- repeat_while:\n    condition: {exists: '#item'}\n    max_iterations: 2\n    steps:\n    - action: missing.loop.action\nfixture:\n  setup:\n  - action: missing.fixture.setup\n  teardown:\n  - action: missing.fixture.teardown\n");
            var preview = await Task.Run(() => FlowExecutionService.ReadFlowSourcePreview(_project, path, default));
            Assert.That(preview.conciseYaml, Is.True);
            Assert.That(preview.document.selection, Is.Empty);
            Assert.That(preview.steps.Select(item => item.stepId).Where(id => id != ""), Is.EqualTo(new[] {
                "missing.business.action", "missing.loop.action", "missing.fixture.setup", "missing.fixture.teardown" }));
            Assert.That(preview.steps.Any(item => item.kind == "repeat_while"), Is.True);
            Assert.That(preview.steps[0].arguments, Does.Contain("\"value\":-1"));
            Assert.That(preview.steps[0].timeout, Is.EqualTo("3s"));
            Assert.That(File.Exists(Path.Combine(_project, "Assets/missing.json")), Is.False);
        }

        [TestCase("json", "{")]
        [TestCase("yaml", "steps: [")]
        public async Task RefreshReadFailureKeepsSourceAndLogsVisibleError(string format, string content)
        {
            string path = "Assets/failure.flow." + format;
            await Save(Source(path));
            await _window.RestoreSourceCatalogAsync("Assets");
            await Write(path, content);
            _window.ReadSourcePreview = (source, token) => Task.Run(() => FlowExecutionService.ReadFlowSourcePreview(_project, source, token), token);
            LogAssert.Expect(LogType.Error, new Regex("读取用例内容：" + Regex.Escape(path)));
            await Within(_window.RefreshFlowSourcesAsync("Assets"));
            var file = _window.CatalogFiles.Single();
            Assert.That(file.sourcePath, Is.EqualTo(path));
            Assert.That(file.preview.diagnostics.Single().severity, Is.EqualTo("error"));
            Assert.That(file.selection, Is.Empty);
            Assert.That(file.validation, Is.Null);
        }

        [Test]
        public async Task QueuedAtomicSnapshotsKeepNewestAndLeaveNoTemporaryFiles()
        {
            await Within(Task.WhenAll(Save(Source("Assets/first.flow.json")), Save(), Save(Source("Assets/final.flow.yaml"))));
            Assert.That((await _cache.LoadAsync("Assets")).paths, Is.EqualTo(new[] { "Assets/final.flow.yaml" }));
            Assert.That(await Task.Run(() => Directory.GetFiles(Path.GetDirectoryName(_cache.CachePath), "*.tmp")), Is.Empty);
        }

        [TestCase("{")]
        [TestCase("{\"schemaVersion\":2,\"rootDirectory\":\"Assets\",\"paths\":[]}")]
        [TestCase("{\"schemaVersion\":99,\"rootDirectory\":\"Assets\",\"files\":[]}")]
        [TestCase("{\"schemaVersion\":1,\"rootDirectory\":\"Assets\",\"paths\":[\"../outside.flow.json\"]}")]
        [TestCase("{\"schemaVersion\":1,\"rootDirectory\":\"Assets\",\"paths\":[\"Assets/config.json\"]}")]
        [TestCase("{\"schemaVersion\":1,\"rootDirectory\":\"Packages\",\"paths\":[]}")]
        public async Task MalformedOrUnsafeCacheFailsWithoutRepair(string json)
        {
            await Write("Logs/UPilot/Flow/Cache/source-catalog.json", json);
            Exception observed = null;
            try { await _cache.LoadAsync("Assets"); } catch (Exception error) { observed = error; }
            Assert.That(observed, Is.Not.Null);
            Assert.That(await Task.Run(() => File.ReadAllText(_cache.CachePath)), Is.EqualTo(json));
        }

        [Test]
        public async Task LateCacheRestoreCannotReplaceNewerManualScan()
        {
            var gate = Gate<FlowSourceCatalogCache.Snapshot>();
            var started = Gate<bool>();
            CancellationToken restoreToken = default;
            _window.ReadSourceCache = (root, token) => { restoreToken = token; started.TrySetResult(true); return gate.Task; };
            Task restore = _window.RestoreSourceCatalogAsync("Assets");
            try
            {
                await Within(started.Task);
                Assert.That(restore.IsCompleted, Is.False);
                var current = Source("Assets/new.flow.json");
                _window.DiscoverSources = (root, progress, token, stop) => Task.FromResult(new FlowSourceDiscoveryResult { complete = true, files = new[] { current } });
                await Within(_window.ScanFlowSourcesAsync("Assets"));
                Assert.That(restoreToken.IsCancellationRequested, Is.True);
                gate.TrySetResult(new FlowSourceCatalogCache.Snapshot { rootDirectory = "Assets", files = Array.Empty<FlowSourceCatalogCache.Entry>() });
                await Within(restore);
                Assert.That(_window.CatalogFiles.Single(), Is.SameAs(current));
            }
            finally { gate.TrySetResult(null); await restore; }
        }

        [Test]
        public async Task StopFlushesDiscoveredSourcesWhileReaderRemainsSuspended()
        {
            var started = Gate<bool>();
            var reader = Gate<FlowSourceDiscoveryResult>();
            CancellationToken scanToken = default, operationToken = default;
            _window.DiscoverSources = (root, progress, token, stopToken) => {
                operationToken = token; scanToken = stopToken;
                progress.Report(new FlowSourceDiscoveryProgress { file = new FlowSourceCatalogFile {
                    sourcePath = "Assets/partial.flow.json", sourceFormat = "json", validationPending = true }, discoveredFiles = 1 });
                started.TrySetResult(true);
                return reader.Task;
            };
            Task scan = _window.ScanFlowSourcesAsync("Assets");
            try
            {
                await Within(started.Task); await Until(() => _window.CatalogFiles.Count == 1);
                Assert.That(scan.IsCompleted, Is.False);
                _window.StopSourceScan();
                await Within(_cache.PendingWrites);
                var partial = await _cache.LoadAsync("Assets");
                Assert.That(partial.paths, Is.EqualTo(new[] { "Assets/partial.flow.json" }));
                Assert.That(partial.scanComplete, Is.False);
                Assert.That(operationToken.IsCancellationRequested, Is.False);
                Assert.That(scanToken.IsCancellationRequested, Is.True);
                Assert.That(scan.IsCompleted, Is.False);
                reader.TrySetResult(new FlowSourceDiscoveryResult { scanStopped = true, files = new[] { Source("Assets/partial.flow.json") } });
                await Within(scan);
                Assert.That(_window.CatalogFiles.Single().preview, Is.Not.Null);
            }
            finally { reader.TrySetResult(new FlowSourceDiscoveryResult()); await scan; }
        }

        [Test]
        public async Task ClosingDuringReloadRetainsPublishedSnapshotAndRejectsLateCompletion()
        {
            var gate = Gate<FlowSourcePreview>(); var started = Gate<bool>();
            await Save(Source("Assets/partial.flow.json")); await _window.RestoreSourceCatalogAsync("Assets");
            CancellationToken readToken = default;
            _window.ReadSourcePreview = (path, token) => { readToken = token; started.TrySetResult(true); return gate.Task; };
            Task read = _window.RefreshFlowSourcesAsync("Assets");
            try
            {
                await Within(started.Task);
                Assert.That(read.IsCompleted, Is.False);
                EditorWindowTestCleanup.Close(_window);
                await Within(_cache.PendingWrites);
                Assert.That(readToken.IsCancellationRequested, Is.True);
                _window = NewWindow(); await _window.RestoreSourceCatalogAsync("Assets");
                var current = _window.CatalogFiles.Single();
                gate.TrySetResult(Preview());
                await Within(read);
                Assert.That(_window.CatalogFiles.Single(), Is.SameAs(current));
                Assert.That(current.preview, Is.Not.Null);
                Assert.That(current.preview.rawJson, Is.EqualTo(Native));
                Assert.That(_cache.ReadMemory().scanComplete, Is.True);
            }
            finally { gate.TrySetResult(Preview()); await read; }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ReloadPublishesAtomicallyAndRetainsSelectionAndExpansion(bool scan)
        {
            const string path = "Assets/existing.flow.json";
            await Save(Source(path)); await _window.RestoreSourceCatalogAsync("Assets");
            _window.SwitchCatalogView(FlowManagementWindow.CatalogViewMode.Cases);
            var original = _window.CatalogFiles.Single();
            string leafKey = FlowManagementWindow.BuildCatalogTree(_window.CatalogFiles.Single()).Children.Single(item => item.DefaultCase).Key;
            _window.SelectCatalogRows(new[] { leafKey }, leafKey);
            _window.SetCatalogExpanded(path, false);
            var started = Gate<bool>(); var release = Gate<bool>();
            var replacement = Source(path, Preview(Native.Replace("unregistered.preview.step", "replacement.step")));
            _window.ReadSourcePreview = async (source, token) => {
                started.TrySetResult(true); await release.Task; return replacement.preview;
            };
            _window.DiscoverSources = async (root, progress, token, stop) => {
                progress.Report(new FlowSourceDiscoveryProgress { discoveredFiles = 1, file = replacement });
                started.TrySetResult(true); await release.Task;
                return new FlowSourceDiscoveryResult { complete = true, files = new[] { replacement } };
            };
            Task work = scan ? _window.ScanFlowSourcesAsync("Assets") : _window.RefreshFlowSourcesAsync("Assets");
            try
            {
                await Within(started.Task);
                Assert.That(work.IsCompleted, Is.False);
                Assert.That(_window.CatalogFiles.Single(), Is.SameAs(original));
                _window.InspectCatalogItem(path);
                await Within(_window.FlushSourceCacheAsync());
                Assert.That((await _cache.LoadAsync("Assets")).files.Single().preview.rawJson, Is.EqualTo(Native));
                Assert.That(_cache.ReadMemory().scanComplete, Is.True);
                release.TrySetResult(true); await Within(work);
                Assert.That(_window.CatalogFiles.Single().preview, Is.SameAs(replacement.preview));
                Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { leafKey }));
                Assert.That(_window.IsCatalogExpanded(path), Is.False);
                Assert.That((await _cache.LoadAsync("Assets")).files.Single().preview.rawJson, Does.Contain("replacement.step"));
                Assert.That(_window.CatalogNotice, Does.Contain("文件用例定义 1 个"));
            }
            finally { release.TrySetResult(true); await Within(work); }
        }

        [Test]
        public async Task FailedReplacementScanPreservesPublishedListAndCache()
        {
            await Save(Source("Assets/original.flow.json")); await _window.RestoreSourceCatalogAsync("Assets");
            var original = _window.CatalogFiles.Single();
            _window.DiscoverSources = (root, progress, token, stop) => throw new InvalidOperationException("replacement scan failure");
            LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: replacement scan failure"));
            await Within(_window.ScanFlowSourcesAsync("Assets"));
            Assert.That(_window.CatalogFiles.Single(), Is.SameAs(original));
            Assert.That(_window.CatalogNotice, Does.Contain("保留原展示快照"));
            Assert.That(_cache.ReadMemory().scanComplete, Is.True);
            Assert.That((await _cache.LoadAsync("Assets")).files.Single().preview.rawJson, Is.EqualTo(Native));
        }

        [Test]
        public async Task BrokenCacheReportsFailureWithoutAutoScanningOrOverwriting()
        {
            await Write("Logs/UPilot/Flow/Cache/source-catalog.json", "{");
            _window.ReadCSharpCatalog = () => throw new Exception("Unexpected declaration scan");
            LogAssert.Expect(LogType.Error, new Regex("恢复展示缓存：" + Regex.Escape(_cache.CachePath)));
            await Within(_window.RestoreSourceCatalogAsync("Assets"));
            Assert.That(_window.CatalogFiles, Is.Empty);
            Assert.That(await Task.Run(() => File.ReadAllText(_cache.CachePath)), Is.EqualTo("{"));
        }

        [Test]
        public async Task CacheWriteFailureRetainsInMemoryScanResults()
        {
            await Task.Run(() => Directory.CreateDirectory(_cache.CachePath));
            var current = Source("Assets/valid.flow.json");
            _window.DiscoverSources = async (root, progress, token, stop) => {
                await Task.Run(() => Directory.Delete(_cache.CachePath));
                return new FlowSourceDiscoveryResult { complete = true, files = new[] { current } };
            };
            LogAssert.Expect(LogType.Error, new Regex("保存展示缓存：" + Regex.Escape(_cache.CachePath)));
            await Within(_window.ScanFlowSourcesAsync("Assets"));
            Assert.That(_window.CatalogFiles.Single(), Is.SameAs(current));
            Assert.That(_cache.ReadMemory().files.Single().preview, Is.SameAs(current.preview));
        }

        [Test]
        public async Task LegacyCaseSelectionRestoresAsDefaultsWithoutSelectingSuiteItems()
        {
            const string path = "Assets/legacy-case.flow.json";
            var file = Source(path, Preview(Native.Replace("\"selection\":[",
                "\"selection\":[{\"caseId\":\"case\",\"selectionId\":\"second\"},")));
            var snapshot = new FlowSourceCatalogCache.Snapshot {
                schemaVersion = 2, rootDirectory = "Assets", scanComplete = true, paths = new[] { path },
                files = new[] { FlowSourceCatalogCache.Entry.From(file) },
                selectedKeys = new[] { path + "\ncase:case" }, focusedKey = path + "\ncase:case"
            };
            await Within(_cache.SaveAsync(snapshot));
            _window.InspectCatalogItem(path + "\ncase:case", "case");
            await Within(_window.RestoreSourceCatalogAsync("Assets"));
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { path + "\ncase:case" }));
            var target = _window.CaptureCatalogRunTargets().Single();
            Assert.That(target.SelectionIds, Is.Empty);
            Assert.That(target.DefaultCaseIds, Is.EqualTo(new[] { "case" }));
            Assert.That(_window.InspectedCatalogKey, Is.EqualTo(path + "\ncase:case"));
            var tree = FlowManagementWindow.BuildCatalogTree(_window.CatalogFiles.Single());
            Assert.That(tree.Children.Select(item => item.SelectionId), Is.EqualTo(new[] { "case-default:case" }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ExpansionSelectionAndFocusSurviveReopenAndExplicitReload(bool domainReload)
        {
            const string path = "Assets/expanded.flow.json";
            await Within(Save(Source(path)));
            await Within(_window.RestoreSourceCatalogAsync("Assets"));
            _window.SetCatalogExpanded(path, true);
            string leafKey = FlowManagementWindow.BuildCatalogTree(_window.CatalogFiles.Single()).Children.Single(item => item.DefaultCase).Key;
            _window.SelectCatalogRows(new[] { leafKey }, leafKey);
            string detail = _window.InspectedCatalogKey;
            EditorWindowTestCleanup.Close(_window);
            await Within(_cache.PendingWrites);
            if (domainReload) _cache.ForgetMemory();
            _window = NewWindow();
            _window.ReadSourcePreview = (source, token) => throw new Exception("Reopen must reuse the snapshot");
            await Within(_window.RestoreSourceCatalogAsync("Assets"));
            Assert.That(_window.CatalogMode, Is.EqualTo(FlowManagementWindow.CatalogViewMode.Cases));
            Assert.That(_window.IsCatalogExpanded(path, false), Is.True);
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { leafKey }));
            Assert.That(_window.InspectedCatalogKey, Is.EqualTo(detail),
                "mode=" + _window.CatalogMode + " run=" + _window.InspectedRunId
                + " selected=" + string.Join(",", _window.CatalogSelectedKeys));
            _window.DiscoverSources = (root, progress, token, stop) => Task.FromResult(new FlowSourceDiscoveryResult {
                complete = true, files = new[] { Source(path) } });
            await Within(_window.ScanFlowSourcesAsync("Assets"));
            Assert.That(_window.IsCatalogExpanded(path, false), Is.True);
            Assert.That(_window.CatalogSelectedKeys, Is.EqualTo(new[] { leafKey }));
            Assert.That(_window.InspectedCatalogKey, Is.EqualTo(detail));
        }

        [Test]
        public async Task QueuedReadProgressCannotOverwriteFinalResultsWhileCacheSaveIsSuspended()
        {
            var saveStarted = Gate<bool>();
            var releaseSave = Gate<bool>();
            IProgress<FlowSourceDiscoveryProgress> queuedProgress = null;
            var source = Source("Assets/complete.flow.json");
            _window.WriteSourceCache = async snapshot => {
                if (snapshot.files.Length > 0)
                {
                    saveStarted.TrySetResult(true);
                    await releaseSave.Task;
                }
                await _cache.SaveAsync(snapshot);
            };
            _window.DiscoverSources = (root, progress, token, stop) => {
                queuedProgress = progress;
                progress.Report(new FlowSourceDiscoveryProgress { discoveryComplete = true,
                    file = new FlowSourceCatalogFile { sourcePath = source.sourcePath, validationPending = true } });
                return Task.FromResult(new FlowSourceDiscoveryResult { complete = true, files = new[] { source } });
            };
            Task scan = _window.ScanFlowSourcesAsync("Assets");
            bool cleanupCompleted = false;
            try
            {
                await Within(saveStarted.Task);
                Assert.That(scan.IsCompleted, Is.False, "The real save continuation must be suspended.");
                Assert.That(_window.CatalogBusy, Is.True);
                Assert.That(_window.ScanningSources, Is.False);
                queuedProgress.Report(new FlowSourceDiscoveryProgress { discoveryComplete = true,
                    file = new FlowSourceCatalogFile { sourcePath = "Assets/late.flow.yaml", validationPending = true } });
                // Progress<T> posts to this same Editor context. Observe a subsequent post to drain it deterministically.
                var drained = Gate<bool>();
                SynchronizationContext.Current.Post(_ => drained.TrySetResult(true), null);
                await Within(drained.Task);
                Assert.That(_window.CatalogFiles.Single(), Is.SameAs(source));
                Assert.That(_window.CatalogNotice, Does.Contain("用例读取完成").And.Not.Contain("正在读取"));
            }
            finally
            {
                releaseSave.TrySetResult(true);
                var remaining = _deadline - DateTime.UtcNow;
                cleanupCompleted = await Task.WhenAny(scan, Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero)) == scan;
                _window.WriteSourceCache = null;
            }
            Assert.That(cleanupCompleted, Is.True, "Cache save did not finish within the original test deadline.");
            await scan;
            Assert.That(_window.CatalogBusy, Is.False);
            Assert.That(_window.CatalogNotice, Does.Contain("用例读取完成").And.Not.Contain("正在读取"));
            Assert.That((await _cache.LoadAsync("Assets")).files.Single().sourcePath, Is.EqualTo(source.sourcePath));
        }

        [UnityTest]
        public IEnumerator RepaintAndClickUseCachedContentAndShowAuthoredTimeout()
        {
            const string path = "Assets/gui.flow.json";
            Task prepare = Save(Source(path));
            while (!prepare.IsCompleted && DateTime.UtcNow < _deadline) yield return null;
            Assert.That(prepare.IsCompleted && !prepare.IsFaulted, Is.True);
            Task restore = _window.RestoreSourceCatalogAsync("Assets");
            while (!restore.IsCompleted && DateTime.UtcNow < _deadline) yield return null;
            Assert.That(restore.IsCompleted && !restore.IsFaulted, Is.True);
            int reads = 0;
            _window.ReadSourcePreview = (source, token) => { reads++; throw new Exception("Read while browsing"); };
            string stepText = null;
            _window.ObserveGui = (label, text, rect) => { if (label == "step:caseDefinitions[0].normal") stepText = text; };
            _window.ShowUtility(); _window.position = new Rect(100, 100, 800, 500);
            _window.InspectCatalogItem(path + "\nrow", "case");
            _window.SetCatalogExpanded(path, false); _window.SetCatalogExpanded(path, true); _window.Repaint();
            while (stepText == null && DateTime.UtcNow < _deadline) yield return null;
            Assert.That(stepText, Does.Contain("用例内容 / — / -5 ms"));
            Assert.That(reads, Is.Zero);
            Assert.That(_window.CatalogFiles.Single().validation, Is.Null);
        }
    }
}
