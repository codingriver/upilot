#if UNITY_EDITOR && UPILOT
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEngine;
namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.fast_capture_contract", Subtitle = "FastCapture 核心契约", TimeoutSeconds = 30)]
    public sealed class FastCaptureContractStep : FlowObjectStepBase
    {
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("scenario", required: true,
            allowed: new[] { "color-region", "cameras-default", "cameras-depth", "busy-cancel", "occupied", "invalid" });
        protected override string[] AllowedModes => new[] { "edit" };
        protected override bool OwnsTransientResource => true;
        private FlowFixtureScope fixture;
        private Camera[] cameras;
        private CancellationTokenSource stop;
        private Task<FastCaptureResult> task;
        private TaskCompletionSource<bool> hold;
        private bool started, released;
        private string scenario, directory;
        private string[] paths = Array.Empty<string>();
        private string occupiedPath;
        private RenderTexture originalActive;
        private Task<byte[][]> read;
        private static void Check(bool condition, string detail)
        { if (!condition) throw new InvalidOperationException("FASTCAPTURE_CONTRACT: " + detail); }
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            scenario = context.Arguments.String("scenario");
            Check(!FastCapture.IsBusy, "another original capture is active");
            fixture = FlowFixtureScope.ForStep(phase);
            var scene = FlowPreviewScene.Open(fixture);
            cameras = Enumerable.Range(1, scenario.StartsWith("cameras-") ? 3 : 1).Select(index => {
                var camera = scene.CreateRoot("FastCapture_" + phase.InstanceId + "_" + index).AddComponent<Camera>();
                camera.enabled = false; camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = Color.red; camera.cullingMask = 0;
                return camera;
            }).ToArray();
            originalActive = RenderTexture.active;
            directory = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs/UPilot/FastCaptureAcceptance", Guid.NewGuid().ToString("N")));
            stop = new CancellationTokenSource();
            var request = new FastCaptureRequest { OutputDirectory = directory,
                Targets = new[] { new FastCaptureTarget { InstanceId = UPilotEntityIds.ToWireId(cameras[0]).ToString(), Width = 96, Height = 64 } },
                ExecutionConstraints = new FastCaptureExecutionConstraints { DeadlineUtcMs = phase.DeadlineUtcMs } };
            if (scenario == "color-region")
            {
                request.OutputDirectory = null; request.OutputFilePath = Path.Combine(directory, "region.png");
                request.Region = new FastCaptureRegion { X = 4, Y = 5, Width = 32, Height = 16 };
            }
            if (scenario == "occupied")
            {
                Directory.CreateDirectory(directory); occupiedPath = Path.Combine(directory, "original.png");
                File.WriteAllText(occupiedPath, "keep-original"); request.OutputDirectory = null; request.OutputFilePath = occupiedPath;
            }
            if (scenario == "invalid") request.Region = new FastCaptureRegion { X = 90, Y = 0, Width = 32, Height = 16 };
            if (scenario == "busy-cancel")
            {
                hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                FastCapture.BeforeCaptureForTests = () => { started = true; return hold.Task; };
            }
            task = scenario.StartsWith("cameras-")
                ? FastCapture.CaptureAndSaveAsync(cameras, out paths, includeDepth: scenario == "cameras-depth", cancellationToken: stop.Token)
                : FastCapture.CaptureAndSaveAsync(request, out paths, stop.Token);
            if (scenario == "occupied" || scenario == "invalid") Check(paths.Length == 0, "rejection exposes no reserved paths");
            else Check(paths.Length == (scenario == "cameras-depth" ? 12 : scenario == "cameras-default" ? 3 : 1), "synchronous reserved path count: " + (task.IsCompleted ? task.GetAwaiter().GetResult().Code + ": " + task.GetAwaiter().GetResult().Message : "pending"));
            if (scenario == "busy-cancel")
            {
                Check(!task.IsCompleted && FastCapture.IsBusy, "capture must actually suspend");
                var busy = FastCapture.CaptureAndSaveAsync(request, out var rejectedPaths);
                Check(busy.IsCompleted && busy.GetAwaiter().GetResult().Code == FastCaptureResultCode.Busy && rejectedPaths.Length == 0, "overlapping request must reject without queue");
            }
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (scenario == "busy-cancel" && !released)
            {
                if (!started) return;
                Check(!task.IsCompleted, "controlled native gate must still be held");
                stop.Cancel(); hold.TrySetResult(true); released = true; return;
            }
            if (!task.IsCompleted) return;
            var result = task.GetAwaiter().GetResult();
            Check(!FastCapture.IsBusy && result.Cleanup.ResourcesReleased, "gate and temporary resources released");
            Check(RenderTexture.active == originalActive && cameras.All(c => c.targetTexture == null), "camera/active texture baselines restored");
            if (scenario == "occupied")
            { Check(result.Code == FastCaptureResultCode.PathOccupied && File.ReadAllText(occupiedPath) == "keep-original", "occupied file unchanged"); Succeed(); return; }
            if (scenario == "invalid")
            { Check(result.Code == FastCaptureResultCode.InvalidRequest && !Directory.Exists(directory), "invalid region has no filesystem effect"); Succeed(); return; }
            if (scenario == "busy-cancel")
            { Check(result.Code == FastCaptureResultCode.Cancelled && result.Files.Length == 0 && paths.All(p => !File.Exists(p)), "cancel removes reserved incomplete files"); Succeed(); return; }
            Check(result.Code == FastCaptureResultCode.Success, result.Code + ": " + result.Message);
            Check(result.Files.Length == paths.Length && result.SavedPaths.SequenceEqual(paths), "saved files match reservations in order");
            if (read == null) { read = Task.Run(() => paths.Select(File.ReadAllBytes).ToArray()); return; }
            if (!read.IsCompleted) return;
            var bytes = read.GetAwaiter().GetResult();
            for (int i = 0; i < result.Files.Length; i++)
            {
                var file = result.Files[i]; Check(bytes[i].LongLength == file.Bytes && file.Bytes > 0, "complete readable image bytes");
                Check(file.CameraOrdinal >= 1 && file.CameraInstanceId == UPilotEntityIds.ToWireId(cameras[file.CameraOrdinal - 1]).ToString(), "camera ordinal maps to supplied camera");
                Check(file.CapturedAtUtcMs >= result.PreparedAtUtcMs && file.CapturedAtUtcMs <= result.CompletedAtUtcMs, "acquisition timestamp bounded by operation");
                if (file.MimeType == "image/png")
                {
                    var image = new Texture2D(2, 2);
                    try { Check(image.LoadImage(bytes[i]), "PNG decoding"); Check(image.width == file.Width && image.height == file.Height, "metadata dimensions match pixels");
                        if (scenario == "color-region") { Check(image.width == 32 && image.height == 16, "region dimensions"); var pixel = image.GetPixel(10, 8); Check(pixel.r > .8f && pixel.g < .2f && pixel.b < .2f, "captured expected camera pixels"); } }
                    finally { UnityEngine.Object.DestroyImmediate(image); }
                }
                else Check(bytes[i].Length > 4 && bytes[i][0] == 0x76 && bytes[i][1] == 0x2f && bytes[i][2] == 0x31 && bytes[i][3] == 0x01, "EXR signature");
                if (scenario.StartsWith("cameras-")) Check(file.Path.Contains(Path.Combine("Logs", "UPilot", "Snapshot")) && Path.GetFileName(file.Path).Contains("_camera" + file.CameraOrdinal + "_"), "default directory and camera naming");
            }
            Succeed();
        }
        public override void Cancel(FlowStepContext context) { stop?.Cancel(); hold?.TrySetResult(true); base.Cancel(context); }
        public override string Cleanup(FlowStepContext context)
        { stop?.Cancel(); hold?.TrySetResult(true); return task != null && !task.IsCompleted || read != null && !read.IsCompleted ? ResultJson("Running") : base.Cleanup(context); }
        protected override void Release(FlowCommittedPhase phase)
        {
            if (scenario == "busy-cancel") FastCapture.BeforeCaptureForTests = null;
            foreach (var path in paths) if (File.Exists(path)) File.Delete(path);
            if (occupiedPath != null) File.Delete(occupiedPath);
            if (Directory.Exists(directory)) Directory.Delete(directory, false);
            fixture?.ReleaseAndVerify(phase); stop?.Dispose(); stop = null;
        }
    }
}
#endif
