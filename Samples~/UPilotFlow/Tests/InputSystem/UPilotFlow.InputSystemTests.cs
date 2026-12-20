using CodingRiver.UPilot.Flow.Examples;
using CodingRiver.UPilot.Flow.Editor;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    // Actual Input-specific cases only; the original public Flow owner performs all execution.
    public sealed class UPilotFlowInputSystemIntegrationTests
    {
        [UnityTest]
        public IEnumerator InputProvider_CapturesTextAndReturnReceiptsUnderOriginalPlan()
        {
            var window = ScriptableObject.CreateInstance<UPilotEditorAutomationToolkitWindow>();
            window.ShowInput();
            FlowFixtureWindowPlacement.ShowUtility(window, UPilotEditorAutomationToolkitWindow.OpeningSize);
            yield return null;
            // A/Return explicitly target :root, which must accept focus instead of
            // leaving the preceding TextField active across native preparation phases.
            window.rootVisualElement.focusable = true;
            var baseline = UnityEngine.InputSystem.InputSystem.devices.OfType<Keyboard>().ToArray();
            var observed = new List<Keyboard>(); var received = new List<char>(); int returnEvents = 0;
            void OnText(char value) { received.Add(value); }
            void OnKey(KeyDownEvent value) { if (value.keyCode == KeyCode.Return) returnEvents++; }
            // InputTestFixture replaces InputSystem's manager. Observe actual new device references on
            // Editor updates; an onDeviceChange subscription on the saved manager cannot see them.
            void ObserveDevices()
            {
                foreach (var keyboard in UnityEngine.InputSystem.InputSystem.devices.OfType<Keyboard>())
                    if (!baseline.Contains(keyboard) && !observed.Contains(keyboard))
                    { observed.Add(keyboard); keyboard.onTextInput += OnText; }
            }
            EditorApplication.update += ObserveDevices;
            window.rootVisualElement.RegisterCallback<KeyDownEvent>(OnKey, TrickleDown.TrickleDown);
            try
            {
                var options = UPilotFlowNativeSessionContract.Options(false, true);
                // The real integration includes durable phase commits and native device setup.
                // Deadline-edge behavior is covered separately with the Core's controlled clock.
                options.DefaultTimeoutMs = 15000;
                var task = UPilotFlowNativeSessionContract.Run(window, options, 1,
                    UPilotFlowNativeSessionContract.Action("type_text", ("selector", "#interaction-input"), ("value", "a"), ("driver", "input-system")),
                    UPilotFlowNativeSessionContract.Action("press_key", ("selector", ":root"), ("key", "A"), ("driver", "input-system")),
                    UPilotFlowNativeSessionContract.Action("press_key", ("selector", ":root"), ("key", "Return"), ("driver", "input-system")));
                yield return UPilotFlowTestTaskUtility.Await(task, evidence => {
                    UPilotFlowNativeSessionContract.Passed(evidence); UPilotFlowNativeSessionContract.VerifyDriver(evidence, "input-system");
                    Assert.That(received, Is.EqualTo(new[] { 'a', '\n' }),
                        "Observe the real owned Keyboard.onTextInput for both text and Return, not synthetic UI delivery.");
                    Assert.That(observed, Has.Count.EqualTo(1)); Assert.That(observed[0].added, Is.False, "Owned keyboard release must be verified.");
                    Assert.That(evidence.Records.Count(), Is.EqualTo(3), "Text, A and Return must each have an original execution receipt.");
                    Assert.That(returnEvents, Is.EqualTo(1), "The original window must receive exactly one Return key event.");
                    Assert.That(window.rootVisualElement.Q<TextField>("interaction-input").value, Is.EqualTo("a"),
                        "A/Return target the root and must not append to the preceding text input.");
                    foreach (var record in evidence.Records)
                    {
                        var native = JsonUtility.FromJson<UPilotFlowNativeSessionContract.Driver>(UPilotFlowNativeSessionContract.Receipt(record).nativeReceiptJson);
                        Assert.That(native.nativeReadbacks, Is.GreaterThan(0)); Assert.That(native.queuedEvents, Is.EqualTo(native.explicitUpdates));
                        Assert.That(native.uiBridgeEvents, Is.GreaterThan(0));
                    }
                });
            }
            finally
            {
                EditorApplication.update -= ObserveDevices;
                window.rootVisualElement.UnregisterCallback<KeyDownEvent>(OnKey, TrickleDown.TrickleDown);
                foreach (var keyboard in observed) keyboard.onTextInput -= OnText;
                window.Close();
            }
        }
    }
    public sealed class UPilotFlowInputSystemActionFixtureTests : UPilotFlowFixture<UPilotEditorAutomationToolkitWindow>
    {
        public override IEnumerator SetUp()
        {
            yield return base.SetUp();
            Window.ShowInput();
            yield return null;
        }

        [System.Serializable] private sealed class TextRecoveryReceipt
        { public int queuedEvents, explicitUpdates, uiBridgeEvents, focusRecoveryAttempts, replayedInputEvents; }

        [UnityTest]
        public IEnumerator MissingTextDeliveryDoesNotReplayTheNativeDeviceEvent()
        {
            var input = Root.Q<TextField>("interaction-input"); input.SetValueWithoutNotify("");
            var sentinel = new Button { text = "Focus interference" }; Root.Add(sentinel);
            bool interrupted = false; int changes = 0;
            void Interfere(KeyDownEvent e)
            {
                if (interrupted || e.character != 'x') return;
                interrupted = true; sentinel.Focus(); e.PreventDefault();
            }
            void Changed(ChangeEvent<string> _) => changes++;
            input.RegisterCallback<KeyDownEvent>(Interfere, TrickleDown.TrickleDown);
            input.RegisterValueChangedCallback(Changed);
            try
            {
                string action = FlowFixtureClient.UiAction("text-recovery", "upilot.flow.ui.type_text",
                    new Dictionary<string, string> { ["selector"] = "#interaction-input", ["value"] = "xy", ["driver"] = "input-system" }, 60000);
                yield return UPilotFlowTestTaskUtility.Await(ExecutePlanAsync(FlowPlanBuilder.SingleCase("Missing native UI text edge",
                    FlowPlanBuilder.Sequence("normal", action), FlowPlanBuilder.Sequence("finally"), 360000)));
                Assert.That(LastRunResult.Status, Is.EqualTo("Succeeded"), LastRunResult.Detail);
                Assert.That(interrupted, Is.True); Assert.That(input.text, Is.EqualTo("xy")); Assert.That(changes, Is.EqualTo(2));
                var evidence = LastRunResult.Cases.Single().ReadEvidenceAsync();
                yield return UPilotFlowTestTaskUtility.Await(evidence);
                var outer = JsonUtility.FromJson<UPilotFlowNativeSessionContract.Driver>(evidence.Result.Occurrences.Single().ReadSnapshot().checkpointJson);
                var receipt = JsonUtility.FromJson<TextRecoveryReceipt>(outer.nativeReceiptJson);
                Assert.That(receipt.queuedEvents, Is.EqualTo(2)); Assert.That(receipt.explicitUpdates, Is.EqualTo(2));
                Assert.That(receipt.uiBridgeEvents, Is.EqualTo(3));
                Assert.That(receipt.focusRecoveryAttempts, Is.EqualTo(1)); Assert.That(receipt.replayedInputEvents, Is.EqualTo(1));
            }
            finally
            {
                input.UnregisterCallback<KeyDownEvent>(Interfere, TrickleDown.TrickleDown);
                input.UnregisterValueChangedCallback(Changed); sentinel.RemoveFromHierarchy();
            }
        }

        [UnityTest]
        public IEnumerator PressKeyAction_ExplicitRoot_DispatchesToRoot()
        {
            Root.focusable = true; // This case explicitly receives keyboard input at :root.
            string action = FlowFixtureClient.UiAction("press-key", "upilot.flow.ui.press_key",
                new Dictionary<string, string> { ["key"] = "A", ["selector"] = ":root", ["driver"] = "input-system" }, 20000);
            yield return UPilotFlowTestTaskUtility.Await(ExecutePlanAsync(FlowPlanBuilder.SingleCase("Explicit root keyboard",
                FlowPlanBuilder.Sequence("normal", action), FlowPlanBuilder.Sequence("finally"), 300000)));
            Assert.That(LastRunResult.Status, Is.EqualTo("Succeeded"), LastRunResult.Detail);
            Assert.That(Root.Q<Label>("key-status").text, Does.Contain("A"));
            var evidenceTask = LastRunResult.Cases.Single().ReadEvidenceAsync();
            yield return UPilotFlowTestTaskUtility.Await(evidenceTask);
            var record = evidenceTask.Result.Occurrences.Single(item => item.NodeId == "press-key").ReadSnapshot();
            var receipt = JsonUtility.FromJson<UPilotFlowNativeSessionContract.Driver>(record.checkpointJson);
            Assert.That(receipt.driver, Is.EqualTo("input-system"));
            Assert.That(receipt.readbackVerified, Is.True);
        }

    }
    public sealed class UPilotFlowStrictKeyboardFixtureTests : UPilotFlowFixture<UPilotEditorAutomationToolkitWindow>
    {
        public override IEnumerator SetUp()
        {
            yield return base.SetUp();
            Window.ShowInput();
            yield return null;
        }

        protected override FlowRunOptions CreateDefaultOptions()
        {
            FlowRunOptions options = base.CreateDefaultOptions();
            options.RequireInputSystemKeyboardDriver = true;
            return options;
        }

        [UnityTest]
        public IEnumerator TypeTextAction_StrictKeyboardMode_DisablesDirectWriteFallback()
        {
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex(@"\[Flow\s*\][\s\S]*FLOW_UI_TEXT_BUILTIN_TEXT_FIELD_REQUIRED"));
            var label = Root.Q<Label>("key-status");
            var input = Root.Q<TextField>("interaction-input");
            string originalLabel = label.text, originalInput = input.value;
            string action = FlowFixtureClient.UiAction("type-text", "upilot.flow.ui.type_text",
                new Dictionary<string, string> { ["selector"] = "#key-status", ["value"] = "x", ["driver"] = "input-system" }, 20000);
            yield return UPilotFlowTestTaskUtility.Await(ExecutePlanAsync(FlowPlanBuilder.SingleCase("Strict keyboard target",
                FlowPlanBuilder.Sequence("normal", action), FlowPlanBuilder.Sequence("finally"), 300000)));
            Assert.That(LastRunResult.Status, Is.EqualTo("Failed"), LastRunResult.Detail);
            var evidenceTask = LastRunResult.Cases.Single().ReadEvidenceAsync();
            yield return UPilotFlowTestTaskUtility.Await(evidenceTask);
            var record = evidenceTask.Result.Occurrences.Single(item => item.NodeId == "type-text").ReadSnapshot();
            Assert.That(record.outcome, Is.EqualTo("Failed"));
            Assert.That(record.id, Is.Not.Empty);
            Assert.That(record.errorCode, Is.EqualTo("FLOW_UI_TEXT_BUILTIN_TEXT_FIELD_REQUIRED"));
            Assert.That(record.detail, Does.Contain("Text input requires a built-in TextField"));
            Assert.That(label.text, Is.EqualTo(originalLabel), "A rejected Label target must not be directly written.");
            Assert.That(input.value, Is.EqualTo(originalInput), "A rejected target must not redirect text to another input.");
            var receipt = JsonUtility.FromJson<UPilotFlowNativeSessionContract.Driver>(record.checkpointJson);
            Assert.That(receipt?.readbackVerified == true, Is.False, "A failed bind must not invent a verified keyboard receipt.");
        }
    }

}
