using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration
    {
        private sealed class AggregateLoweredSource
        {
            internal AggregateSourceInfo Source;
            internal string SourceId;
            internal FlowYamlImportResult Initial;
            internal XElement Plan;
            internal XElement Normalized;
        }

        // Pure preparation: no host calls, factories, compilation, admission, execution or writes.
        private static IFlowYamlPreparedAggregatePlanImport PrepareAggregate(FlowYamlAggregatePlanImportRequest request,
            XElement options, AggregateSourceInfo[] sources, string selectionJson, XElement configuration,
            IFlowStepRegistry registry, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            var diagnostics = sources.SelectMany(source => source.Diagnostics).ToList();
            var profile = AggregateProfile(request, options, configuration, selectionJson, registry, diagnostics);
            if (sources.Length == 0 && AggLong(profile, "totalBudgetMs") <= 0)
                AggPut(profile, "totalBudgetMs", AggLong(AggField(configuration, "projectDefaults"), "ReportTimeoutMs", FlowTimeoutDefaults.DefaultReportMs));
            var lowered = new List<AggregateLoweredSource>();
            var hosts = AggField(configuration, "hosts").Elements().ToArray();
            var aliases = AggStringMap(FlowJsonCodec.ParseObject(AggText(AggField(profile, "actionStepIdsJson"))));
            var legacy = AggField(profile, "runOptions");
            int preStepDelayMs = checked((int)AggLong(legacy, "PreStepDelayMs"));
            for (int index = 0; index < sources.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var source = sources[index];
                var item = new AggregateLoweredSource { Source = source, SourceId = "src_" + index.ToString("D4", CultureInfo.InvariantCulture) };
                lowered.Add(item);
                if (source.Diagnostics.Any(diagnostic => diagnostic.Severity == "error")) continue;
                try
                {
                    var binding = AggregateFixture(source, options, profile, hosts[index], index, AggField(configuration, "projectDefaults"));
                    var yamlBinding = binding == null ? null : new FlowYamlFixtureBinding(binding.GroupId, binding.Host,
                        binding.UiSessionProviderId, binding.SharedStateSchemaJson, binding.SharedStateDefaultsJson,
                        binding.AcquireMs, binding.ReleaseMs, binding.LifecyclePolicy);
                    // The only semantic compilation happens after all inputs are merged and fully budgeted.
                    var prepared = FlowYamlPlanImporter.Prepare(new FlowYamlImportSource(source.Source.GetBytes(), source.Source.SourcePath),
                        new FlowYamlImportOptions(long.MaxValue, aliases, AggText(AggField(profile, "probeStepId")),
                            checked((int)AggLong(profile, "defaultTimeoutMs")), checked((int)AggLong(profile, "cleanupTimeoutMs")),
                            preStepDelayMs, yamlBinding,
                            allowUndeclaredFixtureBinding: AggField(options, "fixtureBinding") != null,
                            modeTimeoutMs: checked((int)AggLong(AggField(configuration, "projectDefaults"), "ModeTimeoutMs", FlowTimeoutDefaults.DefaultModeMs)),
                            stepTimeoutOverrides: FlowTimeoutSettingsJson.ReadSteps(AggField(AggField(configuration, "projectDefaults"), "StepTimeoutOverrides"))), registry,
                        source.External == null ? null : new FlowYamlExternalDataReceipt(source.External.ResolvedPath,
                            source.External.GetBytes(), source.External.ExpectedSha256));
                    item.Initial = prepared.Initial;
                    diagnostics.AddRange(prepared.Initial.Diagnostics.Select(diagnostic => AggregateDiagnostic(source.Source.SourcePath, diagnostic)));
                    if (prepared.Initial.NormalizedSourceJson != null)
                    {
                        item.Normalized = FlowJsonCodec.ParseObject(prepared.Initial.NormalizedSourceJson);
                        // Preserve the complete authored options and exact source/data metadata; do not expose
                        // the internal preparation placeholder as an accepted execution budget.
                        AggPutNode(item.Normalized, "options", options);
                    }
                    if (!prepared.CanCompile) continue;
                    item.Plan = FlowJsonCodec.ParseObject(prepared.Request.Json);
                    foreach (var definition in AggField(item.Plan, "caseDefinitions").Elements())
                        if (AggField(definition, "finallyTimeoutMs") == null)
                            AggPut(definition, "finallyTimeoutMs", AggLong(AggField(configuration, "projectDefaults"), "FinallyTimeoutMs", FlowCase.DefaultFinallyTimeoutMs));
                    NamespaceAggregateSource(item.Plan, item.SourceId + "_", source.Source.SourcePath);
                    BindAggregateDrivers(item.Plan, profile, source.Source.SourcePath, diagnostics);
                    AggregateInjectEvidence(item.Plan, source.Source.SourcePath, profile, registry, diagnostics);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error)
                {
                    diagnostics.Add(AggDiagnostic(error is FormatException && error.Message.StartsWith("FLOW_YAML_", StringComparison.Ordinal)
                        ? error.Message : "FLOW_YAML_AGGREGATE_LOWERING_FAILED", source.Source.SourcePath,
                        "Source lowering failed; the original exception and source identity are retained.", true, error));
                }
            }
            XElement merged = null;
            if (sources.Length > 0 && diagnostics.All(diagnostic => diagnostic.Severity != "error") && lowered.All(item => item.Plan != null))
            {
                merged = FlowJsonCodec.ParseObject("{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"UPilot Flow YAML\",\"continueOnCaseFailure\":true}");
                if (lowered.Count == 1 && AggField(lowered[0].Plan, "subtitle") is XElement subtitle)
                    AggPutNode(merged, "subtitle", subtitle);
                foreach (string field in new[] { "caseDefinitions", "selection", "fixtureGroups" })
                {
                    var values = lowered.SelectMany(item => AggField(item.Plan, field)?.Elements() ?? Enumerable.Empty<XElement>()).ToArray();
                    if (values.Length > 0 || field != "fixtureGroups") AggPutNode(merged, field, AggArray(values));
                }
                var map = FlowJsonCodec.ParseObject("{}");
                foreach (var item in lowered)
                    foreach (var mapping in AggField(item.Plan, "sourceMap").Elements())
                        AggPutNode(map, FlowJsonSchema.Name(mapping), mapping);
                AggPutNode(merged, "sourceMap", map);
                AggPut(merged, "source", AggMap(("format", "upilot.flow.yaml-aggregate"), ("schemaVersion", "2"),
                    ("sha256", AggHash(AggJson(lowered.Select(item => AggMap(("sourcePath", item.Source.Source.SourcePath),
                        ("sha256", item.Source.Hash))).ToArray())))));
                AggPut(merged, "executionPolicy", AggMap(("contract", "upilot.flow.execution-policy/3"),
                    ("configurationPolicy", "project-defaults"), ("configurationIdentity", AggText(AggField(profile, "configurationIdentity"))),
                    ("runOptions", new Dictionary<string, object>()),
                    ("sourceGroups", lowered.Select(item => AggMap(("sourceId", item.SourceId),
                        ("selectionIds", AggField(item.Plan, "selection").Elements().Select(row => AggText(AggField(row, "selectionId"))).ToArray()))).ToArray())));
                AggPutNode(AggField(merged, "executionPolicy"), "runOptions", legacy);
                try
                {
                    AggPutNode(merged, "timeoutDefaults", FlowRunnerExecutionPolicy.TimeoutDefaultsNode(AggField(configuration, "projectDefaults")));
                    foreach (var definition in AggField(merged, "caseDefinitions").Elements())
                        if (AggField(definition, "caseTimeoutMs") == null && AggLong(AggField(configuration, "projectDefaults"), "CaseTimeoutMs") > 0)
                            AggPut(definition, "caseTimeoutMs", AggLong(AggField(configuration, "projectDefaults"), "CaseTimeoutMs"));
                    long complete = AggregateCompleteBudget(merged);
                    long requested = AggLong(profile, "totalBudgetMs");
                    if (requested <= 0) { requested = complete; AggPut(profile, "totalBudgetMs", requested); }
                    AggPut(merged, "budget", AggMap(("totalMs", requested)));
                    foreach (var item in lowered) AggPut(item.Plan, "budget", AggMap(("totalMs", requested)));
                    // An explicit budget is never increased here; Core alone decides semantic admission.
                }
                catch (Exception error) when (error is OverflowException || error is FormatException)
                {
                    diagnostics.Add(AggDiagnostic("FLOW_YAML_AGGREGATE_BUDGET_INVALID", "$options.totalBudgetMs",
                        "The complete authored execution tree exceeds the finite budget bounds.", true, error));
                }
            }
            var allFixtures = lowered.Where(item => item.Plan != null)
                .SelectMany(item => AggField(item.Plan, "fixtureGroups")?.Elements() ?? Enumerable.Empty<XElement>()).ToArray();
            AggPut(profile, "fixtureBindingsJson", AggJson(AggArray(allFixtures)));
            foreach (var item in lowered.Where(item => item.Normalized != null)) AggPutNode(item.Normalized, "effectiveOptions", profile);
            return new PreparedAggregateImport(registry, lowered.ToArray(), merged == null ? null : new FlowPlanRequest(AggJson(merged)),
                AggJson(profile), selectionJson, sources.Length == 0, diagnostics);
        }

        private static FlowYamlPlanImportDiagnostic AggregateDiagnostic(string path, FlowYamlImportDiagnostic diagnostic) =>
            new(diagnostic.Code, path + "::" + diagnostic.Path, diagnostic.Message, diagnostic.Severity,
                diagnostic.Line, diagnostic.Column, diagnostic.Exception);

        private sealed class PreparedAggregateImport : IFlowYamlPreparedAggregatePlanImport, IFlowYamlPreparedDataEvidence
        {
            public string[] FrozenDataSha256 => _sources.Select(item => item.Initial?.FrozenDataSha256 ?? "").ToArray();
            private readonly IFlowStepRegistry _registry;
            private readonly AggregateLoweredSource[] _sources;
            private readonly string _profile, _selection;
            private readonly bool _empty;
            private readonly FlowYamlPlanImportDiagnostic[] _diagnostics;
            public FlowPlanRequest Request { get; }
            public bool CanCompile => !_empty && Request != null && _diagnostics.All(item => item.Severity != "error");
            internal PreparedAggregateImport(IFlowStepRegistry registry, AggregateLoweredSource[] sources, FlowPlanRequest request,
                string profile, string selection, bool empty, IEnumerable<FlowYamlPlanImportDiagnostic> diagnostics)
            {
                _registry = registry; _sources = sources; Request = request; _profile = profile; _selection = selection;
                _empty = empty; _diagnostics = diagnostics.ToArray();
            }
            public FlowYamlAggregatePlanImportResult Compile(IFlowPlanCompilerService compiler, IFlowPlanValidationHost host)
            {
                if (compiler == null) throw new ArgumentNullException(nameof(compiler));
                if (host == null) throw new ArgumentNullException(nameof(host));
                var compilation = CanCompile ? compiler.Compile(Request, _registry, host) : null;
                var diagnostics = _diagnostics.ToList();
                if (compilation != null)
                    diagnostics.AddRange(compilation.Diagnostics.Select(item => MapCompilationDiagnostic(item.Code, item.Path, item.Message, item.Severity)));
                var receipts = _sources.Select(item => {
                    var initial = item.Initial;
                    var external = initial?.ExternalData;
                    return new FlowYamlAggregateSourceReceipt(item.Source.Source.SourcePath,
                        new FlowYamlPlanImportResult(initial?.SourceSha256 ?? item.Source.Hash,
                            item.Normalized == null ? initial?.NormalizedSourceJson : AggJson(item.Normalized),
                            initial?.FrozenDataJson, initial?.FrozenDataSha256,
                            external == null ? item.Source.External : new FlowYamlPlanExternalData(external.ResolvedPath, external.GetBytes(), external.RawSha256),
                            item.Plan == null ? null : new FlowPlanRequest(AggJson(item.Plan)), null,
                            diagnostics.Where(diagnostic => diagnostic.Path.StartsWith(item.Source.Source.SourcePath + "::", StringComparison.Ordinal))));
                }).ToArray();
                return new FlowYamlAggregatePlanImportResult(receipts, CanCompile ? Request : null, compilation, _profile,
                    _selection, _empty && diagnostics.All(item => item.Severity != "error"), diagnostics);
            }
            private FlowYamlPlanImportDiagnostic MapCompilationDiagnostic(string code, string path, string message, string severity)
            {
                var source = _sources.FirstOrDefault(item => path.StartsWith(item.SourceId + "_", StringComparison.Ordinal));
                if (source == null || source.Plan == null) return new FlowYamlPlanImportDiagnostic(code, path, message, severity);
                var mapping = AggField(source.Plan, "sourceMap").Elements().Where(item => path == FlowJsonSchema.Name(item)
                    || path.StartsWith(FlowJsonSchema.Name(item) + ".", StringComparison.Ordinal)
                    || path.StartsWith(FlowJsonSchema.Name(item) + "[", StringComparison.Ordinal))
                    .OrderByDescending(item => FlowJsonSchema.Name(item).Length).FirstOrDefault();
                return new FlowYamlPlanImportDiagnostic(code, mapping == null ? source.Source.Source.SourcePath + "::" + path
                    : AggText(AggField(mapping, "sourcePath")), message, severity,
                    mapping == null ? 0 : checked((int)AggLong(mapping, "line")),
                    mapping == null ? 0 : checked((int)AggLong(mapping, "column")));
            }
        }

        private static void NamespaceAggregateSource(XElement root, string prefix, string sourcePath)
        {
            void Rename(XElement value, string field) { if (AggField(value, field) != null) AggPut(value, field, prefix + AggText(AggField(value, field))); }
            void References(XElement value)
            {
                if (value == null) return;
                if (AggField(value, "output") != null) Rename(AggField(value, "output"), "nodeId");
                foreach (var child in value.Elements().Where(child => FlowJsonSchema.Name(child) != "literal" && FlowJsonSchema.Name(child) != "output"))
                    References(child);
            }
            void Node(XElement value)
            {
                if (value == null) return;
                Rename(value, "nodeId");
                switch (AggText(AggField(value, "kind")))
                {
                    case "Sequence": foreach (var child in AggField(value, "children").Elements()) Node(child); break;
                    case "If": References(AggField(value, "predicate")); Node(AggField(value, "then")); Node(AggField(value, "else")); break;
                    case "BoundedLoop": References(AggField(value, "predicate")); Node(AggField(value, "probe")); Node(AggField(value, "body")); break;
                    case "Action": References(AggField(value, "bindings")); break;
                    default: throw new FormatException("FLOW_YAML_NODE_KIND_UNSUPPORTED");
                }
            }
            foreach (var definition in AggField(root, "caseDefinitions").Elements())
            { Rename(definition, "caseId"); Node(AggField(definition, "normal")); Node(AggField(definition, "finally")); }
            foreach (var row in AggField(root, "selection").Elements()) { Rename(row, "selectionId"); Rename(row, "caseId"); }
            foreach (var group in AggField(root, "fixtureGroups")?.Elements() ?? Enumerable.Empty<XElement>())
            {
                Rename(group, "groupId");
                AggPut(group, "selectionIds", AggField(group, "selectionIds").Elements().Select(item => prefix + item.Value).ToArray());
            }
            var map = FlowJsonCodec.ParseObject("{}");
            foreach (var old in AggField(root, "sourceMap").Elements())
            {
                var entry = new XElement(old);
                AggPut(entry, "sourcePath", sourcePath + "::" + AggText(AggField(old, "sourcePath")));
                AggPutNode(map, prefix + FlowJsonSchema.Name(old), entry);
            }
            AggPutNode(root, "sourceMap", map);
        }

        private static void BindAggregateDrivers(XElement root, XElement profile, string sourcePath,
            List<FlowYamlPlanImportDiagnostic> diagnostics)
        {
            var legacy = AggField(profile, "runOptions");
            var pointer = new HashSet<string>(new[] { "click", "double_click", "hover", "drag", "drag_scroller",
                "press_key", "press_key_combination", "type_text", "execute_command", "validate_command", "navigate_breadcrumb", "scroll" }, StringComparer.Ordinal);
            var groups = AggField(root, "fixtureGroups")?.Elements().ToArray() ?? Array.Empty<XElement>();
            var selections = AggField(root, "selection").Elements().Select(row => AggText(AggField(row, "selectionId"))).ToArray();
            void CheckNativeScope(string selected, bool keyboard, XElement node)
            {
                bool input = selected == "input-system";
                string officialSdk = FlowOfficialUiToolkit.DriverSdk(selected);
                if (!input && officialSdk == null) return;
                bool Matches(XElement group)
                {
                    string provider = AggText(AggField(AggField(group, "lifecyclePolicy"), "providerId"));
                    string session = AggText(AggField(AggField(group, "uiSession"), "providerId"));
                    return input
                        ? keyboard && (provider == "unity.editor.ui-elements+input-system/1" && session == "unity.ui-elements+input-system/1"
                            || FlowOfficialUiToolkit.IsOfficial(provider, session, input: true))
                        : FlowOfficialUiToolkit.Matches(provider, session, officialSdk)
                            || FlowOfficialUiToolkit.Matches(provider, session, officialSdk, input: true);
                }
                if (selections.Length == 0 || selections.Any(selection => !groups.Any(group => Matches(group)
                    && AggField(group, "selectionIds").Elements().Any(value => value.Value == selection))))
                    diagnostics.Add(AggDiagnostic("FLOW_YAML_DRIVER_FIXTURE_SCOPE_CONFLICT", sourcePath + "::" + AggText(AggField(node, "nodeId")),
                        "The explicit native driver " + selected + " requires a matching retained fixture provider for every selected row. No provider is substituted or created implicitly.", true));
            }
            IEnumerable<XElement> Nodes(XElement node)
            {
                if (node == null) yield break;
                yield return node;
                var children = AggText(AggField(node, "kind")) == "Sequence" ? AggField(node, "children").Elements()
                    : new[] { AggField(node, "then"), AggField(node, "else"), AggField(node, "probe"), AggField(node, "body") }.Where(child => child != null);
                foreach (var child in children) foreach (var descendant in Nodes(child)) yield return descendant;
            }
            foreach (var node in AggField(root, "caseDefinitions").Elements().SelectMany(definition => Nodes(AggField(definition, "normal"))
                .Concat(Nodes(AggField(definition, "finally")))).Where(item => AggField(item, "kind")?.Value == "Action"))
            {
                var arguments = AggField(node, "arguments");
                if (AggField(arguments, "contract")?.Value != FlowYamlPlanImporter.ActionContract) continue;
                if (AggField(node, "stepId")?.Value == "sample.flow.custom_login" && AggBool(legacy, "RequireOfficialPointerDriver"))
                {
                    diagnostics.Add(AggDiagnostic("FLOW_YAML_SAMPLE_DRIVER_REQUIREMENT_CONFLICT", sourcePath + "::" + AggText(AggField(node, "nodeId")),
                        "This sample action explicitly uses the synthetic pointer driver and cannot satisfy the effective official-pointer requirement.", true));
                    continue;
                }
                string key = AggText(AggField(arguments, "actionKey"));
                string action = key.StartsWith(FlowYamlPlanImporter.ActionKeyPrefix, StringComparison.Ordinal)
                    ? key.Substring(FlowYamlPlanImporter.ActionKeyPrefix.Length) : "";
                if (!pointer.Contains(action)) continue;
                var parameters = AggField(arguments, "parameters");
                if (action == "scroll" && (AggField(parameters, "mode")?.Value ?? "wheel") != "wheel") continue;
                var driver = AggField(parameters, "driver");
                bool keyboard = action == "press_key" || action == "press_key_combination" || action == "type_text";
                string required = keyboard && AggBool(legacy, "RequireInputSystemKeyboardDriver") ? "input-system"
                    : !keyboard && AggBool(legacy, "RequireOfficialPointerDriver") ? FlowOfficialUiToolkit.EditorDriver : "";
                if (driver != null && driver.Value != "auto")
                {
                    if (required.Length > 0 && driver.Value != required)
                        diagnostics.Add(AggDiagnostic("FLOW_YAML_DRIVER_REQUIREMENT_CONFLICT", sourcePath + "::" + AggText(AggField(node, "nodeId")),
                            "The authored driver conflicts with the effective project requirement for " + required + ".", true));
                    CheckNativeScope(driver.Value, keyboard, node);
                    continue;
                }
                string selected = keyboard && AggBool(legacy, "RequireInputSystemKeyboardDriver") ? "input-system"
                    : AggBool(legacy, "RequireOfficialHost") || AggBool(legacy, "RequireOfficialPointerDriver")
                        ? FlowOfficialUiToolkit.EditorDriver : "uitoolkit-synthetic";
                AggPut(parameters, "driver", selected);
                CheckNativeScope(selected, keyboard, node);
                diagnostics.Add(AggDiagnostic("FLOW_YAML_DRIVER_BOUND", sourcePath + "::" + AggText(AggField(node, "nodeId")),
                    "The effective execution profile binds the input driver explicitly to " + selected + "; no runtime fallback is selected."));
                if (action == "press_key_combination" && required == "input-system")
                    diagnostics.Add(AggDiagnostic("FLOW_YAML_KEYBOARD_FLOOR_REPAIRED", sourcePath + "::" + AggText(AggField(node, "nodeId")),
                        "The InputSystem keyboard requirement also applies to key combinations; the old combination action omitted that requirement."));
            }
        }
    }
}
