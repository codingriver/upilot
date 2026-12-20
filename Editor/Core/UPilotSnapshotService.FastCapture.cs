using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
namespace CodingRiver.UPilot
{
    public sealed partial class UPilotSnapshotService
    {
        internal static FastCaptureRequest ToFastCaptureRequest(SnapshotCapturePayload request, string outputDirectory)
        {
            for (int i = 0; i < request.targets.Length; i++)
                if (string.IsNullOrWhiteSpace(request.targets[i].targetId)) request.targets[i].targetId = "target-" + (i + 1);
            var policy = request.capturePolicy ?? new SnapshotCapturePolicyPayload();
            return new FastCaptureRequest { OutputDirectory = outputDirectory, CompletionPolicy = request.completionPolicy,
                PixelPolicy = new FastCapturePixelPolicy { RequireVerifiedPixels = policy.requireVerifiedPixels,
                    AllowFallback = policy.allowFallback, AllowOcclusionSensitive = policy.allowOcclusionSensitive,
                    AllowStaleFrame = policy.allowStaleFrame, MaxStaleFrameAgeMs = policy.maxStaleFrameAgeMs },
                Targets = request.targets.Select(t => new FastCaptureTarget { TargetId = t.targetId, Kind = t.kind,
                    InstanceId = t.instanceId, DomainGeneration = t.domainGeneration, HierarchyPath = t.hierarchyPath,
                    ExactName = t.exactName, CameraName = t.cameraName, FullTypeName = t.fullTypeName, Title = t.title,
                    RequireContentRect = t.requireContentRect, TargetDisplay = t.targetDisplay,
                    Channels = t.channels != null && t.channels.Length > 0 ? t.channels : request.channels,
                    DepthPreview = t.depthPreview, Width = ClampDimension(t.width, 1280), Height = ClampDimension(t.height, 720) }).ToArray() };
        }

        private static async Task ApplyFastCaptureResultAsync(SnapshotJobPayload job, FastCaptureResult result, Action guard, bool hashFiles)
        {
            guard();
            job.frame = new SnapshotFramePayload { frameCount = result.FrameCount, fixedTime = result.FixedTime,
                playModeState = result.PlayModeState, capturedAtUtcMs = result.Files.Length == 0 ? 0 : result.Files.Max(f => f.CapturedAtUtcMs) };
            foreach (var file in result.Files)
            {
                string digest = "";
                if (hashFiles)
                {
                    // Formal evidence reads the completed original file once, off the Editor thread.
                    var hash = Task.Run(() => { using var stream = File.OpenRead(file.Path);
                        using var sha = SHA256.Create(); return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant(); });
                    await new FastCaptureNative.EditorCompletion(hash);
                    digest = hash.GetAwaiter().GetResult();
                    guard();
                }
                job.artifacts.Add(new SnapshotArtifactPayload { artifactId = "artifact-" + Guid.NewGuid().ToString("N"),
                    targetId = file.TargetId, role = file.Channel, path = file.Path, mimeType = file.MimeType,
                    encoding = file.Encoding, units = file.Units, width = file.Width, height = file.Height, bytes = file.Bytes,
                    sha256 = digest, statistics = FromFastCapture(file.DepthStatistics),
                    acceptedAsEvidence = result.Targets.Any(t => t.TargetId == file.TargetId && t.Success) && result.Cleanup.ResourcesReleased });
            }
            foreach (var target in result.Targets)
            {
                var requested = job.request.targets.First(t => t.targetId == target.TargetId);
                job.targets.Add(new SnapshotTargetResultPayload { targetId = target.TargetId, kind = target.Kind,
                    requested = requested, status = target.Success ? "completed" : "failed", success = target.Success,
                    camera = FromFastCapture(target.Camera), editorWindow = FromFastCapture(target.EditorWindow),
                    gameView = FromFastCapture(target.GameView), provenance = FromFastCapture(target.Provenance),
                    artifactIds = job.artifacts.Where(a => a.targetId == target.TargetId).Select(a => a.artifactId).ToArray() });
                if (!target.Success)
                {
                    var failure = Failure(target.TargetId, target.ErrorCode ?? result.ErrorCode, target.Message ?? result.Message, "capture");
                    if (!string.IsNullOrEmpty(target.CaptureDiagnosticsJson)) failure.captureDiagnostics = UnityEngine.JsonUtility.FromJson<EditorWindowPixelCapture>(target.CaptureDiagnosticsJson);
                    job.failures.Add(failure);
                }
            }
            if (result.Code != FastCaptureResultCode.Success && job.failures.Count == 0)
                job.failures.Add(Failure("", result.ErrorCode, result.Message, "capture"));
        }
        private static SnapshotWindowRectPayload FromFastCapture(FastCaptureWindowRect value) => value == null ? null : new SnapshotWindowRectPayload {
            coordinateSpace = value.CoordinateSpace,
            left = value.Left,
            top = value.Top,
            right = value.Right,
            bottom = value.Bottom,
        };
        private static SnapshotCameraEvidencePayload FromFastCapture(FastCaptureCameraEvidence value) => value == null ? null : new SnapshotCameraEvidencePayload {
            instanceId = value.InstanceId,
            name = value.Name,
            hierarchyPath = value.HierarchyPath,
            scenePath = value.ScenePath,
            nearClip = value.NearClip,
            farClip = value.FarClip,
            orthographic = value.Orthographic,
            fieldOfView = value.FieldOfView,
            orthographicSize = value.OrthographicSize,
            aspect = value.Aspect,
            targetDisplay = value.TargetDisplay,
            usesReversedZBuffer = value.UsesReversedZBuffer,
            viewMatrix = value.ViewMatrix,
            projectionMatrix = value.ProjectionMatrix,
            cameraToWorldMatrix = value.CameraToWorldMatrix,
        };
        private static SnapshotEditorWindowEvidencePayload FromFastCapture(FastCaptureWindowEvidence value) => value == null ? null : new SnapshotEditorWindowEvidencePayload {
            instanceId = value.InstanceId,
            domainGeneration = value.DomainGeneration,
            title = value.Title,
            fullTypeName = value.FullTypeName,
            focused = value.Focused,
            x = value.X,
            y = value.Y,
            width = value.Width,
            height = value.Height,
            pixelsPerPoint = value.PixelsPerPoint,
            contentRectVerified = value.ContentRectVerified,
            cropComplete = value.CropComplete,
            includesDecorations = value.IncludesDecorations,
            geometrySource = value.GeometrySource,
            hostRect = FromFastCapture(value.HostRect),
            contentRect = FromFastCapture(value.ContentRect),
            cropRect = FromFastCapture(value.CropRect),
            contentLeft = value.ContentLeft,
            contentTop = value.ContentTop,
            contentRight = value.ContentRight,
            contentBottom = value.ContentBottom,
            cropLeft = value.CropLeft,
            cropTop = value.CropTop,
            cropRight = value.CropRight,
            cropBottom = value.CropBottom,
        };
        private static SnapshotGameViewEvidencePayload FromFastCapture(FastCaptureGameViewEvidence value) => value == null ? null : new SnapshotGameViewEvidencePayload {
            targetDisplay = value.TargetDisplay,
            screenWidth = value.ScreenWidth,
            screenHeight = value.ScreenHeight,
            requestedWidth = value.RequestedWidth,
            requestedHeight = value.RequestedHeight,
            outputWidth = value.OutputWidth,
            outputHeight = value.OutputHeight,
            capturedAt = value.CapturedAt,
            sourceLayout = value.SourceLayout,
            outputLayout = value.OutputLayout,
            aspectRatioMatches = value.AspectRatioMatches,
            aspectWarning = value.AspectWarning,
            readbackPath = value.ReadbackPath,
            contentOrientation = value.ContentOrientation,
            compositionComplete = value.CompositionComplete,
            internalCrop = value.InternalCrop,
            resizeMode = value.ResizeMode,
            verticalFlipApplied = value.VerticalFlipApplied,
            contentLeft = value.ContentLeft,
            contentTop = value.ContentTop,
            contentWidth = value.ContentWidth,
            contentHeight = value.ContentHeight,
            playMode = value.PlayMode,
            runInBackgroundForced = value.RunInBackgroundForced,
        };
        private static SnapshotProvenancePayload FromFastCapture(FastCaptureProvenance value) => value == null ? null : new SnapshotProvenancePayload {
            captureApi = value.CaptureApi,
            pixelSourceVerified = value.PixelSourceVerified,
            occlusionSensitive = value.OcclusionSensitive,
            degraded = value.Degraded,
            degradeReason = value.DegradeReason,
            originalError = value.OriginalError,
            fallbackChain = value.FallbackChain,
            matchedFullTypeName = value.MatchedFullTypeName,
            matchedInstanceId = value.MatchedInstanceId,
            windowHandle = value.WindowHandle,
            unityProcessId = value.UnityProcessId,
            foreground = value.Foreground,
            repaintRequestedAtUtcMs = value.RepaintRequestedAtUtcMs,
            repaintObservedAtUtcMs = value.RepaintObservedAtUtcMs,
            repaintSequence = value.RepaintSequence,
            includesSceneGui = value.IncludesSceneGui,
            includesHandles = value.IncludesHandles,
            pixelsPerPoint = value.PixelsPerPoint,
            contentRectVerified = value.ContentRectVerified,
            cropComplete = value.CropComplete,
            includesDecorations = value.IncludesDecorations,
            geometrySource = value.GeometrySource,
            hostRect = FromFastCapture(value.HostRect),
            contentRect = FromFastCapture(value.ContentRect),
            cropRect = FromFastCapture(value.CropRect),
        };
        private static SnapshotNumericStatisticsPayload FromFastCapture(FastCaptureDepthStatistics value) => value == null ? null : new SnapshotNumericStatisticsPayload {
            pixelCount = value.PixelCount,
            validPixelCount = value.ValidPixelCount,
            validPixelRatio = value.ValidPixelRatio,
            min = value.Min,
            max = value.Max,
            mean = value.Mean,
        };
    }
}
