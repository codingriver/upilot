// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public enum FastCaptureResultCode { Success, Busy, InvalidRequest, PathOccupied, Cancelled, Failed }

    [Serializable]
    public sealed class FastCaptureRegion { public int X, Y, Width, Height; }

    [Serializable]
    public sealed class FastCaptureTarget
    {
        public string TargetId;
        public string Kind = "camera";
        public string InstanceId, DomainGeneration, FullTypeName, Title, HierarchyPath, ExactName, CameraName;
        public int TargetDisplay;
        public int Width = 1280, Height = 720;
        public string[] Channels = { "color" };
        public bool DepthPreview, RequireContentRect;
    }

    public sealed class FastCaptureExecutionConstraints
    {
        public long DeadlineUtcMs;
        public Action CheckOriginalOwner;
        internal Action<string> Progress;
        public Action CheckOwnedRelease;
        public Action<Exception> ReportFailure;
        // The caller consumes the original faults in the result and owns their diagnostics.
        public bool ReturnFailuresToCaller;
    }

    [Serializable]
    public sealed class FastCapturePixelPolicy
    {
        public bool RequireVerifiedPixels = true;
        public bool AllowFallback, AllowOcclusionSensitive, AllowStaleFrame;
        public int MaxStaleFrameAgeMs;
    }

    [Serializable]
    public sealed class FastCaptureRequest
    {
        public int ContractVersion = 1;
        public FastCaptureTarget[] Targets = Array.Empty<FastCaptureTarget>();
        public string CompletionPolicy = "allOrNothing";
        public FastCaptureRegion Region;
        public string OutputFilePath, OutputDirectory;
        public FastCapturePixelPolicy PixelPolicy = new FastCapturePixelPolicy();
        [NonSerialized] public FastCaptureExecutionConstraints ExecutionConstraints;
    }

    [Serializable]
    public sealed class FastCaptureCleanup
    {
        [NonSerialized] public Exception OriginalFailure;
        public bool ResourcesReleased;
        public string[] PendingResources = Array.Empty<string>();
        public string[] Errors = Array.Empty<string>();
        public string[] UnclosedFiles = Array.Empty<string>();
    }

    [Serializable]
    public sealed class FastCaptureFile
    {
        public string Path, TargetId, CameraName, CameraInstanceId, Kind, Channel, MimeType, Encoding, Units;
        public int TargetIndex, CameraOrdinal, Width, Height;
        public long Bytes, CapturedAtUtcMs;
        public FastCaptureProvenance Provenance;
        public FastCaptureDepthStatistics DepthStatistics;
    }

    [Serializable]
    public sealed class FastCaptureTargetResult
    {
        public string TargetId, Kind, ErrorCode, Message;
        public string CaptureDiagnosticsJson;
        public bool Success;
        public FastCaptureProvenance Provenance;
        public FastCaptureCameraEvidence Camera;
        public FastCaptureWindowEvidence EditorWindow;
        public FastCaptureGameViewEvidence GameView;
    }

    [Serializable]
    public sealed class FastCaptureResult
    {
        [NonSerialized] public Exception OriginalFailure;
        public FastCaptureResultCode Code;
        public string ErrorCode = "", Message = "";
        public FastCaptureFile[] Files = Array.Empty<FastCaptureFile>();
        public FastCaptureTargetResult[] Targets = Array.Empty<FastCaptureTargetResult>();
        public FastCaptureCleanup Cleanup = new FastCaptureCleanup { ResourcesReleased = true };
        public long PreparedAtUtcMs, CompletedAtUtcMs;
        public int FrameCount;
        public float FixedTime;
        public string PlayModeState;
        public string PrimaryPath => Files.Length == 1 ? Files[0].Path : null;
        public string[] SavedPaths => Files.Select(file => file.Path).ToArray();
    }

    /// <summary>唯一截图核心：同步确认路径，异步采集、保存并释放资源；不创建证据作业。</summary>
    [InitializeOnLoad]
    public static class FastCapture
    {
        private static readonly int MainThread;
        private static int busy;
        // Keep failed release handles alive and reject new captures until domain teardown. Never retry another owner's cleanup.
        private static object unreleasedResources;
        internal static Func<Task> BeforeCaptureForTests;
        static FastCapture() { MainThread = Thread.CurrentThread.ManagedThreadId; }
        public static bool IsBusy => Volatile.Read(ref busy) != 0;

        /// <summary>仅采集调用方明确传入的相机；out 是预留路径，不代表文件已经保存。</summary>
        public static Task<FastCaptureResult> CaptureAndSaveAsync(Camera[] cameras, out string[] outputPaths,
            string outputDirectory = null, bool includeDepth = false, CancellationToken cancellationToken = default)
        {
            outputPaths = Array.Empty<string>();
            if (Thread.CurrentThread.ManagedThreadId != MainThread)
                return Task.FromResult(Rejected(FastCaptureResultCode.InvalidRequest, "Call from the Unity Editor main thread."));
            if (IsBusy) return Task.FromResult(Rejected(FastCaptureResultCode.Busy, "Another capture is still running or releasing resources."));
            if (cameras == null || cameras.Length == 0 || cameras.Any(camera => camera == null))
                return Task.FromResult(Rejected(FastCaptureResultCode.InvalidRequest, "Pass a nonempty array of valid cameras."));
            var request = new FastCaptureRequest { OutputDirectory = outputDirectory,
                Targets = cameras.Select((camera, index) => new FastCaptureTarget {
                    TargetId = "camera" + (index + 1).ToString(CultureInfo.InvariantCulture),
                    InstanceId = FastCaptureObjectIds.ToWireId(camera).ToString(CultureInfo.InvariantCulture),
                    Channels = includeDepth ? new[] { "color", "rawDepth", "linearDepth" } : new[] { "color" },
                    DepthPreview = includeDepth }).ToArray() };
            return CaptureAndSaveAsync(request, out outputPaths, cancellationToken);
        }

        /// <summary>预留全部输出路径后返回原 Task；重叠调用立即 Busy，不排队或重试。</summary>
        public static Task<FastCaptureResult> CaptureAndSaveAsync(FastCaptureRequest request, out string[] outputPaths,
            CancellationToken cancellationToken = default)
        {
            outputPaths = Array.Empty<string>();
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
                return Task.FromResult(Rejected(FastCaptureResultCode.Busy, "Another capture is still running or releasing resources."));
            var outputs = new List<Output>();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Thread.CurrentThread.ManagedThreadId != MainThread)
                    throw new ArgumentException("Call from the Unity Editor main thread.");
                if (request == null) throw new ArgumentException("request is required.");
                var constraints = request.ExecutionConstraints;
                bool hasRegion = request.Region != null;
                var pixelPolicy = request.PixelPolicy ?? new FastCapturePixelPolicy();
                request = JsonUtility.FromJson<FastCaptureRequest>(JsonUtility.ToJson(request));
                if (!hasRegion) request.Region = null; // JsonUtility expands a null serializable class to a zero-valued object.
                request.PixelPolicy = JsonUtility.FromJson<FastCapturePixelPolicy>(JsonUtility.ToJson(pixelPolicy));
                request.ExecutionConstraints = constraints == null ? null : new FastCaptureExecutionConstraints {
                    DeadlineUtcMs = constraints.DeadlineUtcMs, CheckOriginalOwner = constraints.CheckOriginalOwner, Progress = constraints.Progress,
                    CheckOwnedRelease = constraints.CheckOwnedRelease, ReportFailure = constraints.ReportFailure,
                    ReturnFailuresToCaller = constraints.ReturnFailuresToCaller };
                Validate(request);
                var native = ToNative(request);
                FastCaptureNative.ValidateRequest(native);
                var resolved = FastCaptureNative.ResolveTargets(native);
                if (resolved.failures.Count > 0 && request.CompletionPolicy.Equals("allOrNothing", StringComparison.OrdinalIgnoreCase))
                {
                    var rejected = Rejected(FastCaptureResultCode.InvalidRequest, "One or more exact targets are unavailable.");
                    rejected.Targets = request.Targets.Select(t => {
                        var failure = resolved.failures.FirstOrDefault(f => f.request.targetId == t.TargetId)?.failure;
                        return new FastCaptureTargetResult { TargetId = t.TargetId, Kind = t.Kind, Success = false,
                            ErrorCode = failure?.code ?? "FASTCAPTURE_SKIPPED", Message = failure?.message ?? "allOrNothing target resolution failed." };
                    }).ToArray();
                    Interlocked.Exchange(ref busy, 0);
                    return Task.FromResult(rejected);
                }
                BuildOutputs(request, resolved, outputs);
                foreach (var output in outputs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (File.Exists(output.Path) || Directory.Exists(output.Path)) throw new OccupiedPathException(output.Path);
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(output.Path));
                    try { output.Stream = new FileStream(output.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true); }
                    catch (IOException error) when (IsPathConflict(error)) { throw new OccupiedPathException(output.Path, error); }
                }
                long prepared = Now();
                outputPaths = outputs.Select(output => output.Path).ToArray();
                return CaptureAsync(request, native, resolved, outputs, prepared, cancellationToken);
            }
            catch (Exception error)
            {
                var result = Rejected(CodeFor(error), error.Message);
                if (result.Code == FastCaptureResultCode.Failed) RecordFailure(request, result, error);
                FinishOutputs(request, outputs, result, null);
                ReleaseGate(result, outputs, null);
                return Task.FromResult(result);
            }
        }

        private static async Task<FastCaptureResult> CaptureAsync(FastCaptureRequest request, NativeRequest native,
            FastCaptureNative.ResolvedTargets resolved, List<Output> outputs, long prepared, CancellationToken token)
        {
            var result = new FastCaptureResult { PreparedAtUtcMs = prepared };
            var files = new List<FastCaptureFile>();
            var ownership = new FastCaptureNative.NativeOwnership(request.ExecutionConstraints?.CheckOwnedRelease) {
                region = request.Region, progress = request.ExecutionConstraints?.Progress, reportFailure = error => RecordFailure(request, result, error),
                returnCleanupFailures = request.ExecutionConstraints?.ReturnFailuresToCaller == true
            };
            long deadline = request.ExecutionConstraints?.DeadlineUtcMs ?? 0;
            if (deadline <= 0) deadline = prepared + 10000;
            Action guard = () => {
                token.ThrowIfCancellationRequested();
                if (Now() >= deadline) throw new TimeoutException("FastCapture's original deadline elapsed.");
                request.ExecutionConstraints?.CheckOriginalOwner?.Invoke();
                foreach (var target in resolved.targets)
                {
                    if (target.kind == "camera" && target.camera == null) throw new InvalidOperationException("Original camera was destroyed.");
                    if (target.kind == "sceneview" && target.sceneView == null || target.kind == "editorwindow" && target.editorWindow == null || target.kind == "tooltip" && target.tooltip == null)
                        throw new InvalidOperationException("Original window was destroyed.");
                }
            };
            try
            {
                // A paused Player need not pump UnitySynchronizationContext. Resume on the Editor loop.
                guard();
                ownership.progress?.Invoke("waiting_repaint");
                foreach (var target in resolved.targets)
                    if (target.kind == "editorwindow" && target.editorWindow != null)
                    {
                        guard();
                        target.editorWindow.Repaint();
                    }
                await new FastCaptureNative.EditorCompletion(Task.CompletedTask, nextUpdate: true);
                if (BeforeCaptureForTests != null) await new FastCaptureNative.EditorCompletion(BeforeCaptureForTests());
                guard();
                var acquisition = FastCaptureNative.CaptureAsync(native, resolved, guard, ownership);
                await new FastCaptureNative.EditorCompletion(acquisition);
                var batch = acquisition.GetAwaiter().GetResult();
                guard();
                result.FrameCount = batch.frame.frameCount; result.FixedTime = batch.frame.fixedTime; result.PlayModeState = batch.frame.playModeState;
                result.Targets = native.targets.Select(target => {
                    var captured = batch.targets.FirstOrDefault(t => t.targetId == target.targetId);
                    var failure = batch.failures.FirstOrDefault(t => t.targetId == target.targetId);
                    return new FastCaptureTargetResult { TargetId = target.targetId, Kind = target.kind,
                        Success = captured?.success == true && failure == null, ErrorCode = failure?.code, Message = failure?.message,
                        CaptureDiagnosticsJson = failure?.captureDiagnostics == null ? null : JsonUtility.ToJson(failure.captureDiagnostics),
                        Provenance = FastCaptureMetadata.Convert(captured?.provenance), Camera = FastCaptureMetadata.Convert(captured?.camera),
                        EditorWindow = FastCaptureMetadata.Convert(captured?.editorWindow), GameView = FastCaptureMetadata.Convert(captured?.gameView) };
                }).ToArray();
                foreach (var output in outputs)
                {
                    guard();
                    var image = batch.artifacts.FirstOrDefault(i => i.targetId == output.Target.TargetId && i.role == output.Channel);
                    if (image == null) continue;
                    ownership.progress?.Invoke("writing");
                    await new FastCaptureNative.EditorCompletion(output.Stream.WriteAsync(image.encoded, 0, image.encoded.Length, token));
                    guard();
                    await new FastCaptureNative.EditorCompletion(output.Stream.FlushAsync(token));
                    output.Stream.Dispose(); output.Stream = null; output.Saved = true;
                    var target = result.Targets.First(t => t.TargetId == output.Target.TargetId);
                    files.Add(new FastCaptureFile { Path = output.Path, TargetId = output.Target.TargetId, TargetIndex = output.Index,
                        CameraOrdinal = output.CameraOrdinal, CameraName = output.CameraName, CameraInstanceId = output.CameraId,
                        Kind = output.Target.Kind, Channel = output.Channel, MimeType = image.mimeType, Encoding = image.encoding, Units = image.units,
                        Width = request.Region?.Width ?? image.width, Height = request.Region?.Height ?? image.height, Bytes = image.encoded.LongLength,
                        CapturedAtUtcMs = target.GameView?.CapturedAt ?? image.capturedAtUtcMs,
                        Provenance = target.Provenance, DepthStatistics = FastCaptureMetadata.Convert(image.statistics) });
                }
                guard(); ownership.RequireCleanupVerified();
                if (batch.failures.Count > 0)
                {
                    // Individual target failures have already been captured by their original owner.
                    result.Code = FastCaptureResultCode.Failed;
                    result.ErrorCode = ErrorCode(result.Code);
                    result.Message = string.Join("; ", batch.failures.Select(f => f.code + ": " + f.message));
                }
                else if (files.Count != outputs.Count) throw new InvalidOperationException("Not all requested files were saved.");
                else result.Code = FastCaptureResultCode.Success;
            }
            catch (Exception error)
            {
                result.Code = CodeFor(error); result.ErrorCode = ErrorCode(result.Code); result.Message = error.Message;
                if (result.Code == FastCaptureResultCode.Failed && !(error is FastCaptureNative.UnverifiedReleaseException))
                    RecordFailure(request, result, error);
            }
            finally
            {
                ownership.progress?.Invoke("cleaning");
                result.Files = files.ToArray();
                foreach (var target in result.Targets)
                    if (outputs.Any(o => o.Target.TargetId == target.TargetId && !o.Saved))
                    { target.Success = false; target.ErrorCode = target.ErrorCode ?? result.ErrorCode; target.Message = target.Message ?? result.Message; }
                FinishOutputs(request, outputs, result, ownership);
                result.CompletedAtUtcMs = Now();
                ReleaseGate(result, outputs, ownership);
            }
            return result;
        }

        private static void Validate(FastCaptureRequest r)
        {
            if (r.ContractVersion != 1 || r.Targets == null || r.Targets.Length == 0 || r.Targets.Length > 16)
                throw new ArgumentException("Contract version 1 and 1–16 targets are required.");
            if (!string.IsNullOrEmpty(r.OutputFilePath) && !string.IsNullOrEmpty(r.OutputDirectory)) throw new ArgumentException("Specify OutputFilePath or OutputDirectory, not both.");
            if (r.Region != null && (r.Region.X < 0 || r.Region.Y < 0 || r.Region.Width <= 0 || r.Region.Height <= 0)) throw new ArgumentException("Invalid Region.");
            if (r.CompletionPolicy != "allOrNothing" && r.CompletionPolicy != "bestEffort") throw new ArgumentException("Invalid CompletionPolicy.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < r.Targets.Length; i++)
            {
                var t = r.Targets[i];
                if (t == null) throw new ArgumentException("Targets cannot contain null.");
                if (string.IsNullOrWhiteSpace(t.TargetId)) t.TargetId = "target" + (i + 1).ToString(CultureInfo.InvariantCulture);
                if (!ids.Add(t.TargetId)) throw new ArgumentException("TargetId must be unique.");
                string kind = FastCaptureNative.Kind(t.Kind);
                if (!new[] { "camera", "gameview", "sceneview", "editorwindow", "tooltip" }.Contains(kind)) throw new ArgumentException("Unsupported target kind.");
                if (t.Width <= 0 || t.Height <= 0 || t.Width > 4096 || t.Height > 4096) throw new ArgumentException("Dimensions must be in 1–4096.");
                if (t.Channels == null || t.Channels.Length == 0) t.Channels = new[] { "color" };
                if (t.Channels.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("Channels cannot contain empty values.");
                if (kind != "camera" && (t.Channels.Length != 1 || !t.Channels[0].Equals("color", StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("View and window targets support color only.");
                if (r.Region != null && (kind == "camera" || kind == "gameview") && ((long)r.Region.X + r.Region.Width > t.Width || (long)r.Region.Y + r.Region.Height > t.Height)) throw new ArgumentException("Region exceeds the output canvas.");
            }
        }

        private static NativeRequest ToNative(FastCaptureRequest r)
        {
            var p = r.PixelPolicy ?? new FastCapturePixelPolicy();
            return new NativeRequest { completionPolicy = r.CompletionPolicy,
                capturePolicy = new NativePolicy { requireVerifiedPixels = p.RequireVerifiedPixels, allowFallback = p.AllowFallback,
                    allowOcclusionSensitive = p.AllowOcclusionSensitive, allowStaleFrame = p.AllowStaleFrame, maxStaleFrameAgeMs = p.MaxStaleFrameAgeMs },
                targets = r.Targets.Select(t => new NativeTargetRequest { targetId = t.TargetId, kind = t.Kind, instanceId = t.InstanceId,
                    domainGeneration = t.DomainGeneration, fullTypeName = t.FullTypeName, title = t.Title, hierarchyPath = t.HierarchyPath,
                    exactName = t.ExactName, cameraName = t.CameraName, targetDisplay = t.TargetDisplay, width = t.Width, height = t.Height,
                    channels = t.Channels, depthPreview = t.DepthPreview, requireContentRect = t.RequireContentRect }).ToArray() };
        }

        private sealed class Output
        {
            internal string Path, Channel, CameraName, CameraId;
            internal int Index, CameraOrdinal;
            internal FastCaptureTarget Target;
            internal FileStream Stream;
            internal bool Saved;
        }

        private static void BuildOutputs(FastCaptureRequest request, FastCaptureNative.ResolvedTargets resolved, List<Output> outputs)
        {
            var root = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, ".."));
            string directory = string.IsNullOrEmpty(request.OutputDirectory) ? System.IO.Path.Combine(root, "Logs", "UPilot", "Snapshot") : Absolute(root, request.OutputDirectory);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
            int ordinal = 0;
            for (int i = 0; i < request.Targets.Length; i++)
            {
                var target = request.Targets[i]; string kind = FastCaptureNative.Kind(target.Kind);
                var camera = resolved.targets.FirstOrDefault(t => t.request.targetId == target.TargetId)?.camera;
                if (kind == "camera") ordinal++;
                foreach (string channel in new[] { "color", "rawDepth", "linearDepth", "linearDepthPreview" })
                {
                    if (channel == "linearDepthPreview" ? !target.DepthPreview : !target.Channels.Any(c => c.Equals(channel, StringComparison.OrdinalIgnoreCase))) continue;
                    string ext = channel == "rawDepth" || channel == "linearDepth" ? ".exr" : ".png";
                    string name = kind == "camera" ? stamp + "_camera" + ordinal + "_" + SafeCameraName(camera == null ? target.CameraName : camera.name) + "_" + channel + ext
                        : request.Targets.Length == 1 ? stamp + ext : stamp + "_" + target.Kind + (i + 1) + "_" + channel + ext;
                    outputs.Add(new Output { Target = target, Index = i + 1, CameraOrdinal = kind == "camera" ? ordinal : 0,
                        CameraName = camera == null ? null : camera.name, CameraId = camera == null ? null : FastCaptureObjectIds.ToWireId(camera).ToString(CultureInfo.InvariantCulture),
                        Channel = channel, Path = System.IO.Path.Combine(directory, name) });
                }
            }
            if (!string.IsNullOrEmpty(request.OutputFilePath))
            {
                if (outputs.Count != 1) throw new ArgumentException("OutputFilePath requires exactly one output file.");
                string path = Absolute(root, request.OutputFilePath);
                if (!string.Equals(System.IO.Path.GetExtension(path), System.IO.Path.GetExtension(outputs[0].Path), StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("The file extension must match the selected encoding.");
                outputs[0].Path = path;
            }
            var names = new HashSet<string>(Application.platform == RuntimePlatform.WindowsEditor ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var output in outputs)
                if (output.Path.Length > 240 || !names.Add(output.Path)) throw new ArgumentException("Output path exceeds 240 characters or is duplicated.");
        }

        private static string Absolute(string root, string path) => System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(path) ? path : System.IO.Path.Combine(root, path));
        private static string SafeCameraName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) name = "Camera";
            var invalid = System.IO.Path.GetInvalidFileNameChars();
            var safe = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray());
            if (safe.Length <= 64) return safe;
            using var hash = SHA256.Create();
            string suffix = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(name))).Replace("-", "").ToLowerInvariant().Substring(0, 8);
            return safe.Substring(0, 48) + "_" + suffix;
        }

        internal static Exception CombineFailures(Exception earlier, Exception next) =>
            earlier == null ? next : new AggregateException(earlier, next).Flatten();

        private static void RecordFailure(FastCaptureRequest request, FastCaptureResult result, Exception error)
        {
            result.OriginalFailure = CombineFailures(result.OriginalFailure, error);
            if (request?.ExecutionConstraints?.ReturnFailuresToCaller == true) return;
            try
            {
                if (request?.ExecutionConstraints?.ReportFailure != null) request.ExecutionConstraints.ReportFailure(error);
                else PackageDiagnostics.LogException("FastCapture", error);
            }
            catch (Exception reportingError) { PackageDiagnostics.LogException("FastCapture", error); PackageDiagnostics.LogException("FastCapture", reportingError); }
        }

        private static void ReleaseGate(FastCaptureResult result, List<Output> outputs, FastCaptureNative.NativeOwnership ownership)
        {
            if (result.Cleanup.ResourcesReleased) Interlocked.Exchange(ref busy, 0);
            else unreleasedResources = new object[] { outputs, ownership };
        }

        private static void FinishOutputs(FastCaptureRequest request, List<Output> outputs, FastCaptureResult result, FastCaptureNative.NativeOwnership ownership)
        {
            var errors = new List<string>(); var open = new List<string>();
            var cleanupFailure = ownership?.cleanupFailure;
            void RecordFileFailure(Output output, Exception error)
            {
                cleanupFailure = CombineFailures(cleanupFailure, error);
                errors.Add(error.ToString()); open.Add(output.Path);
                if (request?.ExecutionConstraints?.ReturnFailuresToCaller != true) PackageDiagnostics.LogException("FastCapture", error);
            }
            foreach (var output in outputs)
            {
                // Only an owned handle proves we created this path. Never remove an occupied caller file.
                if (output.Stream == null) continue;
                try { output.Stream.Dispose(); output.Stream = null; }
                catch (Exception error) { RecordFileFailure(output, error); continue; }
                if (!output.Saved) try { File.Delete(output.Path); } catch (Exception error) { RecordFileFailure(output, error); }
            }
            if (ownership?.cleanupFailure != null) errors.Add(ownership.cleanupFailure.ToString());
            result.Cleanup = new FastCaptureCleanup { OriginalFailure = cleanupFailure, ResourcesReleased = errors.Count == 0, Errors = errors.ToArray(), UnclosedFiles = open.ToArray(),
                PendingResources = ownership == null ? Array.Empty<string>() : ownership.unverifiedReleases.Select((_, i) => "native-release-" + (i + 1)).ToArray() };
            if (errors.Count > 0)
            { result.Code = FastCaptureResultCode.Failed; result.ErrorCode = "FASTCAPTURE_FAILED"; result.Message += " Cleanup failed: " + string.Join("; ", errors); }
            result.CompletedAtUtcMs = Now();
        }
        private sealed class OccupiedPathException : IOException { internal OccupiedPathException(string path, Exception inner = null) : base("Output path is occupied: " + path, inner) {} }
        private static bool IsPathConflict(IOException error) => new[] { 32, 33, 80, 183 }.Contains(error.HResult & 0xffff);
        private static FastCaptureResultCode CodeFor(Exception e) => e is OccupiedPathException ? FastCaptureResultCode.PathOccupied : e is OperationCanceledException ? FastCaptureResultCode.Cancelled : e is ArgumentException || e is FastCaptureNative.NativeCaptureException ? FastCaptureResultCode.InvalidRequest : FastCaptureResultCode.Failed;
        private static string ErrorCode(FastCaptureResultCode code) => code == FastCaptureResultCode.InvalidRequest ? "FASTCAPTURE_INVALID_REQUEST" : code == FastCaptureResultCode.PathOccupied ? "FASTCAPTURE_PATH_OCCUPIED" : "FASTCAPTURE_" + code.ToString().ToUpperInvariant();
        private static FastCaptureResult Rejected(FastCaptureResultCode code, string message) => new FastCaptureResult { Code = code, ErrorCode = ErrorCode(code), Message = message, CompletedAtUtcMs = Now() };
        private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }
}
