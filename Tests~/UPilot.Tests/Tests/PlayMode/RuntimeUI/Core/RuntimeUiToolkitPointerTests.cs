using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    public sealed partial class RuntimeUiToolkitPlayModeTests
    {
        [UnityTest]
        public IEnumerator SyntheticTouchScrollsFromButton()
        {
            var list = new ScrollView();
            list.style.width = 300;
            list.style.height = 160;
            _button.parent.Clear();
            _owner.GetComponent<UIDocument>().rootVisualElement.Add(list);
            var child = new Button(() => _clicks++);
            child.style.height = 200;
            child.style.flexShrink = 0;
            list.Add(child);
            var space = new VisualElement();
            space.style.height = 800;
            space.style.flexShrink = 0;
            list.Add(space);
            yield return null;
            yield return null;
            var root = list.panel.visualTree;
            var p = list.contentViewport.worldBound.center + Vector2.up * 45;
            Assert.That(list.panel.Pick(p), Is.SameAs(child));
            RuntimeUiToolkitPointer.Send(root, p, default, TouchPhase.Began, true);
            for (int i = 0; i < 6; i++)
            {
                yield return null;
                p.y -= 15;
                RuntimeUiToolkitPointer.Send(root, p, Vector2.down * 15, TouchPhase.Moved, true);
            }
            RuntimeUiToolkitPointer.Send(root, p, default, TouchPhase.Ended, true);
            Assert.Greater(list.scrollOffset.y, 0);
            Assert.AreEqual(0, _clicks);
            Assert.IsNull(list.panel.GetCapturingElement(PointerId.touchPointerIdBase));
        }

        [UnityTest]
        public IEnumerator SyntheticCancelDoesNotClickAndNextClickWorks()
        {
            int clicks = 0, cancels = 0;
            _button.RegisterCallback<ClickEvent>(_ => clicks++);
            _button.RegisterCallback<PointerCancelEvent>(_ => cancels++, TrickleDown.TrickleDown);
            var root = _button.panel.visualTree;
            var p = _button.worldBound.center;
            RuntimeUiToolkitPointer.Send(root, p, default, TouchPhase.Began, false);
            yield return null;
            RuntimeUiToolkitPointer.Send(root, p, default, TouchPhase.Canceled, false);
            Assert.AreEqual(1, cancels);
            Assert.AreEqual(0, clicks);
            Assert.AreEqual(0, _clicks);
            Assert.IsNull(_button.panel.GetCapturingElement(PointerId.mousePointerId));
            RuntimeUiAutomationService.Click(RuntimeUiAutomationService.Bind(_owner, "uitoolkit", "save"));
            Assert.AreEqual(1, _clicks);
            Assert.AreEqual(1, clicks);
        }

        [UnityTest]
        public IEnumerator SyntheticDoubleClickUsesNativeCount()
        {
            var counts = new List<int>();
            _button.RegisterCallback<ClickEvent>(evt => counts.Add(evt.clickCount));
            var root = _button.panel.visualTree;
            var p = _button.worldBound.center;
            for (int i = 1; i <= 2; i++)
            {
                RuntimeUiToolkitPointer.Send(root, p, default, TouchPhase.Began, false, i);
                RuntimeUiToolkitPointer.Send(root, p, default, TouchPhase.Ended, false, i);
                yield return null;
            }
            CollectionAssert.AreEqual(new[] {1, 2}, counts);
            Assert.AreEqual(2, _clicks);
        }
    }
}
