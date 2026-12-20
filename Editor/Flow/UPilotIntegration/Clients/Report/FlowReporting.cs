using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Builds standardized artifact paths.
    /// </summary>
    public sealed class ReportPathBuilder
    {
        public string EnsureDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new UPilotFlowException(ErrorCodes.ReportOutputUnavailable, $"Report directory is unavailable: {path}");
            }

            Directory.CreateDirectory(path);
            return Path.GetFullPath(path);
        }

        public string BuildScreenshotPath(string rootPath, string caseName, int stepIndex, string tag)
        {
            string safeCaseName = UPilotFlowUtility.SanitizeFileName(caseName);
            string safeTag = UPilotFlowUtility.SanitizeFileName(tag);
            string fileName = $"{safeCaseName}-{stepIndex:D3}-{safeTag}-{DateTime.UtcNow:yyyyMMddHHmmss}.png";
            return Path.Combine(rootPath, fileName);
        }

        public string BuildCaseMarkdownPath(string rootPath, string caseName)
        {
            return Path.Combine(rootPath, "Cases", $"{UPilotFlowUtility.SanitizeFileName(caseName)}.md");
        }

        public string BuildCaseJsonPath(string rootPath, string caseName)
        {
            return Path.Combine(rootPath, "Cases", $"{UPilotFlowUtility.SanitizeFileName(caseName)}.json");
        }

        public string BuildSuiteMarkdownPath(string rootPath, string suiteName)
        {
            return Path.Combine(rootPath, "full_reports.md");
        }

        public string BuildSuiteJsonPath(string rootPath, string suiteName)
        {
            string fileName = string.IsNullOrWhiteSpace(suiteName)
                ? "suite-report.json"
                : $"suite-{UPilotFlowUtility.SanitizeFileName(suiteName)}.json";
            return Path.Combine(rootPath, "Cases", fileName);
        }

        public string BuildSingleReportMarkdownPath(string rootPath)
        {
            return Path.Combine(rootPath, "single_reports.md");
        }

        public string BuildSingleReportJsonPath(string rootPath)
        {
            return Path.Combine(rootPath, "Cases", "single-report.json");
        }

        public string BuildArtifactsPath(string rootPath)
        {
            return Path.Combine(rootPath, "Artifacts", "artifacts.json");
        }
    }

    /// <summary>Native plan client for an exact host's original Flow Snapshot artifact.</summary>
    public class ScreenshotManager
    {
        // Historical source names remain readable in old exported reports.
        public const string SourceWindowReadScreenPixel = "window-readscreenpixel";
        public const string SourceFocusedWindowReadScreenPixel = "focused-window-readscreenpixel";
        public const string SourceDisplayCaptureCrop = "display-capture-crop";
        public const string SourceFallbackTexture = "fallback-texture";
        public const string SourceOwnedSnapshot = "owned-snapshot-artifact";

        private readonly Func<EditorWindow> _windowProvider;
        public ScreenshotManager(Func<EditorWindow> windowProvider)
        {
            _windowProvider = windowProvider ?? throw new ArgumentNullException(nameof(windowProvider));
        }
        public string LastCaptureSource { get; private set; }
        public FlowReportArtifact LastCaptureArtifact { get; private set; }

        public virtual Task<string> CaptureAsync(string caseName, int stepIndex, string tag, CancellationToken cancellationToken) =>
            CaptureAsync(caseName, stepIndex, tag, cancellationToken, allowUnfocusedFallback: false);

        public async Task<string> CaptureAsync(string caseName, int stepIndex, string tag, CancellationToken cancellationToken, bool allowUnfocusedFallback)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastCaptureSource = null; LastCaptureArtifact = null;
            if (string.IsNullOrWhiteSpace(tag) || tag.Length > 64)
                throw Failure(ErrorCodes.ScreenshotArgumentInvalid, "FLOW_SCREENSHOT_TAG_INVALID");
            EditorWindow window;
            try { window = _windowProvider?.Invoke(); }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); throw; }
            if (window == null || !allowUnfocusedFallback && window != EditorWindow.focusedWindow)
            {
                if (allowUnfocusedFallback)
                    throw Failure(ErrorCodes.ScreenshotArgumentInvalid, "FLOW_SCREENSHOT_EXACT_HOST_REQUIRED");
                LastCaptureSource = "skipped-unfocused";
                Codingriver.Logger.LogWarning("[UPilot Flow] Screenshot skipped: no explicitly supplied, focused host window.");
                return null;
            }
            if (window.rootVisualElement == null || window.rootVisualElement.panel == null)
                throw Failure(ErrorCodes.ScreenshotArgumentInvalid, "FLOW_SCREENSHOT_ATTACHED_HOST_REQUIRED");
            string projectRoot = Directory.GetCurrentDirectory();
            var arguments = FlowPlanBuilder.Json(FlowPlanBuilder.Object(("required", true),
                ("capture", FlowPlanBuilder.Object(("targets", new[] { FlowPlanBuilder.Object(
                    ("targetId", "screenshot"), ("kind", "editorWindow"),
                    ("instanceId", UPilotEntityIds.ToWireId(window).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("fullTypeName", window.GetType().FullName)) }), ("channels", new[] { "color" })))));
            var action = FlowPlanBuilder.Action("capture", "upilot.capture_snapshot", arguments, 20000);
            var plan = FlowPlanBuilder.SingleCase(string.IsNullOrWhiteSpace(caseName) ? "Screenshot" : caseName,
                FlowPlanBuilder.Sequence("normal", action), FlowPlanBuilder.Sequence("finally"), 300000);
            var result = await FlowFixtureClient.RunAsync(window.rootVisualElement, plan, cancellationToken);
            if (result.Cases.Count != 1 || result.ExitCode != 0)
                throw Failure(ErrorCodes.ScreenshotSaveFailed, "FLOW_SCREENSHOT_RUN_FAILED: " + result.Detail);
            var evidence = await result.Cases[0].ReadEvidenceAsync(cancellationToken);
            var occurrence = evidence.Occurrences.Single(item => item.NodeId == "capture");
            var step = occurrence.ReadSnapshot();
            var images = (result.Cases[0].ReadSnapshot().artifacts ?? Array.Empty<FlowReportArtifact>())
                .Where(item => item.instanceId == occurrence.InstanceId && item.kind == "snapshot.file"
                    && Path.GetExtension(item.path ?? item.projectRelativePath).Equals(".png", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (step.outcome != "Succeeded" && step.outcome != "SucceededWithWarnings" || images.Length != 1)
                throw Failure(ErrorCodes.ScreenshotSaveFailed, "FLOW_SCREENSHOT_ORIGINAL_ARTIFACT_REQUIRED");
            var artifact = images[0];
            string path;
            try { path = await Task.Run(() => VerifyArtifact(artifact, projectRoot), cancellationToken); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); throw; }
            LastCaptureArtifact = artifact; LastCaptureSource = SourceOwnedSnapshot;
            return path;
        }

        private static UPilotFlowException Failure(string code, string message)
        {
            var error = new UPilotFlowException(code, message); CodingRiver.UPilot.Logger.LogException(error); return error;
        }
        private static string VerifyArtifact(FlowReportArtifact artifact, string projectRoot)
        {
            string path = !string.IsNullOrWhiteSpace(artifact.path) ? artifact.path : artifact.projectRelativePath;
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("FLOW_SCREENSHOT_ARTIFACT_PATH_REQUIRED");
            if (!Path.IsPathRooted(path)) path = Path.Combine(projectRoot, path);
            byte[] bytes = File.ReadAllBytes(path);
            using var hash = System.Security.Cryptography.SHA256.Create();
            string actualHash = string.Concat(hash.ComputeHash(bytes).Select(value => value.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
            byte[] signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
            if (bytes.LongLength != artifact.bytes || !string.Equals(actualHash, artifact.sha256, StringComparison.Ordinal)
                || bytes.Length < 24 || !bytes.Take(signature.Length).SequenceEqual(signature))
                throw new InvalidDataException("FLOW_SCREENSHOT_ARTIFACT_BYTES_UNVERIFIED");
            return Path.GetFullPath(path);
        }
    }

}
