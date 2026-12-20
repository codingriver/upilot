// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Rendering
{
    /// <summary>One bounded diagnostic owner. Never owns UPilot service state or a profiler recorder.</summary>
    [InitializeOnLoad]
    public static class RenderingDiagnosticService
    {
        private sealed class Run
        {
            internal RenderingSnapshot data;
            internal string fingerprint;
            internal readonly Stopwatch clock = new();
            internal readonly List<Renderer> renderers = new();
            internal readonly List<Mesh> meshes = new();
            internal readonly List<string> assets = new();
            internal readonly HashSet<string> meshKeys = new(StringComparer.Ordinal);
            internal readonly List<(Scene value, int handle, string path)> scenes = new();
            internal readonly Dictionary<string, string> groups = new(StringComparer.Ordinal);
            internal readonly List<RenderingSampleStatus> associatedSamples = new();
            internal int cursor, hierarchyRevision, assetRevision, tickCount;
            internal bool startedPlaying;
            internal Camera camera;
            internal bool cameraRequested;
            internal string cameraKey;
            internal Action ownerGuard;
            internal Action releaseGuard;
            internal PackageOperationFailures failures;
            internal bool prefabReleaseDispatched;
            internal bool prefabLoadDispatched;
            internal double cleanupDeadline;
            internal GameObject prefab;
            internal string prefabAssetGuid, prefabAssetPath;
            internal Renderer[] prefabRenderers;
            internal int prefabCursor;
            internal Stack<Transform> prefabTransforms;
        }
        private static readonly Dictionary<string, Run> Runs = new(StringComparer.Ordinal);
        private static readonly Queue<string> History = new();
        private static readonly int MainThread = Thread.CurrentThread.ManagedThreadId;
        private static Run _active;
        private static bool _enabled;
        private static int _hierarchyRevision, _assetRevision;
        private const string ActivePrefabKey = "UPilot.Rendering.Prefab.Active.v1";
        private static readonly RenderingOwnershipReceipt RecoveredPrefab;
        public static Func<RenderingAuthorization, string> AdmissionFailure;
        public static Func<RenderingAuthorization, Action> CaptureOwner;
        public static Func<RenderingAuthorization, Action> CaptureRelease;
        public static Func<RenderingAuthorization, long> RemainingOwnerMilliseconds;
        public static int ClampOwnerBudget(RenderingAuthorization authorization, int seconds, int minimum)
        {
            if (authorization == null) return seconds;
            if (RemainingOwnerMilliseconds == null) throw new InvalidOperationException("Original Flow budget authority unavailable.");
            int frozen = (int)Math.Min(seconds, RemainingOwnerMilliseconds(authorization) / 1000);
            if (frozen < minimum) throw new InvalidOperationException("Original Flow remaining budget is below the operation minimum.");
            return frozen;
        }
        public static event Action<RenderingSnapshot> Completed;

        static RenderingDiagnosticService()
        {
            string retained = SessionState.GetString(ActivePrefabKey, "");
            if (retained != "") RecoveredPrefab = JsonUtility.FromJson<RenderingOwnershipReceipt>(retained);
            EditorApplication.update += Tick;
            EditorApplication.hierarchyChanged += () => _hierarchyRevision++;
            EditorApplication.projectChanged += () => _assetRevision++;
            CompilationPipeline.compilationStarted += _ => Interrupt("compilation_started");
            AssemblyReloadEvents.beforeAssemblyReload += () => Interrupt("domain_reload");
            EditorApplication.quitting += () => Interrupt("editor_quit");
            EditorApplication.playModeStateChanged += _ => { Interrupt("mode_changed"); RenderingOverlayService.StopAll("mode_changed"); };
        }
        public static void RequireMainThread()
        { if (Thread.CurrentThread.ManagedThreadId != MainThread) throw new InvalidOperationException("RENDERING_MAIN_THREAD_REQUIRED"); }
        public static void SetEnabled(bool enabled)
        {
            RequireMainThread(); _enabled = enabled;
            if (!enabled) { Interrupt("plugin_disabled"); RenderingOverlayService.StopAll("plugin_disabled"); RenderingSampleService.CancelActive("plugin_disabled"); }
        }
        public static RenderingObservation Observe()
        {
            RequireMainThread();
            bool overlay = RenderingOverlayService.HasActive, sample = RenderingSampleService.HasActive;
            return new RenderingObservation { enabled = _enabled, hasActiveWork = _active != null || overlay || sample || RecoveredPrefab != null,
                holdsUnityResources = _active?.prefab != null || overlay || sample || RecoveredPrefab != null,
                cleanupPending = _active?.data.status.cleanup == "unverified" || RenderingSampleService.CleanupUnverified || RecoveredPrefab != null,
                ownerId = _active?.data.request.requestId ?? RenderingSampleService.ActiveId ?? RenderingOverlayService.ActiveId ?? RecoveredPrefab?.requestId ?? "",
                status = _active?.data.status.status ?? (sample ? "sample" : overlay ? "overlay" : "idle") };
        }
        public static void RequireAvailable(RenderingAuthorization authorization = null, bool editOnly = false)
        {
            RequireMainThread();
            if (!_enabled) throw new InvalidOperationException("RENDERING_PLUGIN_DISABLED");
            if (_active != null || RenderingSampleService.HasActive || RenderingOverlayService.HasActive || RecoveredPrefab != null) throw new InvalidOperationException("RENDERING_BUSY");
            RequireStableMode(editOnly);
            string refusal = AdmissionFailure?.Invoke(authorization);
            if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
        }
        public static void RequireStableMode(bool editOnly)
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlaying != EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("RENDERING_STABLE_EDITOR_REQUIRED");
            if (editOnly && EditorApplication.isPlaying) throw new InvalidOperationException("RENDERING_EDIT_MODE_REQUIRED");
        }
        public static string RequireId(string id)
        { if (!Guid.TryParseExact(id, "D", out _)) throw new ArgumentException("requestId must be a UUID in D format."); return id; }
        public static string Fingerprint(object value)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(JsonUtility.ToJson(value)))).Replace("-", "").ToLowerInvariant();
        }
        public static RenderingStatus Start(RenderingScanRequest request) => Start(request, null);
        public static RenderingStatus Start(RenderingScanRequest request, PackageOperationFailures failures)
        {
            RequireMainThread();
            if (request == null) throw new ArgumentNullException(nameof(request));
            RequireId(request.requestId);
            string fingerprint = Fingerprint(request);
            if (Runs.TryGetValue(request.requestId, out var prior))
            {
                if (prior.fingerprint != fingerprint) throw new InvalidOperationException("RENDERING_REQUEST_CONFLICT");
                return Status(request.requestId);
            }
            Validate(request);
            RequireAvailable(request.authorization, request.scope == "AssetFolder");
            var frozen = Clone(request);
            var ownerGuard = CaptureOwner?.Invoke(request.authorization);
            var run = new Run { fingerprint = fingerprint, hierarchyRevision = _hierarchyRevision, assetRevision = _assetRevision, startedPlaying = EditorApplication.isPlaying };
            run.ownerGuard = ownerGuard;
            run.failures = failures;
            run.releaseGuard = CaptureRelease?.Invoke(request.authorization);
            var provider = RenderingFacts.PipelineProvider;
            var pipeline = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
            bool supported = provider != null && provider.Supports(pipeline);
            run.data = new RenderingSnapshot {
                snapshotId = Guid.NewGuid().ToString("D"), request = frozen, projectPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..")),
                unityVersion = Application.unityVersion, pipeline = RenderingFacts.Pipeline, platform = EditorUserBuildSettings.activeBuildTarget.ToString(),
                providerId = supported ? provider.Id : "public-api", providerVersion = supported ? provider.Version : "1", domainId = RenderingFacts.DomainId,
                rulesVersion = RenderingRules.Version, supportsInstancing = SystemInfo.supportsInstancing,
                status = new RenderingStatus { requestId = frozen.requestId, status = "running", timeoutSeconds = frozen.timeoutSeconds } };
            long acceptedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            run.data.status.ownership = new RenderingOwnershipReceipt { requestId = frozen.requestId, kind = "scan", domainId = RenderingFacts.DomainId, serverLifecycleId = frozen.serverLifecycleId,
                projectPath = run.data.projectPath, acceptedUtcMs = acceptedUtc, deadlineUtcMs = acceptedUtc + frozen.timeoutSeconds * 1000L, timeoutSeconds = frozen.timeoutSeconds,
                parentRunId = frozen.authorization?.parentRunId, caseActivation = frozen.authorization?.caseActivation, occurrenceId = frozen.authorization?.occurrenceId,
                originalParentDeadlineUtcMs = frozen.authorization?.originalDeadlineUtcMs ?? 0, target = frozen.scope + ":" + frozen.folder + ":" + frozen.rootGlobalObjectId + ":" + frozen.rootWireId };
            ReadBatchingConfiguration(run.data);
            run.data.limitations.Add("Configuration candidates are not measured draw calls. Occlusion, LOD/pass participation and per-object GPU cost are unknown.");
            run.data.limitations.Add("Metadata only: no vertex arrays, material instances, BakeMesh, Renderer.enabled changes or project-setting writes.");
            if (supported) run.data.limitations.AddRange(provider.Limitations);
            run.cameraRequested = !string.IsNullOrEmpty(frozen.cameraGlobalObjectId) || !string.IsNullOrEmpty(frozen.cameraWireId);
            if (run.cameraRequested)
            {
                Object cameraObject = RenderingFacts.Resolve(frozen.cameraGlobalObjectId, frozen.cameraWireId, frozen.domainId);
                run.camera = cameraObject as Camera ?? (cameraObject as GameObject)?.GetComponent<Camera>();
                if (run.camera == null) throw new ArgumentException("Camera identity is stale or does not resolve to a Camera.");
                run.cameraKey = RenderingFacts.Identity(run.camera).key;
                run.data.status.ownership.cameraKey = run.cameraKey;
            }
            // Owner is committed before scope preparation. Any preparation failure finalizes this original task.
            _active = run; Runs.Add(frozen.requestId, run); History.Enqueue(frozen.requestId); run.clock.Start();
            try { FreezeCandidates(run); }
            catch (Exception error) { Fail(run, error); }
            EvictHistory();
            return Status(frozen.requestId);
        }
        private static void Validate(RenderingScanRequest request)
        {
            if (request.schemaVersion != 1) throw new ArgumentException("Unsupported schemaVersion.");
            if (!new[] { "CurrentScene", "LoadedScenes", "SelectedRoot", "AssetFolder" }.Contains(request.scope)) throw new ArgumentException("Unsupported scope.");
            if (request.timeoutSeconds < 30 || request.timeoutSeconds > 600 || request.maxCandidates < 1 || request.maxCandidates > 10000 || request.maxFindings < 1 || request.maxFindings > 50000)
                throw new ArgumentOutOfRangeException(nameof(request), "Budget or result limits outside supported bounds.");
            if (request.scope == "AssetFolder" && (string.IsNullOrEmpty(request.folder) || !(request.folder == "Assets" || request.folder.StartsWith("Assets/", StringComparison.Ordinal)) || request.folder.Contains("..") || !AssetDatabase.IsValidFolder(request.folder)))
                throw new ArgumentException("AssetFolder scope requires an existing project Assets folder.");
        }
        private static void FreezeCandidates(Run run)
        {
            var request = run.data.request;
            if (request.scope == "AssetFolder")
            {
                // AssetDatabase's native index query is not preemptible; its observed preparation cost is included in the original deadline.
                var guids = AssetDatabase.FindAssets("t:Mesh t:Prefab", new[] { request.folder });
                foreach (var guid in guids.OrderBy(x => x, StringComparer.Ordinal))
                {
                    if (run.assets.Count == request.maxCandidates) { Gap(run, "candidate_limit"); break; }
                    run.assets.Add(AssetDatabase.GUIDToAssetPath(guid));
                }
                run.data.status.candidates = run.assets.Count;
                return;
            }
            var roots = new List<GameObject>();
            if (request.scope == "SelectedRoot")
            {
                var value = RenderingFacts.Resolve(request.rootGlobalObjectId, request.rootWireId, request.domainId);
                var root = value as GameObject ?? (value as Component)?.gameObject;
                if (root == null || !root.scene.IsValid() || !root.scene.isLoaded) throw new ArgumentException("Root identity is stale or not in a loaded scene.");
                roots.Add(root); run.scenes.Add((root.scene, root.scene.handle, root.scene.path));
            }
            else
            {
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var scene = SceneManager.GetSceneAt(i);
                    if (!scene.IsValid() || !scene.isLoaded || request.scope == "CurrentScene" && scene != SceneManager.GetActiveScene()) continue;
                    run.scenes.Add((scene, scene.handle, scene.path)); roots.AddRange(scene.GetRootGameObjects());
                }
            }
            // Freeze membership in this acceptance turn, bounded by visited transforms as well as renderers.
            var stack = new Stack<Transform>(roots.Select(x => x.transform));
            int visited = 0;
            while (stack.Count > 0)
            {
                if (visited++ >= request.maxCandidates || run.clock.Elapsed.TotalSeconds >= request.timeoutSeconds - 25) { Gap(run, "scope_preparation_limit"); break; }
                var current = stack.Pop();
                foreach (var renderer in current.GetComponents<Renderer>())
                {
                    if (run.renderers.Count == request.maxCandidates) { Gap(run, "candidate_limit"); break; }
                    if ((request.includeInactive || renderer.gameObject.activeInHierarchy) && (request.includeDisabled || renderer.enabled)) run.renderers.Add(renderer);
                }
                for (int i = current.childCount - 1; i >= 0; i--) stack.Push(current.GetChild(i));
            }
            run.data.status.candidates = run.renderers.Count;
        }
        private static void Tick()
        {
            var run = _active;
            if (run == null || run.data.status.terminal) return;
            run.tickCount++;
            try
            {
                RequireStableMode(run.data.request.scope == "AssetFolder");
                run.ownerGuard?.Invoke();
                if (run.clock.Elapsed.TotalSeconds >= run.data.request.timeoutSeconds - 25) { End(run, "timedOut", "scan_deadline"); return; }
                if (_assetRevision != run.assetRevision || run.data.request.scope != "AssetFolder" && _hierarchyRevision != run.hierarchyRevision) { End(run, "interrupted", "source_changed"); return; }
                foreach (var scene in run.scenes)
                {
                    var current = scene.value;
                    if (!current.IsValid() || !current.isLoaded || current.path != scene.path) { End(run, "interrupted", "scene_changed"); return; }
                }
                if (run.cameraRequested && (run.camera == null || RenderingFacts.Identity(run.camera).key != run.cameraKey)) { End(run, "interrupted", "camera_changed"); return; }
                var slice = Stopwatch.StartNew();
                for (int i = 0; i < 100 && slice.Elapsed.TotalMilliseconds < 4; i++)
                {
                    if (run.data.findings.Count >= run.data.request.maxFindings) { Gap(run, "finding_limit"); End(run, "completed", "finding_limit"); break; }
                    if (run.data.request.scope == "AssetFolder")
                    {
                        if (!NextAsset(run)) { End(run, "completed", ""); break; }
                    }
                    else
                    {
                        if (run.cursor >= run.renderers.Count) { End(run, "completed", ""); break; }
                        var renderer = run.renderers[run.cursor++];
                        if (renderer == null) Gap(run, "object_destroyed"); else Collect(run, renderer);
                        run.data.status.processed++;
                    }
                }
            }
            catch (Exception error) { Fail(run, error); }
        }
        private static bool NextAsset(Run run)
        {
            if (run.prefab != null)
            {
                if (run.prefabTransforms.Count > 0)
                {
                    if (run.prefabCursor++ >= run.data.request.maxCandidates || run.data.renderers.Count >= run.data.request.maxCandidates) { Gap(run, "prefab_traversal_limit"); ReleasePrefab(run); run.cursor = run.assets.Count; return false; }
                    var current = run.prefabTransforms.Pop();
                    if (run.data.request.includeInactive || current.gameObject.activeInHierarchy)
                        foreach (var renderer in current.GetComponents<Renderer>()) { if (run.data.renderers.Count >= run.data.request.maxCandidates) { Gap(run, "renderer_limit"); break; } Collect(run, renderer); }
                    for (int child = current.childCount - 1; child >= 0; child--) run.prefabTransforms.Push(current.GetChild(child));
                    return true;
                }
                ReleasePrefab(run); run.data.status.processed++; return true;
            }
            if (run.cursor >= run.assets.Count) return false;
            string path = run.assets[run.cursor++];
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (asset is GameObject && path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                run.prefabLoadDispatched = true; run.data.status.ownership.target = path; run.data.status.ownership.resourceState = "prefab_load_dispatched";
                SessionState.SetString(ActivePrefabKey, JsonUtility.ToJson(run.data.status.ownership));
                run.prefab = PrefabUtility.LoadPrefabContents(path);
                run.prefabAssetPath = path; run.prefabAssetGuid = AssetDatabase.AssetPathToGUID(path);
                run.data.status.ownership.rootKey = RenderingFacts.Identity(run.prefab).key; run.data.status.ownership.sceneHandle = run.prefab.scene.handle; run.data.status.ownership.resourceState = "prefab_loaded";
                SessionState.SetString(ActivePrefabKey, JsonUtility.ToJson(run.data.status.ownership));
                run.prefabReleaseDispatched = false;
                run.prefabTransforms = new Stack<Transform>(); run.prefabTransforms.Push(run.prefab.transform);
                run.prefabCursor = 0;
                run.data.limitations.Add("Prefab Bounds are evaluated in isolated prefab coordinates, not an instantiated scene placement: " + path);
            }
            else
            {
                foreach (var mesh in AssetDatabase.LoadAllAssetsAtPath(path).OfType<Mesh>()) AddMesh(run, mesh);
                run.data.status.processed++;
            }
            return true;
        }
        private static void Collect(Run run, Renderer renderer)
        {
            if (renderer == null || !run.data.request.includeDisabled && !renderer.enabled) return;
            var camera = run.prefab == null ? RenderingFacts.ReadCamera(run.camera) : null;
            var fact = RenderingFacts.ReadRenderer(renderer, camera);
            if (run.prefab != null)
            {
                var source = PrefabUtility.GetCorrespondingObjectFromSource(renderer);
                var indices = new Stack<int>();
                for (var current = renderer.transform; current != run.prefab.transform; current = current.parent)
                    indices.Push(current.GetSiblingIndex());
                string occurrence = "root" + string.Concat(indices.Select(x => "/" + x.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    + "/renderer:" + Array.IndexOf(renderer.GetComponents<Renderer>(), renderer).ToString(System.Globalization.CultureInfo.InvariantCulture);
                fact.identity = new RenderingObjectIdentity {
                    key = "prefab-occurrence:" + run.prefabAssetGuid + ":" + occurrence,
                    name = fact.identity.name, path = fact.identity.path, domainId = RenderingFacts.DomainId,
                    prefabAssetGuid = run.prefabAssetGuid, prefabAssetPath = run.prefabAssetPath, prefabOccurrencePath = occurrence,
                    sourceObjectKey = source == null ? "" : RenderingFacts.Identity(source).key
                };
            }
            var provider = RenderingFacts.PipelineProvider;
            if (provider != null && provider.Supports(UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline)) fact.providerFacts = provider.Read(run.camera, renderer);
            string groupKey = RenderingRules.InstancingCandidateKey(fact);
            if (!string.IsNullOrEmpty(groupKey))
            {
                if (!run.groups.TryGetValue(groupKey, out var id)) { id = "candidate-" + (run.groups.Count + 1); run.groups.Add(groupKey, id); }
                fact.candidateGroup = id;
            }
            run.data.renderers.Add(fact); AddMesh(run, RenderingFacts.SharedMesh(renderer));
            string shared = RenderingRules.SharedStateCandidateKey(fact);
            if (shared != "")
            {
                string id = Fingerprint(new RenderingQuery { text = shared });
                if (run.data.staticBatchingEnabled && (fact.staticFlags & (int)StaticEditorFlags.BatchingStatic) != 0) fact.staticCandidateGroup = "static-config-" + id;
                if (run.data.dynamicBatchingEnabled && RenderingRules.HasDynamicThreshold(run.data.pipeline, run.data.unityVersion) && fact.meshVertexCount <= 300) fact.dynamicCandidateGroup = "dynamic-config-" + id;
            }
            foreach (var finding in RenderingRules.Evaluate(fact, run.data.pipeline, run.data.supportsInstancing, run.data.unityVersion, run.data.staticBatchingEnabled, run.data.dynamicBatchingEnabled, run.data.batchingConfigurationKnown))
            {
                if (run.data.findings.Count >= run.data.request.maxFindings) { Gap(run, "finding_limit"); break; }
                run.data.findings.Add(finding);
            }
        }
        private static void AddMesh(Run run, Mesh mesh)
        {
            if (mesh == null) return;
            if (run.meshKeys.Count >= run.data.request.maxCandidates) { Gap(run, "mesh_limit"); return; }
            if (run.meshKeys.Add(RenderingFacts.Identity(mesh).key)) run.data.meshes.Add(RenderingFacts.ReadMesh(mesh));
        }
        private static void ReadBatchingConfiguration(RenderingSnapshot snapshot)
        {
            // This is a read-only, explicitly probed serialized contract; missing/changed layouts remain unknown.
            var settings = Resources.FindObjectsOfTypeAll<PlayerSettings>().FirstOrDefault();
            if (settings == null) { snapshot.limitations.Add("Build-target batching configuration unavailable; eligibility is unknown."); return; }
            using var serialized = new SerializedObject(settings);
            var entries = serialized.FindProperty("m_BuildTargetBatching");
            string platform = BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget).ToString();
            if (platform == "iOS") platform = "iPhone";
            if (entries != null && entries.isArray) for (int i = 0; i < entries.arraySize; i++)
            {
                var entry = entries.GetArrayElementAtIndex(i); var target = entry.FindPropertyRelative("m_BuildTarget");
                var staticValue = entry.FindPropertyRelative("m_StaticBatching"); var dynamicValue = entry.FindPropertyRelative("m_DynamicBatching");
                if (target?.propertyType != SerializedPropertyType.String || target.stringValue != platform || staticValue == null || dynamicValue == null) continue;
                if (staticValue.propertyType != SerializedPropertyType.Integer || dynamicValue.propertyType != SerializedPropertyType.Integer) continue;
                snapshot.staticBatchingEnabled = staticValue.intValue != 0; snapshot.dynamicBatchingEnabled = dynamicValue.intValue != 0; snapshot.batchingConfigurationKnown = true; return;
            }
            snapshot.limitations.Add("Build-target batching serialized entry absent or unsupported; eligibility is unknown.");
        }
        private static void ReleasePrefab(Run run, Action cleanupGuard = null)
        {
            if (run.prefab == null) return;
            (cleanupGuard ?? run.releaseGuard ?? run.ownerGuard)?.Invoke();
            if (run.prefabReleaseDispatched) throw new InvalidOperationException("Original prefab release was dispatched and remains unverified; it is not replayed.");
            run.prefabReleaseDispatched = true;
            PrefabUtility.UnloadPrefabContents(run.prefab);
            run.prefab = null; run.prefabRenderers = null; run.prefabTransforms = null;
            run.prefabLoadDispatched = false; run.data.status.ownership.resourceState = "released"; SessionState.EraseString(ActivePrefabKey);
            // This owner's isolated preview lifecycle may generate hierarchy notifications.
            run.hierarchyRevision = _hierarchyRevision;
        }
        private static void Gap(Run run, string reason)
        { run.data.status.coverage = "partial"; if (!run.data.limitations.Contains(reason)) run.data.limitations.Add(reason); }
        private static void Fail(Run run, Exception error)
        {
            string operation = "[UPilot Rendering] Scan " + run.data.request.requestId + " failed.";
            if (run.failures != null) run.failures.Record(error, operation);
            else PackageDiagnostics.LogException("Rendering", new InvalidOperationException(operation, error));
            End(run, "failed", error.GetType().Name);
        }
        private static void End(Run run, string state, string reason)
        {
            if (run.data.status.terminal) return;
            run.cleanupDeadline = Math.Min(run.data.request.timeoutSeconds - 15, run.clock.Elapsed.TotalSeconds + 10);
            if (state != "completed") Gap(run, reason);
            try
            {
                if (run.prefab != null && run.clock.Elapsed.TotalSeconds >= run.data.request.timeoutSeconds - 15)
                { run.data.status.cleanup = "unverified"; state = "failed"; reason += "; original cleanup budget expired before prefab release"; }
                else ReleasePrefab(run);
            }
            catch (Exception error)
            {
                run.data.status.cleanup = "unverified"; state = "failed";
                if (run.failures != null) run.failures.RecordCleanup(error, "Rendering scan cleanup");
                else PackageDiagnostics.LogException("Rendering", error);
            }
            if (run.prefabLoadDispatched) { run.data.status.cleanup = "unverified"; state = "failed"; }
            run.data.status.status = state; run.data.status.reason = reason; run.data.status.terminal = true;
            if (state == "timedOut" || run.data.status.cleanup == "unverified")
            {
                string message = "[UPilot Rendering] Scan " + run.data.request.requestId + " ended " + state + "; cleanup=" + run.data.status.cleanup + "; " + reason;
                if (run.failures != null) run.failures.RecordTerminalError(message, independentFailure: run.data.status.cleanup == "unverified" && run.failures.Cleanup == null);
                else PackageDiagnostics.Log("Rendering", LogType.Error, message);
            }
            run.data.status.elapsedSeconds = run.clock.Elapsed.TotalSeconds;
            run.data.consistency = run.tickCount <= 1 && !run.startedPlaying ? "single-editor-slice" : "incremental";
            run.data.status.rendererCount = run.data.renderers.Count; run.data.status.meshCount = run.data.meshes.Count; run.data.status.findingCount = run.data.findings.Count;
            run.data.renderers.Sort((a, b) => StringComparer.Ordinal.Compare(a.identity.key, b.identity.key));
            run.data.meshes.Sort((a, b) => StringComparer.Ordinal.Compare(a.identity.key, b.identity.key));
            run.data.findings.Sort((a, b) => StringComparer.Ordinal.Compare(a.id, b.id));
            if (run.data.status.cleanup == "verified") _active = null;
            if (Completed != null)
                foreach (Action<RenderingSnapshot> callback in Completed.GetInvocationList())
                    try { callback(Clone(run.data)); } catch (Exception error) { PackageDiagnostics.LogException("Rendering", error); }
        }
        public static RenderingStatus Status(string requestId)
        {
            RequireMainThread();
            if (RecoveredPrefab?.requestId == requestId) return new RenderingStatus { requestId = requestId, status = "interrupted", terminal = true, cleanup = "unverified", coverage = "partial", ownership = Clone(RecoveredPrefab), reason = "Original isolated prefab termination was not verified before domain change; no reload or cleanup replay." };
            var run = Get(requestId); var status = Clone(run.data.status);
            if (!status.terminal) status.elapsedSeconds = run.clock.Elapsed.TotalSeconds;
            status.rendererCount = run.data.renderers.Count; status.meshCount = run.data.meshes.Count; status.findingCount = run.data.findings.Count;
            return status;
        }
        public static RenderingStatus Cancel(string requestId)
        { RequireMainThread(); var run = Get(requestId); End(run, "cancelled", "user_cancelled"); return Status(requestId); }
        public static RenderingStatus CleanupFlow(string requestId, Action originalCleanupGuard)
        {
            RequireMainThread(); var run = Get(requestId);
            if (run.data.request.authorization == null || originalCleanupGuard == null) throw new ArgumentException("Original Flow cleanup authorization required.");
            originalCleanupGuard();
            if (!run.data.status.terminal) End(run, "cancelled", "original Flow cleanup");
            if (run.prefab != null && !run.prefabReleaseDispatched && run.clock.Elapsed.TotalSeconds < run.cleanupDeadline)
            {
                ReleasePrefab(run, originalCleanupGuard); run.data.status.cleanup = "verified"; if (_active == run) _active = null;
                if (Completed != null) foreach (Action<RenderingSnapshot> callback in Completed.GetInvocationList()) try { callback(Clone(run.data)); } catch (Exception error) { PackageDiagnostics.LogException("Rendering", error); }
            }
            return Status(requestId);
        }
        public static void Interrupt(string reason)
        { RequireMainThread(); if (_active != null) End(_active, "interrupted", reason); }
        public static RenderingSnapshot Snapshot(string requestId)
        {
            RequireMainThread(); var run = Get(requestId);
            if (!run.data.status.terminal) throw new InvalidOperationException("RENDERING_RESULTS_NOT_TERMINAL");
            return Clone(run.data);
        }
        public static RenderingPage Results(RenderingQuery query)
        { RequireMainThread(); var run = Get(query.requestId); if (!run.data.status.terminal) throw new InvalidOperationException("RENDERING_RESULTS_NOT_TERMINAL"); return Clone(Page(run.data, query)); }
        public static RenderingPage Page(RenderingSnapshot snapshot, RenderingQuery query)
        {
            if (query.schemaVersion != 1) throw new ArgumentException("Unsupported schemaVersion.");
            if (query.requestId != snapshot.request.requestId) throw new ArgumentException("RENDERING_REQUEST_IDENTITY_MISMATCH");
            if (query.offset < 0 || query.limit < 1 || query.limit > 500 || (query.text?.Length ?? 0) > 512) throw new ArgumentException("Invalid page bounds or filter.");
            string key = Fingerprint(new RenderingQuery { requestId = snapshot.request.requestId, expectedSnapshotId = snapshot.snapshotId, kind = query.kind, text = query.text ?? "", objectKey = query.objectKey ?? "" });
            if (query.offset > 0 && (query.expectedSnapshotId != snapshot.snapshotId || query.queryKey != key)) throw new ArgumentException("RENDERING_PAGE_IDENTITY_MISMATCH");
            if (!string.IsNullOrEmpty(query.expectedSnapshotId) && query.expectedSnapshotId != snapshot.snapshotId) throw new ArgumentException("RENDERING_SNAPSHOT_MISMATCH");
            var page = new RenderingPage { requestId = snapshot.request.requestId, snapshotId = snapshot.snapshotId, kind = query.kind, offset = query.offset, coverage = snapshot.status.coverage, queryKey = key };
            bool Match(string name, string key) => (string.IsNullOrEmpty(query.objectKey) || key == query.objectKey) && (string.IsNullOrEmpty(query.text) || (name ?? "").IndexOf(query.text, StringComparison.OrdinalIgnoreCase) >= 0);
            int bytes = 512, count = 0;
            if (query.kind == "findings")
            {
                var items = snapshot.findings.Where(x => Match(x.reason + " " + x.ruleId, x.objectKey)).ToList(); page.total = items.Count;
                foreach (var item in items.Skip(query.offset).Take(query.limit)) { if (!Fits(item, ref bytes, count)) break; page.findings.Add(item); count++; }
            }
            else if (query.kind == "renderers")
            {
                var items = snapshot.renderers.Where(x => Match(x.identity.path, x.identity.key)).ToList(); page.total = items.Count;
                foreach (var item in items.Skip(query.offset).Take(query.limit)) { if (!Fits(item, ref bytes, count)) break; page.renderers.Add(item); count++; }
            }
            else if (query.kind == "meshes")
            {
                var items = snapshot.meshes.Where(x => Match(x.identity.name, x.identity.key)).ToList(); page.total = items.Count;
                foreach (var item in items.Skip(query.offset).Take(query.limit)) { if (!Fits(item, ref bytes, count)) break; page.meshes.Add(item); count++; }
            }
            else throw new ArgumentException("kind must be findings, renderers or meshes.");
            page.nextOffset = query.offset + count; page.hasMore = page.nextOffset < page.total; return page;
        }
        private static bool Fits(object value, ref int bytes, int count)
        {
            int size = Encoding.UTF8.GetByteCount(JsonUtility.ToJson(value));
            if (size > 250 * 1024 && count == 0) throw new InvalidOperationException("RENDERING_ROW_TOO_LARGE: export this snapshot instead.");
            if (bytes + size > 250 * 1024) return false; bytes += size; return true;
        }
        public static RenderingEvidenceLink AssociateSample(string requestId, string scanId, string sampleId, RenderingAuthorization authorization = null)
        {
            RequireId(requestId); RequireAvailable(authorization); var run = Get(scanId); var sample = RenderingSampleService.Status(sampleId);
            if (!run.data.status.terminal || !sample.terminal || sample.status != "completed" || sample.cleanup != "verified" || sample.measurements.Count == 0) throw new ArgumentException("A terminal scan and completed, verified original sample measurement are required.");
            if (!run.associatedSamples.Any(x => x.requestId == sampleId)) { if (run.associatedSamples.Count >= 32) throw new InvalidOperationException("Rendering evidence association limit reached."); run.associatedSamples.Add(Clone(sample)); }
            return new RenderingEvidenceLink { requestId = requestId, scanId = scanId, snapshotId = run.data.snapshotId, sampleId = sampleId, captureIds = sample.captureIds.ToArray() };
        }
        public static RenderingSnapshot ReportSnapshot(string scanId)
        {
            var result = Snapshot(scanId); var run = Get(scanId); result.associatedSamples = run.associatedSamples.Select(Clone).ToList();
            result.captureIds = result.associatedSamples.SelectMany(x => x.captureIds).Distinct(StringComparer.Ordinal).ToList(); return result;
        }
        public static RenderingObjectIdentity ObjectIdentity(string scanId, string objectKey)
        {
            RequireMainThread(); var run = Get(scanId); if (!run.data.status.terminal) throw new InvalidOperationException("Frozen result required.");
            var identity = run.data.renderers.Select(x => x.identity).Concat(run.data.meshes.Select(x => x.identity)).FirstOrDefault(x => x.key == objectKey);
            return identity == null ? null : Clone(identity);
        }
        private static Run Get(string id) { RequireId(id); return Runs.TryGetValue(id, out var run) ? run : throw new ArgumentException("Rendering task is unknown or evicted."); }
        private static void EvictHistory() { while (History.Count > 8) { string id = History.Peek(); if (!Runs[id].data.status.terminal || Runs[id] == _active) break; History.Dequeue(); Runs.Remove(id); } }
        public static T Clone<T>(T value) => JsonUtility.FromJson<T>(JsonUtility.ToJson(value));
    }
}
