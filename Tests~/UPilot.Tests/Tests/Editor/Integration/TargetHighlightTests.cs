using System;
using System.Collections;
using System.IO;
using CodingRiver.UPilot.Highlighting;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    public sealed class TargetHighlightTests
    {
        private sealed class Host : EditorWindow { }
        private Func<bool> enabled;
        private Func<int> duration;

        [SetUp]
        public void SetUp()
        {
            enabled = TargetHighlighter.ReadEnabled;
            duration = TargetHighlighter.ReadDuration;
            TargetHighlighter.ReadEnabled = () => true;
            TargetHighlighter.ReadDuration = () => 300;
        }

        [TearDown]
        public void Restore()
        {
            TargetHighlighter.ReadEnabled = enabled;
            TargetHighlighter.ReadDuration = duration;
        }

        [Test]
        public void DisabledAndMissingHostFinishImmediately()
        {
            var target = HighlightTarget.EditorElement(null, null, "点击");
            TargetHighlighter.ReadEnabled = () => false;
            using var disabled = TargetHighlighter.Show(target);
            Assert.That(disabled.SkipReason, Is.EqualTo(HighlightSkipReason.Disabled));
            TargetHighlighter.ReadEnabled = () => true;
            using var missing = TargetHighlighter.Show(target);
            Assert.That(missing.Status, Is.EqualTo(HighlightStatus.Skipped));
            Assert.That(missing.PaintedTargetCount, Is.Zero);
            Assert.Throws<ArgumentException>(() => TargetHighlighter.Show());
        }

        [UnityTest]
        public IEnumerator MovingTargetAndLegacyDelayedClearRetainTheirOwners()
        {
            if (Application.isBatchMode) Assert.Ignore("Requires visible editor windows.");
            var window = ScriptableObject.CreateInstance<Host>();
            var legacy = new Flow.HighlightOverlayRenderer();
            var deadline = EditorApplication.timeSinceStartup + 6;
            try
            {
                var main = EditorGUIUtility.GetMainWindowPosition();
                window.position = new Rect(main.center.x - 140, main.center.y - 60, 280, 120);
                window.ShowUtility();
                var root = window.rootVisualElement;
                while ((root.panel == null || !(root.worldBound.width > 0)) && EditorApplication.timeSinceStartup < deadline)
                    yield return null;
                var rect = new Rect(20, 20, 60, 30);
                legacy.Attach(window);
                legacy.HighlightRect(rect, "old");
                legacy.ClearAfterDelay(20);
                legacy.HighlightRect(rect, "new");
                var legacyMarker = root[root.childCount - 1][0];
                TargetHighlighter.ReadDuration = () => 5000;
                using var handle = TargetHighlighter.Show(HighlightTarget.WindowRect(window, () => rect, "moving"));
                var layer = root.parent;
                var marker = layer[layer.childCount - 1];
                while (!handle.IsFinished && handle.PaintedTargetCount == 0 && EditorApplication.timeSinceStartup < deadline)
                    yield return null;
                Assert.That(handle.PaintedTargetCount, Is.EqualTo(1));
                rect.x += 90;
                var expected = root.LocalToWorld(rect.center);
                while (!marker.worldBound.Contains(expected) && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(marker.worldBound.Contains(expected), Is.True);
                Assert.That(legacyMarker.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                rect = Rect.zero;
                while (!handle.IsFinished && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(marker.panel, Is.Null);
            }
            finally { legacy.Detach(); window.Close(); }
        }

        [UnityTest]
        public IEnumerator VisibleGroupPaintsBeforeHoldAndDoesNotInterceptInput()
        {
            if (Application.isBatchMode) Assert.Ignore("Requires visible editor windows.");
            var window = ScriptableObject.CreateInstance<Host>();
            var deadline = EditorApplication.timeSinceStartup + 8;
            try
            {
                var button = new Button { text = "保存" };
                window.titleContent = new GUIContent("UPilot 高亮验收");
                window.rootVisualElement.Add(button);
                var main = EditorGUIUtility.GetMainWindowPosition();
                window.position = new Rect(main.center.x - 150, main.center.y - 60, 300, 120);
                window.ShowUtility();
                while ((button.panel == null || !(button.worldBound.width > 0)) && EditorApplication.timeSinceStartup < deadline)
                    yield return null;
                int children = window.rootVisualElement.childCount;
                var hit = button.panel.Pick(button.worldBound.center);
                var target = HighlightTarget.EditorElement(window, button, "点击");
                TargetHighlighter.ReadDuration = () => 1200;
                double requested = EditorApplication.timeSinceStartup;
                using var group = TargetHighlighter.Show(target, HighlightTarget.WindowRect(window, new Rect(30, 55, 120, 28), "目标"));
                using var other = TargetHighlighter.Show(target);
                other.Dispose();
                Assert.That(other.Status, Is.EqualTo(HighlightStatus.Cancelled));
                while (!group.IsFinished && group.PaintedTargetCount < 2 && EditorApplication.timeSinceStartup < deadline)
                    yield return null;
                Assert.That(group.PaintedTargetCount, Is.EqualTo(2));
                Assert.That(button.panel.Pick(button.worldBound.center), Is.SameAs(hit));
                Assert.That(window.rootVisualElement.childCount, Is.EqualTo(children));
#if UNITY_EDITOR_WIN
                yield return null;
                var captureTask = FastCapture.CaptureAndSaveAsync(new FastCaptureRequest
                {
                    OutputDirectory = "Logs/upilot/Reports/Acceptance/TargetHighlight",
                    ExecutionConstraints = new FastCaptureExecutionConstraints {
                        DeadlineUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                            + (long)Math.Max(0, (deadline - EditorApplication.timeSinceStartup) * 1000) },
                    Targets = new[] { new FastCaptureTarget { Kind = "editorWindow",
                        InstanceId = UPilotEntityIds.ToWireId(window).ToString() } }
                }, out _);
                while (!captureTask.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(captureTask.IsCompleted, Is.True, "Original capture deadline expired.");
                var capture = captureTask.GetAwaiter().GetResult();
                Assert.That(capture.Code, Is.EqualTo(FastCaptureResultCode.Success), capture.Message);
                Assert.That(capture.Files[0].Provenance.PixelSourceVerified, Is.True);
#endif
                while (!group.IsFinished && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(EditorApplication.timeSinceStartup - requested, Is.GreaterThanOrEqualTo(1.2));
                Assert.That(group.Status, Is.EqualTo(HighlightStatus.Completed));
            }
            finally { window.Close(); }
        }
    }
}
