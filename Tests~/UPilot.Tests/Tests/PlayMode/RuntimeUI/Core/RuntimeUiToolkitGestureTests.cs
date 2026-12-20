using System;
using System.Collections;
using System.Linq;
using CodingRiver.UPilot.Acceptance;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    public sealed class RuntimeUiToolkitGestureTests
    {
        UPilotRuntimeUiFixtureOwner owner, other;
        VisualElement root, item;
        ScrollView shop;
        RuntimeUiGestureSession active;
        static void Guard() { }

        [UnitySetUp]
        public IEnumerator Prepare()
        {
            active = null;
            owner = ToolkitGestureFixture.Create(Guid.NewGuid().ToString("N"));
            root = owner.GetComponent<UIDocument>().rootVisualElement;
            shop = root.Q<ScrollView>("shop");
            item = root.Q("item");
            yield return null;
            yield return null;
            Assert.Greater(shop.verticalScroller.highValue, 0);
        }

        [UnityTearDown]
        public IEnumerator Cleanup()
        {
            try { if (active?.NeedsRelease == true) active.Release(Guard); }
            finally
            {
                if (owner) UnityEngine.Object.Destroy(owner.gameObject);
                if (other) UnityEngine.Object.Destroy(other.gameObject);
            }
            yield return null;
            yield return null;
        }

        RuntimeUiGestureSession Bind(string name, string action, string end = null, int duration = 1,
            bool click = false, float? y = null, string child = null, string alignment = "nearest")
        {
            var p = new RuntimeUiGesturePlan { action = action, elementName = name, endElementName = end,
                itemElementName = child, vertical = y, steps = 6, durationMs = duration, intervalMs = 50,
                repeat = 2, delta = Vector2.down, dispatchClick = click, alignment = alignment };
            if (action == "swipe") { p.start.y = .2f; p.end.y = .8f; }
            if (name == "slider") { p.start.x = .1f; p.end.x = .8f; }
            return active = RuntimeUiAutomationService.BindGesture("uitoolkit", owner.gameObject, null, p);
        }

        RuntimeUiToolkitScrollAdapter Reader(string child = null) => new(
            RuntimeUiAutomationService.Bind(owner.gameObject, "uitoolkit", "shop"),
            child == null ? null : RuntimeUiAutomationService.Bind(owner.gameObject, "uitoolkit", child));

        static IEnumerator Drive(RuntimeUiGestureSession gesture)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 7;
            while (!gesture.Advance(Guard))
            {
                Assert.Less(Time.realtimeSinceStartupAsDouble, deadline);
                yield return null;
            }
            Assert.True(gesture.Receipt.releaseVerified);
            Assert.False(gesture.Receipt.businessEffectVerified);
            Assert.AreEqual("uitoolkit", gesture.Receipt.backend);
        }

        [UnityTest] public IEnumerator DragChangesSlider()
        {
            yield return Drive(Bind("slider", "drag"));
            Assert.Greater(root.Q<Slider>("slider").value, 50);
        }

        [UnityTest] public IEnumerator CrossElementDropOnce()
        {
            yield return Drive(Bind("item", "drag", "slot"));
            CollectionAssert.AreEqual(new[] { "drop" }, owner.gestures.slot);
            Assert.AreEqual(6, active.Receipt.actualMoveCount);
            Assert.IsNull(root.panel.GetCapturingElement(PointerId.mousePointerId));
        }

        [UnityTest] public IEnumerator VerticalSwipe()
        {
            yield return Drive(Bind("shop", "swipe"));
            Assert.Greater(shop.scrollOffset.y, 0);
            Assert.IsNull(root.panel.GetCapturingElement(PointerId.touchPointerIdBase));
        }

        [UnityTest] public IEnumerator HorizontalSwipe()
        {
            shop.mode = ScrollViewMode.Horizontal;
            shop.contentContainer.style.flexDirection = FlexDirection.Row;
            foreach (var button in shop.Children()) button.style.width = 100;
            yield return null;
            yield return null;
            var plan = new RuntimeUiGesturePlan { action = "swipe", elementName = "shop", durationMs = 1, steps = 6,
                start = new Vector2(.8f,.5f), end = new Vector2(.2f,.5f) };
            active = RuntimeUiAutomationService.BindGesture("uitoolkit", owner.gameObject, null, plan);
            yield return Drive(active);
            Assert.Greater(shop.scrollOffset.x, 0);
            Assert.Greater(Reader().Sample().position.x, 0);
        }

        [UnityTest] public IEnumerator SwipeFromButtonDoesNotClick()
        {
            Assert.IsInstanceOf<Button>(root.panel.Pick(shop.contentViewport.LocalToWorld(
                Rect.NormalizedToPoint(shop.contentViewport.contentRect, new Vector2(.5f,.8f)))));
            yield return Drive(Bind("shop", "swipe"));
            Assert.Greater(shop.scrollOffset.y, 0);
            Assert.AreEqual("initial", root.Q<Label>("result").text);
        }

        [UnityTest] public IEnumerator RepeatedWheel()
        {
            int count = 0;
            shop.RegisterCallback<WheelEvent>(e => count++, TrickleDown.TrickleDown);
            yield return Drive(Bind("shop", "scroll"));
            Assert.AreEqual(2, count);
            Assert.Greater(shop.scrollOffset.y, 0);
        }

        [UnityTest] public IEnumerator NestedViewRejected()
        {
            var nested = new ScrollView();
            nested.style.height = 250;
            nested.style.flexShrink = 0;
            shop.Insert(0, nested);
            yield return null;
            yield return null;
            var gesture = Bind("shop", "scroll");
            Assert.AreEqual("RUNTIME_UI_SCROLL_HANDLER_MISMATCH",
                Assert.Throws<RuntimeUiAutomationException>(() => gesture.Advance(Guard)).Code);
        }

        [UnityTest] public IEnumerator NormalizedPosition()
        {
            Assert.AreEqual(Vector2.up, Reader().Sample().position);
            shop.scrollOffset = new Vector2(0, shop.verticalScroller.highValue * .5f);
            yield return null;
            Assert.AreEqual(.5f, Reader().Sample().position.y, .001f);
        }

        [UnityTest] public IEnumerator MeasuredSpeed()
        {
            var reader = Reader();
            reader.Sample();
            Assert.IsFalse(reader.VelocityReady);
            Assert.IsNull(reader.Sample());
            shop.scrollOffset = new Vector2(0,100);
            yield return null;
            Assert.Greater(reader.Sample().velocity.y, 0);
            Assert.True(reader.VelocityReady);
            yield return null;
            Assert.AreEqual(Vector2.zero, reader.Sample().velocity);
        }

        [UnityTest] public IEnumerator ThreeSamplesForSettled()
        {
            var reader = Reader();
            reader.Sample();
            yield return null;
            reader.Sample();
            Assert.False(reader.Settled);
            yield return null;
            reader.Sample();
            Assert.True(reader.Settled);
        }

        [UnityTest] public IEnumerator ViewportGeometry()
        {
            Assert.True(Reader("goods0").Sample().fullyInViewport);
            Assert.False(Reader("goods30").Sample().inViewport);
            shop.scrollOffset = new Vector2(0,25);
            yield return null;
            var sample = Reader("goods0").Sample();
            Assert.True(sample.inViewport);
            Assert.False(sample.fullyInViewport);
        }

        [UnityTest] public IEnumerator ReplacementNeverAdopted()
        {
            var gesture = Bind("item", "drag", "slot");
            item.RemoveFromHierarchy();
            root.Add(new Label { name = "item" });
            yield return null;
            Assert.AreEqual("RUNTIME_UI_TARGET_STALE",
                Assert.Throws<RuntimeUiAutomationException>(() => gesture.Advance(Guard)).Code);
        }

        [UnityTest] public IEnumerator CoveredItemRejected()
        {
            root.Q("close").style.display = DisplayStyle.Flex;
            yield return null;
            Assert.Throws<RuntimeUiAutomationException>(() => Bind("item", "long_press").Advance(Guard));
            Assert.IsEmpty(owner.gestures.item);
        }

        [UnityTest] public IEnumerator ExistingCapturePreserved()
        {
            var slot = root.Q("slot");
            slot.CapturePointer(PointerId.mousePointerId);
            yield return null;
            try
            {
                Assert.Throws<RuntimeUiAutomationException>(() => Bind("item", "drag", "slot").Advance(Guard));
                Assert.True(slot.HasPointerCapture(PointerId.mousePointerId));
            }
            finally { slot.ReleasePointer(PointerId.mousePointerId); }
        }

        [UnityTest] public IEnumerator InterruptedDragCancelsOnce()
        {
            var gesture = Bind("item", "drag", "slot");
            gesture.Advance(Guard);
            yield return null;
            gesture.Advance(Guard);
            gesture.Release(Guard);
            gesture.Release(Guard);
            Assert.AreEqual(1, owner.gestures.item.Count(e => e == "cancel"));
            Assert.IsEmpty(owner.gestures.slot);
            Assert.False(owner.gestures.item.Any(e => e.StartsWith("click") || e == "up"));
            Assert.IsFalse(gesture.NeedsRelease);
        }

        [UnityTest] public IEnumerator CrossPanelRejected()
        {
            other = ToolkitGestureFixture.Create("other");
            yield return null;
            var plan = new RuntimeUiGesturePlan { action = "drag", elementName = "item", endElementName = "slot" };
            Assert.AreEqual("RUNTIME_UI_PANEL_MISMATCH", Assert.Throws<RuntimeUiAutomationException>(() =>
                RuntimeUiAutomationService.BindGesture("uitoolkit", owner.gameObject, other.gameObject, plan)).Code);
        }

        [UnityTest] public IEnumerator ScaledPanel()
        {
            owner.GetComponent<UIDocument>().panelSettings.scale = .8f;
            yield return null;
            yield return Drive(Bind("item", "drag", "slot"));
            Assert.AreEqual(1, owner.gestures.slot.Count);
        }

        [UnityTest] public IEnumerator RenderTexturePanel()
        {
            Assert.NotNull(owner.GetComponent<UIDocument>().panelSettings.targetTexture);
            yield return Drive(Bind("shop", "scroll"));
            Assert.Greater(shop.scrollOffset.y, 0);
        }

        [UnityTest] public IEnumerator HoldOpensPopupWithoutClick()
        {
            yield return Drive(Bind("item", "long_press", duration: 1000));
            Assert.AreEqual("details", root.Q<Label>("result").text);
            Assert.True(active.Receipt.pointerCancelDispatched);
            Assert.False(owner.gestures.item.Any(e => e.StartsWith("click")));
        }

        [UnityTest] public IEnumerator HoldWithExplicitClick()
        {
            yield return Drive(Bind("item", "long_press", click:true));
            Assert.AreEqual("clicked", root.Q<Label>("result").text);
            Assert.AreEqual(1, active.Receipt.clickCount);
        }

        [UnityTest] public IEnumerator DoubleClick()
        {
            yield return Drive(Bind("item", "double_click"));
            CollectionAssert.AreEqual(new[] {"click1", "click2"}, owner.gestures.item.Where(e => e.StartsWith("click")));
        }

        [UnityTest] public IEnumerator SecondPressRejectsDetachedElement()
        {
            var gesture = Bind("item", "double_click");
            gesture.Advance(Guard);
            item.RemoveFromHierarchy();
            yield return null;
            Assert.Throws<RuntimeUiAutomationException>(() => gesture.Advance(Guard));
            Assert.AreEqual(1, gesture.Receipt.clickCount);
        }

        [UnityTest] public IEnumerator DoubleClickWindowExpires()
        {
            var gesture = Bind("item", "double_click");
            gesture.Advance(Guard);
            yield return new WaitForSecondsRealtime(.32f);
            Assert.AreEqual("RUNTIME_UI_DOUBLE_CLICK_INTERVAL",
                Assert.Throws<RuntimeUiAutomationException>(() => gesture.Advance(Guard)).Code);
            Assert.AreEqual(1, gesture.Receipt.clickCount);
        }

        [UnityTest] public IEnumerator TopBottomAndMiddle()
        {
            foreach (var y in new[] { 0f, .5f, 1f })
            {
                yield return Drive(Bind("shop", "scroll_to", y:y));
                Assert.AreEqual(y, Reader().Sample().position.y, .001);
            }
        }

        [UnityTest] public IEnumerator ItemAlignment()
        {
            foreach (var alignment in new[] { "start", "center", "end", "nearest" })
            {
                yield return Drive(Bind("shop", "scroll_to", child:"goods30", alignment:alignment));
                Rect bounds = root.Q("goods30").worldBound, view = shop.contentViewport.worldBound;
                if (alignment == "start") Assert.AreEqual(view.yMin, bounds.yMin, 1);
                if (alignment == "center") Assert.AreEqual(view.center.y, bounds.center.y, 1);
                if (alignment == "end") Assert.AreEqual(view.yMax, bounds.yMax, 1);
                if (alignment == "nearest") Assert.False(active.Receipt.dispatched);
            }
        }

        [UnityTest] public IEnumerator WaitsForStabilityBeforeSingleWrite()
        {
            yield return Drive(Bind("shop", "swipe"));
            int changes = 0;
            var gesture = Bind("shop", "scroll_to", y:0);
            Assert.False(gesture.Advance(Guard));
            Assert.False(gesture.Receipt.dispatched);
            yield return null;
            Assert.False(gesture.Advance(Guard));
            Assert.False(gesture.Receipt.dispatched);
            shop.verticalScroller.valueChanged += value => {
                if (Mathf.Approximately(value, shop.verticalScroller.highValue)) changes++;
            };
            yield return Drive(gesture);
            Assert.AreEqual(1, changes);
        }

        [UnityTest] public IEnumerator OversizedItemIntersects()
        {
            root.Q("goods28").style.height = 500;
            yield return null;
            yield return Drive(Bind("shop", "scroll_to", child:"goods28", alignment:"center"));
            var sample = Reader("goods28").Sample();
            Assert.True(sample.inViewport);
            Assert.False(sample.fullyInViewport);
        }

        [UnityTest] public IEnumerator MissingItemAndVirtualListAreRejected()
        {
            Assert.Throws<RuntimeUiAutomationException>(() => Bind("shop", "scroll_to", child:"missing"));
            root.Add(new ListView { name = "virtual" });
            yield return null;
            Assert.AreEqual("RUNTIME_UI_LIST_UNSUPPORTED",
                Assert.Throws<RuntimeUiAutomationException>(() => Bind("virtual", "scroll_to", y:0)).Code);
        }

        [UnityTest] public IEnumerator CancelReturnsToOriginalElementWithoutCapture()
        {
            var uncaptured = new Label("hold") { name = "hold" };
            uncaptured.style.position = Position.Absolute;
            uncaptured.style.left = 30;
            uncaptured.style.top = 200;
            uncaptured.style.width = 130;
            uncaptured.style.height = 60;
            root.Add(uncaptured);
            int canceled = 0, foreign = 0;
            uncaptured.RegisterCallback<PointerCancelEvent>(_ => canceled++);
            item.RegisterCallback<PointerCancelEvent>(_ => foreign++);
            yield return null;
            var session = Bind("hold", "long_press");
            session.Advance(Guard);
            item.BringToFront();
            yield return null;
            session.Release(Guard);
            Assert.AreEqual(1, canceled);
            Assert.AreEqual(0, foreign);
        }

        [UnityTest] public IEnumerator CaptureCannotTransferToUnrelatedControl()
        {
            var slot = root.Q("slot");
            var gesture = Bind("item", "drag", "slot");
            gesture.Advance(Guard);
            slot.CapturePointer(PointerId.mousePointerId);
            yield return null;
            try
            {
                Assert.AreEqual("RUNTIME_UI_POINTER_CAPTURE_CHANGED",
                    Assert.Throws<RuntimeUiAutomationException>(() => gesture.Advance(Guard)).Code);
                Assert.Throws<RuntimeUiAutomationException>(() => gesture.Release(Guard));
                Assert.True(gesture.Receipt.releaseUnverified);
                Assert.True(slot.HasPointerCapture(PointerId.mousePointerId));
                Assert.IsEmpty(owner.gestures.slot);
            }
            finally
            {
                slot.ReleasePointer(PointerId.mousePointerId);
                RuntimeUiToolkitPointer.Send(root.panel.visualTree, item.worldBound.center, default, TouchPhase.Canceled, false);
            }
        }
    }
}
