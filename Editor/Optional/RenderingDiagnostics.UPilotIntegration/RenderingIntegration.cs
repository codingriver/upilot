// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEngine;
using Unity.Profiling.LowLevel.Unsafe;

namespace CodingRiver.UPilot.Rendering
{
    [Serializable] public sealed class RenderingCatalog
    {
        public int protocolVersion = 1;
        public FrameDebuggerSupport frameDebugger;
        public bool compiled = true, enabled, callableNow, hasActiveWork, cleanupPending;
        public string reason, pipeline, providerId, ownerId, domainId;
        public string[] scopes = { "CurrentScene", "LoadedScenes", "SelectedRoot", "AssetFolder" };
        public string[] evidenceKinds = { "fact", "inference", "measurement" };
        public RenderingMarkerCapability[] renderingMarkers = Array.Empty<RenderingMarkerCapability>();
        public string markerCoverage = "up to 128 discovered rendering/main-thread markers; availability is not an enabled recorder";
        public string[] limitations = { "Candidates are not measured batches.", "Bounds/frustum intersection is not visibility or occlusion evidence.", "Aggregate captures do not measure per-object GPU cost." };
    }
    [Serializable] public sealed class RenderingIdRequest { public int schemaVersion = 1; public string requestId; }
    [Serializable] public sealed class RenderingExportRequest
    { public int schemaVersion = 1; public string requestId, scanId, expectedServerLifecycleId, serverLifecycleId; }
    [Serializable] public sealed class RenderingExportStatus
    { public string requestId, scanId, status, path = "", sha256 = "", reason = ""; public bool terminal, workerPending; public RenderingOwnershipReceipt ownership; }
    [Serializable] internal sealed class RenderingMessage<T> { public T payload; }

    /// <summary>Wire and host adapters only; the feature services own their bounded work.</summary>
    public sealed partial class RenderingIntegration : IUPilotEditorExtension, IDisposable
    {
        [Serializable] private sealed class Receipt { public string requestId, kind, fingerprint; public FrameSession frame; public RenderingStatus scan; public RenderingOverlayStatus overlay; public RenderingExportStatus export; public RenderingSampleStatus sample; public RenderingOwnershipReceipt ownership; public RenderingEvidenceLink association; [NonSerialized] public System.Diagnostics.Stopwatch clock; }
        [Serializable] private sealed class Receipts { public List<Receipt> items = new(); }
        private const string ReceiptKey = "UPilot.Rendering.Receipts.v1";
        private readonly Dictionary<string, Receipt> _receipts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Task<RenderingExportStatus>> _writers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CancellationTokenSource> _writerCancellation = new(StringComparer.Ordinal);
        private readonly Dictionary<string, UPilotRuntimeDiagnosticsService.PluginProfilerLease> _captures = new(StringComparer.Ordinal);
        private readonly HashSet<string> _recoveredUnverified = new(StringComparer.Ordinal);
        private readonly string _project;
        private UPilotBridge _bridge;
        private bool _disposed;
        public string Id => "rendering-diagnostics";
        public RenderingIntegration()
        {
            _project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            RenderingFacts.WireIdentityProvider = UPilotEntityIds.ToWireId; RenderingFacts.WireObjectResolver = UPilotEntityIds.ObjectFromWireId;
            string retained = SessionState.GetString(ReceiptKey, "");
            if (!string.IsNullOrEmpty(retained)) foreach (var item in JsonUtility.FromJson<Receipts>(retained).items)
            { _receipts.Add(item.requestId, item); if (item.kind == "frame" && item.frame.cleanup == "unverified" || item.kind == "export" && item.export.workerPending || item.kind == "scan" && item.scan.cleanup == "unverified") _recoveredUnverified.Add(item.requestId); }
            RenderingDiagnosticService.AdmissionFailure = CheckAdmission;
            RenderingDiagnosticService.CaptureOwner = CaptureOwner;
            RenderingDiagnosticService.CaptureRelease = authorization => authorization == null ? null : UPilotEditorWorkAdmission.CaptureFlowResourceRelease(authorization.parentRunId, authorization.occurrenceId);
            RenderingDiagnosticService.RemainingOwnerMilliseconds = authorization => UPilotEditorWorkAdmission.CaptureFlowAuthorization(authorization.parentRunId, authorization.occurrenceId).RemainingMilliseconds;
            RenderingDiagnosticService.Completed += Completed;
            RenderingSampleService.Completed += SampleCompleted;
            RenderingProfilerAccess.Prepare = PrepareProfiler;
            RenderingProfilerAccess.Begin = BeginProfiler;
            RenderingProfilerAccess.Observe = ObserveProfiler;
            RenderingProfilerAccess.Stop = StopProfiler;
            RenderingProfilerAccess.ListMarkers = DiscoverMarkers;
            RenderingDiagnosticsWindow.Export = ExportOffline;
            RenderingDiagnosticsWindow.Associate = (scanId, sampleId) => RenderingDiagnosticService.AssociateSample(Guid.NewGuid().ToString("D"), scanId, sampleId);
            EditorApplication.update += ObserveWriters;
        }
        public static string AdmissionFailure(RenderingAuthorization authorization)
        {
            var state = UStatusService.Current;
            if (state != UStatus.EditModeIdle && state != UStatus.EditModePausedIdle && state != UStatus.PlayModeIdle && state != UStatus.PlayModePausedIdle) return "StableEditorRequired:" + state;
            var host = authorization == null ? UPilotEditorWorkAdmission.ObserveHostWork() : UPilotEditorWorkAdmission.ObserveHostWorkForFlow(authorization.parentRunId, authorization.occurrenceId);
            if (!host.Known || host.Busy) return "HostWorkUnavailable:" + host.Reason;
            foreach (string other in new[] { "assetprobe", "memory-explorer", "ugui-layout" })
            { var snapshot = UPilotEditorExtensions.Observe(other); if (snapshot.BlocksNewWork) return "PluginBusy:" + other; }
            return "";
        }
        private string CheckAdmission(RenderingAuthorization authorization) => FrameBusy ? "FrameDebuggerBusy" : _recoveredUnverified.Count > 0 ? "OriginalRenderingCleanupUnverified:" + _recoveredUnverified.First() : _writers.Count > 0 ? "RenderingReportWorkerBusy" : AdmissionFailure(authorization);
        private static Action CaptureOwner(RenderingAuthorization authorization) => authorization == null ? null : UPilotEditorWorkAdmission.CaptureFlowOwner(authorization.parentRunId, authorization.occurrenceId);
        public EditorExtensionSnapshot Observe()
        {
            var state = RenderingDiagnosticService.Observe(); bool writing = _writers.Values.Any(x => !x.IsCompleted);
            return new EditorExtensionSnapshot(Id, true, true, state.enabled, state.hasActiveWork || FrameBusy || writing || _recoveredUnverified.Count > 0, state.holdsUnityResources || FrameBusy, state.cleanupPending || _recoveredUnverified.Count > 0, FrameBusy ? _frame.requestId : state.ownerId, FrameBusy ? "frameDebugger" : writing ? "reporting" : _recoveredUnverified.Count > 0 ? "cleanup_unverified_after_reload" : state.status);
        }
        public void SetEnabled(bool enabled) { if (!enabled) EndFrame("plugin_disabled"); RenderingDiagnosticService.SetEnabled(enabled); if (!enabled) CancelWriters(); }
        public void Open() => RenderingDiagnosticsWindow.OpenWindow();
        public void Shutdown() { EndFrame("plugin_shutdown"); RenderingDiagnosticService.Interrupt("plugin_shutdown"); RenderingOverlayService.StopAll("plugin_shutdown"); RenderingSampleService.CancelActive("plugin_shutdown"); CancelWriters(); }
        private void CancelWriters() { foreach (var cancellation in _writerCancellation.Values) cancellation.Cancel(); }
        public RenderingCatalog Catalog()
        {
            var state = Observe(); string reason = !state.Enabled ? "PluginDisabled" : state.BlocksNewWork ? "PluginBusy" : AdmissionFailure(null);
            return new RenderingCatalog { frameDebugger = ProbeFrame(), enabled = state.Enabled, callableNow = reason == "", reason = reason, hasActiveWork = state.HasActiveWork,
                cleanupPending = state.CleanupPending, pipeline = RenderingFacts.Pipeline, providerId = RenderingFacts.PipelineProvider?.Id ?? "public-api", ownerId = state.OwnerId, domainId = RenderingFacts.DomainId, renderingMarkers = DiscoverMarkers() };
        }
        private static RenderingMarkerCapability[] DiscoverMarkers()
        {
            var handles = new List<ProfilerRecorderHandle>(); ProfilerRecorderHandle.GetAvailable(handles);
            var values = new List<RenderingMarkerCapability>();
            foreach (var handle in handles)
            {
                if (!handle.Valid) continue; var description = ProfilerRecorderHandle.GetDescription(handle); string name = description.Name;
                if (name.IndexOf("Render", StringComparison.OrdinalIgnoreCase) < 0 && name.IndexOf("Draw", StringComparison.OrdinalIgnoreCase) < 0 && name.IndexOf("Batch", StringComparison.OrdinalIgnoreCase) < 0 && name.IndexOf("Triangle", StringComparison.OrdinalIgnoreCase) < 0 && name != "Main Thread") continue;
                values.Add(new RenderingMarkerCapability { name = name, unit = description.UnitType.ToString(), category = description.Category.Name });
            }
            return values.OrderBy(x => x.name, StringComparer.Ordinal).Take(128).ToArray();
        }
        public void RegisterCommands(UPilotBridge bridge)
        {
            if (_disposed) return; _bridge = bridge;
            RegisterFrameCommands();
            Register("capabilities", true, _ => Catalog());
            Register("scan", false, json => Start(Read<RenderingScanRequest>(json)));
            Register("status", true, json => Status(Read<RenderingIdRequest>(json).requestId));
            Register("results", true, json => RenderingDiagnosticService.Results(Read<RenderingQuery>(json)));
            Register("details", true, json => RenderingDiagnosticService.Results(Read<RenderingQuery>(json)));
            Register("cancel", false, json => Cancel(Read<RenderingIdRequest>(json).requestId));
            Register("overlay.start", false, json => StartOverlay(Read<RenderingOverlayRequest>(json)));
            Register("overlay.status", true, json => OverlayStatus(Read<RenderingIdRequest>(json).requestId));
            Register("overlay.stop", false, json => StopOverlay(Read<RenderingIdRequest>(json).requestId));
            Register("export", false, json => Export(Read<RenderingExportRequest>(json), true));
            Register("export.status", true, json => ExportStatus(Read<RenderingIdRequest>(json).requestId));
            Register("sample.start", false, json => StartSample(Read<RenderingSampleRequest>(json)));
            Register("sample.status", true, json => SampleStatus(Read<RenderingIdRequest>(json).requestId));
            Register("sample.cancel", false, json => CancelSample(Read<RenderingIdRequest>(json).requestId));
            Register("sample.compare", true, json => RenderingSampleComparison.Compare(Read<RenderingCompareRequest>(json)));
            Register("evidence.associate", false, json => Associate(Read<RenderingAssociateRequest>(json)));
        }
        private static T Read<T>(string json) where T : class
        {
            var result = JsonUtility.FromJson<RenderingMessage<T>>(json)?.payload;
            if (result == null) throw new ArgumentException("Payload required.");
            if (result is RenderingIdRequest id && id.schemaVersion != 1) throw new ArgumentException("Unsupported schemaVersion.");
            return result;
        }
        private void Register<T>(string suffix, bool readOnly, Func<string, T> action)
        {
            string command = "rendering." + suffix;
            _bridge.Router.Register(new CommandDescriptor(command, Id, readOnly, false, "allowed", Id), async (id, json, token) => {
                try { await _bridge.SendResultAsync<T>(id, command, await OnMain<T>(id, () => action(json), token), token); }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) { await _bridge.SendErrorAsync(id, "RENDERING_FAILED", error.Message, token, command, errorDetail: null, exception: error); }
            });
        }
        private Task<T> OnMain<T>(string id, Func<T> action, CancellationToken token)
        {
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = token.Register(() => result.TrySetCanceled());
            try { _bridge.EnqueueTracked(id, () => { try { if (!result.Task.IsCompleted) result.TrySetResult(action()); } catch (Exception error) { result.TrySetException(error); } finally { registration.Dispose(); } }, reason => { result.TrySetException(new InvalidOperationException("RENDERING_ADMISSION_REVOKED:" + reason)); registration.Dispose(); }); }
            catch (Exception error) { registration.Dispose(); result.TrySetException(error); }
            return result.Task;
        }
        private void RequireLifetime(string expected, string actual)
        { string current = _bridge?.AuthenticatedServerLifecycleId; if (string.IsNullOrEmpty(current) || expected != current || actual != current) throw new InvalidOperationException("SERVER_LIFECYCLE_MISMATCH"); }
        private Receipt Accept(string id, string kind, object request)
        {
            RenderingDiagnosticService.RequireId(id); string fingerprint = RenderingDiagnosticService.Fingerprint(request);
            if (_receipts.TryGetValue(id, out var previous)) { if (previous.kind != kind || previous.fingerprint != fingerprint) throw new InvalidOperationException("RENDERING_REQUEST_CONFLICT"); return previous; }
            if (_receipts.Count >= 128) throw new InvalidOperationException("RENDERING_SESSION_HISTORY_FULL");
            long acceptedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int timeout = request is RenderingScanRequest scan ? scan.timeoutSeconds : request is RenderingSampleRequest sample ? sample.timeoutSeconds : request is RenderingOverlayRequest overlay ? overlay.timeoutSeconds : request is FrameStart frame ? frame.timeoutSeconds : 15;
            var ownership = new RenderingOwnershipReceipt { requestId = id, kind = kind, acceptedUtcMs = acceptedUtc, deadlineUtcMs = acceptedUtc + timeout * 1000L, timeoutSeconds = timeout, domainId = RenderingFacts.DomainId,
                projectPath = _project, serverLifecycleId = _bridge?.AuthenticatedServerLifecycleId,
                target = request is FrameStart ? "local-editor" : request is RenderingScanRequest scanTarget ? scanTarget.scope + ":" + scanTarget.folder + ":" + scanTarget.rootGlobalObjectId + ":" + scanTarget.rootWireId : request is RenderingExportRequest exportTarget ? exportTarget.scanId : request is RenderingOverlayRequest overlayTarget ? overlayTarget.scanId + ":" + overlayTarget.windowWireId : "UPilot.RenderingSample." + id,
                outputPath = request is RenderingExportRequest ? UPilotOutputPaths.Resolve(UPilotOutputPaths.RenderingDiagnosticsReports + "/" + id + "/report.json", _project) : "" };
            var receipt = new Receipt { requestId = id, kind = kind, fingerprint = fingerprint, ownership = ownership, clock = System.Diagnostics.Stopwatch.StartNew(),
                frame = new FrameSession { requestId = id, terminal = true, status = "interrupted", cleanup = "unverified", ownership = ownership, reason = "domain_changed" },
                scan = new RenderingStatus { requestId = id, status = "interrupted", terminal = true, cleanup = "unverified", coverage = "partial", ownership = ownership, reason = "Domain changed; original operation is not replayed." },
                overlay = new RenderingOverlayStatus { requestId = id, status = "interrupted", terminal = true, cleanup = "verified", reason = "Domain changed; old callback subscription no longer exists." },
                sample = new RenderingSampleStatus { requestId = id, status = "interrupted", terminal = true, cleanup = "unverified", ownership = ownership, reason = "Domain changed; original sample was not replayed." },
                export = new RenderingExportStatus { requestId = id, status = "interrupted", terminal = true, workerPending = true, ownership = ownership, reason = "Domain changed; original worker termination/publication is unknown." } };
            _receipts.Add(id, receipt); Save(); return null;
        }
        public RenderingStatus Start(RenderingScanRequest request)
        {
            if (request.authorization != null) throw new ArgumentException("Wire callers cannot supply Flow authorization.");
            RequireLifetime(request.expectedServerLifecycleId, request.serverLifecycleId);
            if (Accept(request.requestId, "scan", request) != null) return Status(request.requestId);
            try { return RenderingDiagnosticService.Start(request); } catch { _receipts.Remove(request.requestId); Save(); throw; }
        }
        public RenderingStatus Status(string id)
        {
            RenderingDiagnosticService.RequireId(id);
            try { return RenderingDiagnosticService.Status(id); }
            catch (ArgumentException) when (_receipts.TryGetValue(id, out var old) && old.kind == "scan") { return RenderingDiagnosticService.Clone(old.scan); }
        }
        public RenderingStatus Cancel(string id) { var current = Status(id); return current.terminal ? current : RenderingDiagnosticService.Cancel(id); }
        private void Completed(RenderingSnapshot snapshot)
        { if (_receipts.TryGetValue(snapshot.request.requestId, out var receipt)) { receipt.scan = snapshot.status; Save(); } }
        private void SampleCompleted(RenderingSampleStatus status)
        { if (_receipts.TryGetValue(status.requestId, out var receipt)) { receipt.sample = CompactSample(status); receipt.ownership = status.ownership; Save(); } }
        private static RenderingSampleStatus CompactSample(RenderingSampleStatus value) => new() { requestId = value.requestId, status = value.status, reason = value.reason, cleanup = value.cleanup, terminal = value.terminal, round = value.round,
            ownedObjectsReleased = value.ownedObjectsReleased, remainingOwnedObjects = value.remainingOwnedObjects,
            elapsedSeconds = value.elapsedSeconds, ownership = value.ownership, captureIds = value.captureIds, captureReports = value.captureReports, measurementCoverage = "retained receipt only; original measurement details require the verified report" };
        public RenderingOverlayStatus StartOverlay(RenderingOverlayRequest request)
        {
            if (request.schemaVersion != 1 || request.authorization != null) throw new ArgumentException("Invalid schema or wire Flow authorization.");
            RequireLifetime(request.expectedServerLifecycleId, request.serverLifecycleId);
            if (Accept(request.requestId, "overlay", request) != null) return OverlayStatus(request.requestId);
            try { return RenderingOverlayService.Start(request); } catch { _receipts.Remove(request.requestId); Save(); throw; }
        }
        public RenderingOverlayStatus OverlayStatus(string id)
        {
            RenderingDiagnosticService.RequireId(id);
            try { return RenderingOverlayService.Status(id); }
            catch (ArgumentException) when (_receipts.TryGetValue(id, out var old) && old.kind == "overlay") { return RenderingDiagnosticService.Clone(old.overlay); }
        }
        public RenderingOverlayStatus StopOverlay(string id) { var value = OverlayStatus(id); return value.terminal ? value : RenderingOverlayService.Stop(id); }
        public RenderingSampleStatus StartSample(RenderingSampleRequest request)
        {
            if (request.authorization != null) throw new ArgumentException("Wire callers cannot supply Flow authorization.");
            RequireLifetime(request.expectedServerLifecycleId, request.serverLifecycleId);
            if (Accept(request.requestId, "sample", request) != null) return SampleStatus(request.requestId);
            try { return RenderingSampleService.Start(request); } catch { _receipts.Remove(request.requestId); Save(); throw; }
        }
        public RenderingSampleStatus SampleStatus(string id)
        {
            RenderingDiagnosticService.RequireId(id);
            try { return RenderingSampleService.Status(id); }
            catch (ArgumentException) when (_receipts.TryGetValue(id, out var old) && old.kind == "sample") { return RenderingDiagnosticService.Clone(old.sample); }
        }
        public RenderingSampleStatus CancelSample(string id) { var value = SampleStatus(id); return value.terminal ? value : RenderingSampleService.Cancel(id); }
        public RenderingEvidenceLink Associate(RenderingAssociateRequest request)
        {
            if (request.schemaVersion != 1) throw new ArgumentException("Unsupported schemaVersion."); RequireLifetime(request.expectedServerLifecycleId, request.serverLifecycleId);
            var old = Accept(request.requestId, "association", request); if (old != null) return old.association ?? throw new InvalidOperationException("Original association receipt is unknown; no replay.");
            try { var result = RenderingDiagnosticService.AssociateSample(request.requestId, request.scanId, request.sampleId); _receipts[request.requestId].association = result; Save(); return result; }
            catch { _receipts.Remove(request.requestId); Save(); throw; }
        }
        private string ExportOffline(string scanId)
        { var value = Export(new RenderingExportRequest { requestId = Guid.NewGuid().ToString("D"), scanId = scanId }, false); return value.requestId; }
        public RenderingExportStatus Export(RenderingExportRequest request, bool wire)
        {
            if (request.schemaVersion != 1) throw new ArgumentException("Unsupported schemaVersion.");
            if (wire) RequireLifetime(request.expectedServerLifecycleId, request.serverLifecycleId);
            if (Accept(request.requestId, "export", request) != null) return ExportStatus(request.requestId);
            try
            {
                RenderingDiagnosticService.RequireAvailable(); var snapshot = RenderingDiagnosticService.ReportSnapshot(request.scanId);
                var status = new RenderingExportStatus { requestId = request.requestId, scanId = request.scanId, status = "writing", workerPending = true, ownership = _receipts[request.requestId].ownership };
                _receipts[request.requestId].export = status;
                var cancellation = new CancellationTokenSource(); _writerCancellation.Add(request.requestId, cancellation);
                _writers.Add(request.requestId, RenderingReportStore.WriteAsync(_project, request.requestId, snapshot, cancellation.Token, Math.Max(0, 15 - _receipts[request.requestId].clock.Elapsed.TotalSeconds))); Save(); return RenderingDiagnosticService.Clone(status);
            }
            catch
            {
                // Once dispatched, retain the original receipt even if persisting its progress fails.
                // The worker may already own a temporary file; observation must not become a replay.
                if (!_writers.ContainsKey(request.requestId)) { _receipts.Remove(request.requestId); Save(); }
                throw;
            }
        }
        public RenderingExportStatus ExportStatus(string id)
        { RenderingDiagnosticService.RequireId(id); if (!_receipts.TryGetValue(id, out var receipt) || receipt.kind != "export") throw new ArgumentException("Unknown export."); return RenderingDiagnosticService.Clone(receipt.export); }
        private void ObserveWriters()
        {
            foreach (var pair in _writers.ToArray())
            {
                if (!pair.Value.IsCompleted)
                {
                    if (_receipts[pair.Key].clock.Elapsed.TotalSeconds >= 15)
                    { var pending = _receipts[pair.Key].export; pending.status = "timedOut"; pending.terminal = true; pending.workerPending = true; pending.reason = "Original export deadline expired; in-flight IO termination remains pending."; }
                    continue;
                }
                try { var value = pair.Value.GetAwaiter().GetResult(); value.ownership = _receipts[pair.Key].ownership; _receipts[pair.Key].export = value; } // completion observed; never blocks
                catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); _receipts[pair.Key].export = new RenderingExportStatus { requestId = pair.Key, status = "failed", terminal = true, reason = error.GetType().Name, ownership = _receipts[pair.Key].ownership }; }
                _writers.Remove(pair.Key); if (_writerCancellation.TryGetValue(pair.Key, out var cancellation)) { cancellation.Dispose(); _writerCancellation.Remove(pair.Key); } Save();
            }
        }
        private object PrepareProfiler(RenderingAuthorization authorization, double seconds) => UPilotRuntimeDiagnosticsService.PreparePluginProfiler(authorization?.parentRunId ?? "", authorization?.occurrenceId ?? "", seconds);
        private RenderingProfilerObservation BeginProfiler(string title, string[] markers, double seconds, object authorization)
        {
            var lease = UPilotRuntimeDiagnosticsService.BeginPluginProfiler(new ProfilerCaptureStartPayload { title = title, markerNames = markers ?? Array.Empty<string>(), durationSec = (float)seconds, includeDefaultAiMarkers = false }, (UPilotRuntimeDiagnosticsService.PluginProfilerAuthorization)authorization);
            _captures.Add(lease.CaptureId, lease); return ObserveProfiler(lease.CaptureId);
        }
        private RenderingProfilerObservation ObserveProfiler(string id) => ProfilerValue(_captures.TryGetValue(id, out var lease) ? lease.Observe() : throw new ArgumentException("Capture is not owned by Rendering Diagnostics."));
        private RenderingProfilerObservation StopProfiler(string id) => ProfilerValue(_captures.TryGetValue(id, out var lease) ? lease.Stop() : throw new ArgumentException("Capture is not owned by Rendering Diagnostics."));
        private static RenderingProfilerObservation ProfilerValue(ProfilerCaptureResultPayload value) => new RenderingProfilerObservation { captureId = value.captureId, status = value.status, reportJson = value.jsonPath,
            terminal = value.status != "Running" && value.status != "Reporting" && !value.reportWorkerPending,
            released = value.status != "Running" && !value.reportWorkerPending, reportVerified = value.reportStatus == "verified",
            sampleCount = value.sampleCount, selectedMarkers = value.selectedMarkers.ToArray(), unavailableCounters = value.unavailableCounters.ToArray(), suppressedCounters = value.suppressedCounters.ToArray(),
            markerSummaries = value.topMarkers.Select(x => new RenderingMarkerSummary { name = x.name, unit = x.unit, sampleCount = x.sampleCount, average = x.average, p50 = x.p50, p95 = x.p95, p99 = x.p99, max = x.max }).ToArray() };
        private void Save() => SessionState.SetString(ReceiptKey, JsonUtility.ToJson(new Receipts { items = _receipts.Values.ToList() }));
        public void ServiceLifetimeChanged() { EndFrame("service_lifetime_changed"); RenderingDiagnosticService.Interrupt("service_lifetime_changed"); RenderingOverlayService.StopAll("service_lifetime_changed"); RenderingSampleService.CancelActive("service_lifetime_changed"); CancelWriters(); }
        public void Dispose()
        {
            if (_disposed) return; Shutdown(); ObserveWriters(); _disposed = true; EditorApplication.update -= ObserveWriters;
            RenderingDiagnosticService.Completed -= Completed; RenderingSampleService.Completed -= SampleCompleted; RenderingDiagnosticService.AdmissionFailure = null; RenderingDiagnosticService.CaptureOwner = null;
            RenderingDiagnosticService.RemainingOwnerMilliseconds = null;
            RenderingDiagnosticService.CaptureRelease = null;
            RenderingProfilerAccess.Prepare = null; RenderingProfilerAccess.Begin = null; RenderingProfilerAccess.Observe = null; RenderingProfilerAccess.Stop = null; RenderingProfilerAccess.ListMarkers = null; RenderingDiagnosticsWindow.Export = null; RenderingDiagnosticsWindow.Associate = null;
        }
    }
    [InitializeOnLoad] internal static class RenderingBootstrap
    {
        private static RenderingIntegration _module; private static IDisposable _registration, _lifecycle; private static string _lifetime;
        static RenderingBootstrap()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            try { _module = new RenderingIntegration(); _registration = UPilotEditorExtensions.Register(_module); _lifecycle = UPilotMcpServerManager.Instance.SubscribeLifecycle(Changed, out var initial); _lifetime = initial.ServiceLifetime; EditorApplication.delayCall += Register; AssemblyReloadEvents.beforeAssemblyReload += Dispose; EditorApplication.quitting += Dispose; }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); Dispose(); }
        }
        private static void Register() => _module?.RegisterCommands(UPilotBridge.Instance);
        private static void Changed(LifecycleChanged change)
        { if (!string.IsNullOrEmpty(_lifetime) && _lifetime != change.Snapshot.ServiceLifetime) _module?.ServiceLifetimeChanged(); _lifetime = change.Snapshot.ServiceLifetime; if (change.Snapshot.State == LifecycleState.Ready) Register(); }
        private static void Dispose() { EditorApplication.delayCall -= Register; _lifecycle?.Dispose(); _lifecycle = null; _registration?.Dispose(); _registration = null; _module?.Dispose(); _module = null; }
    }
}
