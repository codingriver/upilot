using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Editor;
using CodingRiver.UPilot.Flow.Yaml;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;



namespace CodingRiver.UPilot.Flow
{
    [Serializable] internal sealed class FlowClientState
    {
        public bool ok, started, terminal, cleanupPending, cleanupSucceeded;
        public string runId, suiteRunId, operationId, status, phase, error, detail;
        public string[] unresolvedResources;
        public FlowStepSuiteRun domain;
    }
    [Serializable] internal sealed class FlowClientControl
    { public string mode, grantId, lastCommandId, lastCommandKind, pauseTimeoutPolicy; public long deadlineUtcMs, pausedAtUtcMs, pauseDeadlineUtcMs; public bool terminal; }
    [Serializable] internal sealed class FlowClientImport
    {
        public bool ok, emptySelection;
        public FlowClientSource[] sources;
    }
    [Serializable] internal sealed class FlowClientSource
    { public string sourcePath, normalizedSourceJson; public string[] caseIds; }

    [Serializable] internal sealed class FlowClientNormalized { public FlowClientDefinition definition; }
    [Serializable] internal sealed class FlowClientDefinition { public string name; }

    /// <summary>Original identities and read-only queries, with identity-bound owner commands.</summary>
    public sealed class FlowClientBinding
    {
        public string RunId { get; }
        public string OperationId { get; }
        public string Source { get; }
        public string ServiceLifetime { get; }
        private string _stopDispatchReceipt;
        internal string StopDispatchReceipt => _stopDispatchReceipt;
        internal void SetStopDispatchReceipt(string receipt) => _stopDispatchReceipt = receipt;
        internal FlowClientBinding(string runId, string operationId, string source,
            string serviceLifetime = null, string stopDispatchReceipt = "")
        {
            RunId = runId; OperationId = operationId; Source = source ?? "";
            ServiceLifetime = serviceLifetime ?? FlowExecutionService.CurrentFlowServiceLifetime;
            if (string.IsNullOrWhiteSpace(RunId) || string.IsNullOrWhiteSpace(OperationId) || string.IsNullOrWhiteSpace(ServiceLifetime))
                throw new InvalidOperationException("FLOW_ORIGINAL_BINDING_IDENTITY_REQUIRED");
            _stopDispatchReceipt = stopDispatchReceipt ?? throw new ArgumentNullException(nameof(stopDispatchReceipt));
        }
        internal FlowClientState Read() => JsonUtility.FromJson<FlowClientState>(
            FlowExecutionService.FlowStateJson(RunId, OperationId));
        internal FlowClientControl ReadControl()
        {
            var state = Read();
            if (state.domain == null || state.terminal) return null;
            return JsonUtility.FromJson<FlowClientControl>(FlowExecutionService.FlowControlStateJson(RunId, OperationId));
        }
        private void RequireCurrentControlLifetime()
        {
            if (!string.Equals(ServiceLifetime, FlowExecutionService.CurrentFlowServiceLifetime, StringComparison.Ordinal))
            {
                var error = new InvalidOperationException("FLOW_CLIENT_SERVICE_LIFETIME_CHANGED");
                FlowExecutionService.ReportFlowPresentationFailure("flow-client-control",
                    "Historical client binding cannot dispatch into another service lifetime", error);
                throw error;
            }
        }
        internal void Control(string kind)
        {
            RequireCurrentControlLifetime();
            FlowExecutionService.ControlFlowJson(RunId, OperationId, Guid.NewGuid().ToString("N"), kind);
        }
        internal void Stop()
        {
            RequireCurrentControlLifetime();
            if (_stopDispatchReceipt.Length != 0) return;
            var state = Read();
            if (!state.terminal && state.domain?.cancelRequested != true)
            {
                // Mark dispatch before the call. This client never replays an unknown cancellation.
                _stopDispatchReceipt = "pending";
                string receipt = FlowExecutionService.CancelFlowJson(RunId, OperationId);
                if (string.IsNullOrEmpty(receipt)) throw new InvalidOperationException("FLOW_ORIGINAL_STOP_RECEIPT_UNVERIFIED");
                _stopDispatchReceipt = receipt;
            }
        }
    }

    /// <summary>Aggregate YAML authoring client over the ordinary public aggregate client; no execution engine.</summary>
    public sealed partial class FlowYamlClient
    {
        public async Task<FlowRunResult> RunAsync(FlowYamlRunRequest request,
            IReadOnlyList<(string path, string text)> inline = null, string initialControl = "",
            Action<FlowClientBinding> started = null)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            request.CancellationToken.ThrowIfCancellationRequested();
            var options = request.Options?.Clone() ?? new FlowRunOptions();
            options.Validate();
            string notificationScope = Guid.NewGuid().ToString("N");
            using var pending = FlowExecutionService.BeginPendingFlow("yaml-client-" + notificationScope);
            var eligible = FlowExecutionService.CaptureResetEligibility();
            try
            {
                string projectRoot = Directory.GetCurrentDirectory();
                var requirements = FlowFixtureRequirements.Capture(options);
                var packagePaths = FlowSourcePaths.Capture();
                var sources = await Task.Run(() => FreezeSources(request, inline, packagePaths), request.CancellationToken);
                if (request.RootOverride != null) await Task.Run(() => requirements.Inspect(sources, request.CancellationToken), request.CancellationToken);
                FlowExecutionService.RequireResetEligibility(eligible);
                object binding = request.RootOverride == null ? null : requirements.BorrowExact(request.RootOverride);
                var codec = new FlowYamlCodec();
                var runOptions = typeof(FlowRunOptions).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                    .ToDictionary(field => field.Name, field => field.GetValue(options), StringComparer.Ordinal);
                if (options.LogLevel == null)
                    runOptions.Remove(nameof(FlowRunOptions.LogLevel));
                if (options.DefaultTimeoutOverride.HasValue)
                    runOptions["DefaultTimeoutMs"] = options.DefaultTimeoutMs;
                var importOptions = new Dictionary<string, object> {
                    ["configurationPolicy"] = "project-defaults",
                    ["runOptions"] = runOptions,
                    ["selection"] = new Dictionary<string, object> {
                        ["batchSize"] = 0, ["batchOffset"] = request.CaseIndexOffset,
                        ["totalAll"] = request.TotalCases, ["selectedCount"] = sources.Count,
                        ["hasMore"] = false, ["nextOffset"] = request.CaseIndexOffset + sources.Count }
                };
                if (binding != null) importOptions["fixtureBinding"] = binding;
                string importJson = codec.SerializeJsonCompatible(new Dictionary<string, object> {
                    ["contract"] = "upilot.flow.yaml-import/4", ["sources"] = sources,
                    ["options"] = importOptions });
                var nativeSources = await Task.Run(() => sources.Cast<Dictionary<string, object>>().Count(source =>
                    FlowPlanSourceReader.IsNativePlan(Convert.FromBase64String((string)source["rawBase64"]))), request.CancellationToken);
                if (nativeSources > 0)
                {
                    if (sources.Count != 1 || nativeSources != 1 || request.RootOverride != null)
                        throw new InvalidOperationException("FLOW_NATIVE_YAML_SINGLE_SOURCE_REQUIRED");
                    importJson = codec.SerializeJsonCompatible(new Dictionary<string, object> {
                        ["contract"] = "upilot.flow.yaml-import/3", ["sourceFormat"] = "native-yaml", ["source"] = sources[0] });
                }
                FlowClientImport imported = null;
                FlowClientBinding owner = null;
                FlowFixtureContext context = null;
                Exception bindingFailure = null;
                bool bindingAttempted = false;
                var startedCases = new HashSet<string>(StringComparer.Ordinal);
                string importedEvidence = null;
                string terminalJson;
                FlowExecutionService.RequireResetEligibility(eligible);
                try { terminalJson = await FlowClient.RunFlowYamlPlanJsonAsync(importJson,
                    request.CancellationToken, stateJson => {
                        var state = JsonUtility.FromJson<FlowClientState>(stateJson);
                        if (!bindingAttempted)
                        {
                            bindingAttempted = true; // Binding is attempted once; observer polling must never replay it.
                            try
                            {
                                if (string.IsNullOrWhiteSpace(state?.suiteRunId) || string.IsNullOrWhiteSpace(state.operationId))
                                    throw new InvalidDataException("FLOW_ORIGINAL_START_IDENTITY_REQUIRED");
                                owner = new FlowClientBinding(state.suiteRunId, state.operationId, options.ExecutionSource);
                                var controller = new FlowRunController(); controller.BindOriginal(owner);
                                context = new FlowFixtureContext { Root = request.RootOverride, Options = options,
                                    Finder = new ElementFinder(), FlowRunController = controller,
                                    CancellationToken = request.CancellationToken };
                            }
                            catch (Exception error) { bindingFailure = error; CodingRiver.UPilot.Logger.LogException(error); }
                            if (bindingFailure == null) NotifyPresentation(() => started?.Invoke(owner), notificationScope);
                        }
                        if (bindingFailure != null) return;
                        var suite = state.domain;
                        if (suite == null) return;
                        foreach (var item in suite.caseRuns)
                        {
                            if (!item.startCommitted || !startedCases.Add(item.caseInstanceId)) continue;
                            string path = SourcePath(imported, item.caseId);
                            context.CaseName = CaseName(imported, item.caseId);
                            NotifyPresentation(() => request.ContextReady?.Invoke(path, context), notificationScope);
                            NotifyPresentation(() => request.CaseStarted?.Invoke(startedCases.Count, suite.caseRuns.Length, path), notificationScope);
                        }
                    }, initialControl, importedJson => { importedEvidence = importedJson; imported = JsonUtility.FromJson<FlowClientImport>(importedJson); }); }
                catch (InvalidOperationException error) when (imported?.ok == false && error.Message.StartsWith("FLOW_YAML_IMPORT_REJECTED:", StringComparison.Ordinal))
                {
                    // Import rejection has no run and no effects. Preserve the original diagnostics, with no reports or synthetic owner.
                    return FlowRunResult.Rejected(importedEvidence);
                }
                if (imported?.emptySelection == true) return FlowRunResult.Empty(terminalJson);
                var terminal = JsonUtility.FromJson<FlowClientState>(terminalJson);
                if (terminal?.terminal != true || terminal.domain == null) throw new InvalidDataException("FLOW_TERMINAL_EVIDENCE_REQUIRED");
                if (bindingFailure != null)
                {
                    // The original run has been observed to terminal; a failed projection cannot be returned as success.
                    var error = new InvalidOperationException("FLOW_ORIGINAL_BINDING_FAILED: original=" + terminal.suiteRunId
                        + "/" + terminal.operationId + ", client=" + notificationScope, bindingFailure);
                    throw error; // The binding callback already reported the original failure.
                }
                var sourcePaths = terminal.domain.caseRuns.Select(item => item.caseId).Distinct(StringComparer.Ordinal)
                    .ToDictionary(id => id, id => SourcePath(imported, id), StringComparer.Ordinal);
                var result = FlowRunResult.FromTerminal(terminalJson, projectRoot, sourcePaths);
                for (int index = 0; index < result.Cases.Count; index++)
                {
                    var item = result.Cases[index];
                    int completed = index + 1;
                    NotifyPresentation(() => request.CaseCompleted?.Invoke(completed, result.Cases.Count, item.SourcePath, item), notificationScope);
                }
                return result;
            }
            finally
            {
                FlowExecutionService.CloseFlowPresentationDiagnostics("flow-client/" + notificationScope);
            }
        }
        private static void NotifyPresentation(Action observer, string alias)
        {
            try { observer?.Invoke(); }
            catch (Exception error) { FlowExecutionService.ReportFlowPresentationFailure("flow-client/" + alias,
                "Flow presentation notification failed", error); }
        }

        private static List<object> FreezeSources(FlowYamlRunRequest request, IReadOnlyList<(string path, string text)> inline, FlowSourcePaths packagePaths)
        {
            var result = new List<object>();
            IEnumerable<(string path, byte[] bytes)> documents = inline != null
                ? inline.Select(item => (item.path, new UTF8Encoding(false, true).GetBytes(item.text)))
                : (request.YamlPaths ?? Array.Empty<string>()).Select(path => {
                    string absolute = path.Replace('\\', '/').StartsWith("Packages/", StringComparison.Ordinal)
                        ? packagePaths.Resolve(path) : Path.GetFullPath(path);
                    return (absolute, File.ReadAllBytes(absolute));
                });
            foreach (var document in documents)
            {
                string name = Path.GetFileNameWithoutExtension(document.path);
                if (request.Filter != null)
                {
                    try { name = new YamlTestCaseParser().Parse(new UTF8Encoding(false, true).GetString(document.bytes), document.path).Name; }
                    catch (UPilotFlowException) { /* Preserve malformed selected sources for aggregate diagnostics. */ }
                    if (!request.Filter(document.path, name)) continue;
                }
                result.Add(new Dictionary<string, object> { ["sourcePath"] = document.path,
                    ["rawBase64"] = Convert.ToBase64String(document.bytes), ["expectedSha256"] = Hash(document.bytes) });
            }
            return result;
        }
        private static string CaseName(FlowClientImport imported, string caseId)
        {
            var source = (imported?.sources ?? Array.Empty<FlowClientSource>()).SingleOrDefault(value => value.caseIds?.Contains(caseId) == true);
            if (source == null) return caseId;
            var normalized = JsonUtility.FromJson<FlowClientNormalized>(source.normalizedSourceJson);
            return normalized?.definition?.name ?? caseId;
        }
        private static string SourcePath(FlowClientImport imported, string caseId)
        {
            var matches = (imported?.sources ?? Array.Empty<FlowClientSource>())
                .Where(source => source.caseIds?.Contains(caseId) == true).ToArray();
            if (matches.Length == 0 && (imported?.sources == null || imported.sources.Length == 0)) return null;
            if (matches.Length != 1) throw new InvalidDataException("FLOW_SOURCE_CASE_IDENTITY_REQUIRED: " + caseId);
            return matches[0].sourcePath;
        }
        private static string Hash(byte[] bytes) => FlowResultEvidence.Hash(bytes);
    }
}
