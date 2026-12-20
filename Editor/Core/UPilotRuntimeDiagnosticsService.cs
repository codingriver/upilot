// -----------------------------------------------------------------------
// UPilot Editor — runtime NavMesh and Profiler diagnostics
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEditor;
using UnityEngine;
using UnityEngine.AI;

namespace CodingRiver.UPilot
{
    [Serializable] public class NavMeshStatusMessage { public NavMeshStatusPayload payload; }
    [Serializable] public class NavMeshStatusPayload { public bool includeSurfaces = true; public bool includeAgents = true; public bool includeTriangulation = true; }
    [Serializable] public class NavMeshSampleMessage { public NavMeshSamplePayload payload; }
    [Serializable] public class NavMeshSamplePayload { public List<NavMeshPointPayload> points = new(); public float maxDistance = 10f; public int areaMask = NavMesh.AllAreas; public int agentTypeId = -1; }
    [Serializable] public class NavMeshPointPayload { public float x; public float y; public float z; }
    [Serializable] public class NavMeshVectorPayload { public float x; public float y; public float z; public NavMeshVectorPayload() { } public NavMeshVectorPayload(Vector3 value) { x = value.x; y = value.y; z = value.z; } }
    [Serializable] public class NavMeshBoundsPayload { public NavMeshVectorPayload center; public NavMeshVectorPayload size; }
    [Serializable] public class NavMeshSurfaceInfoPayload
    {
        public string gameObjectPath;
        public ulong instanceId;
        public bool enabled;
        public bool activeInHierarchy;
        public string componentType;
        public string navMeshDataName;
        public int navMeshDataInstanceId;
        public bool navMeshDataInstanceValid;
        public int agentTypeId;
        public int sourceLayerMask;
        public int defaultArea;
        public NavMeshVectorPayload transformPosition;
        public NavMeshVectorPayload transformEulerAngles;
        public NavMeshVectorPayload transformLossyScale;
        public NavMeshBoundsPayload sourceBounds;
        public NavMeshBoundsPayload inferredWorldBounds;
        public string registrationMatrixSource = "surfaceTransform-inferred";
        public bool registrationTransformDirectlyObservable;
        public string registrationState;
        public long surfaceTransformVersion;
        public long transformChangedAt;
    }
    [Serializable] public class NavMeshAgentSummaryPayload { public int total; public int enabled; public int active; public int onNavMesh; public int offNavMesh; }
    [Serializable] public class NavMeshTriangulationPayload { public int vertexCount; public int triangleCount; public int areaCount; public NavMeshBoundsPayload worldBounds; }
    [Serializable] public class NavMeshStatusResultPayload
    {
        public bool ok = true;
        public long observedAt;
        public long observationVersion;
        public string observationSignature;
        public List<NavMeshSurfaceInfoPayload> surfaces = new();
        public NavMeshAgentSummaryPayload agents;
        public NavMeshTriangulationPayload triangulation;
        public string limitation = "Unity public APIs do not expose the registered NavMeshDataInstance matrix; inferredWorldBounds uses the current Surface Transform and is explicitly marked inferred.";
    }
    [Serializable] public class NavMeshSampleItemPayload
    {
        public NavMeshVectorPayload requested;
        public bool found;
        public NavMeshVectorPayload hitPosition;
        public float distance;
        public int mask;
        public bool edgeFound;
        public NavMeshVectorPayload edgePosition;
        public float edgeDistance;
        public string matchingSurfacePath;
        public string matchingConfidence;
        public int matchingNavMeshDataInstanceId;
        public int matchingAgentTypeId;
        public string registrationMatrixSource;
    }
    [Serializable] public class NavMeshSampleResultPayload { public bool ok = true; public float maxDistance; public int areaMask; public int agentTypeId; public List<NavMeshSampleItemPayload> samples = new(); }

    [Serializable] public class ProfilerCaptureStartMessage { public ProfilerCaptureStartPayload payload; }
    [Serializable] public class ProfilerCaptureStartPayload
    {
        public string captureMode = "lowOverhead";
        public int maxSamples = 4096;
        public float durationSec = 30f;
        public bool useConfiguredDuration;
        public int sampleEveryFrames = 1;
        public string title = "runtime-profiler";
        public string outputDirectory = "";
        public string[] markerNames;
        public string markerNameRegex = "";
        public int maxMarkers = 64;
        public string telemetryTypeName = "";
        public string telemetryMethodName = "";
        public string baselineJsonPath = "";
        public bool includeDefaultAiMarkers = true;
    }
    [Serializable] public class ProfilerCaptureStatusMessage { public ProfilerCaptureStatusPayload payload; }
    [Serializable] public class ProfilerCaptureStatusPayload { public string captureId = ""; }
    [Serializable] public class ProfilerCaptureSamplePayload
    {
        public double collectorMs;
        public long collectorAllocatedBytes;
        public int frame;
        public double elapsedSec;
        public double mainThreadMs;
        public double renderThreadMs;
        public double gpuFrameMs;
        public long gcAllocatedBytes;
        public long gcCollectionCount;
        public long managedHeapUsedBytes;
        public long managedHeapReservedBytes;
        public long drawCalls;
        public long setPassCalls;
        public long batches;
        public long triangles;
        public long vertices;
        public int navMeshAgents;
        public int animators;
        public int skinnedMeshRenderers;
        public int particleSystems;
        public List<ProfilerMarkerValuePayload> markers = new();
        public string telemetryJson;
    }
    [Serializable] public class ProfilerMetricSummaryPayload { public string name; public string unit; public double p50; public double p95; public double p99; public double max; public double average; }
    [Serializable] public class ProfilerMarkerValuePayload { public bool unavailable; public string name; public string unit; public double value; }
    [Serializable] public class ProfilerMarkerSummaryPayload { public string name; public string unit; public double p50; public double p95; public double p99; public double max; public double average; public int sampleCount; }
    [Serializable] public class ProfilerPeakFramePayload { public string metric; public double value; public int frame; public double elapsedSec; public string telemetryJson; }
    [Serializable] public class ProfilerComparisonItemPayload { public string name; public string unit; public double baselineP95; public double currentP95; public double p95Delta; public double p95DeltaPercent; public double baselineMax; public double currentMax; public double maxDelta; }
    [Serializable] public class ProfilerComparisonPayload { public string baselinePath; public string baselineCaptureId; public string currentCaptureId; public List<ProfilerComparisonItemPayload> metrics = new(); }
    [Serializable] public class ProfilerArtifactsPayload { public string timingReportPath; public string jsonPath; public string csvPath; public string comparisonPath; }
    [Serializable] public class ProfilerCaptureResultPayload
    {
        public string captureMode;
        public int maxSamples;
        public double discoveryMs;
        public double startupMs;
        public double serializationMs;
        public double actualSamplesPerSec;
        public string samplingClock;
        public double editModeSampleHzCap;
        public bool allocationMeasurementAvailable;
        public string allocationMeasurementSource;
        public bool observerEffectDetected;
        public string observerEffectVerification = "unverified";
        public bool comparableBaseline;
        public List<WindowTelemetrySample> windowTelemetry = new();
        public int droppedWindowTelemetry;
        internal ProfilerCaptureResultPayload WithoutSamples()
        {
            var copy = (ProfilerCaptureResultPayload)MemberwiseClone();
            copy.samples = new List<ProfilerCaptureSamplePayload>();
            copy.windowTelemetry = new List<WindowTelemetrySample>();
            return copy;
        }
        public bool ok = true;
        public string captureId;
        public string status;
        public string reportStatus = "notStarted";
        public bool reportWorkerPending;
        public string title;
        public long startedAt;
        public long endedAt;
        public float durationSec;
        public double elapsedSec;
        public string elapsedSource;
        public bool elapsedFrozen;
        public int sampleEveryFrames;
        public int sampleCount;
        public int droppedSamples;
        public string jsonPath;
        public string csvPath;
        public string comparisonPath;
        public string baselineJsonPath;
        public string telemetrySampler;
        public int telemetryErrorCount;
        public string lastTelemetryError;
        public List<string> unavailableCounters = new();
        public List<string> selectedCounters = new();
        public List<string> suppressedCounters = new();
        public List<string> selectedMarkers = new();
        public List<string> requestedMarkerPatterns = new();
        public string markerDiscoverySource;
        public List<ProfilerMetricSummaryPayload> summaries = new();
        public List<ProfilerMarkerSummaryPayload> topMarkers = new();
        public List<ProfilerPeakFramePayload> peakFrames = new();
        public ProfilerComparisonPayload comparison;
        public ProfilerArtifactsPayload artifacts = new();
        public List<string> limitations = new();
        public List<ProfilerCaptureSamplePayload> samples = new();
    }

    public sealed class UPilotRuntimeDiagnosticsService
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileProfilerSample = new("UPilot.Profiler.Sample");
        private static readonly Unity.Profiling.ProfilerMarker ProfileRecorderRead = new("UPilot.Profiler.Recorders.Read");
        private static readonly Unity.Profiling.ProfilerMarker ProfileObjectInventory = new("UPilot.Profiler.ObjectInventory");
        private static readonly Unity.Profiling.ProfilerMarker ProfileTelemetrySample = new("UPilot.Profiler.Telemetry.Sample");

        private readonly UPilotBridge _bridge;
        private static long _navMeshObservationVersion;
        private static string _lastNavMeshSignature = "";
        private static readonly Dictionary<ulong, NavMeshTransformObservation> NavMeshTransformObservations = new();
        private static ProfilerCaptureState _profiler;
        // Isolated fixture seam: suspends the real report worker without blocking an Editor continuation.
        internal static Func<Task> PluginReportBarrierForTests;

        /// <summary>Exact capture receipt for an optional plugin. It cannot adopt a capture by string ID.</summary>
        public sealed class PluginProfilerLease
        {
            public string CaptureId { get; }
            internal PluginProfilerLease(string captureId) { CaptureId = captureId; }
            public ProfilerCaptureResultPayload Observe()
            {
                UPilotEditorExtensions.RequireMainThread();
                return GetProfilerStatus(CaptureId);
            }
            public ProfilerCaptureResultPayload Stop()
            {
                UPilotEditorExtensions.RequireMainThread();
                return StopProfiler(CaptureId, "Stopped");
            }
        }

        public sealed class PluginProfilerAuthorization
        {
            internal readonly string FlowRunId;
            internal readonly Action CheckOriginalOwner;
            internal readonly long DeadlineTimestamp;
            internal PluginProfilerAuthorization(string flowRunId, Action guard, double remainingSeconds)
            {
                FlowRunId = flowRunId; CheckOriginalOwner = guard;
                DeadlineTimestamp = checked(System.Diagnostics.Stopwatch.GetTimestamp()
                    + (long)(remainingSeconds * System.Diagnostics.Stopwatch.Frequency));
            }
        }

        /// <summary>Capture original Flow admission inside Execute, before any deferred warm-up.</summary>
        public static PluginProfilerAuthorization PreparePluginProfiler(
            string flowRunId = "", string instanceId = "", double totalBudgetSeconds = 600)
        {
            UPilotEditorExtensions.RequireMainThread();
            if (string.IsNullOrEmpty(flowRunId) != string.IsNullOrEmpty(instanceId))
                throw new ArgumentException("Both original Flow run and occurrence identities are required.");
            if (double.IsNaN(totalBudgetSeconds) || totalBudgetSeconds <= 0 || totalBudgetSeconds > 600)
                throw new ArgumentOutOfRangeException(nameof(totalBudgetSeconds));
            var host = string.IsNullOrEmpty(flowRunId) ? UPilotEditorWorkAdmission.ObserveHostWork()
                : UPilotEditorWorkAdmission.ObserveHostWorkForFlow(flowRunId, instanceId);
            if (!host.Known || host.Busy) throw new InvalidOperationException("PROFILER_HOST_BUSY: " + host.Reason);
            var owner = string.IsNullOrEmpty(flowRunId) ? null
                : UPilotEditorWorkAdmission.CaptureFlowAuthorization(flowRunId, instanceId);
            return new PluginProfilerAuthorization(flowRunId, owner == null ? null : (Action)owner.RequireNoOtherHostWork,
                owner == null ? totalBudgetSeconds : Math.Min(totalBudgetSeconds, owner.RemainingMilliseconds / 1000d));
        }

        public static PluginProfilerLease BeginPluginProfiler(ProfilerCaptureStartPayload payload,
            string flowRunId = "", string instanceId = "") =>
            BeginPluginProfiler(payload, PreparePluginProfiler(flowRunId, instanceId));

        /// <summary>Reuses the existing Profiler owner under its original accepted parent. No new scheduler.</summary>
        public static PluginProfilerLease BeginPluginProfiler(ProfilerCaptureStartPayload payload,
            PluginProfilerAuthorization authorization)
        {
            UPilotEditorExtensions.RequireMainThread();
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            if (authorization == null) throw new ArgumentNullException(nameof(authorization));
            authorization.CheckOriginalOwner?.Invoke();
            if (System.Diagnostics.Stopwatch.GetTimestamp() >= authorization.DeadlineTimestamp)
                throw new TimeoutException("Plugin profiler original parent deadline expired.");
            var state = UStatusService.Current;
            if (state != UStatus.EditModeIdle && state != UStatus.EditModePausedIdle
                && state != UStatus.PlayModeIdle && state != UStatus.PlayModePausedIdle)
                throw new InvalidOperationException("PROFILER_STABLE_EDITOR_REQUIRED: " + state);
            // A verified captured owner may exclude only its original Flow; all other host work remains checked.
            var host = UPilotBridge.ObserveExistingBusinessWork(authorization.FlowRunId);
            if (!host.Known || host.Busy) throw new InvalidOperationException("PROFILER_HOST_BUSY: " + host.Reason);
            // Freeze caller options before the existing owner allocates its resources.
            var frozen = JsonUtility.FromJson<ProfilerCaptureStartPayload>(JsonUtility.ToJson(payload));
            string captureId = StartProfiler(frozen).captureId;
            _profiler.pluginOwned = true;
            _profiler.pluginDeadlineTimestamp = authorization.DeadlineTimestamp;
            return new PluginProfilerLease(captureId);
        }

        // Do not sample, stop, persist or infer completion while checking update admission.
        internal static string[] ObserveActiveWork()
        {
            var current = _profiler;
            return current?.result?.status == "Running" || current?.reportWriter != null
                ? new[] { current.result.captureId ?? "profiler" } : Array.Empty<string>();
        }

        private sealed class NavMeshTransformObservation
        {
            public string signature;
            public long version;
            public long changedAt;
        }

        private sealed class ProfilerCaptureState
        {
            public bool pluginOwned, reportAborted;
            public long pluginDeadlineTimestamp = long.MaxValue;
            public Task<ProfilerCaptureResultPayload> reportWriter;
            public ProfilerCaptureSamplePayload[] buffer;
            public string[] markerKeys;
            public int editorTick;
            public ProfilerCaptureResultPayload result;
            public long startedTimestamp;
            public bool startedInPlayMode;
            public System.Threading.Timer editModeSampleTimer;
            public SynchronizationContext mainThreadContext;
            public SendOrPostCallback editModeSampleCallback;
            public int editModeSampleScheduled;
            public int lastSampledFrame = -1;
            public readonly Dictionary<string, ProfilerRecorder> recorders = new();
            public readonly Dictionary<string, string> markerUnits = new();
            public MethodInfo telemetryMethod;
        }

        static UPilotRuntimeDiagnosticsService()
        {
            EditorApplication.update += ObservePluginProfilerReport;
            UPilotOutputMaintenance.AdditionalProtectedPaths += () => _profiler?.result.status == "Running"
                ? new[] { _profiler.result.baselineJsonPath } : Array.Empty<string>();
        }
        public UPilotRuntimeDiagnosticsService(UPilotBridge bridge) { _bridge = bridge; }

        public void RegisterCommands()
        {
            _bridge.Router.Register("navmesh.status", HandleNavMeshStatusAsync);
            _bridge.Router.Register("navmesh.sample", HandleNavMeshSampleAsync);
            _bridge.Router.Register("navmesh.triangulationSummary", HandleNavMeshTriangulationAsync);
            _bridge.Router.Register("profiler.capture.start", HandleProfilerStartAsync);
            _bridge.Router.Register("profiler.capture.status", HandleProfilerStatusAsync);
            _bridge.Router.Register("profiler.capture.stop", HandleProfilerStopAsync);
        }

        private async Task HandleNavMeshStatusAsync(string id, string json, CancellationToken token)
        {
            var message = JsonUtility.FromJson<NavMeshStatusMessage>(json);
            await RunOnMainThread(id, "navmesh.status", token, () => BuildNavMeshStatus(message?.payload ?? new NavMeshStatusPayload()));
        }

        private async Task HandleNavMeshTriangulationAsync(string id, string json, CancellationToken token)
        {
            await RunOnMainThread(id, "navmesh.triangulationSummary", token, () => BuildTriangulation());
        }

        private async Task HandleNavMeshSampleAsync(string id, string json, CancellationToken token)
        {
            var message = JsonUtility.FromJson<NavMeshSampleMessage>(json);
            await RunOnMainThread(id, "navmesh.sample", token, () => SampleNavMesh(message?.payload ?? new NavMeshSamplePayload()));
        }

        private async Task HandleProfilerStartAsync(string id, string json, CancellationToken token)
        {
            var message = JsonUtility.FromJson<ProfilerCaptureStartMessage>(json);
            await RunOnMainThread(id, "profiler.capture.start", token, () => StartProfiler(message?.payload ?? new ProfilerCaptureStartPayload()));
        }

        private async Task HandleProfilerStatusAsync(string id, string json, CancellationToken token)
        {
            var message = JsonUtility.FromJson<ProfilerCaptureStatusMessage>(json);
            await RunOnMainThread(id, "profiler.capture.status", token, () => GetProfilerStatus(message?.payload?.captureId));
        }

        private async Task HandleProfilerStopAsync(string id, string json, CancellationToken token)
        {
            var message = JsonUtility.FromJson<ProfilerCaptureStatusMessage>(json);
            await RunOnMainThread(id, "profiler.capture.stop", token, () => StopProfiler(message?.payload?.captureId, "Stopped"));
        }

        private async Task RunOnMainThread<T>(string id, string command, CancellationToken token, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try { tcs.TrySetResult(action()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            try { await _bridge.SendResultAsync(id, command, await tcs.Task, token); }
            catch (Exception ex) { await _bridge.SendErrorAsync(id, "RUNTIME_DIAGNOSTICS_FAILED", ex.Message, token, command, errorDetail: null, exception: ex); }
        }

        private static NavMeshStatusResultPayload BuildNavMeshStatus(NavMeshStatusPayload options)
        {
            var result = new NavMeshStatusResultPayload
            {
                observedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            if (options.includeSurfaces) result.surfaces = FindNavMeshSurfaces();
            if (options.includeAgents) result.agents = SummarizeAgents();
            if (options.includeTriangulation) result.triangulation = BuildTriangulation();
            result.observationSignature = BuildNavMeshSignature(result);
            if (!string.Equals(result.observationSignature, _lastNavMeshSignature, StringComparison.Ordinal))
            {
                _lastNavMeshSignature = result.observationSignature;
                _navMeshObservationVersion++;
            }
            result.observationVersion = _navMeshObservationVersion;
            return result;
        }

        private static List<NavMeshSurfaceInfoPayload> FindNavMeshSurfaces()
        {
            var result = new List<NavMeshSurfaceInfoPayload>();
            var surfaceType = FindType("Unity.AI.Navigation.NavMeshSurface") ?? FindType("UnityEngine.AI.NavMeshSurface");
            if (surfaceType == null) return result;
            foreach (var raw in Resources.FindObjectsOfTypeAll(surfaceType))
            {
                if (!(raw is Component component)) continue;
                var data = GetMemberValue(component, "navMeshData") as NavMeshData;
                var localBounds = data != null ? data.sourceBounds : new Bounds();
                var info = new NavMeshSurfaceInfoPayload
                {
                    gameObjectPath = GetHierarchyPath(component.transform),
                    instanceId = UPilotEntityIds.ToWireId(component),
                    enabled = component is Behaviour behaviour && behaviour.enabled,
                    activeInHierarchy = component.gameObject.activeInHierarchy,
                    componentType = surfaceType.FullName,
                    navMeshDataName = data != null ? data.name : "",
                    agentTypeId = ConvertToInt(GetMemberValue(component, "agentTypeID"), -1),
                    sourceLayerMask = ConvertToInt(GetMemberValue(component, "layerMask"), -1),
                    defaultArea = ConvertToInt(GetMemberValue(component, "defaultArea"), 0),
                    transformPosition = new NavMeshVectorPayload(component.transform.position),
                    transformEulerAngles = new NavMeshVectorPayload(component.transform.eulerAngles),
                    transformLossyScale = new NavMeshVectorPayload(component.transform.lossyScale),
                    sourceBounds = ToBoundsPayload(localBounds),
                    inferredWorldBounds = ToBoundsPayload(TransformBounds(component.transform.localToWorldMatrix, localBounds)),
                    registrationState = "not_registered",
                };
                var instance = GetMemberValue(component, "m_NavMeshDataInstance");
                if (instance != null)
                {
                    info.navMeshDataInstanceId = ConvertToInt(GetMemberValue(instance, "id"), 0);
                    info.navMeshDataInstanceValid = ConvertToBool(GetMemberValue(instance, "valid"));
                    info.registrationState = info.navMeshDataInstanceValid ? "registered_inferred" : "instance_invalid";
                }
                ApplyNavMeshTransformObservation(info, component.transform, data);
                result.Add(info);
            }
            return result.OrderBy(item => item.gameObjectPath, StringComparer.Ordinal).ToList();
        }

        private static void ApplyNavMeshTransformObservation(
            NavMeshSurfaceInfoPayload info,
            Transform transform,
            NavMeshData data)
        {
            string signature = string.Join("|",
                transform.position.ToString("R"),
                transform.rotation.eulerAngles.ToString("R"),
                transform.lossyScale.ToString("R"),
                data != null ? UPilotEntityIds.ToWireId(data).ToString(CultureInfo.InvariantCulture) : "0");
            if (!NavMeshTransformObservations.TryGetValue(info.instanceId, out var observation))
            {
                observation = new NavMeshTransformObservation
                {
                    signature = signature,
                    version = 1,
                    changedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                };
                NavMeshTransformObservations[info.instanceId] = observation;
            }
            else if (!string.Equals(observation.signature, signature, StringComparison.Ordinal))
            {
                observation.signature = signature;
                observation.version++;
                observation.changedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            info.surfaceTransformVersion = observation.version;
            info.transformChangedAt = observation.changedAt;
        }

        private static NavMeshAgentSummaryPayload SummarizeAgents()
        {
            var agents = Resources.FindObjectsOfTypeAll<NavMeshAgent>();
            var result = new NavMeshAgentSummaryPayload { total = agents.Length };
            foreach (var agent in agents)
            {
                if (agent.enabled) result.enabled++;
                if (agent.gameObject.activeInHierarchy) result.active++;
                if (agent.enabled && agent.gameObject.activeInHierarchy && agent.isOnNavMesh) result.onNavMesh++;
                else result.offNavMesh++;
            }
            return result;
        }

        private static NavMeshTriangulationPayload BuildTriangulation()
        {
            var triangulation = NavMesh.CalculateTriangulation();
            var bounds = new Bounds();
            if (triangulation.vertices != null && triangulation.vertices.Length > 0)
            {
                bounds = new Bounds(triangulation.vertices[0], Vector3.zero);
                for (var i = 1; i < triangulation.vertices.Length; i++) bounds.Encapsulate(triangulation.vertices[i]);
            }
            return new NavMeshTriangulationPayload
            {
                vertexCount = triangulation.vertices?.Length ?? 0,
                triangleCount = (triangulation.indices?.Length ?? 0) / 3,
                areaCount = triangulation.areas?.Distinct().Count() ?? 0,
                worldBounds = ToBoundsPayload(bounds),
            };
        }

        private static NavMeshSampleResultPayload SampleNavMesh(NavMeshSamplePayload payload)
        {
            var result = new NavMeshSampleResultPayload
            {
                maxDistance = Mathf.Max(0.001f, payload.maxDistance),
                areaMask = payload.areaMask,
                agentTypeId = payload.agentTypeId,
            };
            var surfaces = FindNavMeshSurfaces();
            var filter = new NavMeshQueryFilter { areaMask = payload.areaMask, agentTypeID = payload.agentTypeId };
            foreach (var point in payload.points ?? new List<NavMeshPointPayload>())
            {
                var requested = new Vector3(point.x, point.y, point.z);
                NavMeshHit hit;
                bool found = payload.agentTypeId >= 0
                    ? NavMesh.SamplePosition(requested, out hit, result.maxDistance, filter)
                    : NavMesh.SamplePosition(requested, out hit, result.maxDistance, payload.areaMask);
                var item = new NavMeshSampleItemPayload
                {
                    requested = new NavMeshVectorPayload(requested),
                    found = found,
                    hitPosition = new NavMeshVectorPayload(found ? hit.position : requested),
                    distance = found ? Vector3.Distance(requested, hit.position) : -1f,
                    mask = found ? hit.mask : 0,
                };
                if (found)
                {
                    NavMeshHit edge;
                    item.edgeFound = payload.agentTypeId >= 0
                        ? NavMesh.FindClosestEdge(hit.position, out edge, filter)
                        : NavMesh.FindClosestEdge(hit.position, out edge, payload.areaMask);
                    if (item.edgeFound)
                    {
                        item.edgePosition = new NavMeshVectorPayload(edge.position);
                        item.edgeDistance = Vector3.Distance(hit.position, edge.position);
                    }
                    var matching = surfaces.FirstOrDefault(surface => Contains(surface.inferredWorldBounds, hit.position));
                    if (matching != null)
                    {
                        item.matchingSurfacePath = matching.gameObjectPath;
                        item.matchingConfidence = "inferred-world-bounds";
                        item.matchingNavMeshDataInstanceId = matching.navMeshDataInstanceId;
                        item.matchingAgentTypeId = matching.agentTypeId;
                        item.registrationMatrixSource = matching.registrationMatrixSource;
                    }
                }
                result.samples.Add(item);
            }
            return result;
        }

        private static ProfilerCaptureResultPayload StartProfiler(ProfilerCaptureStartPayload payload)
        {
            if (_profiler != null && (_profiler.result.status == "Running" || _profiler.reportWriter != null))
                throw new InvalidOperationException("A profiler capture is already running: " + _profiler.result.captureId);
            if (payload.captureMode != "lowOverhead")
                throw new ArgumentException("captureMode must be lowOverhead.");
            if (!string.IsNullOrWhiteSpace(payload.markerNameRegex))
                _ = new System.Text.RegularExpressions.Regex(payload.markerNameRegex,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            long startup = System.Diagnostics.Stopwatch.GetTimestamp();
            var duration = Mathf.Clamp(payload.useConfiguredDuration
                ? UPilotTimingSettings.ProfilerCaptureDefaultDurationSeconds : payload.durationSec, 1f, 3600f);
            bool captureInPlayMode = EditorApplication.isPlaying;
            SynchronizationContext mainThreadContext = SynchronizationContext.Current;
            if (!captureInPlayMode && mainThreadContext == null)
                throw new InvalidOperationException("Low-overhead EditMode capture requires Unity's main-thread SynchronizationContext.");
            var state = new ProfilerCaptureState
            {
                startedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp(),
                startedInPlayMode = captureInPlayMode,
                mainThreadContext = mainThreadContext,
                result = new ProfilerCaptureResultPayload
                {
                    captureMode = payload.captureMode,
                    maxSamples = Mathf.Clamp(payload.maxSamples, 1, 16384),
                    captureId = "profiler_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture),
                    status = "Running",
                    title = string.IsNullOrWhiteSpace(payload.title) ? "runtime-profiler" : payload.title.Trim(),
                    startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    durationSec = duration,
                    elapsedSource = "Stopwatch.GetTimestamp",
                    elapsedFrozen = false,
                    sampleEveryFrames = Mathf.Clamp(payload.sampleEveryFrames, 1, 600),
                    samplingClock = captureInPlayMode
                        ? "UnityFrame" : "ThreadingTimer60HzToEditorUpdate",
                    editModeSampleHzCap = captureInPlayMode ? 0 : 60,
                    jsonPath = ResolveProfilerPath(payload.outputDirectory, payload.title, ".json"),
                    csvPath = ResolveProfilerPath(payload.outputDirectory, payload.title, ".csv"),
                    comparisonPath = ResolveProfilerPath(payload.outputDirectory, payload.title + "_comparison", ".json"),
                    baselineJsonPath = payload.baselineJsonPath ?? "",
                }
            };
            state.result.suppressedCounters.AddRange(new[] { "mainThreadMs", "gcAllocatedBytes", "renderThreadMs",
                "gpuFrameMs", "gcCollectionCount", "managedHeapUsedBytes", "managedHeapReservedBytes", "drawCalls",
                "setPassCalls", "batches", "triangles", "vertices" });
            long discovery = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                AddRequestedMarkerRecorders(state, payload);
                ConfigureTelemetrySampler(state, payload);
            }
            catch
            {
                foreach (var recorder in state.recorders.Values) recorder.Dispose();
                throw;
            }
            state.result.discoveryMs = ElapsedMilliseconds(discovery);
            state.markerKeys = state.recorders.Keys.Where(key => key.StartsWith("marker:", StringComparison.Ordinal)).ToArray();
            state.result.maxSamples = Math.Min(state.result.maxSamples, 262144 / Math.Max(1, state.markerKeys.Length));
            state.buffer = new ProfilerCaptureSamplePayload[state.result.maxSamples];
            state.result.samples = new List<ProfilerCaptureSamplePayload>(state.result.maxSamples);
            for (int index = 0; index < state.buffer.Length; index++)
            {
                var sample = state.buffer[index] = new ProfilerCaptureSamplePayload();
                foreach (string key in state.markerKeys)
                    sample.markers.Add(new ProfilerMarkerValuePayload
                    {
                        name = key.Substring("marker:".Length), unit = state.markerUnits[key],
                    });
            }
            UPilotWindowTelemetry.BeginCapture();
            state.result.allocationMeasurementAvailable = UPilotWindowTelemetry.AllocationMeasurementAvailable;
            state.result.allocationMeasurementSource = UPilotAllocationMeasurement.Source;
            if (!state.result.allocationMeasurementAvailable)
            {
                state.result.unavailableCounters.Add("collectorAllocatedBytes");
                state.result.limitations.Add("The thread allocation counter failed its startup allocation probe; collector/window allocation -1 means unavailable, not zero.");
            }
            state.result.artifacts = new ProfilerArtifactsPayload
            {
                timingReportPath = Path.ChangeExtension(state.result.jsonPath,".md"),
                jsonPath = state.result.jsonPath,
                csvPath = state.result.csvPath,
                comparisonPath = string.IsNullOrWhiteSpace(state.result.baselineJsonPath) ? "" : state.result.comparisonPath,
            };
            state.result.limitations.Add("ProfilerRecorder provides aggregate marker/counter values, not full per-thread Timeline event trees.");
            state.result.limitations.Add("URP pass timing is available only when matching ProfilerRecorder markers are exposed by the active Unity/URP version.");
            state.result.limitations.Add("Window attribution requires explicit UPilotWindowTelemetry scopes; uninstrumented windows remain aggregate-only.");
            state.result.limitations.Add("Collector timings exclude native Recorder instrumentation. No verified before/during/after control has been supplied; this capture is not a comparable baseline.");
                state.result.limitations.Add("Per-sample object inventory is disabled; component count -1 means not sampled.");
                state.result.limitations.Add("Built-in ProfilerRecorder counters are disabled to avoid their fixed observer cost; request explicit markers when those counters are required.");
            if (payload.captureMode == "lowOverhead" && !captureInPlayMode)
                state.result.limitations.Add("EditMode low-overhead sampling uses a 60 Hz clock cap; sampleEveryFrames is applied to that clock.");
            state.result.startupMs = ElapsedMilliseconds(startup);
            state.startedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            _profiler = state;
            EditorApplication.update -= SampleProfiler;
            if (!captureInPlayMode)
            {
                int intervalMs = Math.Max(1, (int)Math.Round(1000d * state.result.sampleEveryFrames /
                    state.result.editModeSampleHzCap));
                state.editModeSampleCallback = _ =>
                {
                    Interlocked.Exchange(ref state.editModeSampleScheduled, 0);
                    if (ReferenceEquals(_profiler, state) && state.result.status == "Running") SampleProfiler();
                };
                state.editModeSampleTimer = new System.Threading.Timer(
                    _ =>
                    {
                        if (Interlocked.Exchange(ref state.editModeSampleScheduled, 1) == 0)
                            state.mainThreadContext.Post(state.editModeSampleCallback, null);
                    }, null, 0, intervalMs);
            }
            else EditorApplication.update += SampleProfiler;
            return CloneProfilerResult(state.result, false);
        }

        private static void AddRecorder(ProfilerCaptureState state, string key, ProfilerCategory category, string marker, List<string> unavailable)
        {
            try
            {
                var recorder = ProfilerRecorder.StartNew(category, marker, 1);
                if (!recorder.Valid) { recorder.Dispose(); unavailable.Add(marker); return; }
                state.recorders[key] = recorder;
                state.result.selectedCounters.Add(key);
            }
            catch { unavailable.Add(marker); }
        }

        private static void AddRequestedMarkerRecorders(ProfilerCaptureState state, ProfilerCaptureStartPayload payload)
        {
            var available = new List<ProfilerRecorderHandle>();
            ProfilerRecorderHandle.GetAvailable(available);
            var descriptions = available
                .Where(handle => handle.Valid)
                .Select(handle => new { handle, description = ProfilerRecorderHandle.GetDescription(handle) })
                .Where(item => !string.IsNullOrWhiteSpace(item.description.Name))
                .ToList();
            var requested = new HashSet<string>(payload.markerNames ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            state.result.markerDiscoverySource = "ProfilerRecorderHandle.GetAvailable";
            if (payload.includeDefaultAiMarkers)
            {
                state.result.requestedMarkerPatterns.Add("NavMesh|Nav Mesh|AI|Animator");
                foreach (var name in descriptions
                    .Select(item => item.description.Name)
                    .Where(name => name.IndexOf("NavMesh", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("Nav Mesh", StringComparison.OrdinalIgnoreCase) >= 0
                        || name.StartsWith("AI", StringComparison.OrdinalIgnoreCase)
                        || name.IndexOf("Animator", StringComparison.OrdinalIgnoreCase) >= 0))
                    requested.Add(name);
            }
            foreach (string name in payload.markerNames ?? Array.Empty<string>())
                state.result.requestedMarkerPatterns.Add(name);
            System.Text.RegularExpressions.Regex regex = null;
            if (!string.IsNullOrWhiteSpace(payload.markerNameRegex))
            {
                state.result.requestedMarkerPatterns.Add("regex:" + payload.markerNameRegex);
                regex = new System.Text.RegularExpressions.Regex(payload.markerNameRegex, System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            }
            int maxMarkers = Mathf.Clamp(payload.maxMarkers, 0, 256);
            foreach (var item in descriptions
                .Where(item => requested.Contains(item.description.Name) || (regex != null && regex.IsMatch(item.description.Name)))
                .GroupBy(item => item.description.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .Take(maxMarkers))
            {
                try
                {
                    // Keep the latest frame; a non-wrapping capacity of one retains the initial sample forever.
                    var recorder = new ProfilerRecorder(item.handle, 1, ProfilerRecorderOptions.StartImmediately
                        | ProfilerRecorderOptions.SumAllSamplesInFrame | ProfilerRecorderOptions.WrapAroundWhenCapacityReached);
                    if (!recorder.Valid) { recorder.Dispose(); state.result.unavailableCounters.Add(item.description.Name); continue; }
                    string key = "marker:" + item.description.Name;
                    state.recorders[key] = recorder;
                    string nativeUnit = item.description.UnitType.ToString();
                    state.markerUnits[key] = IsTimeUnit(nativeUnit) ? "ms" : nativeUnit;
                    state.result.selectedMarkers.Add(item.description.Name);
                }
                catch { state.result.unavailableCounters.Add(item.description.Name); }
            }
            foreach (string name in requested.Where(name => !state.result.selectedMarkers.Contains(name, StringComparer.OrdinalIgnoreCase)))
                state.result.unavailableCounters.Add(name);
        }

        private static void ConfigureTelemetrySampler(ProfilerCaptureState state, ProfilerCaptureStartPayload payload)
        {
            if (string.IsNullOrWhiteSpace(payload.telemetryTypeName) || string.IsNullOrWhiteSpace(payload.telemetryMethodName)) return;
            var type = FindType(payload.telemetryTypeName);
            state.telemetryMethod = type?.GetMethod(payload.telemetryMethodName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (state.telemetryMethod == null)
            {
                state.result.telemetryErrorCount++;
                state.result.lastTelemetryError = "Telemetry sampler must be a compiled static parameterless method: " + payload.telemetryTypeName + "." + payload.telemetryMethodName;
                return;
            }
            state.result.telemetrySampler = payload.telemetryTypeName + "." + payload.telemetryMethodName;
        }

        private static void SampleProfiler()
        {
            var state = _profiler;
            if (state == null || state.result.status != "Running") return;
            using var profile = ProfileProfilerSample.Auto();
            long callbackTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            double elapsed = ElapsedSeconds(state.startedTimestamp, callbackTimestamp);
            if (elapsed >= state.result.durationSec) { StopProfiler(state.result.captureId, "Completed"); return; }
            int sampleFrame;
            if (!state.startedInPlayMode)
            {
                sampleFrame = ++state.editorTick;
            }
            else
            {
                sampleFrame = state.startedInPlayMode ? Time.frameCount : ++state.editorTick;
                if (sampleFrame == state.lastSampledFrame || sampleFrame % state.result.sampleEveryFrames != 0) return;
            }
            state.lastSampledFrame = sampleFrame;
            if (state.result.sampleCount >= state.buffer.Length)
            {
                state.result.droppedSamples++;
                return;
            }
            var allocation = state.result.allocationMeasurementAvailable
                ? UPilotAllocationMeasurement.Begin() : default;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            var sample = state.buffer[state.result.sampleCount];
            try
            {
                sample.frame = sampleFrame;
                sample.elapsedSec = elapsed;
                using (ProfileRecorderRead.Auto())
                {
                    sample.mainThreadMs = ReadTimeMs(state, "mainThreadMs");
                    sample.renderThreadMs = ReadTimeMs(state, "renderThreadMs");
                    sample.gpuFrameMs = ReadTimeMs(state, "gpuFrameMs");
                    sample.gcAllocatedBytes = ReadValue(state, "gcAllocatedBytes");
                    sample.gcCollectionCount = ReadValue(state, "gcCollectionCount");
                    sample.managedHeapUsedBytes = ReadValue(state, "managedHeapUsedBytes");
                    sample.managedHeapReservedBytes = ReadValue(state, "managedHeapReservedBytes");
                    sample.drawCalls = ReadValue(state, "drawCalls");
                    sample.setPassCalls = ReadValue(state, "setPassCalls");
                    sample.batches = ReadValue(state, "batches");
                    sample.triangles = ReadValue(state, "triangles");
                    sample.vertices = ReadValue(state, "vertices");
                }
                sample.navMeshAgents = sample.animators = sample.skinnedMeshRenderers = sample.particleSystems = -1;
                using (ProfileRecorderRead.Auto())
                {
                    for (int index = 0; index < state.markerKeys.Length; index++)
                    {
                        var marker = sample.markers[index];
                        var recorder = state.recorders[state.markerKeys[index]];
                        marker.unavailable = !recorder.Valid;
                        double raw = marker.unavailable ? 0d : recorder.LastValueAsDouble;
                        marker.value = marker.unit == "ms" ? raw / 1000000.0 : raw;
                    }
                }

                if (state.telemetryMethod != null)
                {
                    using var telemetryProfile = ProfileTelemetrySample.Auto();
                    try
                    {
                        object telemetry = state.telemetryMethod.Invoke(null, null);
                        sample.telemetryJson = telemetry is string text ? text : JsonUtility.ToJson(telemetry);
                    }
                    catch (Exception ex)
                    {
                        state.result.telemetryErrorCount++;
                        state.result.lastTelemetryError = ex.InnerException?.Message ?? ex.Message;
                    }
                }
                state.result.samples.Add(sample);
                state.result.sampleCount = state.result.samples.Count;
                state.result.elapsedSec = elapsed;
            }
            finally
            {
                sample.collectorAllocatedBytes = state.result.allocationMeasurementAvailable
                    ? UPilotAllocationMeasurement.End(allocation) : -1;
                sample.collectorMs = ElapsedMilliseconds(started);
            }
            state.result.actualSamplesPerSec = elapsed > 0 ? state.result.sampleCount / elapsed : 0;
        }

        private static ProfilerCaptureResultPayload GetProfilerStatus(string captureId)
        {
            if (_profiler == null) throw new InvalidOperationException("No profiler capture exists in this domain.");
            if (!string.IsNullOrWhiteSpace(captureId) && !string.Equals(captureId, _profiler.result.captureId, StringComparison.Ordinal))
                throw new InvalidOperationException("Profiler capture not found: " + captureId);
            if (_profiler.result.status == "Running")
                _profiler.result.elapsedSec = ElapsedSeconds(_profiler.startedTimestamp);
            return CloneProfilerResult(_profiler.result, false);
        }

        internal static void ResetActive()
        {
            var state = _profiler;
            _profiler = null; // Fence posted samples before disposing owned resources.
            if (state?.reportWriter != null)
            {
                // In-flight IO remains owned/observable until its actual completion; never replay or claim released.
                _profiler = state;
                state.reportAborted = true;
                state.result.status = "aborted";
            }
            EditorApplication.update -= SampleProfiler;
            if (state == null) return;
            state.editModeSampleTimer?.Dispose();
            state.editModeSampleTimer = null;
            foreach (var recorder in state.recorders.Values) recorder.Dispose();
            state.recorders.Clear();
            if (state.result.status != "Running") return;
            state.result.status = "aborted";
            state.result.endedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            state.result.elapsedFrozen = true;
            state.result.windowTelemetry = UPilotWindowTelemetry.EndCapture(out state.result.droppedWindowTelemetry);
            // Do not run telemetry/user callbacks or synchronous report generation during hard reset.
        }

        private static ProfilerCaptureResultPayload StopProfiler(string captureId, string terminalStatus)
        {
            if (_profiler == null) throw new InvalidOperationException("No profiler capture exists in this domain.");
            if (!string.IsNullOrWhiteSpace(captureId) && !string.Equals(captureId, _profiler.result.captureId, StringComparison.Ordinal))
                throw new InvalidOperationException("Profiler capture not found: " + captureId);
            EditorApplication.update -= SampleProfiler;
            var state = _profiler;
            state.editModeSampleTimer?.Dispose();
            state.editModeSampleTimer = null;
            if (state.result.status != "Running") return CloneProfilerResult(state.result, false);
            state.result.status = terminalStatus;
            state.result.endedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            state.result.elapsedSec = ElapsedSeconds(state.startedTimestamp);
            state.result.elapsedFrozen = true;
            foreach (var recorder in state.recorders.Values) recorder.Dispose();
            state.recorders.Clear();
            state.result.windowTelemetry = UPilotWindowTelemetry.EndCapture(out state.result.droppedWindowTelemetry);
            state.result.summaries = BuildProfilerSummaries(state.result.samples, state.result.selectedCounters);
            AddSummary(state.result.summaries, "collectorMs", "ms", state.result.samples.Select(sample => sample.collectorMs));
            if (state.result.allocationMeasurementAvailable)
                AddSummary(state.result.summaries, "collectorAllocatedBytes", "bytes", state.result.samples.Select(sample => (double)sample.collectorAllocatedBytes));
            var collectorCpu = state.result.summaries.FirstOrDefault(item => item.name == "collectorMs");
            var collectorAllocation = state.result.summaries.FirstOrDefault(item => item.name == "collectorAllocatedBytes");
            state.result.observerEffectDetected = (collectorCpu?.p95 ?? 0) >= 1 ||
                (state.result.allocationMeasurementAvailable && (collectorAllocation?.p95 ?? 0) >= 10240);
            state.result.observerEffectVerification = state.result.observerEffectDetected ? "budgetExceeded" : "unverified";
            state.result.topMarkers = BuildMarkerSummaries(state.result.samples).Take(20).ToList();
            state.result.peakFrames = BuildPeakFrames(state.result.samples, state.result.selectedCounters);
            if (state.pluginOwned)
            {
                string projectRoot = UPilotProjectConfig.ProjectRoot;
                var frozen = CloneProfilerResult(state.result, true);
                state.result.status = "Reporting";
                state.result.reportStatus = "pending";
                state.result.reportWorkerPending = true;
                var reportClock = System.Diagnostics.Stopwatch.StartNew();
                var preparation = PluginReportBarrierForTests;
                state.reportWriter = Task.Run(async () => {
                    void Guard()
                    {
                        if (reportClock.Elapsed.TotalSeconds >= 15 || System.Diagnostics.Stopwatch.GetTimestamp() >= state.pluginDeadlineTimestamp)
                            throw new TimeoutException("Plugin profiler original report/parent budget expired.");
                    }
                    if (preparation != null) await preparation().ConfigureAwait(false);
                    Guard(); frozen.comparison = BuildProfilerComparison(frozen);
                    Guard(); WriteProfilerArtifacts(frozen, projectRoot, Guard);
                    Guard();
                    if (!UPilotOutputRetention.Complete(projectRoot, "profiler/" + frozen.captureId, frozen.endedAt,
                        files: new[] { frozen.artifacts.timingReportPath, frozen.jsonPath, frozen.csvPath,
                            frozen.comparison == null ? null : frozen.comparisonPath }.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray()))
                        throw new IOException("Plugin profiler output registration failed.");
                    Guard(); frozen.reportStatus = "verified"; frozen.reportWorkerPending = false;
                    return frozen;
                });
                return CloneProfilerResult(state.result, false);
            }
            state.result.comparison = BuildProfilerComparison(state.result);
            WriteProfilerArtifacts(state.result);
            UPilotOutputMaintenance.Complete("profiler/" + state.result.captureId, state.result.endedAt,
                files: new[] { state.result.artifacts.timingReportPath, state.result.jsonPath, state.result.csvPath, state.result.comparison == null ? null : state.result.comparisonPath }
                    .Where(path => !string.IsNullOrWhiteSpace(path)).ToArray());
            return CloneProfilerResult(state.result, false);
        }

        private static double ElapsedMilliseconds(long started) =>
            (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000d / System.Diagnostics.Stopwatch.Frequency;

        private static double ElapsedSeconds(long started, long ended = 0) =>
            ((ended == 0 ? System.Diagnostics.Stopwatch.GetTimestamp() : ended) - started) /
            (double)System.Diagnostics.Stopwatch.Frequency;

        private static long ReadValue(ProfilerCaptureState state, string key) => state.recorders.TryGetValue(key, out var recorder) && recorder.Valid ? recorder.LastValue : 0;
        private static double ReadTimeMs(ProfilerCaptureState state, string key) => ReadValue(state, key) / 1000000.0;

        private static List<ProfilerMetricSummaryPayload> BuildProfilerSummaries(
            List<ProfilerCaptureSamplePayload> samples, List<string> selectedCounters)
        {
            var result = new List<ProfilerMetricSummaryPayload>();
            if (selectedCounters.Contains("mainThreadMs")) AddSummary(result, "mainThreadMs", "ms", samples.Select(v => v.mainThreadMs));
            if (selectedCounters.Contains("renderThreadMs")) AddSummary(result, "renderThreadMs", "ms", samples.Select(v => v.renderThreadMs));
            if (selectedCounters.Contains("gpuFrameMs")) AddSummary(result, "gpuFrameMs", "ms", samples.Select(v => v.gpuFrameMs));
            if (selectedCounters.Contains("gcAllocatedBytes")) AddSummary(result, "gcAllocatedBytes", "bytes", samples.Select(v => (double)v.gcAllocatedBytes));
            if (selectedCounters.Contains("gcCollectionCount")) AddSummary(result, "gcCollectionCount", "count", samples.Select(v => (double)v.gcCollectionCount));
            if (selectedCounters.Contains("managedHeapUsedBytes")) AddSummary(result, "managedHeapUsedBytes", "bytes", samples.Select(v => (double)v.managedHeapUsedBytes));
            if (selectedCounters.Contains("managedHeapReservedBytes")) AddSummary(result, "managedHeapReservedBytes", "bytes", samples.Select(v => (double)v.managedHeapReservedBytes));
            if (selectedCounters.Contains("drawCalls")) AddSummary(result, "drawCalls", "count", samples.Select(v => (double)v.drawCalls));
            if (selectedCounters.Contains("setPassCalls")) AddSummary(result, "setPassCalls", "count", samples.Select(v => (double)v.setPassCalls));
            if (selectedCounters.Contains("batches")) AddSummary(result, "batches", "count", samples.Select(v => (double)v.batches));
            if (selectedCounters.Contains("triangles")) AddSummary(result, "triangles", "count", samples.Select(v => (double)v.triangles));
            if (selectedCounters.Contains("vertices")) AddSummary(result, "vertices", "count", samples.Select(v => (double)v.vertices));
            AddSummary(result, "navMeshAgents", "count", samples.Where(v => v.navMeshAgents >= 0).Select(v => (double)v.navMeshAgents));
            AddSummary(result, "animators", "count", samples.Where(v => v.animators >= 0).Select(v => (double)v.animators));
            AddSummary(result, "skinnedMeshRenderers", "count", samples.Where(v => v.skinnedMeshRenderers >= 0).Select(v => (double)v.skinnedMeshRenderers));
            AddSummary(result, "particleSystems", "count", samples.Where(v => v.particleSystems >= 0).Select(v => (double)v.particleSystems));
            return result;
        }

        private static IEnumerable<ProfilerMarkerSummaryPayload> BuildMarkerSummaries(List<ProfilerCaptureSamplePayload> samples)
        {
            return samples
                .SelectMany(sample => sample.markers ?? new List<ProfilerMarkerValuePayload>())
                .GroupBy(marker => marker.name, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var ordered = group.Select(marker => marker.value).OrderBy(value => value).ToArray();
                    return new ProfilerMarkerSummaryPayload
                    {
                        name = group.Key,
                        unit = group.Select(marker => marker.unit).FirstOrDefault() ?? "",
                        p50 = Percentile(ordered, .50),
                        p95 = Percentile(ordered, .95),
                        p99 = Percentile(ordered, .99),
                        max = ordered.Length == 0 ? 0 : ordered[ordered.Length - 1],
                        average = ordered.Length == 0 ? 0 : ordered.Average(),
                        sampleCount = ordered.Length,
                    };
                })
                .OrderByDescending(item => item.p95);
        }

        private static List<ProfilerPeakFramePayload> BuildPeakFrames(
            List<ProfilerCaptureSamplePayload> samples, List<string> selectedCounters)
        {
            var result = new List<ProfilerPeakFramePayload>();
            if (selectedCounters.Contains("mainThreadMs")) AddPeak(result, samples, "mainThreadMs", sample => sample.mainThreadMs);
            if (selectedCounters.Contains("renderThreadMs")) AddPeak(result, samples, "renderThreadMs", sample => sample.renderThreadMs);
            if (selectedCounters.Contains("gpuFrameMs")) AddPeak(result, samples, "gpuFrameMs", sample => sample.gpuFrameMs);
            if (selectedCounters.Contains("gcAllocatedBytes")) AddPeak(result, samples, "gcAllocatedBytes", sample => sample.gcAllocatedBytes);
            if (selectedCounters.Contains("drawCalls")) AddPeak(result, samples, "drawCalls", sample => sample.drawCalls);
            return result;
        }

        private static void AddPeak(List<ProfilerPeakFramePayload> target, List<ProfilerCaptureSamplePayload> samples, string metric, Func<ProfilerCaptureSamplePayload, double> selector)
        {
            if (samples == null || samples.Count == 0) return;
            var sample = samples.OrderByDescending(selector).First();
            target.Add(new ProfilerPeakFramePayload { metric = metric, value = selector(sample), frame = sample.frame, elapsedSec = sample.elapsedSec, telemetryJson = sample.telemetryJson });
        }

        private static ProfilerComparisonPayload BuildProfilerComparison(ProfilerCaptureResultPayload current)
        {
            if (string.IsNullOrWhiteSpace(current.baselineJsonPath)) return null;
            if (!current.comparableBaseline || current.observerEffectDetected)
            {
                current.limitations.Add("Baseline comparison withheld: observer effect and matching control conditions have not been verified.");
                return null;
            }
            string path = current.baselineJsonPath;
            if (!Path.IsPathRooted(path)) path = Path.Combine(Path.GetFullPath(Directory.GetCurrentDirectory()), path);
            path = Path.GetFullPath(path);
            if (!File.Exists(path))
            {
                current.lastTelemetryError = "Baseline profiler JSON not found: " + path;
                return null;
            }
            try
            {
                var baseline = JsonUtility.FromJson<ProfilerCaptureResultPayload>(File.ReadAllText(path));
                var comparison = new ProfilerComparisonPayload { baselinePath = path, baselineCaptureId = baseline?.captureId ?? "", currentCaptureId = current.captureId };
                foreach (var summary in current.summaries)
                {
                    var before = baseline?.summaries?.FirstOrDefault(item => string.Equals(item.name, summary.name, StringComparison.OrdinalIgnoreCase));
                    if (before == null) continue;
                    comparison.metrics.Add(new ProfilerComparisonItemPayload
                    {
                        name = summary.name,
                        unit = summary.unit,
                        baselineP95 = before.p95,
                        currentP95 = summary.p95,
                        p95Delta = summary.p95 - before.p95,
                        p95DeltaPercent = Math.Abs(before.p95) < .000001 ? 0 : (summary.p95 - before.p95) / before.p95 * 100d,
                        baselineMax = before.max,
                        currentMax = summary.max,
                        maxDelta = summary.max - before.max,
                    });
                }
                return comparison;
            }
            catch (Exception ex)
            {
                current.lastTelemetryError = "Baseline comparison failed: " + ex.Message;
                return null;
            }
        }

        private static void AddSummary(List<ProfilerMetricSummaryPayload> target, string name, string unit, IEnumerable<double> values)
        {
            var ordered = values.OrderBy(v => v).ToArray();
            if (ordered.Length == 0) return;
            target.Add(new ProfilerMetricSummaryPayload { name = name, unit = unit, p50 = Percentile(ordered, .50), p95 = Percentile(ordered, .95), p99 = Percentile(ordered, .99), max = ordered[ordered.Length - 1], average = ordered.Average() });
        }

        private static double Percentile(double[] ordered, double percentile)
        {
            if (ordered.Length == 1) return ordered[0];
            var position = (ordered.Length - 1) * percentile;
            var lower = (int)Math.Floor(position);
            var upper = (int)Math.Ceiling(position);
            if (lower == upper) return ordered[lower];
            return ordered[lower] + (ordered[upper] - ordered[lower]) * (position - lower);
        }

        private static void ObservePluginProfilerReport()
        {
            var state = _profiler;
            if (state?.reportWriter == null || !state.reportWriter.IsCompleted) return;
            try
            {
                var result = state.reportWriter.GetAwaiter().GetResult(); // proven complete; never blocks Editor
                if (!state.reportAborted) state.result = result;
                else state.result.reportStatus = "completedAfterAbort";
            }
            catch (Exception error)
            {
                Logger.LogException(new IOException("[UPilot] Plugin profiler report failed; capture=" + state.result.captureId, error));
                state.result.reportStatus = "failed"; state.result.ok = false;
                if (!state.reportAborted) state.result.status = "Failed";
            }
            finally { state.reportWriter = null; state.result.reportWorkerPending = false; }
        }

        private static void WriteProfilerArtifacts(ProfilerCaptureResultPayload result, string projectRoot = null, Action guard = null)
        {
            guard?.Invoke();
            Directory.CreateDirectory(Path.GetDirectoryName(result.jsonPath) ?? UPilotOutputPaths.Resolve(UPilotOutputPaths.Profiler, projectRoot ?? UPilotProjectConfig.ProjectRoot));
            var tables = new TimingTables();
            var timing = new TimingPopulation(result.captureId,"ms/采样",0,result.droppedSamples>0?"Truncated":"Observed");
            foreach (var s in result.samples) {
                guard?.Invoke();
                timing.Add("collectorMs",0,s.collectorMs);
                if(result.selectedCounters.Contains("mainThreadMs") && s.mainThreadMs>=0) timing.Add("mainThreadMs",0,s.mainThreadMs);
                if(result.selectedCounters.Contains("renderThreadMs") && s.renderThreadMs>=0) timing.Add("renderThreadMs",0,s.renderThreadMs);
                if(result.selectedCounters.Contains("gpuFrameMs") && s.gpuFrameMs>=0) timing.Add("gpuFrameMs",0,s.gpuFrameMs);
                foreach(var m in s.markers.Where(m=>m.unit=="ms" && !m.unavailable && m.value>=0)) timing.Add("marker/"+m.name,0,m.value);
            }
            var windows = new TimingPopulation(result.captureId+" / window telemetry","ms/窗口采样",0,result.droppedWindowTelemetry>0?"Truncated":"Observed");
            foreach(var w in result.windowTelemetry) windows.Add(w.instanceId+" / OnGUI",0,w.onGuiMs);
            string report = tables.Render(timing) + (result.windowTelemetry.Count==0?"":tables.Render(windows));
            string reportPath = Path.ChangeExtension(result.jsonPath,".md");
            WriteProfilerText(reportPath, report, guard);
            guard?.Invoke();
            result.artifacts.timingReportPath = reportPath;
            long serializeStart = System.Diagnostics.Stopwatch.GetTimestamp();
            JsonUtility.ToJson(result, true);
            result.serializationMs = ElapsedMilliseconds(serializeStart);
            WriteProfilerText(result.jsonPath, JsonUtility.ToJson(result, true), guard);
            guard?.Invoke();
            if (result.comparison != null)
                WriteProfilerText(result.comparisonPath, JsonUtility.ToJson(result.comparison, true), guard);
            using (var writer = new StringWriter(CultureInfo.InvariantCulture))
            {
                writer.WriteLine("frame,elapsedSec,mainThreadMs,renderThreadMs,gpuFrameMs,gcAllocatedBytes,gcCollectionCount,managedHeapUsedBytes,managedHeapReservedBytes,drawCalls,setPassCalls,batches,triangles,vertices,navMeshAgents,animators,skinnedMeshRenderers,particleSystems,telemetryJson");
                foreach (var s in result.samples)
                {
                    guard?.Invoke();
                    writer.WriteLine(string.Join(",", s.frame, F(s.elapsedSec), F(s.mainThreadMs), F(s.renderThreadMs), F(s.gpuFrameMs), s.gcAllocatedBytes, s.gcCollectionCount, s.managedHeapUsedBytes, s.managedHeapReservedBytes, s.drawCalls, s.setPassCalls, s.batches, s.triangles, s.vertices, s.navMeshAgents, s.animators, s.skinnedMeshRenderers, s.particleSystems, Csv(s.telemetryJson)));
                }
                WriteProfilerText(result.csvPath, writer.ToString(), guard);
            }
        }

        private static void WriteProfilerText(string path, string text, Action guard)
        {
            UPilotOutputRetention.RequireSafePath(path);
            if (guard == null) { File.WriteAllText(path, text); return; }
            guard();
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var expected = System.Text.Encoding.UTF8.GetBytes(text);
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(expected, 0, expected.Length); stream.Flush(true); }
                guard();
                if (!File.ReadAllBytes(temporary).SequenceEqual(expected)) throw new IOException("Profiler report readback mismatch.");
                guard(); File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static string ResolveProfilerPath(string directory, string title, string extension)
        {
            var projectRoot = UPilotProjectConfig.ProjectRoot;
            var root = string.IsNullOrWhiteSpace(directory) ? UPilotOutputPaths.Resolve(UPilotOutputPaths.Profiler, UPilotProjectConfig.ProjectRoot) : directory;
            if (!Path.IsPathRooted(root)) root = Path.Combine(projectRoot, root);
            root = Path.GetFullPath(root);
            var projectPrefix = projectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!string.Equals(root, projectRoot, StringComparison.OrdinalIgnoreCase)
                && !root.StartsWith(projectPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Profiler outputDirectory must stay under the Unity project.");
            var safeTitle = string.Concat((string.IsNullOrWhiteSpace(title) ? "runtime-profiler" : title).Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
            return Path.Combine(root, DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" + safeTitle + extension);
        }

        private static ProfilerCaptureResultPayload CloneProfilerResult(ProfilerCaptureResultPayload value, bool includeSamples)
        {
            var json = JsonUtility.ToJson(includeSamples ? value : value.WithoutSamples());
            var clone = JsonUtility.FromJson<ProfilerCaptureResultPayload>(json);
            if (!includeSamples) clone.samples = new List<ProfilerCaptureSamplePayload>();
            return clone;
        }

        private static string F(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
        private static string Csv(string value) => string.IsNullOrEmpty(value) ? "" : "\"" + value.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";
        private static bool IsTimeUnit(string unit) => unit.IndexOf("Nanosecond", StringComparison.OrdinalIgnoreCase) >= 0 || unit.IndexOf("Time", StringComparison.OrdinalIgnoreCase) >= 0;
        private static Type FindType(string fullName) => AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType(fullName, false)).FirstOrDefault(type => type != null);
        private static object GetMemberValue(object instance, string name)
        {
            if (instance == null) return null;
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var type = instance.GetType();
            var property = type.GetProperty(name, flags);
            if (property != null && property.GetIndexParameters().Length == 0) return property.GetValue(instance, null);
            return type.GetField(name, flags)?.GetValue(instance);
        }
        private static int ConvertToInt(object value, int fallback) { try { return value == null ? fallback : Convert.ToInt32(value, CultureInfo.InvariantCulture); } catch { return fallback; } }
        private static bool ConvertToBool(object value) { try { return value != null && Convert.ToBoolean(value, CultureInfo.InvariantCulture); } catch { return false; } }
        private static NavMeshBoundsPayload ToBoundsPayload(Bounds bounds) => new NavMeshBoundsPayload { center = new NavMeshVectorPayload(bounds.center), size = new NavMeshVectorPayload(bounds.size) };
        private static Bounds TransformBounds(Matrix4x4 matrix, Bounds local)
        {
            var center = matrix.MultiplyPoint3x4(local.center);
            var extents = local.extents;
            var axisX = matrix.MultiplyVector(new Vector3(extents.x, 0, 0));
            var axisY = matrix.MultiplyVector(new Vector3(0, extents.y, 0));
            var axisZ = matrix.MultiplyVector(new Vector3(0, 0, extents.z));
            var worldExtents = new Vector3(Mathf.Abs(axisX.x) + Mathf.Abs(axisY.x) + Mathf.Abs(axisZ.x), Mathf.Abs(axisX.y) + Mathf.Abs(axisY.y) + Mathf.Abs(axisZ.y), Mathf.Abs(axisX.z) + Mathf.Abs(axisY.z) + Mathf.Abs(axisZ.z));
            return new Bounds(center, worldExtents * 2f);
        }
        private static bool Contains(NavMeshBoundsPayload bounds, Vector3 point)
        {
            if (bounds?.center == null || bounds.size == null) return false;
            return new Bounds(new Vector3(bounds.center.x, bounds.center.y, bounds.center.z), new Vector3(bounds.size.x, bounds.size.y, bounds.size.z)).Contains(point);
        }
        private static string GetHierarchyPath(Transform transform)
        {
            var parts = new Stack<string>();
            while (transform != null) { parts.Push(transform.name); transform = transform.parent; }
            return string.Join("/", parts);
        }
        private static string BuildNavMeshSignature(NavMeshStatusResultPayload result)
        {
            var surfaceSignature = string.Join("|", result.surfaces.Select(s => s.instanceId + ":" + s.navMeshDataInstanceId + ":" + s.navMeshDataInstanceValid + ":" + s.transformPosition.x + "," + s.transformPosition.y + "," + s.transformPosition.z));
            var triangulation = result.triangulation;
            return surfaceSignature + "#" + (triangulation?.vertexCount ?? 0) + ":" + (triangulation?.triangleCount ?? 0);
        }
    }
}
