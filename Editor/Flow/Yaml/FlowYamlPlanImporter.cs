using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CodingRiver.UPilot.Flow.Core;
using YamlDotNet.Core;

namespace CodingRiver.UPilot.Flow.Yaml
{
    /// <summary>
    /// Pure source adapter: parses/fixes source locations, freezes inline/supplied external rows and emits v2 input.
    /// FlowPlanCompiler is the sole semantic compiler. No execution, provider, IO or scheduler access.
    /// </summary>
    public sealed partial class FlowYamlPlanImporter
    {
        public const string WaitSecondsStepId = "upilot.wait_seconds";
        public const string ActionContract = "upilot.flow.ui-action/1";
        public const string ProbeContract = "upilot.flow.ui-probe/1";
        public const string ActionKeyPrefix = "flow.ui.action/";
        public const string ExistsProbeKey = "flow.ui.probe/exists";
        private readonly IFlowStepRegistry _registry;
        private readonly FlowPlanCompiler _compiler;
        public FlowYamlPlanImporter(IFlowStepRegistry registry, IFlowPlanValidationHost host)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _compiler = new FlowPlanCompiler(registry, host ?? throw new ArgumentNullException(nameof(host)));
        }

        public FlowYamlImportResult Import(FlowYamlImportSource source, FlowYamlImportOptions options)
            => Import(source, options, null);

        public FlowYamlImportResult Import(FlowYamlImportSource source, FlowYamlImportOptions options, FlowYamlExternalDataReceipt externalReceipt)
            => ImportCore(source, options, externalReceipt, true, out _);

        // Preparation uses exactly the original lowering path, without a compiler or validation host.
        public static PreparedImport Prepare(FlowYamlImportSource source, FlowYamlImportOptions options,
            IFlowStepRegistry registry, FlowYamlExternalDataReceipt externalReceipt = null)
        {
            var importer = new FlowYamlPlanImporter(registry);
            var initial = importer.ImportCore(source, options, externalReceipt, false, out var complete);
            return new PreparedImport(initial, complete);
        }

        private FlowYamlPlanImporter(IFlowStepRegistry registry)
        { _registry = registry ?? throw new ArgumentNullException(nameof(registry)); }

        private FlowYamlImportResult ImportCore(FlowYamlImportSource source, FlowYamlImportOptions options,
            FlowYamlExternalDataReceipt externalReceipt, bool compile,
            out Func<FlowCompileResult, FlowYamlImportResult> complete)
        {
            complete = null;
            var diagnostics = new List<FlowYamlImportDiagnostic>();
            FlowYamlSourceDocument document = null;
            string sourceHash = null, normalized = null, data = null, dataHash = null;
            string stage = "source decoding";
            FlowPlanRequest request = null;
            FlowCompileResult compilation = null;
            FlowYamlFrozenExternalData externalData = null;
            try
            {
                if (source == null || options == null) throw new ArgumentNullException(source == null ? nameof(source) : nameof(options));
                var bytes = source.GetBytes();
                if (bytes.Length > 4 * 1024 * 1024) throw new FlowYamlImportFailure("FLOW_YAML_INPUT_LIMIT", "$", "Source exceeds 4 MiB.");
                sourceHash = Hash(bytes);
                string text = source.Text();
                stage = "YAML parsing";
                document = new FlowYamlSourceDocument(text);
                bool nativeWait = options.ActionStepIds.TryGetValue("wait", out string waitStepId) && waitStepId == WaitSecondsStepId;
                var definition = new YamlTestCaseParser().ParseForImport(text, source.SourcePath, document, nativeWait);
                bool external = !string.IsNullOrWhiteSpace(definition.Data?.FromCsv) || !string.IsNullOrWhiteSpace(definition.Data?.FromJson);
                var rows = definition.Data?.Rows?.Count > 0 ? definition.Data.Rows
                    : new List<Dictionary<string, string>> { new(StringComparer.Ordinal) };
                string externalField = !string.IsNullOrWhiteSpace(definition.Data?.FromCsv) ? "data.from_csv" : "data.from_json";
                bool rowsResolved = !external;
                void Reject(string code, string path, string message, Exception exception = null)
                {
                    var location = document.Locate(path);
                    diagnostics.Add(new FlowYamlImportDiagnostic(code, path, message, location.Line, location.Column, exception));
                }
                if (external)
                {
                    if (externalReceipt == null)
                        Reject("FLOW_YAML_EXTERNAL_DATA_UNRESOLVED", externalField,
                            "External data requires caller-supplied frozen bytes, exact resolved path and SHA256; import performs no disk read.");
                    else
                    {
                        try
                        {
                            bool csv = externalField == "data.from_csv";
                            externalData = FlowYamlExternalData.Freeze(source.SourcePath,
                                csv ? definition.Data.FromCsv : definition.Data.FromJson, csv ? "csv" : "json", externalField, externalReceipt);
                            rows = FlowYamlExternalData.Rows(externalData, externalField);
                            rowsResolved = true;
                            if (rows.Count == 0)
                                Reject("FLOW_YAML_EMPTY_EXTERNAL_DATA_UNSUPPORTED", externalField,
                                    "The supplied data contains zero rows; v2 requires at least one Case and no empty row is invented.");
                        }
                        catch (FlowYamlImportFailure exception)
                        { Reject(exception.Code, exception.Path, exception.Message, exception); }
                    }
                }
                else if (externalReceipt != null)
                    Reject("FLOW_YAML_EXTERNAL_RECEIPT_UNEXPECTED", "data", "An external receipt cannot be silently ignored by an inline/no-data source.");
                stage = "frozen row JSON serialization";
                data = rowsResolved ? Json(rows) : null;
                dataHash = data == null ? null : Hash(new UTF8Encoding(false, true).GetBytes(data));
                stage = "normalized source JSON serialization";
                var normalizedOptions = Map(("totalBudgetMs", options.TotalBudgetMs), ("defaultTimeoutMs", options.DefaultTimeoutMs),
                    ("cleanupTimeoutMs", options.CleanupTimeoutMs),
                    ("probeStepId", options.ProbeStepId), ("actionStepIds", options.ActionStepIds), ("preStepDelayMs", options.PreStepDelayMs));
                if (options.FixtureBinding != null)
                    normalizedOptions.Add("fixtureBinding", FlowYamlFixtureBindingLowering.Metadata(options.FixtureBinding));
                normalized = Json(Map(
                    ("contract", "upilot.flow.yaml-normalized/1"), ("sourceText", text),
                    ("sourcePath", source.SourcePath), ("sourceSha256", sourceHash),
                    ("definition", Definition(definition)), ("rows", rowsResolved ? rows : null),
                    ("externalDataUnresolved", !rowsResolved),
                    ("externalData", externalData == null ? null : Map(("contract", "upilot.flow.frozen-external-data/1"),
                        ("format", externalData.Format), ("authoredPath", externalData.AuthoredPath), ("resolvedPath", externalData.ResolvedPath),
                        ("rawSha256", externalData.RawSha256), ("byteLength", externalData.ByteLength), ("rawBase64", Convert.ToBase64String(externalData.GetBytes())))),
                    ("options", normalizedOptions)));
                if (options.TotalBudgetMs <= 0 || options.DefaultTimeoutMs <= 0 || options.CleanupTimeoutMs <= 0)
                    Reject("FLOW_YAML_TIMING_INVALID", "$", "Explicit positive total, default Step and cleanup budgets are required.");
                if (rows.Count > 1024) Reject("FLOW_YAML_ROW_LIMIT", "data.rows", "At most 1024 frozen row Cases are supported.");
                var effectiveOptions = options;
                var binding = effectiveOptions.FixtureBinding;
                var declaredHost = definition.Fixture.HostWindow;
                if (declaredHost != null && binding == null)
                    Reject("FLOW_YAML_HOST_BINDING_REQUIRED", "fixture.host_window", "The authored host/session is owned once per definition. Explicit caller fixture binding is required; import does not acquire a host or session.");
                if (binding != null)
                {
                    if (declaredHost == null && !effectiveOptions.AllowUndeclaredFixtureBinding)
                        Reject("FLOW_YAML_FIXTURE_BINDING_UNEXPECTED", "$options.FixtureBinding", "A caller fixture binding requires an authored fixture.host_window; an undeclared host scope cannot be invented.");
                    else if (binding.Host == null)
                        Reject("FLOW_YAML_FIXTURE_HOST_REQUIRED", "$options.FixtureBinding.Host", "An explicit host declaration is required.");
                    else if (declaredHost != null)
                    {
                        if (!string.Equals(declaredHost.Type, binding.Host.TypeName, StringComparison.Ordinal))
                            Reject("FLOW_YAML_FIXTURE_HOST_TYPE_MISMATCH", "fixture.host_window.type", "The caller host type must exactly match the authored YAML type.");
                        bool reopens = binding.Host.AcquisitionPolicy == "ReopenFrozenMatches";
                        if (declaredHost.ReopenIfOpen != reopens)
                            Reject("FLOW_YAML_FIXTURE_REOPEN_POLICY_MISMATCH", "fixture.host_window.reopen_if_open", "reopen_if_open=true requires ReopenFrozenMatches with individually frozen close operations; false forbids that policy. No native set is enumerated or closed by import.");
                    }
                }
                if (RequiresOfficialMenuScope(definition, effectiveOptions.ActionStepIds))
                    diagnostics.Add(new FlowYamlImportDiagnostic("FLOW_YAML_MENU_LIFECYCLE_REQUIRED", "steps",
                        "Native menus use explicit official fixture initialization and original committed menu phases. callback fallback and silent popup skipping are removed.",
                        severity: "warning"));
                if (definition.Name.Contains("-negative-"))
                    Reject("FLOW_YAML_NAME_EXPECTED_FAILURE_REMOVED", "name", "Name-based failure-to-pass conversion is removed. Express the expected failure as an explicit registered assertion.");
                if (diagnostics.All(item => item.Severity != "error"))
                {
                    var lowering = new Lowering(document, effectiveOptions, _registry, external ? externalField : null);
                    stage = "plan lowering";
                    request = lowering.Request(definition, source.SourcePath, sourceHash, rows);
                    stage = "Core compilation";
                    FlowYamlImportResult Completed(FlowCompileResult compiled)
                    {
                        var mapped = new List<FlowYamlImportDiagnostic>(diagnostics);
                        foreach (var diagnostic in compiled.Diagnostics)
                        {
                            string yamlPath = lowering.SourcePath(diagnostic.Path);
                            var location = document.Locate(yamlPath);
                            mapped.Add(new FlowYamlImportDiagnostic(diagnostic.Code, yamlPath, diagnostic.Message,
                                location.Line, location.Column, severity: diagnostic.Severity));
                        }
                        return new FlowYamlImportResult(sourceHash, normalized, data, dataHash, request, compiled, mapped, externalData);
                    }
                    if (!compile) complete = Completed;
                    else
                    {
                        compilation = _compiler.Compile(request);
                        return Completed(compilation);
                    }
                }
            }
            catch (FlowYamlImportFailure ex)
            {
                diagnostics.Add(new FlowYamlImportDiagnostic(ex.Code, ex.Path, ex.Message, ex.Line, ex.Column, ex));
            }
            catch (YamlException ex)
            {
                diagnostics.Add(new FlowYamlImportDiagnostic("FLOW_YAML_PARSE_FAILED", "$", "YAML parsing failed; original exception is retained.", checked((int)ex.Start.Line), checked((int)ex.Start.Column), ex));
            }
            catch (Exception ex)
            {
                var location = document?.Locate("$");
                diagnostics.Add(new FlowYamlImportDiagnostic(ex is UPilotFlowException legacy ? legacy.ErrorCode : "FLOW_YAML_IMPORT_FAILED",
                    "$", "YAML import failed during " + stage + " (" + ex.GetType().FullName + "); original exception is retained.", location?.Line ?? 0, location?.Column ?? 0, ex));
            }
            return new FlowYamlImportResult(sourceHash, normalized, data, dataHash, request, compilation, diagnostics, externalData);
        }

        private sealed partial class Lowering
        {
            private readonly FlowYamlSourceDocument _document;
            private readonly FlowYamlImportOptions _options;
            private readonly IFlowStepRegistry _registry;
            private readonly string _rowSourcePath;
            private readonly Dictionary<string, object> _sourceMap = new(StringComparer.Ordinal);
            private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);
            internal Lowering(FlowYamlSourceDocument document, FlowYamlImportOptions options, IFlowStepRegistry registry, string rowSourcePath)
            { _document = document; _options = options; _registry = registry; _rowSourcePath = rowSourcePath; }
            internal string SourcePath(string compilerPath) => _paths.TryGetValue(compilerPath, out var exact) ? exact
                : _paths.Where(pair => compilerPath.StartsWith(pair.Key + ".", StringComparison.Ordinal)
                    || compilerPath.StartsWith(pair.Key + "[", StringComparison.Ordinal))
                    .OrderByDescending(pair => pair.Key.Length).Select(pair => pair.Value).FirstOrDefault() ?? "$";

            internal FlowPlanRequest Request(TestCaseDefinition definition, string sourcePath, string sourceHash, List<Dictionary<string, string>> rows)
            {
                var cases = new List<object>(); var selections = new List<object>();
                for (int row = 0; row < rows.Count; row++)
                {
                    string caseId = "yaml_case_" + row.ToString("D4", CultureInfo.InvariantCulture);
                    _paths[caseId] = _rowSourcePath ?? (rows.Count > 1 ? "data.rows[" + row + "]" : "$");
                    var normal = new List<(StepDefinition Step, string Path)>();
                    normal.AddRange(definition.Fixture.Setup.Select((step, index) => (step, "fixture.setup[" + index + "]")));
                    normal.AddRange(definition.Steps.Select((step, index) => (step, "steps[" + index + "]")));
                    var final = definition.Fixture.Teardown.Select((step, index) => (step, "fixture.teardown[" + index + "]")).ToList();
                    var caseDefinition = Map(("caseId", caseId),
                        ("subtitle", definition.Subtitle),
                        ("normal", Group(caseId + "_normal", caseId + ".normal", normal, rows[row])),
                        ("finally", Group(caseId + "_finally", caseId + ".finally", final, rows[row])));
                    if (definition.FinallyTimeoutMs.HasValue) caseDefinition.Add("finallyTimeoutMs", definition.FinallyTimeoutMs.Value);
                    if (definition.CaseTimeoutMs.HasValue) caseDefinition.Add("caseTimeoutMs", definition.CaseTimeoutMs.Value);
                    if (definition.ExpectedResult != null) caseDefinition.Add("expectedResult", definition.ExpectedResult);
                    if (definition.ExpectedErrorCodes.Count > 0) caseDefinition.Add("expectedErrorCodes", definition.ExpectedErrorCodes);
                    cases.Add(caseDefinition);
                    selections.Add(Map(("selectionId", "yaml_row_" + row.ToString("D4", CultureInfo.InvariantCulture)), ("caseId", caseId),
                        ("subtitle", string.IsNullOrEmpty(definition.Subtitle) ? "" : definition.Subtitle + (rows.Count > 1 ? " · 数据行 " + (row + 1) : "")), ("inputs", Map())));
                }
                var source = Map(("format", "upilot.flow.yaml"), ("schemaVersion", definition.SchemaVersion.ToString(CultureInfo.InvariantCulture)), ("sha256", sourceHash));
                if (!string.IsNullOrWhiteSpace(sourcePath)) source.Add("path", sourcePath);
                string request = Json(Map(("format", "upilot.flow"), ("schemaVersion", 2), ("name", definition.Name),
                    ("subtitle", definition.Subtitle),
                    ("budget", Map(("totalMs", _options.TotalBudgetMs))), ("caseDefinitions", cases), ("selection", selections),
                    ("source", source), ("sourceMap", _sourceMap)));
                if (_options.FixtureBinding != null)
                {
                    _paths["fixtureGroups[0]"] = FlowYamlFixtureBindingLowering.OptionPath;
                    _paths["fixtureGroups[0].host"] = "fixture.host_window";
                    _paths["fixtureGroups[0].selectionIds"] = _rowSourcePath ?? "data.rows";
                    _paths["fixtureGroups[0].sharedStateSchema"] = FlowYamlFixtureBindingLowering.OptionPath + ".SharedStateSchemaJson";
                    _paths["fixtureGroups[0].sharedStateDefaults"] = FlowYamlFixtureBindingLowering.OptionPath + ".SharedStateDefaultsJson";
                    _paths["fixtureGroups[0].lifecyclePolicy"] = FlowYamlFixtureBindingLowering.OptionPath + ".LifecyclePolicy";
                    request = FlowYamlFixtureBindingLowering.AddGroup(request, _options.FixtureBinding,
                        Enumerable.Range(0, rows.Count).Select(row => "yaml_row_" + row.ToString("D4", CultureInfo.InvariantCulture)));
                }
                return new FlowPlanRequest(request);
            }
            private object Group(string id, string compilerPath, List<(StepDefinition Step, string Path)> steps, IReadOnlyDictionary<string, string> row)
            {
                Note(id, compilerPath, steps.Count > 0 ? steps[0].Path : "$");
                return Sequence(id, steps.Select((item, index) => Step(item.Step, id + "_" + index, item.Path, compilerPath + ".children[" + index + "]", row)).ToList());
            }
            private object Step(StepDefinition step, string id, string path, string compilerPath, IReadOnlyDictionary<string, string> row, bool inLoop = false)
            {
                if (step.RepeatWhile != null) return LoopStep(step, id, path, compilerPath, row, inLoop);
                string captureTarget = step.FastCaptureTarget == null ? null
                    : FlowFastCaptureTarget.Normalize(Render(step.FastCaptureTarget, row, path + ".fastcapturetarget"));
                // Legacy YAML fixture setup/teardown are lowered to Actions but remain lifecycle setup.
                if (path.StartsWith("fixture.", StringComparison.Ordinal)) captureTarget = null;
                string displayName = Render(step.Name ?? step.Action, row, path + ".name");
                if (!_options.ActionStepIds.TryGetValue(step.Action, out var stepId) || string.IsNullOrWhiteSpace(stepId))
                    _document.Fail("FLOW_YAML_ACTION_MAPPING_REQUIRED", path + ".action", "Action has no explicit real registered Step mapping: " + ActionKeyPrefix + step.Action);
                var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
                void Parameter(string key, string value) { if (value != null) parameters.Add(key, Render(value, row, path + "." + key)); }
                Parameter("selector", step.Selector); Parameter("value", step.Value); Parameter("expected", step.Expected);
                Parameter("timeout", step.Timeout); Parameter("duration", step.Duration);
                foreach (var pair in step.Parameters) Parameter(pair.Key, pair.Value);
                int timeout;
                try { timeout = !string.IsNullOrWhiteSpace(step.Timeout) ? DurationParser.ParseToMilliseconds(parameters["timeout"], displayName)
                    : _registry.TryGet(stepId, out var registered) ? checked((int)_options.TimeoutDefaults.StepDuration(registered)) : _options.DefaultTimeoutMs; }
                catch (UPilotFlowException ex)
                {
                    var location = _document.Locate(path + ".timeout");
                    throw new FlowYamlImportFailure(ex.ErrorCode, path + ".timeout", ex.Message, location.Line, location.Column, ex);
                }
                if (timeout <= 0) _document.Fail("FLOW_YAML_TIMING_INVALID", path + ".timeout", "v2 requires a positive Step timeout; zero is not silently rewritten.");
                string action = step.Action;
                if (parameters.ContainsKey("menu_item"))
                    _document.Fail("FLOW_YAML_PARAMETER_UNSUPPORTED", path + ".menu_item", "Use an explicit menu_item action and item parameter.");
                object arguments = BuildArguments(action, stepId, displayName, parameters, path);
                if (step.If == null)
                {
                    return WithPreStepDelay(id, compilerPath, path, (nativeId, nativePath) => {
                        Note(nativeId, nativePath, path); return CaptureAction(nativeId, stepId, arguments, timeout, captureTarget);
                    });
                }
                Note(id, compilerPath, path);
                string probeId = id + "_probe", branchId = id + "_if", actionId = id + "_action";
                string probeStepId = _options.ProbeStepId;
                if (string.IsNullOrWhiteSpace(probeStepId) || !_registry.TryGet(probeStepId, out var descriptor)
                    || !descriptor.hasMetadata || descriptor.metadata?.readOnly != true)
                    _document.Fail("FLOW_YAML_PROBE_MAPPING_REQUIRED", path + ".if", "exists/not_exists requires an actual registered readOnly probe Step and a declared boolean /exists output.");
                bool exists = !string.IsNullOrWhiteSpace(step.If.Exists);
                string selectorPath = path + ".if." + (exists ? "exists" : "not_exists");
                string selector = Render(exists ? step.If.Exists : step.If.NotExists, row, selectorPath);
                Note(probeId, compilerPath + ".children[0]", selectorPath);
                Note(branchId, compilerPath + ".children[1]", path + ".if");
                object probe = Action(probeId, probeStepId, Map(("contract", ProbeContract), ("probeKey", ExistsProbeKey),
                    ("selector", selector), ("requireVisible", true)), timeout);
                object predicate = Map(("op", "eq"),
                    ("left", Map(("output", Map(("nodeId", probeId), ("scope", inLoop ? "currentIteration" : "currentCase"), ("path", "/exists"))))),
                    ("right", Map(("literal", exists))));
                object selectedAction = WithPreStepDelay(actionId, compilerPath + ".children[1].then", path, (selectedId, selectedPath) => {
                    Note(selectedId, selectedPath, path); return CaptureAction(selectedId, stepId, arguments, timeout, captureTarget);
                });
                object branch = Map(("kind", "If"), ("nodeId", branchId), ("predicate", predicate), ("then", selectedAction));
                return Sequence(id, new List<object> { probe, branch });
            }
            private object LoopStep(StepDefinition step, string id, string path, string compilerPath,
                IReadOnlyDictionary<string, string> row, bool inLoop)
            {
                string name = Render(step.Name ?? "repeat_while", row, path + ".name");
                int timeout = _options.DefaultTimeoutMs;
                if (!string.IsNullOrWhiteSpace(step.Timeout))
                {
                    try { timeout = DurationParser.ParseToMilliseconds(Render(step.Timeout, row, path + ".timeout"), name); }
                    catch (UPilotFlowException error)
                    {
                        var location = _document.Locate(path + ".timeout");
                        throw new FlowYamlImportFailure(error.ErrorCode, path + ".timeout", error.Message, location.Line, location.Column, error);
                    }
                }
                if (timeout <= 0) _document.Fail("FLOW_YAML_TIMING_INVALID", path + ".timeout", "A loop requires its original positive local timeout.");
                bool conditional = step.If != null;
                string selectedId = conditional ? id + "_loop" : id;
                string selectedPath = conditional ? compilerPath + ".children[1].then" : compilerPath;
                object node = WithPreStepDelay(selectedId, selectedPath, path, (loopId, loopPath) => {
                    string probeId = loopId + "_probe";
                    Note(loopId, loopPath, path + ".repeat_while");
                    _paths[loopPath + ".predicate"] = path + ".repeat_while.condition";
                    var loop = step.RepeatWhile;
                    object probe = ConditionProbe(loop.Condition, probeId, path + ".repeat_while.condition", loopPath + ".probe", row, timeout);
                    object predicate = ConditionPredicate(loop.Condition, probeId, "currentIteration");
                    string bodyId = loopId + "_body";
                    Note(bodyId, loopPath + ".body", path + ".repeat_while.steps");
                    object body = Sequence(bodyId, loop.Steps.Select((child, index) => Step(child, bodyId + "_" + index,
                        path + ".repeat_while.steps[" + index + "]", loopPath + ".body.children[" + index + "]", row, true)).ToList());
                    return Map(("kind", "BoundedLoop"), ("nodeId", loopId), ("maxIterations", loop.MaxIterations),
                        ("timeoutMs", timeout), ("finalProbeOnLimit", true), ("probe", probe), ("predicate", predicate), ("body", body));
                });
                if (!conditional) return node;
                Note(id, compilerPath, path);
                string outerProbe = id + "_if_probe", branchId = id + "_if";
                object gate = ConditionProbe(step.If, outerProbe, path + ".if", compilerPath + ".children[0]", row, timeout);
                Note(branchId, compilerPath + ".children[1]", path + ".if");
                return Sequence(id, new List<object> { gate, Map(("kind", "If"), ("nodeId", branchId),
                    ("predicate", ConditionPredicate(step.If, outerProbe, inLoop ? "currentIteration" : "currentCase")), ("then", node)) });
            }
            private object ConditionProbe(ConditionDefinition condition, string id, string path, string compilerPath,
                IReadOnlyDictionary<string, string> row, int timeout)
            {
                if (string.IsNullOrWhiteSpace(_options.ProbeStepId) || !_registry.TryGet(_options.ProbeStepId, out var descriptor)
                    || !descriptor.hasMetadata || descriptor.metadata?.readOnly != true)
                    _document.Fail("FLOW_YAML_PROBE_MAPPING_REQUIRED", path, "Loop/if requires an actual registered readOnly probe with boolean /exists output.");
                bool exists = !string.IsNullOrWhiteSpace(condition.Exists);
                string selectorPath = path + (exists ? ".exists" : ".not_exists");
                Note(id, compilerPath, selectorPath);
                return Action(id, _options.ProbeStepId, Map(("contract", ProbeContract), ("probeKey", ExistsProbeKey),
                    ("selector", Render(exists ? condition.Exists : condition.NotExists, row, selectorPath)), ("requireVisible", true)), timeout);
            }
            private static object ConditionPredicate(ConditionDefinition condition, string probeId, string scope) => Map(("op", "eq"),
                ("left", Map(("output", Map(("nodeId", probeId), ("scope", scope), ("path", "/exists"))))),
                ("right", Map(("literal", !string.IsNullOrWhiteSpace(condition.Exists)))));
            private object BuildArguments(string action, string stepId, string displayName,
                IReadOnlyDictionary<string, string> parameters, string path)
            {
                // An explicit alias selects the real existing phased Step. Other project mappings
                // use the current action contract; importing never instantiates or executes a Step.
                if (action != "wait" || stepId != WaitSecondsStepId)
                    return Map(("contract", ActionContract), ("actionKey", ActionKeyPrefix + action),
                        ("displayName", displayName), ("parameters", parameters));
                if (!_registry.TryGet(stepId, out var descriptor)
                    || !(_registry is IFlowStepPhaseRegistry phases)
                    || !phases.TryGetPhaseProtocolVersion(stepId, out int protocol) || protocol != 1)
                    _document.Fail("FLOW_YAML_WAIT_PHASE_MAPPING_REQUIRED", path + ".action",
                        "wait requires the explicitly mapped, actually registered phase-protocol-1 upilot.wait_seconds Step.");
                if (!descriptor.hasMetadata || descriptor.metadata?.argumentEncoding != "json")
                    _document.Fail("FLOW_YAML_WAIT_ENCODING_UNSUPPORTED", path + ".action",
                        "The registered wait Step must declare JSON arguments with seconds.");
                try
                {
                    parameters.TryGetValue("duration", out string duration);
                    // Legacy rounding/range/units are authoritative. Do not parse or render twice.
                    int milliseconds = DurationParser.ParseToMilliseconds(duration, displayName);
                    return Map(("seconds", milliseconds / 1000m));
                }
                catch (Exception error)
                {
                    var location = _document.Locate(path + ".duration");
                    throw new FlowYamlImportFailure(error is UPilotFlowException legacy ? legacy.ErrorCode : "FLOW_YAML_DURATION_INVALID",
                        path + ".duration", "wait duration is invalid; original exception is retained.", location.Line, location.Column, error);
                }
            }
            private string Render(string value, IReadOnlyDictionary<string, string> row, string path)
            {
                try { return TemplateRenderer.Render(value, row, path); }
                catch (UPilotFlowException ex)
                {
                    var location = _document.Locate(path);
                    throw new FlowYamlImportFailure(ex.ErrorCode, path, ex.Message, location.Line, location.Column, ex);
                }
            }
            private object CaptureAction(string id, string stepId, object arguments, int timeout, string selector)
            {
                var action = (Dictionary<string, object>)Action(id, stepId, arguments, timeout);
                if (selector != null) action.Add("fastcapturetarget", selector);
                return action;
            }
            private object Action(string id, string stepId, object arguments, int timeout) => Map(("kind", "Action"), ("nodeId", id),
                ("stepId", stepId), ("arguments", arguments), ("timeoutMs", timeout), ("cleanupTimeoutMs", _options.CleanupTimeoutMs));
            private void Note(string id, string compilerPath, string sourcePath)
            {
                _paths[compilerPath] = sourcePath; _paths[id] = sourcePath;
                var location = _document.Locate(sourcePath);
                _sourceMap.Add(id, Map(("sourcePath", sourcePath), ("line", location.Line), ("column", location.Column)));
            }
        }

        private static object Sequence(string id, List<object> children) => Map(("kind", "Sequence"), ("nodeId", id), ("children", children));
        private static Dictionary<string, object> Map(params (string Key, object Value)[] values) => values.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        private static string Json(object value) => FlowCanonicalJson.Canonicalize(new FlowYamlCodec().SerializeJsonCompatible(value));
        private static string Hash(byte[] value)
        { using var hash = SHA256.Create(); return string.Concat(hash.ComputeHash(value).Select(item => item.ToString("x2", CultureInfo.InvariantCulture))); }
        private static object Definition(TestCaseDefinition value) => Map(("schemaVersion", value.SchemaVersion), ("name", value.Name),
            ("subtitle", value.Subtitle),
            ("description", value.Description), ("tags", value.Tags),
            ("fixture", Map(("setup", value.Fixture.Setup.Select(StepDefinitionJson).ToList()),
                ("teardown", value.Fixture.Teardown.Select(StepDefinitionJson).ToList()),
                ("host_window", value.Fixture.HostWindow == null ? null : Map(("type", value.Fixture.HostWindow.Type), ("reopen_if_open", value.Fixture.HostWindow.ReopenIfOpen))))),
            ("data", Map(("rows", value.Data.Rows), ("from_csv", value.Data.FromCsv), ("from_json", value.Data.FromJson))),
            ("steps", value.Steps.Select(StepDefinitionJson).ToList()),
            ("finallyTimeoutMs", value.FinallyTimeoutMs), ("caseTimeoutMs", value.CaseTimeoutMs),
            ("expectedResult", value.ExpectedResult), ("expectedErrorCodes", value.ExpectedErrorCodes));
        private static object Condition(ConditionDefinition value) => value == null ? null : Map(("exists", value.Exists), ("not_exists", value.NotExists));
        private static object StepDefinitionJson(StepDefinition value)
        {
            var result = StepDefinitionMap(value);
            if (value.FastCaptureTarget != null) result.Add("fastcapturetarget", value.FastCaptureTarget);
            return result;
        }
        private static Dictionary<string, object> StepDefinitionMap(StepDefinition value) => Map(("name", value.Name), ("action", value.Action),
            ("selector", value.Selector), ("value", value.Value), ("expected", value.Expected), ("timeout", value.Timeout), ("duration", value.Duration),
            ("parameters", value.Parameters), ("if", Condition(value.If)),
            ("repeat_while", value.RepeatWhile == null ? null : Map(("condition", Condition(value.RepeatWhile.Condition)),
                ("max_iterations", value.RepeatWhile.MaxIterations), ("steps", value.RepeatWhile.Steps.Select(StepDefinitionJson).ToList()))));
    }
}
