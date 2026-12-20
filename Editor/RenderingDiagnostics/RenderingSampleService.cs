// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Rendering
{
    [Serializable] public sealed class RenderingSampleRequest
    {
        public int schemaVersion = 1;
        public string expectedServerLifecycleId, serverLifecycleId;
        public string requestId, mode = "instancing", geometry = "triangle";
        public int instanceCount = 100, warmupFrames = 60, sampleFrames = 300, rounds = 3, timeoutSeconds = 120;
        public string[] markerNames = Array.Empty<string>();
        public RenderingAuthorization authorization;
    }
    [Serializable] public sealed class RenderingSampleStatus
    {
        public string requestId, status, reason = "", cleanup = "pending", pipeline, unityVersion, platform, captureId = "";
        public string observerEffect = "unverified", evidenceKind = "measurement";
        public string geometry, mode, quality, graphicsDevice, buildGuid, sourceProject, measurementCoverage = "pending";
        public string pipelineConfiguration, colorSpace;
        public int warmupFrames, sampleFrames;
        public int width = 512, height = 512, seed;
        public RenderingCameraFact camera;
        public RenderingOwnershipReceipt ownership;
        public bool terminal, ownedObjectsReleased;
        public int remainingOwnedObjects = -1;
        public int round, frame, instanceCount;
        public double elapsedSeconds;
        public List<string> captureIds = new();
        public List<string> captureReports = new();
        public List<string> limitations = new();
        public List<string> selectedMarkers = new(), unavailableCounters = new(), suppressedCounters = new();
        public List<RenderingMeasurement> measurements = new();
    }
    [Serializable] public sealed class RenderingProfilerObservation
    {
        public string captureId, status, reportJson;
        public bool terminal, released, reportVerified;
        public int sampleCount;
        public string[] selectedMarkers = Array.Empty<string>(), unavailableCounters = Array.Empty<string>(), suppressedCounters = Array.Empty<string>();
        public RenderingMarkerSummary[] markerSummaries = Array.Empty<RenderingMarkerSummary>();
    }
    [Serializable] public sealed class RenderingMarkerSummary { public string name, unit; public int sampleCount; public double average, p50, p95, p99, max; }
    [Serializable] public sealed class RenderingMeasurement { public string captureId, reportPath; public int round, sampleCount; public RenderingMarkerSummary[] markers; }
    [Serializable] public sealed class RenderingMarkerCapability { public string name, unit, category; }
    /// <summary>Delegate boundary to the existing profiler owner. No Recorder, parallel capture service or hidden mode switch.</summary>
    public static class RenderingProfilerAccess
    {
        public static Func<RenderingAuthorization, double, object> Prepare;
        public static Func<string, string[], double, object, RenderingProfilerObservation> Begin;
        public static Func<string, RenderingProfilerObservation> Observe;
        public static Func<string, RenderingProfilerObservation> Stop;
        public static Func<RenderingMarkerCapability[]> ListMarkers;
    }
    /// <summary>One sample's temporary playback baseline; never persists project settings or owns service state.</summary>
    public sealed class RenderingBackgroundPlaybackLease
    {
        private readonly Func<bool> _read;
        private readonly Action<bool> _write;
        private bool _writeDispatched;
        public bool OriginalValue { get; }
        public bool RestoreVerified { get; private set; }
        public RenderingBackgroundPlaybackLease(Func<bool> read, Action<bool> write)
        { _read = read ?? throw new ArgumentNullException(nameof(read)); _write = write ?? throw new ArgumentNullException(nameof(write)); OriginalValue = _read(); }
        public void Acquire(Action guard)
        {
            if (OriginalValue) return;
            guard?.Invoke(); _writeDispatched = true; _write(true);
            if (!_read()) throw new InvalidOperationException("Rendering background playback activation was not verified.");
        }
        public void Restore(Action guard)
        {
            if (RestoreVerified) return;
            if (_writeDispatched) { guard?.Invoke(); _write(OriginalValue); }
            if (_read() != OriginalValue) throw new InvalidOperationException("Rendering background playback baseline restoration was not verified.");
            RestoreVerified = true;
        }
    }
    [InitializeOnLoad]
    public static class RenderingSampleService
    {
        private sealed class Run
        {
            internal RenderingSampleRequest request;
            internal RenderingSampleStatus status;
            internal string fingerprint, desiredTerminal;
            internal readonly Stopwatch clock = new();
            internal Scene scene;
            internal GameObject root;
            internal Mesh mesh;
            internal Material material;
            internal RenderTexture texture;
            internal Camera camera;
            internal Matrix4x4[][] matrices;
            internal MaterialPropertyBlock[] properties;
            internal int lastFrame = -1;
            internal AsyncOperation unload;
            internal double cleanupDeadline;
            internal Action ownerGuard;
            internal PackageOperationFailures failures;
            internal Action releaseGuard;
            internal object profilerAuthorization;
            internal bool stopDispatched;
            internal readonly HashSet<Mesh> combinedMeshes = new();
            internal ulong sceneMask;
            internal Camera[] externalCameras;
            internal bool cleanupDispatched, ownerCleanupPending;
            internal RenderingBackgroundPlaybackLease backgroundPlayback;
            internal Action cleanupGuard;
            internal bool backgroundRestoreDispatched;
        }
        private static readonly Dictionary<string, Run> Runs = new(StringComparer.Ordinal);
        private static Run _active;
        private const string ActiveReceiptKey = "UPilot.Rendering.Sample.Active.v1";
        private static readonly RenderingOwnershipReceipt RecoveredUnknown;
        public static bool HasActive => _active != null || RecoveredUnknown != null;
        public static string ActiveId => _active?.request.requestId ?? RecoveredUnknown?.requestId;
        public static bool CleanupUnverified => _active?.status.cleanup == "unverified" || RecoveredUnknown != null;
        public static event Action<RenderingSampleStatus> Completed;
        static RenderingSampleService()
        {
            string prior = SessionState.GetString(ActiveReceiptKey, "");
            if (!string.IsNullOrEmpty(prior)) RecoveredUnknown = prior.StartsWith("{", StringComparison.Ordinal) ? JsonUtility.FromJson<RenderingOwnershipReceipt>(prior) : new RenderingOwnershipReceipt { requestId = prior, kind = "sample", target = "legacy receipt: target/deadline unknown" };
            EditorApplication.update += Tick;
            AssemblyReloadEvents.beforeAssemblyReload += () => CancelActive("domain_reload");
            EditorApplication.quitting += () => CancelActive("editor_quit");
        }
        public static RenderingSampleStatus Start(RenderingSampleRequest request) => Start(request, null);
        public static RenderingSampleStatus Start(RenderingSampleRequest request, PackageOperationFailures failures)
        {
            RenderingDiagnosticService.RequireMainThread(); RenderingDiagnosticService.RequireId(request?.requestId);
            if (request.schemaVersion != 1) throw new ArgumentException("Unsupported schemaVersion.");
            string fingerprint = RenderingDiagnosticService.Fingerprint(request);
            if (Runs.TryGetValue(request.requestId, out var previous))
            { if (previous.fingerprint != fingerprint) throw new InvalidOperationException("RENDERING_REQUEST_CONFLICT"); return Status(request.requestId); }
            RenderingDiagnosticService.RequireAvailable(request.authorization);
            if (!EditorApplication.isPlaying || EditorApplication.isPaused) throw new InvalidOperationException("Sample requires an explicit unpaused PlayMode plan.");
            if (request.instanceCount < 1 || request.instanceCount > 5000 || request.warmupFrames < 1 || request.warmupFrames > 3600 || request.sampleFrames < 1 || request.sampleFrames > 3600 || request.rounds < 1 || request.rounds > 10 || request.timeoutSeconds < 30 || request.timeoutSeconds > 600)
                throw new ArgumentException("Sample bounds exceeded.");
            if (request.mode != "baseline" && request.mode != "static" && request.mode != "instancing") throw new ArgumentException("mode must be baseline, static or instancing.");
            if (request.geometry != "triangle" && request.geometry != "quad") throw new ArgumentException("geometry must be triangle or quad.");
            if (request.markerNames == null || request.markerNames.Length > 64 || Array.Exists(request.markerNames, value => string.IsNullOrWhiteSpace(value) || value.Length > 256)) throw new ArgumentException("At most 64 explicit marker names, each 1–256 characters, are supported.");
            if (request.mode == "instancing" && !SystemInfo.supportsInstancing) throw new InvalidOperationException("Graphics device does not support instancing.");
            if (RenderingProfilerAccess.Prepare == null || RenderingProfilerAccess.Begin == null || RenderingProfilerAccess.Observe == null || RenderingProfilerAccess.Stop == null) throw new InvalidOperationException("Existing profiler owner adapter is unavailable.");
            if (Runs.Count >= 32) throw new InvalidOperationException("Sample history budget exhausted.");
            var run = new Run { request = RenderingDiagnosticService.Clone(request), fingerprint = fingerprint, failures = failures,
                status = new RenderingSampleStatus { requestId = request.requestId, status = "preparing", pipeline = RenderingFacts.Pipeline,
                    unityVersion = Application.unityVersion, platform = EditorUserBuildSettings.activeBuildTarget.ToString(), instanceCount = request.instanceCount } };
            run.ownerGuard = RenderingDiagnosticService.CaptureOwner?.Invoke(request.authorization);
            run.releaseGuard = RenderingDiagnosticService.CaptureRelease?.Invoke(request.authorization);
            run.profilerAuthorization = RenderingProfilerAccess.Prepare(request.authorization, request.timeoutSeconds);
            long acceptedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            run.status.ownership = new RenderingOwnershipReceipt { requestId = request.requestId, kind = "sample", domainId = RenderingFacts.DomainId, serverLifecycleId = request.serverLifecycleId,
                projectPath = Application.dataPath, resourceState = "preparing",
                parentRunId = request.authorization?.parentRunId, caseActivation = request.authorization?.caseActivation, occurrenceId = request.authorization?.occurrenceId,
                acceptedUtcMs = acceptedUtc, deadlineUtcMs = acceptedUtc + request.timeoutSeconds * 1000L, timeoutSeconds = request.timeoutSeconds,
                originalParentDeadlineUtcMs = request.authorization?.originalDeadlineUtcMs ?? 0, target = "UPilot.RenderingSample." + request.requestId };
            run.status.geometry = request.geometry; run.status.mode = request.mode; run.status.quality = QualitySettings.names[QualitySettings.GetQualityLevel()];
            run.status.warmupFrames = request.warmupFrames; run.status.sampleFrames = request.sampleFrames; run.status.colorSpace = QualitySettings.activeColorSpace.ToString();
            run.status.graphicsDevice = SystemInfo.graphicsDeviceName + "/" + SystemInfo.graphicsDeviceType; run.status.buildGuid = Application.buildGUID; run.status.sourceProject = Application.dataPath;
            run.status.limitations.Add("Editor/offscreen 512x512 workload, not device performance. Other project workloads are not disabled; A/B requires equivalent external conditions.");
            run.status.limitations.Add("Native recorder observer cost is unverified. Captures contain aggregate markers, not per-object GPU costs.");
            SaveOwnership(run);
            Runs.Add(request.requestId, run); _active = run; run.clock.Start();
            try { Prepare(run); run.status.status = "warming"; }
            catch (Exception error) { PackageDiagnostics.OperationFailure("Rendering", error, run.failures); Finish(run, "failed", error.GetType().Name); }
            return Status(request.requestId);
        }
        private static void Prepare(Run run)
        {
            run.backgroundPlayback = new RenderingBackgroundPlaybackLease(() => Application.runInBackground, value => Application.runInBackground = value);
            run.status.ownership.backgroundPlaybackAcquired = true;
            run.status.ownership.backgroundPlaybackOriginal = run.backgroundPlayback.OriginalValue;
            SaveOwnership(run); // Persist the original baseline before dispatching its temporary mutation.
            run.backgroundPlayback.Acquire(run.ownerGuard);
            var shader = Shader.Find(UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline == null ? "Hidden/UPilot/RenderingDiagnostics/Sample" : "Hidden/UPilot/RenderingDiagnostics/SampleURP");
            if (shader == null || !shader.isSupported) throw new InvalidOperationException("Sample shader unsupported in the current pipeline.");
            var pipeline = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
            if (pipeline != null && !pipeline.GetType().FullName.Contains("UniversalRenderPipelineAsset")) throw new InvalidOperationException("Sample supports Built-in and URP only.");
            run.sceneMask = EditorSceneManager.CalculateAvailableSceneCullingMask();
            if (run.sceneMask == 0 || (run.sceneMask & SceneCullingMasks.DefaultSceneCullingMask) != 0) throw new InvalidOperationException("No isolated scene culling bit is available.");
            run.externalCameras = Resources.FindObjectsOfTypeAll<Camera>();
            foreach (var external in run.externalCameras) if ((external.overrideSceneCullingMask & run.sceneMask) != 0) throw new InvalidOperationException("An external camera includes the proposed isolated scene culling mask.");
            run.scene = SceneManager.CreateScene("UPilot.RenderingSample." + run.request.requestId);
            EditorSceneManager.SetSceneCullingMask(run.scene, run.sceneMask);
            run.root = new GameObject("UPilot owned rendering sample"); SceneManager.MoveGameObjectToScene(run.root, run.scene);
            run.root.hideFlags = HideFlags.DontSave;
            run.mesh = CreateMesh(run.request.geometry == "quad");
            run.material = new Material(shader) { name = "UPilot owned sample material", hideFlags = HideFlags.HideAndDontSave, enableInstancing = run.request.mode == "instancing" };
            run.texture = new RenderTexture(512, 512, 24) { name = "UPilot owned sample output", hideFlags = HideFlags.HideAndDontSave }; run.texture.Create();
            var cameraObject = new GameObject("UPilot sample camera"); cameraObject.transform.SetParent(run.root.transform, false);
            run.camera = cameraObject.AddComponent<Camera>(); run.camera.targetTexture = run.texture; run.camera.clearFlags = CameraClearFlags.SolidColor;
            run.camera.backgroundColor = Color.black; run.camera.orthographic = true; run.camera.orthographicSize = 16;
            run.camera.transform.position = new Vector3(0, 0, -10); run.camera.nearClipPlane = .1f; run.camera.farClipPlane = 20;
            // Scene culling mask isolates native camera rendering from the user's loaded scenes without changing layers/settings.
            run.camera.scene = run.scene;
            run.camera.overrideSceneCullingMask = run.sceneMask;
            run.status.camera = RenderingFacts.ReadCamera(run.camera);
            var provider = RenderingFacts.PipelineProvider;
            run.status.pipelineConfiguration = provider != null && provider.Supports(pipeline) ? provider.Read(run.camera, null) : "public pipeline configuration unavailable";
            var owned = run.status.ownership; owned.sceneHandle = run.scene.handle; owned.cameraKey = RenderingFacts.Identity(run.camera).key; owned.rootKey = RenderingFacts.Identity(run.root).key;
            owned.meshKey = RenderingFacts.Identity(run.mesh).key; owned.materialKey = RenderingFacts.Identity(run.material).key; owned.textureKey = RenderingFacts.Identity(run.texture).key; SaveOwnership(run);
            int chunks = (run.request.instanceCount + 1022) / 1023;
            int columns = Mathf.CeilToInt(Mathf.Sqrt(run.request.instanceCount));
            int rows = (run.request.instanceCount + columns - 1) / columns;
            float spacing = 28f / Mathf.Max(columns, rows), scale = Mathf.Min(1f, spacing * .7f);
            run.matrices = new Matrix4x4[chunks][]; run.properties = new MaterialPropertyBlock[chunks];
            for (int chunk = 0, index = 0; chunk < chunks; chunk++)
            {
                int count = Math.Min(1023, run.request.instanceCount - index);
                run.matrices[chunk] = new Matrix4x4[count]; run.properties[chunk] = new MaterialPropertyBlock();
                var colors = new Vector4[count];
                for (int i = 0; i < count; i++, index++)
                {
                    var position = new Vector3((index % columns - (columns - 1) * .5f) * spacing - scale * .5f, (index / columns - (rows - 1) * .5f) * spacing - scale * .5f, 0);
                    run.matrices[chunk][i] = Matrix4x4.TRS(position, Quaternion.identity, Vector3.one * scale); colors[i] = Color.white;
                    if (run.request.mode == "instancing") continue;
                    var go = new GameObject("sample-" + index); go.transform.SetParent(run.root.transform, false); go.transform.position = position; go.transform.localScale = Vector3.one * scale;
                    go.AddComponent<MeshFilter>().sharedMesh = run.mesh; var renderer = go.AddComponent<MeshRenderer>(); renderer.sharedMaterial = run.material; renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; renderer.receiveShadows = false;
                }
                run.properties[chunk].SetVectorArray("_Color", colors);
            }
            if (run.request.mode == "static")
            {
                StaticBatchingUtility.Combine(run.root);
                foreach (var filter in run.root.GetComponentsInChildren<MeshFilter>())
                    if (filter.sharedMesh != null && filter.sharedMesh != run.mesh) run.combinedMeshes.Add(filter.sharedMesh);
            }
        }
        public static Mesh CreateMesh(bool quad)
        {
            var mesh = new Mesh { name = quad ? "UPilot sample quad" : "UPilot sample triangle", hideFlags = HideFlags.HideAndDontSave };
            mesh.vertices = quad ? new[] { Vector3.zero, Vector3.up, Vector3.one - Vector3.forward, Vector3.right } : new[] { Vector3.zero, Vector3.up, Vector3.right };
            mesh.triangles = quad ? new[] { 0, 1, 2, 0, 2, 3 } : new[] { 0, 1, 2 };
            mesh.uv = quad ? new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right } : new[] { Vector2.zero, Vector2.up, Vector2.right };
            mesh.RecalculateBounds(); return mesh;
        }
        private static void Tick()
        {
            var run = _active; if (run == null) return;
            try
            {
                if (run.desiredTerminal != null) { Drain(run); return; }
                run.ownerGuard?.Invoke();
                foreach (var external in run.externalCameras) if (external != null && (external.overrideSceneCullingMask & run.sceneMask) != 0) { Finish(run, "interrupted", "external_camera_isolation_changed"); return; }
                if (!EditorApplication.isPlaying || EditorApplication.isCompiling || EditorApplication.isUpdating) { Finish(run, "interrupted", "editor_changed"); return; }
                if (run.clock.Elapsed.TotalSeconds >= run.request.timeoutSeconds - 25) { Finish(run, "timedOut", "sample_deadline"); return; }
                // Report IO has its own original worker; observing it must not depend on another Player frame.
                if (run.status.status == "awaitingCapture") { ObserveCapture(run); return; }
                if (EditorApplication.isPaused || Time.frameCount == run.lastFrame) return;
                run.lastFrame = Time.frameCount;
                if (run.request.mode == "instancing")
                    for (int i = 0; i < run.matrices.Length; i++) Graphics.DrawMeshInstanced(run.mesh, 0, run.material, run.matrices[i], run.matrices[i].Length, run.properties[i], UnityEngine.Rendering.ShadowCastingMode.Off, false, 0, run.camera);
                run.status.frame++;
                if (run.status.status == "warming" && run.status.frame >= run.request.warmupFrames)
                {
                    var receipt = RenderingProfilerAccess.Begin("rendering-" + run.request.requestId + "-" + run.status.round, run.request.markerNames,
                        Math.Max(1, run.request.timeoutSeconds - run.clock.Elapsed.TotalSeconds - 25), run.profilerAuthorization);
                    if (receipt == null || string.IsNullOrEmpty(receipt.captureId)) throw new InvalidOperationException("Profiler start receipt missing; no replay.");
                    run.status.captureId = receipt.captureId; run.stopDispatched = false; run.status.captureIds.Add(receipt.captureId); run.status.status = "sampling"; run.status.frame = 0;
                    run.status.ownership.captureIds.Add(receipt.captureId); run.status.ownership.outputPath = receipt.reportJson; SaveOwnership(run);
                    run.status.selectedMarkers = new List<string>(receipt.selectedMarkers); run.status.unavailableCounters = new List<string>(receipt.unavailableCounters); run.status.suppressedCounters = new List<string>(receipt.suppressedCounters);
                }
                else if (run.status.status == "sampling" && run.status.frame >= run.request.sampleFrames)
                {
                    run.releaseGuard?.Invoke(); run.stopDispatched = true; RenderingProfilerAccess.Stop(run.status.captureId); run.status.status = "awaitingCapture";
                }
            }
            catch (Exception error)
            {
                if (run.failures != null) run.failures.Record(error, "Rendering sample " + run.request.requestId);
                else PackageDiagnostics.LogException("Rendering", new InvalidOperationException("[UPilot Rendering] Sample " + run.request.requestId + " failed.", error));
                Finish(run, "failed", error.GetType().Name);
            }
        }
        private static void ObserveCapture(Run run)
        {
            var capture = RenderingProfilerAccess.Observe(run.status.captureId);
            if (capture == null || !capture.terminal) return;
            if (!capture.released) throw new InvalidOperationException("Profiler release is unverified.");
            if (!capture.reportVerified) throw new InvalidOperationException("Profiler report was not verified.");
            if (capture.sampleCount <= 0) throw new InvalidOperationException("Profiler recorded no samples; report presence is not measurement evidence.");
            run.status.measurements.Add(new RenderingMeasurement { captureId = capture.captureId, reportPath = capture.reportJson, round = run.status.round, sampleCount = capture.sampleCount, markers = capture.markerSummaries });
            run.status.measurementCoverage = capture.unavailableCounters.Length == 0 ? "complete-for-selected-markers" : "partial-unavailable-markers";
            run.status.captureReports.Add(capture.reportJson ?? ""); run.status.captureId = ""; run.status.round++;
            run.status.ownership.reportPaths.Add(capture.reportJson ?? ""); SaveOwnership(run);
            if (run.status.round >= run.request.rounds) Finish(run, "completed", "");
            else { run.status.status = "warming"; run.status.frame = 0; }
        }
        public static RenderingSampleStatus Status(string id)
        {
            RenderingDiagnosticService.RequireMainThread();
            if (id == RecoveredUnknown?.requestId && !string.IsNullOrEmpty(id)) return new RenderingSampleStatus { requestId = id, status = "interrupted", terminal = true, cleanup = "unverified", ownership = RenderingDiagnosticService.Clone(RecoveredUnknown), reason = "Domain changed before verified scene/capture release. Original work is not replayed and conflicting samples remain blocked in this Editor session." };
            if (!Runs.TryGetValue(id, out var run)) throw new ArgumentException("Unknown sample.");
            var result = RenderingDiagnosticService.Clone(run.status); if (!result.terminal) result.elapsedSeconds = run.clock.Elapsed.TotalSeconds; return result;
        }
        public static RenderingSampleStatus Cancel(string id)
        { RenderingDiagnosticService.RequireMainThread(); if (!Runs.TryGetValue(id, out var run)) throw new ArgumentException("Unknown sample."); Finish(run, "cancelled", "user_cancelled"); return Status(id); }
        public static void CancelActive(string reason) { if (_active != null) Finish(_active, "interrupted", reason); }
        private static void Finish(Run run, string state, string reason)
        {
            if (run.status.terminal || run.desiredTerminal != null) return;
            run.desiredTerminal = state; run.status.reason = reason; run.status.status = "cleaning";
            run.cleanupDeadline = Math.Min(run.request.timeoutSeconds - 15, run.clock.Elapsed.TotalSeconds + 10);
            if (run.clock.Elapsed.TotalSeconds >= run.cleanupDeadline)
            { run.status.cleanup = "unverified"; run.status.reason += "; original cleanup budget expired before dispatch"; Drain(run); return; }
            if (run.request.authorization != null)
            {
                try { (run.releaseGuard ?? run.ownerGuard)?.Invoke(); }
                catch { run.ownerCleanupPending = true; run.status.status = "awaitingOwnerCleanup"; SaveOwnership(run); return; }
            }
            DispatchCleanup(run, run.releaseGuard ?? run.ownerGuard);
        }
        public static RenderingSampleStatus CleanupFlow(string id, Action originalCleanupGuard)
        {
            RenderingDiagnosticService.RequireMainThread();
            if (!Runs.TryGetValue(id, out var run) || run.request.authorization == null) throw new ArgumentException("No original Flow sample owner.");
            if (originalCleanupGuard == null) throw new ArgumentNullException(nameof(originalCleanupGuard)); originalCleanupGuard();
            if (run.desiredTerminal == null) { run.desiredTerminal = "cancelled"; run.status.reason = "original Flow cleanup"; run.cleanupDeadline = Math.Min(run.request.timeoutSeconds - 15, run.clock.Elapsed.TotalSeconds + 10); }
            if (!run.cleanupDispatched && !run.status.terminal)
            {
                if (run.clock.Elapsed.TotalSeconds >= run.cleanupDeadline) { run.status.cleanup = "unverified"; Drain(run); }
                else DispatchCleanup(run, originalCleanupGuard);
            }
            else Drain(run);
            return Status(id);
        }
        private static void DispatchCleanup(Run run, Action guard)
        {
            run.cleanupGuard = guard;
            run.cleanupDispatched = true; run.ownerCleanupPending = false; run.status.status = "cleaning";
            run.status.ownership.resourceState = "cleanup_dispatched"; SaveOwnership(run);
            try
            {
                if (!string.IsNullOrEmpty(run.status.captureId) && !run.stopDispatched) { guard?.Invoke(); run.stopDispatched = true; RenderingProfilerAccess.Stop(run.status.captureId); }
                if (run.camera != null) { guard?.Invoke(); run.camera.targetTexture = null; }
                if (run.root != null) { guard?.Invoke(); Object.DestroyImmediate(run.root); }
                if (run.mesh != null) { guard?.Invoke(); Object.DestroyImmediate(run.mesh); }
                foreach (var combined in run.combinedMeshes) if (combined != null) { guard?.Invoke(); Object.DestroyImmediate(combined); }
                if (run.material != null) { guard?.Invoke(); Object.DestroyImmediate(run.material); }
                if (run.texture != null) { guard?.Invoke(); run.texture.Release(); guard?.Invoke(); Object.DestroyImmediate(run.texture); }
                if (run.scene.IsValid() && run.scene.isLoaded) { guard?.Invoke(); run.unload = SceneManager.UnloadSceneAsync(run.scene); }
            }
            catch (Exception error) { ReportCleanupFailure(run, error); }
            Drain(run);
        }
        private static void Drain(Run run)
        {
            if (run.status.terminal) return;
            if (run.ownerCleanupPending && run.clock.Elapsed.TotalSeconds < run.cleanupDeadline) return;
            int remaining = (run.root != null ? 1 : 0) + (run.mesh != null ? 1 : 0) + (run.material != null ? 1 : 0) + (run.texture != null ? 1 : 0) + (run.camera != null ? 1 : 0);
            foreach (var mesh in run.combinedMeshes) if (mesh != null) remaining++;
            run.status.remainingOwnedObjects = remaining; run.status.ownedObjectsReleased = remaining == 0;
            bool pending = run.scene.IsValid() && run.scene.isLoaded || run.unload != null && !run.unload.isDone;
            pending |= !run.status.ownedObjectsReleased;
            if (!string.IsNullOrEmpty(run.status.captureId))
            {
                var capture = RenderingProfilerAccess.Observe(run.status.captureId);
                pending |= capture == null || !capture.terminal || !capture.released;
                if (capture != null && capture.terminal && capture.released) { run.status.captureReports.Add(capture.reportJson ?? ""); run.status.captureId = ""; }
            }
            // Keep Player advancement until native unload has completed; restoring earlier can stall that cleanup itself.
            if ((!pending || run.status.cleanup == "unverified") && run.cleanupDispatched && !run.backgroundRestoreDispatched && run.clock.Elapsed.TotalSeconds < run.cleanupDeadline)
            {
                run.backgroundRestoreDispatched = true;
                try
                {
                    run.backgroundPlayback?.Restore(run.cleanupGuard);
                    run.status.ownership.backgroundPlaybackRestoreVerified = run.backgroundPlayback == null || run.backgroundPlayback.RestoreVerified;
                    SaveOwnership(run);
                }
                catch (Exception error) { ReportCleanupFailure(run, error); }
            }
            pending |= run.backgroundPlayback != null && !run.backgroundPlayback.RestoreVerified;
            if (pending && run.clock.Elapsed.TotalSeconds < run.cleanupDeadline) return;
            if (pending || run.status.cleanup == "unverified") { run.status.cleanup = "unverified"; run.status.status = "failed"; }
            else { run.status.cleanup = "verified"; run.status.status = run.desiredTerminal; _active = null; SessionState.EraseString(ActiveReceiptKey); }
            run.status.terminal = true; run.status.elapsedSeconds = run.clock.Elapsed.TotalSeconds;
            if (run.status.status == "timedOut" || run.status.cleanup == "unverified")
            {
                var message = "[UPilot Rendering] Sample " + run.request.requestId + " ended " + run.status.status + "; cleanup=" + run.status.cleanup + "; " + run.status.reason;
                if (run.failures == null) PackageDiagnostics.Log("Rendering", LogType.Error, message);
                else run.failures.RecordTerminalError(message);
            }
            run.failures = null;
            if (Completed != null) foreach (Action<RenderingSampleStatus> callback in Completed.GetInvocationList())
                try { callback(RenderingDiagnosticService.Clone(run.status)); } catch (Exception error) { PackageDiagnostics.LogException("Rendering", error); }
        }
        private static void ReportCleanupFailure(Run run, Exception error)
        {
            if (run.failures == null) PackageDiagnostics.LogException("Rendering", error);
            else run.failures.RecordCleanup(error, "Rendering sample cleanup " + run.request.requestId);
            run.status.cleanup = "unverified";
            run.desiredTerminal = "failed";
        }

        private static void SaveOwnership(Run run)
        {
            var owned = run.status.ownership;
            if (run.scene.IsValid()) owned.sceneHandle = run.scene.handle;
            if (run.root != null) owned.rootKey = RenderingFacts.Identity(run.root).key;
            if (run.camera != null) owned.cameraKey = RenderingFacts.Identity(run.camera).key;
            if (run.mesh != null) owned.meshKey = RenderingFacts.Identity(run.mesh).key;
            if (run.material != null) owned.materialKey = RenderingFacts.Identity(run.material).key;
            if (run.texture != null) owned.textureKey = RenderingFacts.Identity(run.texture).key;
            SessionState.SetString(ActiveReceiptKey, JsonUtility.ToJson(owned));
        }
    }
}
