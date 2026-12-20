#if UNITY_EDITOR
using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace CodingRiver.UPilot.Tests
{
    public abstract partial class RuntimeUiCanvasPlayModeFixture
    {
        [UnityTest]
        public IEnumerator AncestorCanvasGroupAndRectMaskRejectEventsUntilActuallyUnblocked()
        {
            var binding = Bind(SaveObject);
            var group = Root.AddComponent<CanvasGroup>();
            group.interactable = false;
            yield return null;
            Assert.That(RuntimeUiAutomationService.Observe(binding).interactable, Is.False);
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Click(binding)).Code,
                Is.EqualTo("RUNTIME_UI_NOT_INTERACTABLE"));
            group.interactable = true; group.blocksRaycasts = false;
            yield return null;
            Assert.That(RuntimeUiAutomationService.Observe(binding).interactable, Is.False);
            group.blocksRaycasts = true; group.alpha = 0;
            yield return null;
            Assert.That(RuntimeUiAutomationService.Observe(binding).visible, Is.False);
            group.alpha = 1;
            var maskObject = Control("owned-mask", 0);
            ((RectTransform)maskObject.transform).sizeDelta = new Vector2(30, 30);
            maskObject.AddComponent<RectMask2D>();
            SaveObject.transform.SetParent(maskObject.transform, false);
            ((RectTransform)SaveObject.transform).anchoredPosition = new Vector2(100, 0);
            yield return null; yield return null;
            Assert.That(RuntimeUiAutomationService.Observe(binding).visible, Is.False,
                "The control center is physically outside its active ancestor clip rectangle.");
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Click(binding)).Code,
                Is.EqualTo("RUNTIME_UI_NOT_INTERACTABLE"));
            Assert.That(_saveClicks, Is.Zero);
            SaveObject.transform.SetParent(Root.transform, false);
            ((RectTransform)SaveObject.transform).anchoredPosition = Vector2.zero;
            yield return null; yield return null;
            Assert.That(RuntimeUiAutomationService.Observe(binding).interactable, Is.True);
            RuntimeUiAutomationService.Click(binding);
            Assert.That(_saveClicks, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator MissingEventSystemCannotDispatchOrInventAReplacementSystem()
        {
            var system = EventSystem.current;
            Assert.That(system, Is.Not.Null);
            bool enabled = system.enabled;
            var binding = Bind(SaveObject);
            try
            {
                system.enabled = false;
                yield return null;
                Assert.That(EventSystem.current, Is.Null,
                    "This fixture must have one EventSystem to establish actual unavailability.");
                Assert.That(RuntimeUiAutomationService.Observe(binding).interactable, Is.False);
                Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Click(binding)).Code,
                    Is.EqualTo("RUNTIME_UI_NOT_INTERACTABLE"));
                Assert.That(EventSystem.current, Is.Null);
                Assert.That(_saveClicks, Is.Zero);
            }
            finally { if (system != null) system.enabled = enabled; }
            yield return null;
            Assert.That(EventSystem.current, Is.SameAs(system));
            Assert.That(system.enabled, Is.EqualTo(enabled));
        }

        [UnityTest]
        public IEnumerator NativeClickCanDestroyItsControlWithoutReplayingOnSameNameReplacement()
        {
            var binding = Bind(SaveObject);
            var original = SaveObject;
            var button = original.GetComponent<Button>();
            button.onClick.AddListener(() => Object.Destroy(original));
            var receipt = RuntimeUiAutomationService.Click(binding);
            Assert.That(receipt.dispatched, Is.True);
            Assert.That(receipt.businessEffectVerified, Is.False);
            Assert.That(_saveClicks, Is.EqualTo(1));
            yield return null;
            Assert.That(original == null, Is.True);
            int replacementClicks = 0;
            SaveObject = Button("save", 0, () => replacementClicks++);
            yield return null;
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => RuntimeUiAutomationService.Observe(binding)).Code,
                Is.EqualTo("RUNTIME_UI_TARGET_STALE"));
            Assert.That(replacementClicks, Is.Zero);
            Assert.That(_saveClicks, Is.EqualTo(1));
        }
    }
}
#endif
