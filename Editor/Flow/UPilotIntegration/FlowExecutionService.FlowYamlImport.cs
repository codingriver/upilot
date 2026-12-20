using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        [Serializable] internal sealed class FlowYamlImportWireDiagnostic
        { public string code, path, message, severity; public int line, column; }
        [Serializable] internal sealed class FlowYamlImportWireExternalData
        { public string resolvedPath, rawSha256, rawBase64; public int byteLength; }
        [Serializable] internal sealed class FlowYamlImportWireResult
        {
            public string contract = FlowYamlImportContract;
            public string sourceFormat;
            public FlowYamlImportWireSourceReceipt[] sources;
            public bool ok, started;
            public string sourceSha256, normalizedSourceJson, frozenDataJson, frozenDataSha256, authoredPlanJson;
            public FlowYamlImportWireExternalData externalData;
            public FlowValidationResult flowValidation;
            public FlowYamlImportWireDiagnostic[] diagnostics;
        }

        private static Task<T> FlowYamlReadOnWorker<T>(Func<T> read, CancellationToken token) => Task.Run(() => {
            token.ThrowIfCancellationRequested();
            try { return read(); }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested || error.CancellationToken != token)
            { throw new InvalidOperationException("FLOW_YAML_UNEXPECTED_CANCELLATION", error); }
        }, token);

        // The injected dispatcher is the existing Bridge observer, not a new scheduler or deadline owner.
        internal static async Task<FlowYamlImportWireResult> ImportFlowYamlPlanAsync(string requestJson,
            Func<Action, CancellationToken, Task> onMainThread, CancellationToken token,
            IFlowYamlPlanImportService importService = null, IFlowStepRegistry validationRegistry = null)
        {
            if (onMainThread == null) throw new ArgumentNullException(nameof(onMainThread));
            token.ThrowIfCancellationRequested();
            var request = await FlowYamlReadOnWorker(() => DecodeFlowYamlImportJson(requestJson), token);
            IFlowStepRegistry registry = null;
            IFlowPlanCompilerService compiler = null;
            await onMainThread(() => {
                RequireMainThread(); token.ThrowIfCancellationRequested();
                registry = validationRegistry ?? Registry.CoreRegistry;
                compiler = FlowServiceBinding.RequireService<IFlowPlanCompilerService>();
                request = new FlowYamlPlanImportRequest(request.GetSourceBytes(), request.SourcePath,
                    request.ExpectedSourceSha256, UPilotProjectConfig.ProjectRoot, FlowSourcePaths.Capture().Resolve);
                importService ??= FlowServiceBinding.RequireService<IFlowYamlPlanImportService>();
            }, token);
            token.ThrowIfCancellationRequested();
            var prepared = await FlowYamlReadOnWorker(() => importService.Prepare(request, registry), token);
            token.ThrowIfCancellationRequested();
            FlowYamlPlanImportResult imported = null;
            FlowValidationResult validation = null;
            await onMainThread(() => {
                RequireMainThread(); token.ThrowIfCancellationRequested();
                var host = new FlowUnityV2PlanValidationHost();
                imported = prepared.Compile(compiler, host);
                if (imported.Compilation != null)
                {
                    validation = DescribeFlowCompilation(imported.Compilation, host);
                    AttachFlowSourceLocations(validation, imported.Request.Json, request.SourcePath);
                }
                foreach (var diagnostic in imported.Diagnostics)
                {
                    // Core/host diagnostics already reached their original visible sink.
                    if (imported.Compilation?.Diagnostics.Any(item => item.Code == diagnostic.Code
                        && item.Message == diagnostic.Message) == true) continue;
                    string context = "YAML import: " + diagnostic.Code + " at " + diagnostic.Path
                        + " (" + diagnostic.Line + ":" + diagnostic.Column + "): " + diagnostic.Message;
                    if (diagnostic.Severity == "error")
                        Logger.ReportFailure("FLOW", context, diagnostic.Exception, terminal: true);
                    else if (diagnostic.Severity == "warning") Logger.ReportWarning("FLOW", context);
                }
            }, token);
            token.ThrowIfCancellationRequested();
            return await FlowYamlReadOnWorker(() => {
                var external = imported.ExternalData;
                byte[] bytes = external?.GetBytes();
                var nativePlan = request.SourceFormat == "native-yaml" && imported.Ok ? FlowYamlJson(imported.Request.Json) : null;
                return new FlowYamlImportWireResult {
                    contract = request.SourceFormat == "native-yaml" ? "upilot.flow.yaml-import/3" : FlowYamlImportContract,
                    sourceFormat = request.SourceFormat,
                    sources = nativePlan == null ? null : new[] { new FlowYamlImportWireSourceReceipt {
                        sourcePath = request.SourcePath, sourceSha256 = imported.SourceSha256, normalizedSourceJson = imported.NormalizedSourceJson,
                        caseIds = YamlField(nativePlan, "caseDefinitions").Elements().Select(c => YamlText(YamlField(c, "caseId"))).ToArray(),
                        selectionIds = FlowSuiteSource.Read(nativePlan, out _, required: true).Elements()
                            .Select(c => YamlText(YamlField(c, "selectionId"))).ToArray() } },
                    ok = imported.Ok, started = false, sourceSha256 = imported.SourceSha256,
                    normalizedSourceJson = imported.NormalizedSourceJson, frozenDataJson = imported.FrozenDataJson,
                    frozenDataSha256 = imported.FrozenDataSha256, authoredPlanJson = imported.Ok ? imported.Request.Json : "",
                    externalData = external == null ? null : new FlowYamlImportWireExternalData {
                        resolvedPath = external.ResolvedPath, rawSha256 = external.ExpectedSha256,
                        rawBase64 = Convert.ToBase64String(bytes), byteLength = bytes.Length },
                    flowValidation = validation,
                    diagnostics = imported.Diagnostics.Select(item => new FlowYamlImportWireDiagnostic {
                        code = item.Code, path = item.Path, message = item.Message, severity = item.Severity,
                        line = item.Line, column = item.Column }).ToArray(),
                };
            }, token);
        }

        private void RegisterFlowYamlImportCommands()
        {
            const string route = "automation.flow.yaml.import";
            _bridge.Router.Register(UPilotCommandRouter.FlowStepDescriptor(route, "import"), async (id, json, token) => {
                try
                {
                    token.ThrowIfCancellationRequested();
                    string requestJson = await FlowYamlReadOnWorker(() => DecodeFlowYamlImportCommand(json), token);
                    Func<Action, CancellationToken, Task> onMainThread = async (action, cancellation) => {
                        await _bridge.ObserveCommandOnMainThreadAsync(route, () => {
                            action(); return true;
                        }, cancellation);
                    };
                    if (await FlowYamlReadOnWorker(() => IsFlowYamlAggregateImport(requestJson), token))
                    {
                        var aggregate = await ImportFlowYamlAggregatePlanAsync(requestJson, onMainThread, token);
                        token.ThrowIfCancellationRequested();
                        await _bridge.SendResultAsync(id, route, aggregate, token);
                    }
                    else
                    {
                        var result = await ImportFlowYamlPlanAsync(requestJson, onMainThread, token);
                        token.ThrowIfCancellationRequested();
                        await _bridge.SendResultAsync(id, route, result, token);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (UPilotBridge.CommandObservationRejectedException error)
                {
                    await _bridge.SendErrorAsync(id, error.Code, error.Message, token, route,
                        new ErrorDetailPayload { stage = "queued_execution", outcome = "not_executed",
                            commandSubmitted = false, sideEffectsMayHaveOccurred = false });
                }
                catch (Exception error)
                {
                    string code = error is InvalidOperationException && error.Message.StartsWith("FLOW_SERVICE_NOT_AVAILABLE:", StringComparison.Ordinal)
                        ? "FLOW_YAML_IMPORT_UNSUPPORTED" : "FLOW_YAML_IMPORT_REQUEST_FAILED";
                    await _bridge.SendErrorAsync(id, code, error.Message, token, route,
                        errorDetail: null, exception: error);
                }
            });
        }
    }
}
