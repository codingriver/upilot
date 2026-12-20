// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
namespace CodingRiver.UPilot
{
internal static partial class FastCaptureNative {
        [ThreadStatic] private static Action _effectGuard;
        [ThreadStatic] private static NativeOwnership _ownership;
        // This is only retained evidence/handles for one original Acquire, never a second execution owner.
        internal sealed class UnverifiedReleaseException : InvalidOperationException
        {
            internal UnverifiedReleaseException(Exception cause) : base("FLOW_SNAPSHOT_TEMPORARY_RESOURCES_UNVERIFIED", cause) { }
        }

        internal sealed class NativeOwnership
        {
            internal readonly Action checkOwnedRelease;
            internal readonly List<Action> unverifiedReleases = new List<Action>();
            internal Exception cleanupFailure;
            internal bool returnCleanupFailures;
            internal FastCaptureRegion region;
            internal Action<Exception> reportFailure;
            internal Action<string> progress;
            internal NativeOwnership(Action checkOwnedRelease) { this.checkOwnedRelease = checkOwnedRelease ?? (() => {}); }
            internal void Release(Action release)
            {
                try { checkOwnedRelease(); release(); }
                catch (Exception error)
                {
                    // Preserve exact captured native handles/baselines. There is no replay or budget renewal.
                    unverifiedReleases.Add(release);
                    cleanupFailure = FastCapture.CombineFailures(cleanupFailure, error);
                    if (!returnCleanupFailures)
                        PackageDiagnostics.LogException("FastCapture", new InvalidOperationException("Flow Snapshot owned temporary release is unverified.", error));
                }
            }
            internal void RequireCleanupVerified()
            { if (cleanupFailure != null) throw new UnverifiedReleaseException(cleanupFailure); }
        }
        internal static NativeOwnership CurrentOwnership => _ownership;
        public static void CheckEffect() => _effectGuard?.Invoke();
        internal sealed class NativeScope : IDisposable
        {
            private readonly Action _previous; private readonly NativeOwnership _previousOwnership;
            internal NativeScope(Action guard, NativeOwnership ownership = null)
            { _previous = _effectGuard; _previousOwnership = _ownership; _effectGuard = guard; _ownership = ownership ?? _previousOwnership; }
            internal void RequireCleanupVerified() => _ownership?.RequireCleanupVerified();
            public void Dispose() { _effectGuard = _previous; _ownership = _previousOwnership; }
        }
        internal static T WithScope<T>(Action guard, Func<T> native, NativeOwnership ownership = null)
        {
            using var scope = new NativeScope(guard, ownership); guard?.Invoke(); var result = native(); scope.RequireCleanupVerified(); return result;
        }
        public static void ReleaseOwned(Action release) => ReleaseOwned(_effectGuard, release);
        public static void ReleaseOwned(Action guard, Action release)
        {
            if (_ownership != null) { _ownership.Release(release); return; }
            // Original non-Flow entry points retain their normal direct cleanup semantics.
            if (guard == null) { release(); return; }
            throw new InvalidOperationException("FLOW_SNAPSHOT_OWNED_RELEASE_CAPABILITY_MISSING");
        }
        private static void CaptureCamera(
            NativeBatch job,
            NativeTargetRequest requested,
            Camera camera,
            string[] defaultChannels,
            NativePolicy capturePolicy, Action guard)
        {
            guard();
            var channelValues = requested.channels != null && requested.channels.Length > 0
                ? requested.channels
                : defaultChannels;
            var channels = NormalizeChannels(channelValues);

            var width = ClampDimension(requested.width, 1280);
            var height = ClampDimension(requested.height, 720);
            var safeTargetId = requested.targetId;
            var artifactIds = new List<string>();
            var requiresDepth = channels.Contains("rawdepth") || channels.Contains("lineardepth");
            string captureApi;
            if (requiresDepth)
            {
                var capture = RenderCameraChannels(
                    camera,
                    width,
                    height,
                    channels.Contains("color"),
                    channels.Contains("rawdepth"),
                    channels.Contains("lineardepth"),
                    requested.depthPreview);
                captureApi = capture.CaptureApi;
                if (capture.ColorBytes != null)
                    artifactIds.Add(AddImage(job, requested.targetId, safeTargetId, "color", "color.png",
                        capture.ColorBytes, "image/png", "rgba8", "", width, height, null, true));
                if (capture.RawDepthBytes != null)
                    artifactIds.Add(AddImage(job, requested.targetId, safeTargetId, "rawDepth", "raw-depth.exr",
                        capture.RawDepthBytes, "image/x-exr", "r32f", "device-depth-0-1", width, height,
                        capture.RawDepthStatistics, true));
                if (capture.LinearDepthBytes != null)
                    artifactIds.Add(AddImage(job, requested.targetId, safeTargetId, "linearDepth", "linear-depth.exr",
                        capture.LinearDepthBytes, "image/x-exr", "r32f", "unity-world-unit", width, height,
                        capture.LinearDepthStatistics, true));
                if (capture.LinearDepthPreviewBytes != null)
                    artifactIds.Add(AddImage(job, requested.targetId, safeTargetId, "linearDepthPreview", "linear-depth-preview.png",
                        capture.LinearDepthPreviewBytes, "image/png", "l8-preview", "normalized-preview", width, height,
                        null, false));
            }
            else
            {
                var capture = FastCapturePixels.RenderCamera(camera, width, height, "png", 75, guard);
                captureApi = "Camera.Render(RenderTextureDescriptor)";
                artifactIds.Add(AddImage(job, requested.targetId, safeTargetId, "color", "color.png",
                    capture.Bytes, "image/png", "rgba8", "", capture.Width, capture.Height, null, true));
            }

            var targetResult = new NativeTargetResult
            {
                targetId = requested.targetId,
                kind = "camera",
                status = "completed",
                success = true,
                requested = requested,
                camera = BuildCameraEvidence(camera),
                provenance = new NativeProvenance
                {
                    captureApi = captureApi,
                    pixelSourceVerified = true,
                    occlusionSensitive = false,
                    degraded = false,
                    matchedInstanceId = WireId(camera),
                    unityProcessId = System.Diagnostics.Process.GetCurrentProcess().Id,
                },
                artifactIds = artifactIds.ToArray(),
            };
            ValidateEvidencePolicy(targetResult.provenance, capturePolicy);
            job.targets.Add(targetResult);

        }

        private static async Task CaptureScene(
            NativeBatch job,
            NativeTargetRequest requested,
            SceneView sceneView,
            string[] defaultChannels,
            NativePolicy capturePolicy, Action guard)
        {
            guard();
            var channelValues = requested.channels != null && requested.channels.Length > 0
                ? requested.channels
                : defaultChannels;
            var channels = NormalizeChannels(channelValues);
            if (channels.Count != 1 || !channels.Contains("color"))
                throw new NativeCaptureException("SNAPSHOT_SCENEVIEW_CHANNEL_UNSUPPORTED", "SceneView Snapshot v1 supports only the color channel.");

            if (FastCaptureWindows.TryGetUnityEditorMinimized(out var editorMinimized, out var editorHandle) && editorMinimized)
                throw new NativeCaptureException("SNAPSHOT_EDITOR_MINIMIZED", "SceneView capture requires a non-minimized Unity Editor window.");
            if (FastCaptureWindows.TryGetEditorWindowMinimized(sceneView, out var windowMinimized, out var windowHandle) && windowMinimized)
                throw new NativeCaptureException("SNAPSHOT_EDITOR_MINIMIZED", "The requested SceneView window is minimized.");

            var width = ClampDimension(requested.width, 1280);
            var height = ClampDimension(requested.height, 720);
            var completion = new TaskCompletionSource<FastCapturePixels.ScreenshotBytesResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            FastCapturePixels.CaptureSceneViewAfterRepaint(
                sceneView,
                width,
                height,
                "png",
                75,
                completion,
                allowCameraFallback: false, checkOriginalOwner: guard, beforeReadback: BeforeSceneReadbackForTests);
            await new EditorCompletion(completion.Task);
            // A late native capture may finish, but must not publish or write new artifacts.
            guard();
            var capture = completion.Task.GetAwaiter().GetResult();
            if (capture == null || capture.Bytes == null || capture.Bytes.Length == 0)
                throw new NativeCaptureException("SNAPSHOT_SCENEVIEW_CAPTURE_UNAVAILABLE", "The exact SceneView did not produce verified EditorWindow pixels.");

            var provenance = new NativeProvenance
            {
                captureApi = capture.CaptureApi,
                pixelSourceVerified = capture.PixelSourceVerified,
                occlusionSensitive = capture.OcclusionSensitive,
                degraded = capture.Degraded,
                degradeReason = capture.DegradeReason ?? string.Empty,
                matchedFullTypeName = capture.MatchedFullTypeName,
                matchedInstanceId = capture.MatchedInstanceId.ToString(CultureInfo.InvariantCulture),
                windowHandle = capture.WindowHandle != 0 ? capture.WindowHandle : (windowHandle != 0 ? windowHandle : editorHandle),
                unityProcessId = capture.UnityProcessId,
                foreground = capture.Foreground,
                repaintRequestedAtUtcMs = capture.RepaintRequestedAtUtcMs,
                repaintObservedAtUtcMs = capture.RepaintObservedAtUtcMs,
                repaintSequence = capture.RepaintSequence,
                includesSceneGui = capture.IncludesSceneGui,
                includesHandles = capture.IncludesHandles,
            };
            ValidateEvidencePolicy(provenance, capturePolicy);
            if (!provenance.includesSceneGui || !provenance.includesHandles)
                throw new NativeCaptureException("SNAPSHOT_SCENEVIEW_OVERLAYS_MISSING", "SceneView evidence must include Scene GUI and Handles.");

            var rect = sceneView.position;
            var safeTargetId = requested.targetId;
            var artifactId = AddImage(job,
                requested.targetId,
                safeTargetId,
                "color",
                "color.png",
                capture.Bytes,
                "image/png",
                "rgba8",
                string.Empty,
                capture.Width,
                capture.Height,
                null,
                true);
            job.targets.Add(new NativeTargetResult
            {
                targetId = requested.targetId,
                kind = "sceneView",
                status = "completed",
                success = true,
                requested = requested,
                editorWindow = new NativeWindowEvidence
                {
                    instanceId = WireId(sceneView),
                    domainGeneration = CurrentWindowDomainGeneration(),
                    title = sceneView.titleContent?.text ?? string.Empty,
                    fullTypeName = sceneView.GetType().FullName,
                    focused = EditorWindow.focusedWindow == sceneView,
                    x = rect.x,
                    y = rect.y,
                    width = rect.width,
                    height = rect.height,
                },
                provenance = provenance,
                artifactIds = new[] { artifactId },
            });

        }

        private static async Task CaptureGameView(
            NativeBatch job,
            NativeTargetRequest requested,
            string[] defaultChannels,
            NativePolicy capturePolicy, Action guard)
        {
            guard();
            if (Application.isBatchMode) throw new NativeCaptureException("FLOW_GAMEVIEW_END_OF_FRAME_BATCH_UNSUPPORTED", "WaitForEndOfFrame does not run in Editor batch mode; no GameView capture was dispatched.");
            if (EditorWindow.focusedWindow is SceneView) throw new NativeCaptureException("FLOW_GAMEVIEW_END_OF_FRAME_SCENEVIEW_FOCUSED", "A focused SceneView can stall WaitForEndOfFrame. Select GameView explicitly before requesting this capture; Flow does not change focus.");
            if (!EditorApplication.isPlaying)
                throw new NativeCaptureException("SNAPSHOT_GAMEVIEW_REQUIRES_PLAYMODE", "True GameView composite capture is available only in PlayMode.");
            if (requested.targetDisplay != 0)
                throw new NativeCaptureException("SNAPSHOT_GAMEVIEW_DISPLAY_UNSUPPORTED", "GameView Snapshot v1 supports only Display 0.");
            var channelValues = requested.channels != null && requested.channels.Length > 0
                ? requested.channels
                : defaultChannels;
            var channels = NormalizeChannels(channelValues);
            if (channels.Count != 1 || !channels.Contains("color"))
                throw new NativeCaptureException("SNAPSHOT_GAMEVIEW_CHANNEL_UNSUPPORTED", "True GameView Snapshot v1 supports only the color channel.");

            var width = ClampDimension(requested.width, Screen.width > 0 ? Screen.width : 1280);
            var height = ClampDimension(requested.height, Screen.height > 0 ? Screen.height : 720);
            var capture = await GameViewCaptureRunner.CaptureAsync(width, height, 10.0, guard);
            guard();
            if (capture == null || capture.bytes == null || capture.bytes.Length == 0)
                throw new NativeCaptureException("SNAPSHOT_GAMEVIEW_CAPTURE_FAILED", "ScreenCapture did not return a GameView composite.");

            var provenance = new NativeProvenance
            {
                captureApi = "WaitForEndOfFrame+ScreenCapture.CaptureScreenshotIntoRenderTexture",
                pixelSourceVerified = true,
                occlusionSensitive = false,
                degraded = false,
                matchedFullTypeName = "UnityEditor.GameView(Display 0 final composite)",
                matchedInstanceId = "display:0",
                unityProcessId = System.Diagnostics.Process.GetCurrentProcess().Id,
            };
            ValidateEvidencePolicy(provenance, capturePolicy);
            var safeTargetId = requested.targetId;
            var artifactId = AddImage(job,
                requested.targetId,
                safeTargetId,
                "color",
                "color.png",
                capture.bytes,
                "image/png",
                "rgba8",
                string.Empty,
                capture.width,
                capture.height,
                null,
                true);
            job.targets.Add(new NativeTargetResult
            {
                targetId = requested.targetId,
                kind = "gameView",
                status = "completed",
                success = true,
                requested = requested,
                gameView = new NativeGameViewEvidence
                {
                    targetDisplay = 0,
                    screenWidth = capture.screenWidth,
                    screenHeight = capture.screenHeight,
                    requestedWidth = requested.width,
                    requestedHeight = requested.height,
                    outputWidth = capture.width,
                    outputHeight = capture.height,
                    capturedAt = capture.capturedAt,
                    sourceLayout = ImageLayout(capture.screenWidth, capture.screenHeight),
                    outputLayout = ImageLayout(capture.width, capture.height),
                    aspectRatioMatches = AspectMatches(capture.screenWidth, capture.screenHeight, capture.width, capture.height),
                    aspectWarning = AspectMatches(capture.screenWidth, capture.screenHeight, capture.width, capture.height)
                        ? "" : "SOURCE_OUTPUT_ASPECT_MISMATCH: full source frame fitted with opaque black letterboxing",
                    readbackPath = "Screen-sized RenderTexture->UV-corrected contain blit->Texture2D.ReadPixels->EncodeToPNG",
                    contentOrientation = "upright",
                    compositionComplete = "full-source-frame",
                    internalCrop = "none",
                    resizeMode = "contain",
                    verticalFlipApplied = capture.verticalFlipApplied,
                    contentLeft = capture.contentRect.x,
                    contentTop = capture.height - capture.contentRect.yMax,
                    contentWidth = capture.contentRect.width,
                    contentHeight = capture.contentRect.height,
                    playMode = true,
                    runInBackgroundForced = capture.runInBackgroundForced,
                },
                provenance = provenance,
                artifactIds = new[] { artifactId },
            });

        }

        private static void CaptureWindow(
            NativeBatch job,
            NativeTargetRequest requested,
            UnityEngine.Object window,
            string[] defaultChannels,
            NativePolicy capturePolicy, Action guard)
        {
            guard();
            var editorWindow = window as EditorWindow;
            bool tooltip = requested.kind.Equals("tooltip", StringComparison.OrdinalIgnoreCase);
            long windowHandle = 0;
            var channelValues = requested.channels != null && requested.channels.Length > 0
                ? requested.channels
                : defaultChannels;
            var channels = NormalizeChannels(channelValues);
            if (channels.Count != 1 || !channels.Contains("color"))
                throw new NativeCaptureException("SNAPSHOT_EDITORWINDOW_CHANNEL_UNSUPPORTED", "EditorWindow Snapshot v1 supports only the color channel.");
            if (FastCaptureWindows.TryGetUnityEditorMinimized(out var editorMinimized, out var editorHandle) && editorMinimized)
                throw new NativeCaptureException("SNAPSHOT_EDITOR_MINIMIZED", "EditorWindow capture requires a non-minimized Unity Editor window.");
            if (editorWindow != null && FastCaptureWindows.TryGetEditorWindowMinimized(editorWindow, out var windowMinimized, out windowHandle) && windowMinimized)
                throw new NativeCaptureException("SNAPSHOT_EDITOR_MINIMIZED", "The requested EditorWindow is minimized.");

            CurrentOwnership?.progress?.Invoke("window_readback");
            var capture = tooltip ? FastCaptureWindows.CaptureNativeTooltip(window, requested.domainGeneration)
                : FastCaptureWindows.CaptureEditorWindowPixels(editorWindow, capturePolicy.allowFallback, guard);
            if (capture == null || string.IsNullOrWhiteSpace(capture.imageData))
                throw new NativeCaptureException("SNAPSHOT_EDITORWINDOW_CAPTURE_UNAVAILABLE", "The exact EditorWindow did not produce pixels.");
            if (requested.requireContentRect && !capture.contentRectVerified)
                throw new NativeCaptureException("WINDOW_CONTENT_RECT_UNVERIFIED", "The mapped native client rectangle did not exactly match this EditorWindow target.");
            var bytes = Convert.FromBase64String(capture.imageData);
            var provenance = new NativeProvenance
            {
                captureApi = capture.captureApi,
                originalError = capture.originalError,
                pixelSourceVerified = capture.pixelSourceVerified,
                occlusionSensitive = capture.occlusionSensitive,
                degraded = capture.degraded,
                degradeReason = capture.degradeReason ?? string.Empty,
                matchedFullTypeName = window.GetType().FullName,
                matchedInstanceId = WireId(window),
                windowHandle = capture.windowHandle != 0 ? capture.windowHandle : (windowHandle != 0 ? windowHandle : editorHandle),
                unityProcessId = capture.unityProcessId,
                foreground = capture.foreground,
                repaintRequestedAtUtcMs = capture.repaintRequestedAtUtcMs,
                pixelsPerPoint = capture.pixelsPerPoint,
                contentRectVerified = capture.contentRectVerified,
                cropComplete = capture.cropComplete,
                includesDecorations = capture.includesDecorations,
                geometrySource = capture.geometrySource ?? string.Empty,
                hostRect = WindowRect(capture.windowLeft, capture.windowTop, capture.windowRight, capture.windowBottom),
                contentRect = WindowRect(capture.contentLeft, capture.contentTop, capture.contentRight, capture.contentBottom),
                cropRect = WindowRect(capture.cropLeft, capture.cropTop, capture.cropRight, capture.cropBottom),
            };
            ValidateEvidencePolicy(provenance, capturePolicy);
            var rect = editorWindow != null ? editorWindow.position : new Rect(capture.contentLeft / capture.pixelsPerPoint, capture.contentTop / capture.pixelsPerPoint, capture.width / capture.pixelsPerPoint, capture.height / capture.pixelsPerPoint);
            var safeTargetId = requested.targetId;
            var artifactId = AddImage(job,
                requested.targetId,
                safeTargetId,
                "color",
                "color.png",
                bytes,
                "image/png",
                "rgba8",
                string.Empty,
                capture.width,
                capture.height,
                null,
                true);
            job.targets.Add(new NativeTargetResult
            {
                targetId = requested.targetId,
                kind = tooltip ? "tooltip" : "editorWindow",
                status = "completed",
                success = true,
                requested = requested,
                editorWindow = new NativeWindowEvidence
                {
                    instanceId = WireId(window),
                    domainGeneration = CurrentWindowDomainGeneration(),
                    title = editorWindow?.titleContent?.text ?? string.Empty,
                    fullTypeName = window.GetType().FullName,
                    focused = editorWindow != null && EditorWindow.focusedWindow == editorWindow,
                    x = rect.x,
                    y = rect.y,
                    width = rect.width,
                    height = rect.height,
                    pixelsPerPoint = capture.pixelsPerPoint,
                    contentRectVerified = capture.contentRectVerified,
                    cropComplete = capture.cropComplete,
                    includesDecorations = capture.includesDecorations,
                    geometrySource = capture.geometrySource ?? string.Empty,
                    hostRect = WindowRect(capture.windowLeft, capture.windowTop, capture.windowRight, capture.windowBottom),
                    contentRect = WindowRect(capture.contentLeft, capture.contentTop, capture.contentRight, capture.contentBottom),
                    cropRect = WindowRect(capture.cropLeft, capture.cropTop, capture.cropRight, capture.cropBottom),
                    contentLeft = capture.contentLeft,
                    contentTop = capture.contentTop,
                    contentRight = capture.contentRight,
                    contentBottom = capture.contentBottom,
                    cropLeft = capture.cropLeft,
                    cropTop = capture.cropTop,
                    cropRight = capture.cropRight,
                    cropBottom = capture.cropBottom,
                },
                provenance = provenance,
                artifactIds = new[] { artifactId },
            });

        }        private static HashSet<string> NormalizeChannels(string[] values)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in values == null || values.Length == 0 ? new[] { "color" } : values)
            {
                var value = (raw ?? string.Empty).Trim().Replace("_", string.Empty).Replace("-", string.Empty).ToLowerInvariant();
                if (value != "color" && value != "rawdepth" && value != "lineardepth")
                    throw new NativeCaptureException("SNAPSHOT_CHANNEL_UNSUPPORTED", $"Unsupported Snapshot channel: {raw}");
                result.Add(value);
            }
            if (result.Count == 0) result.Add("color");
            return result;
        }

        private static NativeCameraChannels RenderCameraChannels(
            Camera camera,
            int width,
            int height,
            bool includeColor,
            bool includeRawDepth,
            bool includeLinearDepth,
            bool includeDepthPreview)
        {
            if (camera == null) throw new ArgumentNullException(nameof(camera));
            RenderTexture color = null, rawDepth = null, linearDepth = null;
            var previousTarget = camera.targetTexture; var previousActive = RenderTexture.active;
            var previousDynamicResolution = camera.allowDynamicResolution; var previousDepthTextureMode = camera.depthTextureMode;
            var needsDepth = includeRawDepth || includeLinearDepth || includeDepthPreview;
            NativeUrpDepthRequirement urpDepthRequirement = null;
            var depthCopied = false; Camera.CameraCallback postRender = null; Material material = null;
            try
            {
                CheckEffect(); color = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
                { name = "UPilot Snapshot Color", hideFlags = HideFlags.HideAndDontSave, useMipMap = false, autoGenerateMips = false, useDynamicScale = false };
                CheckEffect(); rawDepth = new RenderTexture(width, height, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
                { name = "UPilot Snapshot Raw Depth", hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point };
                CheckEffect(); linearDepth = new RenderTexture(width, height, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
                { name = "UPilot Snapshot Linear Depth", hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point };
                urpDepthRequirement = needsDepth ? EnableUrpDepthTexture(camera) : null;
                CheckEffect(); color.Create();
                CheckEffect(); rawDepth.Create();
                CheckEffect(); linearDepth.Create();
                if (!color.IsCreated() || !rawDepth.IsCreated() || !linearDepth.IsCreated())
                    throw new InvalidOperationException("Failed to create one or more Snapshot color/depth render targets.");
                if (color.width != width || color.height != height)
                    throw new InvalidOperationException("Snapshot color and depth surfaces do not have the requested dimensions.");

                if (needsDepth)
                {
                    var shader = Shader.Find("Hidden/UPilot/SnapshotDepth");
                    if (shader == null || !shader.isSupported)
                        throw new NativeCaptureException("SNAPSHOT_DEPTH_SHADER_UNAVAILABLE", "Hidden/UPilot/SnapshotDepth is missing or unsupported.");
                    CheckEffect(); material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                }

                CheckEffect(); camera.allowDynamicResolution = false;
                CheckEffect(); if (needsDepth) camera.depthTextureMode |= DepthTextureMode.Depth;
                CheckEffect(); camera.targetTexture = color;

                var pipeline = GraphicsSettings.currentRenderPipeline;
                var captureApi = "Camera.Render(targetTexture)";
                if (!needsDepth)
                {
                    CheckEffect(); camera.Render();
                }
                else if (pipeline == null)
                {
                    postRender = renderedCamera =>
                    {
                        if (renderedCamera != camera || depthCopied) return;
                        var cameraDepth = Shader.GetGlobalTexture("_CameraDepthTexture");
                        if (cameraDepth == null) return;
                        CheckEffect(); material.SetTexture("_UPilotDepthTexture", cameraDepth);
                        CheckEffect(); Graphics.Blit(Texture2D.blackTexture, rawDepth, material, 0);
                        CheckEffect(); Graphics.Blit(Texture2D.blackTexture, linearDepth, material, 1);
                        depthCopied = true;
                    };
                    CheckEffect(); Camera.onPostRender += postRender;
                    CheckEffect(); camera.Render();
                    captureApi = "Camera.Render(targetTexture)+BuiltIn.onPostRenderDepth";
                }
                else if (IsUrpPipeline(pipeline))
                {
                    depthCopied = RenderUrpDepthAndColor(camera, rawDepth, linearDepth, material);
                    captureApi = "Camera.Render(targetTexture)+URP.ScriptableRenderPass.Depth";
                }
                else
                {
                    throw new NativeCaptureException(
                        "SNAPSHOT_DEPTH_PIPELINE_UNSUPPORTED",
                        $"Depth Snapshot v1 supports Built-in and URP; active pipeline is {pipeline.GetType().FullName}.");
                }

                var result = new NativeCameraChannels
                {
                    Width = width,
                    Height = height,
                    CaptureApi = captureApi,
                };
                if (includeColor) result.ColorBytes = ReadColorPng(color, width, height);

                if (needsDepth && !depthCopied)
                {
                    throw new NativeCaptureException(
                        "SNAPSHOT_DEPTH_CAPTURE_FAILED",
                        "The active render pipeline did not expose a verified Camera depth surface during rendering.");
                }
                if (needsDepth)
                {
                    var rawReadback = ReadDepthExr(rawDepth, width, height, null);
                    var linearReadback = ReadDepthExr(linearDepth, width, height, rawReadback.Values);
                    if (includeRawDepth)
                    {
                        result.RawDepthBytes = rawReadback.Bytes;
                        result.RawDepthStatistics = rawReadback.Statistics;
                    }
                    if (includeLinearDepth)
                    {
                        result.LinearDepthBytes = linearReadback.Bytes;
                        result.LinearDepthStatistics = linearReadback.Statistics;
                    }
                    if (includeDepthPreview)
                        result.LinearDepthPreviewBytes = BuildLinearDepthPreview(
                            rawReadback.Values,
                            linearReadback.Values,
                            FastCapturePixels.CropRect(width, height).width,
                            FastCapturePixels.CropRect(width, height).height,
                            camera.nearClipPlane,
                            camera.farClipPlane);
                }
                return result;
            }
            finally
            {
                if (postRender != null) Camera.onPostRender -= postRender;
                ReleaseOwned(_effectGuard, () => { camera.targetTexture = previousTarget; if (camera.targetTexture != previousTarget) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_BASELINE_UNVERIFIED"); });
                ReleaseOwned(_effectGuard, () => { camera.allowDynamicResolution = previousDynamicResolution; if (camera.allowDynamicResolution != previousDynamicResolution) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_BASELINE_UNVERIFIED"); });
                ReleaseOwned(_effectGuard, () => { camera.depthTextureMode = previousDepthTextureMode; if (camera.depthTextureMode != previousDepthTextureMode) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_BASELINE_UNVERIFIED"); });
                ReleaseOwned(_effectGuard, () => { RestoreUrpDepthTexture(urpDepthRequirement); });
                ReleaseOwned(_effectGuard, () => { RenderTexture.active = previousActive; if (RenderTexture.active != previousActive) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_BASELINE_UNVERIFIED"); });
                ReleaseOwned(_effectGuard, () => { if (material != null) UnityEngine.Object.DestroyImmediate(material); });
                ReleaseOwned(_effectGuard, () => { ReleaseAndDestroy(color); });
                ReleaseOwned(_effectGuard, () => { ReleaseAndDestroy(rawDepth); });
                ReleaseOwned(_effectGuard, () => { ReleaseAndDestroy(linearDepth); });
            }
        }

        private static byte[] ReadColorPng(RenderTexture source, int width, int height)
        {
            var previous = RenderTexture.active;
            CheckEffect(); var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            try
            {
                CheckEffect(); RenderTexture.active = source;
                CheckEffect(); texture.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                CheckEffect(); texture.Apply(false, false);
                return FastCapturePixels.EncodePng(texture);
            }
            finally
            {
                ReleaseOwned(_effectGuard, () => { RenderTexture.active = previous; if (RenderTexture.active != previous) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_BASELINE_UNVERIFIED"); });
                ReleaseOwned(_effectGuard, () => { UnityEngine.Object.DestroyImmediate(texture); });
            }
        }

        // 仅 GameView 使用：先采集真实屏幕大小，再完整缩放到请求画布，避免 ScreenCapture 裁切或留下未缩放内容。
        private static byte[] ReadGameViewPng(RenderTexture source, int width, int height,
            bool flipVertically, out RectInt contentRect)
        {
            double scale = Math.Min((double)width / source.width, (double)height / source.height);
            int contentWidth = Math.Max(1, Math.Min(width, (int)Math.Round(source.width * scale)));
            int contentHeight = Math.Max(1, Math.Min(height, (int)Math.Round(source.height * scale)));
            contentRect = new RectInt((width - contentWidth) / 2, (height - contentHeight) / 2,
                contentWidth, contentHeight);
            var previous = RenderTexture.active;
            bool previousSrgbWrite = GL.sRGBWrite;
            RenderTexture fitted = null; Texture2D texture = null;
            try
            {
            CheckEffect(); fitted = new RenderTexture(contentWidth, contentHeight, 0, RenderTextureFormat.ARGB32,
                RenderTextureReadWrite.Default)
            {
                name = "UPilot Snapshot GameView Fitted Composite",
                hideFlags = HideFlags.HideAndDontSave,
                useDynamicScale = false,
                useMipMap = false,
                autoGenerateMips = false,
            };
            CheckEffect(); texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
                CheckEffect(); fitted.Create();
                if (!fitted.IsCreated())
                    throw new InvalidOperationException("Failed to allocate the fitted GameView render target.");
                // ScreenCapture 的图形 API 原生 UV 方向与 PNG 像素方向不同；不影响 Camera/depth 的通用读取。
                CheckEffect(); GL.sRGBWrite = QualitySettings.activeColorSpace == ColorSpace.Linear && fitted.sRGB;
                CheckEffect(); Graphics.Blit(source, fitted, flipVertically ? new Vector2(1f, -1f) : Vector2.one,
                    flipVertically ? new Vector2(0f, 1f) : Vector2.zero);
                var background = new Color32[width * height];
                var black = new Color32(0, 0, 0, 255);
                for (int i = 0; i < background.Length; i++) background[i] = black;
                CheckEffect(); texture.SetPixels32(background);
                CheckEffect(); RenderTexture.active = fitted;
                CheckEffect(); texture.ReadPixels(new Rect(0, 0, contentWidth, contentHeight), contentRect.x, contentRect.y, false);
                CheckEffect(); texture.Apply(false, false);
                return FastCapturePixels.EncodePng(texture);
            }
            finally
            {
                ReleaseOwned(_effectGuard, () => { GL.sRGBWrite = previousSrgbWrite; if (GL.sRGBWrite != previousSrgbWrite) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_BASELINE_UNVERIFIED"); });
                ReleaseOwned(_effectGuard, () => { RenderTexture.active = previous; if (RenderTexture.active != previous) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_BASELINE_UNVERIFIED"); });
                ReleaseOwned(_effectGuard, () => { UnityEngine.Object.DestroyImmediate(texture); });
                ReleaseOwned(_effectGuard, () => { ReleaseAndDestroy(fitted); });
            }
        }

        private static NativeDepthReadback ReadDepthExr(
            RenderTexture source,
            int width,
            int height,
            float[] rawValidityValues)
        {
            var previous = RenderTexture.active;
            var area = FastCapturePixels.CropRect(width, height);
            CheckEffect(); var texture = new Texture2D(area.width, area.height, TextureFormat.RFloat, false, true);
            try
            {
                CheckEffect(); RenderTexture.active = source;
                CheckEffect(); texture.ReadPixels(new Rect(area.x, area.y, area.width, area.height), 0, 0);
                CheckEffect(); texture.Apply(false, false);
                var nativeValues = texture.GetRawTextureData<float>();
                var values = new float[nativeValues.Length];
                for (var index = 0; index < nativeValues.Length; index++) values[index] = nativeValues[index];
                return new NativeDepthReadback
                {
                    Bytes = texture.EncodeToEXR(Texture2D.EXRFlags.OutputAsFloat),
                    Values = values,
                    Statistics = BuildDepthStatistics(values, rawValidityValues ?? values),
                };
            }
            finally
            {
                ReleaseOwned(_effectGuard, () => { RenderTexture.active = previous; if (RenderTexture.active != previous) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_BASELINE_UNVERIFIED"); });
                ReleaseOwned(_effectGuard, () => { UnityEngine.Object.DestroyImmediate(texture); });
            }
        }

        private static NativeStatistics BuildDepthStatistics(float[] values, float[] rawValues)
        {
            var clearDepth = SystemInfo.usesReversedZBuffer ? 0f : 1f;
            var count = Math.Min(values?.Length ?? 0, rawValues?.Length ?? 0);
            long valid = 0;
            double sum = 0;
            var min = float.PositiveInfinity;
            var max = float.NegativeInfinity;
            for (var index = 0; index < count; index++)
            {
                var raw = rawValues[index];
                var value = values[index];
                if (float.IsNaN(raw) || float.IsInfinity(raw) || Math.Abs(raw - clearDepth) <= 0.000001f) continue;
                if (float.IsNaN(value) || float.IsInfinity(value)) continue;
                valid++;
                sum += value;
                if (value < min) min = value;
                if (value > max) max = value;
            }
            return new NativeStatistics
            {
                pixelCount = count,
                validPixelCount = valid,
                validPixelRatio = count == 0 ? 0 : valid / (double)count,
                min = valid == 0 ? 0 : min,
                max = valid == 0 ? 0 : max,
                mean = valid == 0 ? 0 : sum / valid,
            };
        }

        private static byte[] BuildLinearDepthPreview(
            float[] rawValues,
            float[] linearValues,
            int width,
            int height,
            float nearClip,
            float farClip)
        {
            CheckEffect(); var texture = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
            try
            {
                var pixels = new Color32[width * height];
                var clearDepth = SystemInfo.usesReversedZBuffer ? 0f : 1f;
                var range = Math.Max(0.000001f, farClip - nearClip);
                for (var index = 0; index < pixels.Length; index++)
                {
                    var raw = rawValues[index];
                    var linear = linearValues[index];
                    if (float.IsNaN(raw) || float.IsInfinity(raw) || Math.Abs(raw - clearDepth) <= 0.000001f)
                    {
                        pixels[index] = new Color32(0, 0, 0, 255);
                        continue;
                    }
                    var normalized = Mathf.Clamp01((linear - nearClip) / range);
                    var value = (byte)Mathf.RoundToInt((1f - normalized) * 255f);
                    pixels[index] = new Color32(value, value, value, 255);
                }
                CheckEffect(); texture.SetPixels32(pixels);
                CheckEffect(); texture.Apply(false, false);
                return texture.EncodeToPNG();
            }
            finally
            {
                ReleaseOwned(_effectGuard, () => { UnityEngine.Object.DestroyImmediate(texture); });
            }
        }

        private static void ReleaseAndDestroy(RenderTexture texture)
        {
            if (texture == null) return;
            if (texture.IsCreated()) ReleaseOwned(_effectGuard, () => { texture.Release(); if (texture.IsCreated()) throw new InvalidOperationException("FLOW_SNAPSHOT_RENDER_TEXTURE_RELEASE_UNVERIFIED"); });
            ReleaseOwned(_effectGuard, () => { UnityEngine.Object.DestroyImmediate(texture); });
        }

        private static NativeUrpDepthRequirement EnableUrpDepthTexture(Camera camera)
        {
            if (GraphicsSettings.currentRenderPipeline == null) return null;
            var type = AppDomain.CurrentDomain.GetAssemblies()
                .Select(value => value.GetType("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData", false))
                .FirstOrDefault(value => value != null);
            if (type == null) return null;
            var component = camera.GetComponent(type);
            var added = false;
            if (component == null)
            {
                CheckEffect(); component = camera.gameObject.AddComponent(type);
                added = component != null;
            }
            var property = type.GetProperty("requiresDepthTexture", BindingFlags.Instance | BindingFlags.Public);
            if (component == null || property == null || !property.CanRead || !property.CanWrite)
            {
                if (added && component != null) ReleaseOwned(_effectGuard, () => UnityEngine.Object.DestroyImmediate(component));
                return null;
            }
            var previous = property.GetValue(component, null);
            CheckEffect(); property.SetValue(component, true, null);
            return new NativeUrpDepthRequirement
            {
                component = component,
                property = property,
                previousValue = previous,
                addedComponent = added,
            };
        }

        private static void RestoreUrpDepthTexture(NativeUrpDepthRequirement state)
        {
            if (state == null || state.component == null) return;
            try
            {
                if (!state.addedComponent && state.property != null && state.property.CanWrite)
                    ReleaseOwned(_effectGuard, () => { state.property.SetValue(state.component, state.previousValue, null); });
            }
            finally
            {
                if (state.addedComponent && state.component != null)
                    ReleaseOwned(_effectGuard, () => { UnityEngine.Object.DestroyImmediate(state.component); });
            }
        }

        private static bool IsUrpPipeline(RenderPipelineAsset pipeline)
        {
            if (pipeline == null) return false;
            var type = pipeline.GetType();
            return string.Equals(
                type.FullName,
                "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset",
                StringComparison.Ordinal);
        }

        private static bool RenderUrpDepthAndColor(
            Camera camera,
            RenderTexture rawDepth,
            RenderTexture linearDepth,
            Material depthMaterial)
        {
            var providerType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(value => value.GetType("CodingRiver.UPilot.FastCaptureUrpDepthCapture", false))
                .FirstOrDefault(value => value != null);
            var method = providerType?.GetMethod(
                "RenderDepthAndColor",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(Camera), typeof(RenderTexture), typeof(RenderTexture), typeof(Material) },
                null);
            if (method == null)
            {
                throw new NativeCaptureException(
                    "SNAPSHOT_URP_PROVIDER_UNAVAILABLE",
                    "The optional UPilot Snapshot URP provider is not compiled or could not be discovered.");
            }

            try
            {
                CheckEffect(); return method.Invoke(null, new object[] { camera, rawDepth, linearDepth, depthMaterial }) is bool recorded && recorded;
            }
            catch (TargetInvocationException ex)
            {
                if (_effectGuard != null && ex.InnerException != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw new NativeCaptureException(
                    "SNAPSHOT_URP_DEPTH_CAPTURE_FAILED",
                    ex.InnerException?.Message ?? ex.Message);
            }
        }

        internal static ResolvedTargets ResolveTargets(NativeRequest request)
        {
            var result = new ResolvedTargets();
            var seenTargetIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in request.targets)
            {
                var target = raw ?? new NativeTargetRequest();
                if (string.IsNullOrWhiteSpace(target.targetId)) target.targetId = "target-" + (result.targets.Count + 1).ToString(CultureInfo.InvariantCulture);
                if (!seenTargetIds.Add(target.targetId))
                {
                    result.failures.Add(new ResolvedFailure
                    {
                        request = target,
                        failure = Failure(target.targetId, "DUPLICATE_TARGET_ID", "targetId must be unique.", "resolving"),
                    });
                    continue;
                }
                var kind = (target.kind ?? string.Empty).Trim().Replace("_", string.Empty).Replace("-", string.Empty).ToLowerInvariant();
                try
                {
                    switch (kind)
                    {
                        case "camera":
                            result.targets.Add(new NativeTarget
                            {
                                request = target,
                                kind = kind,
                                camera = ResolveCamera(target),
                            });
                            break;
                        case "sceneview":
                            result.targets.Add(new NativeTarget
                            {
                                request = target,
                                kind = kind,
                                sceneView = ResolveSceneView(target),
                            });
                            break;
                        case "gameview":
                            ValidateGameViewSelector(target);
                            result.targets.Add(new NativeTarget { request = target, kind = kind });
                            break;
                        case "tooltip":
                            try {
                                var tooltip = FastCaptureWindows.ResolveNativeTooltip(target.instanceId, target.domainGeneration);
                                result.targets.Add(new NativeTarget { request = target, kind = kind, tooltip = tooltip });
                            }
                            catch (Exception ex) { throw new NativeCaptureException("SNAPSHOT_TOOLTIP_UNAVAILABLE", ex.Message); }
                            break;
                        case "editorwindow":
                            result.targets.Add(new NativeTarget
                            {
                                request = target,
                                kind = kind,
                                editorWindow = ResolveEditorWindow(target),
                            });
                            break;
                        default:
                            throw new NativeCaptureException(
                                "SNAPSHOT_TARGET_KIND_UNSUPPORTED",
                                $"Unsupported Snapshot target kind: {target.kind}");
                    }
                }
                catch (NativeCaptureException ex)
                {
                    result.failures.Add(new ResolvedFailure
                    {
                        request = target,
                        failure = Failure(target.targetId, ex.Code, ex.Message, "resolving"),
                    });
                }
            }
            return result;
        }

        private static SceneView ResolveSceneView(NativeTargetRequest target)
        {
            if (string.IsNullOrWhiteSpace(target.instanceId))
                throw new NativeCaptureException("SCENEVIEW_INSTANCE_ID_REQUIRED", "SceneView targets require the exact Unity instanceId returned by unity_editor_windows_list.");
            if (!ulong.TryParse(target.instanceId, NumberStyles.None, CultureInfo.InvariantCulture, out var wireId))
                throw new NativeCaptureException("SCENEVIEW_INSTANCE_ID_INVALID", "SceneView instanceId must be an unsigned decimal string.");
            var sceneView = FastCaptureObjectIds.ObjectFromWireId(wireId) as SceneView;
            if (sceneView == null)
                throw new NativeCaptureException("SCENEVIEW_NOT_FOUND", $"SceneView not found for instanceId={target.instanceId}.");
            ValidateEditorWindowTargetIdentity(sceneView, target);
            return sceneView;
        }

        private static EditorWindow ResolveEditorWindow(NativeTargetRequest target)
        {
            if (string.IsNullOrWhiteSpace(target.instanceId))
                throw new NativeCaptureException("EDITORWINDOW_INSTANCE_ID_REQUIRED", "EditorWindow targets require the exact Unity instanceId returned by unity_editor_windows_list.");
            if (!ulong.TryParse(target.instanceId, NumberStyles.None, CultureInfo.InvariantCulture, out var wireId))
                throw new NativeCaptureException("EDITORWINDOW_INSTANCE_ID_INVALID", "EditorWindow instanceId must be an unsigned decimal string.");
            var window = FastCaptureObjectIds.ObjectFromWireId(wireId) as EditorWindow;
            if (window == null)
                throw new NativeCaptureException("EDITORWINDOW_NOT_FOUND", $"EditorWindow not found for instanceId={target.instanceId}.");
            if (window is SceneView)
                throw new NativeCaptureException("EDITORWINDOW_KIND_MISMATCH", "Use kind=sceneView for UnityEditor.SceneView so repaint and Handles evidence can be verified.");
            ValidateEditorWindowTargetIdentity(window, target);
            return window;
        }

        internal static void ValidateEditorWindowTargetIdentity(EditorWindow window, NativeTargetRequest target)
        {
            var actualDomain = CurrentWindowDomainGeneration();
            if (!string.IsNullOrWhiteSpace(target.domainGeneration)
                && !string.Equals(target.domainGeneration, actualDomain, StringComparison.Ordinal))
            {
                throw new NativeCaptureException(
                    "WINDOW_DOMAIN_MISMATCH",
                    $"EditorWindow instanceId={target.instanceId} belongs to domainGeneration={actualDomain}; the supplied domainGeneration is stale.");
            }

            var actualType = window.GetType().FullName ?? window.GetType().Name;
            if (!string.IsNullOrWhiteSpace(target.fullTypeName)
                && !string.Equals(target.fullTypeName, actualType, StringComparison.Ordinal))
            {
                throw new NativeCaptureException(
                    "EDITORWINDOW_TYPE_MISMATCH",
                    $"EditorWindow instanceId={target.instanceId} has fullTypeName={actualType}.");
            }

            var actualTitle = window.titleContent?.text ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(target.title)
                && !string.Equals(target.title, actualTitle, StringComparison.Ordinal))
            {
                throw new NativeCaptureException(
                    "EDITORWINDOW_TITLE_MISMATCH",
                    $"EditorWindow instanceId={target.instanceId} has a different title.");
            }
        }

        private static string CurrentWindowDomainGeneration() =>
            FastCaptureWindows.DomainReloadEpoch.ToString(CultureInfo.InvariantCulture);

        private static void ValidateGameViewSelector(NativeTargetRequest target)
        {
            if (!string.IsNullOrWhiteSpace(target.instanceId) ||
                !string.IsNullOrWhiteSpace(target.hierarchyPath) ||
                !string.IsNullOrWhiteSpace(target.exactName) ||
                !string.IsNullOrWhiteSpace(target.cameraName))
            {
                throw new NativeCaptureException(
                    "GAMEVIEW_SELECTOR_INVALID",
                    "GameView targets identify the Display 0 final composite and do not accept Camera or window selectors.");
            }
            if (target.targetDisplay != 0)
                throw new NativeCaptureException("SNAPSHOT_GAMEVIEW_DISPLAY_UNSUPPORTED", "GameView Snapshot v1 supports only Display 0.");
        }

        private static Camera ResolveCamera(NativeTargetRequest target)
        {
            var selectorCount = 0;
            if (!string.IsNullOrWhiteSpace(target.instanceId)) selectorCount++;
            if (!string.IsNullOrWhiteSpace(target.hierarchyPath)) selectorCount++;
            var exactName = !string.IsNullOrWhiteSpace(target.exactName) ? target.exactName : target.cameraName;
            if (!string.IsNullOrWhiteSpace(exactName)) selectorCount++;
            if (selectorCount != 1)
                throw new NativeCaptureException("CAMERA_SELECTOR_INVALID", "Camera target must provide exactly one of instanceId, hierarchyPath, or exactName.");

            if (!string.IsNullOrWhiteSpace(target.instanceId))
            {
                if (!ulong.TryParse(target.instanceId, NumberStyles.None, CultureInfo.InvariantCulture, out var wireId))
                    throw new NativeCaptureException("CAMERA_INSTANCE_ID_INVALID", "Camera instanceId must be an unsigned decimal string.");
                var camera = FastCaptureObjectIds.ObjectFromWireId(wireId) as Camera;
                if (camera == null) throw new NativeCaptureException("CAMERA_NOT_FOUND", $"Camera not found for instanceId={target.instanceId}.");
                return camera;
            }

            var cameras = FindSceneCameras();
            var matches = !string.IsNullOrWhiteSpace(target.hierarchyPath)
                ? cameras.Where(value => string.Equals(HierarchyPath(value.transform), target.hierarchyPath, StringComparison.Ordinal)).ToArray()
                : cameras.Where(value => string.Equals(value.name, exactName, StringComparison.Ordinal)).ToArray();
            if (matches.Length == 0) throw new NativeCaptureException("CAMERA_NOT_FOUND", "No Camera matched the exact selector.");
            if (matches.Length > 1) throw new NativeCaptureException("AMBIGUOUS_CAMERA", $"Camera selector matched {matches.Length} instances; use instanceId or hierarchyPath.");
            return matches[0];
        }

        internal static void ValidateRequest(NativeRequest request)
        {
            if (request == null)
                throw new NativeCaptureException("SNAPSHOT_REQUEST_REQUIRED", "Snapshot request is required.");
            if (request.targets == null || request.targets.Length == 0)
                throw new NativeCaptureException("SNAPSHOT_TARGETS_REQUIRED", "targets must contain at least one target.");
            if (request.targets.Length > MaxTargets)
                throw new NativeCaptureException("SNAPSHOT_TARGET_LIMIT_EXCEEDED", $"A Snapshot may contain at most {MaxTargets} targets.");
            if (!string.Equals(request.syncMode, "sameFrame", StringComparison.OrdinalIgnoreCase))
                throw new NativeCaptureException("SNAPSHOT_SYNC_MODE_UNSUPPORTED", "v0.4 Snapshot supports only syncMode=sameFrame.");
            if (!string.Equals(request.completionPolicy, "allOrNothing", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(request.completionPolicy, "bestEffort", StringComparison.OrdinalIgnoreCase))
                throw new NativeCaptureException("SNAPSHOT_COMPLETION_POLICY_INVALID", "completionPolicy must be allOrNothing or bestEffort.");
            request.capturePolicy = request.capturePolicy ?? new NativePolicy();
            if (request.capturePolicy.maxStaleFrameAgeMs < 0)
                throw new NativeCaptureException("SNAPSHOT_CAPTURE_POLICY_INVALID", "maxStaleFrameAgeMs cannot be negative.");
            var defaultChannels = NormalizeChannels(request.channels);
            long pixels = 0;
            var gameViewCount = 0;
            var hasEditorPixelTarget = false;
            foreach (var target in request.targets)
            {
                if (target == null) continue;
                var targetKind = (target.kind ?? string.Empty).Trim().Replace("_", string.Empty).Replace("-", string.Empty).ToLowerInvariant();
                if (targetKind == "gameview") gameViewCount++;
                if (targetKind == "sceneview" || targetKind == "editorwindow" || targetKind == "tooltip") hasEditorPixelTarget = true;
                var channels = target.channels != null && target.channels.Length > 0
                    ? NormalizeChannels(target.channels)
                    : defaultChannels;
                if (target.depthPreview && !channels.Contains("lineardepth"))
                    throw new NativeCaptureException(
                        "SNAPSHOT_DEPTH_PREVIEW_REQUIRES_LINEAR_DEPTH",
                        "depthPreview=true requires the linearDepth channel.");
                var outputCount = channels.Count + (target.depthPreview ? 1 : 0);
                pixels += (long)ClampDimension(target.width, 1280)
                          * ClampDimension(target.height, 720)
                          * outputCount;
            }
            if (gameViewCount > 1)
                throw new NativeCaptureException("SNAPSHOT_GAMEVIEW_TARGET_LIMIT", "A Snapshot may contain at most one true GameView target.");
            if (gameViewCount > 0 && hasEditorPixelTarget)
                throw new NativeCaptureException(
                    "SNAPSHOT_SYNC_TARGET_COMBINATION_UNSUPPORTED",
                    "A sameFrame Snapshot may combine GameView with Camera targets, but not with SceneView or EditorWindow repaint captures.");
            if (pixels > MaxPixels)
                throw new NativeCaptureException("SNAPSHOT_PIXEL_BUDGET_EXCEEDED", $"Requested {pixels} pixels; maximum is {MaxPixels}.");
        }

        private static void ValidateEvidencePolicy(
            NativeProvenance provenance,
            NativePolicy policy)
        {
            policy = policy ?? new NativePolicy();
            if (provenance == null)
                throw new NativeCaptureException("SNAPSHOT_PROVENANCE_MISSING", "Capture did not produce provenance evidence.");
            if (policy.requireVerifiedPixels && !provenance.pixelSourceVerified)
                throw new NativeCaptureException("SNAPSHOT_PIXELS_UNVERIFIED", "Capture pixels were not verified against the requested Unity target.");
            if (!policy.allowOcclusionSensitive && provenance.occlusionSensitive)
                throw new NativeCaptureException("SNAPSHOT_OCCLUSION_SENSITIVE", "Capture depends on visible, unobstructed operating-system pixels.");
            if (!policy.allowFallback && (provenance.degraded || (provenance.fallbackChain?.Length ?? 0) > 0))
                throw new NativeCaptureException("SNAPSHOT_FALLBACK_REJECTED", "Capture used a fallback while capturePolicy.allowFallback=false.");
        }

        private static NativeCameraEvidence BuildCameraEvidence(Camera camera) => new NativeCameraEvidence
        {
            instanceId = WireId(camera),
            name = camera.name,
            hierarchyPath = HierarchyPath(camera.transform),
            scenePath = camera.gameObject.scene.path,
            nearClip = camera.nearClipPlane,
            farClip = camera.farClipPlane,
            orthographic = camera.orthographic,
            fieldOfView = camera.fieldOfView,
            orthographicSize = camera.orthographicSize,
            aspect = camera.aspect,
            targetDisplay = camera.targetDisplay,
            usesReversedZBuffer = SystemInfo.usesReversedZBuffer,
            viewMatrix = MatrixValues(camera.worldToCameraMatrix),
            projectionMatrix = MatrixValues(camera.projectionMatrix),
            cameraToWorldMatrix = MatrixValues(camera.cameraToWorldMatrix),
        };

        private static string ReadUrpRenderType(Camera camera)
        {
            var component = camera.GetComponent("UniversalAdditionalCameraData");
            if (component == null) return string.Empty;
            var property = component.GetType().GetProperty("renderType");
            return property?.GetValue(component, null)?.ToString() ?? string.Empty;
        }

        private static Camera[] FindSceneCameras() => Resources.FindObjectsOfTypeAll<Camera>()
            .Where(value => value != null && !EditorUtility.IsPersistent(value) && value.gameObject.scene.IsValid())
            .ToArray();

        private static string HierarchyPath(Transform transform)
        {
            var parts = new Stack<string>();
            for (var current = transform; current != null; current = current.parent) parts.Push(current.name);
            return string.Join("/", parts.ToArray());
        }

        private static float[] MatrixValues(Matrix4x4 matrix)
        {
            var values = new float[16];
            for (var row = 0; row < 4; row++)
                for (var column = 0; column < 4; column++)
                    values[row * 4 + column] = matrix[row, column];
            return values;
        }

        private static int ClampDimension(int value, int fallback) => Mathf.Clamp(value <= 0 ? fallback : value, 1, 4096);
        private static long UtcNowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private static string WireId(UnityEngine.Object value) => FastCaptureObjectIds.ToWireId(value).ToString(CultureInfo.InvariantCulture);

        private static NativeFailure Failure(string targetId, string code, string message, string stage) =>
            new NativeFailure { targetId = targetId, code = code, message = message, stage = stage };

        internal sealed class NativeTarget
        {
            public NativeTargetRequest request;
            public string kind;
            public Camera camera;
            public SceneView sceneView;
            public EditorWindow editorWindow;
            public UnityEngine.Object tooltip;
        }

        internal static string ImageLayout(int width, int height) => width <= 0 || height <= 0 ? "unknown"
            : width == height ? "square" : width > height ? "landscape" : "portrait";

        internal static bool AspectMatches(int sourceWidth, int sourceHeight, int width, int height) =>
            sourceWidth > 0 && sourceHeight > 0 && width > 0 && height > 0
            && (long)sourceWidth * height == (long)width * sourceHeight;

        private sealed class NativeGameViewCapture
        {
            public byte[] bytes;
            public int screenWidth;
            public int screenHeight;
            public long capturedAt;
            public int width;
            public int height;
            public bool runInBackgroundForced;
            public bool verticalFlipApplied;
            public RectInt contentRect;
        }

        private sealed class GameViewCaptureRunner : MonoBehaviour
        {
            private TaskCompletionSource<NativeGameViewCapture> _completion;
            private double _deadline;
            private bool _previousRunInBackground;
            private bool _runInBackgroundForced;
            private bool _finished;
            private Action _flowGuard;
            private NativeOwnership _flowOwnership;
            private Coroutine _captureCoroutine;

            public static Task<NativeGameViewCapture> CaptureAsync(int width, int height, double timeoutSeconds, Action flowGuard = null)
            {
                flowGuard?.Invoke();
                var ownership = _ownership;
                GameObject host = null;
                try
                {
                    host = new GameObject("UPilot Snapshot GameView Capture") { hideFlags = HideFlags.HideAndDontSave };
                    flowGuard?.Invoke(); var runner = host.AddComponent<GameViewCaptureRunner>();
                    runner._flowGuard = flowGuard; runner._flowOwnership = ownership;
                    return runner.Begin(width, height, timeoutSeconds);
                }
                catch
                {
                    if (host != null)
                    {
                        using var scope = new NativeScope(flowGuard, ownership);
                        var originalHost = host;
                        ReleaseOwned(flowGuard, () => UnityEngine.Object.DestroyImmediate(originalHost));
                    }
                    throw;
                }
            }

            private Task<NativeGameViewCapture> Begin(int width, int height, double timeoutSeconds)
            {
                _completion = new TaskCompletionSource<NativeGameViewCapture>();
                _deadline = EditorApplication.timeSinceStartup + Math.Max(1.0, timeoutSeconds);
                _previousRunInBackground = Application.runInBackground;
                _runInBackgroundForced = !_previousRunInBackground;
                try
                {
                    _flowGuard?.Invoke(); Application.runInBackground = true;
                    EditorApplication.update += CheckTimeout;
                    AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
                    _flowGuard?.Invoke(); _captureCoroutine = StartCoroutine(CaptureAtEndOfFrame(width, height));
                }
                catch (Exception error) { Complete(null, error); }
                return _completion.Task;
            }

            private IEnumerator CaptureAtEndOfFrame(int width, int height)
            {
                yield return new WaitForEndOfFrame();
                if (_finished) yield break;
                RenderTexture target = null; NativeGameViewCapture captured = null; Exception failure = null;
                var scope = new NativeScope(_flowGuard, _flowOwnership);
                try
                {
                    _flowGuard?.Invoke(); int sourceWidth = Screen.width, sourceHeight = Screen.height;
                    if (sourceWidth <= 0 || sourceHeight <= 0) throw new InvalidOperationException("GameView has no valid screen-sized capture surface.");
                    _flowGuard?.Invoke(); target = new RenderTexture(sourceWidth, sourceHeight, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
                    { name = "UPilot Snapshot GameView Composite", filterMode = FilterMode.Bilinear, hideFlags = HideFlags.HideAndDontSave,
                        useDynamicScale = false, useMipMap = false, autoGenerateMips = false };
                    _flowGuard?.Invoke(); target.Create();
                    if (!target.IsCreated()) throw new InvalidOperationException("Failed to allocate the GameView composite render target.");
                    long capturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    _flowGuard?.Invoke(); ScreenCapture.CaptureScreenshotIntoRenderTexture(target);
                    bool flipVertically = SystemInfo.graphicsUVStartsAtTop;
                    var bytes = ReadGameViewPng(target, width, height, flipVertically, out var contentRect);
                    _flowGuard?.Invoke(); captured = new NativeGameViewCapture { bytes = bytes, screenWidth = sourceWidth, screenHeight = sourceHeight,
                        capturedAt = capturedAt, width = width, height = height, runInBackgroundForced = _runInBackgroundForced,
                        verticalFlipApplied = flipVertically, contentRect = contentRect };
                }
                catch (Exception error) { failure = error; }
                finally
                {
                    ReleaseOwned(_flowGuard, () => ReleaseAndDestroy(target));
                    try { scope.RequireCleanupVerified(); } catch (Exception cleanupError) { if (failure == null) failure = cleanupError; }
                    scope.Dispose();
                }
                _captureCoroutine = null;
                Complete(captured, failure); // Native producer has stopped before Task completion; failed releases remain retained.
            }

            private void CheckTimeout()
            {
                if (_finished) return;
                if (_flowGuard != null)
                {
                    try
                    {
                        _flowGuard();
                        if (Application.isBatchMode || EditorWindow.focusedWindow is SceneView)
                            throw new NativeCaptureException("FLOW_GAMEVIEW_END_OF_FRAME_UNAVAILABLE", "The original GameView end-of-frame wait cannot advance in batch mode or while SceneView is focused; capture stopped without changing focus.");
                    }
                    catch (Exception error) { Complete(null, error); }
                    return; // The original owner supplies the sole deadline for Flow captures.
                }
                if (EditorApplication.timeSinceStartup < _deadline) return;
                Complete(null, new TimeoutException(
                    "GameView did not reach an end-of-frame capture point within the Snapshot timeout."));
            }

            private void Complete(NativeGameViewCapture result, Exception error)
            {
                if (_finished) return;
                _finished = true; EditorApplication.update -= CheckTimeout;
                AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
                // Cancel the exact technical producer even when no future business effect is admissible.
                // This prevents a stalled WaitForEndOfFrame from capturing after owner expiry.
                if (_captureCoroutine != null) { StopCoroutine(_captureCoroutine); _captureCoroutine = null; }
                var scope = new NativeScope(_flowGuard, _flowOwnership);
                try
                {
                    ReleaseOwned(_flowGuard, () => { Application.runInBackground = _previousRunInBackground; if (Application.runInBackground != _previousRunInBackground) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_BASELINE_UNVERIFIED"); });
                    if (this != null && gameObject != null)
                    {
                        var originalHost = gameObject;
                        ReleaseOwned(_flowGuard, () => { if (_flowGuard == null) UnityEngine.Object.Destroy(originalHost); else UnityEngine.Object.DestroyImmediate(originalHost); });
                    }
                    try { scope.RequireCleanupVerified(); } catch (Exception cleanupError) { if (error == null) error = cleanupError; }
                }
                finally { scope.Dispose(); }
                if (error == null) _completion.TrySetResult(result); else _completion.TrySetException(error);
            }

            private void BeforeReload() => Complete(null, new OperationCanceledException("GameView capture ended before domain reload."));

            private void OnDisable()
            {
                if (!_finished && _completion != null) Complete(null, new OperationCanceledException("GameView capture runner was disabled."));
            }

            private void OnDestroy()
            {
                if (_finished || _completion == null) return;
                Complete(null, new OperationCanceledException("GameView Snapshot runner was destroyed before capture completed."));
            }
        }

        private sealed class NativeCameraChannels
        {
            public int Width;
            public int Height;
            public string CaptureApi;
            public byte[] ColorBytes;
            public byte[] RawDepthBytes;
            public byte[] LinearDepthBytes;
            public byte[] LinearDepthPreviewBytes;
            public NativeStatistics RawDepthStatistics;
            public NativeStatistics LinearDepthStatistics;
        }

        private sealed class NativeDepthReadback
        {
            public byte[] Bytes;
            public float[] Values;
            public NativeStatistics Statistics;
        }

        private sealed class NativeUrpDepthRequirement
        {
            public Component component;
            public PropertyInfo property;
            public object previousValue;
            public bool addedComponent;
        }

        internal sealed class ResolvedTargets
        {
            public readonly List<NativeTarget> targets = new List<NativeTarget>();
            public readonly List<ResolvedFailure> failures = new List<ResolvedFailure>();
        }

        internal sealed class ResolvedFailure
        {
            public NativeTargetRequest request;
            public NativeFailure failure;
        }

        internal sealed class EditorCompletion : System.Runtime.CompilerServices.INotifyCompletion
        {
            private readonly Task task;
            private bool interrupted;

            private readonly bool nextUpdate;
            public EditorCompletion(Task task, bool nextUpdate = false) { this.task = task; this.nextUpdate = nextUpdate; }
            public EditorCompletion GetAwaiter() => this;
            public bool IsCompleted => !nextUpdate && task.IsCompleted;
            public void GetResult()
            {
                if (interrupted && nextUpdate) throw new OperationCanceledException("FastCapture interrupted by Domain Reload.");
                if (interrupted && !task.IsCompleted)
                    throw new InvalidOperationException("SCENEVIEW_DOMAIN_RELOAD");
                task.GetAwaiter().GetResult();
            }

            public void OnCompleted(Action continuation)
            {
                EditorApplication.CallbackFunction update = null;
                AssemblyReloadEvents.AssemblyReloadCallback reload = null;
                var resumed = false;
                Action resume = () =>
                {
                    if (resumed) return;
                    resumed = true;
                    EditorApplication.update -= update;
                    AssemblyReloadEvents.beforeAssemblyReload -= reload;
                    continuation();
                };
                update = () => { if (task.IsCompleted) resume(); };
                reload = () => { interrupted = true; resume(); };
                EditorApplication.update += update;
                AssemblyReloadEvents.beforeAssemblyReload += reload;
            }
        }

        private static NativeWindowRect WindowRect(int left, int top, int right, int bottom)
        {
            return new NativeWindowRect
            {
                left = left,
                top = top,
                right = right,
                bottom = bottom,
            };
        }

        internal sealed class NativeCaptureException : Exception
        {
            public string Code { get; }
            public NativeCaptureException(string code, string message) : base(message) { Code = code; }
        }
        private const int MaxTargets = 16;
        private const long MaxPixels = 64L * 1024L * 1024L;
        internal static Func<Task> BeforeSceneReadbackForTests;
        internal static string Kind(string value) => (value ?? "").Replace("_", "").Replace("-", "").Trim().ToLowerInvariant();
        private static string AddImage(NativeBatch batch, string targetId, string unusedName,
            string role, string unusedSuffix, byte[] bytes, string mime, string encoding, string units,
            int width, int height, NativeStatistics statistics, bool evidence)
        {
            CheckEffect();
            var region = CurrentOwnership?.region;
            var id = targetId + "/" + role;
            batch.artifacts.Add(new NativeImage { artifactId=id, targetId=targetId, role=role,
                encoded=bytes, capturedAtUtcMs=UtcNowMs(), bytes=bytes.LongLength, mimeType=mime, encoding=encoding, units=units,
                width=region?.Width ?? width, height=region?.Height ?? height, statistics=statistics,
                acceptedAsEvidence=evidence });
            return id;
        }
        internal static async Task<NativeBatch> CaptureAsync(NativeRequest request, ResolvedTargets resolved,
            Action checkOwner, NativeOwnership ownership)
        {
            Exception lastGuardFailure = null;
            void Guard()
            {
                try { checkOwner(); }
                catch (Exception error) { lastGuardFailure = error; throw; }
            }
            Action guard = Guard;
            var batch = new NativeBatch();
            foreach (var failed in resolved.failures) batch.failures.Add(failed.failure);
            bool all = request.completionPolicy.Equals("allOrNothing", StringComparison.OrdinalIgnoreCase);
            if (all && batch.failures.Count > 0) return batch;
            int frame = resolved.targets.Any(t => t.kind == "gameview") || resolved.targets.Count==1 && resolved.targets[0].kind=="sceneview" ? -1 : Time.frameCount;
            foreach (var target in resolved.targets.OrderBy(t => t.kind == "gameview" ? 0 : 1))
            {
                guard();
                try
                {
                    Task capture;
                    using (var scope = new NativeScope(guard, ownership))
                    {
                        if (target.kind == "camera") { CaptureCamera(batch,target.request,target.camera,request.channels,request.capturePolicy,guard); capture=Task.CompletedTask; }
                        else if (target.kind == "editorwindow" || target.kind == "tooltip") { CaptureWindow(batch,target.request,target.kind=="tooltip"?target.tooltip:target.editorWindow,request.channels,request.capturePolicy,guard); capture=Task.CompletedTask; }
                        else if (target.kind == "sceneview") capture=CaptureScene(batch,target.request,target.sceneView,request.channels,request.capturePolicy,guard);
                        else capture=CaptureGameView(batch,target.request,request.channels,request.capturePolicy,guard);
                        scope.RequireCleanupVerified();
                    }
                    await new EditorCompletion(capture);
                    guard(); ownership.RequireCleanupVerified();
                    if (frame < 0) frame=Time.frameCount;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error)
                {
                    // A failed owner check still selects the terminal result. Keep a separate
                    // native failure even if that check expires while the original capture unwinds.
                    bool reportTarget = !ReferenceEquals(error, lastGuardFailure);
                    try { guard(); reportTarget = true; }
                    finally
                    {
                        if (reportTarget && !(error is UnverifiedReleaseException))
                        {
                            if (ownership.reportFailure != null) ownership.reportFailure(error); else PackageDiagnostics.LogException("FastCapture", error);
                        }
                    }
                    batch.failures.Add(new NativeFailure { targetId=target.request.targetId, code=error is NativeCaptureException e ? e.Code : error is NativeWindowCaptureException w && w.Diagnostics?.originalError == "WINDOW_CHANGED_DURING_CAPTURE" ? "WINDOW_CHANGED_DURING_CAPTURE" : "SNAPSHOT_TARGET_CAPTURE_FAILED", message=error.Message, stage="capture", captureDiagnostics=(error as NativeWindowCaptureException)?.Diagnostics });
                    if (all) break;
                }
                if (frame >= 0 && frame != Time.frameCount)
                { batch.failures.Add(new NativeFailure { targetId=target.request.targetId, code="FRAME_ADVANCED_DURING_CAPTURE", message="sameFrame capture advanced frames.", stage="capture" }); break; }
            }
            batch.frame.frameCount=frame; batch.frame.capturedAtUtcMs=UtcNowMs();
            batch.frame.fixedTime=Time.fixedTime; batch.frame.playModeState=EditorApplication.isPlaying?"play":"edit";
            return batch;
        }

}
}
