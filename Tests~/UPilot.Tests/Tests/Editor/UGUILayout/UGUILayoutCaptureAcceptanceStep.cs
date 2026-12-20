// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.UGUILayout;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests.UGUILayout
{
    [FlowStep("test.ugui.capture_canvases", Subtitle = "验收三种 Canvas PNG", Description = "自有PreviewScene、真实Flow授权与FastCapture；校验像素、哈希和释放。")]
    public sealed class UGUILayoutCaptureAcceptanceStep : FlowObjectStepBase
    {
        private Scene scene;
        private RectTransform root;
        private string captureId;
        private int mode;
        private bool previousEnabled, enabledCaptured;
        private Task<byte[]> bytes;
        private LayoutCaptureResult result;
        private Action releaseGuard;
        private readonly List<LayoutCaptureResult> verifiedCaptures = new List<LayoutCaptureResult>();
        private Vector3 sourcePosition;
        private Quaternion sourceRotation;
        private RenderMode[] sourceCanvasModes;
        private bool captureAwaitingFixtureUpdate;
        private long captureDeadlineUtcMs;
        [Serializable] private sealed class CaptureEvidence { public LayoutCaptureResult[] captures; }
        private readonly RenderMode[] modes = { RenderMode.ScreenSpaceOverlay, RenderMode.ScreenSpaceCamera, RenderMode.WorldSpace };
        protected override bool OwnsTransientResource => true;
        protected override string[] AllowedModes => new[] { "edit" };
        protected override string PhasePrefix => "ugui.tests.capture";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("outputDirectory", required: true);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Integer("verifiedCanvasModes").Boolean("resourcesReleased")
            .String("captureEvidenceJson", maxLength: 1048576);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (UGUILayoutRuntime.Busy) throw new InvalidOperationException("Another UGUI task owns resources.");
            releaseGuard = UGUILayoutRuntime.FlowResourceReleaseGuard(context.RunId, context.InstanceId);
            previousEnabled = UGUILayoutRuntime.Enabled; enabledCaptured = true; UGUILayoutRuntime.SetEnabled(true);
            Start(context, phase.DeadlineUtcMs);
        }
        private void Start(FlowStepContext context, long deadline)
        {
            using var authorization = UGUILayoutRuntime.AuthorizeOwnedWork(context.RunId, context.InstanceId);
            captureId = null; captureDeadlineUtcMs = deadline;
            scene = EditorSceneManager.NewPreviewScene();
            var go = new GameObject("Owned UGUI acceptance " + modes[mode], typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            SceneManager.MoveGameObjectToScene(go, scene); root = (RectTransform)go.transform; root.sizeDelta = new Vector2(256, 256);
            var canvas = go.GetComponent<Canvas>(); canvas.renderMode = modes[mode];
            if (modes[mode] == RenderMode.ScreenSpaceCamera)
            {
                var cameraObject = new GameObject("Owned source camera", typeof(Camera)); SceneManager.MoveGameObjectToScene(cameraObject, scene);
                var camera = cameraObject.GetComponent<Camera>(); camera.enabled = false; camera.orthographic = true; camera.transform.position = new Vector3(0, 0, -100); canvas.worldCamera = camera; canvas.planeDistance = 10;
                // Match the native screen-camera plane before freezing the fixture.
                // Rendering otherwise drives this newly created root from z=0 to z=-90.
                root.position = camera.ViewportToWorldPoint(new Vector3(.5f, .5f, canvas.planeDistance));
                root.rotation = camera.transform.rotation;
            }
            var mask = new GameObject("Mask", typeof(RectTransform), typeof(Image), typeof(Mask)); mask.transform.SetParent(root, false);
            ((RectTransform)mask.transform).sizeDelta = new Vector2(180, 180); mask.GetComponent<Image>().color = Color.white;
            var graphic = new GameObject("Opaque graphic", typeof(RectTransform), typeof(Image)); graphic.transform.SetParent(mask.transform, false);
            ((RectTransform)graphic.transform).sizeDelta = new Vector2(220, 140); graphic.GetComponent<Image>().color = new Color(.1f, .5f, .9f, 1);
            var nested = new GameObject("Nested canvas", typeof(RectTransform), typeof(Canvas)); nested.transform.SetParent(root, false); ((RectTransform)nested.transform).sizeDelta = new Vector2(128, 40);
            var labelObject = new GameObject("Font", typeof(RectTransform), typeof(Text)); labelObject.transform.SetParent(nested.transform, false); ((RectTransform)labelObject.transform).sizeDelta = new Vector2(128, 40);
            var label = labelObject.GetComponent<Text>(); label.text = "UPilot"; label.fontSize = 20; label.alignment = TextAnchor.MiddleCenter;
#if UNITY_2022_2_OR_NEWER
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
#else
            label.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
#endif
            // Construction and capture use separate committed callbacks. Camera-plane
            // placement above is explicit; this tick is not relied on to establish it.
            captureAwaitingFixtureUpdate = true;
        }
        private void CaptureSettledFixture(FlowStepContext context)
        {
            using var authorization = UGUILayoutRuntime.AuthorizeOwnedWork(context.RunId, context.InstanceId);
            root.ForceUpdateRectTransforms();
            var settledRect = root.rect;
            if (settledRect.width <= 0 || settledRect.height <= 0) throw new InvalidDataException("Owned Canvas did not establish a positive source rectangle.");
            captureId = Guid.NewGuid().ToString("D");
            sourcePosition = root.localPosition; sourceRotation = root.localRotation;
            sourceCanvasModes = root.GetComponentsInChildren<Canvas>(true).Select(value => value.renderMode).ToArray();
            UGUILayoutRuntime.StartCapture(new LayoutRequest { requestId = captureId, targets = new[] { UGUILayoutIdentity.Id(root) }, parameters = new LayoutParameters {
                    pixelWidth = 256, pixelHeight = 256, outputPath = Path.Combine(context.Arguments.String("outputDirectory"), modes[mode] + "-" + captureId + ".png") } }, captureDeadlineUtcMs);
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (captureAwaitingFixtureUpdate) { captureAwaitingFixtureUpdate = false; CaptureSettledFixture(context); return; }
            if (bytes == null)
            {
                result = UGUILayoutRuntime.CaptureStatus(captureId); if (result.status == "running") return;
                if (result.status != "completed" || result.cleanup != "verified" || result.paths.Length != 1 || result.sha256.Length != 1) throw new InvalidOperationException("Canvas capture incomplete: " + JsonUtility.ToJson(result));
                try { VerifyGeometry(); }
                catch (Exception error) { throw new InvalidDataException("Capture geometry verification failed: " + JsonUtility.ToJson(result), error); }
                bytes = Task.Run(() => File.ReadAllBytes(result.paths[0])); return;
            }
            if (!bytes.IsCompleted) return;
            if (bytes.IsFaulted || bytes.IsCanceled) throw new IOException("Capture PNG read failed.", bytes.Exception);
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                if (!ImageConversion.LoadImage(texture, bytes.Result) || texture.width != 256 || texture.height != 256) throw new InvalidDataException("PNG dimensions mismatch.");
                var pixels = texture.GetPixels32(); if (!pixels.Any(p => p.a > 200) || !pixels.Any(p => p.a < 10)) throw new InvalidDataException("PNG must contain UI color and transparent background.");
                using (var hash = System.Security.Cryptography.SHA256.Create()) if (BitConverter.ToString(hash.ComputeHash(bytes.Result)).Replace("-", "").ToLowerInvariant() != result.sha256[0]) throw new InvalidDataException("PNG hash mismatch.");
                if (!root || root.gameObject.scene != scene) throw new InvalidOperationException("Source ownership changed.");
            }
            finally { releaseGuard(); Object.DestroyImmediate(texture); }
            verifiedCaptures.Add(result);
            releaseGuard(); EditorSceneManager.ClosePreviewScene(scene); scene = default; root = null; bytes = null; mode++;
            if (mode < modes.Length) Start(context, phase.DeadlineUtcMs);
            else { context.PublishOutput("verifiedCanvasModes", mode); context.PublishOutput("resourcesReleased", true);
                context.PublishOutput("captureEvidenceJson", JsonUtility.ToJson(new CaptureEvidence { captures = verifiedCaptures.ToArray() })); Succeed(); }
        }
        private void VerifyGeometry()
        {
            if (result.geometryTruncated || !result.sourceGeometryAfterObserved || result.geometry.Length != 5 || result.geometryNodeCount != 5)
                throw new InvalidDataException("Incomplete fixture geometry evidence: " + JsonUtility.ToJson(result));
            if (result.geometry.Count(value => value.hasCanvas) != 2 || result.geometry.Count(value => value.hasMask) != 1 || result.geometry.Count(value => value.hasText) != 1)
                throw new InvalidDataException("Mask, Text or nested Canvas geometry is missing.");
            RequireRect(result.sourceRootRect, result.cloneRootRect, "Root local rectangle");
            foreach (var node in result.geometry)
            {
                RequireRect(node.sourceBounds, node.cloneBounds, "Clone root-space geometry " + node.path);
                RequireRect(node.sourceBounds, node.sourceBoundsAfter, "Source geometry changed " + node.path);
                if (Vector3.Distance(node.sourceLocalScale, node.sourceLocalScaleAfter) > .01f ||
                    node.path != "" && Vector3.Distance(node.sourceLocalScale, node.cloneLocalScale) > .01f)
                    throw new InvalidDataException("Source or child clone scale changed: " + JsonUtility.ToJson(node));
            }
            if (Vector3.Distance(root.localPosition, sourcePosition) > .01f)
                throw new InvalidDataException("Source root position changed: " + sourcePosition + " -> " + root.localPosition);
            if (Quaternion.Angle(root.localRotation, sourceRotation) > .01f)
                throw new InvalidDataException("Source root rotation changed: " + sourceRotation + " -> " + root.localRotation);
            var observedCanvasModes = root.GetComponentsInChildren<Canvas>(true).Select(value => value.renderMode).ToArray();
            if (!observedCanvasModes.SequenceEqual(sourceCanvasModes))
                throw new InvalidDataException("Source Canvas modes changed: " + string.Join(",", sourceCanvasModes) + " -> " + string.Join(",", observedCanvasModes));
            var label = root.GetComponentInChildren<Text>(true); var mask = root.GetComponentInChildren<Mask>(true);
            if (label.text != "UPilot" || label.fontSize != 20 || label.alignment != TextAnchor.MiddleCenter || !mask.showMaskGraphic ||
                mask.GetComponent<Image>().color != Color.white || root.Find("Mask/Opaque graphic").GetComponent<Image>().color != new Color(.1f, .5f, .9f, 1))
                throw new InvalidDataException("Capture changed source Mask, Text or Image properties.");
            var expectedFrame = UGUILayoutGeometry.Union(result.geometry.Select(value => value.cloneBounds));
            RequireRect(expectedFrame, result.frameBounds, "Frame must cover the normalized clone hierarchy");
        }
        private static void RequireRect(Rect expected, Rect actual, string label)
        {
            if (Mathf.Abs(expected.x - actual.x) > .01f || Mathf.Abs(expected.y - actual.y) > .01f ||
                Mathf.Abs(expected.width - actual.width) > .01f || Mathf.Abs(expected.height - actual.height) > .01f)
                throw new InvalidDataException(label + ": expected " + expected + ", actual " + actual);
        }
        public override void Cancel(FlowStepContext context) { if (captureId != null) UGUILayoutRuntime.CancelCapture(captureId); base.Cancel(context); }
        public override string Cleanup(FlowStepContext context)
        { if (captureId != null && UGUILayoutRuntime.CancelCapture(captureId).status == "running") return ResultJson("Running"); return base.Cleanup(context); }
        protected override void Release(FlowCommittedPhase phase)
        {
            bool verified = captureId == null || UGUILayoutRuntime.CaptureStatus(captureId).cleanup == "verified";
            if (scene.IsValid()) { releaseGuard(); EditorSceneManager.ClosePreviewScene(scene); }
            if (enabledCaptured) UGUILayoutRuntime.SetEnabled(previousEnabled);
            if (!verified || bytes != null && !bytes.IsCompleted) throw new InvalidOperationException("Owned capture or file observation remains unverified.");
        }
    }
}
