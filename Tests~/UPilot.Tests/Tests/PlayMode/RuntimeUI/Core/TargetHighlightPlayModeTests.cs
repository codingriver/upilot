#if UNITY_EDITOR
using System;
using System.Collections;
using System.IO;
using CodingRiver.UPilot.Acceptance;
using CodingRiver.UPilot.Highlighting;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Tests
{
    public sealed class TargetHighlightPlayModeTests
    {
        [UnityTest]
        public IEnumerator VisibleControlsPaintInGameView()
        {
            if (Application.isBatchMode) Assert.Ignore("Requires a visible Game View.");
            var previousWindow = EditorWindow.focusedWindow;
            var gameView = EditorWindow.GetWindow(typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView"));
            var enabled = TargetHighlighter.ReadEnabled;
            var duration = TargetHighlighter.ReadDuration;
            var background = new GameObject("Target highlight test camera");
            try
            {
                var camera = background.AddComponent<Camera>();
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = new Color(.10f, .10f, .10f);
                camera.cullingMask = 0;
                TargetHighlighter.ReadEnabled = () => true;
                TargetHighlighter.ReadDuration = () => 1500;
                gameView.Focus();
                foreach (var backend in new[] { "uitoolkit", "ugui", "tmp" })
                {
                    if (backend != "uitoolkit" && !UPilotRuntimeUiFixtureOwner.Factories.ContainsKey(backend))
                    {
                        TestContext.WriteLine("Optional backend unavailable: " + backend);
                        continue;
                    }
                    var owner = backend == "uitoolkit" ? UPilotRuntimeUiFixtureOwner.CreateToolkit("highlight", true)
                        : UPilotRuntimeUiFixtureOwner.Factories[backend]("highlight");
                    try
                    {
                        yield return null;
                        yield return null;
                        var document = owner.GetComponent<UIDocument>();
                        var target = document ? HighlightTarget.RuntimeElement(document, document.rootVisualElement.Q("input"), backend)
                            : HighlightTarget.CanvasControl((RectTransform)owner.transform.Find("input"), backend);
                        using var handle = TargetHighlighter.Show(target);
                        var deadline = EditorApplication.timeSinceStartup + 4;
                        while (!handle.IsFinished && handle.PaintedTargetCount == 0 && EditorApplication.timeSinceStartup < deadline)
                            yield return null;
                        Assert.That(handle.PaintedTargetCount, Is.EqualTo(1), backend + " " + handle.SkipReason);
#if UNITY_EDITOR_WIN
                        yield return null;
                        var captureTask = FastCapture.CaptureAndSaveAsync(new FastCaptureRequest
                        {
                            OutputDirectory = "Logs/upilot/Reports/Acceptance/TargetHighlight",
                            ExecutionConstraints = new FastCaptureExecutionConstraints {
                                DeadlineUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                                    + (long)Math.Max(0, (deadline - EditorApplication.timeSinceStartup) * 1000) },
                            Targets = new[] { new FastCaptureTarget { Kind = "editorWindow",
                                InstanceId = UPilotEntityIds.ToWireId(gameView).ToString() } }
                        }, out _);
                        while (!captureTask.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
                        Assert.That(captureTask.IsCompleted, Is.True, "Original capture deadline expired.");
                        var capture = captureTask.GetAwaiter().GetResult();
                        Assert.That(capture.Code, Is.EqualTo(FastCaptureResultCode.Success), capture.Message);
                        Assert.That(capture.Files[0].Provenance.PixelSourceVerified, Is.True);
#endif
                        Assert.That(owner.SaveClicks, Is.Zero);
                    }
                    finally { UnityEngine.Object.Destroy(owner.gameObject); }
                    yield return null;
                }
            }
            finally
            {
                UnityEngine.Object.Destroy(background);
                TargetHighlighter.ReadEnabled = enabled;
                TargetHighlighter.ReadDuration = duration;
                if (previousWindow) previousWindow.Focus();
            }
        }
    }
}
#endif
