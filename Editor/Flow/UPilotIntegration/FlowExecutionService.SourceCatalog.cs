using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        private sealed class FlowSourceEnumeration
        {
            internal readonly List<string> Paths = new();
            internal readonly List<FlowSourceDiagnostic> Diagnostics = new();
            internal readonly List<Exception> Errors = new();
            internal bool Stopped;
        }

        public static Task<FlowSourceDiscoveryResult> DiscoverFlowSourcesAsync(string rootDirectory,
            IProgress<FlowSourceDiscoveryProgress> progress = null, CancellationToken cancellationToken = default) =>
            DiscoverFlowSourcesAsync(rootDirectory, progress, cancellationToken, CancellationToken.None);

        /// <summary>Stopping discovery retains its sources and drains inspection under cancellationToken.</summary>
        public static Task<FlowSourceDiscoveryResult> DiscoverFlowSourcesAsync(string rootDirectory,
            IProgress<FlowSourceDiscoveryProgress> progress, CancellationToken cancellationToken, CancellationToken scanCancellationToken)
        {
            RequireMainThread();
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var code = new CSharpPreviewScan();
            return DiscoverFlowSourcesAsyncCore(projectRoot, rootDirectory, progress, cancellationToken, scanCancellationToken,
                InspectFlowSourcePreviewAsync, code.Discover, inspectCode: code.ReadAsync, sourcePaths: FlowSourcePaths.Capture());
        }

        internal static Task<FlowSourceDiscoveryResult> DiscoverFlowSourcePreviewsAsync(string rootDirectory,
            IProgress<FlowSourceDiscoveryProgress> progress, CancellationToken token, CancellationToken scanToken,
            bool includeFiles, bool includeCode, Func<string, CancellationToken, Task<FlowSourceCatalogFile>> read,
            Func<FlowSourceCatalogFile[]> code, Func<FlowCSharpPlanSource, CancellationToken, Task<FlowSourceCatalogFile>> inspectCode)
        {
            RequireMainThread();
            string project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            return DiscoverFlowSourcesAsyncCore(project, rootDirectory, progress, token, scanToken, read, code, includeFiles, includeCode, inspectCode, FlowSourcePaths.Capture());
        }

        internal static async Task<FlowSourceDiscoveryResult> DiscoverFlowSourcesAsyncCore(string projectRoot, string rootDirectory,
            IProgress<FlowSourceDiscoveryProgress> progress, CancellationToken cancellationToken, CancellationToken scanCancellationToken,
            Func<string, CancellationToken, Task<FlowSourceCatalogFile>> inspect, Func<FlowSourceCatalogFile[]> discoverCode,
            bool includeFiles = true, bool includeCode = true,
            Func<FlowCSharpPlanSource, CancellationToken, Task<FlowSourceCatalogFile>> inspectCode = null, FlowSourcePaths sourcePaths = null)
        {
            var found = includeFiles ? await FlowYamlReadOnWorker(() => EnumerateFlowSources(projectRoot, rootDirectory, cancellationToken,
                scanCancellationToken, progress, sourcePaths), cancellationToken) : new FlowSourceEnumeration();
            foreach (var error in found.Errors)
                Logger.ReportFailure("FLOW", "Flow case scan was incomplete: " + rootDirectory, error, terminal: true);
            foreach (var warning in found.Diagnostics.Where(item => item.severity == "warning"))
                Logger.ReportWarning("FLOW", warning.code + ": " + warning.sourcePath);
            var files = found.Paths.Select(UninspectedFlowSource).ToList();
            FlowSourceCatalogFile[] codeSources = Array.Empty<FlowSourceCatalogFile>();
            cancellationToken.ThrowIfCancellationRequested();
            try { if (includeCode && !scanCancellationToken.IsCancellationRequested)
                    codeSources = await ReadCSharpFlowCatalogAsync(discoverCode, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                Logger.ReportFailure("FLOW", "Compiled C# Flow source discovery failed.", error, terminal: true);
                found.Diagnostics.Add(new FlowSourceDiagnostic { code = "FLOW_CSHARP_DISCOVERY_FAILED", severity = "error",
                    stage = "discovery", message = error.Message });
            }
            foreach (var file in codeSources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (scanCancellationToken.IsCancellationRequested) break;
                files.Add(file);
                progress?.Report(new FlowSourceDiscoveryProgress { discoveredFiles = files.Count,
                    currentPath = file.sourcePath, file = file });
                await Task.Yield();
            }
            bool stopped = found.Stopped || scanCancellationToken.IsCancellationRequested;
            int total = files.Count;
            progress?.Report(new FlowSourceDiscoveryProgress { discoveredFiles = total, discoveryComplete = true });
            // Publish discovered sources before reading their presentation data.
            await Task.Yield();
            for (int index = 0; index < files.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = files[index];
                progress?.Report(new FlowSourceDiscoveryProgress { discoveredFiles = total, discoveryComplete = true,
                    processedFiles = index, currentPath = file.sourcePath });
                if (file.csharpSource == null)
                {
                    try { file = await inspect(file.sourcePath, cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        Logger.ReportFailure("FLOW", "Flow source inspection failed: " + file.sourcePath, error, terminal: true);
                        file = new FlowSourceCatalogFile { sourcePath = file.sourcePath, sourceFormat = file.sourceFormat, unvalidated = true,
                            preview = new FlowSourcePreview {
                                diagnostics = new[] { new FlowSourceDiagnostic { code = "FLOW_SOURCE_INSPECTION_FAILED",
                                    severity = "error", stage = "discovery", sourcePath = file.sourcePath,
                                    message = "来源读取失败（" + error.GetType().Name + "）。请查看 Console 中的原始异常。" } } } };
                    }
                    files[index] = file;
                }
                else if (inspectCode != null)
                    files[index] = file = await inspectCode(file.csharpSource, cancellationToken);
                progress?.Report(new FlowSourceDiscoveryProgress { discoveredFiles = total,
                    processedFiles = index + 1, currentPath = file.sourcePath, file = file, discoveryComplete = true });
                await Task.Yield();
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new FlowSourceDiscoveryResult { rootDirectory = rootDirectory, files = files.ToArray(),
                complete = !stopped && found.Diagnostics.Count == 0, scanStopped = stopped, diagnostics = found.Diagnostics.ToArray() };
        }

        private static FlowSourceCatalogFile UninspectedFlowSource(string path) => new() {
            sourcePath = path, sourceFormat = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "json" : "yaml",
            validationPending = true
        };

        private static FlowSourceEnumeration EnumerateFlowSources(string projectRoot, string rootDirectory, CancellationToken token,
            CancellationToken scanToken, IProgress<FlowSourceDiscoveryProgress> progress, FlowSourcePaths sourcePaths)
        {
            var result = new FlowSourceEnumeration();
            void CheckCancellation() { token.ThrowIfCancellationRequested(); scanToken.ThrowIfCancellationRequested(); }
            void Failure(string path, Exception error)
            {
                result.Errors.Add(error);
                result.Diagnostics.Add(new FlowSourceDiagnostic { code = "FLOW_SOURCE_SCAN_FAILED", severity = "error",
                    stage = "discovery", sourcePath = path, path = path,
                    message = "目录读取失败（" + error.GetType().Name + "），扫描结果不完整。" });
            }
            try
            {
                CheckCancellation();
                sourcePaths ??= new FlowSourcePaths(projectRoot);
                string logicalRoot = FlowSourcePaths.Normalize(projectRoot, rootDirectory);
                string root = sourcePaths.Resolve(logicalRoot);
                var pending = new Stack<string>(); pending.Push(root);
                while (pending.Count > 0)
                {
                    CheckCancellation();
                    string directory = pending.Pop();
                    try
                    {
                        foreach (string path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                        {
                            CheckCancellation();
                            if (path.EndsWith(".flow.json", StringComparison.OrdinalIgnoreCase)
                                || path.EndsWith(".flow.yaml", StringComparison.OrdinalIgnoreCase))
                            {
                                string source = logicalRoot + "/" + path.Substring(root.Length + 1).Replace('\\', '/');
                                result.Paths.Add(source);
                                progress?.Report(new FlowSourceDiscoveryProgress { discoveredFiles = result.Paths.Count,
                                    currentPath = source, file = UninspectedFlowSource(source) });
                            }
                        }
                        foreach (string child in Directory.EnumerateDirectories(directory).OrderByDescending(path => path, StringComparer.Ordinal))
                        {
                            CheckCancellation();
                            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                                result.Diagnostics.Add(new FlowSourceDiagnostic { code = "FLOW_SOURCE_SCAN_LINK_SKIPPED",
                                    severity = "warning", stage = "discovery", sourcePath = child, path = child,
                                    message = "链接目录未进入，扫描范围不完整。" });
                            else if (!Path.GetFileName(child).EndsWith("~", StringComparison.Ordinal) && !Path.GetFileName(child).StartsWith(".", StringComparison.Ordinal)) pending.Push(child);
                        }
                    }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                    { Failure(directory, error); }
                }
            }
            catch (OperationCanceledException) when (scanToken.IsCancellationRequested && !token.IsCancellationRequested)
            { result.Stopped = true; }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException || error is NotSupportedException)
            { Failure(rootDirectory, error); }
            result.Paths.Sort(StringComparer.Ordinal);
            return result;
        }

        public static Task<FlowSourceCatalogFile> InspectFlowSourceAsync(string sourcePath, CancellationToken cancellationToken = default)
        {
            RequireMainThread();
            string format = sourcePath?.EndsWith(".json", StringComparison.OrdinalIgnoreCase) == true ? "json" : "yaml";
            return InspectFlowSourceRequestAsync(new FlowSourceValidationRequest { sourcePath = sourcePath, sourceFormat = format },
                sourcePath, format, cancellationToken);
        }

        private static async Task<FlowSourceCatalogFile> InspectFlowSourceRequestAsync(FlowSourceValidationRequest request,
            string sourcePath, string format, CancellationToken cancellationToken)
        {
            string prepared = null;
            Task OnMainThread(Action action, CancellationToken token)
            { RequireMainThread(); token.ThrowIfCancellationRequested(); action(); return Task.CompletedTask; }
            var validation = await ValidateFlowSourceAsyncCore(request, OnMainThread, cancellationToken, json => prepared = json);
            if (request.sourceText != null) LabelCSharpValidation(validation, sourcePath);
            var file = new FlowSourceCatalogFile { sourcePath = sourcePath, sourceFormat = format,
                sourceSha256 = validation.sourceSha256, validation = validation };
            var rows = validation.document?.selection ?? Array.Empty<FlowSourceSelectionSummary>();
            bool individual = prepared != null && rows.Length > 0
                && rows.All(row => !string.IsNullOrWhiteSpace(row.selectionId))
                && rows.Select(row => row.selectionId).Distinct(StringComparer.Ordinal).Count() == rows.Length
                && ((!validation.ok && validation.diagnostics.Any(item => !string.IsNullOrEmpty(item.selectionId)
                    || item.stage == "argumentSchema" || item.stage == "argumentBusiness")) || (validation.ok && !validation.executionSupported));
            var statuses = new List<FlowSourceSelectionStatus>();
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FlowSourceValidationResult selected = validation;
                if (individual)
                {
                    selected = await ValidatePreparedFlowSourceAsync(prepared, sourcePath, validation.sourceSha256,
                        new[] { row.selectionId }, cancellationToken);
                }
                statuses.Add(new FlowSourceSelectionStatus { selection = row, ok = selected.ok,
                    argumentsComplete = selected.ok && !selected.deferredChecks.Any(item => item.selectionId == row.selectionId),
                    executionSupported = selected.executionSupported,
                    executionRejectionCode = selected.executionRejectionCode,
                    diagnostics = selected.diagnostics.Where(item => string.IsNullOrEmpty(item.selectionId) || item.selectionId == row.selectionId).ToArray(),
                    deferredChecks = selected.deferredChecks.Where(item => item.selectionId == row.selectionId).ToArray() });
                if (individual) await Task.Yield();
            }
            file.selection = statuses.ToArray();
            // A catalog stores diagnostics and summaries, never N copies of executable source snapshots.
            validation.authoredPlanJson = "";
            return file;
        }

        /// <summary>Checks only already discovered sources; does not discover files or alter validation results.</summary>
        public static async Task<string[]> FindChangedFlowSourcesAsync(FlowSourceCatalogFile[] files,
            CancellationToken cancellationToken = default)
        {
            RequireMainThread();
            if (files == null) throw new ArgumentNullException(nameof(files));
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var sourcePaths = FlowSourcePaths.Capture();
            var changedCode = files.Any(file => file.csharpSource != null)
                ? FindChangedCSharpFlowSources(files) : Array.Empty<string>();
            var frozen = files.Where(file => file.csharpSource == null)
                .Select(file => (file.sourcePath, file.sourceFormat, file.sourceSha256)).ToArray();
            var errors = new List<(string Path, Exception Error)>();
            var changed = await FlowYamlReadOnWorker(() => {
                var paths = new List<string>();
                foreach (var file in frozen)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var source = ReadFlowValidationSource(new FlowSourceValidationRequest {
                            sourcePath = file.sourcePath, sourceFormat = file.sourceFormat }, projectRoot, sourcePaths: sourcePaths);
                        if (!string.Equals(source.Hash, file.sourceSha256, StringComparison.Ordinal)) paths.Add(file.sourcePath);
                    }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException
                        || error is FormatException || error is ArgumentException || error is FlowArgumentValidationException)
                    { paths.Add(file.sourcePath); errors.Add((file.sourcePath, error)); }
                }
                return paths.ToArray();
            }, cancellationToken);
            foreach (var error in errors)
                Logger.ReportFailure("FLOW", "Flow source freshness could not be verified: " + error.Path, error.Error, terminal: true);
            return changed.Concat(changedCode).ToArray();
        }

        private static async Task<FlowSourceValidationResult> ValidatePreparedFlowSourceAsync(string prepared, string path,
            string hash, string[] selectionIds, CancellationToken token, FlowRunnerExecutionPolicy runnerPolicy = null)
        {
            RequireMainThread();
            var result = new FlowSourceValidationResult { sourcePath = path, sourceSha256 = hash };
            try
            {
                string selected = await FlowYamlReadOnWorker(() => SelectFlowValidationRows(runnerPolicy?.Apply(prepared) ?? prepared, selectionIds), token);
                token.ThrowIfCancellationRequested();
                var validation = ValidateFlowPlan(selected, Registry.CoreRegistry, out var compiledPlan);
                result.compiledPlan = compiledPlan;
                AttachFlowSourceLocations(validation, selected, path);
                result.ok = validation.ok; result.argumentsComplete = validation.argumentsComplete;
                result.executionSupported = validation.executionSupported; result.diagnostics = validation.diagnostics;
                result.executionRejectionCode = validation.executionRejectionCode;
                result.deferredChecks = validation.deferredChecks; result.planHash = validation.planHash; result.hashFormat = validation.hashFormat;
                result.authoredPlanJson = validation.ok ? selected : "";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                result.diagnostics = new[] { new FlowSourceDiagnostic { code = error is FlowArgumentValidationException field ? field.Code
                    : "FLOW_SOURCE_SELECTION_INVALID", path = error is FlowArgumentValidationException argument ? argument.FieldPath : "$",
                    stage = "definition", severity = "error", sourcePath = path, message = error.Message } };
                Logger.ReportFailure("FLOW", "Flow selection validation failed: " + path, error, terminal: true);
            }
            return result;
        }
    }
}
