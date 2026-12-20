// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    /// <summary>Internal pixels for FastCapture only. Callers use the public CaptureAndSaveAsync boundary.</summary>
    internal static class FastCapturePixels
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileScreenshotRender = new("UPilot.Screenshot.Render");
        private static readonly Unity.Profiling.ProfilerMarker ProfileScreenshotReadPixels = new("UPilot.Screenshot.ReadPixels");
        private static readonly Unity.Profiling.ProfilerMarker ProfileScreenshotEncode = new("UPilot.Screenshot.Encode");

        internal class ScreenshotBytesResult
        {
            public byte[] Bytes;
            public int Width;
            public int Height;
            public string Source;
            public bool Degraded;
            public string DegradeReason;
            public string CaptureApi;
            public long WindowHandle;
            public int UnityProcessId;
            public bool Foreground;
            public bool OcclusionSensitive;
            public bool PixelSourceVerified;
            public long RepaintRequestedAtUtcMs;
            public long RepaintObservedAtUtcMs;
            public long RepaintSequence;
            public bool IncludesSceneGui;
            public bool IncludesHandles;
            public string MatchedFullTypeName;
            public ulong MatchedInstanceId;
            public long CapturedAtUtcMs;
            public int RequestedWidth;
            public int RequestedHeight;
            public int ActualColorWidth;
            public int ActualColorHeight;
            public int ActualDepthWidth;
            public int ActualDepthHeight;
            public int RenderRetryCount;
        }

        internal sealed class CameraRenderCapture
        {
            public byte[] Bytes;
            public int RequestedWidth;
            public int RequestedHeight;
            public int Width;
            public int Height;
            public int ColorWidth;
            public int ColorHeight;
            public int DepthWidth;
            public int DepthHeight;
            public int RetryCount;
        }


        internal static RectInt CropRect(int width, int height)
        {
            var r = FastCaptureNative.CurrentOwnership?.region;
            if (r == null) return new RectInt(0,0,width,height);
            if (r.X<0 || r.Y<0 || r.Width<=0 || r.Height<=0 || (long)r.X+r.Width>width || (long)r.Y+r.Height>height)
                throw new ArgumentException("Region is outside the output canvas.");
            return new RectInt(r.X,height-r.Y-r.Height,r.Width,r.Height);
        }
        internal static byte[] EncodePng(Texture2D texture)
        {
            var r=CropRect(texture.width,texture.height);
            if (r.x==0 && r.y==0 && r.width==texture.width && r.height==texture.height) return texture.EncodeToPNG();
            var cropped=new Texture2D(r.width,r.height,TextureFormat.RGBA32,false);
            try { cropped.SetPixels(texture.GetPixels(r.x,r.y,r.width,r.height)); cropped.Apply(); return cropped.EncodeToPNG(); }
            finally { FastCaptureNative.ReleaseOwned(() => UnityEngine.Object.DestroyImmediate(cropped)); }
        }

        private static long s_sceneViewRepaintSequence;

        internal static void CaptureSceneViewAfterRepaint(
            SceneView sceneView,
            int width,
            int height,
            string format,
            int quality,
            TaskCompletionSource<ScreenshotBytesResult> completion,
            bool allowCameraFallback = false) => CaptureSceneViewAfterRepaint(sceneView, width, height, format, quality, completion, allowCameraFallback, null);
        internal static void CaptureSceneViewAfterRepaint(SceneView sceneView, int width, int height, string format, int quality,
            TaskCompletionSource<ScreenshotBytesResult> completion, bool allowCameraFallback, Action checkOriginalOwner, Func<Task> beforeReadback = null)
        {
            checkOriginalOwner?.Invoke();
            if (sceneView == null)
            {
                completion.TrySetException(new ArgumentNullException(nameof(sceneView)));
                return;
            }

            var flowOwnership = FastCaptureNative.CurrentOwnership;
            var requestedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var deadline = EditorApplication.timeSinceStartup + 5.0;
            var captureScheduled = false;
            Task readbackGate = null;
            long observedAt = 0;
            long sequence = 0;

            Action<SceneView> onSceneGui = null;
            EditorApplication.CallbackFunction onUpdate = null;
            AssemblyReloadEvents.AssemblyReloadCallback onReload = null;
            Timer watchdog = null;
            Action cleanup = () =>
            {
                SceneView.duringSceneGui -= onSceneGui;
                EditorApplication.update -= onUpdate;
                AssemblyReloadEvents.beforeAssemblyReload -= onReload;
                watchdog?.Dispose();
            };

            onSceneGui = current =>
            {
                if (completion.Task.IsCompleted || captureScheduled || current == null || sceneView == null
                    || FastCaptureObjectIds.ToWireId(current) != FastCaptureObjectIds.ToWireId(sceneView))
                    return;
                if (Event.current == null || Event.current.type != EventType.Repaint)
                    return;
                captureScheduled = true;
                observedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                sequence = Interlocked.Increment(ref s_sceneViewRepaintSequence);
            };

            onUpdate = () =>
            {
                if (completion.Task.IsCompleted) { cleanup(); return; }
                if (sceneView == null)
                {
                    cleanup();
                    completion.TrySetException(new InvalidOperationException("SCENEVIEW_CLOSED"));
                    return;
                }
                try { checkOriginalOwner?.Invoke(); }
                catch (Exception error) { cleanup(); completion.TrySetException(error); return; }
                if (readbackGate != null)
                {
                    if (!readbackGate.IsCompleted) return;
                    try { readbackGate.GetAwaiter().GetResult(); } // Proven completed gate; never blocks the main thread.
                    catch (Exception error) { cleanup(); completion.TrySetException(error); return; }
                }
                if (captureScheduled)
                {
                    try
                    {
                        checkOriginalOwner?.Invoke();
                        var pixels = checkOriginalOwner == null ? FastCaptureWindows.CaptureEditorWindowPixels(sceneView, allowCameraFallback)
                            : FastCaptureNative.WithScope(checkOriginalOwner, () => FastCaptureWindows.CaptureEditorWindowPixels(sceneView, allowCameraFallback, checkOriginalOwner), flowOwnership);
                        ScreenshotBytesResult result = null;
                        if (pixels != null && !string.IsNullOrEmpty(pixels.imageData))
                        {
                            result = FromEditorWindowCapture(pixels, "sceneView");
                            result.RepaintRequestedAtUtcMs = requestedAt;
                            result.RepaintObservedAtUtcMs = observedAt;
                            result.RepaintSequence = sequence;
                            result.IncludesSceneGui = true;
                            result.IncludesHandles = true;
                            result.MatchedFullTypeName = sceneView.GetType().FullName;
                            result.MatchedInstanceId = FastCaptureObjectIds.ToWireId(sceneView);
                        }
                        else if (allowCameraFallback && sceneView.camera != null)
                        {
                            var rendered = checkOriginalOwner == null ? RenderCamera(sceneView.camera, width, height, format, quality)
                                : FastCaptureNative.WithScope(checkOriginalOwner, () => RenderCamera(sceneView.camera, width, height, format, quality, checkOriginalOwner), flowOwnership);
                            result = FromCameraRender(rendered, "sceneView-camera");
                            result.Degraded = true;
                            result.DegradeReason = "EditorWindow pixel capture unavailable; camera render excludes Handles and overlays.";
                            result.PixelSourceVerified = false;
                            result.RepaintRequestedAtUtcMs = requestedAt;
                            result.RepaintObservedAtUtcMs = observedAt;
                            result.RepaintSequence = sequence;
                            result.IncludesSceneGui = false;
                            result.IncludesHandles = false;
                            result.MatchedFullTypeName = sceneView.GetType().FullName;
                            result.MatchedInstanceId = FastCaptureObjectIds.ToWireId(sceneView);
                        }
                        cleanup(); completion.TrySetResult(result);
                    }
                    catch (Exception ex)
                    {
                        cleanup(); completion.TrySetException(ex);
                    }
                    finally { cleanup(); }
                    return;
                }

                if (checkOriginalOwner != null || EditorApplication.timeSinceStartup < deadline)
                    return;
                cleanup();
                completion.TrySetException(new TimeoutException(
                    $"SceneView {FastCaptureObjectIds.ToWireId(sceneView)} did not complete a Repaint event within 5 seconds."));
            };

            onReload = () =>
            {
                cleanup();
                completion.TrySetException(new InvalidOperationException("SCENEVIEW_DOMAIN_RELOAD"));
            };
            // Deadline observation cannot depend on Editor.update pumping.
            if (checkOriginalOwner == null) watchdog = new Timer(_ => completion.TrySetException(new TimeoutException("SCENEVIEW_REPAINT_TIMEOUT")),
                null, 5000, Timeout.Infinite);
            AssemblyReloadEvents.beforeAssemblyReload += onReload;
            SceneView.duringSceneGui += onSceneGui;
            EditorApplication.update += onUpdate;
            if (checkOriginalOwner == null) SceneView.RepaintAll();
            try { readbackGate = beforeReadback?.Invoke(); checkOriginalOwner?.Invoke(); sceneView.Repaint(); }
            catch (Exception error) { cleanup(); completion.TrySetException(error); }
        }

        internal static RenderTextureDescriptor BuildCameraRenderDescriptor(int width, int height)
        {
            return new RenderTextureDescriptor(
                Mathf.Max(1, width),
                Mathf.Max(1, height),
                RenderTextureFormat.ARGB32,
                24)
            {
                msaaSamples = 1,
                useMipMap = false,
                autoGenerateMips = false,
                useDynamicScale = false,
                volumeDepth = 1,
            };
        }

        internal static CameraRenderCapture RenderCamera(
            Camera camera,
            int requestedWidth,
            int requestedHeight,
            string format,
            int quality) => RenderCamera(camera, requestedWidth, requestedHeight, format, quality, null);
        internal static CameraRenderCapture RenderCamera(Camera camera, int requestedWidth, int requestedHeight, string format,
            int quality, Action guard)
        {
            guard?.Invoke();
            if (camera == null)
                throw new ArgumentNullException(nameof(camera));

            var descriptor = BuildCameraRenderDescriptor(requestedWidth, requestedHeight);
            RenderTexture renderTexture = null;
            var previousTarget = camera.targetTexture; var previousActive = RenderTexture.active;
            var previousDynamicResolution = camera.allowDynamicResolution;
            try
            {
                guard?.Invoke(); renderTexture = new RenderTexture(descriptor);
                guard?.Invoke(); renderTexture.Create();
                if (!renderTexture.IsCreated() || renderTexture.width != descriptor.width || renderTexture.height != descriptor.height)
                    throw new InvalidOperationException("Failed to create the exact screenshot render target.");
                guard?.Invoke(); camera.allowDynamicResolution = false;
                guard?.Invoke(); camera.targetTexture = renderTexture;
                guard?.Invoke(); using (ProfileScreenshotRender.Auto()) camera.Render();

                guard?.Invoke(); RenderTexture.active = renderTexture;
                guard?.Invoke(); var texture = new Texture2D(descriptor.width, descriptor.height, TextureFormat.RGBA32, false);
                try
                {
                    using (ProfileScreenshotReadPixels.Auto())
                    {
                        guard?.Invoke(); texture.ReadPixels(new Rect(0, 0, descriptor.width, descriptor.height), 0, 0);
                        guard?.Invoke(); texture.Apply();
                    }
                    byte[] encoded;
                    using (ProfileScreenshotEncode.Auto())
                        encoded = string.Equals(format, "jpg", StringComparison.OrdinalIgnoreCase)
                            ? texture.EncodeToJPG(quality) : EncodePng(texture);
                    return new CameraRenderCapture
                    {
                        Bytes = encoded,
                        RequestedWidth = requestedWidth,
                        RequestedHeight = requestedHeight,
                        Width = descriptor.width,
                        Height = descriptor.height,
                        ColorWidth = renderTexture.width,
                        ColorHeight = renderTexture.height,
                        DepthWidth = renderTexture.width,
                        DepthHeight = renderTexture.height,
                    };
                }
                finally
                {
                    FastCaptureNative.ReleaseOwned(guard, () => { UnityEngine.Object.DestroyImmediate(texture); });
                }
            }
            finally
            {
                FastCaptureNative.ReleaseOwned(guard, () => { camera.targetTexture = previousTarget; if (camera.targetTexture != previousTarget) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_BASELINE_UNVERIFIED"); });
                FastCaptureNative.ReleaseOwned(guard, () => { camera.allowDynamicResolution = previousDynamicResolution; if (camera.allowDynamicResolution != previousDynamicResolution) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_BASELINE_UNVERIFIED"); });
                FastCaptureNative.ReleaseOwned(guard, () => { RenderTexture.active = previousActive; if (RenderTexture.active != previousActive) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_BASELINE_UNVERIFIED"); });
                FastCaptureNative.ReleaseOwned(guard, () => { if (renderTexture != null) renderTexture.Release(); });
                FastCaptureNative.ReleaseOwned(guard, () => { UnityEngine.Object.DestroyImmediate(renderTexture); });
            }
        }

        private static ScreenshotBytesResult FromEditorWindowCapture(
            NativeWindowPixels pixels,
            string source)
        {
            return new ScreenshotBytesResult
            {
                Bytes = Convert.FromBase64String(pixels.imageData),
                Width = pixels.width,
                Height = pixels.height,
                Source = source,
                Degraded = pixels.degraded,
                DegradeReason = pixels.degradeReason,
                CaptureApi = pixels.captureApi,
                WindowHandle = pixels.windowHandle,
                UnityProcessId = pixels.unityProcessId,
                Foreground = pixels.foreground,
                OcclusionSensitive = pixels.occlusionSensitive,
                PixelSourceVerified = pixels.pixelSourceVerified,
                RepaintRequestedAtUtcMs = pixels.repaintRequestedAtUtcMs,
                CapturedAtUtcMs = pixels.capturedAtUtcMs,
            };
        }

        private static ScreenshotBytesResult FromCameraRender(
            CameraRenderCapture rendered,
            string source)
        {
            return new ScreenshotBytesResult
            {
                Bytes = rendered.Bytes,
                Width = rendered.Width,
                Height = rendered.Height,
                Source = source,
                CaptureApi = "Camera.Render(RenderTextureDescriptor)",
                RequestedWidth = rendered.RequestedWidth,
                RequestedHeight = rendered.RequestedHeight,
                ActualColorWidth = rendered.ColorWidth,
                ActualColorHeight = rendered.ColorHeight,
                ActualDepthWidth = rendered.DepthWidth,
                ActualDepthHeight = rendered.DepthHeight,
                RenderRetryCount = rendered.RetryCount,
            };
        }
    }
}
