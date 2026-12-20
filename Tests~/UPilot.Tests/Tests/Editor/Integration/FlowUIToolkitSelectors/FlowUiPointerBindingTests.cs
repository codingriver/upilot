using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowUiPointerTestWindow : EditorWindow { }
    public sealed class FlowUiPointerBindingTests
    {
        private sealed class TrapTarget : VisualElement
        {
            public int ControllerReads, PickingCalls;
            public override FocusController focusController
            { get { ControllerReads++; throw new InvalidOperationException("custom focus controller getter"); } }
#if UNITY_6000_0_OR_NEWER
            public int FocusReads;
            public override bool focusable { get { FocusReads++; throw new InvalidOperationException("custom focus getter"); } set => base.focusable = value; }
#endif
            public override bool ContainsPoint(Vector2 point) { PickingCalls++; throw new InvalidOperationException("custom picking callback"); }
        }




        [UnityTest]
        public IEnumerator SingleClickHasRealTargetReceiptsAndFailureAfterDownNeverSendsBusinessUp()
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            try
            {
                var target = new Button { name = "target", text = "Pointer target" }; target.style.height = 32;
                window.rootVisualElement.Add(target); window.position = new Rect(100, 100, 380, 180); window.Show();
                while ((target.panel == null || !Finite(target.worldBound.height) || target.worldBound.height <= 0) && DateTime.UtcNow < deadline) yield return null;
                Assert.That(target.panel, Is.Not.Null); Assert.That(target.worldBound.height, Is.GreaterThan(0));
                int downs = 0, ups = 0, businessClicks = 0;
                target.RegisterCallback<PointerDownEvent>(_ => downs++, TrickleDown.TrickleDown); target.RegisterCallback<PointerUpEvent>(_ => ups++, TrickleDown.TrickleDown);
                target.clicked += () => businessClicks++;
                var binding = new FlowUiPointerBinding(target, 0, EventModifiers.None, 1);
                Assert.That(downs, Is.Zero); Assert.That(ups, Is.Zero); Assert.That(businessClicks, Is.Zero);
                binding.FocusOnce(() => { });
                binding.DispatchOnce("down", () => { });
                Assert.That(downs, Is.EqualTo(1)); Assert.That(ups, Is.Zero); Assert.That(businessClicks, Is.Zero);
                binding.DispatchOnce("up", () => { });
                Assert.That(binding.ObserveComplete(), Is.True); Assert.That(businessClicks, Is.EqualTo(1));
                Assert.That(binding.PointerDownReceipts, Is.EqualTo(1)); Assert.That(binding.PointerUpReceipts, Is.EqualTo(1)); Assert.That(binding.ClickReceipts, Is.EqualTo(1));
                Assert.Throws<InvalidOperationException>(() => binding.DispatchOnce("up", () => { }));
                Assert.That(ups, Is.EqualTo(1)); Assert.That(businessClicks, Is.EqualTo(1));
                var interrupted = new FlowUiPointerBinding(target, 0, EventModifiers.None, 1); interrupted.FocusOnce(() => { });
                // Synchronous native guard cancellation, not a claim of asynchronous cancellation coverage.
                Assert.Throws<OperationCanceledException>(() => interrupted.DispatchOnce("down", () => { if (downs == 2) throw new OperationCanceledException(); }));
                Assert.That(interrupted.PointerMayBeActive, Is.True);
                Assert.Throws<InvalidOperationException>(() => interrupted.DispatchOnce("down", () => { }));
                Assert.Throws<InvalidOperationException>(() => interrupted.DispatchOnce("up", () => { }));
                Assert.That(downs, Is.EqualTo(2)); Assert.That(ups, Is.EqualTo(1)); Assert.That(businessClicks, Is.EqualTo(1));
            }
            finally { if (window != null) window.Close(); } // Exact test-owned window cleanup; not framework input-release verification.
        }


        [UnityTest]
        public IEnumerator TextEdgesEditTheOwnedInputAndPreserveDelayedValueAndReplayRefusal()
        {
            var deadline = DateTime.UtcNow.AddSeconds(12);
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            try
            {
                var field = new TextField { name = "text" };
                window.rootVisualElement.Add(field); window.Show();
                while ((field.panel == null || field.worldBound.height <= 0) && DateTime.UtcNow < deadline) yield return null;
                Assert.That(field.panel, Is.Not.Null);
                foreach (bool password in new[] { false, true })
                foreach (bool delayed in new[] { false, true })
                {
                    field.isPasswordField = password; field.isDelayed = delayed; field.value = "ab";
                    var root = new FlowUiRootBinding(window.rootVisualElement);
                    var request = new FlowUiExtendedActionRequest("type_text", new Dictionary<string, string> {
                        ["selector"] = "#text", ["value"] = "xy", ["driver"] = "uitoolkit-synthetic"
                    });
                    var binding = new FlowUiExtendedActionBinding(root, field, request);
                    binding.DispatchOnce("focus", Guid.NewGuid().ToString("N"), () => { });
                    yield return null;
                    field.SelectRange(1, 2);
                    while (binding.NextKind != "observe")
                    {
                        Assert.That(DateTime.UtcNow, Is.LessThan(deadline));
                        binding.DispatchOnce(binding.NextKind, Guid.NewGuid().ToString("N"), () => { });
                        yield return null;
                    }
                    Assert.That(binding.Observe(() => { }), Is.True);
                    Assert.That(field.text, Is.EqualTo("axy"));
                    Assert.That(field.value, Is.EqualTo(delayed ? "ab" : "axy"));
                    Assert.Throws<InvalidOperationException>(() => binding.DispatchOnce("text-0-edge-0", Guid.NewGuid().ToString("N"), () => { }));
                }
            }
            finally { if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator TextFocusCanMoveFromUsernameToEmptyPasswordThroughNativeKeyEdges()
        {
            var deadline = DateTime.UtcNow.AddSeconds(8);
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            try
            {
                var username = new TextField("Username") { name = "username" };
                var password = new TextField("Password") { name = "password", isPasswordField = true };
                window.rootVisualElement.Add(username); window.rootVisualElement.Add(password);
                window.position = new Rect(100, 100, 420, 260); window.Show();
                while ((password.panel == null || password.worldBound.height <= 0) && DateTime.UtcNow < deadline) yield return null;
                Assert.That(password.panel, Is.Not.Null);
                foreach (var field in new[] { username, password })
                {
                    var binding = new FlowUiExtendedActionBinding(new FlowUiRootBinding(window.rootVisualElement), field,
                        new FlowUiExtendedActionRequest("type_text", new Dictionary<string, string> {
                            ["selector"] = "#" + field.name, ["value"] = "fixture", ["driver"] = "uitoolkit-synthetic"
                        }));
                    while (binding.NextKind != "observe")
                    {
                        Assert.That(DateTime.UtcNow, Is.LessThan(deadline));
                        binding.DispatchOnce(binding.NextKind, Guid.NewGuid().ToString("N"), () => { });
                        yield return null;
                    }
                    Assert.That(binding.Observe(() => { }), Is.True);
                    Assert.That(field.value, Is.EqualTo("fixture"));
                }
            }
            finally { if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator ChangedTextReportsTheReasonWithoutContentsAndCannotReplay()
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            var window = ScriptableObject.CreateInstance<FlowUiPointerTestWindow>();
            try
            {
                var field = new TextField { name = "password", isPasswordField = true };
                window.rootVisualElement.Add(field); window.Show();
                while ((field.panel == null || field.worldBound.height <= 0) && DateTime.UtcNow < deadline) yield return null;
                Assert.That(field.panel, Is.Not.Null);
                var binding = new FlowUiExtendedActionBinding(new FlowUiRootBinding(window.rootVisualElement), field,
                    new FlowUiExtendedActionRequest("type_text", new Dictionary<string, string> {
                        ["selector"] = "#password", ["value"] = "private-input", ["driver"] = "uitoolkit-synthetic"
                    }));
                while (binding.NextKind != "text-0-edge-1")
                {
                    Assert.That(DateTime.UtcNow, Is.LessThan(deadline));
                    binding.DispatchOnce(binding.NextKind, Guid.NewGuid().ToString("N"), () => { });
                    yield return null;
                }
                field.SetValueWithoutNotify("external-change");
                string next = binding.NextKind;
                var error = Assert.Throws<InvalidOperationException>(() =>
                    binding.DispatchOnce(next, Guid.NewGuid().ToString("N"), () => { }));
                Assert.That(error.Message, Does.Contain("reason=buffer_changed"));
                Assert.That(error.Message, Does.Not.Contain("private-input").And.Not.Contain("external-change"));
                Assert.That(binding.MutationUnverified, Is.True);
                Assert.That(binding.Observe(() => { }), Is.False);
                Assert.Throws<InvalidOperationException>(() =>
                    binding.DispatchOnce(next, Guid.NewGuid().ToString("N"), () => { }));
                Assert.That(field.value, Is.EqualTo("external-change"));
            }
            finally { if (window != null) window.Close(); }
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
