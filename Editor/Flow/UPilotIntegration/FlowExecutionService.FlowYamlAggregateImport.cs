using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        private const string FlowYamlAggregateImportContract = "upilot.flow.yaml-import/4";
        [Serializable] internal sealed class FlowYamlImportWireSelection
        {
            public int batchSize, batchOffset, totalAll, selectedCount, nextOffset;
            public bool hasMore;
        }
        [Serializable] internal sealed class FlowYamlImportWireRunOptions
        {
            public bool Headed, DebugOnFailure, StopOnFirstFailure, ContinueOnStepFailure, ScreenshotOnFailure;
            public bool RequireOfficialHost, RequireOfficialPointerDriver, RequireInputSystemKeyboardDriver;
            public bool Unattended, EnableVerboseLog, GenerateSingleReport;
            public int DefaultTimeoutMs, PauseTimeoutMs, PreStepDelayMs, CaseIndex, TotalCases;
            public string ReportOutputPath, ScreenshotPath, ExecutionSource, PauseTimeoutPolicy, LogLevel;
        }
        [Serializable] internal sealed class FlowYamlImportWireProfile
        {
            public string profileRevision, configurationPolicy, configurationIdentity, probeStepId, actionStepIdsJson, fixtureBindingsJson;
            public long totalBudgetMs;
            public int defaultTimeoutMs, cleanupTimeoutMs;
            public FlowYamlImportWireRunOptions runOptions;
        }
        [Serializable] internal sealed class FlowYamlImportWireSourceReceipt
        {
            public string sourcePath, sourceSha256, normalizedSourceJson, frozenDataJson, frozenDataSha256;
            public string[] caseIds, selectionIds;
            public FlowYamlImportWireExternalData externalData;
        }
        [Serializable] internal sealed class FlowYamlAggregateImportWireResult
        {
            public string contract = FlowYamlAggregateImportContract;
            public bool ok, started, emptySelection;
            public string authoredPlanJson;
            public FlowYamlImportWireSourceReceipt[] sources;
            public FlowYamlImportWireProfile effectiveOptions;
            public FlowYamlImportWireSelection selection;
            public FlowValidationResult flowValidation;
            public FlowYamlImportWireDiagnostic[] diagnostics;
        }

        /// <summary>Read-only import on the Unity main thread. Does not admit, start or acquire fixtures.</summary>
        public static async Task<string> ImportFlowYamlPlanJsonAsync(string requestJson, CancellationToken cancellationToken = default)
        {
            RequireMainThread();
            if (SynchronizationContext.Current == null)
                throw new InvalidOperationException("FLOW_YAML_UNITY_SYNCHRONIZATION_CONTEXT_REQUIRED");
            Task OnMainThread(Action action, CancellationToken token)
            { RequireMainThread(); token.ThrowIfCancellationRequested(); action(); return Task.CompletedTask; }
            if (await FlowYamlReadOnWorker(() => IsFlowYamlAggregateImport(requestJson), cancellationToken))
                return JsonUtility.ToJson(await ImportFlowYamlAggregatePlanAsync(requestJson, OnMainThread, cancellationToken));
            return JsonUtility.ToJson(await ImportFlowYamlPlanAsync(requestJson, OnMainThread, cancellationToken));
        }

        private static bool IsFlowYamlAggregateImport(string json) =>
            YamlText(YamlField(FlowYamlJson(json), "contract")) == FlowYamlAggregateImportContract;

        private static FlowYamlAggregatePlanImportRequest DecodeFlowYamlAggregateImportJson(string json, string projectRoot)
        {
            var root = FlowYamlJson(json);
            YamlFields(root, new[] { "contract", "sources", "options" });
            if (YamlText(YamlField(root, "contract")) != FlowYamlAggregateImportContract)
                throw new FormatException("FLOW_YAML_CONTRACT_UNSUPPORTED");
            var sources = YamlField(root, "sources");
            FlowStepJsonCodec.RequireType(sources, "array");
            if (sources.Elements().Count() > 1000) throw new FormatException("FLOW_YAML_SOURCE_LIMIT");
            long totalBytes = 0;
            var decoded = sources.Elements().Select(source => {
                YamlFields(source, new[] { "sourcePath", "rawBase64", "expectedSha256" }, "externalData");
                byte[] bytes = YamlBytes(YamlField(source, "rawBase64"));
                totalBytes += bytes.Length;
                if (totalBytes > FlowYamlMaximumBytes) throw new FormatException("FLOW_YAML_AGGREGATE_INPUT_LIMIT");
                var external = YamlField(source, "externalData");
                FlowYamlPlanExternalData data = null;
                if (external != null)
                {
                    YamlFields(external, new[] { "resolvedPath", "rawBase64", "expectedSha256" });
                    byte[] externalBytes = YamlBytes(YamlField(external, "rawBase64"));
                    totalBytes += externalBytes.Length;
                    if (totalBytes > FlowYamlMaximumBytes) throw new FormatException("FLOW_YAML_AGGREGATE_INPUT_LIMIT");
                    data = new FlowYamlPlanExternalData(YamlText(YamlField(external, "resolvedPath")),
                        externalBytes, YamlHash(YamlField(external, "expectedSha256")));
                }
                return new FlowYamlAggregateSource(bytes, YamlText(YamlField(source, "sourcePath")),
                    YamlHash(YamlField(source, "expectedSha256")), data);
            }).ToArray();
            var options = YamlField(root, "options");
            YamlFields(options, new[] { "configurationPolicy", "runOptions", "selection" }, "totalBudgetMs",
                "defaultTimeoutMs", "cleanupTimeoutMs", "actionStepIds", "probeStepId", "fixtureBinding", "sourceSelection");
            if (YamlText(YamlField(options, "configurationPolicy")) != "project-defaults")
                throw new FormatException("FLOW_YAML_CONFIGURATION_POLICY_UNSUPPORTED");
            YamlRunOptions(YamlField(options, "runOptions"));
            var selection = YamlField(options, "selection");
            YamlFields(selection, new[] { "batchSize", "batchOffset", "totalAll", "selectedCount", "hasMore", "nextOffset" });
            YamlInteger(YamlField(selection, "batchSize"), int.MinValue, int.MaxValue);
            foreach (string name in new[] { "batchOffset", "totalAll", "selectedCount", "nextOffset" })
                YamlInteger(YamlField(selection, name), 0, int.MaxValue);
            FlowStepJsonCodec.RequireType(YamlField(selection, "hasMore"), "boolean");
            string sourceSelection = YamlField(options, "sourceSelection") == null ? "supplied" : YamlText(YamlField(options, "sourceSelection"));
            if (sourceSelection != "supplied")
                throw new FormatException("FLOW_YAML_SOURCE_SELECTION_UNSUPPORTED");
            if (sourceSelection == "supplied" && decoded.Select(source => source.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != decoded.Length)
                throw new FormatException("FLOW_YAML_SOURCE_DUPLICATE");
            if (sourceSelection == "supplied" && YamlInteger(YamlField(selection, "selectedCount"), 0, int.MaxValue) != decoded.Length)
                throw new FormatException("FLOW_YAML_SELECTION_SOURCE_MISMATCH");
            foreach (string name in new[] { "totalBudgetMs", "defaultTimeoutMs", "cleanupTimeoutMs" })
                if (YamlField(options, name) != null) YamlInteger(YamlField(options, name), 1,
                    name == "totalBudgetMs" ? long.MaxValue : int.MaxValue);
            if (YamlField(options, "actionStepIds") != null) YamlMap(YamlField(options, "actionStepIds"));
            foreach (string name in new[] { "probeStepId" })
                if (YamlField(options, name) != null) YamlText(YamlField(options, name));
            YamlFixture(YamlField(options, "fixtureBinding"));
            return new FlowYamlAggregatePlanImportRequest(decoded, YamlJsonValue(options), projectRoot);
        }

        internal static async Task<FlowYamlAggregateImportWireResult> ImportFlowYamlAggregatePlanAsync(string requestJson,
            Func<Action, CancellationToken, Task> onMainThread, CancellationToken token)
        {
            if (onMainThread == null) throw new ArgumentNullException(nameof(onMainThread));
            IFlowYamlAggregatePlanImportService service = null;
            IFlowStepRegistry registry = null;
            IFlowPlanCompilerService compiler = null;
            string projectRoot = null;
            await onMainThread(() => {
                RequireMainThread(); token.ThrowIfCancellationRequested();
                service = FlowServiceBinding.RequireService<IFlowYamlAggregatePlanImportService>();
                registry = Registry.CoreRegistry;
                compiler = FlowServiceBinding.RequireService<IFlowPlanCompilerService>();
                projectRoot = UPilotProjectConfig.ProjectRoot;
            }, token);
            var request = await FlowYamlReadOnWorker(() => DecodeFlowYamlAggregateImportJson(requestJson, projectRoot), token);
            var sources = await FlowYamlReadOnWorker(() => service.PrepareSources(request, token), token);
            string configuration = null;
            await onMainThread(() => { RequireMainThread(); token.ThrowIfCancellationRequested(); configuration = sources.CaptureConfiguration(); }, token);
            var prepared = await FlowYamlReadOnWorker(() => sources.Prepare(configuration, registry, token), token);
            FlowYamlAggregatePlanImportResult imported = null;
            FlowValidationResult validation = null;
            await onMainThread(() => {
                RequireMainThread(); token.ThrowIfCancellationRequested();
                var host = new FlowUnityV2PlanValidationHost();
                imported = prepared.Compile(compiler, host);
                if (imported.Compilation != null) validation = DescribeFlowCompilation(imported.Compilation, host);
                foreach (var diagnostic in imported.Diagnostics)
                {
                    if (imported.Compilation?.Diagnostics.Any(item => item.Code == diagnostic.Code && item.Message == diagnostic.Message) == true) continue;
                    string context = "YAML aggregate import: " + diagnostic.Code + " at " + diagnostic.Path
                        + " (" + diagnostic.Line + ":" + diagnostic.Column + "): " + diagnostic.Message;
                    if (diagnostic.Severity == "error") Logger.ReportFailure("FLOW", context, diagnostic.Exception, terminal: true);
                    else if (diagnostic.Severity == "warning") Logger.ReportWarning("FLOW", context);
                }
            }, token);
            token.ThrowIfCancellationRequested();
            return await FlowYamlReadOnWorker(() => new FlowYamlAggregateImportWireResult {
                ok = imported.Ok, emptySelection = imported.EmptySelection, started = false,
                authoredPlanJson = imported.Ok && !imported.EmptySelection ? imported.Request.Json : "",
                effectiveOptions = JsonUtility.FromJson<FlowYamlImportWireProfile>(imported.EffectiveOptionsJson),
                selection = JsonUtility.FromJson<FlowYamlImportWireSelection>(imported.SelectionJson), flowValidation = validation,
                sources = imported.Sources.Select((receipt, index) => {
                    var source = receipt.Import;
                    var plan = source.Request == null ? null : FlowYamlJson(source.Request.Json);
                    string[] Ids(string field, string id) => plan == null ? Array.Empty<string>()
                        : YamlField(plan, field).Elements().Select(value => YamlText(YamlField(value, id))).ToArray();
                    byte[] bytes = source.ExternalData?.GetBytes();
                    return new FlowYamlImportWireSourceReceipt {
                        sourcePath = receipt.SourcePath, sourceSha256 = source.SourceSha256,
                        normalizedSourceJson = source.NormalizedSourceJson, frozenDataJson = source.FrozenDataJson,
                        frozenDataSha256 = source.FrozenDataSha256, caseIds = Ids("caseDefinitions", "caseId"),
                        selectionIds = Ids("selection", "selectionId"),
                        externalData = bytes == null ? null : new FlowYamlImportWireExternalData {
                            resolvedPath = source.ExternalData.ResolvedPath, rawSha256 = source.ExternalData.ExpectedSha256,
                            rawBase64 = Convert.ToBase64String(bytes), byteLength = bytes.Length }
                    };
                }).ToArray(),
                diagnostics = imported.Diagnostics.Select(item => new FlowYamlImportWireDiagnostic {
                    code = item.Code, path = item.Path, message = item.Message, severity = item.Severity,
                    line = item.Line, column = item.Column }).ToArray()
            }, token);
        }
    }
}
