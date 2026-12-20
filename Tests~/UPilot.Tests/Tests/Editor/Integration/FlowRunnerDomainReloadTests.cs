using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowRunnerDomainReloadTests
    {
        private static readonly string DomainIdentity = Guid.NewGuid().ToString("N");
        [SerializeField] private FlowManagementWindow[] _windows;
        [SerializeField] private string _project, _root, _selectedPath, _browsedPath, _domainBeforeReload;
        [SerializeField] private double _deadline;
        [SerializeField] private bool _optionsCaptured, _optionsEnabled;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            Assert.That(EditorApplication.isPlaying, Is.False);
            _deadline = EditorApplication.timeSinceStartup + 120;
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _optionsCaptured = true;
            EditorSettings.enterPlayModeOptionsEnabled = false;
            _project = Path.Combine(Path.GetTempPath(), "upilot-runner-reload-" + Guid.NewGuid().ToString("N"));
            _root = UPilotFlowProjectSettings.instance.CaseRootDirectory;
            Assert.That(Path.IsPathRooted(_root), Is.False, "This isolated fixture uses the configured relative case root.");
            _selectedPath = _root + "/selected.flow.json";
            _browsedPath = _root + "/browsed.flow.yaml";
            var cache = new FlowSourceCatalogCache(_project);
            var files = new[] { Preview(_selectedPath), Preview(_browsedPath) };
            yield return Observe(cache.SaveAsync(new FlowSourceCatalogCache.Snapshot {
                rootDirectory = _root, scanComplete = true,
                paths = files.Select(file => file.sourcePath).ToArray(),
                files = files.Select(FlowSourceCatalogCache.Entry.From).ToArray(),
                selectedKeys = new[] { _selectedPath }, focusedKey = _selectedPath,
                collapsedKeys = new[] { _browsedPath },
                caseView = new FlowCatalogViewState { selectedKeys = new[] { _selectedPath }, focusedKey = _selectedPath,
                    collapsedKeys = new[] { _browsedPath } }
            }));
            cache.ForgetMemory();
            _windows = new FlowManagementWindow[3];
            for (int index = 0; index < _windows.Length; index++)
            {
                var window = _windows[index] = ScriptableObject.CreateInstance<FlowManagementWindow>();
                window.RestoreCatalogOnOpen = false;
                AttachIsolatedReaders(window);
                RebuildGui(window);
            }
            yield return WaitForCatalogs();
            _windows[0].InspectCurrentExecution();
            var idle = Snapshot(false);
            var completed = idle.suite.caseRuns[0];
            completed.caseInstanceId = "fixed-case";
            completed.status = "Succeeded";
            completed.startedAtUtcMs = 1000;
            completed.finishedAtUtcMs = 2000;
            var record = new FlowLastRunRecord {
                sourcePath = _selectedPath, caseId = "case", selectionId = "row", unavailableReason = "Fixture retains the summary only.",
                suite = new FlowStepSuiteRun { suiteRunId = "suite", operationId = "op", serviceLifecycleId = "life", caseRuns = new[] { completed } }
            };
            var retained = (System.Collections.Generic.Dictionary<string, FlowLastRunRecord>)GetField(_windows[1], "_retainedRuns");
            retained["life:op:suite:fixed-case:fixed-run"] = record;
            _windows[1].InspectCaseRun(idle, idle.suite.caseRuns[0]);
            Assert.That(GetField(_windows[1], "_selectedLastRun"), Is.SameAs(record));
            _windows[2].InspectCatalogItem(_browsedPath, "case");
            // Both absent and previously successful validation must be absent after reload.
            SetField(_windows[1], "_sourceCatalogValidation", new FlowSourceValidationResult { ok = true, sourcePath = _selectedPath });
            SetField(_windows[1], "_sourceValidation", new FlowSourceValidationResult { ok = true, sourcePath = _selectedPath });
            _domainBeforeReload = DomainIdentity;
        }

        [UnityTest]
        public IEnumerator RealDomainReloadRestoresCatalogThroughCreateGuiAndPreservesViewingIntent()
        {
            yield return new EnterPlayMode();
            Assert.That(DomainIdentity, Is.Not.EqualTo(_domainBeforeReload), "A real managed Domain Reload is required.");
            yield return VerifyReloadedWindows();
            _domainBeforeReload = DomainIdentity;
            yield return new ExitPlayMode();
            Assert.That(EditorApplication.isPlaying, Is.False);
            // Unity Test Framework's ExitPlayMode does not require a Domain Reload.
            if (DomainIdentity != _domainBeforeReload) yield return VerifyReloadedWindows();
            else AssertRecoveredWindows();
        }

        private IEnumerator VerifyReloadedWindows()
        {
            Assert.That(_windows.All(window => window != null), Is.True, "Keep the same native window instances across reload.");
            Assert.That(_windows[0].ViewingExecution, Is.True);
            Assert.That(_windows[1].ViewingExecution, Is.True);
            Assert.That(_windows[1].InspectedRunId, Is.EqualTo("fixed-run"));
            Assert.That(_windows[2].ViewingExecution, Is.False);
            Assert.That(_windows[2].InspectedCatalogKey, Is.EqualTo(_browsedPath));
            foreach (var window in _windows)
            {
                Assert.That(window.CatalogFiles, Is.Empty, "The old in-memory catalog must actually have been discarded.");
                Assert.That(GetField(window, "_sourceCatalogValidation"), Is.Null);
                Assert.That(GetField(window, "_sourceValidation"), Is.Null);
                Assert.That(GetField(window, "_detailObservation"), Is.Null);
                Assert.That(GetField(window, "_selectedLastRun"), Is.Null, "Runtime report caches must not be reconstructed by Unity serialization.");
                Assert.That(GetField(window, "_guiLastRun"), Is.Null);
                AttachIsolatedReaders(window);
                // Delegates do not survive reload. Reattach the test's private cache, then
                // enter the actual UI lifecycle callback, never RestoreSourceCatalogAsync.
                RebuildGui(window);
            }
            yield return WaitForCatalogs();
            AssertRecoveredWindows();
        }

        private void AssertRecoveredWindows()
        {
            foreach (var window in _windows)
            {
                Assert.That(window.CatalogFiles.Select(file => file.sourcePath), Is.EqualTo(new[] { _selectedPath, _browsedPath }));
                Assert.That(window.CatalogFiles.All(file => file.validation == null && file.unvalidated), Is.True);
                Assert.That(window.CatalogSelectedKeys, Is.EqualTo(new[] { _selectedPath }));
                Assert.That(window.IsCatalogExpanded(_browsedPath), Is.False);
                Assert.That(window.CatalogNotice, Does.Contain("已恢复展示缓存"));
                Assert.That(GetField(window, "_sourceCatalogValidation"), Is.Null);
                var restored = window.CatalogFiles[0];
                RebuildGui(window);
                Assert.That(window.CatalogFiles[0], Is.SameAs(restored), "Repeated CreateGUI must reuse the restored catalog.");
            }
            Assert.That(_windows[0].ViewingExecution, Is.True, "Restoring catalog selection must not steal the runtime view.");
            Assert.That(_windows[0].InspectedRunId, Is.EqualTo("current-run"));
            Assert.That(_windows[1].InspectedRunId, Is.EqualTo("fixed-run"));
            Assert.That(_windows[2].InspectedCatalogKey, Is.EqualTo(_browsedPath), "Preserve browsing even when the cached selection differs.");
        }

        private void AttachIsolatedReaders(FlowManagementWindow window)
        {
            window.CatalogCache = new FlowSourceCatalogCache(_project);
            bool active = Array.IndexOf(_windows, window) == 0;
            window.ReadCurrent = () => Snapshot(active);
            window.ReadScanOptions = () => new UPilotFlowRunnerConfig();
            window.ReadSourcePreview = (path, token) => throw new InvalidOperationException("Reload must not read source files.");
            window.ReadCSharpCatalog = () => throw new InvalidOperationException("Reload must not discover C# sources.");
            window.DiscoverSources = (root, progress, token, stop) => throw new InvalidOperationException("Reload must not start a scan.");
            window.WriteSourceCache = snapshot => Task.CompletedTask;
            window.AcceptSnapshot(Snapshot(active));
        }

        private static void RebuildGui(FlowManagementWindow window)
        {
            window.RestoreCatalogOnOpen = true;
            window.CreateGUI();
            // These windows have no native host. An incidental host callback during reload
            // must not access the user's project cache before test delegates are reattached.
            window.RestoreCatalogOnOpen = false;
        }

        private IEnumerator WaitForCatalogs()
        {
            while (_windows.Any(window => window.CatalogFiles.Count != 2))
            {
                Assert.That(EditorApplication.timeSinceStartup, Is.LessThan(_deadline), "Automatic catalog recovery did not finish.");
                yield return null;
            }
        }

        private IEnumerator Observe(Task task)
        {
            while (!task.IsCompleted && EditorApplication.timeSinceStartup < _deadline) yield return null;
            Assert.That(task.IsCompleted, Is.True, "The original fixture deadline expired.");
            Assert.That(task.IsCanceled, Is.False, "Unexpected cancellation must not pass.");
            Assert.That(task.IsFaulted, Is.False, task.Exception?.ToString());
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            try
            {
                if (_windows != null)
                    foreach (var window in _windows)
                        if (window != null)
                        {
                            window.WriteSourceCache = snapshot => Task.CompletedTask;
                            EditorWindowTestCleanup.Close(window);
                        }
                _windows = null;
                if (EditorApplication.isPlaying) yield return new ExitPlayMode();
                if (!string.IsNullOrEmpty(_project))
                {
                    var cache = new FlowSourceCatalogCache(_project);
                    yield return Observe(cache.PendingWrites);
                    cache.ForgetMemory();
                    string ownedProject = _project;
                    yield return Observe(Task.Run(() => { if (Directory.Exists(ownedProject)) Directory.Delete(ownedProject, true); }));
                    _project = null;
                }
            }
            finally
            {
                if (_optionsCaptured) EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
                _optionsCaptured = false;
            }
        }

        private static FlowSourceCatalogFile Preview(string path) => FlowExecutionService.PresentationFile(path,
            FlowExecutionService.DescribeFlowSourcePreview("{\"caseDefinitions\":[{\"caseId\":\"case\"}],"
                + "\"selection\":[{\"caseId\":\"case\",\"selectionId\":\"row\"}]}", false, default));

        private static FlowExecutionService.CurrentSnapshot Snapshot(bool active = true) => new() {
            initialized = true, busy = active,
            run = new FlowStepRun { runId = "current-run", operationId = "op", serviceLifecycleId = "life", terminal = !active },
            suite = new FlowStepSuiteRun { suiteRunId = "suite", operationId = "op", serviceLifecycleId = "life", cursor = 1,
                caseRuns = new[] {
                    new FlowStepSuiteCaseResult { caseId = "case", runId = "fixed-run" },
                    new FlowStepSuiteCaseResult { caseId = "case", runId = "current-run" }
                } }
        };

        private static FieldInfo Field(string name) => typeof(FlowManagementWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        private static object GetField(FlowManagementWindow window, string name) => Field(name).GetValue(window);
        private static void SetField(FlowManagementWindow window, string name, object value) => Field(name).SetValue(window, value);
    }
}
