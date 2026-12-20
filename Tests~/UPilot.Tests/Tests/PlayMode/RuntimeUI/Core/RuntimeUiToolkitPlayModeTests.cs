#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    /// <summary>Framework service tests on an actual player UIDocument, never an EditorWindow panel.</summary>
    public sealed partial class RuntimeUiToolkitPlayModeTests
    {
        private GameObject _owner;
        private PanelSettings _panel;
        private RenderTexture _texture;
        private TextField _field, _other;
        private Button _button;
        private int _clicks;
        private readonly List<RuntimeUiInputJob> _jobs = new List<RuntimeUiInputJob>();
        private readonly List<UnityEngine.Object> _extraResources = new List<UnityEngine.Object>();

        [UnitySetUp]
        public IEnumerator CreateOwnedPlayerDocument()
        {
            Assert.That(Application.isPlaying, Is.True, "Select this fixture in PlayMode.");
            _clicks = 0;
            _owner = new GameObject("RuntimeUiToolkitPlayModeTests " + Guid.NewGuid().ToString("N"));
            _panel = ScriptableObject.CreateInstance<PanelSettings>();
            _panel.themeStyleSheet = Resources.Load<ThemeStyleSheet>("UPilotRuntimeUiTestTheme");
            Assert.That(_panel.themeStyleSheet, Is.Not.Null, "The test runtime theme must be imported before running this fixture.");
            _texture = new RenderTexture(512, 384, 0); _texture.Create();
            _panel.targetTexture = _texture;
            _panel.scaleMode = PanelScaleMode.ConstantPixelSize;
            var document = _owner.AddComponent<UIDocument>();
            document.panelSettings = _panel;
            var root = document.rootVisualElement;
            root.style.width = 512; root.style.height = 384;
            _field = new TextField { name = "input", value = "original" };
            _other = new TextField { name = "other", value = "other-original" };
            _button = new Button(() => _clicks++) { name = "save", text = "Save" };
            Layout(_field, 10, 10); Layout(_other, 10, 70); Layout(_button, 10, 130);
            root.Add(_field); root.Add(_other); root.Add(_button);
            double deadline = Time.realtimeSinceStartupAsDouble + 8;
            while ((_field.panel == null || _field.worldBound.width <= 0 || !RuntimeUiAutomationService.Observe(
                RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input")).interactable) && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
            Assert.That(_field.panel, Is.Not.Null);
            Assert.That(RuntimeUiAutomationService.Observe(RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input")).interactable,
                Is.True, DescribeLayout(_field));
        }

        [UnityTearDown]
        public IEnumerator ReleaseOnlyOwnedResources()
        {
            yield return ReleaseSuiteProbe();
            foreach (var job in _jobs) RuntimeUiAutomationService.ReleaseInput(job);
            _jobs.Clear();
            if (_owner != null) UnityEngine.Object.Destroy(_owner);
            yield return null;
            if (_panel != null) UnityEngine.Object.Destroy(_panel);
            if (_texture != null) { _texture.Release(); UnityEngine.Object.Destroy(_texture); }
            foreach (var resource in _extraResources) if (resource != null) UnityEngine.Object.Destroy(resource);
            _extraResources.Clear();
            yield return null;
        }

        [UnityTest]
        public IEnumerator RealUidocumentClickReportsDispatchAndInvokesNativeButtonOnce()
        {
            yield return null;
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save");
            var receipt = RuntimeUiAutomationService.Click(binding);
            Assert.That(receipt.dispatched, Is.True);
            Assert.That(receipt.businessEffectVerified, Is.False);
            Assert.That(_clicks, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator InputAutomaticallyFocusesThenReplacesAppendsAndClearsThroughKeyboardEvents()
        {
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input");
            int changes = 0;
            _field.RegisterValueChangedCallback(_ => changes++);
            var replace = Start(binding, "typed", "replace");
            Assert.That(replace.status, Is.EqualTo("pending"));
            Assert.That(_field.value, Is.EqualTo("original"), "Focus alone must not replace text.");
            yield return ObserveInput(replace);
            Assert.That(_field.value, Is.EqualTo("typed"));
            Assert.That(_other.value, Is.EqualTo("other-original"));
            RuntimeUiAutomationService.ReleaseInput(replace);
            var append = Start(binding, "-tail", "append");
            yield return ObserveInput(append);
            Assert.That(_field.value, Is.EqualTo("typed-tail"));
            RuntimeUiAutomationService.ReleaseInput(append);
            var clear = Start(binding, "", "replace");
            yield return ObserveInput(clear);
            Assert.That(_field.value, Is.Empty);
            Assert.That(changes, Is.GreaterThan(0));
            RuntimeUiAutomationService.ReleaseInput(clear);
        }

        [UnityTest]
        public IEnumerator CanceledOrInterruptedFocusNeverDispatchesDeferredText()
        {
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input");
            var canceled = Start(binding, "must-not-be-typed", "replace");
            Assert.That(canceled.Terminal, Is.False);
            RuntimeUiAutomationService.CancelInput(canceled);
            yield return null;
            RuntimeUiAutomationService.TickOwnedJobs();
            Assert.That(canceled.status, Is.EqualTo("canceled"));
            Assert.That(_field.value, Is.EqualTo("original"));
            var interrupted = Start(binding, "must-not-replay", "replace");
            RuntimeUiAutomationService.InterruptOwnedJobs();
            yield return null;
            RuntimeUiAutomationService.TickOwnedJobs();
            Assert.That(interrupted.status, Is.EqualTo("interrupted"));
            Assert.That(_field.value, Is.EqualTo("original"));
        }

        [UnityTest]
        public IEnumerator QueriesRejectDuplicateAndDetachedElementsAndObserveOcclusionWithoutFocusing()
        {
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save");
            var duplicate = new Button { name = "save" };
            var root = _owner.GetComponent<UIDocument>().rootVisualElement;
            root.Add(duplicate);
            var ambiguous = Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save"));
            Assert.That(ambiguous.Code, Is.EqualTo("RUNTIME_UI_ELEMENT_AMBIGUOUS"));
            duplicate.RemoveFromHierarchy();
            var overlay = new VisualElement { name = "cover" }; Layout(overlay, 10, 130); root.Add(overlay);
            yield return null;
            Assert.That(RuntimeUiAutomationService.Observe(binding).interactable, Is.False);
            var failure = Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Click(binding));
            Assert.That(failure.Code, Is.EqualTo("RUNTIME_UI_NOT_INTERACTABLE"));
            Assert.AreEqual("occluded", failure.ClickEvidence.admission.reason);
            Assert.AreEqual("VisualElement#cover", failure.ClickEvidence.latest.hit);
            Assert.AreEqual("panel", failure.ClickEvidence.coordinateSpace);
            Assert.IsNull(binding.ClickEvidence);
            Assert.That(_clicks, Is.Zero);
            overlay.RemoveFromHierarchy();
            _button.RemoveFromHierarchy(); root.Add(new Button { name = "save" });
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Observe(binding)).Code, Is.EqualTo("RUNTIME_UI_TARGET_STALE"));
        }

        [UnityTest]
        public IEnumerator DisabledHiddenAndReadonlyControlsCannotReceiveInput()
        {
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input");
            _field.SetEnabled(false);
            yield return null;
            Assert.That(RuntimeUiAutomationService.Observe(binding).enabled, Is.False);
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => Start(binding, "x", "replace")).Code, Is.EqualTo("RUNTIME_UI_NOT_INTERACTABLE"));
            _field.SetEnabled(true); _field.style.display = DisplayStyle.None;
            yield return null;
            Assert.That(RuntimeUiAutomationService.Observe(binding).visible, Is.False);
            _field.style.display = DisplayStyle.Flex; _field.isReadOnly = true;
            yield return null;
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => Start(binding, "x", "replace")).Code, Is.EqualTo("RUNTIME_UI_READ_ONLY"));
            Assert.That(_field.value, Is.EqualTo("original"));
        }

        [UnityTest]
        public IEnumerator RejectedPhasedInputPreservesActualObservationBeforeThrowing()
        {
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input");
            _field.SetEnabled(false);
            yield return null;
            string saved = null; int observations = 0;
            var error = Assert.Throws<RuntimeUiAutomationException>(() =>
                RuntimeUiAutomationService.FreezePhasedInput(binding, observed => {
                    observations++;
                    saved = JsonUtility.ToJson(new CodingRiver.UPilot.Flow.RuntimeUiStepCheckpoint {
                        beforeObserved = observed, observed = observed, beforeValue = observed.text
                    });
                }));
            Assert.That(error.Code, Is.EqualTo("RUNTIME_UI_NOT_INTERACTABLE"));
            Assert.That(observations, Is.EqualTo(1));
            var checkpoint = JsonUtility.FromJson<CodingRiver.UPilot.Flow.RuntimeUiStepCheckpoint>(saved);
            Assert.That(checkpoint.beforeObserved.exists, Is.True);
            Assert.That(checkpoint.beforeObserved.enabled, Is.False);
            Assert.That(checkpoint.beforeObserved.interactable, Is.False);
            Assert.That(checkpoint.observed.exists, Is.True);
            Assert.That(checkpoint.beforeValue, Is.EqualTo("original"));
            Assert.That(_field.value, Is.EqualTo("original"));
            Assert.That(checkpoint.receipt?.dispatched == true, Is.False);
        }

        [UnityTest]
        public IEnumerator ValueChangeFocusLossStopsRemainingCharactersAndPreservesOtherInput()
        {
            _field.RegisterValueChangedCallback(_ => _other.Focus());
            ExpectInputFailure("The bound TextField lost actual focus; remaining characters were not sent.");
            var job = Start(RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input"), "forbidden-after-focus-loss", "replace");
            double deadline = Time.realtimeSinceStartupAsDouble + 6;
            while (!job.Terminal && Time.realtimeSinceStartupAsDouble < deadline)
            { yield return null; RuntimeUiAutomationService.TickOwnedJobs(); }
            Assert.That(job.status, Is.EqualTo("failed"));
            Assert.That(job.errorCode, Is.EqualTo("RUNTIME_UI_FOCUS_UNVERIFIED"));
            Assert.That(_field.value, Is.Empty); Assert.That(_other.value, Is.EqualTo("other-original"));
        }

        [UnityTest]
        public IEnumerator ControlledFocusGateRetainsOriginalDeadlineAndNeverTypesAfterExpiry()
        {
            // A real focus callback holds the native focus gate closed. This is not an immediately completed fake job.
            _field.RegisterCallback<FocusInEvent>(_ => _other.Focus());
            long originalDeadline = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 500;
            var job = RuntimeUiAutomationService.StartInput("framework-test-" + Guid.NewGuid().ToString("N"), "input",
                RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input"), "forbidden-after-deadline", "replace", originalDeadline);
            _jobs.Add(job);
            Assert.That(job.Terminal, Is.False); Assert.That(RuntimeUiAutomationService.Observe(RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input")).focused, Is.False);
            ExpectInputFailure("The original runtime UI input deadline expired before further input.");
            double observationDeadline = Time.realtimeSinceStartupAsDouble + 5;
            while (!job.Terminal && Time.realtimeSinceStartupAsDouble < observationDeadline)
            { yield return null; RuntimeUiAutomationService.TickOwnedJobs(); Assert.That(job.deadlineUtcMs, Is.EqualTo(originalDeadline)); }
            Assert.That(job.status, Is.EqualTo("failed")); Assert.That(job.errorCode, Is.EqualTo("RUNTIME_UI_DEADLINE_EXPIRED"));
            Assert.That(_field.value, Is.EqualTo("original")); Assert.That(_other.value, Is.EqualTo("other-original"));
        }

        [UnityTest]
        public IEnumerator DestroyedUidocumentCannotBindReplacementThroughOriginalIdentity()
        {
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save");
            UnityEngine.Object.Destroy(_owner.GetComponent<UIDocument>()); yield return null;
            var replacement = _owner.AddComponent<UIDocument>(); replacement.panelSettings = _panel;
            replacement.rootVisualElement.Add(_button); // Reusing the same element must not adopt a replacement UIDocument.
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Observe(binding)).Code, Is.EqualTo("RUNTIME_UI_TARGET_STALE"));
            Assert.That(_clicks, Is.Zero);
        }

        [UnityTest]
        public IEnumerator DisabledDocumentCannotReportEnabledOrVisibleFromCachedLayout()
        {
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save");
            _owner.GetComponent<UIDocument>().enabled = false; yield return null;
            // Some Unity versions detach the document's root on disable; others retain an inactive root.
            // Both must fail closed, without treating cached enabled/visible geometry as current evidence.
            try
            {
                var observation = RuntimeUiAutomationService.Observe(binding);
                Assert.That(observation.enabled, Is.False); Assert.That(observation.visible, Is.False); Assert.That(observation.interactable, Is.False);
            }
            catch (RuntimeUiAutomationException failure) { Assert.That(failure.Code, Is.EqualTo("RUNTIME_UI_TARGET_STALE")); }
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Click(binding)).Code,
                Is.EqualTo("RUNTIME_UI_TARGET_STALE").Or.EqualTo("RUNTIME_UI_NOT_INTERACTABLE"));
            Assert.That(_clicks, Is.Zero);
        }

        [UnityTest]
        public IEnumerator SameElementCannotCrossToAnotherRuntimePanel()
        {
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save");
            _owner.GetComponent<UIDocument>().panelSettings = AnotherPanel(); yield return null;
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Observe(binding)).Code, Is.EqualTo("RUNTIME_UI_TARGET_STALE"));
            Assert.That(_clicks, Is.Zero);
        }

        [UnityTest]
        public IEnumerator ExistingPointerCaptureIsRejectedAndItsOwnerIsPreserved()
        {
            var panel = _button.panel; _other.CapturePointer(PointerId.mousePointerId);
            try
            {
                Assert.That(panel.GetCapturingElement(PointerId.mousePointerId), Is.SameAs(_other));
                var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save");
                Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Click(binding)).Code, Is.EqualTo("RUNTIME_UI_POINTER_BUSY"));
                Assert.That(panel.GetCapturingElement(PointerId.mousePointerId), Is.SameAs(_other)); Assert.That(_clicks, Is.Zero);
            }
            finally { if (ReferenceEquals(panel.GetCapturingElement(PointerId.mousePointerId), _other)) _other.ReleasePointer(PointerId.mousePointerId); }
            yield return null;
        }

        [UnityTest]
        public IEnumerator PointerDownOcclusionPreventsPointerUpClickAndReleasesOnlyOwnedCapture()
        {
            var root = _owner.GetComponent<UIDocument>().rootVisualElement;
            int downCallbacks = 0;
            _button.RegisterCallback<PointerDownEvent>(_ => { downCallbacks++; var cover = new VisualElement(); Layout(cover, 10, 130); root.Add(cover); }, TrickleDown.TrickleDown);
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save");
            var failure = Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Click(binding));
            Assert.AreEqual("target", failure.ClickEvidence.admission.reason);
            Assert.AreEqual("afterPointerDown", failure.ClickEvidence.stage);
            Assert.AreEqual("occluded", failure.ClickEvidence.latest.reason);
            Assert.That(downCallbacks, Is.EqualTo(1), "The native PointerDown must actually create the occluder before PointerUp.");
            Assert.That(_clicks, Is.Zero); Assert.That(root.panel.GetCapturingElement(PointerId.mousePointerId), Is.Null);
            yield return null;
        }

        [UnityTest]
        public IEnumerator PointerDownCannotTransferPointerUpToForeignCaptureOwner()
        {
            var panel = _button.panel;
            int downCallbacks = 0;
            _button.RegisterCallback<PointerDownEvent>(evt =>
            {
                downCallbacks++; _other.CapturePointer(PointerId.mousePointerId);
                evt.StopImmediatePropagation(); // This control intentionally intercepts down before Button's own Clickable can recapture.
            }, TrickleDown.TrickleDown);
            try
            {
                var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save");
                Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Click(binding)).Code, Is.EqualTo("RUNTIME_UI_POINTER_CAPTURE_CHANGED"));
                Assert.That(downCallbacks, Is.EqualTo(1), "The capture-transfer callback must actually run.");
                Assert.That(panel.GetCapturingElement(PointerId.mousePointerId), Is.SameAs(_other)); Assert.That(_clicks, Is.Zero);
            }
            finally { if (ReferenceEquals(panel.GetCapturingElement(PointerId.mousePointerId), _other)) _other.ReleasePointer(PointerId.mousePointerId); }
            yield return null;
        }

        [UnityTest]
        public IEnumerator DeferredInputNeverTypesAfterItsNativePanelChanges()
        {
            ExpectInputFailure("The original UI control moved to a different runtime panel.");
            var job = Start(RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input"), "forbidden", "replace");
            _owner.GetComponent<UIDocument>().panelSettings = AnotherPanel();
            yield return ObserveFailure(job, "RUNTIME_UI_TARGET_STALE");
            Assert.That(_field.value, Is.EqualTo("original")); Assert.That(_other.value, Is.EqualTo("other-original"));
        }

        [UnityTest]
        public IEnumerator EveryCharacterRechecksOcclusionAfterNativeValueCallbacks()
        {
            var root = _owner.GetComponent<UIDocument>().rootVisualElement;
            _field.RegisterValueChangedCallback(_ => { var cover = new VisualElement(); Layout(cover, 10, 10); root.Add(cover); });
            ExpectInputFailure("The bound UI control is disabled, hidden, clipped or occluded.");
            var job = Start(RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input"), "forbidden", "replace");
            yield return ObserveFailure(job, "RUNTIME_UI_NOT_INTERACTABLE");
            Assert.That(_field.value, Is.Empty); Assert.That(_other.value, Is.EqualTo("other-original"));
        }

        [UnityTest]
        public IEnumerator DelayedFieldVerifiesEditBufferWithoutImplicitBlurOrCommit()
        {
            _field.isDelayed = true;
            var binding = RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input");
            var replace = Start(binding, "typed", "replace"); yield return ObserveInput(replace);
            var observed = RuntimeUiAutomationService.Observe(binding);
            Assert.That(observed.focused, Is.True); Assert.That(observed.hasText, Is.True);
            Assert.That(observed.text, Is.EqualTo("typed")); Assert.That(observed.value, Is.EqualTo("original"));
            Assert.That(replace.observation.text, Is.EqualTo("typed")); Assert.That(replace.observation.value, Is.EqualTo("original"));
            var append = Start(binding, "-tail", "append"); yield return ObserveInput(append);
            Assert.That(append.beforeValue, Is.EqualTo("typed")); Assert.That(_field.text, Is.EqualTo("typed-tail"));
            Assert.That(_field.value, Is.EqualTo("original"));
            RuntimeUiAutomationService.Click(RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save"));
            yield return null;
            Assert.That(_clicks, Is.EqualTo(1)); Assert.That(_field.value, Is.EqualTo("typed-tail"));
        }

        [UnityTest]
        public IEnumerator TextPresenceDistinguishesEmptyTextFromUnsupportedVisuals()
        {
            var root = _owner.GetComponent<UIDocument>().rootVisualElement;
            root.Add(new Label("") { name = "empty-label" }); root.Add(new VisualElement { name = "non-text" });
            var empty = RuntimeUiAutomationService.Observe(RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "empty-label"));
            var unsupported = RuntimeUiAutomationService.Observe(RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "non-text"));
            var button = RuntimeUiAutomationService.Observe(RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save"));
            Assert.That(empty.hasText, Is.True); Assert.That(empty.text, Is.Empty); Assert.That(unsupported.hasText, Is.False);
            Assert.That(button.hasText, Is.True); Assert.That(button.text, Is.EqualTo("Save")); yield return null;
        }

        private PanelSettings AnotherPanel()
        {
            var panel = ScriptableObject.CreateInstance<PanelSettings>(); panel.targetTexture = _texture;
            panel.scaleMode = PanelScaleMode.ConstantPixelSize; _extraResources.Add(panel); return panel;
        }
        private static IEnumerator ObserveFailure(RuntimeUiInputJob job, string code)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 6;
            while (!job.Terminal && Time.realtimeSinceStartupAsDouble < deadline)
            { yield return null; RuntimeUiAutomationService.TickOwnedJobs(); }
            Assert.That(job.status, Is.EqualTo("failed")); Assert.That(job.errorCode, Is.EqualTo(code));
        }

        [UnityTest]
        public IEnumerator NativeLengthLimitFailsReadbackWhileRetainingDispatchReceipt()
        {
            _field.maxLength = 3;
            ExpectInputFailure("The original input's actual value did not match the frozen replacement or append result; events were not replayed.");
            var job = Start(RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input"), "abcdef", "replace");
            yield return ObserveValueMismatch(job);
            Assert.That(job.expectedValue, Is.EqualTo("abcdef")); Assert.That(_field.value, Is.EqualTo("abc"));
            Assert.That(job.observedValue, Is.EqualTo(_field.value));
        }

        [UnityTest]
        public IEnumerator RealValueValidationRewriteFailsReadbackWithoutDirectValueFallback()
        {
            _field.RegisterValueChangedCallback(evt => _field.value = evt.newValue.ToUpperInvariant());
            ExpectInputFailure("The original input's actual value did not match the frozen replacement or append result; events were not replayed.");
            var job = Start(RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "input"), "abc", "replace");
            yield return ObserveValueMismatch(job);
            Assert.That(_field.value, Is.EqualTo("ABC")); Assert.That(job.expectedValue, Is.EqualTo("abc"));
            Assert.That(_other.value, Is.EqualTo("other-original"));
        }

        private static IEnumerator ObserveValueMismatch(RuntimeUiInputJob job)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 6;
            while (!job.Terminal && Time.realtimeSinceStartupAsDouble < deadline)
            { yield return null; RuntimeUiAutomationService.TickOwnedJobs(); }
            Assert.That(job.status, Is.EqualTo("failed")); Assert.That(job.errorCode, Is.EqualTo("RUNTIME_UI_INPUT_VALUE_MISMATCH"));
            Assert.That(job.receipt, Is.Not.Null); Assert.That(job.receipt.dispatched, Is.True);
            Assert.That(job.receipt.businessEffectVerified, Is.False); Assert.That(job.valueVerified, Is.False);
        }

        private RuntimeUiInputJob Start(RuntimeUiBinding binding, string text, string mode)
        {
            var job = RuntimeUiAutomationService.StartInput("framework-test-" + Guid.NewGuid().ToString("N"), "input", binding, text, mode,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5000); _jobs.Add(job); return job;
        }
        private static IEnumerator ObserveInput(RuntimeUiInputJob job)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 6;
            while (!job.Terminal && Time.realtimeSinceStartupAsDouble < deadline)
            { yield return null; RuntimeUiAutomationService.TickOwnedJobs(); }
            Assert.That(job.status, Is.EqualTo("succeeded"), job.errorCode + ": " + job.errorMessage);
        }
        private static void Layout(VisualElement element, float x, float y)
        { element.style.position = Position.Absolute; element.style.left = x; element.style.top = y; element.style.width = 260; element.style.height = 40; }
        private static void ExpectInputFailure(string message) => LogAssert.Expect(LogType.Exception,
            new Regex("RuntimeUiAutomationException: " + Regex.Escape(message) + "|InvalidOperationException: Owned runtime UI input failed:"));
        private string DescribeLayout(VisualElement field)
        {
            var input = field.Q<VisualElement>(name: "unity-text-input") ?? field.Q<VisualElement>(className: "unity-text-input");
            var hit = field.panel?.Pick(field.worldBound.center);
            var document = _owner.GetComponent<UIDocument>();
            return "Runtime fixture layout: screen=" + Screen.width + "x" + Screen.height
                + "; hostEnabled=" + document.isActiveAndEnabled + "; theme=" + (_panel.themeStyleSheet != null)
                + "; panelRoot=" + field.panel?.visualTree.worldBound + "; field=" + field.worldBound
                + "; fieldPicking=" + field.pickingMode + "; input=" + input?.worldBound
                + "; picked=" + (hit == null ? "<null>" : hit.GetType().Name + ":" + hit.name);
        }
    }
}
#endif
