// -----------------------------------------------------------------------
// UPilot Editor - https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class SnapshotStartMessage { public SnapshotCapturePayload payload; }

    [Serializable]
    public sealed class SnapshotIdMessage { public SnapshotIdPayload payload; }

    [Serializable]
    public sealed class SnapshotIdPayload
    {
        public string snapshotId = string.Empty;
        public string detailLevel = "summary";
    }

    [Serializable]
    public sealed class SnapshotCapturePayload
    {
        public SnapshotTargetRequestPayload[] targets = Array.Empty<SnapshotTargetRequestPayload>();
        public string[] channels = { "color" };
        public string syncMode = "sameFrame";
        public string completionPolicy = "allOrNothing";
        public SnapshotCapturePolicyPayload capturePolicy = new SnapshotCapturePolicyPayload();
        public string outputDirectory = string.Empty;
        public string requestKey = string.Empty;
    }

    [Serializable]
    public sealed class SnapshotCapturePolicyPayload
    {
        public bool requireVerifiedPixels = true;
        public bool allowFallback;
        public bool allowOcclusionSensitive;
        public bool allowStaleFrame;
        public int maxStaleFrameAgeMs;
    }

    [Serializable]
    public sealed class SnapshotTargetRequestPayload
    {
        public string targetId = string.Empty;
        public string kind = "camera";
        public string instanceId = string.Empty;
        public string domainGeneration = string.Empty;
        public string hierarchyPath = string.Empty;
        public string exactName = string.Empty;
        public string cameraName = string.Empty;
        public string fullTypeName = string.Empty;
        public string title = string.Empty;
        public bool requireContentRect;
        public int targetDisplay;
        public string[] channels = Array.Empty<string>();
        public bool depthPreview;
        public int width = 1280;
        public int height = 720;
    }

    [Serializable]
    public sealed class SnapshotCameraInfoPayload
    {
        public string instanceId;
        public string name;
        public string hierarchyPath;
        public string scenePath;
        public bool active;
        public bool enabled;
        public int targetDisplay;
        public float depth;
        public string renderPipeline;
        public string renderType;
    }

    [Serializable]
    public sealed class SnapshotCameraListPayload
    {
        public int count;
        public SnapshotCameraInfoPayload[] cameras = Array.Empty<SnapshotCameraInfoPayload>();
    }

    [Serializable]
    public sealed class SnapshotEnvironmentPayload
    {
        public string unityVersion;
        public string platform;
        public string graphicsApi;
        public string colorSpace;
        public string renderPipeline;
        public string renderPipelineVersion;
        public string editorWindowState = "unknown";
        public bool editorMinimized;
    }

    [Serializable]
    public sealed class SnapshotFramePayload
    {
        public int frameCount;
        public float fixedTime;
        public string playModeState;
        public long capturedAtUtcMs;
    }

    [Serializable]
    public sealed class SnapshotCameraEvidencePayload
    {
        public string instanceId;
        public string name;
        public string hierarchyPath;
        public string scenePath;
        public float nearClip;
        public float farClip;
        public bool orthographic;
        public float fieldOfView;
        public float orthographicSize;
        public float aspect;
        public int targetDisplay;
        public bool usesReversedZBuffer;
        public float[] viewMatrix = Array.Empty<float>();
        public float[] projectionMatrix = Array.Empty<float>();
        public float[] cameraToWorldMatrix = Array.Empty<float>();
    }

    [Serializable]
    public sealed class SnapshotWindowRectPayload
    {
        public string coordinateSpace = "screenPixels";
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [Serializable]
    public sealed class SnapshotEditorWindowEvidencePayload
    {
        public string instanceId;
        public string domainGeneration;
        public string title;
        public string fullTypeName;
        public bool focused;
        public float x;
        public float y;
        public float width;
        public float height;
        public float pixelsPerPoint;
        public bool contentRectVerified;
        public bool cropComplete;
        public bool includesDecorations;
        public string geometrySource;
        public SnapshotWindowRectPayload hostRect;
        public SnapshotWindowRectPayload contentRect;
        public SnapshotWindowRectPayload cropRect;
        public int contentLeft;
        public int contentTop;
        public int contentRight;
        public int contentBottom;
        public int cropLeft;
        public int cropTop;
        public int cropRight;
        public int cropBottom;
    }

    [Serializable]
    public sealed class SnapshotGameViewEvidencePayload
    {
        public int targetDisplay;
        public int screenWidth;
        public int screenHeight;
        public int requestedWidth;
        public int requestedHeight;
        public int outputWidth;
        public int outputHeight;
        public long capturedAt;
        public string sourceLayout;
        public string outputLayout;
        public bool aspectRatioMatches;
        public string aspectWarning;
        public string readbackPath = "RenderTexture->Texture2D.ReadPixels->EncodeToPNG (no explicit flip)";
        public string contentOrientation = "unverified";
        public string compositionComplete = "unverified";
        public string internalCrop = "unknown";
        public string resizeMode;
        public bool verticalFlipApplied;
        public int contentLeft;
        public int contentTop;
        public int contentWidth;
        public int contentHeight;
        public bool playMode;
        public bool runInBackgroundForced;
    }

    [Serializable]
    public sealed class SnapshotProvenancePayload
    {
        public string captureApi;
        public bool pixelSourceVerified;
        public bool occlusionSensitive;
        public bool degraded;
        public string degradeReason;
        public string originalError;
        public string[] fallbackChain = Array.Empty<string>();
        public string matchedFullTypeName;
        public string matchedInstanceId;
        public long windowHandle;
        public int unityProcessId;
        public bool foreground;
        public long repaintRequestedAtUtcMs;
        public long repaintObservedAtUtcMs;
        public long repaintSequence;
        public bool includesSceneGui;
        public bool includesHandles;
        public float pixelsPerPoint;
        public bool contentRectVerified;
        public bool cropComplete;
        public bool includesDecorations;
        public string geometrySource;
        public SnapshotWindowRectPayload hostRect;
        public SnapshotWindowRectPayload contentRect;
        public SnapshotWindowRectPayload cropRect;
    }

    [Serializable]
    public sealed class SnapshotNumericStatisticsPayload
    {
        public long pixelCount;
        public long validPixelCount;
        public double validPixelRatio;
        public float min;
        public float max;
        public double mean;
    }

    [Serializable]
    public sealed class SnapshotArtifactPayload
    {
        public string artifactId;
        public string targetId;
        public string role;
        public string path;
        public string mimeType;
        public string encoding;
        public string units;
        public long bytes;
        public int width;
        public int height;
        public string sha256;
        public bool acceptedAsEvidence;
        public SnapshotNumericStatisticsPayload statistics;
    }

    [Serializable]
    public sealed class SnapshotFailurePayload
    {
        public EditorWindowPixelCapture captureDiagnostics;
        public string targetId;
        public string code;
        public string message;
        public string stage;
    }

    [Serializable]
    public sealed class SnapshotTargetResultPayload
    {
        public string targetId;
        public string kind;
        public string status;
        public bool success;
        public SnapshotTargetRequestPayload requested;
        public SnapshotCameraEvidencePayload camera;
        public SnapshotEditorWindowEvidencePayload editorWindow;
        public SnapshotGameViewEvidencePayload gameView;
        public SnapshotProvenancePayload provenance;
        public string[] artifactIds = Array.Empty<string>();
    }

    [Serializable]
    public sealed class SnapshotProgress
    {
        public string stage = "queued";
        public long lastProgressAtUtcMs, elapsedMs, deadlineAtUtcMs;
        public bool editorPaused, cleanupVerified;
        public string lastCaptureStage;
        public string[] cleanupErrors = Array.Empty<string>();
    }

    [Serializable]
    public sealed class SnapshotJobPayload
    {
        public string serviceLifecycleId;
        public int snapshotSchemaVersion = 1;
        public int persistenceSchemaVersion = 2;
        public long snapshotSequence;
        public string persistenceStatus = "pending";
        public string persistenceError = "";
        public bool persistenceRecovered;
        public long manifestBytes;
        public string snapshotId;
        public string status;
        public bool terminal;
        public bool success;
        public string requestHash;
        public string requestKey;
        public string phase;
        public string completionPolicy;
        public long startedAtUtcMs;
        public long updatedAtUtcMs;
        public long endedAtUtcMs;
        public volatile bool cancelRequested;
        public SnapshotProgress diagnostics = new SnapshotProgress();
        [NonSerialized] internal volatile CancellationTokenSource cancellation;
        public SnapshotCapturePayload request;
        public SnapshotEnvironmentPayload environment;
        public SnapshotFramePayload frame;
        public List<SnapshotTargetResultPayload> targets = new List<SnapshotTargetResultPayload>();
        public List<SnapshotArtifactPayload> artifacts = new List<SnapshotArtifactPayload>();
        public List<SnapshotFailurePayload> failures = new List<SnapshotFailurePayload>();
        public string outputDirectory;
        public string manifestPath;
        public string manifestSha256;
    }

    /// <summary>
    /// Versioned, artifact-first Snapshot jobs. The first implementation keeps
    /// camera captures synchronous on one Editor frame while exposing an async
    /// job lifecycle to the MCP client.
    /// </summary>
    public sealed partial class UPilotSnapshotService
    {
        private const int MaxTargets = 16;
        private const long MaxPixels = 64L * 1024L * 1024L;
        private const int MaxRecoveredJobs = 512;
        private const string SnapshotStateDirectory = UPilotOutputPaths.SnapshotState;
        // Test-only, deliberately opt-in fault seam for the two-file commit
        // boundary.  Production leaves it null.
        internal static Func<string, Exception> PersistenceWriteFaultForTests;
        private readonly UPilotBridge _bridge;
        // Test-only, instance-scoped observation seam. A recovered record must
        // never schedule a new capture; this observes that scheduling point.
        private readonly Action<string> _captureScheduleObserverForTests;
        private readonly object _gate = new object();
        private readonly Dictionary<string, SnapshotJobPayload> _jobs =
            new Dictionary<string, SnapshotJobPayload>(StringComparer.Ordinal);
        // The global gate owns only the job indexes.  A Snapshot can write several
        // files, so its disk work must be serialized independently instead of
        // blocking unrelated jobs behind the index lock.
        private readonly Dictionary<string, object> _jobWriters =
            new Dictionary<string, object>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _requestKeys =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> _scheduledJobs =
            new HashSet<string>(StringComparer.Ordinal);

        // A cancelled terminal job can still have its original scheduled callback pending.
        // Writer indexes are retained after completion and do not represent active work.
        internal string[] ObserveActiveWork()
        {
            lock (_gate) return _scheduledJobs
                .Concat(_jobs.Where(pair => !pair.Value.terminal).Select(pair => pair.Key))
                .Distinct(StringComparer.Ordinal).ToArray();
        }

        public UPilotSnapshotService(UPilotBridge bridge) : this(bridge, null)
        {
        }

        internal UPilotSnapshotService(UPilotBridge bridge, Action<string> captureScheduleObserverForTests)
        {
            _bridge = bridge;
            _captureScheduleObserverForTests = captureScheduleObserverForTests;
            LoadPersistedJobs();
            if (bridge != null) UPilotSnapshotApiV1.Bind(this);
        }

        public void RegisterCommands()
        {
            _bridge.Router.Register(new CommandDescriptor("snapshot.cameraList", "snapshot"), HandleCameraListAsync);
            _bridge.Router.Register(new CommandDescriptor("snapshot.start", "snapshot", idempotent: false), HandleStartAsync);
            _bridge.Router.Register(new CommandDescriptor("snapshot.status", "snapshot"), HandleStatusAsync);
            _bridge.Router.Register(new CommandDescriptor("snapshot.cancel", "snapshot", idempotent: false), HandleCancelAsync);
            _bridge.Router.Register(new CommandDescriptor("snapshot.collect", "snapshot"), HandleCollectAsync);
        }

        private async Task HandleCameraListAsync(string id, string json, CancellationToken token)
        {
            var completion = new TaskCompletionSource<SnapshotCameraListPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var cameras = FindSceneCameras()
                        .Select(BuildCameraInfo)
                        .OrderBy(value => value.scenePath, StringComparer.Ordinal)
                        .ThenBy(value => value.hierarchyPath, StringComparer.Ordinal)
                        .ThenBy(value => value.instanceId, StringComparer.Ordinal)
                        .ToArray();
                    completion.TrySetResult(new SnapshotCameraListPayload { count = cameras.Length, cameras = cameras });
                }
                catch (Exception ex) { completion.TrySetException(ex); }
            });

            try { await _bridge.SendResultAsync(id, "snapshot.cameraList", await completion.Task, token); }
            catch (Exception ex) { await _bridge.SendErrorAsync(id, "SNAPSHOT_CAMERA_LIST_FAILED", ex.Message, token, "snapshot.cameraList", errorDetail: null, exception: ex); }
        }

        private async Task HandleStartAsync(string id, string json, CancellationToken token)
        {
            var message = JsonUtility.FromJson<SnapshotStartMessage>(json);
            var request = message != null && message.payload != null ? message.payload : new SnapshotCapturePayload();
            var accepted = new TaskCompletionSource<SnapshotJobPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try { accepted.TrySetResult(CreateAndSchedule(request)); }
                catch (Exception ex) { accepted.TrySetException(ex); }
            });

            try { await _bridge.SendResultAsync(id, "snapshot.start", await accepted.Task, token); }
            catch (SnapshotRequestException ex) { await _bridge.SendErrorAsync(id, ex.Code, ex.Message, token, "snapshot.start", errorDetail: null, exception: ex); }
            catch (Exception ex) { await _bridge.SendErrorAsync(id, "SNAPSHOT_START_FAILED", ex.Message, token, "snapshot.start", errorDetail: null, exception: ex); }
        }

        private async Task HandleStatusAsync(string id, string json, CancellationToken token)
        {
            var request = JsonUtility.FromJson<SnapshotIdMessage>(json)?.payload;
            var job = FindJob(request?.snapshotId);
            if (job == null)
            {
                await _bridge.SendErrorAsync(id, "SNAPSHOT_NOT_FOUND", $"Snapshot not found: {request?.snapshotId}", token, "snapshot.status");
                return;
            }
            await _bridge.SendResultAsync(id, "snapshot.status", job, token);
        }

        private async Task HandleCancelAsync(string id, string json, CancellationToken token)
        {
            var request = JsonUtility.FromJson<SnapshotIdMessage>(json)?.payload;
            var job = CancelJob(request?.snapshotId);
            if (job == null)
            {
                await _bridge.SendErrorAsync(id, "SNAPSHOT_NOT_FOUND", $"Snapshot not found: {request?.snapshotId}", token, "snapshot.cancel");
                return;
            }
            await _bridge.SendResultAsync(id, "snapshot.cancel", job, token);
        }

        internal SnapshotJobPayload CancelJob(string snapshotId)
        {
            var job = FindJob(snapshotId);
            if (job == null) return null;
            lock (WriterFor(job.snapshotId))
            {
                if (!job.terminal)
                {
                    job.cancelRequested = true;
                    try { job.cancellation?.Cancel(); }
                    catch (ObjectDisposedException) { /* Original execution has unwound. */ }
                    job.updatedAtUtcMs = UtcNowMs();
                    PersistJobLocked(job);
                }
            }
            return job;
        }

        private async Task HandleCollectAsync(string id, string json, CancellationToken token)
        {
            var request = JsonUtility.FromJson<SnapshotIdMessage>(json)?.payload;
            var job = FindJob(request?.snapshotId);
            if (job == null)
            {
                await _bridge.SendErrorAsync(id, "SNAPSHOT_NOT_FOUND", $"Snapshot not found: {request?.snapshotId}", token, "snapshot.collect");
                return;
            }
            await _bridge.SendResultAsync(id, "snapshot.collect", job, token);
        }

        private SnapshotJobPayload CreateAndSchedule(SnapshotCapturePayload request)
        {
            var job = CreateJob(request);
            var shouldSchedule = false;
            lock (_gate)
            {
                shouldSchedule = !job.terminal
                    && string.Equals(job.status, "queued", StringComparison.Ordinal)
                    && _scheduledJobs.Add(job.snapshotId);
            }
            if (shouldSchedule)
            {
                _captureScheduleObserverForTests?.Invoke(job.snapshotId);
                EditorApplication.CallbackFunction scheduled = null;
                scheduled = () =>
                {
                    EditorApplication.update -= scheduled;
                    lock (_gate) _scheduledJobs.Remove(job.snapshotId);
                    _ = ExecuteJob(job, request);
                };
                EditorApplication.update += scheduled;
            }
            return job;
        }

        internal SnapshotJobPayload StartFromApi(SnapshotCapturePayload request) => CreateAndSchedule(request);
        internal SnapshotJobPayload ReadFromApi(string snapshotId) => FindJob(snapshotId);

        private SnapshotJobPayload CreateJob(SnapshotCapturePayload request)
        {
            ValidateRequest(request);
            var requestHash = Sha256(Encoding.UTF8.GetBytes(JsonUtility.ToJson(request)));
            SnapshotJobPayload created = null;
            lock (_gate)
            {
                if (!string.IsNullOrWhiteSpace(request.requestKey) && _requestKeys.TryGetValue(request.requestKey, out var existingId))
                {
                    var existing = _jobs[existingId];
                    if (!string.Equals(existing.requestHash, requestHash, StringComparison.Ordinal))
                        throw new SnapshotRequestException("SNAPSHOT_REQUEST_KEY_CONFLICT", "requestKey is already bound to a different Snapshot request.");
                    return existing;
                }

                var snapshotId = "snapshot-" + Guid.NewGuid().ToString("N");
                var output = ResolveOutputDirectory(request.outputDirectory, snapshotId);
                var now = UtcNowMs();
                var job = new SnapshotJobPayload
                {
                    serviceLifecycleId = UPilotServiceLifetime.Id,
                    snapshotId = snapshotId,
                    status = "queued",
                    terminal = false,
                    success = false,
                    requestHash = requestHash,
                    requestKey = request.requestKey ?? string.Empty,
                    phase = "queued",
                    completionPolicy = request.completionPolicy,
                    request = request,
                    startedAtUtcMs = now,
                    diagnostics = new SnapshotProgress { lastProgressAtUtcMs = now, deadlineAtUtcMs = now + 10000 },
                    updatedAtUtcMs = now,
                    environment = BuildEnvironment(),
                    frame = new SnapshotFramePayload(),
                    outputDirectory = ToProjectRelative(output),
                    manifestPath = ToProjectRelative(Path.Combine(output, UPilotOutputPaths.Files.SnapshotManifest)),
                };
                _jobs.Add(snapshotId, job);
                _jobWriters.Add(snapshotId, new object());
                if (!string.IsNullOrWhiteSpace(request.requestKey)) _requestKeys.Add(request.requestKey, snapshotId);
                created = job;
            }
            // Do not hold _gate over filesystem I/O.  The job has a dedicated
            // writer from the instant it becomes visible in the in-memory index.
            PersistJob(created);
            return created;
        }

        private async Task ExecuteJob(SnapshotJobPayload job, SnapshotCapturePayload request)
        {
            try
            {
                if (job.terminal) return;
                if (job.cancelRequested)
                {
                    job.diagnostics.cleanupVerified = true; // Nothing was acquired.
                    FinishJob(job, "cancelled", false);
                    return;
                }
                void Progress(string stage)
                {
                    if (job.terminal) return;
                    if (stage == "cleaning") job.diagnostics.lastCaptureStage = job.diagnostics.stage;
                    job.diagnostics.stage = stage;
                    job.diagnostics.lastProgressAtUtcMs = UtcNowMs();
                    job.diagnostics.elapsedMs = job.diagnostics.lastProgressAtUtcMs - job.startedAtUtcMs;
                    job.diagnostics.editorPaused = EditorApplication.isPaused;
                }
                Progress("resolving");
                UpdateJob(job, "running", "resolving", false, false);
                using var cancellation = new CancellationTokenSource();
                var remaining = job.diagnostics.deadlineAtUtcMs - UtcNowMs();
                if (remaining <= 0)
                {
                    job.diagnostics.cleanupVerified = true;
                    throw new TimeoutException("Snapshot deadline elapsed before capture.");
                }
                cancellation.CancelAfter(TimeSpan.FromMilliseconds(remaining));
                job.cancellation = cancellation;
                Action guard = () => {
                    if (job.terminal || job.cancelRequested) throw new OperationCanceledException("Original Snapshot was cancelled or frozen.");
                    if (UtcNowMs() >= job.diagnostics.deadlineAtUtcMs || cancellation.IsCancellationRequested)
                        throw new TimeoutException("Snapshot execution deadline elapsed.");
                };
                guard();
                var captureRequest = ToFastCaptureRequest(request, ProjectAbsolute(job.outputDirectory));
                captureRequest.ExecutionConstraints = new FastCaptureExecutionConstraints {
                    CheckOriginalOwner = guard, DeadlineUtcMs = job.diagnostics.deadlineAtUtcMs, Progress = Progress };
                UpdateJob(job, "running", "capturing", false, false);
                var capture = FastCapture.CaptureAndSaveAsync(captureRequest, out _, cancellation.Token);
                await new FastCaptureNative.EditorCompletion(capture);
                var result = capture.GetAwaiter().GetResult();
                if (job.terminal) return;
                job.diagnostics.cleanupVerified = result.Cleanup.ResourcesReleased;
                job.diagnostics.cleanupErrors = result.Cleanup.Errors;
                guard();
                if (result.Code == FastCaptureResultCode.Cancelled)
                    throw new OperationCanceledException(result.Message);
                Progress("verifying");
                var verification = ApplyFastCaptureResultAsync(job, result, guard, true);
                await new FastCaptureNative.EditorCompletion(verification);
                guard();
                if (result.Code == FastCaptureResultCode.Success) FinishJob(job, "completed", true);
                else
                {
                    bool partial = request.completionPolicy.Equals("bestEffort", StringComparison.OrdinalIgnoreCase) && job.targets.Any(t => t.success);
                    if (!partial) RejectArtifacts(job);
                    FinishJob(job, partial ? "partial" : "failed", false);
                }
            }
            catch (OperationCanceledException) when (job.cancelRequested || job.terminal)
            {
                if (job.terminal) return;
                RejectArtifacts(job);
                FinishJob(job, "cancelled", false);
            }
            catch (Exception ex)
            {
                if (job.terminal) return;
                job.failures.Add(new SnapshotFailurePayload
                {
                    targetId = string.Empty,
                    code = ex is TimeoutException ? "SNAPSHOT_TIMEOUT" :
                        ex is SnapshotRequestException sre ? sre.Code : "SNAPSHOT_EXECUTION_FAILED",
                    message = ex.Message,
                    stage = job.diagnostics.stage == "cleaning" ? job.diagnostics.lastCaptureStage : job.diagnostics.stage,
                });
                RejectArtifacts(job);
                FinishJob(job, "failed", false);
            }
            finally
            {
                job.cancellation = null;
                // Only this actual execution's completion can enroll output. Cancel/reset
                // snapshots alone do not establish that suspended native work has ended.
                if (job.terminal && job.success && job.persistenceStatus == "verified" && job.endedAtUtcMs > 0)
                    UPilotOutputMaintenance.Complete("snapshot/" + job.snapshotId, job.endedAtUtcMs,
                        new[] { ProjectAbsolute(job.outputDirectory) });
            }
        }

        internal static string CaptureFailureCode(Exception exception)
        {
            if (exception is SnapshotRequestException requestException)
                return requestException.Code;
            if (exception is EditorWindowCaptureException captureException
                && string.Equals(
                    captureException.Diagnostics?.originalError,
                    "WINDOW_CHANGED_DURING_CAPTURE",
                    StringComparison.Ordinal))
                return "WINDOW_CHANGED_DURING_CAPTURE";
            return "SNAPSHOT_TARGET_CAPTURE_FAILED";
        }

        private sealed class SceneViewEditorCompletion : System.Runtime.CompilerServices.INotifyCompletion
        {
            private readonly Task task;
            private bool interrupted;

            public SceneViewEditorCompletion(Task task) { this.task = task; }
            public SceneViewEditorCompletion GetAwaiter() => this;
            public bool IsCompleted => task.IsCompleted;
            public void GetResult()
            {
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

        private static HashSet<string> NormalizeChannels(string[] values)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in values == null || values.Length == 0 ? new[] { "color" } : values)
            {
                var value = (raw ?? string.Empty).Trim().Replace("_", string.Empty).Replace("-", string.Empty).ToLowerInvariant();
                if (value != "color" && value != "rawdepth" && value != "lineardepth")
                    throw new SnapshotRequestException("SNAPSHOT_CHANNEL_UNSUPPORTED", $"Unsupported Snapshot channel: {raw}");
                result.Add(value);
            }
            if (result.Count == 0) result.Add("color");
            return result;
        }

        private ResolvedTargets ResolveTargets(SnapshotCapturePayload request)
        {
            var result = new ResolvedTargets();
            var seenTargetIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in request.targets)
            {
                var target = raw ?? new SnapshotTargetRequestPayload();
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
                            result.targets.Add(new ResolvedSnapshotTarget
                            {
                                request = target,
                                kind = kind,
                                camera = ResolveCamera(target),
                            });
                            break;
                        case "sceneview":
                            result.targets.Add(new ResolvedSnapshotTarget
                            {
                                request = target,
                                kind = kind,
                                sceneView = ResolveSceneView(target),
                            });
                            break;
                        case "gameview":
                            ValidateGameViewSelector(target);
                            result.targets.Add(new ResolvedSnapshotTarget { request = target, kind = kind });
                            break;
                        case "tooltip":
                            try {
                                var tooltip = UPilotWindowDiagnostics.ResolveNativeTooltip(target.instanceId, target.domainGeneration);
                                result.targets.Add(new ResolvedSnapshotTarget { request = target, kind = kind, tooltip = tooltip });
                            }
                            catch (Exception ex) { throw new SnapshotRequestException("SNAPSHOT_TOOLTIP_UNAVAILABLE", ex.Message); }
                            break;
                        case "editorwindow":
                            result.targets.Add(new ResolvedSnapshotTarget
                            {
                                request = target,
                                kind = kind,
                                editorWindow = ResolveEditorWindow(target),
                            });
                            break;
                        default:
                            throw new SnapshotRequestException(
                                "SNAPSHOT_TARGET_KIND_UNSUPPORTED",
                                $"Unsupported Snapshot target kind: {target.kind}");
                    }
                }
                catch (SnapshotRequestException ex)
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

        private static SceneView ResolveSceneView(SnapshotTargetRequestPayload target)
        {
            if (string.IsNullOrWhiteSpace(target.instanceId))
                throw new SnapshotRequestException("SCENEVIEW_INSTANCE_ID_REQUIRED", "SceneView targets require the exact Unity instanceId returned by unity_editor_windows_list.");
            if (!ulong.TryParse(target.instanceId, NumberStyles.None, CultureInfo.InvariantCulture, out var wireId))
                throw new SnapshotRequestException("SCENEVIEW_INSTANCE_ID_INVALID", "SceneView instanceId must be an unsigned decimal string.");
            var sceneView = UPilotEntityIds.ObjectFromWireId(wireId) as SceneView;
            if (sceneView == null)
                throw new SnapshotRequestException("SCENEVIEW_NOT_FOUND", $"SceneView not found for instanceId={target.instanceId}.");
            ValidateEditorWindowTargetIdentity(sceneView, target);
            return sceneView;
        }

        private static EditorWindow ResolveEditorWindow(SnapshotTargetRequestPayload target)
        {
            if (string.IsNullOrWhiteSpace(target.instanceId))
                throw new SnapshotRequestException("EDITORWINDOW_INSTANCE_ID_REQUIRED", "EditorWindow targets require the exact Unity instanceId returned by unity_editor_windows_list.");
            if (!ulong.TryParse(target.instanceId, NumberStyles.None, CultureInfo.InvariantCulture, out var wireId))
                throw new SnapshotRequestException("EDITORWINDOW_INSTANCE_ID_INVALID", "EditorWindow instanceId must be an unsigned decimal string.");
            var window = UPilotEntityIds.ObjectFromWireId(wireId) as EditorWindow;
            if (window == null)
                throw new SnapshotRequestException("EDITORWINDOW_NOT_FOUND", $"EditorWindow not found for instanceId={target.instanceId}.");
            if (window is SceneView)
                throw new SnapshotRequestException("EDITORWINDOW_KIND_MISMATCH", "Use kind=sceneView for UnityEditor.SceneView so repaint and Handles evidence can be verified.");
            ValidateEditorWindowTargetIdentity(window, target);
            return window;
        }

        private static void ValidateEditorWindowTargetIdentity(EditorWindow window, SnapshotTargetRequestPayload target)
        {
            var actualDomain = CurrentWindowDomainGeneration();
            if (!string.IsNullOrWhiteSpace(target.domainGeneration)
                && !string.Equals(target.domainGeneration, actualDomain, StringComparison.Ordinal))
            {
                throw new SnapshotRequestException(
                    "WINDOW_DOMAIN_MISMATCH",
                    $"EditorWindow instanceId={target.instanceId} belongs to domainGeneration={actualDomain}; the supplied domainGeneration is stale.");
            }

            var actualType = window.GetType().FullName ?? window.GetType().Name;
            if (!string.IsNullOrWhiteSpace(target.fullTypeName)
                && !string.Equals(target.fullTypeName, actualType, StringComparison.Ordinal))
            {
                throw new SnapshotRequestException(
                    "EDITORWINDOW_TYPE_MISMATCH",
                    $"EditorWindow instanceId={target.instanceId} has fullTypeName={actualType}.");
            }

            var actualTitle = window.titleContent?.text ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(target.title)
                && !string.Equals(target.title, actualTitle, StringComparison.Ordinal))
            {
                throw new SnapshotRequestException(
                    "EDITORWINDOW_TITLE_MISMATCH",
                    $"EditorWindow instanceId={target.instanceId} has a different title.");
            }
        }

        private static string CurrentWindowDomainGeneration() =>
            UPilotWindowDiagnostics.DomainReloadEpoch.ToString(CultureInfo.InvariantCulture);

        private static void ValidateGameViewSelector(SnapshotTargetRequestPayload target)
        {
            if (!string.IsNullOrWhiteSpace(target.instanceId) ||
                !string.IsNullOrWhiteSpace(target.hierarchyPath) ||
                !string.IsNullOrWhiteSpace(target.exactName) ||
                !string.IsNullOrWhiteSpace(target.cameraName))
            {
                throw new SnapshotRequestException(
                    "GAMEVIEW_SELECTOR_INVALID",
                    "GameView targets identify the Display 0 final composite and do not accept Camera or window selectors.");
            }
            if (target.targetDisplay != 0)
                throw new SnapshotRequestException("SNAPSHOT_GAMEVIEW_DISPLAY_UNSUPPORTED", "GameView Snapshot v1 supports only Display 0.");
        }

        private static Camera ResolveCamera(SnapshotTargetRequestPayload target)
        {
            var selectorCount = 0;
            if (!string.IsNullOrWhiteSpace(target.instanceId)) selectorCount++;
            if (!string.IsNullOrWhiteSpace(target.hierarchyPath)) selectorCount++;
            var exactName = !string.IsNullOrWhiteSpace(target.exactName) ? target.exactName : target.cameraName;
            if (!string.IsNullOrWhiteSpace(exactName)) selectorCount++;
            if (selectorCount != 1)
                throw new SnapshotRequestException("CAMERA_SELECTOR_INVALID", "Camera target must provide exactly one of instanceId, hierarchyPath, or exactName.");

            if (!string.IsNullOrWhiteSpace(target.instanceId))
            {
                if (!ulong.TryParse(target.instanceId, NumberStyles.None, CultureInfo.InvariantCulture, out var wireId))
                    throw new SnapshotRequestException("CAMERA_INSTANCE_ID_INVALID", "Camera instanceId must be an unsigned decimal string.");
                var camera = UPilotEntityIds.ObjectFromWireId(wireId) as Camera;
                if (camera == null) throw new SnapshotRequestException("CAMERA_NOT_FOUND", $"Camera not found for instanceId={target.instanceId}.");
                return camera;
            }

            var cameras = FindSceneCameras();
            var matches = !string.IsNullOrWhiteSpace(target.hierarchyPath)
                ? cameras.Where(value => string.Equals(HierarchyPath(value.transform), target.hierarchyPath, StringComparison.Ordinal)).ToArray()
                : cameras.Where(value => string.Equals(value.name, exactName, StringComparison.Ordinal)).ToArray();
            if (matches.Length == 0) throw new SnapshotRequestException("CAMERA_NOT_FOUND", "No Camera matched the exact selector.");
            if (matches.Length > 1) throw new SnapshotRequestException("AMBIGUOUS_CAMERA", $"Camera selector matched {matches.Length} instances; use instanceId or hierarchyPath.");
            return matches[0];
        }

        internal static void ValidateRequest(SnapshotCapturePayload request)
        {
            if (request == null)
                throw new SnapshotRequestException("SNAPSHOT_REQUEST_REQUIRED", "Snapshot request is required.");
            if (request.targets == null || request.targets.Length == 0)
                throw new SnapshotRequestException("SNAPSHOT_TARGETS_REQUIRED", "targets must contain at least one target.");
            if (request.targets.Length > MaxTargets)
                throw new SnapshotRequestException("SNAPSHOT_TARGET_LIMIT_EXCEEDED", $"A Snapshot may contain at most {MaxTargets} targets.");
            if (!string.Equals(request.syncMode, "sameFrame", StringComparison.OrdinalIgnoreCase))
                throw new SnapshotRequestException("SNAPSHOT_SYNC_MODE_UNSUPPORTED", "v0.4 Snapshot supports only syncMode=sameFrame.");
            if (!string.Equals(request.completionPolicy, "allOrNothing", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(request.completionPolicy, "bestEffort", StringComparison.OrdinalIgnoreCase))
                throw new SnapshotRequestException("SNAPSHOT_COMPLETION_POLICY_INVALID", "completionPolicy must be allOrNothing or bestEffort.");
            request.capturePolicy = request.capturePolicy ?? new SnapshotCapturePolicyPayload();
            if (request.capturePolicy.maxStaleFrameAgeMs < 0)
                throw new SnapshotRequestException("SNAPSHOT_CAPTURE_POLICY_INVALID", "maxStaleFrameAgeMs cannot be negative.");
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
                    throw new SnapshotRequestException(
                        "SNAPSHOT_DEPTH_PREVIEW_REQUIRES_LINEAR_DEPTH",
                        "depthPreview=true requires the linearDepth channel.");
                var outputCount = channels.Count + (target.depthPreview ? 1 : 0);
                pixels += (long)ClampDimension(target.width, 1280)
                          * ClampDimension(target.height, 720)
                          * outputCount;
            }
            if (gameViewCount > 1)
                throw new SnapshotRequestException("SNAPSHOT_GAMEVIEW_TARGET_LIMIT", "A Snapshot may contain at most one true GameView target.");
            if (gameViewCount > 0 && hasEditorPixelTarget)
                throw new SnapshotRequestException(
                    "SNAPSHOT_SYNC_TARGET_COMBINATION_UNSUPPORTED",
                    "A sameFrame Snapshot may combine GameView with Camera targets, but not with SceneView or EditorWindow repaint captures.");
            if (pixels > MaxPixels)
                throw new SnapshotRequestException("SNAPSHOT_PIXEL_BUDGET_EXCEEDED", $"Requested {pixels} pixels; maximum is {MaxPixels}.");
        }

        private static void ValidateEvidencePolicy(
            SnapshotProvenancePayload provenance,
            SnapshotCapturePolicyPayload policy)
        {
            policy = policy ?? new SnapshotCapturePolicyPayload();
            if (provenance == null)
                throw new SnapshotRequestException("SNAPSHOT_PROVENANCE_MISSING", "Capture did not produce provenance evidence.");
            if (policy.requireVerifiedPixels && !provenance.pixelSourceVerified)
                throw new SnapshotRequestException("SNAPSHOT_PIXELS_UNVERIFIED", "Capture pixels were not verified against the requested Unity target.");
            if (!policy.allowOcclusionSensitive && provenance.occlusionSensitive)
                throw new SnapshotRequestException("SNAPSHOT_OCCLUSION_SENSITIVE", "Capture depends on visible, unobstructed operating-system pixels.");
            if (!policy.allowFallback && (provenance.degraded || (provenance.fallbackChain?.Length ?? 0) > 0))
                throw new SnapshotRequestException("SNAPSHOT_FALLBACK_REJECTED", "Capture used a fallback while capturePolicy.allowFallback=false.");
        }

        private static void RecordResolutionFailures(SnapshotJobPayload job, ResolvedTargets resolved)
        {
            foreach (var item in resolved.failures)
            {
                job.failures.Add(item.failure);
                job.targets.Add(new SnapshotTargetResultPayload
                {
                    targetId = item.request.targetId,
                    kind = item.request.kind,
                    status = "failed",
                    success = false,
                    requested = item.request,
                    artifactIds = Array.Empty<string>(),
                });
            }
        }

        private static void RecordTargetFailure(
            SnapshotJobPayload job,
            SnapshotTargetRequestPayload request,
            string code,
            string message,
            string stage)
        {
            job.failures.Add(Failure(request.targetId, code, message, stage));
            job.targets.Add(new SnapshotTargetResultPayload
            {
                targetId = request.targetId,
                kind = request.kind,
                status = "failed",
                success = false,
                requested = request,
                artifactIds = job.artifacts
                    .Where(value => string.Equals(value.targetId, request.targetId, StringComparison.Ordinal))
                    .Select(value => value.artifactId)
                    .ToArray(),
            });
        }

        private static void RejectArtifacts(SnapshotJobPayload job)
        {
            foreach (var artifact in job.artifacts)
                artifact.acceptedAsEvidence = false;
        }

        private void UpdateJob(SnapshotJobPayload job, string status, string phase, bool terminal, bool success)
        {
            lock (WriterFor(job.snapshotId))
            {
                if (job.terminal) return;
                job.status = status;
                job.phase = phase;
                job.terminal = terminal;
                job.success = success;
                job.updatedAtUtcMs = UtcNowMs();
                PersistJobLocked(job);
            }
        }

        private void FinishJob(SnapshotJobPayload job, string status, bool success)
        {
            lock (WriterFor(job.snapshotId))
            {
                // A delayed capture continuation must never overwrite a terminal
                // record produced by cancellation or an earlier completion.
                if (job.terminal) return;
                // CancelJob uses this same writer lock. Never publish an image after an accepted cancellation.
                if (job.cancelRequested && (success || status == "partial"))
                {
                    RejectArtifacts(job);
                    status = "cancelled";
                    success = false;
                }
                job.status = status;
                job.phase = status;
                job.terminal = true;
                job.success = success;
                job.updatedAtUtcMs = UtcNowMs();
                job.endedAtUtcMs = job.updatedAtUtcMs;
                job.diagnostics ??= new SnapshotProgress();
                job.diagnostics.elapsedMs = job.endedAtUtcMs - job.startedAtUtcMs;
                PersistJobLocked(job);
            }
        }

        internal void ResetActive()
        {
            SnapshotJobPayload[] jobs;
            lock (_gate) { jobs = _jobs.Values.ToArray(); _jobs.Clear(); _requestKeys.Clear(); _scheduledJobs.Clear(); }
            foreach (var job in jobs)
            {
                try { FinishJob(job, "aborted", false); } catch { /* Terminal flag is set before archive. */ }
            }
        }

        private SnapshotJobPayload FindJob(string snapshotId)
        {
            if (string.IsNullOrWhiteSpace(snapshotId)) return null;
            lock (_gate) return _jobs.TryGetValue(snapshotId, out var job) ? job : null;
        }

        private static SnapshotEnvironmentPayload BuildEnvironment()
        {
            var pipeline = GraphicsSettings.currentRenderPipeline;
            var windowStateKnown = UPilotWindowDiagnostics.TryGetUnityEditorMinimized(
                out var editorMinimized,
                out _);
            return new SnapshotEnvironmentPayload
            {
                unityVersion = Application.unityVersion,
                platform = Application.platform.ToString(),
                graphicsApi = SystemInfo.graphicsDeviceType.ToString(),
                colorSpace = QualitySettings.activeColorSpace.ToString(),
                renderPipeline = pipeline == null ? "BuiltIn" : pipeline.GetType().FullName,
                renderPipelineVersion = pipeline == null ? string.Empty : pipeline.GetType().Assembly.GetName().Version?.ToString() ?? string.Empty,
                editorWindowState = windowStateKnown ? (editorMinimized ? "minimized" : "normal") : "unknown",
                editorMinimized = windowStateKnown && editorMinimized,
            };
        }

        private static SnapshotCameraInfoPayload BuildCameraInfo(Camera camera)
        {
            var pipeline = GraphicsSettings.currentRenderPipeline;
            return new SnapshotCameraInfoPayload
            {
                instanceId = WireId(camera),
                name = camera.name,
                hierarchyPath = HierarchyPath(camera.transform),
                scenePath = camera.gameObject.scene.path,
                active = camera.gameObject.activeInHierarchy,
                enabled = camera.enabled,
                targetDisplay = camera.targetDisplay,
                depth = camera.depth,
                renderPipeline = pipeline == null ? "BuiltIn" : pipeline.GetType().FullName,
                renderType = ReadUrpRenderType(camera),
            };
        }

        private static SnapshotCameraEvidencePayload BuildCameraEvidence(Camera camera) => new SnapshotCameraEvidencePayload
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

        private static string ResolveOutputDirectory(string raw, string snapshotId)
        {
            var root = ProjectRoot();
            var value = string.IsNullOrWhiteSpace(raw)
                ? Path.Combine(UPilotOutputPaths.Snapshots, DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture), snapshotId)
                : raw.Trim();
            var full = Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(root, value));
            var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                throw new SnapshotRequestException("SNAPSHOT_PATH_OUTSIDE_PROJECT", "Snapshot outputDirectory must be under the current Unity project.");
            return full;
        }

        private void PersistJob(SnapshotJobPayload job)
        {
            if (job == null) throw new ArgumentNullException(nameof(job));
            lock (WriterFor(job.snapshotId)) PersistJobLocked(job);
        }

        // The caller holds the per-snapshot writer.  Returning a persistence
        // failure through the payload (rather than throwing) keeps the capture's
        // business outcome separate from evidence-signing failure.
        internal static bool PersistJobLocked(SnapshotJobPayload job)
        {
            if (job.persistenceSchemaVersion != 2)
            {
                MarkUnverified(job, "PERSISTENCE_SCHEMA_UNSUPPORTED");
                RejectArtifacts(job);
                return false;
            }

            job.snapshotSequence = Math.Max(0, job.snapshotSequence) + 1;
            job.persistenceStatus = "pending";
            job.persistenceError = string.Empty;
            job.persistenceRecovered = false;
            // A pending write must not expose a hash for a prior revision.
            job.manifestSha256 = string.Empty;
            job.manifestBytes = 0;

            var manifest = CopyForPersistence(job);
            manifest.manifestSha256 = string.Empty;
            manifest.manifestBytes = 0;
            manifest.persistenceStatus = "pending";
            manifest.persistenceError = string.Empty;
            manifest.persistenceRecovered = false;
            var manifestBytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(manifest, true));
            try
            {
                ThrowPersistenceFaultForTests("manifest");
                // Preserve an interrupted manifest staging file for diagnostics.
                // Recovery never treats .tmp files as authoritative, but deleting
                // this exact boundary evidence would make a replace failure
                // indistinguishable from a write that never reached staging.
                WriteAtomic(ProjectAbsolute(job.manifestPath), manifestBytes, "manifest-replace", preserveTemporaryOnFailure: true);
            }
            catch (Exception ex)
            {
                MarkUnverified(job, "MANIFEST_REPLACE_FAILED");
                RejectArtifacts(job);
                Logger.ReportFailure("SNAPSHOT", $"Snapshot manifest write failed for {job.snapshotId}", ex, job.snapshotId);
                return false;
            }

            var manifestSha256 = Sha256(manifestBytes);
            var manifestLength = manifestBytes.LongLength;
            // Only the state copy describes a completed persistence transaction.
            // Keep the public job pending until that complete state file replaces.
            var state = CopyForPersistence(job);
            state.manifestSha256 = manifestSha256;
            state.manifestBytes = manifestLength;
            state.persistenceStatus = "verified";
            state.persistenceError = string.Empty;
            state.persistenceRecovered = false;
            try
            {
                ThrowPersistenceFaultForTests("state");
                WriteAtomic(StatePath(job.snapshotId), Encoding.UTF8.GetBytes(JsonUtility.ToJson(state, true)), "state-replace");
            }
            catch (Exception ex)
            {
                // The new manifest is retained for recovery, while the prior state
                // remains authoritative.  Do not expose the just-computed hash as
                // verified in memory.
                MarkUnverified(job, "STATE_REPLACE_FAILED");
                RejectArtifacts(job);
                Logger.ReportFailure("SNAPSHOT", $"Snapshot state write failed for {job.snapshotId}", ex, job.snapshotId);
                return false;
            }

            job.manifestSha256 = manifestSha256;
            job.manifestBytes = manifestLength;
            job.persistenceStatus = "verified";
            job.persistenceError = string.Empty;
            return true;
        }

        private void LoadPersistedJobs()
        {
            var states = ReadPersistedStates();
            var manifests = ReadPersistedManifests(states.Values);
            var snapshotIds = new HashSet<string>(states.Keys, StringComparer.Ordinal);
            snapshotIds.UnionWith(manifests.Keys);

            foreach (var snapshotId in snapshotIds.OrderBy(value => value, StringComparer.Ordinal).Take(MaxRecoveredJobs))
            {
                try
                {
                    states.TryGetValue(snapshotId, out var stateRecord);
                    manifests.TryGetValue(snapshotId, out var manifestRecord);
                    var state = stateRecord?.job;
                    var manifest = manifestRecord?.job;
                    var manifestBytes = manifestRecord?.bytes;
                    var rebuildState = false;
                    var job = ResolvePersistedSnapshot(state, manifest, manifestBytes, out rebuildState);
                    if (job == null) continue;
                    if (job.serviceLifecycleId != UPilotServiceLifetime.Id) continue;
                    EnsureJobCollections(job);

                    if (rebuildState)
                    {
                        try { WriteRecoveredState(job); }
                        catch (Exception ex)
                        {
                            MarkUnverified(job, "STATE_REBUILD_FAILED");
                            RejectArtifacts(job);
                            Logger.LogWarning("SNAPSHOT", $"Snapshot state recovery failed for {job.snapshotId}: {ex.Message}");
                        }
                    }

                    // A v2 non-terminal record cannot be resumed after Reload.
                    // Do not synthesize a manifest from state-only, legacy, or
                    // unknown-schema data: that would overwrite its evidence.
                    if (!job.terminal && job.persistenceSchemaVersion == 2 &&
                        !string.Equals(job.persistenceError, "MANIFEST_MISSING", StringComparison.Ordinal) &&
                        !string.Equals(job.persistenceError, "MANIFEST_PATH_INVALID", StringComparison.Ordinal) &&
                        !string.Equals(job.persistenceError, "PERSISTENCE_SCHEMA_UNSUPPORTED", StringComparison.Ordinal))
                    {
                        job.failures.Add(Failure(
                            string.Empty,
                            "SNAPSHOT_INTERRUPTED_BY_DOMAIN_RELOAD",
                            "Snapshot execution was interrupted by a Unity Domain Reload or Bridge restart.",
                            job.phase));
                        RejectArtifacts(job);
                        job.status = "failed";
                        job.phase = "failed";
                        job.success = false;
                        job.terminal = true;
                        job.updatedAtUtcMs = UtcNowMs();
                        job.endedAtUtcMs = job.updatedAtUtcMs;
                        PersistJob(job);
                    }
                    RegisterRecoveredJob(job);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("SNAPSHOT", $"Ignored invalid persisted Snapshot '{snapshotId}': {ex.Message}");
                }
            }
        }

        private static string StatePath(string snapshotId) =>
            Path.Combine(UPilotStateLayout.PathFor(SnapshotStateDirectory), SafeFileName(snapshotId) + ".json");

        private sealed class PersistedSnapshotRecord
        {
            public SnapshotJobPayload job;
            public byte[] bytes;
            public string path;
        }

        private Dictionary<string, PersistedSnapshotRecord> ReadPersistedStates()
        {
            var records = new Dictionary<string, PersistedSnapshotRecord>(StringComparer.Ordinal);
            var stateRoot = UPilotStateLayout.PathFor(SnapshotStateDirectory);
            if (!Directory.Exists(stateRoot)) return records;
            foreach (var path in Directory.EnumerateFiles(stateRoot, "*.json", SearchOption.TopDirectoryOnly)
                         .Select(value => new FileInfo(value))
                         .OrderByDescending(value => value.LastWriteTimeUtc)
                         .Take(MaxRecoveredJobs)
                         .Select(value => value.FullName))
            {
                try
                {
                    var bytes = File.ReadAllBytes(path);
                    var job = JsonUtility.FromJson<SnapshotJobPayload>(Encoding.UTF8.GetString(bytes));
                    if (job == null || string.IsNullOrWhiteSpace(job.snapshotId) ||
                        !string.Equals(Path.GetFullPath(path), StatePath(job.snapshotId), StringComparison.OrdinalIgnoreCase) ||
                        records.ContainsKey(job.snapshotId))
                        continue;
                    records.Add(job.snapshotId, new PersistedSnapshotRecord { job = job, bytes = bytes, path = path });
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("SNAPSHOT", $"Ignored invalid persisted Snapshot state '{path}': {ex.Message}");
                }
            }
            return records;
        }

        private Dictionary<string, PersistedSnapshotRecord> ReadPersistedManifests(
            IEnumerable<PersistedSnapshotRecord> stateRecords)
        {
            var records = new Dictionary<string, PersistedSnapshotRecord>(StringComparer.Ordinal);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var state in stateRecords)
            {
                if (TryResolvePersistedManifestPath(state.job, out var manifestPath) && File.Exists(manifestPath))
                    paths.Add(manifestPath);
            }

            // State loss is recoverable only from the product-owned output roots.
            // We intentionally do not scan Assets, Packages, or arbitrary caller
            // directories and never consider temporary files authoritative.
            foreach (var rootName in new[] { UPilotOutputPaths.Snapshots })
            {
                var root = ProjectAbsolute(rootName);
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (var path in Directory.EnumerateFiles(root, UPilotOutputPaths.Files.SnapshotManifest, SearchOption.AllDirectories)
                                 .Take(MaxRecoveredJobs * 4))
                        paths.Add(Path.GetFullPath(path));
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("SNAPSHOT", $"Snapshot manifest discovery skipped '{root}': {ex.Message}");
                }
            }

            foreach (var path in paths.OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var bytes = File.ReadAllBytes(path);
                    var job = JsonUtility.FromJson<SnapshotJobPayload>(Encoding.UTF8.GetString(bytes));
                    if (job == null || string.IsNullOrWhiteSpace(job.snapshotId) || records.ContainsKey(job.snapshotId) ||
                        !TryResolvePersistedManifestPath(job, out var expectedPath) ||
                        !string.Equals(Path.GetFullPath(path), expectedPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    records.Add(job.snapshotId, new PersistedSnapshotRecord { job = job, bytes = bytes, path = path });
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("SNAPSHOT", $"Ignored invalid Snapshot manifest '{path}': {ex.Message}");
                }
            }
            return records;
        }

        private void RegisterRecoveredJob(SnapshotJobPayload job)
        {
            lock (_gate)
            {
                if (_jobs.ContainsKey(job.snapshotId)) return;
                _jobs.Add(job.snapshotId, job);
                if (!_jobWriters.ContainsKey(job.snapshotId)) _jobWriters.Add(job.snapshotId, new object());
                if (!string.IsNullOrWhiteSpace(job.requestKey) && !_requestKeys.ContainsKey(job.requestKey))
                    _requestKeys.Add(job.requestKey, job.snapshotId);
            }
        }

        private object WriterFor(string snapshotId)
        {
            lock (_gate)
            {
                if (!_jobWriters.TryGetValue(snapshotId, out var writer))
                {
                    writer = new object();
                    _jobWriters.Add(snapshotId, writer);
                }
                return writer;
            }
        }

        private static void EnsureJobCollections(SnapshotJobPayload job)
        {
            job.targets = job.targets ?? new List<SnapshotTargetResultPayload>();
            job.artifacts = job.artifacts ?? new List<SnapshotArtifactPayload>();
            job.failures = job.failures ?? new List<SnapshotFailurePayload>();
        }

        private static SnapshotJobPayload CopyForPersistence(SnapshotJobPayload job) =>
            JsonUtility.FromJson<SnapshotJobPayload>(JsonUtility.ToJson(job));

        internal static SnapshotJobPayload ResolvePersistedSnapshotForTests(
            SnapshotJobPayload state,
            SnapshotJobPayload manifest,
            byte[] manifestBytes,
            out bool stateNeedsRebuild) =>
            ResolvePersistedSnapshot(state, manifest, manifestBytes, out stateNeedsRebuild);

        internal static bool TryResolvePersistedManifestPathForTests(SnapshotJobPayload job, out string path) =>
            TryResolvePersistedManifestPath(job, out path);

        private static SnapshotJobPayload ResolvePersistedSnapshot(
            SnapshotJobPayload state,
            SnapshotJobPayload manifest,
            byte[] manifestBytes,
            out bool stateNeedsRebuild)
        {
            stateNeedsRebuild = false;
            if (state == null)
            {
                if (manifest == null || manifestBytes == null) return null;
                if (manifest.persistenceSchemaVersion != 2)
                    return MarkUnverified(manifest, "PERSISTENCE_SCHEMA_UNSUPPORTED");
                if (!string.IsNullOrEmpty(manifest.manifestSha256) || manifest.manifestBytes != 0)
                    return MarkUnverified(manifest, "MANIFEST_STATE_MISMATCH");
                var recoveredManifestOnly = CopyForPersistence(manifest);
                recoveredManifestOnly.manifestSha256 = Sha256(manifestBytes);
                recoveredManifestOnly.manifestBytes = manifestBytes.LongLength;
                recoveredManifestOnly.persistenceRecovered = true;
                if (!recoveredManifestOnly.terminal)
                    return MarkUnverified(recoveredManifestOnly, "NONTERMINAL_MANIFEST_STATE_MISSING");
                recoveredManifestOnly.persistenceStatus = "verified";
                recoveredManifestOnly.persistenceError = string.Empty;
                stateNeedsRebuild = true;
                return recoveredManifestOnly;
            }

            if (state.persistenceSchemaVersion != 2)
            {
                state.persistenceStatus = state.persistenceSchemaVersion <= 1 ? "unknown" : "unverified";
                state.persistenceError = state.persistenceSchemaVersion <= 1
                    ? "LEGACY_PERSISTENCE_SCHEMA"
                    : "PERSISTENCE_SCHEMA_UNSUPPORTED";
                return state;
            }
            if (manifest == null || manifestBytes == null)
                return MarkUnverified(state, "MANIFEST_MISSING");

            if (manifest.persistenceSchemaVersion != 2)
                return MarkUnverified(state, "PERSISTENCE_SCHEMA_UNSUPPORTED");

            if (!string.Equals(manifest.snapshotId, state.snapshotId, StringComparison.Ordinal) ||
                !string.Equals(manifest.requestKey ?? string.Empty, state.requestKey ?? string.Empty, StringComparison.Ordinal) ||
                !string.Equals(manifest.requestHash ?? string.Empty, state.requestHash ?? string.Empty, StringComparison.Ordinal) ||
                !string.Equals(manifest.outputDirectory ?? string.Empty, state.outputDirectory ?? string.Empty, StringComparison.Ordinal) ||
                !string.Equals(manifest.manifestPath ?? string.Empty, state.manifestPath ?? string.Empty, StringComparison.Ordinal) ||
                !string.IsNullOrEmpty(manifest.manifestSha256) || manifest.manifestBytes != 0)
                return MarkUnverified(state, "MANIFEST_STATE_MISMATCH");

            // Terminality is an irreversible fence.  Evaluate it before the
            // sequence relation so a delayed non-terminal state cannot mask a
            // valid terminal manifest just because its number is larger.
            if (state.terminal && !manifest.terminal)
                return MarkUnverified(state, "TERMINAL_STATE_ROLLBACK_REJECTED");
            if (!state.terminal && manifest.terminal)
            {
                var terminal = BuildRecoveredManifest(manifest, manifestBytes);
                stateNeedsRebuild = true;
                return terminal;
            }

            if (manifest.snapshotSequence == state.snapshotSequence)
            {
                if (!string.Equals(state.manifestSha256, Sha256(manifestBytes), StringComparison.OrdinalIgnoreCase) ||
                    state.manifestBytes != manifestBytes.LongLength || !EquivalentSnapshotEvidence(state, manifest))
                {
                    return MarkUnverified(state, "MANIFEST_STATE_MISMATCH");
                }
                state.persistenceStatus = "verified";
                state.persistenceError = string.Empty;
                return state;
            }

            if (manifest.snapshotSequence < state.snapshotSequence)
                return MarkUnverified(state, "MANIFEST_SEQUENCE_STALE");

            if (!manifest.terminal)
            {
                manifest.persistenceStatus = "unverified";
                manifest.persistenceError = "NONTERMINAL_MANIFEST_AHEAD";
                manifest.persistenceRecovered = true;
                return manifest;
            }

            var recovered = BuildRecoveredManifest(manifest, manifestBytes);
            stateNeedsRebuild = true;
            return recovered;
        }

        private static SnapshotJobPayload BuildRecoveredManifest(SnapshotJobPayload manifest, byte[] manifestBytes)
        {
            var recovered = CopyForPersistence(manifest);
            recovered.manifestSha256 = Sha256(manifestBytes);
            recovered.manifestBytes = manifestBytes.LongLength;
            recovered.persistenceStatus = "verified";
            recovered.persistenceError = string.Empty;
            recovered.persistenceRecovered = true;
            return recovered;
        }

        private static bool EquivalentSnapshotEvidence(SnapshotJobPayload state, SnapshotJobPayload manifest)
        {
            var stateProjection = CopyForPersistence(state);
            var manifestProjection = CopyForPersistence(manifest);
            stateProjection.manifestSha256 = string.Empty;
            stateProjection.manifestBytes = 0;
            stateProjection.persistenceStatus = string.Empty;
            stateProjection.persistenceError = string.Empty;
            stateProjection.persistenceRecovered = false;
            manifestProjection.manifestSha256 = string.Empty;
            manifestProjection.manifestBytes = 0;
            manifestProjection.persistenceStatus = string.Empty;
            manifestProjection.persistenceError = string.Empty;
            manifestProjection.persistenceRecovered = false;
            return string.Equals(JsonUtility.ToJson(stateProjection), JsonUtility.ToJson(manifestProjection), StringComparison.Ordinal);
        }

        private static void WriteRecoveredState(SnapshotJobPayload job)
        {
            var state = CopyForPersistence(job);
            state.persistenceStatus = "verified";
            state.persistenceError = string.Empty;
            WriteAtomic(StatePath(job.snapshotId), Encoding.UTF8.GetBytes(JsonUtility.ToJson(state, true)));
        }

        internal void PersistJobForTests(SnapshotJobPayload job) => PersistJob(job);

        private static void ThrowPersistenceFaultForTests(string stage)
        {
            var exception = PersistenceWriteFaultForTests?.Invoke(stage);
            if (exception != null) throw exception;
        }

        private static SnapshotJobPayload MarkUnverified(SnapshotJobPayload job, string error)
        {
            job.persistenceStatus = "unverified";
            job.persistenceError = error;
            return job;
        }

        private static bool TryResolvePersistedManifestPath(SnapshotJobPayload job, out string manifestPath)
        {
            manifestPath = null;
            if (job == null || !TryProjectRelativePath(job.outputDirectory, out var outputDirectory) ||
                !TryProjectRelativePath(job.manifestPath, out var candidate))
                return false;

            var expected = Path.GetFullPath(Path.Combine(outputDirectory, UPilotOutputPaths.Files.SnapshotManifest));
            if (!string.Equals(candidate, expected, StringComparison.OrdinalIgnoreCase)) return false;
            manifestPath = candidate;
            return true;
        }

        private static bool TryProjectRelativePath(string value, out string path)
        {
            path = null;
            if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value)) return false;
            var root = ProjectRoot().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(root, value.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
            path = candidate;
            return true;
        }

        private static void WriteAtomic(
            string target,
            byte[] bytes,
            string replacementFaultStage = null,
            bool preserveTemporaryOnFailure = false)
        {
            var directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var replaced = false;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (!string.IsNullOrEmpty(replacementFaultStage))
                    ThrowPersistenceFaultForTests(replacementFaultStage);
                if (File.Exists(target)) File.Replace(temporary, target, null);
                else File.Move(temporary, target);
                replaced = true;
            }
            finally
            {
                // A successfully moved/replaced staging path no longer exists.
                // For the manifest transaction boundary, retain an uncommitted
                // staging file so it can be diagnosed without becoming recovery
                // input. Other callers retain their historical cleanup behavior.
                if ((replaced || !preserveTemporaryOnFailure) && File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        private static string ProjectRoot() => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        private static string ProjectAbsolute(string projectRelative) =>
            Path.GetFullPath(Path.Combine(ProjectRoot(), (projectRelative ?? string.Empty).Replace('/', Path.DirectorySeparatorChar)));

        private static string ToProjectRelative(string absolute)
        {
            var root = ProjectRoot().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return absolute.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                ? absolute.Substring(root.Length).Replace('\\', '/')
                : absolute.Replace('\\', '/');
        }

        private static string SafeFileName(string value)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var chars = (value ?? "target").Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
            var result = new string(chars).Trim();
            return string.IsNullOrEmpty(result) ? "target" : result;
        }

        private static string ShortHash(string value) =>
            Sha256(Encoding.UTF8.GetBytes(value ?? string.Empty)).Substring(0, 8);

        private static int ClampDimension(int value, int fallback) => Mathf.Clamp(value <= 0 ? fallback : value, 1, 4096);
        private static long UtcNowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private static string WireId(UnityEngine.Object value) => UPilotEntityIds.ToWireId(value).ToString(CultureInfo.InvariantCulture);

        private static SnapshotFailurePayload Failure(string targetId, string code, string message, string stage) =>
            new SnapshotFailurePayload { targetId = targetId, code = code, message = message, stage = stage };

        private static string Sha256(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty).ToLowerInvariant();
        }

        private sealed class ResolvedSnapshotTarget
        {
            public SnapshotTargetRequestPayload request;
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

        private sealed class ResolvedTargets
        {
            public readonly List<ResolvedSnapshotTarget> targets = new List<ResolvedSnapshotTarget>();
            public readonly List<ResolvedFailure> failures = new List<ResolvedFailure>();
        }

        private sealed class ResolvedFailure
        {
            public SnapshotTargetRequestPayload request;
            public SnapshotFailurePayload failure;
        }

        internal sealed class SnapshotRequestException : Exception
        {
            public string Code { get; }
            public SnapshotRequestException(string code, string message) : base(message) { Code = code; }
        }
    }
}
