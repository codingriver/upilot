#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace CodingRiver.UPilot.Tests
{
    public sealed class RuntimeUiUguiPlayModeTests : RuntimeUiCanvasPlayModeFixture
    {
        protected override string Backend => "ugui";

        [UnityTest]
        public IEnumerator PhasedClickWaitsBeforePointerAndDispatchesOnceOnOriginalCanvas()
        {
            var binding = Bind(SaveObject);
            int clicks = 0;
            SaveObject.GetComponent<Button>().onClick.AddListener(() => clicks++);
            Assert.IsTrue(RuntimeUiAutomationService.Observe(binding).interactable);
            var renderer = SaveObject.GetComponent<CanvasRenderer>();
            renderer.cull = true;
            RuntimeUiHitSample pending = null;
            var receipt = RuntimeUiAutomationService.DispatchPhasedClick(binding, () => { }, sample => pending = sample);
            Assert.IsNull(receipt);
            Assert.Zero(clicks);
            Assert.IsTrue(pending.tested && pending.rendererCulled);
            Assert.AreEqual("admission", pending.stage);
            Assert.AreEqual("rendererCulled", pending.reason);
            Assert.AreEqual("", pending.hit);
            Assert.AreEqual(Screen.height, pending.screenHeight);
            Assert.AreEqual(Root.GetComponent<Canvas>().pixelRect.size, pending.canvasSize);
            Assert.IsNull(binding.ClickEvidence);
            Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Click(binding));
            renderer.cull = false;
            yield return null;
            Assert.IsFalse(RuntimeUiAutomationService.Observe(binding).CanvasFramePending);
            receipt = RuntimeUiAutomationService.DispatchPhasedClick(binding, () => { }, _ => Assert.Fail("Unexpected deferral"));
            Assert.IsTrue(receipt.dispatched);
            Assert.AreEqual(1, clicks);
        }

        [UnityTest]
        public IEnumerator PhasedClickNeverDefersOffCanvasHiddenOrOccludedTargets()
        {
            var binding = Bind(SaveObject);
            void Reject(string reason)
            {
                var error = Assert.Throws<RuntimeUiAutomationException>(() =>
                    RuntimeUiAutomationService.DispatchPhasedClick(binding, () => { }, _ => Assert.Fail("Unexpected deferral")));
                Assert.AreEqual("RUNTIME_UI_NOT_INTERACTABLE", error.Code);
                Assert.AreEqual(reason, error.ClickEvidence.admission.reason);
            }
            var rect = (RectTransform)SaveObject.transform;
            rect.anchoredPosition = new Vector2(Screen.width * 2, 0);
            Reject("outsideScreen");
            rect.anchoredPosition = Vector2.zero;
            var image = SaveObject.GetComponent<Image>();
            image.color = Color.clear;
            Reject("hidden");
            image.color = Color.white;
            image.raycastTarget = false;
            Reject("noHit");
            image.raycastTarget = true;
            Control("cover", 0).AddComponent<Image>();
            yield return null;
            Reject("occluded");
        }

        private static IEnumerator FocusOnce(RuntimeUiBinding binding, RuntimeUiObservation baseline)
        {
            RuntimeUiAutomationService.PreparePhasedInput(binding, baseline.text, () => { });
            double deadline = Time.realtimeSinceStartupAsDouble + 5;
            while (!RuntimeUiAutomationService.IsPhasedInputFocused(binding) && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
            Assert.IsTrue(RuntimeUiAutomationService.IsPhasedInputFocused(binding));
        }

        [UnityTest]
        public IEnumerator SetDefersBeforeSetterWithoutFocusAndWritesOnce()
        {
            var binding = Bind(InputObject);
            int changes = 0;
            OnInputChanged(_ => changes++);
            var renderer = InputObject.GetComponent<CanvasRenderer>();
            renderer.cull = true;
            var baseline = RuntimeUiAutomationService.FreezePhasedInput(binding, allowCanvasPending: true);
            Assert.IsTrue(baseline.CanvasFramePending);
            Assert.IsTrue(baseline.Geometry.insideCanvas && baseline.Geometry.rendererCulled);
            Assert.IsFalse(baseline.focused);
            Assert.IsFalse(JsonUtility.FromJson<RuntimeUiObservation>(JsonUtility.ToJson(baseline)).CanvasFramePending);
            var pending = RuntimeUiAutomationService.TrySetPhasedText(binding, baseline, "original!", false,
                () => { }, out _, allowSetDeferral: true);
            Assert.IsNull(pending);
            Assert.Zero(changes);
            var field = InputObject.GetComponent<InputField>();
            field.SetTextWithoutNotify("changed");
            var error = Assert.Throws<RuntimeUiAutomationException>(() =>
                RuntimeUiAutomationService.TrySetPhasedText(binding, baseline, "original!", false,
                    () => { }, out _, allowSetDeferral: true));
            Assert.AreEqual("RUNTIME_UI_INPUT_BASELINE_CHANGED", error.Code);
            field.SetTextWithoutNotify("original");
            renderer.cull = false;
            yield return null;
            var receipt = RuntimeUiAutomationService.TrySetPhasedText(binding, baseline, "original!", false,
                () => { }, out var actual, allowSetDeferral: true);
            Assert.IsTrue(receipt.dispatched && !actual.focused);
            Assert.AreEqual("original!", actual.text);
            Assert.AreEqual(1, changes);
        }

        [UnityTest]
        public IEnumerator FocusSetWaitsForOriginalCanvasBeforeOneWrite()
        {
            var binding = Bind(InputObject);
            var baseline = RuntimeUiAutomationService.FreezePhasedInput(binding);
            int changes = 0;
            OnInputChanged(_ => changes++);
            yield return FocusOnce(binding, baseline);
            var renderer = InputObject.GetComponent<CanvasRenderer>();
            Assert.IsFalse(RuntimeUiAutomationService.AwaitingInputFrame(RuntimeUiAutomationService.Observe(binding), baseline));
            renderer.cull = true; // Render state changes between planning and committed dispatch.
            RuntimeUiObservation sample = null;
            var pending = RuntimeUiAutomationService.TrySetPhasedText(binding, baseline, "runtime", true,
                () => { }, out _, current => sample = current);
            Assert.IsNull(pending);
            Assert.IsTrue(sample.enabled && sample.focused && !sample.visible && !sample.interactable);
            Assert.AreEqual("rendererCulled", sample.InteractionReason);
            Assert.IsTrue(RuntimeUiAutomationService.AwaitingInputFrame(sample, baseline));
            Assert.AreEqual("original", ReadInput());
            Assert.Zero(changes);
            renderer.cull = false;
            yield return null;
            var receipt = RuntimeUiAutomationService.TrySetPhasedText(binding, baseline, "runtime", true,
                () => { }, out var after);
            Assert.IsTrue(receipt.dispatched && after.focused);
            Assert.AreEqual("runtime", after.value);
            Assert.AreEqual(1, changes);
        }

        [UnityTest]
        public IEnumerator FocusSetRejectsBlockedAndChangedOriginalWithoutWriting()
        {
            var binding = Bind(InputObject);
            var baseline = RuntimeUiAutomationService.FreezePhasedInput(binding);
            yield return FocusOnce(binding, baseline);
            int changes = 0;
            OnInputChanged(_ => changes++);
            var field = InputObject.GetComponent<InputField>();
            void Reject(string code, bool focus = true)
            {
                RuntimeUiObservation actual = null;
                var error = Assert.Throws<RuntimeUiAutomationException>(() =>
                    RuntimeUiAutomationService.TrySetPhasedText(binding, baseline, "forbidden", focus,
                        () => { }, out _, current => actual = current));
                Assert.AreEqual(code, error.Code);
                Assert.IsNotNull(actual);
                Assert.IsFalse(focus && RuntimeUiAutomationService.AwaitingInputFrame(actual, baseline));
                Assert.Zero(changes);
            }
            var cover = Control("input-cover", 120);
            cover.AddComponent<Image>();
            yield return null;
            Reject("RUNTIME_UI_NOT_INTERACTABLE");
            cover.SetActive(false);
            var renderer = InputObject.GetComponent<CanvasRenderer>();
            renderer.cull = true;
            Reject("RUNTIME_UI_NOT_INTERACTABLE", false);
            field.SetTextWithoutNotify("external");
            Reject("RUNTIME_UI_INPUT_BASELINE_CHANGED");
            renderer.cull = false;
            field.SetTextWithoutNotify(baseline.text);
            field.interactable = false;
            Reject("RUNTIME_UI_NOT_INTERACTABLE");
            Assert.AreEqual("original", ReadInput());
        }
    }

    /// <summary>Shared real EventSystem fixture; TMP inherits the same pointer/keyboard contracts.</summary>
    public abstract partial class RuntimeUiCanvasPlayModeFixture
    {
        protected abstract string Backend { get; }
        protected GameObject Root, InputObject, OtherObject, SaveObject, NoEffectObject;
        protected Component InputComponent;
        protected Func<string> ReadInput, ReadOther;
        protected Action<Action<string>> OnInputChanged;
        protected readonly List<UnityEngine.Object> OwnedResources = new List<UnityEngine.Object>();
        private readonly List<RuntimeUiInputJob> _jobs = new List<RuntimeUiInputJob>();
        private GameObject _previousSelection;
        private int _saveClicks, _noEffectClicks;
        private string _saved;

        [UnitySetUp]
        public IEnumerator CreateRealCanvas()
        {
            Assert.That(Application.isPlaying, Is.True);
            _saveClicks = _noEffectClicks = 0; _saved = "original";
            _previousSelection = EventSystem.current?.currentSelectedGameObject;
            Root = new GameObject("Runtime UI " + Guid.NewGuid().ToString("N"), typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
            var canvas = Root.GetComponent<Canvas>(); canvas.renderMode = RenderMode.ScreenSpaceOverlay; canvas.sortingOrder = 30000;
            if (EventSystem.current == null)
            { var events = new GameObject("owned EventSystem", typeof(EventSystem)); events.transform.SetParent(Root.transform, false); }
            CreateInputs();
            SaveObject = Button("save", 0, () => { _saveClicks++; _saved = ReadInput(); });
            NoEffectObject = Button("no-effect", -60, () => _noEffectClicks++);
            double deadline = Time.realtimeSinceStartupAsDouble + 8;
            while (!RuntimeUiAutomationService.Observe(Bind(InputObject)).interactable && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
            Assert.That(RuntimeUiAutomationService.Observe(Bind(InputObject)).interactable, Is.True);
        }

        protected virtual void CreateInputs()
        {
            var input = InputField("input", 120, "original");
            var other = InputField("other", 60, "other-original");
            InputObject = input.gameObject; OtherObject = other.gameObject; InputComponent = input;
            ReadInput = () => input.text; ReadOther = () => other.text;
            OnInputChanged = callback => input.onValueChanged.AddListener(value => callback(value));
        }
        protected virtual void SetLengthLimit(int limit) => InputObject.GetComponent<InputField>().characterLimit = limit;
        protected virtual void SetAlphanumericValidation() => InputObject.GetComponent<InputField>().characterValidation = UnityEngine.UI.InputField.CharacterValidation.Alphanumeric;

        [UnityTearDown]
        public IEnumerator ReleaseExactOwnedResources()
        {
            foreach (var job in _jobs) RuntimeUiAutomationService.ReleaseInput(job);
            _jobs.Clear();
            if (EventSystem.current != null && EventSystem.current.currentSelectedGameObject != null
                && EventSystem.current.currentSelectedGameObject.transform.IsChildOf(Root.transform))
                EventSystem.current.SetSelectedGameObject(_previousSelection);
            if (Root != null) UnityEngine.Object.Destroy(Root);
            yield return null;
            foreach (var resource in OwnedResources) if (resource != null) UnityEngine.Object.Destroy(resource);
            OwnedResources.Clear();
            yield return null;
        }

        [UnityTest]
        public IEnumerator NativePointerClickRunsOnceAndNoEffectIsNotBusinessSuccess()
        {
            yield return null;
            var receipt = RuntimeUiAutomationService.Click(Bind(SaveObject));
            Assert.That(receipt.dispatched, Is.True); Assert.That(receipt.businessEffectVerified, Is.False);
            Assert.That(_saveClicks, Is.EqualTo(1));
            var noEffect = RuntimeUiAutomationService.Click(Bind(NoEffectObject));
            Assert.That(noEffect.dispatched, Is.True); Assert.That(noEffect.businessEffectVerified, Is.False);
            Assert.That(_noEffectClicks, Is.EqualTo(1)); Assert.That(_saved, Is.EqualTo("original"));
        }

        [UnityTest]
        public IEnumerator NativeTextPresenceDoesNotInventEmptyButtonText()
        {
            var button = RuntimeUiAutomationService.Observe(Bind(SaveObject));
            var input = RuntimeUiAutomationService.Observe(Bind(InputObject));
            Assert.That(button.hasText, Is.False); Assert.That(input.hasText, Is.True);
            Assert.That(input.text, Is.EqualTo("original")); Assert.That(input.value, Is.EqualTo("original")); yield return null;
        }

        [UnityTest]
        public IEnumerator AutomaticNativeFocusReplacesAppendsAndClearsWithActualValueEvents()
        {
            int changes = 0; OnInputChanged(_ => changes++);
            var replace = Start("typed", "replace");
            Assert.That(replace.Terminal, Is.False); Assert.That(ReadInput(), Is.EqualTo("original"));
            yield return Observe(replace);
            Assert.That(ReadInput(), Is.EqualTo("typed"));
            var append = Start("-tail", "append"); yield return Observe(append);
            Assert.That(ReadInput(), Is.EqualTo("typed-tail"));
            var clear = Start("", "replace"); yield return Observe(clear);
            Assert.That(ReadInput(), Is.Empty); Assert.That(changes, Is.GreaterThan(0));
            Assert.That(ReadOther(), Is.EqualTo("other-original"));
        }

        [UnityTest]
        public IEnumerator CancelBeforeNativeFocusNeverDispatchesOrReplaysText()
        {
            var job = Start("forbidden", "replace");
            Assert.That(job.Terminal, Is.False); RuntimeUiAutomationService.CancelInput(job);
            yield return null; RuntimeUiAutomationService.TickOwnedJobs();
            Assert.That(job.status, Is.EqualTo("canceled")); Assert.That(ReadInput(), Is.EqualTo("original"));
            Assert.That(ReadOther(), Is.EqualTo("other-original"));
        }

        [UnityTest]
        public IEnumerator ValueCallbackFocusLossStopsRemainingCharacters()
        {
            OnInputChanged(_ => EventSystem.current.SetSelectedGameObject(OtherObject));
            ExpectInputFailure("The original control lost focus; remaining characters were not sent.");
            var job = Start("never-forward-to-other", "replace");
            double deadline = Time.realtimeSinceStartupAsDouble + 6;
            while (!job.Terminal && Time.realtimeSinceStartupAsDouble < deadline)
            { yield return null; RuntimeUiAutomationService.TickOwnedJobs(); }
            Assert.That(job.status, Is.EqualTo("failed")); Assert.That(job.errorCode, Is.EqualTo("RUNTIME_UI_FOCUS_UNVERIFIED"));
            Assert.That(ReadInput(), Is.Empty); Assert.That(ReadOther(), Is.EqualTo("other-original"));
        }

        [UnityTest]
        public IEnumerator NativeLengthLimitFailsReadbackAndPreservesDispatchedEvidence()
        {
            SetLengthLimit(3);
            ExpectInputFailure("The original input's actual value did not match the frozen replacement or append result; events were not replayed.");
            var job = Start("abcdef", "replace"); yield return ObserveMismatch(job);
            Assert.That(job.expectedValue, Is.EqualTo("abcdef")); Assert.That(ReadInput(), Is.EqualTo("abc"));
            Assert.That(job.observedValue, Is.EqualTo(ReadInput()));
        }

        [UnityTest]
        public IEnumerator NativeCharacterValidationFailsReadbackInsteadOfBypassingControlRules()
        {
            SetAlphanumericValidation();
            ExpectInputFailure("The original input's actual value did not match the frozen replacement or append result; events were not replayed.");
            var job = Start("a!b", "replace"); yield return ObserveMismatch(job);
            Assert.That(ReadInput(), Is.EqualTo("ab")); Assert.That(job.expectedValue, Is.EqualTo("a!b"));
            Assert.That(ReadOther(), Is.EqualTo("other-original"));
        }

        [UnityTest]
        public IEnumerator DisabledOccludedAndDestroyedControlNeverRetargetsReplacement()
        {
            var binding = Bind(SaveObject);
            SaveObject.GetComponent<UnityEngine.UI.Button>().interactable = false;
            Assert.That(RuntimeUiAutomationService.Observe(binding).interactable, Is.False);
            var disabled = Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Click(binding));
            Assert.That(disabled.Code, Is.EqualTo("RUNTIME_UI_NOT_INTERACTABLE"));
            Assert.AreEqual("notInteractable", disabled.ClickEvidence.admission.reason);
            Assert.IsNull(binding.ClickEvidence);
            SaveObject.GetComponent<UnityEngine.UI.Button>().interactable = true;
            var cover = Control("cover", 0); cover.AddComponent<Image>();
            yield return null;
            Assert.That(RuntimeUiAutomationService.Observe(binding).interactable, Is.False);
            var failure = Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Click(binding));
            var trace = failure.ClickEvidence;
            Assert.AreEqual("RUNTIME_UI_NOT_INTERACTABLE", trace.errorCode);
            Assert.AreEqual("screen", trace.coordinateSpace);
            Assert.AreEqual("occluded", trace.latest.reason);
            Assert.AreEqual("admission", trace.stage);
            Assert.AreEqual(UPilotEntityIds.ToWireId(cover) + "/cover", trace.latest.hit);
            Assert.IsTrue(trace.latest.tested && trace.latest.hasPoint);
            Assert.Zero(_saveClicks);
            Assert.IsNull(binding.ClickEvidence);
            UnityEngine.Object.Destroy(cover); yield return null;
            var component = SaveObject.GetComponent<UnityEngine.UI.Button>(); UnityEngine.Object.Destroy(component); yield return null;
            SaveObject.AddComponent<UnityEngine.UI.Button>();
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Observe(binding)).Code, Is.EqualTo("RUNTIME_UI_TARGET_STALE"));
            Assert.That(_saveClicks, Is.Zero);
        }

        protected RuntimeUiBinding Bind(GameObject go) => RuntimeUiAutomationService.Bind(go, Backend);
        private static void ExpectInputFailure(string message) => LogAssert.Expect(LogType.Exception,
            new Regex("RuntimeUiAutomationException: " + Regex.Escape(message) + "|InvalidOperationException: Owned runtime UI input failed:"));
        private RuntimeUiInputJob Start(string text, string mode)
        {
            var job = RuntimeUiAutomationService.StartInput("framework-test-" + Guid.NewGuid().ToString("N"), "input", Bind(InputObject), text, mode,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5000); _jobs.Add(job); return job;
        }
        private static IEnumerator Observe(RuntimeUiInputJob job)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 6;
            while (!job.Terminal && Time.realtimeSinceStartupAsDouble < deadline)
            { yield return null; RuntimeUiAutomationService.TickOwnedJobs(); }
            Assert.That(job.status, Is.EqualTo("succeeded"), job.errorCode + ": " + job.errorMessage);
        }
        private static IEnumerator ObserveMismatch(RuntimeUiInputJob job)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 6;
            while (!job.Terminal && Time.realtimeSinceStartupAsDouble < deadline)
            { yield return null; RuntimeUiAutomationService.TickOwnedJobs(); }
            Assert.That(job.status, Is.EqualTo("failed")); Assert.That(job.errorCode, Is.EqualTo("RUNTIME_UI_INPUT_VALUE_MISMATCH"));
            Assert.That(job.receipt, Is.Not.Null); Assert.That(job.receipt.dispatched, Is.True);
            Assert.That(job.receipt.businessEffectVerified, Is.False); Assert.That(job.valueVerified, Is.False);
        }
        protected GameObject Control(string name, float y, Transform parent = null)
        {
            var go = new GameObject(name, typeof(RectTransform)); go.transform.SetParent(parent ?? Root.transform, false);
            var rect = (RectTransform)go.transform; rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(.5f, .5f);
            rect.sizeDelta = new Vector2(300, 44); rect.anchoredPosition = new Vector2(0, y); return go;
        }
        protected static void Stretch(RectTransform rect)
        { rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one; rect.offsetMin = new Vector2(8, 3); rect.offsetMax = new Vector2(-8, -3); }
        private GameObject Button(string name, float y, Action clicked)
        {
            var go = Control(name, y); var graphic = go.AddComponent<Image>(); var button = go.AddComponent<UnityEngine.UI.Button>();
            button.targetGraphic = graphic; button.onClick.AddListener(() => clicked()); return go;
        }
        protected static Font Font()
        {
#if UNITY_2022_2_OR_NEWER
            return Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
#else
            return Resources.GetBuiltinResource<Font>("Arial.ttf");
#endif
        }
        private InputField InputField(string name, float y, string value)
        {
            var go = Control(name, y); var image = go.AddComponent<Image>(); var field = go.AddComponent<InputField>();
            var textObject = Control("text", 0, go.transform); var text = textObject.AddComponent<Text>(); text.font = Font(); text.raycastTarget = false;
            text.fontSize = 20; text.color = Color.black; Stretch(text.rectTransform);
            field.textComponent = text; field.targetGraphic = image; field.text = value; return field;
        }
    }
}
#endif
