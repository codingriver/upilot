using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEngine.UIElements;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Native effects and immutable credentials only. The original Core parent owns every intent/result.</summary>
    internal sealed partial class FlowUnityNativeResources : IFlowV2NativeResources, IFlowV2NativeResourceWorker, IFlowV2NativeResourceAsync, IFlowV2MethodTimingRevocation
    {
        [Serializable] internal sealed class WindowFacts { public string id, view; public bool before, requested, acquireDispatched, acquireVerified, releaseDispatched, releaseVerified; }
        [Serializable] internal sealed class Facts
        {
            public string runId = "", instanceId = "", resourceId = "", editorIdentity = "", requestKey = "";
            public string credentialPath = "", sessionId = "", title = "", manifestJson = "";
            public bool omitEmptySegment, runText;
            [System.Runtime.Serialization.OptionalField] public string verifiedLevelSpansJson, verifiedCaseSuffixSha256;
            [System.Runtime.Serialization.OptionalField] public bool diagnosticWriterSeal, scopedFlowPolicy;
            [System.Runtime.Serialization.OptionalField] public string diagnosticHeaderJson, captureVerificationMode, captureVerificationReason, policySlicesJson;
            public string evidenceKey = "", arguments = "", outputDirectory = "", snapshotId = "", jobJson = "", snapshotTargetToken = "", captureJson = "";
            public string path = "", projectRelativePath = "", kind = "", sha256 = "", artifactsJson = "", assetTransferJson = "", nativeErrorType = "", nativeErrorStack = "", nativeErrorCode = "";
            public string testOwnerJson = "", testRequestJson = "", testSourceJson = "", testOfficialGuid = "", testAdmissionId = "";
            public string testRunnerState = "unknown", testOutcome = "unknown", testDiagnostic = "";
            public bool testEditorCleanupReady, testEvidencePending, testOwnershipUnknown, testResultAuthoritative, testCancelRequested, testCancelAccepted, testNoTests;
            public bool testOwnedDiscovery, testOwnedApi, testOwnedCallback;
            [System.Runtime.Serialization.OptionalField] public string timingBinding, timingReportJson, timingSamplingStatus;
            [System.Runtime.Serialization.OptionalField] public int timingInstalledCount, timingSampleCount;
            [System.Runtime.Serialization.OptionalField] public long traceHitCount;
            [System.Runtime.Serialization.OptionalField] public string traceTarget;
            [System.Runtime.Serialization.OptionalField] public int traceRequiredCount;
            public long bytes;
            public bool terminal, verified, acquired, released, acquireDispatched, releaseDispatched, flowSnapshot, nativeCleanupVerified;
            public int nativeCleanupUnverifiedCount;
            public string[] snapshotWrittenFiles = Array.Empty<string>(), snapshotWriteDispatchedFiles = Array.Empty<string>();
            public WindowFacts[] windows = Array.Empty<WindowFacts>();
        }
        [Serializable] private sealed class Credential
        {
            public string runId, editorIdentity, requestKey, credentialPath, ownerToken;
        }
        // A private credential cache, never execution state: no intents, results, replay flags or native-job authority.
        private readonly ConcurrentDictionary<string, Credential> _credentials = new(StringComparer.Ordinal);
        private readonly Dictionary<string, UPilotSnapshotService.PreparedFlowCapture> _snapshotBindings = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, UPilotSnapshotService.FrozenFlowSnapshot> _snapshotOutputs = new(StringComparer.Ordinal);
        private readonly IFlowGizmosAccess _gizmos;
        private readonly string _projectRoot, _editorIdentity;
        private IFlowFixtureNativeResources<VisualElement> _fixtureResources;
        private IFlowFixtureNativeResources<VisualElement> FixtureResources => _fixtureResources ??=
            FlowServiceBinding.RequireService<IFlowFixtureNativeResourceServices<VisualElement>>().CreateFixtureNativeResources(_editorIdentity);
        internal UnityEngine.UIElements.VisualElement ResolveReadyUiRoot(string runId, string activationId,
            string hostFactsJson, string uiFactsJson)
        {
            FlowExecutionService.RequireMainThread();
            if (_fixtureResources == null) throw new InvalidOperationException("FLOW_UI_FIXTURE_NATIVE_LEASE_MISSING");
            return _fixtureResources.ResolveReadyRoot(runId, activationId, hostFactsJson, uiFactsJson);
        }
        internal UnityEditor.EditorWindow ResolveReadyUiHost(string runId, string activationId, string hostFactsJson, string uiFactsJson)
        {
            FlowExecutionService.RequireMainThread();
            if (!(_fixtureResources is IFlowFixtureNativeHostResources<VisualElement, UnityEditor.EditorWindow> native))
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_NATIVE_HOST_LEASE_REQUIRED");
            return native.ResolveReadyHost(runId, activationId, hostFactsJson, uiFactsJson);
        }
        private static bool IsFixture(FlowNativeResourceKind kind) => kind == FlowNativeResourceKind.Host || kind == FlowNativeResourceKind.UiSession;
        internal IFlowNativeActionBinding<VisualElement> BindReadyUiAction(string runId, string activationId,
            string hostFactsJson, string uiFactsJson, string action, string argumentsJson, Action checkOriginalOwner)
        {
            FlowExecutionService.RequireMainThread();
            if (!(_fixtureResources is IFlowFixtureNativeActionResources<VisualElement> native))
                throw new InvalidOperationException("FLOW_NATIVE_ACTION_ORIGINAL_PROVIDER_REQUIRED");
            return native.BindReadyAction(runId, activationId, hostFactsJson, uiFactsJson, action, argumentsJson, checkOriginalOwner);
        }
        internal FlowUnityNativeResources(IFlowGizmosAccess gizmos, string projectRoot, string editorIdentity)
        { _gizmos = gizmos; _projectRoot = Path.GetFullPath(projectRoot); _editorIdentity = editorIdentity; }

        private static string Encode<T>(T value)
        {
            using var stream = new MemoryStream(); new DataContractJsonSerializer(typeof(T)).WriteObject(stream, value);
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        private static T Decode<T>(string json)
        {
            FlowStepJsonCodec.ValidateArtifactJson(json);
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream);
        }
        private static string Digest(byte[] bytes)
        { using var sha = SHA256.Create(); return string.Concat(sha.ComputeHash(bytes).Select(value => value.ToString("x2", CultureInfo.InvariantCulture))); }
        private string SafePath(string path)
        {
            var full = Path.GetFullPath(path); var prefix = _projectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("FLOW_NATIVE_PATH_OUTSIDE_PROJECT");
            return full;
        }
        private void RejectReparseParents(string path)
        {
            path = SafePath(path);
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("FLOW_NATIVE_PATH_REPARSE_POINT");
            var parent = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(parent) && parent.Length >= _projectRoot.Length)
            {
                if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("FLOW_NATIVE_PATH_REPARSE_POINT");
                if (string.Equals(parent, _projectRoot, StringComparison.OrdinalIgnoreCase)) break;
                parent = Path.GetDirectoryName(parent);
            }
        }
        private static FlowNativeResourceObservation Result(Facts facts, string code = "", Exception nativeError = null)
        {
            if (!string.IsNullOrEmpty(code) && string.IsNullOrEmpty(facts.nativeErrorCode)) facts.nativeErrorCode = code;
            if (nativeError != null && string.IsNullOrEmpty(facts.nativeErrorType)) { facts.nativeErrorType = nativeError.GetType().FullName; facts.nativeErrorStack = nativeError.ToString(); }
            return new FlowNativeResourceObservation(facts.resourceId, Encode(facts), facts.terminal, facts.verified, facts.nativeErrorCode, nativeError);
        }
        private static void Identity(FlowNativeResourceRequest request, Facts facts)
        {
            if (request == null || facts == null || request.RunId != facts.runId || request.InstanceId != facts.instanceId || request.ResourceId != facts.resourceId)
                throw new InvalidDataException("FLOW_NATIVE_RESOURCE_IDENTITY_INVALID");
        }
        public FlowNativeResourceObservation Prepare(FlowNativeResourceRequest request)
        {
            FlowExecutionService.RequireMainThread();
            if (IsFixture(request.Kind)) return FixtureResources.Prepare(request);
            if (request.Kind == FlowNativeResourceKind.UnityTestRun) return PrepareUnityTest(request);
            if (request.Kind == FlowNativeResourceKind.Workspace) return PrepareWorkspace(request);
            var facts = new Facts { runId = request.RunId, instanceId = request.InstanceId, resourceId = request.ResourceId, editorIdentity = _editorIdentity };
            switch (request.Kind)
            {
                case FlowNativeResourceKind.Capture:
                {
                    var payload = FlowCapabilityJson.Object(request.PayloadJson, "credentialPath", "title", "outputDirectory", "segmentPolicy", "sealPolicy");
                    string policy = FlowCapabilityJson.String(payload, "sealPolicy", "full");
                    if (policy != "full" && policy != "writerIfOwned" && policy != "casePolicy") throw new InvalidDataException("FLOW_CAPTURE_SEAL_POLICY");
                    facts.scopedFlowPolicy = policy == "casePolicy"; facts.diagnosticWriterSeal = policy != "full";
                    facts.credentialPath = SafePath(FlowCapabilityJson.String(payload, "credentialPath", required: true));
                    facts.runText = FlowCapabilityJson.String(payload, "segmentPolicy", "always") == "runText";
                    facts.omitEmptySegment = FlowCapabilityJson.String(payload, "segmentPolicy", "always") == "onMessage";
                    facts.title = FlowCapabilityJson.String(payload, "title", "Flow " + request.RunId);
                    facts.outputDirectory = FlowCapabilityJson.String(payload, "outputDirectory", "");
                    facts.requestKey = "flow:" + request.RunId + ":" + request.ResourceId; break;
                }
                case FlowNativeResourceKind.Snapshot:
                {
                    var payload = FlowCapabilityJson.Object(request.PayloadJson, "evidenceKey", "arguments", "reportDirectory", "evidenceDirectory");
                    facts.evidenceKey = FlowCapabilityJson.String(payload, "evidenceKey", required: true);
                    facts.arguments = FlowCapabilityJson.String(payload, "arguments", required: true);
                    var options = FlowSnapshotEvidence.Parse(facts.arguments);
                    facts.requestKey = FlowSnapshotEvidence.RequestKey(request.RunId, request.InstanceId, facts.evidenceKey);
                    var directory = FlowCapabilityJson.String(payload, "reportDirectory", required: true);
                    string evidenceDirectory = FlowCapabilityJson.String(payload, "evidenceDirectory", "");
                    facts.outputDirectory = SafePath(Path.Combine(string.IsNullOrEmpty(evidenceDirectory) ? Path.Combine(directory, "snapshots") : evidenceDirectory,
                        facts.requestKey.Substring("step:".Length)));
                    options.capture.requestKey = facts.requestKey; options.capture.outputDirectory = facts.outputDirectory;
                    var binding = UPilotSnapshotApiV1.PrepareForFlow(options.capture);
                    facts.snapshotTargetToken = binding.token; facts.captureJson = binding.requestJson; facts.snapshotId = binding.snapshotId; facts.flowSnapshot = true;
                    _snapshotBindings.Add(binding.token, binding); break;
                }
                case FlowNativeResourceKind.Gizmos:
                {
                    var payload = FlowCapabilityJson.Object(request.PayloadJson, "scene", "game", "enabled");
                    bool scene = FlowCapabilityJson.Boolean(payload, "scene"), game = FlowCapabilityJson.Boolean(payload, "game");
                    bool enabled = FlowCapabilityJson.Boolean(payload, "enabled");
                    if (_gizmos == null) throw new InvalidOperationException("FLOW_GIZMOS_ACCESS_UNAVAILABLE");
                    facts.windows = _gizmos.Find(scene, game).Select(window => new WindowFacts { id = window.id, view = window.view,
                        before = _gizmos.Read(window), requested = enabled }).ToArray();
                    if (facts.windows.Select(window => window.id).Distinct(StringComparer.Ordinal).Count() != facts.windows.Length)
                        throw new InvalidDataException("FLOW_GIZMOS_IDENTITY_AMBIGUOUS");
                    break;
                }
                case FlowNativeResourceKind.AssetTransfer:
                {
                    var payload = FlowCapabilityJson.Object(request.PayloadJson, "sourcePath", "destinationPath", "move", "expectedGuid");
                    var frozen = UPilotAssetTransferService.FreezeFlowTransfer(_projectRoot,
                        FlowCapabilityJson.String(payload, "sourcePath", required: true),
                        FlowCapabilityJson.String(payload, "destinationPath", required: true),
                        FlowCapabilityJson.Boolean(payload, "move"), FlowCapabilityJson.String(payload, "expectedGuid"),
                        request.RunId + ":" + request.InstanceId + ":" + request.ResourceId);
                    facts.assetTransferJson = Encode(frozen); break;
                }
                case FlowNativeResourceKind.MethodTrace:
                case FlowNativeResourceKind.MethodTiming:
                    facts.timingBinding = PrepareMethodTiming(request).Identity;
                    break;
                case FlowNativeResourceKind.Artifact:
                {
                    var payload = FlowCapabilityJson.Object(request.PayloadJson, "kind", "path", "content", "sha256");
                    facts.path = SafePath(FlowCapabilityJson.String(payload, "path", required: true));
                    facts.kind = FlowCapabilityJson.String(payload, "kind", required: true);
                    byte[] content = new UTF8Encoding(false, true).GetBytes(FlowCapabilityJson.String(payload, "content"));
                    facts.sha256 = Digest(content); facts.bytes = content.LongLength;
                    string expected = FlowCapabilityJson.String(payload, "sha256", facts.sha256);
                    if (expected != facts.sha256) throw new InvalidDataException("FLOW_ARTIFACT_CONTENT_MISMATCH");
                    break;
                }
                default: throw new InvalidDataException("FLOW_NATIVE_RESOURCE_KIND_UNSUPPORTED");
            }
            return Result(facts);
        }
        public FlowNativeResourceObservation Observe(FlowNativeResourceRequest request, string ownedFactsJson)
        {
            FlowExecutionService.RequireMainThread();
            if (IsFixture(request.Kind)) return FixtureResources.Observe(request, ownedFactsJson);
            if (request.Kind == FlowNativeResourceKind.UnityTestRun) return ObserveUnityTest(request, ownedFactsJson);
            if (request.Kind == FlowNativeResourceKind.Workspace) return Result(Decode<Facts>(ownedFactsJson));
            var facts = Decode<Facts>(ownedFactsJson); Identity(request, facts);
            if (request.Kind == FlowNativeResourceKind.Capture && !string.IsNullOrEmpty(facts.sessionId))
            {
                var manifest = ObserveCapture(facts); facts.terminal = !manifest.active && manifest.finishedAtUtcMs > 0;
                facts.manifestJson = JsonUtility.ToJson(manifest); // Frozen here; file verification is an original-slot worker operation.
            }
            else if (request.Kind == FlowNativeResourceKind.Snapshot && !string.IsNullOrEmpty(facts.snapshotId))
            {
                if (facts.flowSnapshot) return Result(facts); // Only the original owner commits immutable native/worker results.
                var result = UPilotSnapshotApiV1.Status(facts.snapshotId); var job = result.job;
                if (!result.ok || job == null || job.snapshotId != facts.snapshotId || job.requestKey != facts.requestKey
                    || !string.Equals(Path.GetFullPath(job.outputDirectory), facts.outputDirectory, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("FLOW_SNAPSHOT_IDENTITY_INVALID");
                string current = JsonUtility.ToJson(job);
                if (facts.verified && current != facts.jobJson) throw new InvalidDataException("FLOW_SNAPSHOT_VERIFIED_FACTS_CHANGED");
                facts.jobJson = current; facts.terminal = job.terminal;
            }
            if (request.Kind == FlowNativeResourceKind.AssetTransfer)
            {
                var frozen = Decode<UPilotAssetTransferService.FrozenFlowTransfer>(facts.assetTransferJson);
                if (frozen.imported) UPilotAssetTransferService.RequireFlowDatabase(frozen);
            }
            else if (request.Kind == FlowNativeResourceKind.Gizmos)
            {
                foreach (var window in facts.windows)
                {
                    var live = ExactWindow(window);
                    bool expected = window.releaseVerified ? window.before : window.acquireVerified ? window.requested : window.before;
                    if (_gizmos.Read(live) != expected) throw new InvalidDataException("FLOW_GIZMOS_READBACK_CHANGED");
                }
            }
            return Result(facts);
        }
        private IFlowGizmosWindow ExactWindow(WindowFacts target)
        {
            var matches = _gizmos.Find(target.view == "scene", target.view == "game")
                .Where(window => window.id == target.id && window.view == target.view).ToArray();
            if (matches.Length != 1) throw new InvalidDataException("FLOW_GIZMOS_TARGET_STALE");
            return matches[0];
        }
        internal void ReleaseHardResetResources()
        {
            FlowExecutionService.RequireMainThread();
            ReleaseCapturedLease();
            _credentials.Clear();
            _snapshotBindings.Clear();
        }
        private Credential RequireCredential(Facts facts)
        {
            if (!_credentials.TryGetValue(facts.credentialPath, out var credential) || credential.runId != facts.runId
                || credential.requestKey != facts.requestKey || credential.editorIdentity != facts.editorIdentity)
                throw new InvalidDataException("FLOW_CAPTURE_CREDENTIAL_NOT_PREPARED");
            return credential;
        }
        private ConsoleCaptureManifest ObserveCapture(Facts facts)
        {
            var credential = RequireCredential(facts); var result = UPilotConsoleCaptureApi.Status(facts.sessionId); var manifest = result.session;
            if (!result.ok || manifest == null || manifest.sessionId != facts.sessionId || manifest.ownerId != facts.runId
                || manifest.requestKey != facts.requestKey || !string.Equals(manifest.ownerTokenSha256, Digest(Encoding.UTF8.GetBytes(credential.ownerToken)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("FLOW_CAPTURE_IDENTITY_INVALID");
            return manifest;
        }
        public FlowNativeResourceObservation ExecuteCommitted(FlowCommittedResourcePhase phase, Action checkOriginalOwner)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            checkOriginalOwner(); FlowExecutionService.RequireMainThread(); var request = phase.Resource;
            if (IsFixture(request.Kind)) return FixtureResources.ExecuteCommitted(phase, checkOriginalOwner);
            if (request.Kind == FlowNativeResourceKind.Workspace) return ExecuteWorkspaceImport(phase, checkOriginalOwner);
            var facts = Decode<Facts>(phase.OwnedFactsJson); Identity(request, facts);
            if (string.IsNullOrWhiteSpace(phase.TicketId)) throw new InvalidDataException("FLOW_NATIVE_COMMITTED_TICKET_REQUIRED");
            if (request.Kind == FlowNativeResourceKind.MethodTiming || request.Kind == FlowNativeResourceKind.MethodTrace)
                return ExecuteMethodTiming(phase, facts, checkOriginalOwner);
            if (request.Kind == FlowNativeResourceKind.AssetTransfer)
            {
                if (phase.Operation != FlowNativeResourceOperation.Import) throw new InvalidDataException("FLOW_ASSET_TRANSFER_WORKER_REQUIRED");
                var frozen = Decode<UPilotAssetTransferService.FrozenFlowTransfer>(facts.assetTransferJson);
                try { UPilotAssetTransferService.ImportFlowTransfer(frozen, checkOriginalOwner); }
                catch (Exception error)
                {
                    facts.assetTransferJson = Encode(frozen); facts.nativeErrorType = error.GetType().FullName; facts.nativeErrorStack = error.ToString();
                    return Result(facts, "FLOW_ASSET_TRANSFER_IMPORT_UNVERIFIED", error);
                }
                facts.assetTransferJson = Encode(frozen); return Result(facts);
            }
            if (request.Kind == FlowNativeResourceKind.Capture)
            {
                try
                {
                var credential = phase.Operation == FlowNativeResourceOperation.Release && !_credentials.ContainsKey(facts.credentialPath)
                    ? ReadReleaseCredential(facts.credentialPath, facts.runId, facts.requestKey, checkOriginalOwner) : RequireCredential(facts);
                if (phase.Operation == FlowNativeResourceOperation.Acquire)
                {
                    if (!string.IsNullOrEmpty(facts.sessionId)) throw new InvalidDataException("FLOW_CAPTURE_ACQUIRE_NOT_REPLAYABLE");
                    checkOriginalOwner();
                    var blocked = RegisterCaptureIntent(facts);
                    if (blocked != null) return blocked;
                    facts.acquireDispatched = true;
                    var result = UPilotConsoleCaptureApi.Start(new ConsoleCaptureStartPayload { title = facts.title, ownerId = facts.runId,
                        ownerToken = credential.ownerToken, requestKey = facts.requestKey, path = facts.outputDirectory,
                        runText = facts.runText, diagnosticWriterSeal = facts.diagnosticWriterSeal, scopedFlowPolicy = facts.scopedFlowPolicy, appendSessionDirectory = !facts.runText && !string.IsNullOrEmpty(facts.outputDirectory),
                        compactFlowArtifacts = !string.IsNullOrEmpty(facts.outputDirectory), omitEmptySegment = facts.omitEmptySegment }, "Flow");
                    if (result?.errorCode == ConsoleCaptureResult.Occupied && result.session?.active == true && result.session.requestKey != facts.requestKey)
                    {
                        ForgetCaptureIntent(facts);
                        return OccupiedCapture(facts, result.session, result.error);
                    }
                    if (result?.ok != true || string.IsNullOrEmpty(result.session?.sessionId))
                        throw new InvalidDataException("FLOW_CAPTURE_START_UNCONFIRMED: " + result?.error);
                    facts.sessionId = result.session.sessionId; facts.acquired = true;
                    ObserveCapture(facts); RecordCaptureIntent(facts);
                }
                else if (phase.Operation == FlowNativeResourceOperation.Release)
                {
                    // The original acquisition error stays on the Case record, not on this new release receipt.
                    facts.nativeErrorCode = facts.nativeErrorType = facts.nativeErrorStack = "";
                    if (string.IsNullOrEmpty(facts.sessionId))
                    {
                        if (!facts.acquireDispatched) throw new InvalidDataException("FLOW_CAPTURE_ACQUIRE_NOT_DISPATCHED");
                        var active = UPilotConsoleCaptureApi.Status(null).session;
                        if (active?.active != true || !MatchesCapture(credential, active)) throw new InvalidDataException("FLOW_CAPTURE_ORIGINAL_SESSION_UNCONFIRMED");
                        facts.sessionId = active.sessionId; facts.acquired = true;
                    }
                    _credentials[facts.credentialPath] = credential;
                    var original = ObserveCapture(facts); checkOriginalOwner(); facts.releaseDispatched = true;
                    // A human may have sealed this exact session before the original Flow reaches Finally.
                    if (!original.ManuallyPreempted || original.active || original.finishedAtUtcMs <= 0)
                        StopExactCapture(facts.sessionId, credential);
                    facts.released = true;
                    ForgetCaptureIntent(facts);
                }
                else throw new InvalidDataException("FLOW_CAPTURE_OPERATION_UNSUPPORTED");
                return Result(facts);
                }
                catch (Exception error)
                {
                    facts.nativeErrorType = error.GetType().FullName; facts.nativeErrorStack = error.ToString();
                    return Result(facts, "FLOW_CAPTURE_NATIVE_UNVERIFIED", error);
                }
            }
            if (request.Kind == FlowNativeResourceKind.Snapshot)
            {
                if (!facts.flowSnapshot || phase.Operation != FlowNativeResourceOperation.Release)
                    throw new InvalidDataException("FLOW_SNAPSHOT_ASYNC_NATIVE_PHASE_REQUIRED");
                checkOriginalOwner(); facts.releaseDispatched = true;
                // The original slot has already observed actual native Task termination before release can enter.
                _snapshotOutputs.TryRemove(facts.snapshotTargetToken, out _);
                facts.terminal = true;
                if (facts.acquireDispatched && (!facts.nativeCleanupVerified || !_snapshotBindings.TryGetValue(facts.snapshotTargetToken, out var originalBinding)
                    || originalBinding.nativeOwnership == null || originalBinding.nativeOwnership.cleanupFailure != null))
                {
                    facts.released = facts.verified = false;
                    return Result(facts, "FLOW_SNAPSHOT_TEMPORARY_RESOURCES_UNVERIFIED");
                }
                facts.released = facts.verified = true;
                return Result(facts);
            }
            if (request.Kind == FlowNativeResourceKind.Gizmos)
            {
                if (phase.Operation != FlowNativeResourceOperation.Acquire && phase.Operation != FlowNativeResourceOperation.Release)
                    throw new InvalidDataException("FLOW_GIZMOS_OPERATION_UNSUPPORTED");
                try
                {
                    if (phase.Operation == FlowNativeResourceOperation.Acquire)
                        foreach (var original in facts.windows)
                            if (_gizmos.Read(ExactWindow(original)) != original.before)
                                throw new InvalidDataException("FLOW_GIZMOS_BASELINE_CHANGED");
                    foreach (var target in facts.windows)
                    {
                        if (phase.Operation == FlowNativeResourceOperation.Release && !target.acquireDispatched)
                        { target.releaseVerified = true; continue; }
                        var live = ExactWindow(target); bool current = _gizmos.Read(live);
                        if (phase.Operation == FlowNativeResourceOperation.Release && current == target.before)
                        { target.releaseVerified = true; continue; }
                        bool expected = phase.Operation == FlowNativeResourceOperation.Acquire ? target.before : target.requested;
                        if (current != expected) throw new InvalidDataException("FLOW_GIZMOS_BASELINE_CHANGED");
                        checkOriginalOwner(); live = ExactWindow(target);
                        if (_gizmos.Read(live) != expected) throw new InvalidDataException("FLOW_GIZMOS_BASELINE_CHANGED");
                        if (phase.Operation == FlowNativeResourceOperation.Acquire) target.acquireDispatched = facts.acquireDispatched = true;
                        else target.releaseDispatched = facts.releaseDispatched = true;
                        bool desired = phase.Operation == FlowNativeResourceOperation.Acquire ? target.requested : target.before;
                        _gizmos.Set(live, desired);
                        if (_gizmos.Read(live) != desired) throw new InvalidDataException("FLOW_GIZMOS_SET_UNVERIFIED");
                        if (phase.Operation == FlowNativeResourceOperation.Acquire) target.acquireVerified = true;
                        else target.releaseVerified = true;
                    }
                    facts.acquired = facts.windows.Any(window => window.acquireDispatched);
                    facts.released = phase.Operation == FlowNativeResourceOperation.Release && facts.windows.All(window => window.releaseVerified);
                    facts.terminal = facts.released; facts.verified = phase.Operation == FlowNativeResourceOperation.Acquire
                        ? facts.windows.All(window => window.acquireVerified) : facts.released;
                    return Result(facts);
                }
                catch (Exception failure)
                {
                    // Return exact partial facts to the parent; no later Set runs after the first failure.
                    facts.acquired = facts.windows.Any(window => window.acquireDispatched); facts.verified = false;
                    return Result(facts, phase.Operation == FlowNativeResourceOperation.Acquire
                        ? "FLOW_GIZMOS_PARTIAL_ACQUIRE_UNVERIFIED" : "FLOW_GIZMOS_PARTIAL_RELEASE_UNVERIFIED", failure);
                }
            }
            throw new InvalidDataException("FLOW_NATIVE_WORKER_OPERATION_REQUIRED");
        }
        public async Task<FlowNativeResourceObservation> ExecuteCommittedAsync(FlowCommittedResourcePhase phase, Action checkOriginalOwner,
            Action checkOwnedRelease, Action checkOriginalWorkerOwner = null, Action checkOriginalActionAdmission = null)
        {
            if (phase.Resource.Kind == FlowNativeResourceKind.Capture && phase.Operation == FlowNativeResourceOperation.Release)
                return await ReleaseFlowTextAsync(phase, checkOriginalOwner, checkOriginalWorkerOwner);
            if (phase.Resource.Kind == FlowNativeResourceKind.UnityTestRun)
                return await ExecuteUnityTestAsync(phase, checkOriginalOwner, checkOriginalWorkerOwner, checkOriginalActionAdmission);
            return await ExecuteCommittedNativeCoreAsync(phase, checkOriginalOwner, checkOwnedRelease);
        }
        private async Task<FlowNativeResourceObservation> ExecuteCommittedNativeCoreAsync(FlowCommittedResourcePhase phase, Action checkOriginalOwner, Action checkOwnedRelease)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            checkOriginalOwner(); FlowExecutionService.RequireMainThread(); var request = phase.Resource;
            if (IsFixture(request.Kind)) return FixtureResources.ExecuteCommitted(phase, checkOriginalOwner);
            var facts = Decode<Facts>(phase.OwnedFactsJson); Identity(request, facts);
            if (request.Kind != FlowNativeResourceKind.Snapshot || phase.Operation != FlowNativeResourceOperation.Acquire || !facts.flowSnapshot
                || string.IsNullOrWhiteSpace(phase.TicketId) || facts.acquireDispatched)
                throw new InvalidDataException("FLOW_SNAPSHOT_NATIVE_PHASE_INVALID");
            if (!_snapshotBindings.TryGetValue(facts.snapshotTargetToken, out var binding) || binding.requestJson != facts.captureJson || binding.snapshotId != facts.snapshotId)
                throw new InvalidDataException("FLOW_SNAPSHOT_ORIGINAL_BINDING_MISSING");
            try
            {
                checkOriginalOwner(); facts.acquireDispatched = true;
                var output = await UPilotSnapshotApiV1.CapturePreparedForFlowAsync(binding, facts.captureJson, checkOriginalOwner, checkOwnedRelease);
                checkOriginalOwner(); FlowExecutionService.RequireMainThread();
                if (!_snapshotOutputs.TryAdd(facts.snapshotTargetToken, output)) throw new InvalidDataException("FLOW_SNAPSHOT_NATIVE_CAPTURE_NOT_REPLAYABLE");
                facts.jobJson = output.jobJson; facts.nativeCleanupVerified = binding.nativeOwnership != null && binding.nativeOwnership.cleanupFailure == null;
                facts.nativeCleanupUnverifiedCount = binding.nativeOwnership?.unverifiedReleases.Count ?? 0; facts.acquired = facts.terminal = true; return Result(facts);
            }
            catch (Exception error)
            {
                facts.nativeCleanupVerified = binding.nativeOwnership != null && binding.nativeOwnership.cleanupFailure == null;
                facts.nativeCleanupUnverifiedCount = binding.nativeOwnership?.unverifiedReleases.Count ?? 0;
                facts.nativeErrorType = error.GetType().FullName; facts.nativeErrorStack = error.ToString();
                return Result(facts, "FLOW_SNAPSHOT_NATIVE_UNVERIFIED", error);
            }
        }
        public FlowNativeResourceObservation ExecuteFrozen(FlowCommittedResourcePhase phase, Action checkOriginalOwner)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            checkOriginalOwner();
            if (phase.Resource.Kind == FlowNativeResourceKind.Workspace) return ExecuteWorkspaceDisk(phase, checkOriginalOwner);
            // Called by the original SuiteStorageWork native stage. No Unity, Session, service, native setter or parent writes here.
            var request = phase.Resource; var facts = Decode<Facts>(phase.OwnedFactsJson); Identity(request, facts);
            if (string.IsNullOrWhiteSpace(phase.TicketId)) throw new InvalidDataException("FLOW_NATIVE_COMMITTED_TICKET_REQUIRED");
            if (request.Kind == FlowNativeResourceKind.AssetTransfer)
            {
                var frozen = Decode<UPilotAssetTransferService.FrozenFlowTransfer>(facts.assetTransferJson);
                try
                {
                    if (phase.Operation == FlowNativeResourceOperation.Prepare) UPilotAssetTransferService.PrepareFlowTransferDisk(frozen, checkOriginalOwner);
                    else if (phase.Operation == FlowNativeResourceOperation.Acquire) UPilotAssetTransferService.StageFlowTransfer(frozen, checkOriginalOwner);
                    else if (phase.Operation == FlowNativeResourceOperation.Verify) UPilotAssetTransferService.VerifyFlowTransferDisk(frozen, checkOriginalOwner);
                    else throw new InvalidDataException("FLOW_ASSET_TRANSFER_WORKER_OPERATION_INVALID");
                }
                catch (Exception error)
                {
                    facts.assetTransferJson = Encode(frozen); facts.nativeErrorType = error.GetType().FullName; facts.nativeErrorStack = error.ToString();
                    return Result(facts, "FLOW_ASSET_TRANSFER_FILE_UNVERIFIED", error);
                }
                facts.assetTransferJson = Encode(frozen); facts.acquired = frozen.staged;
                facts.terminal = facts.verified = frozen.verified; return Result(facts);
            }
            if (request.Kind == FlowNativeResourceKind.Capture && (phase.Operation == FlowNativeResourceOperation.Prepare || phase.Operation == FlowNativeResourceOperation.Observe))
            {
                RejectReparseParents(facts.credentialPath); Credential credential;
                if (File.Exists(facts.credentialPath))
                {
                    var json = new UTF8Encoding(false, true).GetString(ReadBounded(facts.credentialPath, 16384, checkOriginalOwner));
                    var root = FlowCapabilityJson.Object(json, "runId", "editorIdentity", "requestKey", "credentialPath", "ownerToken");
                    foreach (var field in new[] { "runId", "editorIdentity", "requestKey", "credentialPath", "ownerToken" }) FlowCapabilityJson.String(root, field, required: true);
                    credential = Decode<Credential>(json);
                }
                else
                {
                    if (phase.Operation == FlowNativeResourceOperation.Observe || facts.acquired || !string.IsNullOrEmpty(facts.sessionId))
                        throw new InvalidDataException("FLOW_CAPTURE_EXISTING_CREDENTIAL_MISSING");
                    credential = new Credential { runId = facts.runId, editorIdentity = facts.editorIdentity, requestKey = facts.requestKey,
                        credentialPath = facts.credentialPath, ownerToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N") };
                    byte[] bytes = new UTF8Encoding(false, true).GetBytes(Encode(credential));
                    WriteNewFrozen(facts.credentialPath, bytes, checkOriginalOwner);
                    byte[] actual = ReadBounded(facts.credentialPath, 16384, checkOriginalOwner);
                    if (!actual.SequenceEqual(bytes)) throw new InvalidDataException("FLOW_CAPTURE_CREDENTIAL_READBACK_MISMATCH");
                    credential = Decode<Credential>(new UTF8Encoding(false, true).GetString(actual));
                }
                if (credential.runId != facts.runId || credential.editorIdentity != facts.editorIdentity || credential.requestKey != facts.requestKey
                    || credential.credentialPath != facts.credentialPath || credential.ownerToken?.Length != 64)
                    throw new InvalidDataException("FLOW_CAPTURE_CREDENTIAL_IDENTITY_INVALID");
                checkOriginalOwner(); _credentials[facts.credentialPath] = credential;
                return Result(facts); // No token, start/stop intent or native outcome is written into the public observation.
            }
            if (request.Kind == FlowNativeResourceKind.Artifact && phase.Operation == FlowNativeResourceOperation.Acquire)
            {
                RejectReparseParents(facts.path);
                var payload = FlowCapabilityJson.Object(request.PayloadJson, "kind", "path", "content", "sha256");
                byte[] bytes = new UTF8Encoding(false, true).GetBytes(FlowCapabilityJson.String(payload, "content"));
                if (Digest(bytes) != facts.sha256 || bytes.LongLength != facts.bytes || SafePath(FlowCapabilityJson.String(payload, "path", required: true)) != facts.path)
                    throw new InvalidDataException("FLOW_ARTIFACT_FROZEN_CONTENT_MISMATCH");
                WriteNewFrozen(facts.path, bytes, checkOriginalOwner);
                var actual = MetadataFrozen(facts.kind, facts.path, checkOriginalOwner);
                if (actual.bytes != facts.bytes || actual.sha256 != facts.sha256) throw new InvalidDataException("FLOW_ARTIFACT_READBACK_MISMATCH");
                facts.projectRelativePath = actual.projectRelativePath;
                facts.acquired = facts.terminal = facts.verified = true; return Result(facts);
            }
            if (phase.Operation == FlowNativeResourceOperation.Verify && request.Kind == FlowNativeResourceKind.Snapshot)
            {
                if (facts.flowSnapshot)
                {
                    // 文件校验不能代替原生资源释放；失败截图但清理完成时仍可保存诊断证据。
                    if (!facts.nativeCleanupVerified)
                    {
                        facts.verified = false;
                        return Result(facts, "FLOW_SNAPSHOT_TEMPORARY_RESOURCES_UNVERIFIED");
                    }
                    try
                    {
                        if (!_snapshotOutputs.TryGetValue(facts.snapshotTargetToken, out var output) || output.snapshotId != facts.snapshotId
                            || output.requestJson != facts.captureJson || output.jobJson != facts.jobJson || output.outputDirectory != facts.outputDirectory)
                            throw new InvalidDataException("FLOW_SNAPSHOT_FROZEN_PIXELS_MISSING");
                        var pending = Decode<SnapshotJobPayload>(output.jobJson);
                        if (!pending.terminal || pending.artifacts.Count != output.files.Length)
                            throw new InvalidDataException("FLOW_SNAPSHOT_CAPTURE_UNVERIFIED");
                        var written = new List<string>();
                        for (int index = 0; index < output.files.Length; index++)
                        {
                            checkOriginalOwner(); var file = output.files[index]; var artifact = pending.artifacts[index];
                            if (file.path != artifact.path || file.bytes != artifact.bytes) throw new InvalidDataException("FLOW_SNAPSHOT_FILE_IDENTITY_INVALID");
                            // FastCapture already saved and closed the image. This phase only verifies evidence.
                            written.Add(file.path); facts.snapshotWrittenFiles = written.ToArray();
                            var actual = MetadataFrozen("snapshot.file", file.path, checkOriginalOwner);
                            if (actual.bytes != artifact.bytes) throw new InvalidDataException("FLOW_SNAPSHOT_FILE_READBACK_MISMATCH");
                            artifact.sha256 = actual.sha256;
                        }
                        pending.persistenceStatus = "pending"; pending.snapshotSequence = 1; pending.phase = "completed";
                        byte[] manifest = Encoding.UTF8.GetBytes(Encode(pending));
                        checkOriginalOwner(); facts.snapshotWriteDispatchedFiles = facts.snapshotWriteDispatchedFiles.Concat(new[] { pending.manifestPath }).ToArray();
                        WriteNewFrozen(SafePath(pending.manifestPath), manifest, checkOriginalOwner);
                        written.Add(pending.manifestPath); facts.snapshotWrittenFiles = written.ToArray();
                        var manifestMetadata = MetadataFrozen("snapshot.manifest", pending.manifestPath, checkOriginalOwner);
                        if (manifestMetadata.bytes != manifest.LongLength || manifestMetadata.sha256 != Digest(manifest)) throw new InvalidDataException("FLOW_SNAPSHOT_MANIFEST_READBACK_MISMATCH");
                        pending.manifestBytes = manifestMetadata.bytes; pending.manifestSha256 = manifestMetadata.sha256; pending.persistenceStatus = "verified";
                        facts.jobJson = Encode(pending);
                        var verifiedFiles = FlowSnapshotEvidence.VerifyFilesFrozen(pending, null, (kind, path) => MetadataFrozen(kind, path, checkOriginalOwner), checkOriginalOwner);
                        facts.artifactsJson = Encode(verifiedFiles); facts.terminal = facts.verified = true;
                        _snapshotOutputs.TryRemove(facts.snapshotTargetToken, out _); return Result(facts);
                    }
                    catch (Exception error)
                    { facts.nativeErrorType = error.GetType().FullName; facts.nativeErrorStack = error.ToString(); return Result(facts, "FLOW_SNAPSHOT_FILES_UNVERIFIED", error); }
                }
                var job = Decode<SnapshotJobPayload>(facts.jobJson);
                if (job.snapshotId != facts.snapshotId || job.requestKey != facts.requestKey || !job.terminal)
                    throw new InvalidDataException("FLOW_SNAPSHOT_IDENTITY_INVALID");
                var artifacts = FlowSnapshotEvidence.VerifyFilesFrozen(job, null, (kind, path) => MetadataFrozen(kind, path, checkOriginalOwner), checkOriginalOwner);
                facts.artifactsJson = Encode(artifacts); facts.terminal = facts.verified = true; return Result(facts);
            }
            if (phase.Operation == FlowNativeResourceOperation.Verify && request.Kind == FlowNativeResourceKind.Capture)
            {
                var manifest = Decode<ConsoleCaptureManifest>(facts.manifestJson);
                if (manifest.sessionId != facts.sessionId || manifest.requestKey != facts.requestKey || manifest.ownerId != facts.runId)
                    throw new InvalidDataException("FLOW_CAPTURE_IDENTITY_INVALID");
                // The public VerifyStoppedAsync / explicit audit never supplies this ephemeral native proof.
                var seal = facts.diagnosticWriterSeal && !manifest.ManuallyPreempted ? UPilotConsoleCaptureService.OriginalWriterSeal(facts.sessionId) : null;
                facts.captureVerificationMode = "fullReadback";
                facts.captureVerificationReason = manifest.ManuallyPreempted ? "manualStop" : !facts.diagnosticWriterSeal ? "auditRequested" : seal == null ? "noOwnedReceipt" : "fileChanged";
                void AcceptHeaders(FlowCaptureWriterHeaders headers, bool readBack)
                {
                    // A strict fallback may project headers, but never invent scoped hashes or authorize writer evidence.
                    if (!readBack || !facts.scopedFlowPolicy) facts.diagnosticHeaderJson = Encode(headers);
                    if (readBack) return;
                    facts.captureVerificationMode = "writerReceipt";
                    facts.captureVerificationReason = seal.AfterHandoff ? "ownedHandoff" : "liveWriter";
                    if (seal.PolicySlices != null) facts.policySlicesJson = Encode(seal.PolicySlices);
                }
                var artifacts = UPilotCaptureFileVerifier.VerifyStoppedFilesFrozen(manifest, facts.manifestJson,
                    _projectRoot, null, System.Threading.CancellationToken.None, checkOriginalOwner, (spans, suffix) => {
                        facts.verifiedLevelSpansJson = spans == null ? null : Encode(spans);
                        facts.verifiedCaseSuffixSha256 = suffix;
                    }, seal, facts.diagnosticWriterSeal && !manifest.ManuallyPreempted ? AcceptHeaders : (Action<FlowCaptureWriterHeaders, bool>)null, facts.captureVerificationReason);
                facts.artifactsJson = Encode(artifacts); facts.terminal = facts.verified = true;
                return Result(facts);
            }
            throw new InvalidDataException("FLOW_NATIVE_WORKER_OPERATION_UNSUPPORTED");
        }
        private static byte[] ReadBounded(string path, int maximumBytes, Action checkOriginalOwner)
        {
            checkOriginalOwner();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > maximumBytes) throw new InvalidDataException("FLOW_NATIVE_DOCUMENT_TOO_LARGE");
            using var result = new MemoryStream(); byte[] buffer = new byte[4096]; int count;
            while (true)
            {
                checkOriginalOwner(); count = stream.Read(buffer, 0, buffer.Length); if (count == 0) break;
                if (result.Length + count > maximumBytes) throw new InvalidDataException("FLOW_NATIVE_DOCUMENT_TOO_LARGE");
                result.Write(buffer, 0, count);
            }
            checkOriginalOwner(); return result.ToArray();
        }
        private void WriteNewFrozen(string path, byte[] bytes, Action checkOriginalOwner)
        {
            checkOriginalOwner(); RejectReparseParents(path);
            checkOriginalOwner(); Directory.CreateDirectory(Path.GetDirectoryName(path));
            checkOriginalOwner();
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            for (int offset = 0; offset < bytes.Length; offset += 65536)
            {
                checkOriginalOwner(); stream.Write(bytes, offset, Math.Min(65536, bytes.Length - offset));
            }
            checkOriginalOwner(); stream.Flush(true); checkOriginalOwner();
        }
        private FlowReportArtifact MetadataFrozen(string kind, string path, Action checkOriginalOwner)
        {
            checkOriginalOwner(); path = SafePath(path); RejectReparseParents(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sha = SHA256.Create(); var buffer = new byte[65536]; long total = 0; int count;
            while (true)
            {
                checkOriginalOwner(); count = stream.Read(buffer, 0, buffer.Length); if (count == 0) break; sha.TransformBlock(buffer, 0, count, null, 0); total += count;
            }
            checkOriginalOwner(); sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return new FlowReportArtifact { kind = kind, path = path, projectRelativePath = path.Substring(_projectRoot.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/'),
                bytes = total, sha256 = string.Concat(sha.Hash.Select(value => value.ToString("x2", CultureInfo.InvariantCulture))) };
        }

    }
}
