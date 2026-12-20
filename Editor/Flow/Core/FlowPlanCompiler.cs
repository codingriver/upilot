using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Pure v2 definition compiler. No execution, control cursor, deadline renewal or service state.</summary>
    public sealed partial class FlowPlanCompiler
    {
        public const long EvidenceMs = 60000;
        public const long CaseDispatchMs = 60000;
        public const long SuiteReportMs = 60000;
        public const int MaxTransitionsPerTick = 256;
        public const long MaxExpandedTransitions = 10000000;
        internal const int AuthoringMaximumCharacters = 4 * 1024 * 1024;
        internal const int AuthoringMaximumDepth = 64, AuthoringMaximumValues = 100000;
        private readonly IFlowStepRegistry _registry;
        private readonly IFlowPlanValidationHost _host;

        public FlowPlanCompiler(IFlowStepRegistry registry, IFlowPlanValidationHost host)
        { _registry = registry ?? throw new ArgumentNullException(nameof(registry)); _host = host ?? throw new ArgumentNullException(nameof(host)); }

        public FlowCompileResult Compile(FlowPlanRequest request) => CompileInternal(request, false);

        internal static void CheckSharedStateInput(string json)
        {
            if (json == null || json.Length > AuthoringMaximumCharacters) throw new FormatException("FLOW_FIXTURE_SHARED_STATE_LIMIT");
            try { Compilation.StructureLimit(json, AuthoringMaximumDepth, AuthoringMaximumValues); }
            catch (CompileFailure error) { throw new FormatException("FLOW_FIXTURE_SHARED_STATE_LIMIT", error); }
        }

        // Frozen-snapshot validation only. Public author admission retains its original limits.
        internal FlowCompileResult CompileSnapshot(FlowPlanRequest request, bool legacyConsolePolicy = false) => CompileInternal(request, true, legacyConsolePolicy);

        // Reuse the original pure parser for accepted policy consumption; never construct an executing v1 plan.
        internal static FlowLogRule[] ReadAcceptedCaseLogPolicy(FlowCase acceptedCase) => Compilation.ReadAcceptedCaseLogPolicy(acceptedCase);

        private FlowCompileResult CompileInternal(FlowPlanRequest request, bool snapshot, bool legacyConsolePolicy = false)
        {
            var compilation = new Compilation(_registry, _host, snapshot, legacyConsolePolicy);
            try
            {
                var plan = compilation.Compile(request);
                return new FlowCompileResult(compilation.Diagnostics.Any(d => d.Severity == "error") ? null : plan,
                    compilation.Diagnostics, compilation.ArgumentException, compilation.DeferredChecks);
            }
            catch (CompileFailure ex) { return new FlowCompileResult(null, compilation.Diagnostics.Concat(new[] {
                new FlowCompileDiagnostic(ex.Code, ex.Path, ex.Message, "error", compilation.ValidationStage,
                    compilation.ValidationCaseId, compilation.ValidationSelectionId, compilation.ExceptionNodeId,
                    compilation.ValidationStepId, "") }), ex, compilation.DeferredChecks); }
            catch (FlowArgumentValidationException ex)
            {
                return new FlowCompileResult(null, compilation.Diagnostics.Concat(new[] { new FlowCompileDiagnostic(ex.Code,
                    compilation.ArgumentFailurePath(ex.FieldPath), ex.Message, "error", "argumentSchema",
                    compilation.ValidationCaseId, compilation.ValidationSelectionId, compilation.ExceptionNodeId, compilation.ValidationStepId, ex.FieldPath) }), ex, compilation.DeferredChecks);
            }
            catch (Exception ex)
            {
                _host.ReportValidationException(ex, compilation.ExceptionNodeId, compilation.ExceptionIndex);
                string code = compilation.ValidationStage == "syntax" ? "FLOW_JSON_INVALID"
                    : compilation.ValidationStage == "argumentBusiness" ? "FLOW_STEP_VALIDATOR_EXCEPTION" : "FLOW_PLAN_INVALID";
                return new FlowCompileResult(null, compilation.Diagnostics.Concat(new[] { new FlowCompileDiagnostic(code,
                    compilation.ValidationPath, ex.Message, "error", compilation.ValidationStage, compilation.ValidationCaseId,
                    compilation.ValidationSelectionId, compilation.ExceptionNodeId, compilation.ValidationStepId, "") }), ex, compilation.DeferredChecks);
            }
        }

        // This scanner guards resource allocation, not syntax or semantic rules. Every counted
        // container/comma consumes a character, so a 16 Mi character snapshot cannot exceed
        // the matching 16 Mi count bound. Defaults expanded by compilation remain roundtrippable.
        internal static void CheckSnapshotInput(string json, int maximumCharacters)
        {
            if (json == null || json.Length > maximumCharacters) throw new FormatException("Snapshot JSON exceeds its input bound.");
            try { Compilation.StructureLimit(json, 256, 16 * 1024 * 1024); }
            catch (CompileFailure failure) { throw new FormatException(failure.Message, failure); }
        }

        private sealed class CompileFailure : Exception
        {
            public string Code { get; }
            public string Path { get; }
            public CompileFailure(string code, string path, string message, Exception inner = null) : base(message, inner) { Code = code; Path = path; }
        }
        private static void Require(bool condition, string code, string path, string message)
        { if (!condition) throw new CompileFailure(code, path, message); }
        private static XElement Property(XElement node, string name) => FlowJsonSchema.Property(node, name);
        private static string Type(XElement node) => (string)node?.Attribute("type");
        private static XElement Parse(string json)
        { FlowJsonCodec.ValidateArtifactJson(json); return FlowJsonCodec.ParseJson(json); }
        private static string Json(XElement value) => FlowCanonicalJson.Write(value);
        private static XElement Object(params (string Name, XElement Value)[] fields)
        {
            var result = new XElement("root", new XAttribute("type", "object"));
            foreach (var field in fields)
            {
                var child = new XElement(field.Value); child.Name = "item";
                child.SetAttributeValue("item", field.Name); result.Add(child);
            }
            return result;
        }
        private static XElement Array(IEnumerable<XElement> values) => new("root", new XAttribute("type", "array"), values.Select(value => new XElement(value)));
        private static XElement String(string value) => new("root", new XAttribute("type", "string"), value ?? "");
        private static XElement Number(long value) => new("root", new XAttribute("type", "number"), value.ToString(CultureInfo.InvariantCulture));
        private static XElement Bool(bool value) => new("root", new XAttribute("type", "boolean"), value ? "true" : "false");
        private static XElement Null() => new("root", new XAttribute("type", "null"));
        private static void Fields(XElement node, string path, params string[] allowed)
        {
            Require(Type(node) == "object", "FLOW_OBJECT_REQUIRED", path, "Expected an object.");
            foreach (var property in node.Elements())
                Require(allowed.Contains(FlowJsonSchema.Name(property), StringComparer.Ordinal), "FLOW_UNKNOWN_FIELD", path, "Unknown field: " + FlowJsonSchema.Name(property));
        }
        private static string Text(XElement node, string path, bool empty = false)
        {
            Require(Type(node) == "string" && (empty || !string.IsNullOrWhiteSpace(node.Value)), "FLOW_STRING_REQUIRED", path, "Expected a string" + (empty ? "." : " with content."));
            return node.Value;
        }
        private static string Subtitle(XElement node, string path = "subtitle") => Property(node, "subtitle") is XElement value
            ? Text(value, path, empty: true).Trim() : "";
        private static XElement WithSubtitle(XElement node, string subtitle)
        {
            if (!string.IsNullOrEmpty(subtitle)) FlowJsonCodec.SetProperty(node, "subtitle", String(subtitle));
            return node;
        }
        private static long Integer(XElement node, string path, long min, long max)
        {
            Require(Type(node) == "number", "FLOW_INTEGER_REQUIRED", path, "Expected an integer.");
            string canonical = Json(node);
            Require(long.TryParse(canonical, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long result)
                && result >= min && result <= max, "FLOW_INTEGER_RANGE", path, "Integer is outside its supported range.");
            return result;
        }
        private static bool Boolean(XElement node, string path, bool fallback)
        {
            if (node == null) return fallback;
            Require(Type(node) == "boolean", "FLOW_BOOLEAN_REQUIRED", path, "Expected a boolean.");
            return node.Value == "true";
        }
        private static XElement[] Items(XElement node, string path, int min, int max)
        {
            Require(Type(node) == "array", "FLOW_ARRAY_REQUIRED", path, "Expected an array.");
            var items = node.Elements().ToArray();
            Require(items.Length >= min && items.Length <= max, "FLOW_ARRAY_SIZE", path, "Array length is outside supported bounds.");
            return items;
        }
        private static long Milliseconds(double seconds, string path, bool zero = false)
        {
            Require(!double.IsNaN(seconds) && !double.IsInfinity(seconds) && seconds >= (zero ? 0 : double.Epsilon)
                && seconds * 1000 <= long.MaxValue, "FLOW_TIMING_INVALID", path, "Registered timing is not finite and bounded.");
            return checked((long)Math.Ceiling(seconds * 1000));
        }

        private sealed class Producer
        {
            public XElement Schema;
            public string LoopId;
        }

        private sealed partial class Compilation
        {
            public string ExceptionNodeId = "";
            public int ExceptionIndex = -1;
            public readonly List<FlowCompileDiagnostic> Diagnostics = new();
            private readonly IFlowStepRegistry _registry;
            private readonly IFlowPlanValidationHost _host;
            private readonly HashSet<string> _nodeIds = new(StringComparer.Ordinal);
            private readonly Dictionary<string, HashSet<string>> _usedInputs = new(StringComparer.Ordinal);
            private XElement _parameters;
            private string _caseId;
            private readonly List<FlowAction> _captureNodes = new();

            private readonly bool _snapshot;
            private readonly bool _legacyConsolePolicy;
            private FlowTimeoutDefaults _timeouts;
            private long _reportMs;
            private FlowRuntimeTimeouts _runtime;
            private bool _hasRuntime;
            private long DispatchMs => _runtime.caseDispatchMs;
            private long CaseEvidenceMs => _reportMs > 0 ? _reportMs : EvidenceMs;
            private long SuiteEvidenceMs => _reportMs > 0 ? _reportMs : SuiteReportMs;
            public Compilation(IFlowStepRegistry registry, IFlowPlanValidationHost host, bool snapshot, bool legacyConsolePolicy = false)
            { _registry = registry; _host = host; _snapshot = snapshot; _legacyConsolePolicy = legacyConsolePolicy; }

            public FlowPlan Compile(FlowPlanRequest request)
            {
                Require(request != null, "FLOW_INPUT_LIMIT", "$", "Request is missing.");
                if (_snapshot) CheckSnapshotInput(request.Json, 16 * 1024 * 1024);
                else
                {
                    Require(request.Json.Length <= AuthoringMaximumCharacters, "FLOW_INPUT_LIMIT", "$", "Request is too large.");
                    StructureLimit(request.Json, AuthoringMaximumDepth, AuthoringMaximumValues);
                }
                FlowCanonicalJson.RequireUnicodeText(request.Json);
                var root = Parse(request.Json);
                ValidationStage = "definition";
                Fields(root, "$", "format", "schemaVersion", "name", "subtitle", "budget", "requirements", "caseDefinitions", "suite", "selection", "source", "sourceMap", "continueOnCaseFailure", "fixtureGroups", "executionPolicy", "timeoutDefaults");
                string subtitle = Subtitle(root);
                Require(Text(Property(root, "format"), "format") == "upilot.flow", "FLOW_FORMAT_UNSUPPORTED", "format", "Expected upilot.flow.");
                Require(Integer(Property(root, "schemaVersion"), "schemaVersion", 2, 2) == 2, "FLOW_SCHEMA_UNSUPPORTED", "schemaVersion", "Expected v2.");
                XElement suiteRows;
                try { suiteRows = FlowSuiteSource.Read(root, out _suiteField, required: true); }
                catch (FlowArgumentValidationException error) { throw new CompileFailure(error.Code, error.FieldPath, error.Message, error); }
                bool skipIntermediateFinally = FlowSuiteSource.ReadSkipIntermediateFinally(root);
                // New authored plans continue by default. Frozen compiled snapshots retain
                // the historical omitted=false encoding and its original semantic hash.
                bool continueOnCaseFailure = PolicyBoolean(Property(root, "continueOnCaseFailure"), "continueOnCaseFailure",
                    "FLOW_SUITE_POLICY_INVALID", fallback: !_snapshot);
                string name = Property(root, "name") == null ? "Flow" : Text(Property(root, "name"), "name");
                var budget = Property(root, "budget");
                if (_snapshot) Fields(budget, "budget", "totalMs", "reportTimeoutMs", "runtimeTimeouts", "selectionFinallyBudgetVersion");
                else Fields(budget, "budget", "totalMs", "reportTimeoutMs", "runtimeTimeouts");
                bool budgetSelectedFinally = skipIntermediateFinally && (!_snapshot || Property(budget, "selectionFinallyBudgetVersion") != null);
                _timeouts = (_host as IFlowTimeoutDefaults)?.TimeoutDefaults ?? new FlowTimeoutDefaults(
                    finallyMs: checked((int)((_host as IFlowFinallyTimeoutDefaults)?.FinallyTimeoutMs ?? FlowCase.DefaultFinallyTimeoutMs)));
                var timeoutDefaults = Property(root, "timeoutDefaults");
                if (timeoutDefaults != null)
                {
                    Fields(timeoutDefaults, "timeoutDefaults", "stepMs", "cleanupMs", "caseMs", "finallyMs", "modeMs", "reportMs", "fixtureAcquireMs", "fixtureReleaseMs", "runtime", "stepOverrides");
                    int Read(string key, int fallback, bool zero = false) => Property(timeoutDefaults, key) == null ? fallback
                        : checked((int)Integer(Property(timeoutDefaults, key), "timeoutDefaults." + key, zero ? 0 : 1, int.MaxValue));
                    _timeouts = new FlowTimeoutDefaults(Read("stepMs", _timeouts.StepTimeoutMs), Read("cleanupMs", _timeouts.CleanupTimeoutMs),
                        Read("caseMs", _timeouts.CaseTimeoutMs, true), Read("finallyMs", _timeouts.FinallyTimeoutMs),
                        Read("modeMs", _timeouts.ModeTimeoutMs), Read("reportMs", _timeouts.ReportTimeoutMs),
                        Read("fixtureAcquireMs", _timeouts.FixtureAcquireMs), Read("fixtureReleaseMs", _timeouts.FixtureReleaseMs),
                        FlowTimeoutSettingsJson.ReadRuntime(Property(timeoutDefaults, "runtime"), _timeouts.Runtime),
                        Property(timeoutDefaults, "stepOverrides") == null ? _timeouts.StepOverrides : FlowTimeoutSettingsJson.ReadSteps(Property(timeoutDefaults, "stepOverrides")));
                }
                _hasRuntime = !_snapshot || Property(budget, "runtimeTimeouts") != null;
                _runtime = FlowTimeoutSettingsJson.ReadRuntime(Property(budget, "runtimeTimeouts"), _snapshot ? new FlowRuntimeTimeouts() : _timeouts.Runtime);
                _reportMs = Property(budget, "reportTimeoutMs") != null
                    ? Integer(Property(budget, "reportTimeoutMs"), "budget.reportTimeoutMs", 1, int.MaxValue)
                    : _snapshot ? 0 : _timeouts.ReportTimeoutMs;
                long total = Integer(Property(budget, "totalMs"), "budget.totalMs", 1, long.MaxValue);
                var requirements = Requirements(Property(root, "requirements"));
                var source = Property(root, "source") ?? Object();
                var sourceMap = Property(root, "sourceMap") ?? Object();
                Require(Type(source) == "object" && Type(sourceMap) == "object", "FLOW_SOURCE_INVALID", "source", "Source metadata must be objects.");
                Fields(source, "source", "format", "schemaVersion", "path", "sha256", "implementationRevision");
                foreach (var field in source.Elements()) Text(field, "source." + FlowJsonSchema.Name(field));
                var sourceRevision = Property(source, "implementationRevision");
                if (sourceRevision != null) Require(Guid.TryParse(sourceRevision.Value, out var sourceMvid) && sourceMvid != Guid.Empty,
                    "FLOW_SOURCE_INVALID", "source.implementationRevision", "Expected a nonempty module MVID.");
                var sourceHash = Property(source, "sha256");
                if (sourceHash != null) Require(sourceHash.Value.Length == 64 && sourceHash.Value.All(character => character >= '0' && character <= '9'
                    || character >= 'a' && character <= 'f'), "FLOW_SOURCE_INVALID", "source.sha256", "Expected lowercase SHA256.");
                foreach (var mapping in sourceMap.Elements())
                {
                    Fields(mapping, "sourceMap", "sourcePath", "line", "column");
                    Text(Property(mapping, "sourcePath"), "sourceMap.sourcePath");
                    foreach (string position in new[] { "line", "column" })
                        if (Property(mapping, position) != null) Integer(Property(mapping, position), "sourceMap." + position, 1, int.MaxValue);
                }
                var cases = new Dictionary<string, FlowCase>(StringComparer.Ordinal);
                var caseOrder = new List<FlowCase>();
                foreach (var definition in Items(Property(root, "caseDefinitions"), "caseDefinitions", 1, 1024))
                {
                    Fields(definition, "caseDefinitions", "caseId", "subtitle", "parametersSchema", "parameterDefaults", "normal", "finally", "logPolicy", "expectedErrorCodes", "expectedResult", "prepareMode", "caseTimeoutMs", "finallyTimeoutMs");
                    _caseId = Text(Property(definition, "caseId"), "caseId");
                    ValidationCaseId = _caseId; ValidationStepId = ""; ValidationSelectionId = "";
                    ExceptionNodeId = ""; ValidationStage = "definition";
                    ValidationPath = _caseId + ".parameterDefaults";
                    Require(!cases.ContainsKey(_caseId), "FLOW_CASE_DUPLICATE", _caseId, "Duplicate Case definition.");
                    _usedInputs.Add(_caseId, new HashSet<string>(StringComparer.Ordinal));
                    _argumentActions.Add(_caseId, new List<ArgumentAction>());
                    _parameters = Property(definition, "parametersSchema") ?? Parse("{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}");
                    FlowJsonSchema.Parse(Json(_parameters));
                    Require(Property(_parameters, "type")?.Value == "object", "FLOW_PARAMETERS_INVALID", _caseId, "Case parameter schema must describe an object.");
                    var defaults = Property(definition, "parameterDefaults") ?? Object();
                    Require(Type(defaults) == "object", "FLOW_PARAMETERS_INVALID", _caseId, "Parameter defaults must be an object.");
                    // Defaults may be partial; each complete selection is validated below.
                    var partialSchema = new XElement(_parameters); Property(partialSchema, "required")?.Remove();
                    FlowJsonSchema.Validate(defaults, partialSchema);
                    _captureNodes.Clear();
                    var normalSource = Property(definition, "normal");
                    if (!_snapshot && Property(definition, "prepareMode") is XElement preparation)
                    {
                        Require(!normalSource.DescendantsAndSelf().Any(item => FlowJsonSchema.Name(item) == "prepare" && item.Value != "false"),
                            "FLOW_PREPARE_MODE_CONFLICT", _caseId, "Do not combine prepareMode with multi-entry Prepare.");
                        string mode = Text(preparation, _caseId + ".prepareMode");
                        Require(mode == "EditMode" || mode == "PlayMode", "FLOW_PREPARATION_MODE_INVALID", _caseId, "Preparation requires EditMode or PlayMode.");
                        string step = mode == "EditMode" ? "upilot.enter_edit_mode" : "upilot.enter_play_mode";
                        var prepare = Object(("kind", String("Action")), ("nodeId", String(_caseId + "/__prepare_mode")),
                            ("stepId", String(step)), ("arguments", Object()), ("timeoutMs", Number(_timeouts.ModeTimeoutMs)),
                            ("cleanupTimeoutMs", Number(_timeouts.CleanupTimeoutMs)), ("pollIntervalMs", Number(50)));
                        normalSource = Object(("kind", String("Sequence")), ("nodeId", String(_caseId + "/__preparation")),
                            ("children", Array(new[] { prepare, normalSource })));
                        // 准备目标编码在可见的官方步骤内；启动允许从当前真实模式进入。
                        FlowJsonCodec.SetProperty(requirements, "editorModes", Array(new[] { String("EditMode"), String("Paused"), String("PlayMode") }));
                    }
                    var normal = Node(normalSource, _caseId + ".normal", new Dictionary<string, Producer>(), "", false, 0);
                    var finallyNode = Node(Property(definition, "finally"), _caseId + ".finally", new Dictionary<string, Producer>(), "", true, 0);
                    if (_captureNodes.Count > 0)
                        Require(_captureNodes.Count == 1 && FirstUnconditionalAction(normal, out var firstAction)
                            && ReferenceEquals(firstAction, _captureNodes[0]), "FLOW_CAPTURE_OWNERSHIP", _caseId,
                            "Case Capture must occur exactly once as the first unconditional Normal action, outside all branches/loops.");
                    string logPolicy = LogPolicy(Property(definition, "logPolicy"), normal, finallyNode);
                    if (logPolicy != "[]")
                        Require(_captureNodes.Count == 1 && FirstUnconditionalAction(normal, out var captureFirst)
                            && ReferenceEquals(captureFirst, _captureNodes[0]), "FLOW_LOG_CAPTURE_REQUIRED", _caseId + ".logPolicy",
                            "A nonempty log policy requires exactly one first unconditional Normal Capture start.");
                    var expectedErrors = PolicyStrings(Property(definition, "expectedErrorCodes"), _caseId + ".expectedErrorCodes",
                        "FLOW_EXPECTED_ERRORS_INVALID", StringComparer.Ordinal);
                    var expectedValue = Property(definition, "expectedResult");
                    string expectedResult = expectedValue == null ? null : expectedValue.Value;
                    Require(expectedValue == null || Type(expectedValue) == "string"
                        && (expectedResult == "Succeeded" || expectedResult == "Failed" || expectedResult == "TimedOut"),
                        "FLOW_EXPECTED_RESULT_INVALID", _caseId + ".expectedResult", "Expected result must be Succeeded, Failed or TimedOut.");
                    Require(expectedResult == null || (expectedResult == "Succeeded" ? expectedErrors.Count() == 0 : expectedErrors.Count() > 0),
                        "FLOW_EXPECTED_ERRORS_INVALID", _caseId + ".expectedErrorCodes", "Failed/TimedOut requires error codes; Succeeded cannot declare error codes.");
                    bool independentFinally = !_snapshot || Property(definition, "finallyTimeoutMs") != null;
                    long finallyTimeout = independentFinally ? Property(definition, "finallyTimeoutMs") is XElement configuredFinally
                        ? Integer(configuredFinally, _caseId + ".finallyTimeoutMs", 1, int.MaxValue)
                        : _timeouts.FinallyTimeoutMs : 0;
                    Require(!independentFinally || finallyTimeout > 0 && finallyTimeout <= int.MaxValue,
                        "FLOW_FINALLY_TIMEOUT_INVALID", _caseId + ".finallyTimeoutMs", "Finally total timeout must be a positive integer in milliseconds.");
                    long caseTimeout = independentFinally ? Property(definition, "caseTimeoutMs") is XElement configuredCase
                        ? Integer(configuredCase, _caseId + ".caseTimeoutMs", 1, long.MaxValue)
                        : _timeouts.CaseTimeoutMs > 0 ? _timeouts.CaseTimeoutMs : checked(normal.WorstCaseMs + DispatchMs) : 0;
                    long caseBudget = independentFinally ? checked(caseTimeout + finallyTimeout + CaseEvidenceMs)
                        : checked(normal.WorstCaseMs + finallyNode.WorstCaseMs + EvidenceMs);
                    var compiledCase = new FlowCase(_caseId, Json(_parameters), Json(defaults), normal, finallyNode, caseBudget,
                        logPolicy, expectedErrors, caseTimeout, finallyTimeout, Subtitle(definition), expectedResult);
                    cases.Add(_caseId, compiledCase); caseOrder.Add(compiledCase);
                }
                var selection = new List<FlowCaseSelection>(); var selectionIds = new HashSet<string>(StringComparer.Ordinal);
                long complete = SuiteEvidenceMs, transitions = 0;
                var rows = Items(suiteRows, _suiteField, 1, 4096);
                foreach (var row in rows)
                {
                    ValidationStage = "definition";
                    string rowPath = _suiteField + "[" + selection.Count + "]";
                    Fields(row, rowPath, "selectionId", "caseId", "subtitle", "inputs", "tier");
                    try { FlowSuiteSource.ReadTier(row, rowPath); }
                    catch (FlowArgumentValidationException error) { throw new CompileFailure(error.Code, error.FieldPath, error.Message, error); }
                    string id = Text(Property(row, "selectionId"), rowPath + ".selectionId"), caseId = Text(Property(row, "caseId"), rowPath + ".caseId");
                    Require(selectionIds.Add(id), "FLOW_SELECTION_DUPLICATE", rowPath + ".selectionId", "Selection IDs must be unique.");
                    Require(cases.TryGetValue(caseId, out var definition), "FLOW_CASE_NOT_FOUND", rowPath + ".caseId", "Selection refers to an unknown Case.");
                    var inputs = Property(row, "inputs"); Require(Type(inputs) == "object", "FLOW_INPUTS_INVALID", rowPath + ".inputs", "Selection inputs must be an object.");
                    ValidationCaseId = caseId; ValidationStepId = ""; ValidationSelectionId = id;
                    ExceptionNodeId = ""; ValidationStage = "argumentSchema";
                    ValidationPath = rowPath + ".inputs";
                    var values = Parse(definition.ParameterDefaultsJson);
                    foreach (var input in inputs.Elements()) FlowJsonCodec.SetProperty(values, FlowJsonSchema.Name(input), new XElement(input));
                    FlowJsonSchema.Validate(values, FlowJsonSchema.Parse(definition.ParametersSchemaJson));
                    foreach (string used in _usedInputs[caseId])
                        Require(Property(values, used) != null, "FLOW_INPUT_UNBOUND", rowPath + ".inputs." + used, "Predicate/binding input is absent: " + used);
                    ValidateSelectionArguments(id, caseId, values, inputs, selection.Count);
                    long rowBudget = definition.FinallyTimeoutMs > 0 ? definition.WorstCaseMs : checked(definition.WorstCaseMs + DispatchMs);
                    if (budgetSelectedFinally && selection.Count < rows.Length - 1)
                        rowBudget -= definition.FinallyTimeoutMs;
                    complete = checked(complete + rowBudget);
                    transitions = checked(transitions + 4 + Work(definition.Normal) + Work(definition.Finally));
                    Require(transitions <= MaxExpandedTransitions, "FLOW_CONTROL_BOUND", id, "Expanded control work exceeds the finite safety bound.");
                    selection.Add(new FlowCaseSelection(id, caseId, Json(values), rowBudget, Subtitle(row, rowPath + ".subtitle")));
                }
                var executionPolicy = ExecutionPolicy(Property(root, "executionPolicy"), selection);
                var fixtureGroups = CompileFixtureGroups(Property(root, "fixtureGroups"), selection);
                long fixtureAcquire = 0, fixtureRelease = 0;
                foreach (var group in fixtureGroups)
                {
                    if (group.LifecyclePolicy != null)
                    {
                        transitions = checked(transitions + 4L + 2L * (group.LifecyclePolicy.Acquire.Count + group.LifecyclePolicy.Release.Count));
                        Require(transitions <= MaxExpandedTransitions, "FLOW_CONTROL_BOUND", "fixtureGroups.lifecyclePolicy", "Explicit fixture intents and observations exceed the finite control bound.");
                    }
                    try { fixtureAcquire = checked(fixtureAcquire + group.AcquireMs); fixtureRelease = checked(fixtureRelease + group.ReleaseMs); }
                    catch (OverflowException error) { throw new CompileFailure("FLOW_FIXTURE_BUDGET_OVERFLOW", "fixtureGroups.budget", "Fixture reserves exceed the finite budget range.", error); }
                }
                try { complete = checked(complete + fixtureAcquire + fixtureRelease); }
                catch (OverflowException error) { throw new CompileFailure("FLOW_FIXTURE_BUDGET_OVERFLOW", "budget", "Complete fixture execution exceeds the finite budget range.", error); }
                Require(total >= complete, "FLOW_BUDGET_TOO_SMALL", "budget.totalMs", "Requested cap must cover complete Suite execution, cleanup, dispatch and evidence/report budgets: " + complete);
                var orderedCases = caseOrder.ToArray();
                var projection = Object(("format", String("upilot.flow.compiled")), ("schemaVersion", Number(2)),
                    ("name", String(name)), ("requirements", requirements), ("caseDefinitions", Array(orderedCases.Select(CaseJson))),
                    ("selection", Array(selection.Select(row => WithSubtitle(Object(("selectionId", String(row.SelectionId)), ("caseId", String(row.CaseId)),
                        ("inputs", Parse(row.InputsJson)), ("worstCaseMs", Number(row.WorstCaseMs))), row.Subtitle)))),
                    ("budget", Object(("totalMs", Number(total)), ("worstCaseMs", Number(complete)), ("policy", String(fixtureGroups.Length == 0 ? "suite-v1-complete/1" : fixtureGroups[0].DefinitionContractVersion == FlowFixtureGroup.RuntimeContractVersion ? FlowFixtureGroup.RuntimeBudgetPolicy : FlowFixtureGroup.BudgetPolicy)),
                        ("caseEvidenceMs", Number(CaseEvidenceMs)), ("caseDispatchMs", Number(DispatchMs)), ("suiteReportMs", Number(SuiteEvidenceMs)))),
                    ("controlPolicy", Object(("maxTransitionsPerTick", Number(MaxTransitionsPerTick)), ("worstCaseTransitions", Number(transitions)),
                        ("loopLimitOutcome", String("LimitExceeded")), ("unknownPredicateOutcome", String("Failed")))));
                if (_hasRuntime) FlowJsonCodec.SetProperty(Property(projection, "budget"), "runtimeTimeouts", FlowTimeoutSettingsJson.WriteRuntime(_runtime));
                if (_reportMs > 0) FlowJsonCodec.SetProperty(Property(projection, "budget"), "reportTimeoutMs", Number(_reportMs));
                if (budgetSelectedFinally) FlowJsonCodec.SetProperty(Property(projection, "budget"), "selectionFinallyBudgetVersion", Number(1));
                if (fixtureGroups.Length > 0)
                {
                    FlowJsonCodec.SetProperty(projection, "fixtureGroups", Array(fixtureGroups.Select(FixtureGroupJson)));
                    FlowJsonCodec.SetProperty(Property(projection, "budget"), "fixtureAcquireMs", Number(fixtureAcquire));
                    FlowJsonCodec.SetProperty(Property(projection, "budget"), "fixtureReleaseMs", Number(fixtureRelease));
                }
                if (!_legacyConsolePolicy) FlowJsonCodec.SetProperty(projection, "consolePolicyVersion", Number(2));
                if (skipIntermediateFinally) FlowJsonCodec.SetProperty(projection, "skipIntermediateFinally", Bool(true));
                if (continueOnCaseFailure) FlowJsonCodec.SetProperty(projection, "continueOnCaseFailure", Bool(true));
                if (executionPolicy != null) FlowJsonCodec.SetProperty(projection, "executionPolicy", Parse(executionPolicy.CanonicalJson));
                WithSubtitle(projection, subtitle);
                string canonical = Json(projection);
                SnapshotLimit(canonical, "FLOW_COMPILED_LIMIT", "$");
                Require(new UTF8Encoding(false, true).GetByteCount(canonical) <= FlowCompiledPlanReader.MaxCompiledBytes, "FLOW_COMPILED_LIMIT", "$", "Compiled semantic UTF-8 exceeds its 8 MiB limit.");
                // Runtime source lookup still indexes the canonical Selection array.
                if (_suiteField != "selection")
                    foreach (var location in sourceMap.Elements().ToArray())
                    {
                        string key = FlowJsonSchema.Name(location);
                        string canonicalKey = FlowSuiteSource.CanonicalRowPath(key, _suiteField);
                        if (key != canonicalKey) FlowJsonCodec.SetProperty(sourceMap, canonicalKey, new XElement(location));
                    }
                return new FlowPlan(name, orderedCases, new FlowSuite(selection, continueOnCaseFailure, fixtureGroups, skipIntermediateFinally), Json(requirements), Json(source), Json(sourceMap),
                    total, complete, canonical, FlowCanonicalJson.Hash(canonical), executionPolicy, _reportMs, _runtime, subtitle, _legacyConsolePolicy);
            }

            private static void PolicyFields(XElement value, string path, string code, params string[] names)
            {
                Require(Type(value) == "object", code, path, "Policy must be an object.");
                Require(value.Elements().All(field => names.Contains(FlowJsonSchema.Name(field), StringComparer.Ordinal)),
                    code, path, "Unknown policy field.");
            }
            private static bool PolicyBoolean(XElement value, string path, string code, bool fallback = false)
            {
                if (value == null) return fallback;
                Require(Type(value) == "boolean", code, path, "Policy value must be a boolean.");
                return value.Value == "true";
            }
            private static string PolicyText(XElement value, string path, string code, bool required = false)
            {
                if (value == null && !required) return "";
                Require(Type(value) == "string" && (!required || !string.IsNullOrWhiteSpace(value.Value)), code, path,
                    required ? "Policy value must be a nonempty string." : "Policy value must be a string.");
                return value.Value;
            }
            private static string[] PolicyStrings(XElement value, string path, string code, StringComparer comparer)
            {
                if (value == null) return System.Array.Empty<string>();
                Require(Type(value) == "array", code, path, "Policy value must be a string array.");
                var result = value.Elements().Select(item => PolicyText(item, path, code, true).Trim()).ToArray();
                Require(result.Distinct(comparer).Count() == result.Length, code, path, "Policy values must be unique after trimming.");
                return result;
            }
            private static FlowActionGizmos Gizmos(XElement value, string path)
            {
                if (value == null) return null;
                const string code = "FLOW_GIZMOS_POLICY_INVALID";
                PolicyFields(value, path, code, "scene", "game");
                bool scene = PolicyBoolean(Property(value, "scene"), path + ".scene", code);
                bool game = PolicyBoolean(Property(value, "game"), path + ".game", code);
                return scene || game ? new FlowActionGizmos(scene, game) : null;
            }
            private static IEnumerable<FlowAction> Actions(FlowNode node)
            {
                if (node is FlowAction action) yield return action;
                else if (node is FlowSequence sequence)
                {
                    foreach (var child in sequence.Children)
                        foreach (var item in Actions(child)) yield return item;
                }
                else if (node is FlowIf branch)
                {
                    foreach (var item in Actions(branch.Then)) yield return item;
                    if (branch.Else != null) foreach (var item in Actions(branch.Else)) yield return item;
                }
                else if (node is FlowBoundedLoop loop)
                {
                    if (loop.Probe != null) foreach (var item in Actions(loop.Probe)) yield return item;
                    foreach (var item in Actions(loop.Body)) yield return item;
                }
            }
            public static FlowLogRule[] ReadAcceptedCaseLogPolicy(FlowCase acceptedCase)
            {
                if (acceptedCase == null) throw new ArgumentNullException(nameof(acceptedCase));
                CheckSnapshotInput(acceptedCase.LogPolicyJson, FlowCompiledPlanReader.MaxCompiledBytes);
                FlowCanonicalJson.RequireUnicodeText(acceptedCase.LogPolicyJson);
                var compilation = new Compilation(null, null, true) { _caseId = acceptedCase.CaseId };
                string canonical = compilation.LogPolicy(Parse(acceptedCase.LogPolicyJson), acceptedCase.Normal, acceptedCase.Finally, out var rules);
                Require(canonical == acceptedCase.LogPolicyJson, "FLOW_LOG_POLICY_INVALID", acceptedCase.CaseId + ".logPolicy",
                    "Accepted log policy must retain its exact compiled canonical bytes.");
                return rules;
            }
            private string LogPolicy(XElement value, FlowNode normal, FlowNode finallyNode) => LogPolicy(value, normal, finallyNode, out _);
            private string LogPolicy(XElement value, FlowNode normal, FlowNode finallyNode, out FlowLogRule[] decodedRules)
            {
                decodedRules = System.Array.Empty<FlowLogRule>();
                if (value == null) return "[]";
                const string code = "FLOW_LOG_POLICY_INVALID";
                string path = _caseId + ".logPolicy";
                Require(Type(value) == "array", code, path, "Log policy must be an ordered rule array.");
                var frozen = new List<XElement>();
                var rules = new List<FlowLogRule>();
                var ids = new HashSet<string>(FlowCatalog.IdComparer);
                var actionNames = Actions(normal).Concat(Actions(finallyNode))
                    .GroupBy(item => item.NodeId.Trim(), FlowCatalog.IdComparer)
                    .ToDictionary(group => group.Key, group => group.ToArray(), FlowCatalog.IdComparer);
                foreach (var rule in value.Elements())
                {
                    PolicyFields(rule, path, code, "id", "action", "levels", "messageContains", "messageRegex", "stackContains", "stackRegex", "phaseIds", "nodeIds", "maximumCount");
                    string id = PolicyText(Property(rule, "id"), path + ".id", code, true).Trim();
                    Require(ids.Add(id), code, path, "Rule IDs must be unique under the existing policy ID comparer.");
                    string action = Property(rule, "action") == null ? "allow" : PolicyText(Property(rule, "action"), path + ".action", code, true).Trim().ToLowerInvariant();
                    Require(action == "allow" || action == "deny", code, path, "Rule action must be allow or deny.");
                    int maximum = -1;
                    var count = Property(rule, "maximumCount");
                    if (count != null)
                    {
                        Require(Type(count) == "number", code, path + ".maximumCount", "Rule maximumCount must be an integer >= -1.");
                        Require(int.TryParse(Json(count), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out maximum) && maximum >= -1,
                            code, path + ".maximumCount", "Rule maximumCount must be an integer >= -1 within Int32 range.");
                    }
                    var levels = PolicyStrings(Property(rule, "levels"), path + ".levels", code, FlowCatalog.IdComparer);
                    var phases = PolicyStrings(Property(rule, "phaseIds"), path + ".phaseIds", code, FlowCatalog.IdComparer);
                    string ResolveName(string candidate, string[] names, string field)
                    {
                        string found = names.FirstOrDefault(name => FlowCatalog.IdComparer.Equals(name, candidate));
                        Require(found != null, code, path + "." + field, "Unsupported policy selector: " + candidate);
                        return found;
                    }
                    levels = levels.Select(level => ResolveName(level, new[] { "Log", "Warning", "Error", "Exception", "Assert" }, "levels")).ToArray();
                    phases = phases.Select(phase => ResolveName(phase, new[] { "Normal", "Finally" }, "phaseIds")).ToArray();
                    var nodes = PolicyStrings(Property(rule, "nodeIds"), path + ".nodeIds", code, FlowCatalog.IdComparer);
                    for (int index = 0; index < nodes.Length; index++)
                    {
                        Require(actionNames.TryGetValue(nodes[index], out var matches) && matches.Length == 1,
                            code, path + ".nodeIds", "Node selector must identify exactly one Action definition in this Case.");
                        nodes[index] = matches[0].NodeId.Trim();
                    }
                    string messageContains = PolicyText(Property(rule, "messageContains"), path + ".messageContains", code);
                    string messageRegex = PolicyText(Property(rule, "messageRegex"), path + ".messageRegex", code);
                    string stackContains = PolicyText(Property(rule, "stackContains"), path + ".stackContains", code);
                    string stackRegex = PolicyText(Property(rule, "stackRegex"), path + ".stackRegex", code);
                    frozen.Add(Object(("id", String(id)), ("action", String(action)), ("levels", Array(levels.Select(String))),
                        ("messageContains", String(messageContains)), ("messageRegex", String(messageRegex)),
                        ("stackContains", String(stackContains)), ("stackRegex", String(stackRegex)),
                        ("phaseIds", Array(phases.Select(String))), ("nodeIds", Array(nodes.Select(String))), ("maximumCount", Number(maximum))));
                    // Translation is solely for existing pure validation. No execution plan is created.
                    rules.Add(new FlowLogRule { id = id, action = action, levels = levels, messageContains = messageContains,
                        messageRegex = messageRegex, stackContains = stackContains, stackRegex = stackRegex,
                        phaseIds = phases, caseIds = nodes, maximumCount = maximum });
                }
                string policyJson = Json(Array(frozen)); // Freeze before any host can mutate detached validation copies.
                decodedRules = rules.Select(rule => rule.Copy()).ToArray();
                if (rules.Count == 0) return policyJson;
                var checkedPolicy = FlowLogPolicy.Evaluate(System.Array.Empty<FlowConsoleRecord>(), System.Array.Empty<FlowLogInterval>(), rules.Select(rule => rule.Copy()));
                AcceptPolicyDiagnostics(checkedPolicy.diagnostics, path);
                Require(checkedPolicy.policyValid, code, path, "Log policy validation failed.");
                if (!_snapshot)
                {
                    ExceptionNodeId = _caseId; ExceptionIndex = -1;
                    AcceptPolicyDiagnostics(_host.ValidateLogPolicy(rules.Select(rule => rule.Copy()).ToArray()), path);
                    ExceptionNodeId = ""; ExceptionIndex = -1;
                }
                return policyJson;
            }
            private void AcceptPolicyDiagnostics(IEnumerable<FlowDiagnostic> diagnostics, string path)
            {
                Require(diagnostics != null, "FLOW_VALIDATION_CONTRACT", path, "Validation host returned no diagnostics collection.");
                foreach (var diagnostic in diagnostics)
                {
                    Require(diagnostic != null && new[] { "error", "warning", "info" }.Contains(diagnostic.severity)
                        && !string.IsNullOrWhiteSpace(diagnostic.code) && !string.IsNullOrWhiteSpace(diagnostic.message),
                        "FLOW_VALIDATION_CONTRACT", path, "Validation host returned an invalid diagnostic.");
                    Require(diagnostic.severity != "error", diagnostic.code, path, diagnostic.message);
                    Diagnostics.Add(new FlowCompileDiagnostic(diagnostic.code, path, diagnostic.message, diagnostic.severity));
                }
            }

            private static XElement Requirements(XElement value)
            {
                value ??= Object(); Fields(value, "requirements", "editorModes", "requiresReady");
                Require(Boolean(Property(value, "requiresReady"), "requirements.requiresReady", true), "FLOW_ADMISSION_REQUIRED", "requirements", "Flow cannot opt out of fresh authoritative admission.");
                var modes = Property(value, "editorModes") ?? Array(new[] { String("EditMode"), String("PlayMode"), String("Paused") });
                var names = Items(modes, "requirements.editorModes", 1, 3).Select(item => Text(item, "editorModes")).ToArray();
                Require(names.Distinct(StringComparer.Ordinal).Count() == names.Length
                    && names.All(mode => mode == "EditMode" || mode == "PlayMode" || mode == "Paused"), "FLOW_MODE_INVALID", "requirements.editorModes", "Unsupported or duplicate mode.");
                return Object(("editorModes", Array(names.OrderBy(name => name, StringComparer.Ordinal).Select(String))), ("requiresReady", Bool(true)));
            }

            // Resource guard only. Shared FlowJsonCodec still performs all syntax parsing.
            internal static void StructureLimit(string json, int maximumDepth, int maximumValues)
            {
                bool quoted = false, escaped = false; int depth = 0, values = 0;
                foreach (char character in json)
                {
                    if (quoted)
                    {
                        if (escaped) escaped = false;
                        else if (character == '\\') escaped = true;
                        else if (character == '"') quoted = false;
                        continue;
                    }
                    if (character == '"') quoted = true;
                    else if (character == '[' || character == '{')
                    { depth++; values++; Require(depth <= maximumDepth, "FLOW_INPUT_LIMIT", "$", "JSON nesting exceeds its input bound."); }
                    else if (character == ']' || character == '}') depth--;
                    else if (character == ',') values++;
                    Require(values <= maximumValues, "FLOW_INPUT_LIMIT", "$", "JSON container/value count exceeds the request bound.");
                }
            }

            private FlowNode Node(XElement value, string path, Dictionary<string, Producer> available, string loopId, bool finallyPhase, int depth, bool probeOnly = false, bool prepareAncestor = false, bool directSequence = false)
            {
                Require(depth <= 64 && _nodeIds.Count < 10000, "FLOW_NODE_LIMIT", path, "Control-tree depth/node limit exceeded.");
                string kind = Text(Property(value, "kind"), path + ".kind"), id = Text(Property(value, "nodeId"), path + ".nodeId");
                Require(_nodeIds.Add(id), "FLOW_NODE_DUPLICATE", path, "nodeId must be globally unique across definitions.");
                switch (kind)
                {
                    case "Sequence":
                        Fields(value, path, "kind", "nodeId", "children", "prepareTimeoutMs");
                        var sources = Items(Property(value, "children"), path + ".children", 0, 10000).ToArray();
                        bool prepares = sources.Any(child => Property(child, "prepare") is XElement mark && !(Type(mark) == "boolean" && mark.Value == "false"));
                        Require(!prepares || !prepareAncestor && !finallyPhase && loopId == "", "FLOW_PREPARE_PLACEMENT", path,
                            "Prepare requires direct Actions in a nonnested Normal Sequence outside loops.");
                        Require(Property(value, "prepareTimeoutMs") == null || _snapshot && prepares, "FLOW_PREPARE_TIMEOUT_RESERVED", path,
                            "Matching uses the framework Step timeout; it has no separate authored timeout.");
                        long matchTimeout = prepares ? _snapshot ? Integer(Property(value, "prepareTimeoutMs"), path, 1, long.MaxValue) : _timeouts.StepTimeoutMs : 0;
                        for (int index = 0; index < sources.Length; index++)
                            if (Property(sources[index], "prepare")?.Value == "true" && Property(sources[index], "onMatchStartAt") == null)
                            {
                                sources[index] = new XElement(sources[index]);
                                FlowJsonCodec.SetProperty(sources[index], "onMatchStartAt", String(index + 1 < sources.Length
                                    ? Text(Property(sources[index + 1], "nodeId"), path) : "$end"));
                            }
                        var children = sources.Select((child, index) => Node(child, path + ".children[" + index.ToString(CultureInfo.InvariantCulture) + "]",
                            available, loopId, finallyPhase, depth + 1, probeOnly, prepareAncestor || prepares, true)).ToArray();
                        for (int index = 0; index < children.Length; index++)
                            if (children[index] is FlowAction action && action.Prepare != "" && action.OnMatchStartAt != "$end")
                                Require(children.Skip(index + 1).Any(child => child.NodeId == action.OnMatchStartAt), "FLOW_PREPARE_TARGET", path,
                                    "onMatchStartAt must name a later direct sibling or $end.");
                        return new FlowSequence(id, children, checked(matchTimeout + children.Aggregate(0L, (sum, child) => checked(sum + child.WorstCaseMs))), matchTimeout);
                    case "If":
                        Fields(value, path, "kind", "nodeId", "predicate", "then", "else");
                        var predicate = Property(value, "predicate"); Predicate(predicate, available, loopId, path + ".predicate");
                        var thenNode = Node(Property(value, "then"), path + ".then", new Dictionary<string, Producer>(available), loopId, finallyPhase, depth + 1, probeOnly, prepareAncestor);
                        var elseNode = Property(value, "else") == null ? null : Node(Property(value, "else"), path + ".else", new Dictionary<string, Producer>(available), loopId, finallyPhase, depth + 1, probeOnly, prepareAncestor);
                        return new FlowIf(id, Json(predicate), thenNode, elseNode, Math.Max(thenNode.WorstCaseMs, elseNode?.WorstCaseMs ?? 0));
                    case "BoundedLoop":
                        Fields(value, path, "kind", "nodeId", "maxIterations", "probe", "predicate", "body", "timeoutMs", "finalProbeOnLimit");
                        int count = (int)Integer(Property(value, "maxIterations"), path + ".maxIterations", 1, 10000);
                        var iteration = new Dictionary<string, Producer>(available);
                        var probe = Property(value, "probe") == null ? null : Node(Property(value, "probe"), path + ".probe", iteration, id, finallyPhase, depth + 1, true);
                        var loopPredicate = Property(value, "predicate"); Predicate(loopPredicate, iteration, id, path + ".predicate");
                        var body = Node(Property(value, "body"), path + ".body", iteration, id, finallyPhase, depth + 1, probeOnly, prepareAncestor);
                        long? loopTimeout = Property(value, "timeoutMs") == null ? (long?)null : Integer(Property(value, "timeoutMs"), path + ".timeoutMs", 1, long.MaxValue);
                        bool finalProbe = Boolean(Property(value, "finalProbeOnLimit"), path + ".finalProbeOnLimit", false);
                        return new FlowBoundedLoop(id, count, Json(loopPredicate), probe, body,
                            FlowLoopSemantics.WorstCase(count, probe, body, loopTimeout, finalProbe), loopTimeout, finalProbe);
                    case "Action":
                        var mark = Property(value, "prepare");
                        bool isPrepare = mark != null && !(Type(mark) == "boolean" && mark.Value == "false");
                        Require(!isPrepare || directSequence && !finallyPhase && loopId == "", "FLOW_PREPARE_PLACEMENT", path, "Prepare requires a Normal Sequence.");
                        return Action(value, path, id, available, loopId, finallyPhase, probeOnly);
                    default: throw new CompileFailure("FLOW_NODE_KIND_UNSUPPORTED", path, "Unsupported node kind: " + kind);
                }
            }

            private FlowAction Action(XElement value, string path, string id, Dictionary<string, Producer> available, string loopId, bool finallyPhase, bool probeOnly)
            {
                Fields(value, path, "kind", "nodeId", "stepId", "arguments", "bindings", "timeoutMs", "cleanupTimeoutMs", "pollIntervalMs", "allowSkipped", "gizmos", "prepare", "onMatchStartAt", "fastcapturetarget");
                var screenshot = Property(value, "fastcapturetarget");
                string screenshotTarget = "";
                if (screenshot != null)
                {
                    Require(Type(screenshot) == "string", "FLOW_FASTCAPTURE_TARGET_INVALID", path + ".fastcapturetarget", "Expected a selector string.");
                    try { screenshotTarget = FlowFastCaptureTarget.Normalize(screenshot.Value); }
                    catch (FormatException error) { Require(false, "FLOW_FASTCAPTURE_TARGET_INVALID", path + ".fastcapturetarget", error.Message); }
                }
                var mark = Property(value, "prepare");
                Require(mark == null || Type(mark) == "boolean" || Type(mark) == "string" && mark.Value == "check",
                    "FLOW_PREPARE_VALUE", path, "prepare must be true, false or check.");
                string prepare = mark == null || mark.Value == "false" ? "" : mark.Value;
                string matchTarget = Property(value, "onMatchStartAt") == null ? "" : Text(Property(value, "onMatchStartAt"), path);
                Require(prepare != "check" || matchTarget != "", "FLOW_PREPARE_TARGET", path, "Check entries require an explicit target.");
                Require(prepare != "" || matchTarget == "", "FLOW_PREPARE_TARGET", path, "A match target requires prepare.");
                var gizmos = Gizmos(Property(value, "gizmos"), path + ".gizmos");
                string stepId = Text(Property(value, "stepId"), path + ".stepId");
                ValidationCaseId = _caseId; ValidationStepId = stepId; ValidationPath = path + ".arguments";
                ExceptionNodeId = id;
                Require(_registry.TryGet(stepId, out var descriptor), "FLOW_STEP_NOT_FOUND", path, "Missing or invalid registered Step: " + stepId);
                Require(prepare == "" || descriptor.supportsPrepare, "FLOW_PREPARE_UNSUPPORTED", path, "Step must implement IFlowPrepareStep.");
                Require(prepare == "" || stepId != "upilot.console_capture_start", "FLOW_PREPARE_CAPTURE", path, "Capture is mandatory.");
                bool validRevision = Guid.TryParse(descriptor.implementationRevision, out var revision);
                Require(!string.IsNullOrWhiteSpace(descriptor.typeIdentity) && validRevision
                    && revision != Guid.Empty, "FLOW_IMPLEMENTATION_IDENTITY_MISSING", path, "v2 requires original implementation typeIdentity and module MVID.");
                int phaseProtocolVersion = 0;
                if (_registry is IFlowStepPhaseRegistry phased && phased.TryGetPhaseProtocolVersion(stepId, out int declaredProtocol))
                    phaseProtocolVersion = declaredProtocol;
                Require(phaseProtocolVersion >= 0 && phaseProtocolVersion <= 1, "FLOW_PHASE_PROTOCOL_UNSUPPORTED", path,
                    "Registered phased protocol is unsupported.");
                var metadata = descriptor.hasMetadata ? descriptor.metadata : null;
                if (metadata != null)
                {
                    // Registry schemas are outside the author request's structure guard. Bound their
                    // raw JSON before this compiler parses or recursively writes enum literals.
                    SnapshotLimit(metadata.argumentSchema, "FLOW_METADATA_LIMIT", path + ".metadata.argumentSchema");
                    SnapshotLimit(metadata.inputSchema, "FLOW_METADATA_LIMIT", path + ".metadata.inputSchema");
                    SnapshotLimit(metadata.outputSchema, "FLOW_METADATA_LIMIT", path + ".metadata.outputSchema");
                }
                Require(!probeOnly || metadata?.readOnly == true, "FLOW_PROBE_REQUIRES_READONLY", path,
                    "Probe actions require an explicit provider readOnly declaration; this is a contract, not a sandbox.");
                Require(metadata != null && metadata.argumentEncoding == "json", "FLOW_ARGUMENT_ENCODING", path, "Explicit JSON Step metadata is required.");
                string encoding = "json";
                var arguments = Property(value, "arguments");
                Require(arguments != null, "FLOW_ARGUMENTS_REQUIRED", path, "Arguments must be explicit, including null when permitted by schema.");
                string argumentText = Json(arguments);
                FlowJsonSchema.Validate(arguments, FlowJsonSchema.Parse(metadata.argumentSchema), stepId + ".input");
                long timeout = Property(value, "timeoutMs") == null ? _timeouts.StepDuration(descriptor) : Integer(Property(value, "timeoutMs"), path, 1, long.MaxValue);
                long cleanup = Property(value, "cleanupTimeoutMs") == null ? _timeouts.CleanupTimeoutMs : Integer(Property(value, "cleanupTimeoutMs"), path, 1, long.MaxValue);
                long poll = Property(value, "pollIntervalMs") == null ? Milliseconds(descriptor.pollIntervalSeconds, path, true) : Integer(Property(value, "pollIntervalMs"), path, 0, long.MaxValue);
                bool skipped = Boolean(Property(value, "allowSkipped"), path, false);
                var bindings = Property(value, "bindings") ?? Object(); Require(Type(bindings) == "object", "FLOW_BINDINGS_INVALID", path, "Bindings must be an object.");
                Require(prepare == "" || !bindings.Elements().Any(binding => Property(binding, "output") != null),
                    "FLOW_PREPARE_INPUT", path, "Matching cannot depend on Step outputs.");
                var inputSchema = metadata?.supportsBoundInputs == true ? FlowJsonSchema.Parse(metadata.inputSchema) : null;
                if (inputSchema != null)
                    foreach (var required in Property(inputSchema, "required")?.Elements() ?? Enumerable.Empty<XElement>())
                        Require(Property(bindings, required.Value) != null, "FLOW_INPUT_BINDING_REQUIRED", path,
                            "Required Step input has no binding: " + required.Value);
                if (bindings.HasElements)
                {
                    Require(metadata?.supportsBoundInputs == true, "FLOW_BINDINGS_UNSUPPORTED", path, "Registered Step does not support bound inputs.");
                    foreach (var binding in bindings.Elements())
                    {
                        var expected = Property(Property(inputSchema, "properties"), FlowJsonSchema.Name(binding));
                        Require(expected != null, "FLOW_BINDING_UNKNOWN_INPUT", path, "Binding refers to an undeclared Step input.");
                        string actualType = Operand(binding, available, loopId, path + ".bindings");
                        Require(Compatible(actualType, SchemaType(expected, path)), "FLOW_BINDING_TYPE", path, "Producer and input types differ.");
                        var literal = Property(binding, "literal");
                        if (literal != null) FlowJsonSchema.Validate(literal, expected, path + ".bindings." + FlowJsonSchema.Name(binding));
                    }
                }
                // A fresh one-action validation snapshot adapts the existing host contract.
                // It is never an executing plan, never appended to v1 arrays and never hashed as v1.
                var validation = new FlowStepPlan { steps = new[] { new FlowStepItem { instanceId = id, stepId = stepId,
                    arguments = argumentText, phase = finallyPhase ? "Finally" : "Normal", timeoutSeconds = timeout / 1000d,
                    cleanupTimeoutSeconds = cleanup / 1000d, pollIntervalSeconds = poll / 1000d, allowSkipped = skipped } } };
                ExceptionNodeId = id; ExceptionIndex = 0;
                ValidationStage = "argumentBusiness";
                IEnumerable<FlowDiagnostic> diagnostics;
                bool effectiveSupported = false;
                if (encoding == "json" && _host is IFlowEffectiveArgumentValidationHost effectiveHost)
                {
                    CountArgumentCheck(path);
                    var result = effectiveHost.ValidateEffectiveArguments(descriptor.Copy(),
                        new FlowArgumentValidationRequest { argumentsJson = argumentText, schemaOnly = true },
                        () => _registry.Create(stepId), out effectiveSupported);
                    diagnostics = effectiveSupported ? CheckedArgumentResult(result, path).diagnostics : null;
                }
                else diagnostics = null;
                if (!effectiveSupported) diagnostics = _host.ValidateArguments(validation, 0, descriptor.Copy(), () => _registry.Create(stepId));
                Require(diagnostics != null, "FLOW_VALIDATION_CONTRACT", path, "Validation host returned no diagnostics collection.");
                foreach (var diagnostic in diagnostics)
                {
                    Require(diagnostic != null && new[] { "error", "warning", "info" }.Contains(diagnostic.severity)
                        && !string.IsNullOrWhiteSpace(diagnostic.code) && !string.IsNullOrWhiteSpace(diagnostic.message),
                        "FLOW_VALIDATION_CONTRACT", path, "Validation host returned an invalid diagnostic.");
                    AddArgumentDiagnostic(diagnostic, path, _caseId, "", id, stepId, null, null, -1, arguments);
                }
                ExceptionNodeId = ""; ExceptionIndex = -1;
                ValidationStage = "definition";
                var metadataJson = Metadata(metadata, encoding);
                var node = new FlowAction(id, stepId, descriptor.typeIdentity, revision.ToString("D"), Json(arguments), encoding,
                    Json(metadataJson), Json(bindings), timeout, cleanup, poll, skipped, gizmos, phaseProtocolVersion, prepare, matchTarget, descriptor.subtitle, screenshotTarget);
                if (effectiveSupported) _argumentActions[_caseId].Add(new ArgumentAction {
                    Descriptor = descriptor.Copy(), Arguments = argumentText, Bindings = new XElement(bindings),
                    ArgumentValues = new XElement(arguments), Path = path, NodeId = id
                });
                if (stepId == "upilot.console_capture_start") _captureNodes.Add(node);
                if (!skipped && prepare == "" && metadata != null)
                    available.Add(id, new Producer { Schema = FlowJsonSchema.Parse(metadata.outputSchema), LoopId = loopId });
                ValidationStepId = ""; ValidationPath = _caseId;
                return node;
            }

            private void Predicate(XElement value, Dictionary<string, Producer> available, string loopId, string path)
            {
                string op = Text(Property(value, "op"), path + ".op");
                if (op == "and" || op == "or")
                {
                    Fields(value, path, "op", "args");
                    foreach (var argument in Items(Property(value, "args"), path, 2, 64)) Predicate(argument, available, loopId, path + ".args");
                    return;
                }
                if (op == "not") { Fields(value, path, "op", "arg"); Predicate(Property(value, "arg"), available, loopId, path + ".arg"); return; }
                Fields(value, path, "op", "left", "right");
                Require(new[] { "eq", "ne", "lt", "le", "gt", "ge" }.Contains(op), "FLOW_PREDICATE_OPERATOR", path, "Unknown pure predicate operator.");
                string left = Operand(Property(value, "left"), available, loopId, path + ".left");
                string right = Operand(Property(value, "right"), available, loopId, path + ".right");
                Require(Compatible(left, right) || Compatible(right, left), "FLOW_PREDICATE_TYPE", path, "Predicate operand types differ.");
                Require((op == "eq" || op == "ne") ? new[] { "string", "number", "integer", "boolean", "null" }.Contains(left)
                    : left == "number" || left == "integer", "FLOW_PREDICATE_TYPE", path, "Predicate requires supported scalar operand types.");
            }

            private string Operand(XElement value, Dictionary<string, Producer> available, string loopId, string path)
            {
                Fields(value, path, "literal", "input", "output", "constraints");
                Require(value.Elements().Count(item => FlowJsonSchema.Name(item) != "constraints") == 1,
                    "FLOW_OPERAND_INVALID", path, "Exactly one literal/input/output is required.");
                if (Property(value, "constraints") is XElement constraints)
                {
                    foreach (var constraint in Items(constraints, path + ".constraints", 1, 64))
                    {
                        var schema = FlowJsonSchema.Parse(Json(constraint));
                        if (Property(value, "literal") is XElement constrainedLiteral)
                            FlowJsonSchema.Validate(constrainedLiteral, schema, path);
                    }
                }
                var literal = Property(value, "literal");
                if (literal != null) return Type(literal) == "number" && Integral(Json(literal)) ? "integer" : Type(literal);
                var input = Property(value, "input");
                if (input != null)
                {
                    Fields(input, path, "name"); string name = Text(Property(input, "name"), path);
                    var schema = Property(Property(_parameters, "properties"), name);
                    Require(schema != null, "FLOW_INPUT_UNDECLARED", path, "Input is not declared by the Case parameter schema.");
                    _usedInputs[_caseId].Add(name); return SchemaType(schema, path);
                }
                var output = Property(value, "output"); Fields(output, path, "nodeId", "scope", "path");
                string producerId = Text(Property(output, "nodeId"), path), scope = Text(Property(output, "scope"), path);
                Require(available.TryGetValue(producerId, out var producer), "FLOW_PRODUCER_NOT_DOMINATING", path, "Producer is missing, skipped or does not dominate this use.");
                Require(scope == "currentCase" && producer.LoopId == "" || scope == "currentIteration" && loopId != "" && producer.LoopId == loopId,
                    "FLOW_OUTPUT_SCOPE", path, "Output reference crosses an iteration boundary or has an unknown scope.");
                string pointer = Text(Property(output, "path"), path);
                Require(pointer.StartsWith("/", StringComparison.Ordinal), "FLOW_OUTPUT_PATH", path, "Output path must be a JSON pointer to a declared property.");
                var current = producer.Schema;
                foreach (string encoded in pointer.Substring(1).Split('/'))
                {
                    Require(!encoded.Replace("~0", "").Replace("~1", "").Contains("~"), "FLOW_OUTPUT_PATH", path, "Invalid JSON pointer escape.");
                    string field = encoded.Replace("~1", "/").Replace("~0", "~");
                    current = Property(Property(current, "properties"), field);
                    Require(current != null, "FLOW_OUTPUT_UNDECLARED", path, "Output path has no declared schema.");
                }
                return SchemaType(current, path);
            }

            private static string SchemaType(XElement schema, string path)
            {
                string type = Property(schema, "type")?.Value;
                Require(new[] { "string", "boolean", "integer", "number", "object", "array", "null" }.Contains(type), "FLOW_SCHEMA_TYPE_REQUIRED", path, "A concrete declared type is required for dataflow.");
                return type;
            }
            private static bool Compatible(string actual, string expected) => actual == expected || actual == "integer" && expected == "number";
            private static bool Integral(string number)
            {
                int exponentAt = number.IndexOf('e');
                string mantissa = exponentAt < 0 ? number : number.Substring(0, exponentAt);
                BigInteger exponent = exponentAt < 0 ? BigInteger.Zero
                    : BigInteger.Parse(number.Substring(exponentAt + 1), CultureInfo.InvariantCulture);
                int dot = mantissa.IndexOf('.');
                return exponent >= (dot < 0 ? 0 : mantissa.Length - dot - 1);
            }
            private static void SnapshotLimit(string json, string code, string path)
            {
                // This is an 8 Mi UTF-16 character precheck, plus the reader's depth/count policy.
                // It is not a byte limit; final canonical output still requires strict UTF-8 <= 8 MiB.
                try { CheckSnapshotInput(json, FlowCompiledPlanReader.MaxCompiledBytes); }
                catch (FormatException failure) { throw new CompileFailure(code, path, failure.Message, failure); }
            }

            private static XElement Metadata(FlowStepMetadata metadata, string encoding)
            {
                var result = Object(
                ("declared", Bool(metadata != null)),
                ("version", Number(metadata?.version ?? 1)), ("argumentEncoding", String(encoding)),
                ("argumentSchema", Parse(metadata?.argumentSchema ?? "{\"type\":\"string\"}")),
                ("inputSchema", Parse(metadata?.inputSchema ?? "{}")), ("outputSchema", Parse(metadata?.outputSchema ?? "{}")),
                ("supportsBoundInputs", Bool(metadata?.supportsBoundInputs == true)),
                ("readOnly", Bool(metadata?.readOnly == true)),
                ("requirements", Array((metadata?.requirements ?? System.Array.Empty<string>()).OrderBy(item => item, StringComparer.Ordinal).Select(String))),
                ("allowedModes", Array((metadata?.allowedModes ?? System.Array.Empty<string>()).OrderBy(item => item, StringComparer.Ordinal).Select(String))),
                ("resourceClaims", Array((metadata?.resourceClaims ?? System.Array.Empty<string>()).OrderBy(item => item, StringComparer.Ordinal).Select(String))),
                ("completionKind", String(metadata?.completionKind ?? "legacy")), ("recoverySupport", String(metadata?.recoverySupport ?? "legacy")));
                if (metadata?.defaultStringLength > 0)
                    FlowJsonCodec.SetProperty(result, "fieldLimits", Object(("stringLength", Number(metadata.defaultStringLength)), ("arrayItems", Number(metadata.defaultArrayItems))));
                return result;
            }

            // Same structural micro-transition unit as FlowControlReducer; repeated Waiting/poll and
            // absorbing safety facts cost zero. Frames are already pushed on entry to Work. Each Case
            // adds four owner transitions: Normal push, Normal->Finally, Finally push, and Completed.
            private static long Work(FlowNode node) => node switch
            {
                FlowSequence sequence => sequence.Children.Aggregate(sequence.PrepareTimeoutMs > 0 ? 3L : 2L, (sum, child) => checked(sum + 1 + Work(child))),
                FlowIf branch => checked(3 + Math.Max(checked(1 + Work(branch.Then)), branch.Else == null ? 0 : checked(1 + Work(branch.Else)))),
                FlowBoundedLoop loop => checked(1 + loop.MaxIterations * checked(5 + (loop.Probe == null ? 0 : Work(loop.Probe)) + Work(loop.Body))
                    + (loop.FinalProbeOnLimit ? 4 + (loop.Probe == null ? 0 : Work(loop.Probe)) : 0)),
                _ => 2,
            };
            private static bool FirstUnconditionalAction(FlowNode node, out FlowAction action)
            {
                action = node as FlowAction;
                if (action != null)
                {
                    if (action.NodeId.EndsWith("/__prepare_mode", StringComparison.Ordinal)
                        && (action.StepId == "upilot.enter_edit_mode" || action.StepId == "upilot.enter_play_mode")) action = null;
                    return true;
                }
                if (!(node is FlowSequence sequence)) return false;
                foreach (var child in sequence.Children)
                {
                    if (!FirstUnconditionalAction(child, out action)) return false;
                    if (action != null) return true;
                }
                return true;
            }
            private static XElement CaseJson(FlowCase value)
            {
                var result = Object(("caseId", String(value.CaseId)),
                    ("parametersSchema", Parse(value.ParametersSchemaJson)), ("parameterDefaults", Parse(value.ParameterDefaultsJson)),
                    ("normal", NodeJson(value.Normal)), ("finally", NodeJson(value.Finally)), ("worstCaseMs", Number(value.WorstCaseMs)));
                if (value.FinallyTimeoutMs > 0)
                {
                    FlowJsonCodec.SetProperty(result, "caseTimeoutMs", Number(value.CaseTimeoutMs));
                    FlowJsonCodec.SetProperty(result, "finallyTimeoutMs", Number(value.FinallyTimeoutMs));
                }
                if (value.LogPolicyJson != "[]") FlowJsonCodec.SetProperty(result, "logPolicy", Parse(value.LogPolicyJson));
                if (value.ExpectedErrorCodes.Count > 0) FlowJsonCodec.SetProperty(result, "expectedErrorCodes", Array(value.ExpectedErrorCodes.Select(String)));
                if (value.ExpectedResultSpecified) FlowJsonCodec.SetProperty(result, "expectedResult", String(value.ExpectedResult));
                return WithSubtitle(result, value.Subtitle);
            }
            private static XElement NodeJson(FlowNode node)
            {
                var result = Object(("kind", String(node.Kind)), ("nodeId", String(node.NodeId)), ("worstCaseMs", Number(node.WorstCaseMs)));
                void Add(string name, XElement value) => FlowJsonCodec.SetProperty(result, name, value);
                switch (node)
                {
                    case FlowAction action:
                        if (action.FastCaptureTarget.Length > 0) Add("fastcapturetarget", String(action.FastCaptureTarget));
                        if (action.Subtitle.Length > 0) Add("subtitle", String(action.Subtitle));
                        Add("stepId", String(action.StepId)); Add("typeIdentity", String(action.TypeIdentity)); Add("implementationRevision", String(action.ImplementationRevision));
                        Add("arguments", Parse(action.ArgumentsJson)); Add("metadata", Parse(action.MetadataJson)); Add("bindings", Parse(action.BindingsJson));
                        Add("timeoutMs", Number(action.TimeoutMs)); Add("cleanupTimeoutMs", Number(action.CleanupTimeoutMs)); Add("pollIntervalMs", Number(action.PollIntervalMs)); Add("allowSkipped", Bool(action.AllowSkipped));
                        if (action.Gizmos != null) Add("gizmos", Object(("scene", Bool(action.Gizmos.Scene)), ("game", Bool(action.Gizmos.Game))));
                        if (action.PhaseProtocolVersion != 0) Add("phaseProtocolVersion", Number(action.PhaseProtocolVersion));
                        if (action.Prepare != "") { Add("prepare", action.Prepare == "check" ? String("check") : Bool(true)); Add("onMatchStartAt", String(action.OnMatchStartAt)); }
                        break;
                    case FlowSequence sequence:
                        Add("children", Array(sequence.Children.Select(NodeJson)));
                        if (sequence.PrepareTimeoutMs > 0) Add("prepareTimeoutMs", Number(sequence.PrepareTimeoutMs));
                        break;
                    case FlowIf branch: Add("predicate", Parse(branch.PredicateJson)); Add("then", NodeJson(branch.Then)); Add("else", branch.Else == null ? Null() : NodeJson(branch.Else)); break;
                    case FlowBoundedLoop loop:
                        Add("maxIterations", Number(loop.MaxIterations)); Add("probe", loop.Probe == null ? Null() : NodeJson(loop.Probe));
                        Add("predicate", Parse(loop.PredicateJson)); Add("body", NodeJson(loop.Body));
                        if (loop.TimeoutMs.HasValue) Add("timeoutMs", Number(loop.TimeoutMs.Value));
                        if (loop.FinalProbeOnLimit) Add("finalProbeOnLimit", Bool(true));
                        break;
                }
                return result;
            }
        }
    }
}
