#if UNITY_EDITOR && UPILOT
using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.snapshot_cleanup_contract", Subtitle = "Snapshot 清理与证据边界", TimeoutSeconds = 30)]
    public sealed class SnapshotCleanupContractStep : FlowObjectStepBase
    {
        private const string CleanupError = "FLOW_SNAPSHOT_TEMPORARY_RESOURCES_UNVERIFIED";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("scenario", required: true,
            allowed: new[] { "cleanup-guard", "failure-record", "success" });
        protected override string[] AllowedModes => new[] { "edit" };
        protected override bool OwnsTransientResource => true;
        private FlowFixtureScope fixture;
        private Task work;
        private CancellationTokenSource cancellation;

        private static void Check(bool condition, string detail)
        { if (!condition) throw new InvalidOperationException("SNAPSHOT_CLEANUP_CONTRACT: " + detail); }

        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string scenario = context.Arguments.String("scenario");
            if (scenario == "cleanup-guard")
            {
                VerifyCleanupGuard(root, phase);
                Succeed(); return;
            }
            if (scenario == "failure-record")
            {
                string directory = Path.Combine(root, "Logs/UPilot/Development/snapshot-cleanup", Guid.NewGuid().ToString("N"));
                cancellation = new CancellationTokenSource();
                var token = cancellation.Token;
                long deadline = phase.DeadlineUtcMs;
                work = Task.Run(() => VerifyFailureRecords(directory, () => {
                    token.ThrowIfCancellationRequested();
                    if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= deadline) throw new TimeoutException("Original Snapshot contract deadline expired.");
                }));
                return;
            }
            fixture = FlowFixtureScope.ForStep(phase);
            var camera = FlowPreviewScene.Open(fixture).CreateRoot("SnapshotCleanup").AddComponent<Camera>();
            camera.enabled = false; camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = Color.red; camera.cullingMask = 0;
            string arguments = JsonUtility.ToJson(new FlowSnapshotEvidence.Options {
                capture = new SnapshotCapturePayload {
                    targets = new[] { new SnapshotTargetRequestPayload { kind = "camera", instanceId = UPilotEntityIds.ToWireId(camera).ToString(), width = 96, height = 64 } },
                    channels = new[] { "color" }
                }
            });
            FlowExecutionService.BeginSnapshotJson(phase.RunId, phase.InstanceId, "snapshot", arguments);
        }

        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (work != null)
            {
                if (!work.IsCompleted) return;
                work.GetAwaiter().GetResult();
            }
            else
            {
                var result = JsonUtility.FromJson<SnapshotObservation>(FlowExecutionService.PollSnapshotJson(phase.RunId, phase.InstanceId, "snapshot"));
                if (result.status == "Running") return;
                Check(result.status == "Succeeded", "formal screenshot failed: " + result.status + " / " + result.errorCode);
            }
            Succeed();
        }

        protected override void Release(FlowCommittedPhase phase)
        {
            cancellation?.Cancel();
            if (work != null && !work.IsCompleted)
            {
                _ = work.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw new InvalidOperationException("Snapshot contract worker termination is unverified.");
            }
            cancellation?.Dispose();
            fixture?.ReleaseAndVerify(phase);
        }

        private static void VerifyCleanupGuard(string root, FlowCommittedPhase owner)
        {
            var native = new FlowUnityNativeResources(null, root, "snapshot-cleanup-fixture");
            var request = new FlowNativeResourceRequest(owner.RunId, "snapshot-cleanup-fixture", owner.InstanceId,
                owner.InstanceId + "/fixture/Snapshot", FlowNativeResourceKind.Snapshot, "{}", owner.DeadlineUtcMs);
            const string failedJob = "{\"status\":\"failed\",\"success\":false}";
            var facts = new FlowUnityNativeResources.Facts { runId = request.RunId, instanceId = request.InstanceId,
                resourceId = request.ResourceId, flowSnapshot = true, acquired = true, acquireDispatched = true,
                terminal = true, verified = true, nativeCleanupVerified = false, jobJson = failedJob };
            // 隔离输入没有原生对象或文件，直接验证拒绝边界，不制造真实资源泄漏。
            var result = native.ExecuteFrozen(new FlowCommittedResourcePhase(request, FlowNativeResourceOperation.Verify,
                "snapshot-cleanup-fixture", JsonUtility.ToJson(facts)), () => { });
            Check(result.Terminal && !result.Verified && result.ErrorCode == CleanupError, "unreleased native resource must reject Verify");
            Check(JsonUtility.FromJson<FlowUnityNativeResources.Facts>(result.FactsJson).jobJson == failedJob, "original capture failure must remain");

            var blocker = typeof(FlowStepExecutor).GetMethod("V2ResourceExecutionBlocker", BindingFlags.NonPublic | BindingFlags.Static);
            Check(blocker != null, "resource isolation predicate exists");
            foreach (string operation in new[] { "Verify", "Release" })
            {
                var receipt = new FlowResourceCheckpoint { resourceId = request.ResourceId, kind = "Snapshot", operation = operation,
                    state = "Observed", terminal = true, verified = true, ownedFactsJson = JsonUtility.ToJson(facts) };
                Check(!string.IsNullOrEmpty((string)blocker.Invoke(null, new object[] { receipt })), "verified " + operation + " cannot mask native cleanup failure");
                facts.nativeCleanupVerified = true;
                receipt.ownedFactsJson = JsonUtility.ToJson(facts);
                Check(string.IsNullOrEmpty((string)blocker.Invoke(null, new object[] { receipt })), "confirmed cleanup permits isolation");
                facts.nativeCleanupVerified = false;
            }
        }

        private static void VerifyFailureRecords(string directory, Action guard)
        {
            FlowReportArtifact Metadata(string kind, string path)
            {
                guard(); byte[] bytes = File.ReadAllBytes(path);
                using var sha = SHA256.Create();
                return new FlowReportArtifact { kind = kind, path = path, bytes = bytes.LongLength,
                    sha256 = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant() };
            }
            foreach (string code in new[] { "FASTCAPTURE_BUSY", "FASTCAPTURE_PATH_OCCUPIED", "FASTCAPTURE_FAILED" })
            {
                guard(); string output = Path.Combine(directory, code); Directory.CreateDirectory(output);
                var job = new SnapshotJobPayload { status = "failed", success = false, terminal = true,
                    outputDirectory = output, manifestPath = Path.Combine(output, "manifest.json"), persistenceStatus = "verified" };
                job.failures.Add(new SnapshotFailurePayload { code = code });
                File.WriteAllText(job.manifestPath, "{\"status\":\"failed\",\"success\":false,\"errorCode\":\"" + code + "\"}");
                var manifest = Metadata("snapshot.manifest", job.manifestPath);
                job.manifestBytes = manifest.bytes; job.manifestSha256 = manifest.sha256;
                var files = FlowSnapshotEvidence.VerifyFilesFrozen(job, null, Metadata, guard);
                Check(files.Length == 1 && files[0].kind == "snapshot.manifest", "failure manifest remains verifiable: " + code);
                Check(!job.success && job.status == "failed" && job.artifacts.Count == 0, "persistence must not imply accepted pixels: " + code);
            }
        }

        [Serializable] private sealed class SnapshotObservation { public string status, errorCode; }
    }
}
#endif
