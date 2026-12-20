// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // ── DTOs ────────────────────────────────────────────────────────────────────

    [Serializable] public class BuildStartMessage  { public BuildStartPayload payload; }
    [Serializable]
    public class BuildStartPayload
    {
        public string       buildTarget = "";
        public string       outputPath  = "";
        public List<string> scenes      = new();
    }

    [Serializable]
    public class BuildStatusPayload
    {
        public string status;        // idle, building, succeeded, failed
        public string buildTarget;
        public string outputPath;
        public int    totalErrors;
        public int    totalWarnings;
        public string summary;
    }

    [Serializable]
    public class BuildTargetItemPayload
    {
        public string name;
        public string displayName;
    }

    [Serializable]
    public class BuildTargetsResultPayload
    {
        public List<BuildTargetItemPayload> targets = new();
    }

    // ── Service ─────────────────────────────────────────────────────────────────

    public class UPilotBuildService
    {
        private readonly UPilotBridge _bridge;

        // Track current build state
        private BuildStatusPayload _lastBuildStatus = new BuildStatusPayload { status = "idle" };
        private volatile bool _isBuildingAsync;
        private CancellationTokenSource _buildCts;

        public UPilotBuildService(UPilotBridge bridge) { _bridge = bridge; }

        // Memory only. Observing update admission must not cancel or complete a build.
        internal string[] ObserveActiveWork() => _isBuildingAsync || _lastBuildStatus?.status == "building"
            ? new[] { "build" } : Array.Empty<string>();

        internal void ResetActive()
        {
            var cancellation = _buildCts;
            _buildCts = null;
            _isBuildingAsync = false;
            if (_lastBuildStatus.status == "building")
                _lastBuildStatus = new BuildStatusPayload { status = "aborted", summary = "UPilot hard stop; an already executing Unity build may still be running." };
            try { cancellation?.Cancel(); } catch { }
        }

        public void RegisterCommands()
        {
            _bridge.Router.Register("build.start",   HandleStartAsync);
            _bridge.Router.Register("build.status",   HandleStatusAsync);
            _bridge.Router.Register("build.cancel",   HandleCancelAsync);
            _bridge.Router.Register("build.targets",  HandleTargetsAsync);
        }

        // ── build.start ─────────────────────────────────────────────────────────

        private async Task HandleStartAsync(string id, string json, CancellationToken token)
        {
            var opCtx = UPilotOperationTracker.Instance.GetContext(id);
            var msg = JsonUtility.FromJson<BuildStartMessage>(json);
            var p   = msg?.payload ?? new BuildStartPayload();

            if (string.IsNullOrEmpty(p.buildTarget))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "buildTarget is required.", token, "build.start");
                return;
            }

            if (string.IsNullOrEmpty(p.outputPath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "outputPath is required.", token, "build.start");
                return;
            }

            if (_isBuildingAsync)
            {
                await _bridge.SendErrorAsync(id, "EDITOR_BUSY", "A build is already in progress.", token, "build.start");
                return;
            }

            opCtx?.Step("参数校验通过", $"target={p.buildTarget} output={p.outputPath}");

            if (!TryParseBuildTarget(p.buildTarget, out BuildTarget target))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", $"Unknown build target: {p.buildTarget}", token, "build.start");
                return;
            }

            // Collect scenes
            string[] scenes;
            if (p.scenes != null && p.scenes.Count > 0)
            {
                scenes = p.scenes.ToArray();
            }
            else
            {
                // Use scenes from build settings
                var buildScenes = new List<string>();
                foreach (var s in EditorBuildSettings.scenes)
                {
                    if (s.enabled) buildScenes.Add(s.path);
                }
                scenes = buildScenes.ToArray();
            }

            if (scenes.Length == 0)
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "No scenes specified and no scenes in Build Settings.", token, "build.start");
                return;
            }

            var lifetime = UPilotServiceLifetime.Id;
            var buildStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Exception buildException = null;
            bool buildCancelled = false;
            opCtx?.Step("开始构建", $"target={target} scenes={scenes.Length}");
            _buildCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            _isBuildingAsync = true;

            _lastBuildStatus = new BuildStatusPayload
            {
                status      = "building",
                buildTarget = target.ToString(),
                outputPath  = p.outputPath,
            };

            // Build on main thread
            var tcs = new TaskCompletionSource<BuildStatusPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    UPilotEditorExtensions.RequireNoBlockingWork("build.start");
                    var options = new BuildPlayerOptions
                    {
                        scenes           = scenes,
                        locationPathName = p.outputPath,
                        target           = target,
                        options          = BuildOptions.None,
                    };

                    var report = BuildPipeline.BuildPlayer(options);
                    var result = new BuildStatusPayload
                    {
                        buildTarget   = target.ToString(),
                        outputPath    = p.outputPath,
                        totalErrors   = report.summary.totalErrors,
                        totalWarnings = report.summary.totalWarnings,
                    };

                    switch (report.summary.result)
                    {
                        case BuildResult.Succeeded:
                            result.status  = "succeeded";
                            result.summary = $"Build succeeded. {report.summary.totalSize} bytes, {report.summary.totalTime.TotalSeconds:F1}s.";
                            break;
                        case BuildResult.Failed:
                            result.status  = "failed";
                            result.summary = $"Build failed with {report.summary.totalErrors} error(s).";
                            break;
                        case BuildResult.Cancelled:
                            buildCancelled = true;
                            result.status  = "failed";
                            result.summary = "Build was cancelled.";
                            break;
                        default:
                            result.status  = "failed";
                            result.summary = $"Build result: {report.summary.result}";
                            break;
                    }

                    tcs.SetResult(result);
                }
                catch (Exception ex)
                {
                    buildException = ex;
                    tcs.SetResult(new BuildStatusPayload
                    {
                        status      = "failed",
                        buildTarget = target.ToString(),
                        outputPath  = p.outputPath,
                        summary     = $"Build exception: {ex.Message}",
                    });
                }
            });

            try
            {
                // Wait with overall timeout (600s)
                var timeoutTask = Task.Delay(600000, _buildCts.Token);
                var completed = await Task.WhenAny(tcs.Task, timeoutTask);

                if (lifetime != UPilotServiceLifetime.Id) return;
                if (completed == timeoutTask && !tcs.Task.IsCompleted)
                {
                    buildCancelled = _buildCts.IsCancellationRequested;
                    _lastBuildStatus = new BuildStatusPayload
                    {
                        status      = "failed",
                        buildTarget = target.ToString(),
                        outputPath  = p.outputPath,
                        summary     = buildCancelled ? "Build was cancelled." : "Build timed out after 600s.",
                    };
                }
                else
                {
                    _lastBuildStatus = tcs.Task.Result;
                }
            }
            catch (OperationCanceledException)
            {
                if (lifetime != UPilotServiceLifetime.Id) return;
                buildCancelled = true;
                _lastBuildStatus = new BuildStatusPayload
                {
                    status      = "failed",
                    buildTarget = target.ToString(),
                    outputPath  = p.outputPath,
                    summary     = "Build was cancelled.",
                };
            }
            finally
            {
                if (lifetime == UPilotServiceLifetime.Id)
                {
                    _isBuildingAsync = false;
                    _buildCts = null;
                }
            }

            ReportBuildFailure(_lastBuildStatus, id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - buildStartedAt,
                buildException, buildCancelled);
            await _bridge.SendResultAsync(id, "build.start", _lastBuildStatus, token);
        }

        internal static void ReportBuildFailure(BuildStatusPayload result, string requestId, long elapsedMs,
            Exception exception = null, bool cancelled = false)
        {
            if (cancelled || result?.status != "failed") return;
            Logger.ReportFailure("BUILD", $"构建失败 requestId={requestId} target={result.buildTarget} output={result.outputPath} " +
                $"elapsedMs={elapsedMs}: {result.summary}", exception, requestId, terminal: true);
        }

        // ── build.status ────────────────────────────────────────────────────────

        private async Task HandleStatusAsync(string id, string json, CancellationToken token)
        {
            await _bridge.SendResultAsync(id, "build.status", _lastBuildStatus, token);
        }

        // ── build.cancel ────────────────────────────────────────────────────────

        private async Task HandleCancelAsync(string id, string json, CancellationToken token)
        {
            if (_buildCts != null && !_buildCts.IsCancellationRequested)
            {
                _buildCts.Cancel();
                await _bridge.SendResultAsync(id, "build.cancel", new GenericOkPayload(), token);
            }
            else
            {
                await _bridge.SendResultAsync(
                    id,
                    "build.cancel",
                    new GenericOkPayload { ok = true, state = "not_running" },
                    token);
            }
        }

        // ── build.targets ───────────────────────────────────────────────────────

        private async Task HandleTargetsAsync(string id, string json, CancellationToken token)
        {
            var tcs = new TaskCompletionSource<BuildTargetsResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var result = new BuildTargetsResultPayload();

                    // List installed/available build targets
                    foreach (BuildTarget bt in Enum.GetValues(typeof(BuildTarget)))
                    {
                        // Skip obsolete or negative values
                        if ((int)bt < 0) continue;
                        if (bt == BuildTarget.NoTarget) continue;

                        // Check if the module is installed
                        try
                        {
                            var moduleType = typeof(BuildPipeline).Assembly.GetType("UnityEditor.Modules.ModuleManager");
                            bool isInstalled = true;

                            if (moduleType != null)
                            {
                                var isPlatformInstalled = moduleType.GetMethod("IsPlatformSupportLoaded",
                                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                                if (isPlatformInstalled != null)
                                {
                                    // Get module name from build target
                                    var getTargetString = moduleType.GetMethod("GetTargetStringFromBuildTarget",
                                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                                    if (getTargetString != null)
                                    {
                                        var targetString = getTargetString.Invoke(null, new object[] { bt }) as string;
                                        if (!string.IsNullOrEmpty(targetString))
                                        {
                                            isInstalled = (bool)isPlatformInstalled.Invoke(null, new object[] { targetString });
                                        }
                                    }
                                }
                            }

                            if (isInstalled)
                            {
                                result.targets.Add(new BuildTargetItemPayload
                                {
                                    name        = bt.ToString(),
                                    displayName = ObjectNames.NicifyVariableName(bt.ToString()),
                                });
                            }
                        }
                        catch
                        {
                            // Skip targets that throw during check
                        }
                    }

                    tcs.SetResult(result);
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "build.targets", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "BUILD_TARGETS_FAILED", ex.Message, token, "build.targets", errorDetail: null, exception: ex);
            }
        }

        // ── Helpers ─────────────────────────────────────────────────────────────

        private static bool TryParseBuildTarget(string name, out BuildTarget target)
        {
            target = BuildTarget.StandaloneWindows64;

            if (string.IsNullOrEmpty(name)) return false;

            // Try exact enum parse
            if (Enum.TryParse(name, true, out target)) return true;

            // Common aliases
            string lower = name.ToLowerInvariant();
            switch (lower)
            {
                case "windows":
                case "win":
                case "win64":
                case "standalonewindows":
                    target = BuildTarget.StandaloneWindows64;
                    return true;
                case "win32":
                    target = BuildTarget.StandaloneWindows;
                    return true;
                case "mac":
                case "macos":
                case "osx":
                    target = BuildTarget.StandaloneOSX;
                    return true;
                case "linux":
                case "linux64":
                    target = BuildTarget.StandaloneLinux64;
                    return true;
                case "android":
                    target = BuildTarget.Android;
                    return true;
                case "ios":
                    target = BuildTarget.iOS;
                    return true;
                case "webgl":
                    target = BuildTarget.WebGL;
                    return true;
                default:
                    return false;
            }
        }
    }
}
