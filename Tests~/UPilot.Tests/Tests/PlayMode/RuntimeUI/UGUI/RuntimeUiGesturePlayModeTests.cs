using System;
using System.Collections;
using System.Linq;
using CodingRiver.UPilot.Acceptance;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.TestTools;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests
{
    public sealed class RuntimeUiGesturePlayModeTests
    {
        UPilotRuntimeUiFixtureOwner root;
        GameObject previous;
        GameObject Find(string name) => root.transform.Find(name).gameObject;
        ScrollRect Shop => Find("shop").GetComponent<ScrollRect>();
        GestureEventRecorder Item => Find("item").GetComponent<GestureEventRecorder>();
        static void Authorized() { }

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            previous = EventSystem.current?.currentSelectedGameObject;
            root = GestureEventRecorder.CreateGestures(Guid.NewGuid().ToString());
            yield return null;
            Canvas.ForceUpdateCanvases();
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (EventSystem.current && EventSystem.current.currentSelectedGameObject &&
                EventSystem.current.currentSelectedGameObject.transform.IsChildOf(root.transform))
                EventSystem.current.SetSelectedGameObject(previous);
            Object.Destroy(root.gameObject);
            yield return null;
        }

        RuntimeUiGestureSession Bind(string name, RuntimeUiGesturePlan plan, string destination = null) =>
            RuntimeUiAutomationService.Gestures.BindGesture(Find(name), destination == null ? null : Find(destination), plan);
        static IEnumerator Drive(RuntimeUiGestureSession session)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 6;
            while (!session.Advance(Authorized))
            {
                Assert.Less(Time.realtimeSinceStartupAsDouble, deadline);
                yield return null;
            }
            Assert.IsTrue(session.Receipt.releaseVerified);
            Assert.IsFalse(session.Receipt.businessEffectVerified);
        }

        static RuntimeUiGesturePlan Move() => new() { action = "drag", durationMs = 1, steps = 5,
            start = new Vector2(.5f, .2f), end = new Vector2(.5f, .8f) };

        [UnityTest]
        public IEnumerator ChildButtonSwipeAndWheelMoveRealList()
        {
            var swipe = Bind("shop", Move());
            yield return Drive(swipe);
            Assert.IsTrue(swipe.Receipt.beginDragDispatched && swipe.Receipt.endDragDispatched);
            Assert.Less(Shop.verticalNormalizedPosition, 1);
            Assert.AreEqual("initial", Find("result").GetComponent<Text>().text);
            Shop.StopMovement();
            float before = Shop.verticalNormalizedPosition;
            var wheel = Bind("shop", new RuntimeUiGesturePlan { action = "scroll", repeat = 3, delta = Vector2.down });
            yield return Drive(wheel);
            Assert.AreEqual(3, wheel.Receipt.scrollCount);
            Assert.Less(Shop.verticalNormalizedPosition, before);
        }

        [UnityTest]
        public IEnumerator HorizontalSwipeUsesViewportAndDifferentPivot()
        {
            Shop.horizontal = true; Shop.vertical = false;
            Shop.content.pivot = new Vector2(0, .5f);
            Shop.content.anchorMin = Shop.content.anchorMax = new Vector2(0, .5f);
            Shop.content.sizeDelta = new Vector2(1200, 152);
            Shop.content.anchoredPosition = Vector2.zero;
            yield return null;
            var p = Move(); p.start = new Vector2(.85f, .5f); p.end = new Vector2(.15f, .5f);
            yield return Drive(Bind("shop", p));
            Assert.Greater(Shop.horizontalNormalizedPosition, 0);
        }

        [UnityTest]
        public IEnumerator SliderRespectsDisabledThreshold()
        {
            var go = UPilotRuntimeUiUguiFixture.Control(root.transform, "slider", 0, true);
            var slider = go.AddComponent<Slider>();
            var fill = UPilotRuntimeUiUguiFixture.Control(go.transform, "fill", 0, true);
            slider.fillRect = (RectTransform)fill.transform;
            int changes = 0;
            slider.onValueChanged.AddListener(_ => changes++);
            yield return null;
            var p = Move(); p.start = new Vector2(.2f, .5f); p.end = new Vector2(.8f, .5f);
            yield return Drive(Bind("slider", p));
            Assert.That(slider.value, Is.EqualTo(.8f).Within(.015f));
            Assert.Greater(changes, 1);
        }

        [UnityTest]
        public IEnumerator DragAndDropIsOrderedAndSpansFrames()
        {
            var session = Bind("item", Move(), "slot");
            yield return Drive(session);
            CollectionAssert.AreEqual(new[] { "down", "begin", "drag", "drag", "drag", "drag", "drag", "up", "end" }, Item.events);
            Assert.AreEqual(5, Item.frames.Distinct().Count());
            CollectionAssert.AreEqual(new[] { "drop" }, Find("slot").GetComponent<GestureEventRecorder>().events);
            Assert.Throws<RuntimeUiAutomationException>(() => session.Advance(Authorized));
        }

        [UnityTest]
        public IEnumerator InterruptedDragReleasesExactlyOnceWithoutDrop()
        {
            var session = Bind("item", Move(), "slot");
            session.Advance(Authorized); yield return null;
            session.Advance(Authorized);
            Assert.That(Item.events, Does.Contain("begin"));
            session.Release(Authorized); session.Release(Authorized);
            CollectionAssert.AreEqual(new[] { "down", "begin", "drag", "up", "end" }, Item.events);
            Assert.IsEmpty(Find("slot").GetComponent<GestureEventRecorder>().events);
        }

        [UnityTest]
        public IEnumerator RevokedCleanupAndReplacedReceiverCannotRelease()
        {
            var session = Bind("item", new RuntimeUiGesturePlan { action = "long_press", durationMs = 1000 });
            session.Advance(Authorized);
            Assert.Throws<TimeoutException>(() => session.Release(() => throw new TimeoutException()));
            Assert.IsTrue(session.Receipt.releaseUnverified);
            CollectionAssert.AreEqual(new[] { "down" }, Item.events);
            Object.Destroy(Item); yield return null;
            root.gestures = new UPilotRuntimeUiFixtureOwner.GestureEvidence();
            Find("item").AddComponent<GestureEventRecorder>().fixture = root;
            Assert.Throws<RuntimeUiAutomationException>(() => session.Advance(Authorized));
            session.Release(Authorized); // Never retry revoked release.
            Assert.IsEmpty(Item.events);
        }

        [UnityTest]
        public IEnumerator LongPressAndDoubleClick()
        {
            var hold = Bind("item", new RuntimeUiGesturePlan { action = "long_press", durationMs = 1000 });
            yield return Drive(hold);
            Assert.GreaterOrEqual(hold.Receipt.actualDurationMs, 1000);
            Assert.AreEqual("details", Item.result.text);
            CollectionAssert.AreEqual(new[] { "down", "up" }, Item.events);
            Assert.IsTrue(Find("close").activeSelf);
            RuntimeUiAutomationService.Click(RuntimeUiAutomationService.Bind(Find("close"), "ugui"));
            Assert.AreEqual("closed", Item.result.text);
            yield return null;
            var twice = Bind("item", new RuntimeUiGesturePlan { action = "double_click", intervalMs = 50 });
            yield return Drive(twice);
            CollectionAssert.AreEqual(new[] { "down", "up", "click1", "down", "up", "click2" }, Item.events.Skip(2));
            Assert.AreEqual("used", Item.result.text);
        }

        [UnityTest]
        public IEnumerator CameraAndWorldCanvasUsePressRaycastCamera()
        {
            var canvas = root.GetComponent<Canvas>();
            var go = new GameObject("owned camera", typeof(Camera));
            var camera = go.GetComponent<Camera>();
            camera.orthographic = true;
            camera.orthographicSize = Screen.height / 2f;
            camera.transform.position = Vector3.zero;
            try
            {
                foreach (var mode in new[] { RenderMode.ScreenSpaceCamera, RenderMode.WorldSpace })
                {
                    canvas.renderMode = mode;
                    canvas.worldCamera = camera;
                    if (mode == RenderMode.WorldSpace)
                    {
                        root.transform.position = Vector3.forward * 50;
                        root.transform.localScale = Vector3.one * .8f;
                    }
                    yield return null;
                    Canvas.ForceUpdateCanvases();
                    var s = Bind("shop", Move());
                    Assert.IsTrue(new Rect(0, 0, Screen.width, Screen.height).Contains(s.Receipt.start),
                        mode + " start " + s.Receipt.start);
                    yield return Drive(s);
                    Assert.Less(s.Receipt.after.position.y, s.Receipt.before.position.y);
                }
            }
            finally { Object.Destroy(go); }
        }

        [UnityTest]
        public IEnumerator ReplacedPressHandlerCannotReceiveCleanup()
        {
            var session = Bind("item", new RuntimeUiGesturePlan { action = "long_press", durationMs = 1000 });
            session.Advance(Authorized);
            Object.Destroy(Item);
            yield return null;
            root.gestures = new UPilotRuntimeUiFixtureOwner.GestureEvidence();
            Find("item").AddComponent<GestureEventRecorder>().fixture = root;
            Assert.Throws<RuntimeUiAutomationException>(() => session.Release(Authorized));
            Assert.IsTrue(session.Receipt.releaseUnverified);
            Assert.IsEmpty(Item.events);
        }

        [UnityTest]
        public IEnumerator SecondClickCannotRetargetAfterDestroy()
        {
            var session = Bind("item", new RuntimeUiGesturePlan { action = "double_click", intervalMs = 10 });
            session.Advance(Authorized);
            Assert.AreEqual(1, session.Receipt.clickCount);
            Object.Destroy(Find("item")); yield return null;
            Assert.Throws<RuntimeUiAutomationException>(() => session.Advance(Authorized));
            Assert.AreEqual(1, session.Receipt.clickCount);
        }

        [UnityTest]
        public IEnumerator OcclusionAndNestedScrollNeverRedirect()
        {
            UPilotRuntimeUiUguiFixture.Control(root.transform, "blocker", -68, true);
            yield return null;
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => Bind("item", Move()).Advance(Authorized)).Code,
                Is.EqualTo("RUNTIME_UI_OCCLUDED"));
            var nested = UPilotRuntimeUiUguiFixture.Control(Shop.viewport, "nested", 0, true);
            nested.AddComponent<ScrollRect>();
            yield return null;
            var s = Bind("shop", new RuntimeUiGesturePlan { action = "scroll", repeat = 1, delta = Vector2.down });
            Assert.That(Assert.Throws<RuntimeUiAutomationException>(() => s.Advance(Authorized)).Code,
                Is.EqualTo("RUNTIME_UI_SCROLL_HANDLER_MISMATCH"));
        }

        [UnityTest]
        public IEnumerator PositionAndNearestUseRealContent()
        {
            const string path = "shop/content/goods30";
            var item = Find(path);
            foreach (float y in new[] { 0f, 1f })
            {
                yield return Drive(Bind("shop", new RuntimeUiGesturePlan { action = "scroll_to", vertical = y }));
                Assert.That(Shop.verticalNormalizedPosition, Is.EqualTo(y).Within(.001));
            }
            foreach (string alignment in new[] { "start", "end", "center", "nearest" })
            {
                var s = Bind("shop", new RuntimeUiGesturePlan { action = "scroll_to", alignment = alignment }, path);
                yield return Drive(s);
                Assert.IsTrue(s.Receipt.after.inViewport);
                if (alignment == "nearest") Assert.IsFalse(s.Receipt.dispatched);
            }
            Assert.IsTrue(RuntimeUiAutomationService.ScrollAdapter.ReadScroll(Find("shop"), item).fullyInViewport);
            Assert.Throws<RuntimeUiAutomationException>(() => Bind("shop", new RuntimeUiGesturePlan { action = "scroll_to" }, "slot"));
        }
    }
}
