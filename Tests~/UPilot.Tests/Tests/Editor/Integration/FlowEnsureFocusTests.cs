using System;
using System.Collections;
using System.Collections.Generic;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowEnsureFocusTests
    {
        [TestCase("{}")]
        [TestCase("{\"target\":{\"windowType\":\"missing\"},\"requireControlFocus\":\"false\"}")]
        [TestCase("{\"target\":{\"windowType\":\"missing\",\"elementName\":\"input\"},\"requireOsForeground\":false,\"requireUnityViewFocus\":false,\"requireControlFocus\":false}")]
        [TestCase("{\"target\":{\"windowType\":\"missing\",\"elementName\":\"input\"},\"requireUnityViewFocus\":false}")]
        [TestCase("{\"target\":{\"windowType\":\"missing\"}}")]
        [TestCase("{\"target\":{\"windowType\":\"missing\",\"elementName\":\"input\"},\"unknown\":true}")]
        public void InvalidArgumentsAreRejectedWithoutFocus(string json)
        {
            var before = EditorWindow.focusedWindow;
            StringAssert.Contains("\"ok\":false", new EnsureFocusStep().Validate("", "", "{}", json));
            Assert.That(EditorWindow.focusedWindow, Is.SameAs(before));
        }
        [TestCase("{\"target\":{\"windowType\":\"missing\",\"elementName\":\"input\"}}")]
        [TestCase("{\"target\":{\"windowType\":\"missing\"},\"requireControlFocus\":false}")]
        [TestCase("{\"target\":{\"windowType\":\"missing\",\"elementName\":\"input\"},\"requireOsForeground\":false,\"requireUnityViewFocus\":false}")]
        public void ValidationDoesNotResolveOrActivateTarget(string json)
        {
            var before = EditorWindow.focusedWindow;
            Assert.That(new EnsureFocusStep().Validate("", "", "{}", json), Is.EqualTo("{\"ok\":true}"));
            Assert.That(EditorWindow.focusedWindow, Is.SameAs(before));
        }
        [Test]
        public void RecreatedHelpersShareBudgetButNewReceiverIsIndependent()
        {
            var states = new Dictionary<string, FlowFocusBudgetState>();
            FlowFocusBudgetState Resolve(string key) {
                if (!states.TryGetValue(key, out var value)) states.Add(key, value = new FlowFocusBudgetState { targetKey = key });
                return value;
            }
            for (int i = 0; i < 4; i++)
                using (FlowFocusBudget.EnterCallback(Resolve)) new FlowFocusBudget("same").BeforeAcquire();
            using (FlowFocusBudget.EnterCallback(Resolve)) {
                Assert.Throws<InvalidOperationException>(() => new FlowFocusBudget("same").BeforeAcquire());
                new FlowFocusBudget("same").ObserveFocused();
                Assert.Throws<InvalidOperationException>(() => new FlowFocusBudget("same").BeforeAcquire());
                new FlowFocusBudget("other").BeforeAcquire();
            }
            Assert.That(states["same"].recoveryAttempts, Is.EqualTo(3));
            Assert.That(states["other"].recoveryAttempts, Is.Zero);
        }
        [UnityTest]
        public IEnumerator ControlOnlyLeavesOtherWindowFocusedAndAllLayersAreIdempotent()
        {
            var window = ScriptableObject.CreateInstance<UPilotDesktopFocusProbe>();
            var other = ScriptableObject.CreateInstance<UPilotDesktopFocusProbe>();
            var deadline = EditorApplication.timeSinceStartup + 12;
            try {
                var field = new TextField { name = "input" }; window.rootVisualElement.Add(field);
                window.position = new Rect(100, 100, 320, 180); other.position = new Rect(450, 100, 320, 180);
                window.ShowUtility(); other.ShowUtility();
                var selector = new EditorAutomationTarget {
                    windowType = typeof(UPilotDesktopFocusProbe).FullName,
                    windowHandle = UPilotWindowInputRegistry.Handle(window), elementName = "input" };
                while (!UPilotEditorAutomationService.Query(selector).interactable && EditorApplication.timeSinceStartup < deadline)
                { window.Repaint(); yield return null; }
                Assert.That(UPilotEditorAutomationService.Query(selector).interactable, Is.True);
                var target = UPilotEditorAutomationService.PrepareBoundTarget(selector, false);
                void Guard() => Assert.That(EditorApplication.timeSinceStartup, Is.LessThan(deadline));
                other.Focus(); var before = EditorWindow.focusedWindow;
                var budget = new FlowFocusBudget(UPilotFocusController.TargetKey(window, field));
                UPilotEditorAutomationService.EnsureFocusPrepared(target, false, false, true, budget, Guard);
                Assert.That(EditorWindow.focusedWindow, Is.SameAs(before));
                Assert.That(UPilotFocusController.HasFocus(window, false, false, true,
                    () => window.rootVisualElement.focusController.focusedElement is VisualElement v && (v == field || field.Contains(v))), Is.True);
                UPilotEditorAutomationService.EnsureFocusPrepared(target, true, true, true, budget, Guard);
                Assert.That(UPilotDesktopFocus.HasFocus(window), Is.True);
                int count = 0; field.RegisterCallback<FocusInEvent>(_ => count++);
                UPilotEditorAutomationService.EnsureFocusPrepared(target, true, true, true, budget, Guard);
                Assert.That(count, Is.Zero);
                Assert.That(budget.RecoveryAttempts, Is.EqualTo(1));
                var stopped = new InvalidOperationException("original guard stopped");
                Assert.That(Assert.Throws<InvalidOperationException>(() => UPilotEditorAutomationService.EnsureFocusPrepared(
                    target, true, true, true, budget, () => throw stopped)), Is.SameAs(stopped));
            }
            finally { if (window != null) window.Close(); if (other != null) other.Close(); }
        }
        [Test]
        public void CatalogFastCaptureDeclaresTargetDependentFocusWithoutRecoveryOrReplay()
        {
            var before = EditorWindow.focusedWindow;
            var capture = FlowFocusPolicies.ForBuiltIn("upilot.fast_capture");
            Assert.That(capture, Is.Not.Null);
            Assert.That(capture.osForeground, Is.EqualTo("notRequired"));
            Assert.That(capture.unityView, Is.EqualTo("arguments"));
            Assert.That(capture.control, Is.EqualTo("notRequired"));
            Assert.That(capture.inputPath, Is.EqualTo("target-specific-fast-capture"));
            Assert.That(capture.replayPolicy, Is.EqualTo("none"));
            Assert.That(capture.recoveryLimit, Is.Zero);
            StringAssert.Contains("focused SceneView", capture.notes);
            StringAssert.Contains("occlusion-sensitive", capture.notes);
            Assert.That(EditorWindow.focusedWindow, Is.SameAs(before));
        }
        [Test]
        public void CatalogDeclaresRequiredIndependentAndDelegatedPaths()
        {
            var all = FlowFocusPolicies.ForBuiltIn("upilot.editor_input");
            Assert.That(new[] { all.osForeground, all.unityView, all.control }, Is.All.EqualTo("arguments"));
            var runtime = FlowFocusPolicies.ForBuiltIn("upilot.runtime_ui_input");
            Assert.That(runtime.osForeground, Is.EqualTo("notRequired")); Assert.That(runtime.control, Is.EqualTo("arguments"));
            Assert.That(FlowFocusPolicies.ForBuiltIn("upilot.editor_click").control, Is.EqualTo("notRequired"));
            Assert.That(FlowFocusPolicies.ForBuiltIn("upilot.method_call").control, Is.EqualTo("callee"));
            Assert.That(FlowFocusPolicies.ForBuiltIn("upilot.new_undeclared_step"), Is.Null);
            var metadata = new FlowStepMetadata { focus = all }; var copy = metadata.Copy();
            copy.focus.control = "changed"; Assert.That(all.control, Is.EqualTo("arguments"));
        }
    }
}
