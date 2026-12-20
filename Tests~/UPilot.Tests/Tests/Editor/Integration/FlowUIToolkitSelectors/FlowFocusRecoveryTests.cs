using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowFocusImguiWindow : EditorWindow
    {
        public string Text = "original";
        public Action BeforeTextKey;
        public Action AfterTextChange;
        public readonly List<string> InputEvidence = new List<string>();
        private string _focusedControl;
        private void OnGUI()
        {
            var dispatchedType = Event.current.type;
            if (Event.current.type == EventType.KeyDown && Event.current.character == 'x') BeforeTextKey?.Invoke();
            string before = Text;
            var rect = new Rect(10, 10, 240, 30);
            GUI.SetNextControlName("input"); Text = GUI.TextField(rect, Text);
            _focusedControl = GUI.GetNameOfFocusedControl();
            if (dispatchedType == EventType.MouseDown || dispatchedType == EventType.MouseUp
                || dispatchedType == EventType.KeyDown || dispatchedType == EventType.KeyUp)
                InputEvidence.Add(dispatchedType + ":" + Event.current.keyCode + ":" + _focusedControl
                    + ":" + GUIUtility.keyboardControl + ":" + Text.Length);
            if (Text != before) AfterTextChange?.Invoke();
            if (Event.current.type == EventType.Repaint)
                using (var frame = UPilotWindowInputRegistry.BeginFrame(this))
                    frame.Add("input", "TextField", new Rect(GUIUtility.GUIToScreenPoint(rect.position) - position.position, rect.size), new Rect(Vector2.zero, position.size), true,
                        Text, () => _focusedControl == "input", () => Text);
        }
    }

    public sealed class FlowFocusRecoveryTests
    {
        [UnityTest]
        public IEnumerator EditorInputMismatchRetainsDispatchedKeyboardReceipt()
        {
            var deadline = DateTime.UtcNow.AddSeconds(12);
            var window = ScriptableObject.CreateInstance<FlowFocusImguiWindow>();
            EditorApplication.CallbackFunction dispatch = null;
            try
            {
                window.position = new Rect(100, 100, 300, 150); window.Show();
                var target = new EditorAutomationTarget { windowType = typeof(FlowFocusImguiWindow).FullName,
                    windowHandle = UPilotWindowInputRegistry.Handle(window), elementName = "input" };
                while (!UPilotEditorAutomationService.Query(target).interactable && DateTime.UtcNow < deadline)
                { window.Repaint(); yield return null; }
                Assert.That(UPilotEditorAutomationService.Query(target).interactable, Is.True);
                int intercepted = 0;
                window.BeforeTextKey = () => { intercepted++; window.Text = "changed-during-dispatch"; };
                GenericOkPayload result = null; Exception failure = null; bool returned = false;
                dispatch = () => {
                    EditorApplication.update -= dispatch;
                    try { result = UPilotEditorAutomationService.InputPrepared(UPilotEditorAutomationService.PrepareBoundTarget(target, false),
                        "xy", "append", () => Assert.That(DateTime.UtcNow, Is.LessThan(deadline))); }
                    catch (Exception ex) { failure = ex; }
                    finally { returned = true; }
                };
                EditorApplication.update += dispatch;
                while (!returned && DateTime.UtcNow < deadline) yield return null;
                Assert.That(returned, Is.True); Assert.That(failure, Is.Null, failure?.ToString());
                Assert.That(intercepted, Is.EqualTo(1));
                var saved = JsonUtility.FromJson<GenericOkPayload>(JsonUtility.ToJson(result));
                Assert.That(saved.ok, Is.False);
                Assert.That(saved.state, Is.EqualTo("ELEMENT_INPUT_VALUE_MISMATCH"));
                Assert.That(saved.input.dispatched, Is.True);
                Assert.That(saved.input.businessEffectVerified, Is.False);
                Assert.That(saved.input.windowHandle, Is.EqualTo(target.windowHandle));
                Assert.That(saved.input.controlType, Is.EqualTo("keyboard"));
                Assert.That(saved.input.matchSource, Is.EqualTo("imgui-window"));
                Assert.That(window.Text, Does.Not.EndWith("y"), "Remaining characters must not be sent after rejection.");
            }
            finally { EditorApplication.update -= dispatch; if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator EditorImguiInputReadsLiveBufferAcrossFocusRecovery()
        {
            var deadline = DateTime.UtcNow.AddSeconds(12);
            var window = ScriptableObject.CreateInstance<FlowFocusImguiWindow>();
            var other = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            EditorApplication.CallbackFunction dispatch = null;
            try
            {
                window.position = new Rect(100, 100, 300, 150); window.Show(); other.Show();
                var target = new EditorAutomationTarget { windowType = typeof(FlowFocusImguiWindow).FullName,
                    windowHandle = UPilotWindowInputRegistry.Handle(window), elementName = "input" };
                while (!UPilotEditorAutomationService.Query(target).interactable && DateTime.UtcNow < deadline)
                { window.Repaint(); yield return null; }
                int changes = 0; bool interrupted = false;
                window.AfterTextChange = () => {
                    if (window.Text.Length > 0) changes++;
                    if (window.Text == "x") { interrupted = true; other.Focus(); }
                };
                GenericOkPayload result = null; Exception failure = null; bool returned = false;
                // Dispatch from an Editor callback, as the committed native phase does.
                // A UnityTest continuation may still be nested inside its GUI event.
                dispatch = () => {
                    EditorApplication.update -= dispatch;
                    try { result = UPilotEditorAutomationService.InputPrepared(UPilotEditorAutomationService.PrepareBoundTarget(target, false),
                        "xyz", "replace", () => Assert.That(DateTime.UtcNow, Is.LessThan(deadline))); }
                    catch (Exception ex) { failure = ex; }
                    finally { returned = true; }
                };
                EditorApplication.update += dispatch;
                while (!returned && DateTime.UtcNow < deadline) yield return null;
                Assert.That(returned, Is.True); Assert.That(failure, Is.Null, failure?.ToString());
                Assert.That(result.ok, Is.True, result.state + "; focused=" + (EditorWindow.focusedWindow == window)
                    + "; interrupted=" + interrupted + "; events=" + string.Join(",", window.InputEvidence)); Assert.That(interrupted, Is.True);
                Assert.That(window.Text, Is.EqualTo("xyz")); Assert.That(changes, Is.EqualTo(3));
            }
            finally { EditorApplication.update -= dispatch; if (other != null) other.Close(); if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator UnappliedTextEdgeIsReplayedOnceAfterActualFocusLoss()
        {
            var deadline = DateTime.UtcNow.AddSeconds(12);
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            try
            {
                var input = new TextField { name = "input" }; var sentinel = new Button { text = "Other" };
                window.rootVisualElement.Add(input); window.rootVisualElement.Add(sentinel); window.Show();
                while ((input.panel == null || float.IsNaN(input.worldBound.height) || input.worldBound.height <= 0)
                    && DateTime.UtcNow < deadline) yield return null;
                bool interrupted = false; int changes = 0;
                input.RegisterValueChangedCallback(_ => changes++);
                input.RegisterCallback<KeyDownEvent>(e => {
                    if (interrupted || e.character != 'x') return;
                    interrupted = true; sentinel.Focus(); e.StopImmediatePropagation(); e.PreventDefault();
                }, TrickleDown.TrickleDown);
                void Guard() => Assert.That(DateTime.UtcNow, Is.LessThan(deadline));
                var binding = new FlowUiExtendedActionBinding(new FlowUiRootBinding(window.rootVisualElement), input,
                    new FlowUiExtendedActionRequest("type_text", new Dictionary<string, string> { ["selector"] = "#input", ["value"] = "xy", ["driver"] = "uitoolkit-synthetic" }));
                while (binding.NextKind != "observe")
                { binding.DispatchOnce(binding.NextKind, Guid.NewGuid().ToString("N"), Guard); yield return null; }
                Assert.That(binding.Observe(Guard), Is.True);
                Assert.That(interrupted, Is.True); Assert.That(input.text, Is.EqualTo("xy")); Assert.That(changes, Is.EqualTo(2));
                Assert.That(binding.ReplayedInputEvents, Is.EqualTo(1)); Assert.That(binding.FocusRecoveryAttempts, Is.EqualTo(1));
            }
            finally { if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator LostWindowAndTextFocusResumeWithoutDuplicatingTheAppliedPrefix()
        {
            var deadline = DateTime.UtcNow.AddSeconds(12);
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            var other = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            try
            {
                var text = new TextField { name = "input", value = "ab" };
                var sentinel = new Button { text = "Other target" };
                window.rootVisualElement.Add(text); window.rootVisualElement.Add(sentinel);
                window.Show(); other.Show();
                while ((text.panel == null || text.worldBound.height <= 0) && DateTime.UtcNow < deadline) yield return null;
                Assert.That(text.panel, Is.Not.Null);
                var binding = new FlowUiExtendedActionBinding(new FlowUiRootBinding(window.rootVisualElement), text,
                    new FlowUiExtendedActionRequest("type_text", new Dictionary<string, string> {
                        ["selector"] = "#input", ["value"] = "xyz", ["driver"] = "uitoolkit-synthetic" }));
                binding.DispatchOnce("focus", Guid.NewGuid().ToString("N"), () => { });
                yield return null; text.SelectRange(1, 2);
                bool interrupted = false;
                while (binding.NextKind != "observe")
                {
                    Assert.That(DateTime.UtcNow, Is.LessThan(deadline));
                    if (!interrupted && binding.NextKind == "text-0-edge-1")
                    {
                        Assert.That(text.text, Is.EqualTo("ax"));
                        sentinel.Focus(); other.Focus(); interrupted = true;
                        Assert.That(EditorWindow.focusedWindow, Is.EqualTo(other));
                    }
                    binding.DispatchOnce(binding.NextKind, Guid.NewGuid().ToString("N"), () => { });
                    yield return null;
                }
                Assert.That(interrupted, Is.True);
                Assert.That(binding.Observe(() => { }), Is.True);
                Assert.That(text.value, Is.EqualTo("axyz"));
                Assert.That(EditorWindow.focusedWindow, Is.EqualTo(window));
                Assert.That(binding.FocusRecoveryAttempts, Is.EqualTo(1));
            }
            finally { if (other != null) other.Close(); if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator RepeatedLossConsumesOneBudgetAndStopsAfterThreeRecoveries()
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            try
            {
                var target = new Button { text = "Target" }; var other = new Button { text = "Other" };
                window.rootVisualElement.Add(target); window.rootVisualElement.Add(other); window.Show();
                while ((target.panel == null || float.IsNaN(target.worldBound.height) || target.worldBound.height <= 0) && DateTime.UtcNow < deadline) yield return null;
                Assert.That(target.panel, Is.Not.Null);
                var focus = new FlowUiFocusRecovery(new FlowUiRootBinding(window.rootVisualElement));
                focus.Ensure(target, () => { });
                for (int i = 1; i <= 3; i++)
                {
                    other.Focus(); Assert.That(focus.HasFocus(target), Is.False);
                    focus.Ensure(target, () => { });
                    Assert.That(focus.RecoveryAttempts, Is.EqualTo(i));
                    Assert.That(focus.HasFocus(target), Is.True);
                }
                other.Focus();
                Assert.That(Assert.Throws<InvalidOperationException>(() => focus.Ensure(target, () => { })).Message,
                    Is.EqualTo("FLOW_UI_FOCUS_RETRY_LIMIT_EXCEEDED"));
                Assert.That(focus.RecoveryAttempts, Is.EqualTo(3));
                Assert.That(focus.HasFocus(other), Is.True);
            }
            finally { if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator PointerPreparationLeavesFocusAloneAndCommandRecoveryDeliversOnce()
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            try
            {
                var target = new Button { text = "Target" }; var other = new Button { text = "Other" };
                window.rootVisualElement.Add(target); window.rootVisualElement.Add(other); window.Show();
                while ((target.panel == null || float.IsNaN(target.worldBound.height) || target.worldBound.height <= 0) && DateTime.UtcNow < deadline) yield return null;
                Assert.That(target.panel, Is.Not.Null);
                other.Focus();
                var pointer = new FlowUiPointerBinding(target, 0, EventModifiers.None, 1);
                pointer.FocusOnce(() => { });
                Assert.That(new FlowUiRootBinding(window.rootVisualElement).HasFocus(other), Is.True);
                int count = 0; target.RegisterCallback<ExecuteCommandEvent>(_ => count++);
                var command = new FlowUiCommandBinding(target, "owned-command", false);
                command.FocusOnce(() => { }); other.Focus(); command.SendOnce(() => { });
                Assert.That(command.ObserveDelivered(), Is.True);
                Assert.That(command.FocusRecoveryAttempts, Is.EqualTo(1));
                Assert.That(count, Is.EqualTo(1));
                Assert.Throws<InvalidOperationException>(() => command.SendOnce(() => { }));
                Assert.That(count, Is.EqualTo(1));
            }
            finally { if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator EditorInputRecoversAfterAppliedKeyDownAndStopsAtSharedLimit()
        {
            var deadline = DateTime.UtcNow.AddSeconds(12);
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            var otherWindow = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            try
            {
                var input = new TextField { name = "input" }; var sentinel = new Button { text = "Other" };
                window.rootVisualElement.Add(input); window.rootVisualElement.Add(sentinel);
                window.Show(); otherWindow.Show();
                while ((input.panel == null || float.IsNaN(input.worldBound.height) || input.worldBound.height <= 0)
                    && DateTime.UtcNow < deadline) yield return null;
                Assert.That(input.panel, Is.Not.Null);
                var target = new EditorAutomationTarget { windowType = typeof(FlowUiPointerTestWindow).FullName,
                    windowHandle = UPilotWindowInputRegistry.Handle(window), elementName = "input" };
                int changes = 0; bool stealEveryChange = false;
                input.RegisterValueChangedCallback(e => {
                    if (e.newValue.Length == 0) return;
                    changes++;
                    if (stealEveryChange || e.newValue == "x") { sentinel.Focus(); otherWindow.Focus(); }
                });
                void Guard() { Assert.That(DateTime.UtcNow, Is.LessThan(deadline)); }
                var receipt = UPilotEditorAutomationService.InputPrepared(
                    UPilotEditorAutomationService.PrepareBoundTarget(target, false), "xyz", "replace", Guard);
                Assert.That(receipt.ok, Is.True, receipt.state);
                Assert.That(input.text, Is.EqualTo("xyz")); Assert.That(changes, Is.EqualTo(3));
                Assert.That(EditorWindow.focusedWindow, Is.EqualTo(window));
                input.SetValueWithoutNotify(""); changes = 0; stealEveryChange = true;
                receipt = UPilotEditorAutomationService.InputPrepared(
                    UPilotEditorAutomationService.PrepareBoundTarget(target, false), "abcde", "replace", Guard);
                Assert.That(receipt.ok, Is.False);
                Assert.That(receipt.state, Is.EqualTo("ELEMENT_FOCUS_RETRY_LIMIT_EXCEEDED"));
                Assert.That(input.text, Is.EqualTo("abcd")); Assert.That(changes, Is.EqualTo(4));
                Assert.That(EditorWindow.focusedWindow, Is.EqualTo(otherWindow));
            }
            finally { if (otherWindow != null) otherWindow.Close(); if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator KeyboardRecoveryKeepsOriginalReceiverAndDeliversEachEdgeOnce()
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            try
            {
                var receiver = new VisualElement { name = "receiver", focusable = true }; receiver.style.height = 40;
                var sentinel = new Button { text = "Other" };
                window.rootVisualElement.Add(receiver); window.rootVisualElement.Add(sentinel); window.Show();
                while ((receiver.panel == null || float.IsNaN(receiver.worldBound.height) || receiver.worldBound.height <= 0)
                    && DateTime.UtcNow < deadline) yield return null;
                int down = 0, up = 0, wrongTarget = 0;
                receiver.RegisterCallback<KeyDownEvent>(_ => { down++; sentinel.Focus(); });
                receiver.RegisterCallback<KeyUpEvent>(_ => up++);
                sentinel.RegisterCallback<KeyUpEvent>(_ => wrongTarget++);
                sentinel.Focus();
                var target = new EditorAutomationTarget { windowType = typeof(FlowUiPointerTestWindow).FullName,
                    windowHandle = UPilotWindowInputRegistry.Handle(window), elementName = "receiver" };
                var receipt = UPilotEditorAutomationService.KeypressPrepared(
                    UPilotEditorAutomationService.PrepareBoundTarget(target, true), KeyCode.F8, null,
                    () => Assert.That(DateTime.UtcNow, Is.LessThan(deadline)));
                Assert.That(receipt.ok, Is.True, receipt.state);
                Assert.That(down, Is.EqualTo(1)); Assert.That(up, Is.EqualTo(1)); Assert.That(wrongTarget, Is.Zero);
            }
            finally { if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator FailedInitialAcquisitionAndCanceledGuardCannotCreateUnlimitedAttempts()
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            try
            {
                var target = new Label("Not focusable"); var sentinel = new Button { text = "Other" };
                window.rootVisualElement.Add(target); window.rootVisualElement.Add(sentinel); window.Show();
                while (target.panel == null && DateTime.UtcNow < deadline) yield return null;
                sentinel.Focus();
                var focus = new FlowUiFocusRecovery(new FlowUiRootBinding(window.rootVisualElement));
                Assert.That(Assert.Throws<InvalidOperationException>(() => focus.Ensure(target,
                    () => Assert.That(DateTime.UtcNow, Is.LessThan(deadline)))).Message, Is.EqualTo("FLOW_UI_FOCUS_RETRY_LIMIT_EXCEEDED"));
                Assert.That(focus.RecoveryAttempts, Is.EqualTo(3));
                var beforeCancel = window.rootVisualElement.focusController.focusedElement;
                Assert.Throws<OperationCanceledException>(() => focus.Ensure(sentinel, () => throw new OperationCanceledException()));
                Assert.That(focus.RecoveryAttempts, Is.EqualTo(3));
                Assert.That(window.rootVisualElement.focusController.focusedElement, Is.SameAs(beforeCancel));
            }
            finally { if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator ImguiUnappliedTextReplaysOnlyItsMissingCharacter()
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            var window = ScriptableObject.CreateInstance<FlowFocusImguiWindow>();
            var other = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            FlowImguiActionBinding binding = null;
            try
            {
                window.position = new Rect(100, 100, 300, 150); window.Show(); other.Show(); yield return null;
                bool interrupted = false;
                window.BeforeTextKey = () => {
                    window.BeforeTextKey = null; interrupted = true;
                    GUIUtility.keyboardControl = 0; other.Focus();
                };
                void Guard() => Assert.That(DateTime.UtcNow, Is.LessThan(deadline));
                binding = FlowImguiActionBinding.Create(window, window.rootVisualElement, "imgui_type",
                    "{\"contract\":\"upilot.flow.ui-action/1\",\"actionKey\":\"flow.ui.action/imgui_type\",\"displayName\":\"missing text edge\",\"parameters\":{\"selector\":\"gui(textfield, index=0)\",\"text\":\"xy\",\"replace\":\"true\"}}", Guard);
                while (!binding.ReadbackVerified)
                {
                    Guard();
                    if (binding.NextKind == "observe") binding.Observe(Guard);
                    else binding.DispatchOnce(binding.NextKind, Guid.NewGuid().ToString("N"), Guard);
                    yield return null;
                }
                Assert.That(interrupted, Is.True); Assert.That(window.Text, Is.EqualTo("xy"));
                Assert.That(binding.ReceiptJson, Does.Contain("\"replayedInputEvents\":1"));
                Assert.That(binding.ReceiptJson, Does.Contain("\"focusRecoveryAttempts\":1"));
            }
            finally
            {
                try { binding?.ReleaseCapture(() => Assert.That(DateTime.UtcNow, Is.LessThan(deadline))); }
                finally { if (other != null) other.Close(); if (window != null) window.Close(); }
            }
            Assert.That(binding?.CaptureReleaseVerified, Is.True);
        }

        [UnityTest]
        public IEnumerator ImguiInputRestoresWindowFocusWithoutRepeatingTheAppliedText()
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            var window = ScriptableObject.CreateInstance<FlowFocusImguiWindow>();
            var other = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            FlowImguiActionBinding binding = null;
            try
            {
                window.Text = "";
                window.position = new Rect(100, 100, 300, 150); window.Show(); other.Show(); yield return null;
                void Guard() => Assert.That(DateTime.UtcNow, Is.LessThan(deadline));
                binding = FlowImguiActionBinding.Create(window, window.rootVisualElement, "imgui_type",
                    "{\"contract\":\"upilot.flow.ui-action/1\",\"actionKey\":\"flow.ui.action/imgui_type\",\"displayName\":\"focus recovery\",\"parameters\":{\"selector\":\"gui(textfield, index=0)\",\"text\":\"xyz\",\"replace\":\"true\"}}", Guard);
                bool interrupted = false;
                while (!binding.ReadbackVerified)
                {
                    Guard();
                    if (!interrupted && window.Text == "x") { other.Focus(); interrupted = true; }
                    if (binding.NextKind == "observe") binding.Observe(Guard);
                    else binding.DispatchOnce(binding.NextKind, Guid.NewGuid().ToString("N"), Guard);
                    yield return null;
                }
                Assert.That(interrupted, Is.True); Assert.That(window.Text, Is.EqualTo("xyz"));
                Assert.That(binding.ReceiptJson, Does.Contain("\"focusRecoveryAttempts\":1"));
            }
            finally
            {
                try { binding?.ReleaseCapture(() => Assert.That(DateTime.UtcNow, Is.LessThan(deadline))); }
                finally { if (other != null) other.Close(); if (window != null) window.Close(); }
            }
            Assert.That(binding?.CaptureReleaseVerified, Is.True);
        }
    }

    public sealed class FlowCanonicalSourceValidationTests
    {
        [Test]
        public async Task AllCanonicalCSharpDeclarationsPassOfficialSourceValidation()
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            const string scenePath = "Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/upilot-acceptance.unity";
            var originalScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            var scene = UnityEngine.SceneManagement.SceneManager.GetSceneByPath(scenePath);
            bool opened = !scene.IsValid() || !scene.isLoaded;
            if (opened) scene = UnityEditor.SceneManagement.EditorSceneManager.OpenScene(scenePath, UnityEditor.SceneManagement.OpenSceneMode.Additive);
            UnityEngine.SceneManagement.SceneManager.SetActiveScene(scene);
            try
            {
                var sources = FlowExecutionService.DiscoverCSharpFlowSources()
                    .Where(source => source.typeName == "CodingRiver.UPilot.Acceptance.FlowRunnerPlanSources").ToArray();
                Assert.That(sources.Length, Is.EqualTo(8));
                foreach (var source in sources)
                {
                    Assert.That(source.valid, Is.True, source.sourceKey);
                    var prepared = await FlowExecutionService.PrepareCSharpFlowSourceAsync(source, cancellation.Token);
                    Assert.That(prepared.Catalog.validation.ok, Is.True, source.sourceKey + " " + JsonUtility.ToJson(prepared.Catalog.validation));
                }
            }
            catch (OperationCanceledException) { Assert.Fail("Canonical source validation exceeded its original 60-second deadline."); }
            finally
            {
                if (originalScene.IsValid() && originalScene.isLoaded) UnityEngine.SceneManagement.SceneManager.SetActiveScene(originalScene);
                if (opened && scene.IsValid() && scene.isLoaded) UnityEditor.SceneManagement.EditorSceneManager.CloseScene(scene, true);
            }
        }
    }
}
