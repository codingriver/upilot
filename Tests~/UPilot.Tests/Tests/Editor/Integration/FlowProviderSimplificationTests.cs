using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowBuiltinImguiSmokeWindow : EditorWindow
    {
        private bool _applied;
        private void OnGUI()
        {
            if (GUI.Button(new Rect(10, 10, 120, 24), "Apply")) _applied = true;
            GUI.Label(new Rect(10, 45, 120, 24), _applied ? "Applied" : "Ready");
        }
    }

    public sealed class FlowProviderSimplificationTests
    {
        [Serializable] private sealed class NativeReceipt
        { public string driver; public bool readbackVerified, mutationUnverified, captureReleaseVerified; }
        [Serializable] private sealed class RunState
        { public bool ok, terminal, cleanupPending, workerPending; public string status; public FlowStepSuiteRun domain; }
        [Serializable] private sealed class FixtureArchive
        { public FlowFixtureGroupCheckpoint[] groups; }
        [Test]
        public async Task OnlyNewRequestsAreReadAndSavesPreserveUnrelatedConfiguration()
        {
            const string document = "{\"features\":{\"flow\":{\"providers\":{\"uitkNative\":{\"requested\":true},\"inputSystem\":{\"requested\":false}},\"custom\":17}}}";
            var current = UPilotProjectConfig.Parse(document);
            string generalSave = UPilotProjectConfig.Serialize(current);
            Assert.That(UPilotFlowProviderSettings.PreviewDocument(generalSave).requested, Is.EqualTo(new[] { true, false }));
            Assert.That(generalSave, Does.Contain("custom").And.Not.Contain("uiToolkitTestFramework").And.Not.Contain("imgui"));
            Assert.That(UPilotFlowProviderSettings.PreviewDocument("{}").requested, Is.EqualTo(new[] { false, false }));
            Assert.That(UPilotProjectConfig.Serialize(UPilotProjectConfig.Parse("{}")), Does.Not.Contain("\"flow\""));

            // Unrecognized keys and symbols have no request semantics and are never converted or cleaned up.
            const string unrecognized = "{\"features\":{\"flow\":{\"enabled\":true,\"providers\":{\"uiToolkitTestFramework\":{\"requested\":true},\"inputSystemTestFramework\":{\"requested\":true},\"imgui\":{\"requested\":false},\"custom\":{\"keep\":true}}}},\"unrelated\":17}";
            Assert.That(UPilotFlowProviderSettings.PreviewDocument(unrecognized).requested, Is.EqualTo(new[] { false, false }));
            Assert.That(UPilotFlowProviderSettings.PreviewDocument(
                UPilotProjectConfig.Serialize(UPilotProjectConfig.Parse(unrecognized))).requested, Is.EqualTo(new[] { false, false }));
            var symbols = new[] { "UPILOT", "UPILOT_ENABLE_FLOW", "UPILOT_FLOW_UITK_TESTFRAMEWORK", "UPILOT_FLOW_INPUTSYSTEM_TESTFRAMEWORK", "UPILOT_FLOW_IMGUI" };
            var projected = UPilotFlowProviderSettings.ProjectSymbols(symbols.Concat(UPilotFlowProviderSettings.ProviderDefines).ToArray(), new[] { true, false });
            Assert.That(projected, Is.EquivalentTo(symbols.Concat(new[] { "UPILOT_FLOW_UITK_NATIVE" })));
            Assert.That(UPilotFlowProviderSettings.ProjectSymbols(projected, new[] { false, true }),
                Is.EquivalentTo(symbols.Concat(new[] { "UPILOT_FLOW_INPUT_SYSTEM" })));
            Assert.That(UPilotFlowProviderSettings.ProjectSymbols(projected, new[] { false, false }), Is.EquivalentTo(symbols));

            foreach (string invalid in new[] {
                "{\"features\":{\"flow\":{\"providers\":{\"uitkNative\":{}}}}}",
                "{\"features\":{\"flow\":{\"providers\":{\"inputSystem\":{\"requested\":\"true\"}}}}}",
                "{\"features\":{\"flow\":{\"providers\":{\"uitkNative\":false}}}}" })
                Assert.Throws<FormatException>(() => UPilotFlowProviderSettings.PreviewDocument(invalid));

            string folder = Path.Combine(Path.GetTempPath(), "upilot-flow-options-" + Guid.NewGuid().ToString("N"));
            try
            {
                await Task.Run(() => {
                    Directory.CreateDirectory(folder); string path = Path.Combine(folder, "config.json");
                    File.WriteAllText(path, unrecognized);
                    string saved = UPilotFlowProviderSettings.SaveDocument(path, new[] { true, false });
                    Assert.That(UPilotFlowProviderSettings.PreviewDocument(saved).requested, Is.EqualTo(new[] { true, false }));
                    Assert.That(saved, Does.Contain("unrelated").And.Contain("custom").And.Contain("imgui").And.Contain("enabled"));
                    Assert.That(UPilotFlowProviderSettings.PreviewDocument(
                        UPilotProjectConfig.Serialize(UPilotProjectConfig.Parse(saved))).requested, Is.EqualTo(new[] { true, false }));
                    File.Delete(path);
                    saved = UPilotFlowProviderSettings.SaveDocument(path, new[] { false, false });
                    var definitions = FlowEditorModules.Current.Definitions;
                    var providers = definitions.ParseObject(saved).Element("features").Element("flow").Element("providers");
                    foreach (string key in UPilotFlowProviderSettings.ProviderKeys)
                    {
                        var request = providers.Element(key).Element("requested");
                        definitions.RequireType(request, "boolean");
                        Assert.That(request.Value, Is.EqualTo("false"));
                    }
                    File.WriteAllText(path, "corrupt");
                    Assert.Throws<FormatException>(() => UPilotFlowProviderSettings.SaveDocument(path, new[] { false, false }));
                    Assert.That(File.ReadAllText(path), Is.EqualTo("corrupt"));
                });
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
            finally { await Task.Run(() => { if (Directory.Exists(folder)) Directory.Delete(folder, true); }); }
        }

        [Test]
        public void BuiltinImguiAndProviderDescriptionsDoNotAcquireResources()
        {
            Assert.That(UPilotFlowProviderSettings.ProviderKeys, Is.EqualTo(new[] { "uitkNative", "inputSystem" }));
            var capture = Type.GetType("CodingRiver.UPilot.Flow.FlowImguiNativeCapture, UPilot.Flow.IMGUI.Capture.Editor", true);
            var active = capture.GetField("_active", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.That(active.GetValue(null), Is.Null);
            var facts = FlowFixtureNativeProviders.ObserveCapabilities();
            Assert.That(facts.Select(x => x.provider), Is.EqualTo(new[] { "uitkNative", "inputSystem", "imgui" }));
            Assert.That(facts[2].compiled, Is.True);
            var ids = new FlowStepDiscovery().Catalog().Where(x => x.stepId.StartsWith("upilot.flow.ui.imgui_", StringComparison.Ordinal)).ToArray();
            Assert.That(ids.Length, Is.EqualTo(15));
            Assert.That(active.GetValue(null), Is.Null, "Read-only discovery must never install IMGUI hooks.");
        }

        [Test]
        public async Task BuiltinImguiYamlClickVerifiesNativeReadbackAndOwnedRelease()
        {
            Assert.That(Resources.FindObjectsOfTypeAll<FlowBuiltinImguiSmokeWindow>(), Is.Empty);
            const string yaml = @"schemaVersion: 2
name: builtin-imgui-smoke
fixture:
  host_window:
    type: CodingRiver.UPilot.Tests.FlowBuiltinImguiSmokeWindow
    reopen_if_open: false
steps:
  - action: imgui_click
    selector: 'gui(button, text=""Apply"")'
  - action: imgui_assert_text
    selector: 'gui(label, text=""Applied"")'
    text: Applied
";
            try
            {
                var result = await new FlowYamlClient().RunAsync(yaml, new FlowRunOptions {
                    Headed = false, Unattended = true, RequireOfficialHost = false,
                    RequireOfficialPointerDriver = false, RequireInputSystemKeyboardDriver = false,
                    // Each action persists multiple original phase receipts; include that IO in its fixed budget.
                    DefaultTimeoutMs = 20000, DebugOnFailure = false, ScreenshotOnFailure = false });
                Assert.That(result.Status, Is.EqualTo("Succeeded"), result.ErrorCode + ":" + result.Detail);
                Assert.That(result.Cases, Has.Count.EqualTo(1));
                var evidence = await result.Cases[0].ReadEvidenceAsync();
                Assert.That(evidence.Occurrences, Has.Count.EqualTo(2));
                foreach (var step in evidence.Occurrences)
                {
                    var receipt = JsonUtility.FromJson<NativeReceipt>(step.ReadSnapshot().checkpointJson);
                    Assert.That(receipt.driver, Is.EqualTo("imgui-native"));
                    Assert.That(receipt.readbackVerified && receipt.captureReleaseVerified, Is.True);
                    Assert.That(receipt.mutationUnverified, Is.False);
                }
                var state = JsonUtility.FromJson<RunState>(FlowExecutionService.FlowStateJson(
                    result.SuiteRunId, result.OperationId));
                Assert.That(state.ok && state.terminal, Is.True);
                Assert.That(state.status, Is.EqualTo("Succeeded"));
                Assert.That(state.cleanupPending || state.workerPending, Is.False);
                var artifact = state.domain.artifacts.Single(item => item.kind == "fixtureSummary");
                string project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string path = Path.GetFullPath(Path.Combine(project, artifact.path));
                Assert.That(path.StartsWith(project + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), Is.True);
                string fixtures = await Task.Run(() => {
                    byte[] bytes = File.ReadAllBytes(path);
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    string hash = string.Concat(sha.ComputeHash(bytes).Select(value => value.ToString("x2")));
                    Assert.That(bytes.LongLength, Is.EqualTo(artifact.bytes));
                    Assert.That(hash, Is.EqualTo(artifact.sha256));
                    return System.Text.Encoding.UTF8.GetString(bytes);
                });
                var groups = JsonUtility.FromJson<FixtureArchive>("{\"groups\":" + fixtures + "}").groups;
                Assert.That(groups, Has.Length.EqualTo(1));
                Assert.That(groups[0].runtime.cleanupOutcome, Is.EqualTo("Verified"));
                Assert.That(groups[0].runtime.unverifiedResourceIds, Is.Empty);
                Assert.That(groups[0].runtime.resources.All(item => item.terminal && item.verified), Is.True);
                Assert.That(Resources.FindObjectsOfTypeAll<FlowBuiltinImguiSmokeWindow>(), Is.Empty);
                var capture = Type.GetType("CodingRiver.UPilot.Flow.FlowImguiNativeCapture, UPilot.Flow.IMGUI.Capture.Editor", true);
                Assert.That(capture.GetField("_active", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null), Is.Null);
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
        }
    }
}
