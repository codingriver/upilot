// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using MonoHook;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMonoHookController
    {
        // Diagnostic task ownership belongs to the existing controller. No global service-state mirror.
        private static readonly Dictionary<string, UiDiagnostic> UiRequests = new Dictionary<string, UiDiagnostic>(StringComparer.Ordinal);
        private static readonly Dictionary<string, UiDiagnostic> UiSessions = new Dictionary<string, UiDiagnostic>(StringComparer.Ordinal);
        // Bound current-domain idempotency history without evicting accepted request identities.
        internal static int UiDiagnosticCapacity = 2048;
        private static bool _uiCallbacksInstalled;
        private static int _uiNextSession;
        internal static Func<double> UiClock = () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        internal static Func<System.Reflection.MethodInfo, System.Reflection.MethodInfo, System.Reflection.MethodInfo, string, IUPilotMonoHookHandle> UiInstall =
            (target, replacement, proxy, owner) => new UPilotMonoHookFactory().Install(target, replacement, proxy, owner);

        private sealed class UiCell
        {
            internal UnityEngine.Object Target;
            internal UPilotUiTraceProperty Property;
            internal UPilotMonoHookEvent Identity;
            internal string Value;
            internal bool Known, Sampled, Destroyed;
            internal double SampleTime;
            internal int SampleFrame = -1;
        }

        private sealed class UiDiagnostic
        {
            internal UPilotUiTraceRequest Request;
            internal UPilotUiTraceBudget Budget;
            internal string Signature, Id, State = "installing", Reason = "", Started, Ended;
            internal double Deadline, CleanupDeadline;
            internal int TargetCount, Cursor, StackCount, SliceOverruns;
            internal long Published, Rejected;
            internal readonly List<UiCell> Cells = new List<UiCell>();
            internal readonly List<IUPilotMonoHookHandle> Handles = new List<IUPilotMonoHookHandle>();
            internal readonly List<UPilotUiTraceCoverage> Coverage = new List<UPilotUiTraceCoverage>();
            internal bool Capturing => State == "capturing" && UiClock() < Deadline && UPilotTracerSettings.instance.masterEnabled;
        }

        public UPilotUiTraceSnapshot StartUiDiagnostic(UPilotUiTraceRequest input)
        {
            if (!UPilotTraceRuntime.IsMainThread) throw new InvalidOperationException("UI diagnostics require the Editor main thread.");
            var request = NormalizeUiRequest(input);
            string signature = JsonUtility.ToJson(request);
            if (UiRequests.TryGetValue(request.requestId, out var existing))
            {
                if (existing.Signature != signature) throw new InvalidOperationException("UI_TRACE_REQUEST_CONFLICT: requestId already has different parameters.");
                return Snapshot(existing);
            }
            if (UiRequests.Count >= UiDiagnosticCapacity)
                throw new InvalidOperationException("UI_TRACE_DOMAIN_CAPACITY: current-domain diagnostic record limit reached (" + UiDiagnosticCapacity + "). Existing diagnostics remain queryable and stoppable; no new capture was started. No automatic reload or recovery is performed.");
            if (!UPilotTracerSettings.instance.masterEnabled) throw new InvalidOperationException("Tracer is disabled.");
            var editorFacts = UStatusService.Snapshot;
            if (!UStatusService.DetailedStatus.UnityObservationFresh || !editorFacts.factsObserved || editorFacts.quitting ||
                editorFacts.reloadPending || editorFacts.compilerRunning || editorFacts.compileReloadPending ||
                (!editorFacts.compileDeferred && (editorFacts.unityIsCompiling || editorFacts.compilationRequested)) ||
                editorFacts.isUpdating || editorFacts.isBuildingPlayer || !string.IsNullOrEmpty(editorFacts.modeTransition))
                throw new InvalidOperationException("UI_TRACE_EDITOR_UNAVAILABLE: fresh stable Editor facts are required.");
            if (AssetDatabase.IsAssetImportWorkerProcess() || EditorApplication.isCompiling || EditorApplication.isUpdating ||
                EditorApplication.isPlaying != EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("UI_TRACE_EDITOR_BUSY: compilation, import or mode transition.");
            var properties = request.propertyNames.Select(UPilotUiTraceCatalog.Get).ToArray();
            var targets = ExpandUiTargets(request);
            var settings = UPilotTracerSettings.instance;
            double accepted = UiClock();
            var diagnostic = new UiDiagnostic { Request = request, Signature = signature,
                Id = Guid.NewGuid().ToString("N"), Started = DateTime.UtcNow.ToString("O"),
                Deadline = accepted + request.durationSeconds, CleanupDeadline = accepted + request.durationSeconds + request.cleanupSeconds,
                TargetCount = targets.Count, Budget = new UPilotUiTraceBudget {
                    maxEventsPerSecond = settings.maxEventsPerSecond, enableIngressBudget = settings.enableIngressBudget,
                    maxIngressEventsPerSecond = settings.maxIngressEventsPerSecond, enablePerObjectRateLimit = settings.enablePerObjectRateLimit,
                    maxEventsPerObjectPerSecond = settings.maxEventsPerObjectPerSecond } };
            foreach (var property in properties)
            {
                foreach (var target in targets)
                    foreach (var component in target.GetComponents(property.ComponentType))
                    {
                        var identity = new UPilotMonoHookEvent(); FillUiTarget(identity, component);
                        diagnostic.Cells.Add(new UiCell { Target = component, Property = property, Identity = identity });
                    }
            }
            if (diagnostic.Cells.Count == 0) throw new ArgumentException("No selected property applies to the frozen targets.");
            UiRequests.Add(request.requestId, diagnostic);
            UiSessions.Add(diagnostic.Id, diagnostic);
            EnsureUiCallbacks();
            try
            {
                foreach (var property in properties)
                {
                    bool supported = CanInstallUiMethod(property.Method, out string reason);
                    var coverage = new UPilotUiTraceCoverage { propertyName = property.Name,
                        methodSignature = property.Method?.ToString() ?? "", reason = reason,
                        targetCount = diagnostic.Cells.Count(c => ReferenceEquals(c.Property, property)),
                        sampledDelta = request.sampleDeltas, callState = !request.captureCalls ? "not_requested" : supported ? "supported" : "unsupported" };
                    diagnostic.Coverage.Add(coverage);
                    if (coverage.targetCount == 0) { coverage.callState = "no_targets"; continue; }
                    if (!request.captureCalls || !supported) continue;
                    if (UiClock() >= diagnostic.Deadline) throw new TimeoutException("UI diagnostic capture budget expired during installation.");
                    // Validate ownership before binding: the cached binding delegates must never be overwritten for another owner.
                    var binding = UPilotTraceTypedBinding.Create(property.Method,
                        (receiver, args) => EnterUiCall(diagnostic, property, receiver, args),
                        (state, result, error) => ExitUiCall(diagnostic, state as UiCall, result, error));
                    try
                    {
                        diagnostic.Handles.Add(UiInstall(property.Method, binding.Replacement, binding.Proxy, "UPilot.UI." + diagnostic.Id));
                        coverage.callState = "installed";
                    }
                    catch
                    {
                        // A factory can fail after reserving/patching. Preserve that exact handle for release, never re-install.
                        var reserved = HookPool.GetHook(property.Method);
                        if (reserved != null) diagnostic.Handles.Add(new UiReservedHandle(reserved, property.Method));
                        coverage.callState = "failed";
                        throw;
                    }
                }
                diagnostic.State = "capturing";
                if (request.sampleDeltas) PumpUiDiagnostic(diagnostic, UiClock() + .002);
                if (UiClock() >= diagnostic.Deadline) StopUi(diagnostic, "capture_deadline");
            }
            catch (Exception error)
            {
                UPilotTraceScope.ReportFailure("UI diagnostic installation " + diagnostic.Id, error);
                StopUi(diagnostic, "installation_failed: " + error.GetType().Name);
            }
            return Snapshot(diagnostic);
        }

        public UPilotUiTraceSnapshot StopUiDiagnostic(string diagnosticSessionId)
        {
            if (!UPilotTraceRuntime.IsMainThread) throw new InvalidOperationException("UI diagnostics require the Editor main thread.");
            var diagnostic = FindUi(diagnosticSessionId);
            StopUi(diagnostic, "explicit_stop");
            return Snapshot(diagnostic);
        }

        public UPilotUiTraceSnapshot[] GetUiDiagnostics() => UiRequests.Values.Select(Snapshot).ToArray();
        public UPilotUiTraceSnapshot GetUiDiagnostic(string diagnosticSessionId) => Snapshot(FindUi(diagnosticSessionId));

        public UPilotUiTraceExport ExportUiDiagnostic(string diagnosticSessionId)
        {
            var result = new UPilotUiTraceExport { diagnostic = GetUiDiagnostic(diagnosticSessionId),
                exportedAtUtc = DateTime.UtcNow.ToString("O"), sharedDroppedCount = UPilotMonoHookInstallationService.Events.DroppedCount,
                events = UPilotMonoHookInstallationService.Events.Snapshot(int.MaxValue).Where(e => e.diagnosticSessionId == diagnosticSessionId).ToList() };
            if (result.events.Count != 0) { result.firstRetainedSequence = result.events[0].sequence; result.lastRetainedSequence = result.events[result.events.Count - 1].sequence; }
            return result;
        }

        internal static void UiServiceLifetimeChanged(string previous, string current)
        {
            if (string.IsNullOrEmpty(previous) || previous == current) return;
            foreach (var diagnostic in UiRequests.Values.ToArray())
                StopUi(diagnostic, "service_lifetime_changed");
        }

        internal static void StopAllUiDiagnostics(string reason)
        {
            foreach (var diagnostic in UiRequests.Values.ToArray()) StopUi(diagnostic, reason);
        }

        private static UiDiagnostic FindUi(string id) => id != null && UiSessions.TryGetValue(id, out var diagnostic)
            ? diagnostic : throw new ArgumentException("Unknown diagnosticSessionId.");

        internal static bool CanInstallUiMethod(System.Reflection.MethodInfo method, out string reason)
        {
            if (!UPilotTraceMethodPointBase.Validate(method, out reason)) return false;
            if (UPilotMonoHookFactory.HasReservation(method)) { reason = "Target has an existing Hook reservation; release is not verified."; return false; }
            return true;
        }
        private sealed class UiReservedHandle : IUPilotMonoHookHandle
        {
            private readonly MethodHook _hook;
            private readonly System.Reflection.MethodInfo _method;
            internal UiReservedHandle(MethodHook hook, System.Reflection.MethodInfo method) { _hook = hook; _method = method; }
            public bool IsInstalled => _hook.isHooked || ReferenceEquals(HookPool.GetHook(_method), _hook);
            public void Uninstall()
            {
                _hook.Uninstall();
                if (IsInstalled) throw new InvalidOperationException("Hook retains a reservation after failed installation; native release is unverified.");
            }
            public void Dispose() => Uninstall();
        }

        internal static UPilotUiTraceRequest NormalizeUiRequest(UPilotUiTraceRequest input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var request = JsonUtility.FromJson<UPilotUiTraceRequest>(JsonUtility.ToJson(input));
            if (string.IsNullOrWhiteSpace(request.requestId)) throw new ArgumentException("requestId is required.");
            request.requestId = request.requestId.Trim();
            request.scope = string.IsNullOrEmpty(request.scope) ? "object" : request.scope;
            if (request.scope != "object" && request.scope != "subtree" && request.scope != "canvas") throw new ArgumentException("scope must be object, subtree or canvas.");
            request.targetInstanceIds = (request.targetInstanceIds ?? Array.Empty<ulong>()).Distinct().OrderBy(x => x).ToArray();
            request.propertyNames = (request.propertyNames ?? Array.Empty<string>()).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (request.targetInstanceIds.Length == 0 || request.targetInstanceIds.Length > 128 || request.targetInstanceIds.Contains(0UL)) throw new ArgumentException("Select 1..128 existing target IDs.");
            if (request.propertyNames.Length == 0 || request.propertyNames.Any(string.IsNullOrEmpty)) throw new ArgumentException("propertyNames are required.");
            if (!request.captureCalls && !request.sampleDeltas) throw new ArgumentException("Select managed calls, sampled deltas, or both.");
            if (!(request.durationSeconds > 0 && request.durationSeconds <= 300)) throw new ArgumentException("durationSeconds must be > 0 and <= 300.");
            if (!(request.cleanupSeconds > 0 && request.cleanupSeconds <= 10)) throw new ArgumentException("cleanupSeconds must be > 0 and <= 10.");
            if (request.stackTraceMaxFrames < 1 || request.stackTraceMaxFrames > 64 || request.stackTraceSampleEveryN < 1 || request.stackTraceSampleEveryN > 10000) throw new ArgumentException("Invalid stack sampling settings.");
            return request;
        }

        private static List<GameObject> ExpandUiTargets(UPilotUiTraceRequest request)
        {
            var targets = new List<GameObject>();
            var known = new HashSet<GameObject>();
            foreach (ulong id in request.targetInstanceIds)
            {
                var obj = UPilotEntityIds.ObjectFromWireId(id);
                var root = obj as GameObject ?? (obj as Component)?.gameObject;
                if (root == null || EditorUtility.IsPersistent(root)) throw new ArgumentException("UI target is missing or is an asset: " + id);
                if (request.scope == "canvas" && root.GetComponent<Canvas>() == null) throw new ArgumentException("Canvas scope requires explicitly selected Canvas roots.");
                var pending = new Stack<Transform>(); pending.Push(root.transform);
                while (pending.Count > 0)
                {
                    var current = pending.Pop();
                    if (known.Add(current.gameObject)) targets.Add(current.gameObject);
                    if (targets.Count > 128) throw new ArgumentException("Expanded UI scope exceeds 128 objects. Narrow the selected scope.");
                    if (request.scope == "object") continue;
                    for (int i = current.childCount - 1; i >= 0; i--) pending.Push(current.GetChild(i));
                }
            }
            return targets;
        }

        private static void EnsureUiCallbacks()
        {
            if (_uiCallbacksInstalled) return;
            _uiCallbacksInstalled = true;
            EditorApplication.update += PumpUiDiagnostics;
            EditorApplication.playModeStateChanged += UiModeBoundary;
            AssemblyReloadEvents.beforeAssemblyReload += UiReload;
            EditorApplication.quitting += UiQuit;
        }
        private static void UiModeBoundary(PlayModeStateChange _) => StopAllUiDiagnostics("mode_boundary");
        private static void UiReload() => StopAllUiDiagnostics("domain_reload");
        private static void UiQuit() => StopAllUiDiagnostics("editor_quit");

        internal static void PumpUiDiagnostics()
        {
            double sliceEnd = UiClock() + .002;
            var active = UiRequests.Values.Where(d => d.State == "capturing").ToArray();
            int start = active.Length == 0 ? 0 : _uiNextSession++ % active.Length;
            for (int i = 0; i < active.Length; i++)
            {
                var diagnostic = active[(start + i) % active.Length];
                if (diagnostic.State != "capturing") continue;
                if (!UPilotTracerSettings.instance.masterEnabled) { StopUi(diagnostic, "tracer_disabled"); continue; }
                if (UiClock() >= diagnostic.Deadline) { StopUi(diagnostic, "capture_deadline"); continue; }
                if (diagnostic.Request.sampleDeltas && UiClock() < sliceEnd) PumpUiDiagnostic(diagnostic, sliceEnd);
            }
        }

        private static void PumpUiDiagnostic(UiDiagnostic diagnostic, double sliceEnd)
        {
            int count = diagnostic.Cells.Count;
            for (int i = 0; i < count && diagnostic.Capturing; i++)
            {
                if (UiClock() >= sliceEnd) { diagnostic.SliceOverruns++; break; }
                var cell = diagnostic.Cells[diagnostic.Cursor++ % count];
                if (cell.Destroyed) continue;
                double now = UiClock();
                bool playing = EditorApplication.isPlaying && !EditorApplication.isPaused;
                if (cell.Sampled && (playing ? cell.SampleFrame == Time.frameCount : now - cell.SampleTime < .1)) continue;
                bool known = ReadUi(cell, out var value);
                // Evidence time is this object's completed read, never a shared frame or sweep timestamp.
                now = UiClock();
                string observedAt = DateTime.UtcNow.ToString("O");
                if ((cell.Sampled && (known != cell.Known || (known && value != cell.Value))) || (!cell.Sampled && !known))
                {
                    var e = new UPilotMonoHookEvent { diagnosticSessionId = diagnostic.Id, requestId = diagnostic.Request.requestId, timestampUtc = observedAt,
                        pointId = "ui." + cell.Property.Name, kind = "ui.property", propertyName = cell.Property.Name,
                        observationSource = "sampled_delta", observationStage = playing ? "editor_update_play" : EditorApplication.isPaused ? "editor_update_paused" : "editor_update_edit",
                        phase = "observed", beforeValue = cell.Value, afterValue = value, beforeKnown = cell.Known, afterKnown = known,
                        valueChangedKnown = known && cell.Known, valueChanged = known && cell.Known && value != cell.Value,
                        sampleIntervalMs = cell.Sampled ? (now - cell.SampleTime) * 1000 : 0, causality = "unknown" };
                    CopyUiIdentity(e, cell.Identity);
                    UPilotMonoHookInstallationService.Publish(e);
                }
                if (!cell.Sampled) diagnostic.Coverage.First(c => c.propertyName == cell.Property.Name).sampledTargetCount++;
                cell.SampleTime = now; cell.SampleFrame = Time.frameCount; cell.Sampled = true;
                cell.Value = value; cell.Known = known; cell.Destroyed = cell.Target == null;
                // A single non-preemptible getter may exhaust the slice even when it was the final cell.
                if (UiClock() >= sliceEnd) { diagnostic.SliceOverruns++; break; }
            }
        }

        private static bool ReadUi(UiCell cell, out string value)
        {
            value = null;
            if (cell.Target == null) return false;
            try { value = UPilotUiTraceProperty.Encode(cell.Property.Read(cell.Target)); return true; }
            catch (Exception error) { UPilotTraceScope.ReportFailure("UI property getter " + cell.Property.Name, error); return false; }
        }

        private sealed class UiCall { internal UiCell Cell; internal UPilotTraceScope Scope; }
        private static object EnterUiCall(UiDiagnostic diagnostic, UPilotUiTraceProperty property, object receiver, object[] args)
        {
            if (!UPilotTraceRuntime.IsMainThread || !diagnostic.Capturing) return null;
            var cell = diagnostic.Cells.FirstOrDefault(c => ReferenceEquals(c.Property, property) && ReferenceEquals(c.Target, receiver) && c.Target != null);
            if (cell == null) return null;
            var previous = UPilotTraceScope.Current;
            UPilotTraceScope scope = null;
            try
            {
                scope = UPilotTraceScope.Begin(new UPilotTraceInvocation("ui." + property.Name, property.Method, receiver, args), "managed_call");
                scope.SetAdmission(() => diagnostic.Capturing);
                var e = scope.Event;
                e.diagnosticSessionId = diagnostic.Id; e.requestId = diagnostic.Request.requestId;
                e.propertyName = property.Name; e.observationStage = "method_return";
                e.requestedValue = property.Requested(args);
                e.beforeKnown = ReadUi(cell, out e.beforeValue);
                CopyUiIdentity(e, cell.Identity);
                // Capture at the real method entry, before invoking the original. The sink must not replace this evidence.
                if (diagnostic.Request.captureStackTrace && diagnostic.StackCount++ % diagnostic.Request.stackTraceSampleEveryN == 0)
                    e.stackTrace = UPilotMonoHookInstallationService.CaptureStackTrace(diagnostic.Request.stackTraceMaxFrames, 3);
                return new UiCall { Cell = cell, Scope = scope };
            }
            catch
            {
                scope?.SetAdmission(() => false);
                UPilotTraceScope.Restore(previous);
                throw;
            }
        }
        private static void ExitUiCall(UiDiagnostic diagnostic, UiCall call, object result, Exception error)
        {
            if (call == null) return;
            try
            {
                var e = call.Scope.Event;
                if (diagnostic.Capturing)
                {
                    e.afterKnown = ReadUi(call.Cell, out e.afterValue);
                    e.valueChangedKnown = e.beforeKnown && e.afterKnown;
                    e.valueChanged = e.valueChangedKnown && e.beforeValue != e.afterValue;
                }
            }
            finally { call.Scope.Complete(result, error); }
        }

        private static void FillUiTarget(UPilotMonoHookEvent e, UnityEngine.Object target)
        {
            if (target == null) return;
            e.target = target; e.instanceId = UPilotEntityIds.ToWireId(target); e.objectName = target.name;
            e.targetType = e.componentType = target.GetType().FullName;
            var component = target as Component;
            if (component == null) return;
            e.scenePath = component.gameObject.scene.path;
            var stage = PrefabStageUtility.GetPrefabStage(component.gameObject);
            e.prefabStagePath = stage != null ? stage.assetPath : null;
            e.eventSource = stage != null ? "PrefabStage" : EditorApplication.isPlaying ? "PlayMode" : "EditMode";
            try
            {
                var global = GlobalObjectId.GetGlobalObjectIdSlow(target);
                if (global.targetObjectId != 0 && global.assetGUID.ToString() != "00000000000000000000000000000000")
                    e.targetGlobalObjectId = global.ToString();
            }
            catch (Exception error) { UPilotTraceScope.ReportFailure("UI target GlobalObjectId", error); }
            var names = new List<string>();
            for (var current = component.transform; current != null; current = current.parent) names.Add(current.name);
            names.Reverse(); e.hierarchyPath = string.Join("/", names);
        }

        private static void CopyUiIdentity(UPilotMonoHookEvent e, UPilotMonoHookEvent identity)
        {
            e.target = identity.target; e.instanceId = identity.instanceId; e.objectName = identity.objectName;
            e.componentType = identity.componentType; e.targetType = identity.targetType;
            e.scenePath = identity.scenePath; e.hierarchyPath = identity.hierarchyPath;
            e.prefabStagePath = identity.prefabStagePath; e.eventSource = identity.eventSource;
            e.targetGlobalObjectId = identity.targetGlobalObjectId;
        }

        private static void StopUi(UiDiagnostic diagnostic, string reason)
        {
            if (diagnostic.State != "capturing" && diagnostic.State != "installing") return;
            diagnostic.State = "stopping"; diagnostic.Reason = reason;
            diagnostic.CleanupDeadline = Math.Min(diagnostic.CleanupDeadline, UiClock() + diagnostic.Request.cleanupSeconds);
            bool failed = false;
            for (int i = diagnostic.Handles.Count - 1; i >= 0; i--)
            {
                if (UiClock() >= diagnostic.CleanupDeadline) { failed = true; break; }
                try
                {
                    diagnostic.Handles[i].Uninstall();
                    if (!diagnostic.Handles[i].IsInstalled) diagnostic.Handles.RemoveAt(i);
                    else failed = true;
                }
                catch (Exception error) { failed = true; UPilotTraceScope.ReportFailure("UI diagnostic release " + diagnostic.Id, error); }
            }
            diagnostic.State = failed || diagnostic.Handles.Count != 0 ? "release_failed" : reason.StartsWith("installation_failed", StringComparison.Ordinal) ? "failed" : "stopped";
            diagnostic.Ended = DateTime.UtcNow.ToString("O");
            // Terminal metadata retains idempotency, never a live target scope or a background sampler.
            diagnostic.Cells.Clear();
            if (diagnostic.State == "release_failed") PackageDiagnostics.Log("Tracer", LogType.Error, "[UPilot Tracer] UI diagnostic resource release unverified: " + diagnostic.Id);
            if (!UiRequests.Values.Any(d => d.State == "capturing" || d.State == "installing"))
            {
                EditorApplication.update -= PumpUiDiagnostics;
                EditorApplication.playModeStateChanged -= UiModeBoundary;
                AssemblyReloadEvents.beforeAssemblyReload -= UiReload;
                EditorApplication.quitting -= UiQuit;
                _uiCallbacksInstalled = false;
            }
        }

        internal static bool TryAcceptUiEvent(UPilotMonoHookEvent e)
        {
            UiSessions.TryGetValue(e.diagnosticSessionId ?? "", out var diagnostic);
            if (diagnostic == null || !diagnostic.Capturing) return false;
            bool accepted = e.valueChangedKnown ? !diagnostic.Request.onlyChanged || e.valueChanged : diagnostic.Request.includeUnknown;
            return accepted;
        }
        internal static UPilotUiTraceBudget GetUiBudget(string id) => id != null && UiSessions.TryGetValue(id, out var diagnostic) ? diagnostic.Budget : null;
        internal static void RecordUiPublished(UPilotMonoHookEvent e, bool accepted)
        {
            UiSessions.TryGetValue(e.diagnosticSessionId ?? "", out var diagnostic);
            if (diagnostic == null) return;
            if (accepted) diagnostic.Published++; else diagnostic.Rejected++;
        }
        private static UPilotUiTraceSnapshot Snapshot(UiDiagnostic d) => new UPilotUiTraceSnapshot
        {
            diagnosticSessionId = d.Id, requestId = d.Request.requestId, state = d.State, reason = d.Reason,
            startedAtUtc = d.Started, endedAtUtc = d.Ended, captureDeadline = d.Deadline, cleanupDeadline = d.CleanupDeadline,
            remainingSeconds = d.State == "capturing" ? Math.Max(0, d.Deadline - UiClock()) : 0,
            targetCount = d.TargetCount, retainedHandleCount = d.Handles.Count, sampleSliceOverruns = d.SliceOverruns,
            publishedEvents = d.Published, rejectedEvents = d.Rejected,
            effectiveRequest = JsonUtility.FromJson<UPilotUiTraceRequest>(JsonUtility.ToJson(d.Request)),
            effectiveBudget = JsonUtility.FromJson<UPilotUiTraceBudget>(JsonUtility.ToJson(d.Budget)),
            coverage = d.Coverage.Select(c => JsonUtility.FromJson<UPilotUiTraceCoverage>(JsonUtility.ToJson(c))).ToArray()
        };
    }
}
