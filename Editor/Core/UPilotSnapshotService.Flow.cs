using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotSnapshotService
    {
        // An immutable domain-local binding of original native targets. It owns no job state or replay authority.
        internal sealed class PreparedFlowCapture
        {
            internal string token, requestJson, snapshotId, outputDirectory;
            internal object nativeTargets;
            internal FlowCaptureOwnership nativeOwnership;
        }
        internal PreparedFlowCapture PrepareFlowCapture(SnapshotCapturePayload request)
        {
            request = JsonUtility.FromJson<SnapshotCapturePayload>(JsonUtility.ToJson(request)); ValidateRequest(request);
            var resolved = ResolveTargets(request);
            foreach (var target in resolved.targets)
            {
                if (target.kind == "camera")
                {
                    target.request.instanceId = UPilotEntityIds.ToWireId(target.camera).ToString(CultureInfo.InvariantCulture);
                    target.request.hierarchyPath = target.request.exactName = target.request.cameraName = "";
                }
                else if (target.kind == "sceneview" || target.kind == "editorwindow")
                {
                    var window = target.kind == "sceneview" ? (EditorWindow)target.sceneView : target.editorWindow;
                    target.request.instanceId = UPilotEntityIds.ToWireId(window).ToString(CultureInfo.InvariantCulture);
                    target.request.domainGeneration = CurrentWindowDomainGeneration();
                    target.request.fullTypeName = window.GetType().FullName;
                    target.request.title = window.titleContent?.text ?? "";
                }
            }
            var prepared = new PreparedFlowCapture { token = Guid.NewGuid().ToString("N"),
                requestJson = JsonUtility.ToJson(request), nativeTargets = resolved, snapshotId = "snapshot-" + Guid.NewGuid().ToString("N"), outputDirectory = ResolveOutputDirectory(request.outputDirectory, "flow-unused") };
            RequirePreparedFlowCapture(prepared, request); return prepared;
        }
        private ResolvedTargets RequirePreparedFlowCapture(PreparedFlowCapture prepared, SnapshotCapturePayload request)
        {
            if (prepared == null || JsonUtility.ToJson(request) != prepared.requestJson || !(prepared.nativeTargets is ResolvedTargets resolved))
                throw new SnapshotRequestException("FLOW_SNAPSHOT_ORIGINAL_BINDING_MISSING", "The original frozen Snapshot targets are unavailable.");
            foreach (var target in resolved.targets)
            {
                if (target.kind == "camera")
                {
                    if (target.camera == null || UPilotEntityIds.ToWireId(target.camera).ToString(CultureInfo.InvariantCulture) != target.request.instanceId)
                        throw new SnapshotRequestException("FLOW_SNAPSHOT_CAMERA_STALE", "The original Camera was destroyed; no selector is rerun.");
                }
                else if (target.kind == "sceneview" || target.kind == "editorwindow")
                {
                    var window = target.kind == "sceneview" ? (EditorWindow)target.sceneView : target.editorWindow;
                    if (window == null || UPilotEntityIds.ToWireId(window).ToString(CultureInfo.InvariantCulture) != target.request.instanceId)
                        throw new SnapshotRequestException("FLOW_SNAPSHOT_WINDOW_STALE", "The original EditorWindow was destroyed; no replacement is adopted.");
                    ValidateEditorWindowTargetIdentity(window, target.request);
                }
                else if (target.kind == "gameview") ValidateGameViewSelector(target.request);
                else throw new SnapshotRequestException("FLOW_SNAPSHOT_TARGET_UNSUPPORTED", "Flow evidence supports exact Camera/SceneView/EditorWindow or Display 0 final composite targets.");
            }
            return resolved;
        }

        internal sealed class FlowCaptureOwnership
        {
            internal Exception cleanupFailure;
            internal readonly List<string> unverifiedReleases = new List<string>();
        }
        internal sealed class FrozenFlowSnapshotFile
        {
            internal readonly string path;
            internal readonly long bytes;
            internal FrozenFlowSnapshotFile(FastCaptureFile file) { path = file.Path; bytes = file.Bytes; }
        }
        internal sealed class FrozenFlowSnapshot
        {
            internal readonly string snapshotId, requestJson, outputDirectory, jobJson;
            internal readonly FrozenFlowSnapshotFile[] files;
            internal FrozenFlowSnapshot(PreparedFlowCapture prepared, SnapshotJobPayload job, FastCaptureFile[] files)
            { snapshotId = prepared.snapshotId; requestJson = prepared.requestJson; outputDirectory = prepared.outputDirectory;
                jobJson = JsonUtility.ToJson(job); this.files = files.Select(f => new FrozenFlowSnapshotFile(f)).ToArray(); }
        }
        internal Func<Task> BeforeFlowNativeCaptureForTests;
        internal Func<Task> BeforeFlowSceneViewReadbackForTests;
        internal async Task<FrozenFlowSnapshot> CapturePreparedFlowAsync(PreparedFlowCapture prepared, string requestJson, Action guard, Action checkOwnedRelease)
        {
            guard();
            if (prepared.nativeOwnership != null) throw new InvalidOperationException("FLOW_SNAPSHOT_NATIVE_CAPTURE_NOT_REPLAYABLE");
            prepared.nativeOwnership = new FlowCaptureOwnership();
            var request = JsonUtility.FromJson<SnapshotCapturePayload>(requestJson);
            RequirePreparedFlowCapture(prepared, request);
            Action originalGuard = guard;
            guard = () => { originalGuard(); RequirePreparedFlowCapture(prepared, request); };
            if (BeforeFlowNativeCaptureForTests != null) await new SceneViewEditorCompletion(BeforeFlowNativeCaptureForTests());
            guard();
            var captureRequest = ToFastCaptureRequest(request, prepared.outputDirectory);
            captureRequest.ExecutionConstraints = new FastCaptureExecutionConstraints { CheckOriginalOwner = guard, CheckOwnedRelease = checkOwnedRelease };
            long started = UtcNowMs();
            FastCaptureNative.BeforeSceneReadbackForTests = BeforeFlowSceneViewReadbackForTests;
            FastCaptureResult result;
            try { result = await FastCapture.CaptureAndSaveAsync(captureRequest, out _); }
            finally { FastCaptureNative.BeforeSceneReadbackForTests = null; }
            prepared.nativeOwnership.unverifiedReleases.AddRange(result.Cleanup.PendingResources);
            if (!result.Cleanup.ResourcesReleased) prepared.nativeOwnership.cleanupFailure = new InvalidOperationException(string.Join("; ", result.Cleanup.Errors));
            guard();
            var job = new SnapshotJobPayload { serviceLifecycleId = UPilotServiceLifetime.Id, snapshotId = prepared.snapshotId,
                request = request, requestKey = request.requestKey, requestHash = Sha256(Encoding.UTF8.GetBytes(requestJson)),
                outputDirectory = prepared.outputDirectory, manifestPath = Path.Combine(prepared.outputDirectory, UPilotOutputPaths.Files.SnapshotManifest),
                startedAtUtcMs = started, updatedAtUtcMs = result.CompletedAtUtcMs, endedAtUtcMs = result.CompletedAtUtcMs,
                status = result.Code == FastCaptureResultCode.Success ? "completed" : "failed", phase = "captured", terminal = true,
                success = result.Code == FastCaptureResultCode.Success, completionPolicy = request.completionPolicy, environment = BuildEnvironment() };
            await ApplyFastCaptureResultAsync(job, result, guard, false);
            if (!job.success) RejectArtifacts(job);
            return new FrozenFlowSnapshot(prepared, job, result.Files);
        }
    }
}
