using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Pure, read-only evaluation. The execution owner persists the result and diagnostics.</summary>
    public sealed class FlowPredicateEvaluator
    {
        // A validator may reuse only the immutable AST index within one checkpoint validation.
        // Scope, selected inputs, outputs, hashes and evidence are rebuilt for every occurrence.
        private readonly FlowPlan _indexedPlan;
        private Dictionary<string, Location> _planLocations;
        private readonly Dictionary<string, XElement> _planJson = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> _planSchemas = new(StringComparer.Ordinal);
        private int _cachedCharacters;
        private XElement ReadPlanText(FlowPlan plan, string json, bool schema = false)
        {
            // Only exact immutable text is reused, within this validator's original plan.
            // Clones prevent caller mutations from changing a later provenance check.
            bool cacheable = ReferenceEquals(_indexedPlan, plan) && json != null && json.Length <= 65536;
            var cache = schema ? _planSchemas : _planJson;
            if (cacheable && cache.TryGetValue(json, out var cached)) return new XElement(cached);
            var parsed = schema ? FlowJsonSchema.Parse(json) : ReadJson(json);
            if (cacheable && _planJson.Count + _planSchemas.Count < 256 && _cachedCharacters + json.Length <= 4 * 1024 * 1024)
            { cache.Add(json, new XElement(parsed)); _cachedCharacters += json.Length; }
            return parsed;
        }
        public FlowPredicateEvaluator() { }
        internal FlowPredicateEvaluator(FlowPlan plan) { _indexedPlan = plan; }

        public FlowPredicateResult Evaluate(FlowPlan plan, string predicateNodeId, FlowPredicateScope scope,
            IFlowPredicateOutputResolver resolver)
        {
            var evaluation = new Evaluation(plan, predicateNodeId, scope, resolver, this);
            try { return new FlowPredicateResult(evaluation.Run(), "", "", null, evaluation.Evidence); }
            catch (PredicateFailure ex) { return new FlowPredicateResult(null, ex.Code, ex.Message, ex.Original, evaluation.Evidence); }
            catch (Exception ex) { return new FlowPredicateResult(null, "FLOW_PREDICATE_INVALID", "Predicate evaluation failed; inspect the original exception.", ex, evaluation.Evidence); }
        }

        public FlowActionBindingResult ResolveActionBindings(FlowPlan plan, string actionNodeId, FlowPredicateScope scope,
            IFlowPredicateOutputResolver resolver)
        {
            var evaluation = new Evaluation(plan, actionNodeId, scope, resolver, this);
            try
            {
                var values = evaluation.RunBindings();
                return new FlowActionBindingResult(true, values.Inputs, values.Sources, FlowCanonicalJson.Hash(values.Inputs),
                    FlowCanonicalJson.Hash(values.Sources), "", "", null, evaluation.Evidence);
            }
            catch (PredicateFailure ex)
            { return new FlowActionBindingResult(false, null, null, null, null, ex.Code, ex.Message, ex.Original, evaluation.Evidence); }
            catch (Exception ex)
            { return new FlowActionBindingResult(false, null, null, null, null, "FLOW_BINDINGS_INVALID", "Binding resolution failed; inspect the original exception.", ex, evaluation.Evidence); }
        }

        private sealed class PredicateFailure : Exception
        {
            internal string Code { get; }
            internal Exception Original { get; }
            internal PredicateFailure(string code, string message, Exception original = null) : base(message, original)
            { Code = code; Original = original; }
        }
        private static void Require(bool condition, string code, string message)
        { if (!condition) throw new PredicateFailure(code, message); }
        private static string Type(XElement value) => (string)value?.Attribute("type");
        private static XElement Property(XElement value, string key) => FlowJsonSchema.Property(value, key);
        private static string Text(XElement value)
        {
            Require(Type(value) == "string" && !string.IsNullOrWhiteSpace(value.Value), "FLOW_PREDICATE_SHAPE", "Expected a nonempty string.");
            return value.Value;
        }
        private static void Fields(XElement value, params string[] names)
        {
            Require(Type(value) == "object", "FLOW_PREDICATE_SHAPE", "Expected an object.");
            Require(value.Elements().All(field => names.Contains(FlowJsonSchema.Name(field), StringComparer.Ordinal)),
                "FLOW_PREDICATE_SHAPE", "Unknown predicate field.");
        }
        private static bool SameScope(FlowPredicateScope a, FlowPredicateScope b) => a != null && b != null
            && a.RunId == b.RunId && a.SelectionId == b.SelectionId && a.CaseId == b.CaseId
            && a.CaseActivationId == b.CaseActivationId && a.LoopDefinitionId == b.LoopDefinitionId
            && a.LoopActivationId == b.LoopActivationId && a.Iteration == b.Iteration;
        private static FlowPredicateScope CaseScope(FlowPredicateScope scope) => new(scope.RunId, scope.SelectionId,
            scope.CaseId, scope.CaseActivationId);

        // Bound the shared parser's work before it materializes XML. This is a lexical resource guard,
        // not a replacement JSON parser; grammar and duplicate keys are checked by FlowJsonCodec.
        private static XElement ReadJson(string json)
        {
            Require(json != null && json.Length <= 4 * 1024 * 1024, "FLOW_PREDICATE_JSON_LIMIT", "JSON is missing or exceeds the size limit.");
            FlowCanonicalJson.RequireUnicodeText(json);
            Require(Encoding.UTF8.GetByteCount(json) <= 4 * 1024 * 1024, "FLOW_PREDICATE_JSON_LIMIT", "JSON exceeds the UTF-8 size limit.");
            int depth = 0, values = 1; bool quoted = false, escaped = false;
            foreach (char value in json)
            {
                if (quoted)
                {
                    if (escaped) { escaped = false; continue; }
                    if (value == '\\') { escaped = true; continue; }
                    if (value == '"') quoted = false;
                    continue;
                }
                if (value == '"') quoted = true;
                else if (value == '{' || value == '[')
                { depth++; Require(depth <= 64, "FLOW_PREDICATE_JSON_LIMIT", "JSON nesting exceeds 64 levels."); }
                else if (value == '}' || value == ']') depth--;
                else if (value == ',' || value == ':')
                { values++; Require(values <= 100000, "FLOW_PREDICATE_JSON_LIMIT", "JSON exceeds the value limit."); }
            }
            var result = FlowJsonCodec.ParseArtifactJson(json);
            // Also validate decoded string values: escaped unpaired surrogates must not be hashed
            // through the UTF-8 replacement fallback or silently become different evidence.
            FlowCanonicalJson.Write(result);
            return result;
        }

        private sealed class Location
        {
            internal FlowNode Node;
            internal FlowCase Case;
            internal FlowBoundedLoop Loop;
        }
        private sealed class ResolvedOutput
        {
            internal FlowPredicateOutputQuery Query;
            internal FlowPredicateOutputOccurrence Occurrence;
            internal XElement Value;
            internal XElement Schema;
        }
        private sealed class Evaluation
        {
            internal readonly List<FlowPredicateOperandEvidence> Evidence = new();
            private readonly FlowPlan _plan;
            private readonly string _nodeId;
            private readonly FlowPredicateScope _scope;
            private readonly IFlowPredicateOutputResolver _resolver;
            private Dictionary<string, Location> _locations = new(StringComparer.Ordinal);
            private readonly FlowPredicateEvaluator _owner;
            private readonly Dictionary<string, ResolvedOutput> _outputs = new(StringComparer.Ordinal);
            private XElement _inputs, _parameters;
            private string _inputsHash;
            private Location _location;
            internal Evaluation(FlowPlan plan, string nodeId, FlowPredicateScope scope, IFlowPredicateOutputResolver resolver, FlowPredicateEvaluator owner)
            { _plan = plan; _nodeId = nodeId; _scope = scope; _resolver = resolver; _owner = owner; }

            internal bool Run() => Predicate(ReadJson(Prepare(false)), 0);
            internal (string Inputs, string Sources) RunBindings()
            {
                Prepare(true);
                var action = (FlowAction)_location.Node;
                var bindings = _owner.ReadPlanText(_plan, action.BindingsJson);
                Require(Type(bindings) == "object", "FLOW_BINDINGS_INVALID", "Frozen Action bindings must be an object.");
                var inputs = new XElement("root", new XAttribute("type", "object")); var sources = new XElement("root", new XAttribute("type", "object"));
                foreach (var binding in bindings.Elements())
                {
                    int firstEvidence = Evidence.Count;
                    var value = Operand(binding); // The exact same resolver used by predicates.
                    Require(Evidence.Count == firstEvidence + 1, "FLOW_BINDINGS_INVALID", "Each input requires one exact provenance operand.");
                    string name = FlowJsonSchema.Name(binding);
                    FlowJsonCodec.SetProperty(inputs, name, value);
                    FlowJsonCodec.SetProperty(sources, name, OperandEvidenceJson(Evidence[firstEvidence]));
                }
                var metadata = _owner.ReadPlanText(_plan, action.MetadataJson);
                if (Property(metadata, "supportsBoundInputs")?.Value == "true")
                {
                    var schema = Property(metadata, "inputSchema");
                    Require(schema != null, "FLOW_BINDINGS_INVALID", "Frozen input schema is missing.");
                    _owner.ReadPlanText(_plan, FlowCanonicalJson.Write(schema), true);
                    FlowJsonSchema.Validate(inputs, schema, action.StepId + ".input");
                }
                else Require(!bindings.HasElements, "FLOW_BINDINGS_INVALID", "Action has no bound-input capability.");
                return (FlowCanonicalJson.Write(inputs), FlowCanonicalJson.Write(sources));
            }
            private static XElement OperandEvidenceJson(FlowPredicateOperandEvidence evidence)
            {
                var value = new XElement("root", new XAttribute("type", "object"));
                void Add(XElement target, string name, string text) => FlowJsonCodec.SetProperty(target, name,
                    new XElement("root", new XAttribute("type", "string"), text ?? ""));
                Add(value, "kind", evidence.Kind); Add(value, "reference", evidence.Reference);
                Add(value, "jsonPointer", evidence.JsonPointer); Add(value, "occurrenceId", evidence.OccurrenceId);
                Add(value, "valueJson", evidence.ValueJson); Add(value, "sourceSha256", evidence.SourceSha256);
                var scope = new XElement("root", new XAttribute("type", "object"));
                Add(scope, "runId", evidence.Scope.RunId); Add(scope, "selectionId", evidence.Scope.SelectionId);
                Add(scope, "caseId", evidence.Scope.CaseId); Add(scope, "caseActivationId", evidence.Scope.CaseActivationId);
                Add(scope, "loopDefinitionId", evidence.Scope.LoopDefinitionId); Add(scope, "loopActivationId", evidence.Scope.LoopActivationId);
                FlowJsonCodec.SetProperty(scope, "iteration", new XElement("root", new XAttribute("type", "number"),
                    evidence.Scope.Iteration.ToString(CultureInfo.InvariantCulture)));
                FlowJsonCodec.SetProperty(value, "scope", scope);
                return value;
            }
            private string Prepare(bool actionBindings)
            {
                Require(_plan != null && _plan.Suite != null && _plan.Cases != null && IsHash(_plan.PlanHash),
                    "FLOW_PREDICATE_PLAN", "A compiled, identified plan is required.");
                Require(!string.IsNullOrWhiteSpace(_nodeId), "FLOW_PREDICATE_NODE", "A predicate node ID is required.");
                Index();
                Require(_locations.TryGetValue(_nodeId, out _location), "FLOW_PREDICATE_NODE", "Predicate node does not exist in the compiled plan.");
                string predicate = _location.Node is FlowIf branch ? branch.PredicateJson
                    : _location.Node is FlowBoundedLoop loop ? loop.PredicateJson : null;
                Require(actionBindings ? _location.Node is FlowAction : predicate != null,
                    "FLOW_PREDICATE_NODE", actionBindings ? "Selected node is not an Action." : "Selected node is not an If or BoundedLoop.");
                Require(_scope != null && !string.IsNullOrWhiteSpace(_scope.RunId)
                    && !string.IsNullOrWhiteSpace(_scope.SelectionId) && !string.IsNullOrWhiteSpace(_scope.CaseActivationId)
                    && _scope.CaseId == _location.Case.CaseId,
                    "FLOW_PREDICATE_SCOPE", "Run, selection and Case activation must identify the containing Case.");
                if (_location.Loop == null)
                    Require(_scope.LoopDefinitionId == "" && _scope.LoopActivationId == "" && _scope.Iteration == -1,
                        "FLOW_PREDICATE_SCOPE", "A Case predicate cannot carry loop coordinates.");
                else
                    Require(_scope.LoopDefinitionId == _location.Loop.NodeId && !string.IsNullOrWhiteSpace(_scope.LoopActivationId)
                        && FlowLoopSemantics.AllowsIteration(_location.Loop, _scope.Iteration, _location.Node.NodeId, !actionBindings),
                        "FLOW_PREDICATE_SCOPE", "Loop predicate requires its precise activation and zero-based iteration.");
                var rows = _plan.Suite.Selection.Where(row => row.SelectionId == _scope.SelectionId).ToArray();
                Require(rows.Length == 1 && rows[0].CaseId == _scope.CaseId,
                    "FLOW_PREDICATE_SELECTION", "Selection must identify this compiled Case exactly once.");
                _inputs = _owner.ReadPlanText(_plan, rows[0].InputsJson);
                _parameters = _owner.ReadPlanText(_plan, _location.Case.ParametersSchemaJson, true);
                FlowJsonSchema.Validate(_inputs, _parameters);
                _inputsHash = FlowCanonicalJson.Hash(rows[0].InputsJson);
                return predicate;
            }
            private void Index()
            {
                if (ReferenceEquals(_owner._indexedPlan, _plan) && _owner._planLocations != null)
                { _locations = _owner._planLocations; return; }
                var pending = new Stack<(FlowNode Node, FlowCase Case, FlowBoundedLoop Loop, int Depth)>();
                foreach (var definition in _plan.Cases)
                {
                    Require(definition != null, "FLOW_PREDICATE_PLAN", "Plan contains a missing Case.");
                    pending.Push((definition.Normal, definition, null, 0));
                    pending.Push((definition.Finally, definition, null, 0));
                }
                while (pending.Count > 0)
                {
                    var item = pending.Pop();
                    Require(item.Node != null && item.Depth <= 64 && _locations.Count < 10000,
                        "FLOW_PREDICATE_PLAN", "Plan AST is missing or exceeds structural limits.");
                    Require(!string.IsNullOrWhiteSpace(item.Node.NodeId) && !_locations.ContainsKey(item.Node.NodeId),
                        "FLOW_PREDICATE_PLAN", "Compiled AST node IDs must be unique.");
                    var ownerLoop = item.Node is FlowBoundedLoop ownLoop ? ownLoop : item.Loop;
                    _locations.Add(item.Node.NodeId, new Location { Node = item.Node, Case = item.Case, Loop = ownerLoop });
                    switch (item.Node)
                    {
                        case FlowSequence sequence:
                            foreach (var child in sequence.Children) pending.Push((child, item.Case, ownerLoop, item.Depth + 1));
                            break;
                        case FlowIf branch:
                            pending.Push((branch.Then, item.Case, ownerLoop, item.Depth + 1));
                            if (branch.Else != null) pending.Push((branch.Else, item.Case, ownerLoop, item.Depth + 1));
                            break;
                        case FlowBoundedLoop loop:
                            if (loop.Probe != null) pending.Push((loop.Probe, item.Case, loop, item.Depth + 1));
                            pending.Push((loop.Body, item.Case, loop, item.Depth + 1));
                            break;
                        case FlowAction _: break;
                        default: throw new PredicateFailure("FLOW_PREDICATE_PLAN", "Compiled AST contains an unsupported node.");
                    }
                }
                if (ReferenceEquals(_owner._indexedPlan, _plan)) _owner._planLocations = _locations;
            }
            private bool Predicate(XElement predicate, int depth)
            {
                Require(depth <= 64, "FLOW_PREDICATE_JSON_LIMIT", "Predicate nesting exceeds its bound.");
                string op = Text(Property(predicate, "op"));
                if (op == "and" || op == "or")
                {
                    Fields(predicate, "op", "args"); var args = Property(predicate, "args");
                    Require(Type(args) == "array" && args.Elements().Count() >= 2 && args.Elements().Count() <= 64,
                        "FLOW_PREDICATE_SHAPE", "and/or require two to 64 predicate arguments.");
                    bool result = op == "and";
                    foreach (var arg in args.Elements())
                    {
                        bool value = Predicate(arg, depth + 1);
                        // Deliberately inspect every argument; false/true cannot hide unknown evidence.
                        result = op == "and" ? result & value : result | value;
                    }
                    return result;
                }
                if (op == "not") { Fields(predicate, "op", "arg"); return !Predicate(Property(predicate, "arg"), depth + 1); }
                Fields(predicate, "op", "left", "right");
                Require(new[] { "eq", "ne", "lt", "le", "gt", "ge" }.Contains(op), "FLOW_PREDICATE_OPERATOR", "Unknown predicate operator.");
                var left = Operand(Property(predicate, "left")); var right = Operand(Property(predicate, "right"));
                Require(Type(left) == Type(right) && new[] { "string", "boolean", "number", "null" }.Contains(Type(left)),
                    "FLOW_PREDICATE_TYPE", "Predicates require compatible scalar types.");
                int comparison;
                if (Type(left) == "number") comparison = ExactNumber.Compare(left.Value, right.Value);
                else
                {
                    Require(op == "eq" || op == "ne", "FLOW_PREDICATE_TYPE", "Ordered comparisons require numeric operands.");
                    comparison = string.CompareOrdinal(left.Value, right.Value);
                }
                return op switch { "eq" => comparison == 0, "ne" => comparison != 0, "lt" => comparison < 0,
                    "le" => comparison <= 0, "gt" => comparison > 0, "ge" => comparison >= 0, _ => false };
            }
            private XElement Operand(XElement operand)
            {
                var value = OperandValue(operand);
                foreach (var schema in Property(operand, "constraints")?.Elements() ?? Enumerable.Empty<XElement>())
                    FlowJsonSchema.Validate(value, schema, "StepGroup parameter");
                return value;
            }
            private XElement OperandValue(XElement operand)
            {
                Fields(operand, "literal", "input", "output", "constraints");
                Require(operand.Elements().Count(item => FlowJsonSchema.Name(item) != "constraints") == 1,
                    "FLOW_PREDICATE_SHAPE", "An operand needs exactly one source.");
                var literal = Property(operand, "literal");
                if (literal != null)
                {
                    string json = FlowCanonicalJson.Write(literal);
                    Evidence.Add(new FlowPredicateOperandEvidence("literal", "", _scope, "", "", json, FlowCanonicalJson.Hash(json)));
                    return literal;
                }
                var input = Property(operand, "input");
                if (input != null)
                {
                    Fields(input, "name"); string name = Text(Property(input, "name"));
                    var schema = Property(Property(_parameters, "properties"), name); var value = Property(_inputs, name);
                    Require(schema != null && value != null, "FLOW_PREDICATE_INPUT", "Frozen selected input is missing or undeclared.");
                    FlowJsonSchema.Validate(value, schema);
                    Evidence.Add(new FlowPredicateOperandEvidence("input", name, CaseScope(_scope), "", "", FlowCanonicalJson.Write(value), _inputsHash));
                    return value;
                }
                return Output(Property(operand, "output"));
            }
            private XElement Output(XElement output)
            {
                Fields(output, "nodeId", "scope", "path");
                string producerId = Text(Property(output, "nodeId")), scopeKind = Text(Property(output, "scope")), pointer = Text(Property(output, "path"));
                Require(_locations.TryGetValue(producerId, out var producer) && producer.Node is FlowAction
                    && producer.Case == _location.Case, "FLOW_PREDICATE_PRODUCER", "Output producer must be an action in the containing Case.");
                Require(scopeKind == "currentCase" && producer.Loop == null
                    || scopeKind == "currentIteration" && _location.Loop != null && producer.Loop == _location.Loop,
                    "FLOW_PREDICATE_OUTPUT_SCOPE", "Output producer does not belong to the requested Case/iteration scope.");
                var expectedScope = scopeKind == "currentCase" ? CaseScope(_scope) : _scope;
                if (!_outputs.TryGetValue(producerId, out var resolved))
                {
                    var action = (FlowAction)producer.Node;
                    Require(!string.IsNullOrWhiteSpace(action.TypeIdentity) && !string.IsNullOrWhiteSpace(action.ImplementationRevision),
                        "FLOW_PREDICATE_PRODUCER", "Output producer is missing its original implementation identity.");
                    var query = new FlowPredicateOutputQuery(_plan.PlanHash, expectedScope, producerId, action.TypeIdentity, action.ImplementationRevision);
                    Require(_resolver != null, "FLOW_PREDICATE_OUTPUT_MISSING", "No persisted output resolver is available.");
                    FlowPredicateOutputLookup lookup;
                    try { lookup = _resolver.Resolve(query); }
                    catch (Exception ex) { throw new PredicateFailure("FLOW_PREDICATE_RESOLVER_EXCEPTION", "Persisted output lookup failed; inspect the original exception.", ex); }
                    Require(lookup != null, "FLOW_PREDICATE_OUTPUT_MISSING", "Persisted output lookup is missing.");
                    Require(lookup.Status == FlowPredicateOutputStatus.Available,
                        "FLOW_PREDICATE_OUTPUT_" + lookup.Status.ToString().ToUpperInvariant(), "Persisted producer output is unavailable: " + lookup.Status + ".");
                    var occurrence = lookup.Occurrence;
                    Require(occurrence != null && occurrence.PlanHash == query.PlanHash && SameScope(occurrence.Scope, query.Scope)
                        && occurrence.ProducerNodeId == query.ProducerNodeId && occurrence.TypeIdentity == query.TypeIdentity
                        && occurrence.ImplementationRevision == query.ImplementationRevision && !string.IsNullOrWhiteSpace(occurrence.OccurrenceId),
                        "FLOW_PREDICATE_OUTPUT_IDENTITY", "Persisted producer occurrence does not match the exact query identity.");
                    Require(occurrence.Outcome == FlowPredicateProducerOutcome.Succeeded || occurrence.Outcome == FlowPredicateProducerOutcome.SucceededWithWarnings,
                        "FLOW_PREDICATE_OUTPUT_FAILED", "Producer did not succeed.");
                    Require(occurrence.OutputsCommitted, "FLOW_PREDICATE_OUTPUT_UNCOMMITTED", "Producer outputs were not committed.");
                    Require(occurrence.CleanupVerified, "FLOW_PREDICATE_OUTPUT_UNVERIFIED", "Producer cleanup has not been verified.");
                    var outputs = ReadJson(occurrence.OutputsJson);
                    Require(string.IsNullOrEmpty(occurrence.OutputsSha256) || IsHash(occurrence.OutputsSha256) && FlowCanonicalJson.Hash(occurrence.OutputsJson) == occurrence.OutputsSha256,
                        "FLOW_PREDICATE_OUTPUT_HASH", "Persisted output bytes do not match their exact UTF-8 SHA256.");
                    var metadata = _owner.ReadPlanText(_plan, action.MetadataJson);
                    Require(Type(Property(metadata, "declared")) == "boolean" && Property(metadata, "declared").Value == "true",
                        "FLOW_PREDICATE_OUTPUT_SCHEMA", "Producer has no declared output contract.");
                    var schema = Property(metadata, "outputSchema");
                    Require(schema != null, "FLOW_PREDICATE_OUTPUT_SCHEMA", "Producer output schema is missing.");
                    _owner.ReadPlanText(_plan, FlowCanonicalJson.Write(schema), true);
                    FlowJsonSchema.Validate(outputs, schema);
                    resolved = new ResolvedOutput { Query = query, Occurrence = occurrence, Value = outputs, Schema = schema };
                    _outputs.Add(producerId, resolved);
                }
                Require(pointer.StartsWith("/", StringComparison.Ordinal), "FLOW_PREDICATE_OUTPUT_PATH", "Output path must be a property JSON pointer.");
                var currentValue = resolved.Value; var currentSchema = resolved.Schema;
                foreach (string encoded in pointer.Substring(1).Split('/'))
                {
                    Require(!encoded.Replace("~0", "").Replace("~1", "").Contains("~"), "FLOW_PREDICATE_OUTPUT_PATH", "Invalid JSON pointer escape.");
                    string field = encoded.Replace("~1", "/").Replace("~0", "~");
                    Require(Type(currentValue) == "object",
                        "FLOW_PREDICATE_OUTPUT_PATH", "JSON pointers traverse declared object properties only.");
                    currentValue = Property(currentValue, field); currentSchema = Property(Property(currentSchema, "properties"), field);
                    Require(currentValue != null && currentSchema != null, "FLOW_PREDICATE_OUTPUT_PATH", "Output property is missing or undeclared.");
                }
                FlowJsonSchema.Validate(currentValue, currentSchema);
                Evidence.Add(new FlowPredicateOperandEvidence("output", producerId, resolved.Query.Scope, pointer,
                    resolved.Occurrence.OccurrenceId, FlowCanonicalJson.Write(currentValue), resolved.Occurrence.OutputsSha256));
                return currentValue;
            }
        }
        private static bool IsHash(string hash) => hash != null && hash.Length == 64
            && hash.All(value => value >= '0' && value <= '9' || value >= 'a' && value <= 'f');

        // Compare decimal JSON values exactly, without binary64 conversion, exponent expansion,
        // or allocation proportional to an exponent's numeric value.
        /// <summary>Shared exact decimal JSON ordering for predicates and typed output assertions.</summary>
        public static int CompareNumbers(string leftJson, string rightJson)
        {
            FlowJsonCodec.ValidateArtifactJson(leftJson); FlowJsonCodec.ValidateArtifactJson(rightJson);
            var left = FlowJsonCodec.ParseJson(leftJson); var right = FlowJsonCodec.ParseJson(rightJson);
            FlowJsonCodec.RequireType(left, "number"); FlowJsonCodec.RequireType(right, "number");
            return ExactNumber.Compare(left.Value, right.Value);
        }
        private sealed class ExactNumber
        {
            private int _sign;
            private string _digits;
            private BigInteger _power;
            private ExactNumber(string value)
            {
                int exponentIndex = value.IndexOfAny(new[] { 'e', 'E' });
                _power = exponentIndex < 0 ? BigInteger.Zero : BigInteger.Parse(value.Substring(exponentIndex + 1), CultureInfo.InvariantCulture);
                string mantissa = exponentIndex < 0 ? value : value.Substring(0, exponentIndex);
                _sign = mantissa[0] == '-' ? -1 : 1;
                if (_sign == -1) mantissa = mantissa.Substring(1);
                int dot = mantissa.IndexOf('.');
                if (dot >= 0) { _power -= mantissa.Length - dot - 1; mantissa = mantissa.Remove(dot, 1); }
                mantissa = mantissa.TrimStart('0');
                if (mantissa.Length == 0) { _sign = 0; _digits = "0"; _power = BigInteger.Zero; return; }
                _digits = mantissa.TrimEnd('0'); _power += mantissa.Length - _digits.Length;
            }
            internal static int Compare(string left, string right)
            {
                var a = new ExactNumber(left); var b = new ExactNumber(right);
                if (a._sign != b._sign) return a._sign.CompareTo(b._sign);
                if (a._sign == 0) return 0;
                int magnitude = (a._power + a._digits.Length).CompareTo(b._power + b._digits.Length);
                if (magnitude == 0)
                    for (int i = 0; i < Math.Max(a._digits.Length, b._digits.Length); i++)
                    {
                        char x = i < a._digits.Length ? a._digits[i] : '0', y = i < b._digits.Length ? b._digits[i] : '0';
                        if (x != y) { magnitude = x.CompareTo(y); break; }
                    }
                return a._sign * magnitude;
            }
        }
    }
}
