using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>An immutable authored document. Catalog data is presentation only, never executable authority.</summary>
    public sealed class FlowPreparedCSharpSource
    {
        public string SourceKey { get; }
        public string ImplementationRevision { get; }
        public FlowSourceCatalogFile Catalog { get; }
        internal string PlanJson { get; }
        internal string SourceSha256 { get; }
        private readonly FlowSourceValidationResult _buildFailure;
        internal FlowPreparedCSharpSource(FlowCSharpPlanSource source, string json, FlowSourceCatalogFile catalog)
        {
            SourceKey = source.sourceKey; ImplementationRevision = source.implementationRevision;
            PlanJson = json; Catalog = catalog;
            SourceSha256 = catalog.sourceSha256;
            if (json == null) _buildFailure = FlowJson.Copy(catalog.validation);
        }
        internal FlowSourceValidationResult CopyBuildFailure() => FlowJson.Copy(_buildFailure);
    }

    public sealed partial class FlowExecutionService
    {
        /// <summary>Compiled declarations only. No factory, fixture, Step or run is invoked.</summary>
        public static FlowCSharpPlanSource[] DiscoverCSharpFlowSources()
        {
            RequireMainThread();
            var sources = new FlowPlanSourceDiscovery().Catalog();
            foreach (var source in sources.Where(source => !source.valid))
                foreach (var diagnostic in source.diagnostics)
                    Logger.ReportFailure("FLOW", "C# Flow source declaration: " + source.sourceKey,
                        new FormatException(diagnostic.code + ": " + diagnostic.message), terminal: true);
            return sources;
        }

        private static FlowSourceCatalogFile CSharpCatalogPlaceholder(FlowCSharpPlanSource source) => new() {
            sourcePath = source.sourceKey, sourceFormat = "csharp", csharpSource = source, pending = source.valid,
            validation = new FlowSourceValidationResult { sourcePath = source.sourceKey, diagnostics = source.diagnostics }
        };

        // A presentation is deliberately separate from FlowPreparedCSharpSource: it carries no
        // validation receipt, plan hash or executable authority, including after cache restore.
        // One reader belongs to one scan/refresh. Its metadata is built on a worker and reused
        // for every source in that operation; no builder or capture delegate enters the display cache.
        internal sealed class CSharpPreviewScan
        {
            private readonly Func<FlowPlanSourceDiscovery> _discover;
            private FlowPlanSourceDiscovery _discovery;
            internal CSharpPreviewScan(Func<FlowPlanSourceDiscovery> discover = null) =>
                _discover = discover ?? (() => new FlowPlanSourceDiscovery());

            internal FlowSourceCatalogFile[] Discover() => (_discovery ??= _discover()).Catalog()
                .Select(CSharpCatalogPlaceholder).ToArray();

            internal Task<FlowSourceCatalogFile> ReadAsync(FlowCSharpPlanSource source, CancellationToken token)
            {
                RequireMainThread();
                token.ThrowIfCancellationRequested();
                var actual = _discovery.DescribeSource(source.sourceKey, source.implementationRevision);
                string captured = null;
                return ReadCSharpFlowSourcePreviewAsyncCore(actual,
                    (key, revision) => _discovery.Build(key, revision, captured), token,
                    () => captured = _discovery.Capture(actual.sourceKey, actual.implementationRevision));
            }
        }

        internal static async Task<FlowSourceCatalogFile[]> ReadCSharpFlowCatalogAsync(
            Func<FlowSourceCatalogFile[]> discover, CancellationToken token)
        {
            var files = await FlowYamlReadOnWorker(discover, token);
            token.ThrowIfCancellationRequested();
            foreach (var file in files.Where(file => file.csharpSource?.valid == false))
                foreach (var diagnostic in file.csharpSource.diagnostics)
                    Logger.ReportFailure("FLOW", "C# Flow source declaration: " + file.sourcePath,
                        new FormatException(diagnostic.code + ": " + diagnostic.message), terminal: true);
            return files;
        }

        internal static async Task<FlowSourceCatalogFile> ReadCSharpFlowSourcePreviewAsyncCore(FlowCSharpPlanSource source,
            Func<string, string, string> build, CancellationToken token, Action capture = null)
        {
            RequireMainThread();
            var frozen = FlowJson.Copy(source);
            FlowSourceCatalogFile Presentation(FlowSourcePreview preview) => new() {
                sourcePath = frozen.sourceKey, sourceFormat = "csharp", csharpSource = frozen,
                unvalidated = true, preview = preview,
                selection = (preview.document?.selection ?? Array.Empty<FlowSourceSelectionSummary>())
                    .Select(row => new FlowSourceSelectionStatus { selection = row }).ToArray()
            };
            token.ThrowIfCancellationRequested();
            if (!frozen.valid) return Presentation(new FlowSourcePreview { diagnostics = frozen.diagnostics });
            string stage = "capture";
            try
            {
                capture?.Invoke();
                token.ThrowIfCancellationRequested();
                stage = "construction";
                // Existing builders retain their main-thread contract. Only explicit opt-in
                // moves construction to a worker; capture already produced an immutable string.
                string json = frozen.backgroundSafe
                    ? await FlowYamlReadOnWorker(() => build(frozen.sourceKey, frozen.implementationRevision), token)
                    : build(frozen.sourceKey, frozen.implementationRevision);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(json)) throw new FormatException("FLOW_CSHARP_SOURCE_EMPTY");
                if (json.Length > FlowSourceMaximumBytes) throw new FormatException("FLOW_SOURCE_INPUT_LIMIT");
                stage = "syntax";
                var preview = await FlowYamlReadOnWorker(() => {
                    if (Encoding.UTF8.GetByteCount(json) > FlowSourceMaximumBytes) throw new FormatException("FLOW_SOURCE_INPUT_LIMIT");
                    return DescribeFlowSourcePreview(json, false, token);
                }, token);
                token.ThrowIfCancellationRequested();
                CloseFlowPresentationDiagnostics("FlowRunner.CSharpPreview:" + frozen.sourceKey);
                return Presentation(preview);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                ReportFlowPresentationFailure("FlowRunner.CSharpPreview:" + frozen.sourceKey,
                    "生成 C# 展示内容：" + frozen.sourceKey, error);
                return Presentation(new FlowSourcePreview { diagnostics = new[] { new FlowSourceDiagnostic {
                    code = "FLOW_CSHARP_PREVIEW_FAILED", severity = "error", stage = stage,
                    sourcePath = frozen.sourceKey, message = "C# 展示生成失败：" + error.Message
                } } });
            }
        }

        /// <summary>Explicit preparation: one quick synchronous construction, then ordinary read-only source validation.</summary>
        public static Task<FlowPreparedCSharpSource> PrepareCSharpFlowSourceAsync(FlowCSharpPlanSource source,
            CancellationToken cancellationToken = default) =>
            ObserveSourcePreparationAsync(token => PrepareCSharpFlowSourceAsyncCore(source, () => new FlowPlanSourceDiscovery(), token),
                checked(ClockNow + UPilotFlowProjectSettings.instance.RunnerPreparationTimeoutSeconds * 1000L),
                cancellationToken, RetainPendingSourcePreparation);

        internal static async Task<FlowPreparedCSharpSource> PrepareCSharpFlowSourceAsyncCore(FlowCSharpPlanSource source,
            Func<FlowPlanSourceDiscovery> discover, CancellationToken cancellationToken)
        {
            RequireMainThread();
            if (source == null) throw new ArgumentNullException(nameof(source));
            // Do not retain caller-writable descriptor values across awaits as execution authority.
            var frozen = FlowJson.Copy(source);
            var file = CSharpCatalogPlaceholder(frozen);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var discovery = await FlowYamlReadOnWorker(discover, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                string captured = discovery.Capture(frozen.sourceKey, frozen.implementationRevision);
                cancellationToken.ThrowIfCancellationRequested();
                // Run preparation always constructs afresh on the main thread, even for display opt-ins.
                string json = discovery.Build(frozen.sourceKey, frozen.implementationRevision, captured);
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(json))
                    throw new FlowArgumentValidationException("FLOW_CSHARP_SOURCE_EMPTY", "return",
                        "A complete FlowPlan JSON document is required.");
                if (json.Length > FlowSourceMaximumBytes)
                    throw new FlowArgumentValidationException("FLOW_SOURCE_INPUT_LIMIT", "return", "The generated plan exceeds 4 MiB.");
                if (await FlowYamlReadOnWorker(() => Encoding.UTF8.GetByteCount(json), cancellationToken) > FlowSourceMaximumBytes)
                    throw new FlowArgumentValidationException("FLOW_SOURCE_INPUT_LIMIT", "return", "The generated plan exceeds 4 MiB.");
                string projectRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(UnityEngine.Application.dataPath, ".."));
                var groupRegistry = Registry.CoreRegistry;
                var sourcePaths = FlowSourcePaths.Capture();
                json = await FlowYamlReadOnWorker(() => new FlowStepGroupExpander(projectRoot, cancellationToken, groupRegistry, sourcePaths.Resolve).Expand(json), cancellationToken);
                file = await InspectFlowSourceRequestAsync(new FlowSourceValidationRequest {
                    sourceFormat = "json", sourceText = json }, frozen.sourceKey, "csharp", cancellationToken);
                file.csharpSource = frozen;
                // Keep generated presentation across reopen without retaining execution authority.
                if (file.validation?.ok == true)
                    file.preview = await FlowYamlReadOnWorker(() => DescribeFlowSourcePreview(json, false, cancellationToken), cancellationToken);
                return new FlowPreparedCSharpSource(frozen, json, file);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                Logger.ReportFailure("FLOW", "C# Flow plan construction failed: " + frozen.sourceKey, error, terminal: true);
                file.pending = false;
                file.validation = CSharpSourceFailure(frozen.sourceKey, error is FlowArgumentValidationException field
                    ? field.Code : "FLOW_CSHARP_SOURCE_BUILD_FAILED", error.Message);
                return new FlowPreparedCSharpSource(frozen, null, file);
            }
        }

        /// <summary>Validates the exact frozen string; never calls the source method again.</summary>
        public static Task<FlowSourceValidationResult> ValidatePreparedCSharpFlowSourceAsync(
            FlowPreparedCSharpSource prepared, string[] selectionIds = null, CancellationToken cancellationToken = default) =>
            ObserveSourcePreparationAsync(token => ValidatePreparedCSharpFlowSourceAsyncCore(prepared, selectionIds, token, null),
                checked(ClockNow + UPilotFlowProjectSettings.instance.RunnerPreparationTimeoutSeconds * 1000L),
                cancellationToken, RetainPendingSourcePreparation);

        internal static Task<FlowSourceValidationResult> ValidatePreparedCSharpFlowSourceForRunnerAsync(
            FlowPreparedCSharpSource prepared, string[] selectionIds, FlowRunnerExecutionPolicy policy, CancellationToken token) =>
            ObserveSourcePreparationAsync(bounded => ValidatePreparedCSharpFlowSourceAsyncCore(prepared, selectionIds, bounded, policy ?? throw new ArgumentNullException(nameof(policy))),
                checked(ClockNow + UPilotFlowProjectSettings.instance.RunnerPreparationTimeoutSeconds * 1000L),
                token, RetainPendingSourcePreparation);

        private static async Task<FlowSourceValidationResult> ValidatePreparedCSharpFlowSourceAsyncCore(
            FlowPreparedCSharpSource prepared, string[] selectionIds, CancellationToken cancellationToken, FlowRunnerExecutionPolicy runnerPolicy)
        {
            RequireMainThread();
            if (prepared == null) throw new ArgumentNullException(nameof(prepared));
            cancellationToken.ThrowIfCancellationRequested();
            if (!new FlowPlanSourceDiscovery().IsCurrent(prepared.SourceKey, prepared.ImplementationRevision))
            {
                var failure = CSharpSourceFailure(prepared.SourceKey, "FLOW_CSHARP_SOURCE_STALE",
                    "C# 来源已改变或声明无效，请重新扫描并生成计划。");
                Logger.ReportFailure("FLOW", "Frozen C# Flow source is no longer current: " + prepared.SourceKey,
                    new FormatException(failure.diagnostics[0].message), terminal: true);
                return failure;
            }
            if (prepared.PlanJson == null) return prepared.CopyBuildFailure();
            var frozenIds = selectionIds == null ? null : (string[])selectionIds.Clone();
            return await ValidatePreparedFlowSourceAsync(prepared.PlanJson, prepared.SourceKey,
                prepared.SourceSha256, frozenIds, cancellationToken, runnerPolicy);
        }

        private static FlowSourceValidationResult CSharpSourceFailure(string path, string code, string message) => new() {
            sourcePath = path, diagnostics = new[] { new FlowSourceDiagnostic {
                code = code, message = message, path = "$", sourcePath = path, severity = "error", stage = "construction"
            } }
        };

        private static void LabelCSharpValidation(FlowSourceValidationResult validation, string sourceKey)
        {
            validation.sourcePath = sourceKey;
            foreach (var diagnostic in validation.diagnostics.Where(item => string.IsNullOrEmpty(item.sourcePath) || item.sourcePath == "<inline>"))
                diagnostic.sourcePath = sourceKey;
        }

        private static string[] FindChangedCSharpFlowSources(FlowSourceCatalogFile[] files)
        {
            var discovery = new FlowPlanSourceDiscovery();
            return files.Where(file => file.csharpSource != null
                && !discovery.IsCurrent(file.csharpSource.sourceKey, file.csharpSource.implementationRevision))
                .Select(file => file.sourcePath).ToArray();
        }
    }
}
