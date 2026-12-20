using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Mode = CodingRiver.UPilot.Flow.FlowManagementWindow.CatalogViewMode;

namespace CodingRiver.UPilot.Tests
{
    public sealed partial class FlowRunnerViewModeTests
    {
        [TestCase(true, false, false)]
        [TestCase(false, false, false)]
        [TestCase(true, true, false)]
        [TestCase(true, false, true)]
        public async Task ManualStaleChoiceOffersRescanWithoutSubmittingOrReplaying(bool rescan, bool renamed, bool rootChanged)
        {
            // Scan one real source, then edit its tier or rename the selected item.
            string root = "Assets/flow-stale-" + Guid.NewGuid().ToString("N"), path = root + "/catalog.flow.json";
            string absolute = Path.Combine(Application.dataPath, path.Substring("Assets/".Length));
            string directory = Path.GetDirectoryName(absolute);
            string plan = Plan.Replace("\"admin\"", "\"contracts\"").Replace("\"selectionId\":\"contracts\"", "\"tier\":1000,\"selectionId\":\"contracts\"");
            try
            {
                await Task.Run(() => { Directory.CreateDirectory(directory); File.WriteAllText(absolute, plan); });
                _window.ReadCatalogRoot = () => root;
                _window.ReadScanOptions = () => new UPilotFlowRunnerConfig { scanJsonYaml = true, scanCSharp = false };
                await _window.ScanFlowSourcesAsync(root);
                var file = _window.CatalogFiles.Single();
                _window.SwitchCatalogView(Mode.Suites);
                var row = FlowManagementWindow.BuildCatalogTree(file, Mode.Suites).Children.Single(n => n.SelectionId == "contracts");
                Assert.That(row.Tier, Is.EqualTo(1000)); _window.SetSuiteRowChecked(row.Key, true);
                await Task.Run(() => File.WriteAllText(absolute, renamed ? plan.Replace("contracts", "renamed") : plan.Replace("1000", "2000")));
                int starts = 0, prompts = 0; string shown = null; bool available = false, decisionStillCurrent = false;
                _window.StartCatalogBatch = (id, files, selections, progress, token, time, defaults) => {
                    starts++;
                    // Exercise real preparation, without giving a test permission to start the executor.
                    return FlowExecutionService.FreezeRunnerSourceBatchAsync(id, files, selections, FlowPreparationTiming.BeforeCase,
                        FlowPreparationTiming.BeforeCase, FlowExecutionService.CaptureFlowRunnerPolicy(1), time + 60000, 30000,
                        progress, token, defaultCaseIds: defaults);
                };
                _window.ConfirmCatalogRescan = (text, current) => {
                    prompts++; shown = text; available = current() && !_window.CatalogBusy;
                    if (rootChanged) _window.ReadCatalogRoot = () => "Assets";
                    decisionStillCurrent = current(); return Task.FromResult(rescan);
                };
                // Unity Console leads with the original inner exception when preserving a renamed-ID failure.
                LogAssert.Expect(LogType.Exception, new Regex(renamed ? "FlowArgumentValidationException: Unknown selection ID: contracts"
                    : "FlowSourceSelectionChangedException: FLOW_SOURCE_SELECTION_CHANGED"));
                await _window.RunCatalogSelectionAsync();
                Assert.That(prompts, Is.EqualTo(1)); Assert.That(starts, Is.EqualTo(1)); Assert.That(available, Is.True);
                Assert.That(shown, Does.Contain(FlowSourceSelectionChangedException.ErrorCode).And.Contain("本次运行未提交").And.Contain("contracts").And.Contain(path).And.Contain("重新扫描").And.Contain("重新勾选"));
                Assert.That(decisionStillCurrent, Is.EqualTo(!rootChanged));
                bool scanned = rescan && !rootChanged;
                var rows = FlowManagementWindow.BuildCatalogTree(_window.CatalogFiles.Single(), Mode.Suites).Children;
                Assert.That(rows.Single(n => n.SelectionId != "user").SelectionId, Is.EqualTo(scanned && renamed ? "renamed" : "contracts"));
                Assert.That(rows.Single(n => n.SelectionId != "user").Tier, Is.EqualTo(scanned && !renamed ? 2000 : 1000));
                Assert.That(_window.CaptureCatalogRunTargets().SelectMany(t => t.SelectionIds), Is.EqualTo(scanned ? Array.Empty<string>() : new[] { "contracts" }));
            }
            catch (OperationCanceledException e) { Assert.Fail("Unexpected stale-selection cancellation: " + e); }
            finally
            {
                await Task.Run(() => { File.Delete(absolute); File.Delete(absolute + ".meta"); if (Directory.Exists(directory)) Directory.Delete(directory); File.Delete(directory + ".meta"); });
            }
        }

        [Test]
        public async Task UnrelatedPreparationErrorDoesNotOpenARescanDialog()
        {
            var file = Source(); await Load(file);
            _window.SwitchCatalogView(Mode.Cases);
            _window.SelectCatalogRows(new[] { file.sourcePath });
            int prompts = 0;
            _window.ConfirmCatalogRescan = (_, current) => { prompts++; return Task.FromResult(true); };
            _window.StartCatalogBatch = (id, files, selections, progress, token, time, defaults) =>
                throw new InvalidOperationException("Other failure mentioning FLOW_SOURCE_SELECTION_CHANGED");
            LogAssert.Expect(LogType.Exception, new Regex("Other failure mentioning FLOW_SOURCE_SELECTION_CHANGED"));
            await _window.RunCatalogSelectionAsync();
            Assert.That(prompts, Is.Zero); Assert.That(_window.CatalogNotice, Does.Contain("启动结果未确认"));
        }

        [Test]
        public async Task DeferredStaleChoicePromptsOnlyOnceForTheManuallyAcceptedBatch()
        {
            var file = Source(); await Load(file);
            _window.SwitchCatalogView(Mode.Cases);
            _window.SelectCatalogRows(new[] { file.sourcePath });
            string ownId = "manual-" + Guid.NewGuid().ToString("N");
            var stale = new FlowSourceBatchItem { status = "Failed", errorCode = FlowSourceSelectionChangedException.ErrorCode,
                detail = new FlowSourceSelectionChangedException(file.sourcePath, "测试项已变化：contracts").Message };
            var batch = new FlowSourceBatchCheckpoint { batchId = "other", terminal = true, status = "Failed", items = new[] { stale } };
            _snapshot.sourceBatch = batch;
            int prompts = 0, starts = 0; string shown = null;
            _window.ConfirmCatalogRescan = (text, current) => { prompts++; shown = text; return Task.FromResult(false); };
            _window.AcceptSnapshot(_snapshot); // A historical batch is not an interactive request.
            _window.StartCatalogBatch = (id, files, selections, progress, token, time, defaults) => {
                starts++; return Task.FromResult(new FlowSourceBatchCheckpoint { batchId = ownId }); };
            await _window.RunCatalogSelectionAsync();
            _window.AcceptSnapshot(_snapshot); // A different, e.g. MCP, result cannot consume the manual click.
            batch.batchId = ownId; batch.terminal = false; _window.AcceptSnapshot(_snapshot);
            Assert.That(prompts, Is.Zero);
            batch.terminal = true; _window.AcceptSnapshot(_snapshot); _window.AcceptSnapshot(_snapshot);
            Assert.That(prompts, Is.EqualTo(1)); Assert.That(starts, Is.EqualTo(1));
            Assert.That(shown, Does.Contain("本批次已结束").And.Contain("contracts")); Assert.That(shown, Does.Not.Contain("本次运行未提交"));
        }

        [Test]
        public async Task ClosingActualRescanDialogDoesNotApproveIt()
        {
            var stale = new FlowSourceSelectionChangedException("Assets/catalog.flow.json", "测试项已变化：contracts");
            var window = FlowRunnerConfirmationWindow.OpenRescan(stale.Message, () => true);
            var decision = window.Decision;
            try
            {
                Assert.That(window.titleContent.text, Is.EqualTo("Flow 测试项已变化"));
                Assert.That(decision.IsCompleted, Is.False); await Task.Yield();
                window.Close(); Assert.That(decision.IsCompleted, Is.True); Assert.That(await decision, Is.False);
            }
            catch (OperationCanceledException e) { Assert.Fail("Closing must return false, not a canceled task: " + e); }
            finally { if (window != null) window.Close(); }
        }
    }
}
