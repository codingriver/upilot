// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.UGUILayout
{
    public static partial class UGUILayoutRuntime
    {
        private sealed class CaptureWork
        {
            internal string Fingerprint;
            internal LayoutCaptureResult Result;
            internal CancellationTokenSource Cancellation;
            internal Action Guard;
            internal Action ReleaseGuard;
            internal PackageOperationFailures Failures;
            internal long Deadline;
        }
        private static readonly Dictionary<string, CaptureWork> Captures = new Dictionary<string, CaptureWork>();
        private static CaptureWork activeCapture;
        [Serializable] private sealed class CaptureReceipt { public string fingerprint; public LayoutCaptureResult result; }
        private static string CaptureReceiptKey(string id) => "UPilot.UGUILayout.Capture." + id;
        private static bool CaptureBusy => activeCapture != null;
        public static LayoutCaptureResult CaptureStatus(string id)
        {
            RequireMain(); if (Captures.TryGetValue(id ?? "", out var work)) return Clone(work.Result);
            string json = SessionState.GetString(CaptureReceiptKey(id ?? ""), "");
            if (json == "") return new LayoutCaptureResult { requestId = id, status = "unknown", cleanup = "unverified" };
            var result = JsonUtility.FromJson<CaptureReceipt>(json).result;
            if (result.status == "running") { result.status = "interrupted"; result.cleanup = "unverified"; result.worker = "interrupted"; result.nativeCleanup = result.sceneCleanup = "unverified"; result.terminal = true; }
            return result;
        }
        private static void RestoreCaptureReceipt()
        {
            string id = SessionState.GetString("UPilot.UGUILayout.ActiveCapture", ""); if (id == "") return;
            var result = CaptureStatus(id); result.cleanup = "unverified";
            string retained = SessionState.GetString(CaptureReceiptKey(id), "");
            string fingerprint = retained == "" ? null : JsonUtility.FromJson<CaptureReceipt>(retained).fingerprint;
            activeCapture = new CaptureWork { Result = result, Fingerprint = fingerprint }; Captures[id] = activeCapture;
        }
        public static LayoutCaptureResult StartCapture(LayoutRequest request, long parentDeadlineUtcMs = 0)
        {
            RequireMain(); if (request == null || !Guid.TryParse(request.requestId, out _)) throw new ArgumentException("UGUI_CAPTURE_ID_REQUIRED");
            string fingerprint = Hash(JsonUtility.ToJson(request));
            if (Captures.TryGetValue(request.requestId, out var previous)) { if (fingerprint != previous.Fingerprint) throw new InvalidOperationException("UGUI_REQUEST_ID_CONFLICT"); return Clone(previous.Result); }
            string retained = SessionState.GetString(CaptureReceiptKey(request.requestId), "");
            if (retained != "")
            {
                var receipt = JsonUtility.FromJson<CaptureReceipt>(retained); if (receipt.fingerprint != fingerprint) throw new InvalidOperationException("UGUI_REQUEST_ID_CONFLICT");
                if (receipt.result.status == "running") { receipt.result.status = "interrupted"; receipt.result.cleanup = "unverified"; receipt.result.worker = "interrupted"; receipt.result.nativeCleanup = receipt.result.sceneCleanup = "unverified"; receipt.result.terminal = true; }
                return receipt.result;
            }
            Admit(); if (Captures.Count >= 32) throw new InvalidOperationException("UGUI_CAPTURE_HISTORY_LIMIT");
            if (request.targets == null || request.targets.Length != 1) throw new ArgumentException("UGUI_CAPTURE_ROOT_REQUIRED");
            ValidateParameters(request.parameters ?? new LayoutParameters());
            var root = UGUILayoutIdentity.Rect(request.targets[0]); var p = Clone(request.parameters ?? new LayoutParameters());
            ValidateParameters(p);
            if (string.IsNullOrWhiteSpace(p.outputPath) && DefaultCaptureDirectory != null) p.outputPath = System.IO.Path.Combine(DefaultCaptureDirectory(), request.requestId + ".png");
            if (p.pixelWidth < 16 || p.pixelHeight < 16 || p.pixelWidth > 4096 || p.pixelHeight > 4096 || string.IsNullOrWhiteSpace(p.outputPath)) throw new ArgumentException("UGUI_CAPTURE_PARAMETERS_INVALID");
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), deadline = now + 30000;
            if (parentDeadlineUtcMs > 0) deadline = Math.Min(deadline, parentDeadlineUtcMs);
            if (deadline <= now) throw new TimeoutException("UGUI_CAPTURE_PARENT_DEADLINE_EXPIRED");
            var work = new CaptureWork { Fingerprint = fingerprint, Result = new LayoutCaptureResult { requestId = request.requestId, pixelWidth = p.pixelWidth, pixelHeight = p.pixelHeight }, Guard = authorizedOwner ?? CaptureOwnerGuard?.Invoke(), Deadline = deadline, Cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(deadline - now)) };
            work.Failures = authorizedFailures;
            var localLifetime = CaptureOwnerGuard?.Invoke();
            work.ReleaseGuard = authorizedRelease ?? (() => { localLifetime?.Invoke(); if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= deadline) throw new TimeoutException("UGUI_CAPTURE_RELEASE_DEADLINE_EXPIRED"); });
            Captures.Add(request.requestId, work); activeCapture = work;
            SessionState.SetString("UPilot.UGUILayout.ActiveCapture", request.requestId);
            PersistCapture(work);
            _ = RunCapture(work, root, Clone(p)); return Clone(work.Result);
        }
        public static LayoutCaptureResult CancelCapture(string id)
        {
            RequireMain(); if (Captures.TryGetValue(id ?? "", out var work) && work.Result.status == "running") work.Cancellation.Cancel(); return CaptureStatus(id);
        }
        private static void CancelOwnedCapture() { if (activeCapture?.Result.status == "running") activeCapture.Cancellation?.Cancel(); }
        private static async Task RunCapture(CaptureWork work, RectTransform source, LayoutParameters p)
        {
            Scene scene = default; bool ownScene = false, nativeIssued = false; string terminalStatus = "failed";
            RectTransform[] evidenceNodes = Array.Empty<RectTransform>();
            try
            {
                work.Result.sourceRootRect = source.rect; work.Result.sourceRootLocalScale = source.localScale; work.Result.sourceRootWorldScale = source.lossyScale;
                var sourceNodes = source.GetComponentsInChildren<RectTransform>(true);
                work.Result.geometryNodeCount = sourceNodes.Length; work.Result.geometryTruncated = sourceNodes.Length > 64;
                evidenceNodes = sourceNodes.Take(64).ToArray();
                work.Result.geometry = evidenceNodes.Select(node => new LayoutCaptureGeometry {
                    path = CaptureGeometryPath(node, source), name = node.name.Length > 128 ? node.name.Substring(0, 128) : node.name,
                    sourceBounds = UGUILayoutGeometry.Bounds(node, source), sourceLocalScale = node.localScale,
                    hasCanvas = node.GetComponent<Canvas>(), hasMask = node.GetComponent<Mask>() || node.GetComponent<RectMask2D>(), hasText = node.GetComponent<Text>()
                }).ToArray();
                scene = EditorSceneManager.NewPreviewScene(); ownScene = true;
                work.Result.sceneCleanup = "pending";
                var canvasObject = new GameObject("UGUI Capture Canvas", typeof(RectTransform), typeof(Canvas)); SceneManager.MoveGameObjectToScene(canvasObject, scene);
                var canvas = canvasObject.GetComponent<Canvas>(); canvas.renderMode = RenderMode.WorldSpace;
                var container = (RectTransform)canvasObject.transform; container.sizeDelta = source.rect.size;
                var map = new Dictionary<Object, Object>(); var clone = CloneUiTree(source, container, map);
                clone.anchorMin = clone.anchorMax = new Vector2(.5f, .5f); clone.sizeDelta = source.rect.size;
                clone.localPosition = Vector3.zero; clone.localRotation = Quaternion.identity; clone.localScale = Vector3.one;
                RemapCloneReferences(map);
                var cameraObject = new GameObject("UGUI Capture Camera", typeof(Camera)); SceneManager.MoveGameObjectToScene(cameraObject, scene);
                var camera = cameraObject.GetComponent<Camera>(); camera.scene = scene; camera.orthographic = true; camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = Color.clear;
                foreach (var nested in clone.GetComponentsInChildren<Canvas>(true)) { nested.renderMode = RenderMode.WorldSpace; nested.worldCamera = camera; }
                LayoutRebuilder.ForceRebuildLayoutImmediate(clone);
                var bounds = UGUILayoutGeometry.Union(clone.GetComponentsInChildren<RectTransform>(true).Select(x => UGUILayoutGeometry.Bounds(x, container)));
                camera.transform.position = new Vector3(bounds.center.x, bounds.center.y, -100); camera.transform.rotation = Quaternion.identity;
                camera.nearClipPlane = .1f; camera.farClipPlane = 1000; camera.aspect = (float)p.pixelWidth / p.pixelHeight;
                camera.orthographicSize = Mathf.Max(bounds.height * .5f, bounds.width / camera.aspect * .5f, .01f); canvas.worldCamera = camera;
                // Rebuild only the owned clone. User objects and their callbacks are never cloned.
                LayoutRebuilder.ForceRebuildLayoutImmediate(clone);
                work.Result.cloneRootRect = clone.rect; work.Result.cloneRootLocalScale = clone.localScale; work.Result.frameBounds = bounds;
                for (int i = 0; i < evidenceNodes.Length; i++)
                {
                    var clonedNode = (RectTransform)map[evidenceNodes[i]];
                    work.Result.geometry[i].cloneBounds = UGUILayoutGeometry.Bounds(clonedNode, clone);
                    work.Result.geometry[i].cloneLocalScale = clonedNode.localScale;
                }
#if UNITY_6000_4_OR_NEWER
                string cameraId = EntityId.ToULong(camera.GetEntityId()).ToString(CultureInfo.InvariantCulture);
#else
                string cameraId = unchecked((uint)camera.GetInstanceID()).ToString(CultureInfo.InvariantCulture);
#endif
                nativeIssued = true; work.Result.nativeCleanup = "pending";
                var result = await FastCapture.CaptureAndSaveAsync(new FastCaptureRequest {
                    OutputFilePath = p.outputPath, Targets = new[] { new FastCaptureTarget { Kind = "camera", TargetId = "ugui-preview", InstanceId = cameraId, Width = p.pixelWidth, Height = p.pixelHeight } },
                    ExecutionConstraints = new FastCaptureExecutionConstraints { DeadlineUtcMs = work.Deadline,
                        CheckOriginalOwner = () => { work.Guard?.Invoke(); if (!enabled || !ReferenceEquals(activeCapture, work)) throw new InvalidOperationException("UGUI_CAPTURE_OWNER_REVOKED"); },
                        CheckOwnedRelease = work.ReleaseGuard, ReturnFailuresToCaller = true }
                }, out _, work.Cancellation.Token);
                work.Result.paths = result.SavedPaths; terminalStatus = result.Code == FastCaptureResultCode.Success ? "completed" : result.Code == FastCaptureResultCode.Cancelled ? "cancelled" : "failed";
                work.Result.message = result.Message + " Data-only UGUI preview preserves rectangles, built-in graphics, masks, layout and nested Canvas; custom scripts and runtime callbacks are excluded.";
                work.Result.nativeCleanup = result.Cleanup.ResourcesReleased ? "verified" : "unverified";
                if (result.Code == FastCaptureResultCode.Success) { work.Result.worker = "hashing"; work.Result.sha256 = await Task.Run(() => result.SavedPaths.Select(path => BytesHash(System.IO.File.ReadAllBytes(path))).ToArray()); }
                if (result.OriginalFailure != null) PackageDiagnostics.OperationFailure("UGUILayout", result.OriginalFailure, work.Failures);
                else if (result.Cleanup.OriginalFailure == null && result.Code != FastCaptureResultCode.Success && result.Code != FastCaptureResultCode.Cancelled)
                    ReportTerminalError(work.Failures, "UGUI capture: " + result.ErrorCode + ": " + result.Message);
                if (result.Cleanup.OriginalFailure != null) ReportCaptureCleanup(work, result.Cleanup.OriginalFailure, "UGUI native screenshot cleanup");
            }
            catch (OperationCanceledException) { terminalStatus = "cancelled"; work.Result.message = "Original capture cancelled; no replay."; if (nativeIssued && work.Result.nativeCleanup == "pending") work.Result.nativeCleanup = "unverified"; }
            catch (Exception ex) { PackageDiagnostics.OperationFailure("UGUILayout", ex, work.Failures); terminalStatus = "failed"; work.Result.message = ex.Message; if (nativeIssued && work.Result.nativeCleanup == "pending") work.Result.nativeCleanup = "unverified"; }
            finally
            {
                try
                {
                    for (int i = 0; i < evidenceNodes.Length; i++)
                    {
                        if (!source || !evidenceNodes[i]) throw new InvalidOperationException("UGUI_CAPTURE_SOURCE_GEOMETRY_UNAVAILABLE");
                        work.Result.geometry[i].sourceBoundsAfter = UGUILayoutGeometry.Bounds(evidenceNodes[i], source);
                        work.Result.geometry[i].sourceLocalScaleAfter = evidenceNodes[i].localScale;
                    }
                    work.Result.sourceGeometryAfterObserved = evidenceNodes.Length > 0;
                }
                catch (Exception ex) { ReportCaptureDiagnostic(work, ex, "UGUI source geometry observation"); }
                try { if (ownScene && scene.IsValid()) { work.ReleaseGuard?.Invoke(); EditorSceneManager.ClosePreviewScene(scene); if (scene.IsValid()) throw new InvalidOperationException("UGUI_PREVIEW_SCENE_RELEASE_UNVERIFIED"); } work.Result.sceneCleanup = "verified"; }
                catch (Exception ex) { ReportCaptureCleanup(work, ex, "UGUI preview scene cleanup"); work.Result.sceneCleanup = "unverified"; }
                work.Cancellation.Dispose();
                work.Result.worker = "completed";
                work.Result.cleanup = work.Result.sceneCleanup == "verified" && (work.Result.nativeCleanup == "verified" || !nativeIssued) ? "verified" : "unverified";
                work.Result.status = terminalStatus == "completed" && work.Result.cleanup != "verified" ? "failed" : terminalStatus; work.Result.terminal = true;
                try
                {
                    PersistCapture(work);
                    if (work.Result.cleanup == "verified") { activeCapture = null; SessionState.EraseString("UPilot.UGUILayout.ActiveCapture"); }
                }
                catch (Exception error) { ReportCaptureDiagnostic(work, error, "Persisting UGUI capture result"); }
                work.Failures = null;
            }
        }
        private static void ReportCaptureCleanup(CaptureWork work, Exception error, string operation)
        {
            if (work.Failures == null) PackageDiagnostics.LogException("UGUILayout", error);
            else work.Failures.RecordCleanup(error, operation);
        }

        private static void ReportCaptureDiagnostic(CaptureWork work, Exception error, string operation)
        {
            if (work.Failures == null) PackageDiagnostics.LogException("UGUILayout", error);
            else work.Failures.Additional(error, operation);
        }

        private static string CaptureGeometryPath(RectTransform node, RectTransform root)
        {
            var indices = new Stack<int>();
            for (var current = node; current && current != root; current = current.parent as RectTransform) indices.Push(current.GetSiblingIndex());
            return string.Join("/", indices);
        }
        private static void PersistCapture(CaptureWork work) => SessionState.SetString(CaptureReceiptKey(work.Result.requestId), JsonUtility.ToJson(new CaptureReceipt { fingerprint = work.Fingerprint, result = work.Result }));
        private static RectTransform CloneUiTree(RectTransform original, Transform parent, Dictionary<Object, Object> map)
        {
            if (map.Count > 4000) throw new InvalidOperationException("UGUI_PREVIEW_NODE_LIMIT");
            var go = new GameObject(original.name, typeof(RectTransform)); var rect = (RectTransform)go.transform; rect.SetParent(parent, false);
            map[original.gameObject] = go; map[original] = rect;
            rect.anchorMin = original.anchorMin; rect.anchorMax = original.anchorMax; rect.pivot = original.pivot; rect.sizeDelta = original.sizeDelta;
            rect.localPosition = original.localPosition; rect.localRotation = original.localRotation; rect.localScale = original.localScale;
            go.SetActive(original.gameObject.activeSelf);
            var allowed = new[] { typeof(Canvas), typeof(CanvasScaler), typeof(CanvasGroup), typeof(CanvasRenderer), typeof(Image), typeof(RawImage), typeof(Text), typeof(Mask), typeof(RectMask2D), typeof(HorizontalLayoutGroup), typeof(VerticalLayoutGroup), typeof(GridLayoutGroup), typeof(ContentSizeFitter), typeof(AspectRatioFitter), typeof(LayoutElement) };
            foreach (var component in original.GetComponents<Component>())
            {
                if (!component || !(allowed.Contains(component.GetType()) || UGUILayoutAdapters.CanCapture(component.GetType()))) continue;
                var copy = go.GetComponent(component.GetType());
                // Unity's missing-component wrappers can be non-null CLR objects.
                if (!copy) copy = go.AddComponent(component.GetType());
                if (!copy) throw new InvalidOperationException("UGUI_CAPTURE_COMPONENT_CREATION_FAILED: " + component.GetType().FullName);
                EditorUtility.CopySerialized(component, copy); map[component] = copy;
            }
            foreach (Transform child in original) if (child is RectTransform childRect) CloneUiTree(childRect, rect, map);
            return rect;
        }
        private static void RemapCloneReferences(Dictionary<Object, Object> map)
        {
            foreach (var component in map.Values.OfType<Component>().Where(x => !(x is Transform)))
                using (var serialized = new SerializedObject(component))
                {
                    var property = serialized.GetIterator();
                    while (property.Next(true)) if (property.propertyType == SerializedPropertyType.ObjectReference && property.objectReferenceValue)
                    { if (map.TryGetValue(property.objectReferenceValue, out var replacement)) property.objectReferenceValue = replacement; else if (!EditorUtility.IsPersistent(property.objectReferenceValue) && !map.Values.Contains(property.objectReferenceValue)) property.objectReferenceValue = null; }
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
        }
    }
}
