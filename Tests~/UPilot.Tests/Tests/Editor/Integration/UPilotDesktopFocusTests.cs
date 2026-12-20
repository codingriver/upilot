using System;
using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotDesktopFocusProbe : EditorWindow { }

    public sealed class UPilotDesktopFocusTests
    {
#if UNITY_EDITOR_WIN
        [TestCase(0x01, "鼠标左键")]
        [TestCase(0x02, "鼠标右键")]
        [TestCase(0x04, "鼠标中键")]
        [TestCase(0x05, "鼠标侧键 X1")]
        [TestCase(0x06, "鼠标侧键 X2")]
        public void DesktopInputDetailsIdentifyEachMouseButton(int key, string name)
        {
            var detail = UPilotDesktopFocus.DescribeDesktopInput(new[] { key }, default, default);
            Assert.That(detail, Does.Contain($"[MOUSE_BUTTON_HELD] 鼠标按键={name}(0x{key:X2}) 按下，").And.Contain("键盘按键=未检测到按下"));
            Assert.That(detail, Does.Not.Contain("KEYBOARD_KEY_HELD").And.Not.Contain("MOUSE_CAPTURED"));
        }

        [Test]
        public void DesktopInputDetailsReportSimultaneousKeysWithoutDuplicatingSidedModifiers()
        {
            var detail = UPilotDesktopFocus.DescribeDesktopInput(new[] { 0x01, 0x06, 0x11, 0x41, 0x77, 0xA3 }, default, default);
            Assert.That(detail, Does.Contain("[MOUSE_BUTTON_HELD] [KEYBOARD_KEY_HELD]")
                .And.Contain("鼠标左键(0x01)、鼠标侧键 X2(0x06)").And.Contain("A(0x41)、F8(0x77)、右 Ctrl(0xA3)"));
            Assert.That(detail, Does.Not.Contain("Ctrl(0x11)"));

            var unknownKey = UPilotDesktopFocus.DescribeDesktopInput(new[] { 0xE9 }, default, default);
            Assert.That(unknownKey, Does.Contain("[KEYBOARD_KEY_HELD]").And.Contain("虚拟键(0xE9)"));
        }

        [Test]
        public void DesktopInputDetailsSeparateObservedCaptureChangesFromUnknownCapture()
        {
            var before = new UPilotDesktopFocus.MouseCaptureObservation(1, true, new IntPtr(42), 101);
            var after = new UPilotDesktopFocus.MouseCaptureObservation(2, true, new IntPtr(43), 102);
            var absent = new UPilotDesktopFocus.MouseCaptureObservation(2, true);
            var unknown = new UPilotDesktopFocus.MouseCaptureObservation(2, false);

            Assert.That(UPilotDesktopFocus.DescribeDesktopInput(Array.Empty<int>(), before, after),
                Does.Contain("[MOUSE_CAPTURED] [MOUSE_CAPTURE_CHANGED]").And.Contain("hwnd=42 pid=101").And.Contain("hwnd=43 pid=102"));
            Assert.That(UPilotDesktopFocus.DescribeDesktopInput(Array.Empty<int>(), before, unknown),
                Does.Contain("捕获后=未知(thread=2)").And.Not.Contain("MOUSE_CAPTURE_CHANGED"));
            Assert.That(UPilotDesktopFocus.DescribeDesktopInput(Array.Empty<int>(), absent, after),
                Does.Contain("捕获前=未捕获(thread=2)").And.Contain("MOUSE_CAPTURE_CHANGED").And.Not.Contain("INPUT_HELD"));
            Assert.That(UPilotDesktopFocus.DescribeDesktopInput(Array.Empty<int>(), after, after),
                Does.Contain("[MOUSE_CAPTURED]").And.Not.Contain("MOUSE_CAPTURE_CHANGED"));
        }

        [Test]
        public void ForegroundLossRequiresAnObservedTargetAndADifferentKnownForeground()
        {
            var target = new IntPtr(42);
            var other = new IntPtr(43);
            Assert.That(UPilotDesktopFocus.DescribeForegroundLoss(target, other, true), Does.Contain("[FOREGROUND_LOST]"));
            Assert.That(UPilotDesktopFocus.DescribeForegroundLoss(target, other, false), Is.Empty);
            Assert.That(UPilotDesktopFocus.DescribeForegroundLoss(target, IntPtr.Zero, true), Is.Empty);
            Assert.That(UPilotDesktopFocus.DescribeForegroundLoss(target, target, true), Is.Empty);
        }

        [Test]
        public async System.Threading.Tasks.Task ResolvingOriginalHostDoesNotActivateItWhileAnotherProcessIsForeground()
        {
            var window = ScriptableObject.CreateInstance<UPilotDesktopFocusProbe>();
            ExternalForegroundWindow external = null;
            try
            {
                window.ShowUtility();
                window.position = new Rect(217, 172, 291, 196);
                external = await ExternalForegroundWindow.CreateAsync();
                UPilotDesktopFocus.Ensure(window, external.Guard);
                Assert.That(UPilotWindowDiagnostics.ObserveFocusedHost(window, out var original, out _, out var container, out _), Is.True);
                external.Activate();
                Assert.That(UPilotWindowDiagnostics.TryResolveExclusiveFocusHost(window, container, out var candidate, out var why), Is.True, why);
                Assert.That(candidate, Is.EqualTo(original));
                external.RequireForeground(); // Resolving a candidate is not activation.
                UPilotDesktopFocus.Ensure(window, external.Guard);
                Assert.That(UPilotDesktopFocus.HasFocus(window), Is.True);
                Assert.That(UPilotWindowDiagnostics.TryGetFocusedWindowHandle(window, out var after, out _), Is.True);
                Assert.That(after, Is.EqualTo(original));
            }
            finally
            {
                try { if (window != null) window.Close(); }
                finally { if (external != null) await external.CloseAsync(); }
            }
        }

        [UnityTest]
        public IEnumerator ExclusiveResolutionRejectsWrongContainerAmbiguityAndClosedTarget()
        {
            var window = ScriptableObject.CreateInstance<UPilotDesktopFocusProbe>();
            var other = ScriptableObject.CreateInstance<UPilotDesktopFocusProbe>();
            try
            {
                window.position = new Rect(100, 100, 260, 180);
                other.position = new Rect(405, 100, 260, 180);
                other.ShowUtility(); window.ShowUtility();
                // ShowUtility may restore the saved rectangle of this window type.
                window.position = new Rect(173, 137, 319, 214);
                other.position = new Rect(510, 143, 283, 207);
                yield return null;
                double deadline = EditorApplication.timeSinceStartup + 10;
                void Guard() => Assert.That(EditorApplication.timeSinceStartup, Is.LessThan(deadline));
                while (window.rootVisualElement.panel == null || other.rootVisualElement.panel == null) { Guard(); yield return null; }
                UPilotDesktopFocus.Ensure(window, Guard);
                Assert.That(UPilotWindowDiagnostics.ObserveFocusedHost(window, out var expected, out _, out var container, out _), Is.True);
                Assert.That(UPilotWindowDiagnostics.TryResolveExclusiveFocusHost(window, container, out var located, out var evidence), Is.True, evidence);
                Assert.That(located, Is.EqualTo(expected));
                Assert.That(UPilotWindowDiagnostics.TryResolveExclusiveFocusHost(other, container, out _, out _), Is.False);
                other.position = window.position;
                yield return null;
                Assert.That(UPilotWindowDiagnostics.TryResolveExclusiveFocusHost(window, container, out located, out var why), Is.False, why);
                Assert.That(located, Is.EqualTo(IntPtr.Zero));
                Assert.That(why, Does.Contain("matches=2"));
                window.Close();
                Assert.That(UPilotWindowDiagnostics.TryResolveExclusiveFocusHost(window, container, out _, out _), Is.False);
            }
            finally { if (other != null) other.Close(); if (window != null) window.Close(); }
        }

        [UnityTest]
        public IEnumerator ActivationRestoresRedirectedView()
        {
            var window = ScriptableObject.CreateInstance<UPilotDesktopFocusProbe>();
            var other = ScriptableObject.CreateInstance<UPilotDesktopFocusProbe>();
            double deadline = EditorApplication.timeSinceStartup + 10;
            void Guard() => Assert.That(EditorApplication.timeSinceStartup, Is.LessThan(deadline));
            try
            {
                window.position = new Rect(100, 100, 260, 180);
                other.position = new Rect(400, 100, 260, 180);
                window.ShowUtility(); other.ShowUtility();
                while (window.rootVisualElement.panel == null || other.rootVisualElement.panel == null)
                { Guard(); yield return null; }
                UPilotDesktopFocus.Ensure(other, Guard);
                int redirects = 0;
                UPilotDesktopFocus.AfterForegroundActivationForTesting = target => {
                    Assert.That(target, Is.SameAs(window));
                    Assert.That(UPilotDesktopFocus.HasFocus(window), Is.True);
                    redirects++;
                    other.Focus();
                    Assert.That(UPilotDesktopFocus.HasFocus(window), Is.False);
                };
                UPilotDesktopFocus.Ensure(window, Guard);
                Assert.That(redirects, Is.EqualTo(1));
                Assert.That(UPilotDesktopFocus.HasFocus(window), Is.True);
                Assert.That(UPilotDesktopFocus.HasFocus(other), Is.False);
            }
            finally
            {
                UPilotDesktopFocus.AfterForegroundActivationForTesting = null;
                if (other != null) other.Close();
                if (window != null) window.Close();
            }
        }
#endif

        [UnityTest]
        public IEnumerator ExplicitFocusUsesExactWindowAndHonorsGuardBeforeMutation()
        {
            var window = ScriptableObject.CreateInstance<UPilotDesktopFocusProbe>();
            var other = ScriptableObject.CreateInstance<UPilotDesktopFocusProbe>();
            try
            {
                window.position = new Rect(100, 100, 260, 180);
                other.position = new Rect(400, 100, 260, 180);
                window.ShowUtility(); other.ShowUtility();
                double deadline = EditorApplication.timeSinceStartup + 10;
                while (window.rootVisualElement.panel == null && EditorApplication.timeSinceStartup < deadline)
                    yield return null;
                Assert.That(window.rootVisualElement.panel, Is.Not.Null);
                var before = EditorWindow.focusedWindow;
                var stopped = new InvalidOperationException("original owner rejected");
                Assert.That(Assert.Throws<InvalidOperationException>(() =>
                    UPilotDesktopFocus.Ensure(window, () => throw stopped)), Is.SameAs(stopped));
                Assert.That(EditorWindow.focusedWindow, Is.SameAs(before));
                UPilotDesktopFocus.Ensure(window, () => Assert.That(EditorApplication.timeSinceStartup, Is.LessThan(deadline)));
                Assert.That(UPilotDesktopFocus.HasFocus(window), Is.True);
                Assert.That(UPilotDesktopFocus.HasFocus(other), Is.False);
                int focusEvents = 0;
                window.rootVisualElement.RegisterCallback<UnityEngine.UIElements.FocusInEvent>(_ => focusEvents++);
                UPilotDesktopFocus.Ensure(window, () => { });
                Assert.That(focusEvents, Is.Zero, "Already focused windows require no focus mutation.");
                window.Close();
                Assert.That(UPilotDesktopFocus.HasFocus(window), Is.False);
                Assert.That(Assert.Throws<InvalidOperationException>(() =>
                    UPilotDesktopFocus.Ensure(window, () => { })).Message, Is.EqualTo("UNITY_DESKTOP_FOCUS_TARGET_LOST"));
            }
            finally { if (other != null) other.Close(); if (window != null) window.Close(); }
        }
    }
}
