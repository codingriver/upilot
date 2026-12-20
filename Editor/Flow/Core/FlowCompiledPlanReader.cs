using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Decode a frozen v2 definition. No discovery, business validation, admission, restoration or execution.</summary>
    public sealed class FlowCompiledPlanReader
    {
        public const int MaxCompiledBytes = 8 * 1024 * 1024;
        private static readonly UTF8Encoding Utf8 = new(false, true);

        public FlowCompileResult Read(string canonicalJson, string hashFormat, string expectedSha256,
            string sourceJson = "{}", string sourceMapJson = "{}")
        {
            try
            {
                // The string overload hashes the exact supplied Unicode text, never a normalized projection.
                FlowCanonicalJson.RequireUnicodeText(canonicalJson);
                Require(Utf8.GetByteCount(canonicalJson) <= MaxCompiledBytes, "FLOW_COMPILED_LIMIT", "$", "Compiled UTF-8 exceeds 8 MiB.");
                return ReadVerifiedBytes(Utf8.GetBytes(canonicalJson), hashFormat, expectedSha256, sourceJson, sourceMapJson);
            }
            catch (Exception exception) when (DecodeException(exception)) { return Rejected(exception); }
        }

        public FlowCompileResult Decode(byte[] canonicalUtf8, string hashFormat, string expectedSha256,
            string sourceJson = "{}", string sourceMapJson = "{}")
        {
            try
            {
                Require(canonicalUtf8 != null && canonicalUtf8.Length <= MaxCompiledBytes,
                    "FLOW_COMPILED_LIMIT", "$", "Compiled UTF-8 is missing or exceeds 8 MiB.");
                // One local byte snapshot supplies both hash and parser input.
                return ReadVerifiedBytes((byte[])canonicalUtf8.Clone(), hashFormat, expectedSha256, sourceJson, sourceMapJson);
            }
            catch (Exception exception) when (DecodeException(exception)) { return Rejected(exception); }
        }

        internal FlowCompileResult ReadTrusted(FlowAcceptedPlanCheckpoint plan)
        {
            try { return ReadVerifiedBytes(Utf8.GetBytes(plan.canonicalJson), plan.hashFormat, plan.sha256, plan.sourceJson, plan.sourceMapJson, false); }
            catch (Exception exception) when (DecodeException(exception)) { return Rejected(exception); }
        }

        private static FlowCompileResult ReadVerifiedBytes(byte[] bytes, string hashFormat, string expectedSha256,
            string sourceJson, string sourceMapJson, bool verify = true)
        {
            string original = Utf8.GetString(bytes); // Reject invalid sequences instead of replacement decoding.
            FlowCanonicalJson.RequireUnicodeText(original);
            Require(hashFormat == FlowCanonicalJson.Format, "FLOW_HASH_FORMAT_UNSUPPORTED", "hashFormat", "Expected upilot-flow-plan-json/1.");
            Require(expectedSha256 != null && expectedSha256.Length == 64
                && expectedSha256.All(value => value >= '0' && value <= '9' || value >= 'a' && value <= 'f'),
                "FLOW_HASH_INVALID", "expectedSha256", "Expected lowercase SHA256.");
            string digest = expectedSha256;
            if (verify) using (var sha = SHA256.Create())
                digest = string.Concat(sha.ComputeHash(bytes).Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
            Require(!verify || string.Equals(digest, expectedSha256, StringComparison.Ordinal), "FLOW_HASH_MISMATCH", "expectedSha256", "Original compiled bytes do not match their hash.");
            // A linear preparse guard runs before the shared XML-backed parser allocates a tree.
            FlowPlanCompiler.CheckSnapshotInput(original, MaxCompiledBytes);
            FlowJsonCodec.ValidateArtifactJson(original);
            var root = FlowJsonCodec.ParseJson(original);
            Require(string.Equals(FlowCanonicalJson.Write(root), original, StringComparison.Ordinal),
                "FLOW_NONCANONICAL", "$", "Compiled bytes must already be canonical JSON/1.");
            ExactWithOptional(root, "$", new[] { "format", "schemaVersion", "name", "requirements", "caseDefinitions", "selection", "budget", "controlPolicy" }, "subtitle", "continueOnCaseFailure", "fixtureGroups", "executionPolicy", "consolePolicyVersion", "skipIntermediateFinally");
            var consoleVersion = Property(root, "consolePolicyVersion");
            if (consoleVersion != null)
            {
                Integer(consoleVersion, "consolePolicyVersion", 2, 2);
                consoleVersion.Remove(); // Compiled semantics, not a user setting. Omission identifies legacy snapshots.
            }
            Require(Text(Property(root, "format"), "format") == "upilot.flow.compiled", "FLOW_FORMAT_UNSUPPORTED", "format", "Expected upilot.flow.compiled.");
            Require(Integer(Property(root, "schemaVersion"), "schemaVersion", 2, 2) == 2, "FLOW_SCHEMA_UNSUPPORTED", "schemaVersion", "Only v2 compiled definitions are supported.");
            Text(Property(root, "name"), "name");
            var budget = Property(root, "budget");
            var fixtureGroups = Property(root, "fixtureGroups");
            if (fixtureGroups == null) ExactWithOptional(budget, "budget", new[] { "totalMs", "worstCaseMs", "policy", "caseEvidenceMs", "caseDispatchMs", "suiteReportMs" }, "reportTimeoutMs", "runtimeTimeouts", "selectionFinallyBudgetVersion");
            else
            {
                ExactWithOptional(budget, "budget", new[] { "totalMs", "worstCaseMs", "policy", "caseEvidenceMs", "caseDispatchMs", "suiteReportMs", "fixtureAcquireMs", "fixtureReleaseMs" }, "reportTimeoutMs", "runtimeTimeouts", "selectionFinallyBudgetVersion");
                Integer(Property(budget, "fixtureAcquireMs"), "budget.fixtureAcquireMs", 1, long.MaxValue);
                Integer(Property(budget, "fixtureReleaseMs"), "budget.fixtureReleaseMs", 1, long.MaxValue);
                foreach (var group in Items(fixtureGroups, "fixtureGroups", 1, 4096))
                {
                    ExactWithOptional(group, "fixtureGroups", new[] { "contractVersion", "groupId", "selectionIds", "selectionStartOrdinal", "selectionEndOrdinalExclusive", "host", "uiSession", "sharedStateSchema", "sharedStateDefaults", "budget" }, "lifecyclePolicy");
                    Integer(Property(group, "selectionStartOrdinal"), "fixtureGroups.selectionStartOrdinal", 0, 4095);
                    Integer(Property(group, "selectionEndOrdinalExclusive"), "fixtureGroups.selectionEndOrdinalExclusive", 1, 4096);
                    Property(group, "selectionStartOrdinal").Remove(); Property(group, "selectionEndOrdinalExclusive").Remove();
                }
            }
            foreach (string name in new[] { "totalMs", "worstCaseMs", "caseEvidenceMs", "caseDispatchMs", "suiteReportMs" })
                Integer(Property(budget, name), "budget." + name, 1, long.MaxValue);
            Text(Property(budget, "policy"), "budget.policy");
            var policy = Property(root, "controlPolicy");
            Exact(policy, "controlPolicy", "maxTransitionsPerTick", "worstCaseTransitions", "loopLimitOutcome", "unknownPredicateOutcome");
            Integer(Property(policy, "maxTransitionsPerTick"), "controlPolicy.maxTransitionsPerTick", 1, long.MaxValue);
            Integer(Property(policy, "worstCaseTransitions"), "controlPolicy.worstCaseTransitions", 1, long.MaxValue);
            Text(Property(policy, "loopLimitOutcome"), "controlPolicy.loopLimitOutcome");
            Text(Property(policy, "unknownPredicateOutcome"), "controlPolicy.unknownPredicateOutcome");
            var descriptors = new Dictionary<string, FrozenDescriptor>(StringComparer.Ordinal);
            foreach (var definition in Items(Property(root, "caseDefinitions"), "caseDefinitions", 1, 1024))
            {
                ExactWithOptional(definition, "caseDefinitions", new[] { "caseId", "parametersSchema", "parameterDefaults", "normal", "finally", "worstCaseMs" }, "subtitle", "logPolicy", "expectedErrorCodes", "expectedResult", "caseTimeoutMs", "finallyTimeoutMs");
                Text(Property(definition, "caseId"), "caseId");
                Integer(Property(definition, "worstCaseMs"), "caseDefinitions.worstCaseMs", 1, long.MaxValue);
                ReconstructNode(Property(definition, "normal"), descriptors, 0);
                ReconstructNode(Property(definition, "finally"), descriptors, 0);
                Property(definition, "worstCaseMs").Remove();
            }
            foreach (var row in Items(Property(root, "selection"), "selection", 1, 4096))
            {
                ExactWithOptional(row, "selection", new[] { "selectionId", "caseId", "inputs", "worstCaseMs" }, "subtitle");
                Text(Property(row, "selectionId"), "selection.selectionId"); Text(Property(row, "caseId"), "selection.caseId");
                Integer(Property(row, "worstCaseMs"), "selection.worstCaseMs", 1, long.MaxValue);
                Property(row, "worstCaseMs").Remove();
            }
            if (Property(root, "skipIntermediateFinally") is XElement finallyPolicy)
            {
                var suite = FlowJsonCodec.ParseJson("{}");
                FlowJsonCodec.SetProperty(suite, "items", new XElement(Property(root, "selection")));
                FlowJsonCodec.SetProperty(suite, "skipIntermediateFinally", new XElement(finallyPolicy));
                Property(root, "selection").Remove();
                finallyPolicy.Remove();
                FlowJsonCodec.SetProperty(root, "suite", suite);
            }
            Property(root, "format").Value = "upilot.flow";
            if (Property(budget, "selectionFinallyBudgetVersion") is XElement selectionVersion)
                Integer(selectionVersion, "budget.selectionFinallyBudgetVersion", 1, 1);
            foreach (var field in budget.Elements().Where(field => FlowJsonSchema.Name(field) != "totalMs" && FlowJsonSchema.Name(field) != "reportTimeoutMs" && FlowJsonSchema.Name(field) != "runtimeTimeouts" && FlowJsonSchema.Name(field) != "selectionFinallyBudgetVersion").ToArray()) field.Remove();
            Property(root, "controlPolicy").Remove();
            // Provenance is bounded and strict, then validated by the existing compiler's source/map rules.
            AddProvenance(root, "source", sourceJson); AddProvenance(root, "sourceMap", sourceMapJson);
            var compiler = new FlowPlanCompiler(new FrozenRegistry(descriptors), new NoBusinessValidationHost());
            var result = compiler.CompileSnapshot(new FlowPlanRequest(FlowCanonicalJson.Write(root)), consoleVersion == null);
            if (!result.Ok) return result;
            Require(string.Equals(result.Plan.CanonicalJson, original, StringComparison.Ordinal),
                "FLOW_COMPILED_SEMANTICS_MISMATCH", "$", "Compiled budgets, policy, metadata or static definition differ from the compiler projection.");
            Require(!verify || result.Plan.PlanHash == digest, "FLOW_HASH_MISMATCH", "expectedSha256", "Compiler projection hash differs from original bytes.");
            return result;
        }

        private static void AddProvenance(XElement root, string name, string json)
        {
            FlowPlanCompiler.CheckSnapshotInput(json, 4 * 1024 * 1024);
            FlowCanonicalJson.RequireUnicodeText(json); FlowJsonCodec.ValidateArtifactJson(json);
            FlowJsonCodec.SetProperty(root, name, FlowJsonCodec.ParseJson(json));
        }

        private static void ReconstructNode(XElement node, Dictionary<string, FrozenDescriptor> registry, int depth)
        {
            Require(depth <= 64, "FLOW_NODE_LIMIT", "node", "Control-tree depth exceeds 64.");
            string kind = Text(Property(node, "kind"), "node.kind");
            Text(Property(node, "nodeId"), "node.nodeId");
            Integer(Property(node, "worstCaseMs"), "node.worstCaseMs", 0, long.MaxValue);
            switch (kind)
            {
                case "Sequence":
                    ExactWithOptional(node, "node", new[] { "kind", "nodeId", "worstCaseMs", "children" }, "prepareTimeoutMs");
                    foreach (var child in Items(Property(node, "children"), "children", 0, 10000)) ReconstructNode(child, registry, depth + 1);
                    break;
                case "If":
                    Exact(node, "node", "kind", "nodeId", "worstCaseMs", "predicate", "then", "else");
                    ReconstructNode(Property(node, "then"), registry, depth + 1);
                    if (Type(Property(node, "else")) == "null") Property(node, "else").Remove();
                    else ReconstructNode(Property(node, "else"), registry, depth + 1);
                    break;
                case "BoundedLoop":
                    ExactWithOptional(node, "node", new[] { "kind", "nodeId", "worstCaseMs", "maxIterations", "probe", "predicate", "body" }, "timeoutMs", "finalProbeOnLimit");
                    if (Type(Property(node, "probe")) == "null") Property(node, "probe").Remove();
                    else ReconstructNode(Property(node, "probe"), registry, depth + 1);
                    ReconstructNode(Property(node, "body"), registry, depth + 1);
                    break;
                case "Action":
                    ExactWithOptional(node, "node", new[] { "kind", "nodeId", "worstCaseMs", "stepId", "typeIdentity", "implementationRevision", "arguments", "metadata", "bindings",
                        "timeoutMs", "cleanupTimeoutMs", "pollIntervalMs", "allowSkipped" }, "gizmos", "phaseProtocolVersion", "prepare", "onMatchStartAt", "subtitle", "fastcapturetarget");
                    string id = Text(Property(node, "stepId"), "node.stepId");
                    var frozen = ReadDescriptor(node, id);
                    frozen.Value.supportsPrepare = Property(node, "prepare") != null;
                    if (registry.TryGetValue(id, out var prior))
                        Require(prior.IdentityJson == frozen.IdentityJson, "FLOW_STEP_SNAPSHOT_CONFLICT", "node.stepId", "A Step ID has conflicting static metadata or implementation identity.");
                    else registry.Add(id, frozen);
                    registry[id].Value.supportsPrepare |= frozen.Value.supportsPrepare;
                    Property(node, "typeIdentity").Remove(); Property(node, "implementationRevision").Remove(); Property(node, "metadata").Remove(); Property(node, "phaseProtocolVersion")?.Remove();
                    Property(node, "subtitle")?.Remove();
                    break;
                default: throw new ReaderFailure("FLOW_NODE_KIND_UNSUPPORTED", "node.kind", "Unknown compiled node kind.");
            }
            Property(node, "worstCaseMs").Remove();
        }

        /// <summary>Read the accepted compiled metadata object into a detached runtime DTO. No legacy codec or factory.</summary>
        public static FlowStepMetadata ReadActionMetadata(FlowAction action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            FlowPlanCompiler.CheckSnapshotInput(action.MetadataJson, MaxCompiledBytes);
            FlowCanonicalJson.RequireUnicodeText(action.MetadataJson);
            FlowJsonCodec.ValidateArtifactJson(action.MetadataJson);
            var node = new XElement("root", new XAttribute("type", "object"));
            void Add(string name, string text) => FlowJsonCodec.SetProperty(node, name,
                new XElement("root", new XAttribute("type", "string"), text ?? ""));
            Add("typeIdentity", action.TypeIdentity); Add("implementationRevision", action.ImplementationRevision);
            FlowJsonCodec.SetProperty(node, "metadata", FlowJsonCodec.ParseJson(action.MetadataJson));
            return ReadDescriptor(node, action.StepId).Value.metadata?.Copy();
        }

        /// <summary>Read one detached ordered Case policy with the original compiler parser. nodeIds remain definition selectors.</summary>
        public static FlowLogRule[] ReadCaseLogPolicy(FlowCase acceptedCase) => FlowPlanCompiler.ReadAcceptedCaseLogPolicy(acceptedCase);

        /// <summary>Compare current registration metadata under the same schema/array normalization frozen by compilation.</summary>
        public static bool MatchesActionMetadata(FlowAction action, FlowStepMetadata currentMetadata)
        {
            var accepted = ReadActionMetadata(action);
            if (accepted == null || currentMetadata == null) return accepted == null && currentMetadata == null;
            string NormalizeSchema(string json)
            {
                FlowPlanCompiler.CheckSnapshotInput(json, MaxCompiledBytes);
                FlowCanonicalJson.RequireUnicodeText(json); FlowJsonCodec.ValidateArtifactJson(json);
                return FlowCanonicalJson.Write(FlowJsonSchema.Parse(json));
            }
            bool ArrayEqual(string[] first, string[] second) => (first ?? Array.Empty<string>()).OrderBy(value => value, StringComparer.Ordinal)
                .SequenceEqual((second ?? Array.Empty<string>()).OrderBy(value => value, StringComparer.Ordinal), StringComparer.Ordinal);
            return accepted.version == currentMetadata.version && accepted.argumentEncoding == currentMetadata.argumentEncoding
                && (accepted.defaultStringLength == 0 || accepted.defaultStringLength == currentMetadata.defaultStringLength
                    && accepted.defaultArrayItems == currentMetadata.defaultArrayItems)
                && accepted.argumentSchema == NormalizeSchema(currentMetadata.argumentSchema)
                && accepted.inputSchema == NormalizeSchema(currentMetadata.inputSchema)
                && accepted.outputSchema == NormalizeSchema(currentMetadata.outputSchema)
                && accepted.supportsBoundInputs == currentMetadata.supportsBoundInputs && accepted.readOnly == currentMetadata.readOnly
                && accepted.completionKind == currentMetadata.completionKind && accepted.recoverySupport == currentMetadata.recoverySupport
                && ArrayEqual(accepted.allowedModes, currentMetadata.allowedModes) && ArrayEqual(accepted.requirements, currentMetadata.requirements)
                && ArrayEqual(accepted.resourceClaims, currentMetadata.resourceClaims);
        }

        private static FrozenDescriptor ReadDescriptor(XElement node, string id)
        {
            string typeIdentity = Text(Property(node, "typeIdentity"), "node.typeIdentity");
            string revision = Text(Property(node, "implementationRevision"), "node.implementationRevision");
            string subtitle = Property(node, "subtitle") == null ? "" : Text(Property(node, "subtitle"), "node.subtitle");
            var metadata = Property(node, "metadata");
            ExactWithOptional(metadata, "metadata", new[] { "declared", "version", "argumentEncoding", "argumentSchema", "inputSchema", "outputSchema", "supportsBoundInputs", "readOnly",
                "requirements", "allowedModes", "resourceClaims", "completionKind", "recoverySupport" }, "fieldLimits");
            bool declared = Boolean(Property(metadata, "declared"), "metadata.declared");
            var value = new FlowStepMetadata {
                version = (int)Integer(Property(metadata, "version"), "metadata.version", 1, 1),
                argumentEncoding = Text(Property(metadata, "argumentEncoding"), "metadata.argumentEncoding"),
                argumentSchema = Schema(Property(metadata, "argumentSchema")), inputSchema = Schema(Property(metadata, "inputSchema")), outputSchema = Schema(Property(metadata, "outputSchema")),
                supportsBoundInputs = Boolean(Property(metadata, "supportsBoundInputs"), "metadata.supportsBoundInputs"),
                readOnly = Boolean(Property(metadata, "readOnly"), "metadata.readOnly"),
                requirements = Strings(Property(metadata, "requirements")), allowedModes = Strings(Property(metadata, "allowedModes")), resourceClaims = Strings(Property(metadata, "resourceClaims")),
                completionKind = Text(Property(metadata, "completionKind"), "metadata.completionKind", true),
                recoverySupport = Text(Property(metadata, "recoverySupport"), "metadata.recoverySupport", true),
            };
            if (Property(metadata, "fieldLimits") is XElement limits)
            {
                Exact(limits, "metadata.fieldLimits", "stringLength", "arrayItems");
                value.defaultStringLength = (int)Integer(Property(limits, "stringLength"), "fieldLimits.stringLength", 1, int.MaxValue);
                value.defaultArrayItems = (int)Integer(Property(limits, "arrayItems"), "fieldLimits.arrayItems", 1, int.MaxValue);
            }
            Require(value.argumentEncoding == "json", "FLOW_ARGUMENT_ENCODING", "metadata.argumentEncoding", "Unknown argument encoding.");
            int phaseProtocolVersion = Property(node, "phaseProtocolVersion") == null ? 0
                : (int)Integer(Property(node, "phaseProtocolVersion"), "node.phaseProtocolVersion", 0, 1);
            var identity = new XElement("root", new XAttribute("type", "object"));
            FlowJsonCodec.SetProperty(identity, "typeIdentity", Property(node, "typeIdentity"));
            FlowJsonCodec.SetProperty(identity, "implementationRevision", Property(node, "implementationRevision"));
            FlowJsonCodec.SetProperty(identity, "metadata", metadata);
            if (subtitle.Length > 0) FlowJsonCodec.SetProperty(identity, "subtitle", Property(node, "subtitle"));
            if (phaseProtocolVersion != 0) FlowJsonCodec.SetProperty(identity, "phaseProtocolVersion", Property(node, "phaseProtocolVersion"));
            return new FrozenDescriptor(new FlowStepDescriptor { stepId = id, subtitle = subtitle, typeIdentity = typeIdentity, implementationRevision = revision,
                hasMetadata = declared, metadata = declared ? value : null, timeoutSeconds = 1, pollIntervalSeconds = 0 }, FlowCanonicalJson.Write(identity), phaseProtocolVersion);
        }

        private static string Schema(XElement value)
        { string json = FlowCanonicalJson.Write(value); FlowJsonSchema.Parse(json); return json; }
        private static string[] Strings(XElement value) => Items(value, "metadata.array", 0, MaxCompiledBytes).Select(item => Text(item, "metadata.array", true)).ToArray();
        private static XElement Property(XElement value, string name) => FlowJsonSchema.Property(value, name);
        private static string Type(XElement value) => (string)value?.Attribute("type");
        private static string Text(XElement value, string path, bool empty = false)
        { Require(Type(value) == "string" && (empty || !string.IsNullOrWhiteSpace(value.Value)), "FLOW_STRING_REQUIRED", path, "Expected a string."); return value.Value; }
        private static bool Boolean(XElement value, string path)
        { Require(Type(value) == "boolean", "FLOW_BOOLEAN_REQUIRED", path, "Expected a boolean."); return value.Value == "true"; }
        private static long Integer(XElement value, string path, long minimum, long maximum)
        {
            Require(Type(value) == "number", "FLOW_INTEGER_REQUIRED", path, "Expected an integer.");
            Require(long.TryParse(FlowCanonicalJson.Write(value), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long result)
                && result >= minimum && result <= maximum, "FLOW_INTEGER_RANGE", path, "Integer is outside supported bounds.");
            return result;
        }
        private static XElement[] Items(XElement value, string path, int minimum, int maximum)
        {
            Require(Type(value) == "array", "FLOW_ARRAY_REQUIRED", path, "Expected an array."); var items = value.Elements().ToArray();
            Require(items.Length >= minimum && items.Length <= maximum, "FLOW_ARRAY_SIZE", path, "Array length is outside supported bounds."); return items;
        }
        private static void Exact(XElement value, string path, params string[] fields) => ExactWithOptional(value, path, fields);
        private static void ExactWithOptional(XElement value, string path, string[] required, params string[] optional)
        {
            Require(Type(value) == "object", "FLOW_OBJECT_REQUIRED", path, "Expected an object.");
            Require(value.Elements().All(field => required.Contains(FlowJsonSchema.Name(field), StringComparer.Ordinal)
                || optional.Contains(FlowJsonSchema.Name(field), StringComparer.Ordinal)), "FLOW_UNKNOWN_FIELD", path, "Unknown compiled field.");
            Require(required.All(name => Property(value, name) != null), "FLOW_FIELD_REQUIRED", path, "Missing compiled field.");
        }
        private static void Require(bool condition, string code, string path, string message)
        { if (!condition) throw new ReaderFailure(code, path, message); }
        private static bool DecodeException(Exception exception) => exception is ReaderFailure || exception is FormatException
            || exception is ArgumentException || exception is OverflowException || exception is System.Xml.XmlException
            || exception is System.Runtime.Serialization.SerializationException;
        private static FlowCompileResult Rejected(Exception exception) => new(null, new[] { exception is ReaderFailure failure
            ? new FlowCompileDiagnostic(failure.Code, failure.Path, failure.Message) : new FlowCompileDiagnostic("FLOW_COMPILED_INVALID", "$", exception.Message) }, exception);
        private sealed class ReaderFailure : FormatException
        {
            public string Code { get; } public string Path { get; }
            public ReaderFailure(string code, string path, string message) : base(message) { Code = code; Path = path; }
        }
        private sealed class FrozenDescriptor
        {
            public readonly FlowStepDescriptor Value; public readonly string IdentityJson;
            public readonly int PhaseProtocolVersion;
            public FrozenDescriptor(FlowStepDescriptor value, string identityJson, int phaseProtocolVersion)
            { Value = value.Copy(); IdentityJson = identityJson; PhaseProtocolVersion = phaseProtocolVersion; }
        }
        private sealed class FrozenRegistry : IFlowStepRegistry, IFlowStepPhaseRegistry
        {
            private readonly IReadOnlyDictionary<string, FrozenDescriptor> _descriptors;
            public FrozenRegistry(Dictionary<string, FrozenDescriptor> descriptors) => _descriptors = new Dictionary<string, FrozenDescriptor>(descriptors, StringComparer.Ordinal);
            public IReadOnlyList<FlowDiagnostic> Diagnostics => Array.Empty<FlowDiagnostic>();
            public FlowStepDescriptor[] Catalog() => _descriptors.Values.Select(value => value.Value.Copy()).ToArray();
            public bool TryGet(string id, out FlowStepDescriptor descriptor)
            { bool found = _descriptors.TryGetValue(id ?? "", out var value); descriptor = found ? value.Value.Copy() : null; return found; }
            public bool TryGetPhaseProtocolVersion(string stepId, out int phaseProtocolVersion)
            {
                bool found = _descriptors.TryGetValue(stepId ?? "", out var value);
                phaseProtocolVersion = found ? value.PhaseProtocolVersion : 0;
                return found;
            }
            public IFlowStep Create(string id) => throw new InvalidOperationException("Frozen plans cannot construct business Steps.");
            public FlowStepValidation ValidatePlan(FlowStepValidationRequest request, IFlowPlanValidationHost host)
                => throw new InvalidOperationException("Frozen plans cannot enter business validation.");
        }
        private sealed class NoBusinessValidationHost : IFlowPlanValidationHost
        {
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index, FlowStepDescriptor descriptor, Func<IFlowStep> createStep) => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception exception, string instanceId, int index) { }
        }
    }
}
