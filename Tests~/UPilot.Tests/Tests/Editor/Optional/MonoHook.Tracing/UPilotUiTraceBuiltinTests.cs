// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Tests;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotUiTraceBuiltinTests
    {
        private readonly List<string> sessions = new List<string>();
        private readonly UPilotMonoHookController controller = new UPilotMonoHookController();
        private string settings;
        private bool ownsFixture;
        private double deadline;
        private GameObject Root => UPilotUiTraceAcceptanceFixture.Root;

        [Serializable] private sealed class MatrixRow
        {
            public string property, callState, reason;
            public int managedEvents, sampledEvents, retainedHandles;
        }
        [Serializable] private sealed class Matrix
        {
            public string unityVersion, uguiAssembly;
            public List<MatrixRow> rows = new List<MatrixRow>();
        }

        [SetUp] public void SetUp()
        {
            ownsFixture = false; settings = null;
            Assert.That(UPilotUiTraceAcceptanceFixture.Root, Is.Null, "Do not replace a live MCP acceptance fixture.");
            Assert.That(controller.GetUiDiagnostics().Any(d => d.state == "capturing" || d.state == "installing"), Is.False);
            deadline = EditorApplication.timeSinceStartup + 45;
            settings = EditorJsonUtility.ToJson(UPilotTracerSettings.instance);
            UPilotTracerSettings.instance.masterEnabled = true;
            UPilotTracerSettings.instance.maxEventsPerSecond = 10000;
            UPilotTracerSettings.instance.enableIngressBudget = false;
            UPilotTracerSettings.instance.enablePerObjectRateLimit = false;
            UPilotTracerSettings.instance.stackTraceCaptureMode = UPilotStackTraceCaptureMode.AllEnabledPoints;
            UPilotUiTraceAcceptanceFixture.Create(); ownsFixture = true;
        }

        [TearDown] public void TearDown()
        {
            try
            {
                foreach (string id in sessions)
                    try { Assert.That(controller.StopUiDiagnostic(id).retainedHandleCount, Is.Zero, id); }
                    catch (Exception error) { Debug.LogException(error); }
                sessions.Clear();
                if (ownsFixture)
                    try { UPilotUiTraceAcceptanceFixture.Cleanup(); }
                    catch (Exception error) { Debug.LogException(error); }
            }
            finally
            {
                if (settings != null) { EditorJsonUtility.FromJsonOverwrite(settings, UPilotTracerSettings.instance); UPilotTraceRuntime.RefreshSettingsSnapshot(); }
            }
        }

        private UPilotUiTraceSnapshot Start(string property, bool calls = false, GameObject target = null)
        {
            var result = controller.StartUiDiagnostic(new UPilotUiTraceRequest { requestId = Guid.NewGuid().ToString("N"),
                targetInstanceIds = new[] { UPilotEntityIds.ToWireId(target == null ? Root : target) }, propertyNames = new[] { property },
                captureCalls = calls, sampleDeltas = true, durationSeconds = Math.Max(1, Math.Min(30, deadline - EditorApplication.timeSinceStartup)), captureStackTrace = calls });
            sessions.Add(result.diagnosticSessionId);
            Assert.That(result.state, Is.EqualTo("capturing"), result.reason); return result;
        }
        private List<UPilotMonoHookEvent> Events(string id) => controller.ExportUiDiagnostic(id).events;
        private IEnumerator ObserveDelta(string id)
        {
            while (!Events(id).Any(e => e.observationSource == "sampled_delta") && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(Events(id).Any(e => e.observationSource == "sampled_delta"), Is.True, "No delta observed before the original test deadline.");
        }

        [UnityTest] public IEnumerator BuiltinEntrancesReportActualCallsOrExplicitUnsupportedAndSampledChanges()
        {
            var matrix = new Matrix { unityVersion = Application.unityVersion,
                uguiAssembly = UPilotUiTraceAcceptanceFixture.OptionalType("UnityEngine.UI.Image")?.Assembly.FullName ?? "unavailable" };
            var groups = new[] { "RectTransform", "CanvasGroup", "Image", "Graphic", "LayoutElement" };
            var properties = UPilotUiTraceCatalog.Describe().Where(c => groups.Contains(c.propertyName.Split('.')[0])).ToArray();
            Assert.That(properties.Length, Is.EqualTo(matrix.uguiAssembly == "unavailable" ? 13 : 24));
            foreach (var capability in properties)
            {
                Assert.That(EditorApplication.timeSinceStartup, Is.LessThan(deadline));
                var descriptor = UPilotUiTraceCatalog.Get(capability.propertyName);
                var component = Root.GetComponent(descriptor.ComponentType);
                Assert.That(component, Is.Not.Null, capability.propertyName);
                string before = UPilotUiTraceProperty.Encode(descriptor.Read(component));
                var diagnostic = Start(capability.propertyName, true);
                Change(descriptor, component);
                string after = UPilotUiTraceProperty.Encode(descriptor.Read(component));
                Assert.That(after, Is.Not.EqualTo(before), capability.propertyName + " must actually change the observed value.");
                yield return ObserveDelta(diagnostic.diagnosticSessionId);
                var events = Events(diagnostic.diagnosticSessionId);
                var coverage = controller.GetUiDiagnostic(diagnostic.diagnosticSessionId).coverage.Single();
                int calls = events.Count(e => e.observationSource == "managed_call");
                Assert.That(coverage.callState, Is.EqualTo(capability.managedCallSupported ? "installed" : "unsupported"), capability.propertyName + ": " + coverage.reason);
                Assert.That(calls, Is.EqualTo(capability.managedCallSupported ? 1 : 0), capability.propertyName);
                if (!capability.managedCallSupported) Assert.That(coverage.reason, Is.Not.Empty);
                Assert.That(events.Where(e => e.observationSource == "sampled_delta").All(e => string.IsNullOrEmpty(e.stackTrace) && e.causality == "unknown"), Is.True);
                var stopped = controller.StopUiDiagnostic(diagnostic.diagnosticSessionId);
                Assert.That(stopped.retainedHandleCount, Is.Zero);
                matrix.rows.Add(new MatrixRow { property = capability.propertyName, callState = coverage.callState, reason = coverage.reason,
                    managedEvents = calls, sampledEvents = events.Count(e => e.observationSource == "sampled_delta"), retainedHandles = stopped.retainedHandleCount });
            }
            Debug.Log("UPILOT_UI_BUILTIN_MATRIX " + JsonUtility.ToJson(matrix));
        }

        private static void Change(UPilotUiTraceProperty descriptor, Component component)
        {
            if (descriptor.Name == "RectTransform.SetSizeWithCurrentAnchors")
            { descriptor.Method.Invoke(component, new object[] { RectTransform.Axis.Horizontal, ((RectTransform)component).rect.width + 13 }); return; }
            if (descriptor.Name == "RectTransform.SetInsetAndSizeFromParentEdge")
            { descriptor.Method.Invoke(component, new object[] { RectTransform.Edge.Left, 19f, ((RectTransform)component).rect.width + 17 }); return; }
            var property = descriptor.ComponentType.GetProperty(descriptor.Name.Substring(descriptor.Name.IndexOf('.') + 1));
            object previous = property.GetValue(component), next;
            if (previous is bool flag) next = !flag;
            else if (previous is float number) next = number == .25f ? .75f : .25f;
            else if (previous is Vector2 pair) next = pair + new Vector2(.13f, .17f);
            else if (previous is Vector3 vector) next = vector + new Vector3(13, 17, 0);
            else if (previous is Color color) next = new Color(color.r * .5f, .31f, .47f, .73f);
            else next = UPilotUiTraceAcceptanceFixture.SecondSprite;
            property.SetValue(component, next);
        }

        [UnityTest] public IEnumerator SerializedAndAnimationDriversProduceOnlyObservedDeltas()
        {
            var diagnostic = Start("CanvasGroup.alpha");
            using (var serialized = new SerializedObject(Root.GetComponent<CanvasGroup>()))
            {
                var alpha = serialized.FindProperty("m_Alpha"); Assert.That(alpha, Is.Not.Null);
                alpha.floatValue = .2f; Assert.That(serialized.ApplyModifiedPropertiesWithoutUndo(), Is.True);
            }
            yield return ObserveDelta(diagnostic.diagnosticSessionId);
            Assert.That(Events(diagnostic.diagnosticSessionId).All(e => e.observationSource == "sampled_delta" && string.IsNullOrEmpty(e.stackTrace)), Is.True);
            controller.StopUiDiagnostic(diagnostic.diagnosticSessionId);
            diagnostic = Start("CanvasGroup.alpha");
            var clip = new AnimationClip { legacy = true };
            try
            {
                clip.SetCurve("", typeof(CanvasGroup), "m_Alpha", AnimationCurve.Constant(0, 1, .8f));
                clip.SampleAnimation(Root, .5f);
                Assert.That(Root.GetComponent<CanvasGroup>().alpha, Is.EqualTo(.8f).Within(.001f));
                yield return ObserveDelta(diagnostic.diagnosticSessionId);
                Assert.That(Events(diagnostic.diagnosticSessionId).All(e => e.observationSource == "sampled_delta" && string.IsNullOrEmpty(e.stackTrace) && e.causality == "unknown"), Is.True);
            }
            finally { Object.DestroyImmediate(clip); }
        }

        [UnityTest] public IEnumerator SameFrameRoundTripCanBeAbsentFromSampledEvidence()
        {
            var diagnostic = Start("CanvasGroup.alpha"); var group = Root.GetComponent<CanvasGroup>(); float initial = group.alpha;
            group.alpha = .2f; group.alpha = initial;
            double observeUntil = Math.Min(deadline, EditorApplication.timeSinceStartup + .25);
            while (EditorApplication.timeSinceStartup < observeUntil) yield return null;
            Assert.That(Events(diagnostic.diagnosticSessionId), Is.Empty, "Sampling must not invent unseen intermediate values.");
            Assert.That(group.alpha, Is.EqualTo(initial));
        }

        [UnityTest] public IEnumerator ExplicitLayoutGroupDriverProducesObservedRectDelta()
        {
            var layoutType = UPilotUiTraceAcceptanceFixture.OptionalType("UnityEngine.UI.HorizontalLayoutGroup");
            var elementType = UPilotUiTraceAcceptanceFixture.OptionalType("UnityEngine.UI.LayoutElement");
            if (layoutType == null || elementType == null) Assert.Ignore("UGUI is not compiled in this configuration.");
            var child = new GameObject("Owned layout child", typeof(RectTransform)); child.transform.SetParent(Root.transform, false);
            var rect = (RectTransform)child.transform; rect.sizeDelta = new Vector2(31, 31);
            var element = child.AddComponent(elementType); elementType.GetProperty("preferredWidth").SetValue(element, 80f);
            var layout = Root.AddComponent(layoutType);
            layoutType.GetProperty("childControlWidth").SetValue(layout, true);
            layoutType.GetProperty("childForceExpandWidth").SetValue(layout, false);
            var diagnostic = Start("RectTransform.sizeDelta", false, child);
            layoutType.GetMethod("CalculateLayoutInputHorizontal").Invoke(layout, null);
            layoutType.GetMethod("SetLayoutHorizontal").Invoke(layout, null);
            Assert.That(rect.sizeDelta.x, Is.Not.EqualTo(31));
            yield return ObserveDelta(diagnostic.diagnosticSessionId);
            Assert.That(Events(diagnostic.diagnosticSessionId).All(e => e.observationSource == "sampled_delta" && string.IsNullOrEmpty(e.stackTrace) && e.causality == "unknown"), Is.True);
        }

        [UnityTest] public IEnumerator SavedSceneIdentityIsRetainedAfterTargetDestruction()
        {
            string folder = "Assets/__UiTraceIdentity_" + Guid.NewGuid().ToString("N"), scenePath = folder + "/fixture.unity";
            var original = SceneManager.GetActiveScene(); Scene owned = default;
            try
            {
                AssetDatabase.CreateFolder("Assets", System.IO.Path.GetFileName(folder));
                Assert.That(AssetDatabase.CopyAsset("Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/AssetProbeEmpty.unity", scenePath), Is.True);
                owned = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
                var target = new GameObject("Saved target", typeof(RectTransform), typeof(CanvasGroup)); SceneManager.MoveGameObjectToScene(target, owned);
                Assert.That(EditorSceneManager.SaveScene(owned), Is.True);
                while (EditorApplication.isUpdating && EditorApplication.timeSinceStartup < deadline) yield return null;
                var component = target.GetComponent<CanvasGroup>(); string identity = GlobalObjectId.GetGlobalObjectIdSlow(component).ToString();
                var diagnostic = Start("CanvasGroup.alpha", false, target);
                Object.DestroyImmediate(target); yield return ObserveDelta(diagnostic.diagnosticSessionId);
                var evidence = Events(diagnostic.diagnosticSessionId).Single();
                Assert.That(evidence.targetGlobalObjectId, Is.EqualTo(identity)); Assert.That(evidence.eventSource, Is.EqualTo("EditMode"));
                Assert.That(evidence.scenePath, Is.EqualTo(scenePath)); Assert.That(evidence.afterKnown, Is.False);
                Assert.That(controller.StopUiDiagnostic(diagnostic.diagnosticSessionId).retainedHandleCount, Is.Zero);
            }
            finally
            {
                if (owned.IsValid() && owned.isLoaded) EditorSceneManager.CloseScene(owned, true);
                if (original.IsValid() && original.isLoaded) SceneManager.SetActiveScene(original);
                if (AssetDatabase.IsValidFolder(folder)) AssetDatabase.DeleteAsset(folder);
            }
        }
    }
}
