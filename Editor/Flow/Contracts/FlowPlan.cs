using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    public sealed class FlowPlanRequest
    {
        public string Json { get; }
        public FlowPlanRequest(string json) => Json = json ?? throw new ArgumentNullException(nameof(json));
    }

    public abstract class FlowNode
    {
        public string Kind { get; }
        public string NodeId { get; }
        public long WorstCaseMs { get; }
        protected FlowNode(string kind, string nodeId, long worstCaseMs)
        { Kind = kind; NodeId = nodeId; WorstCaseMs = worstCaseMs; }
    }

    public sealed class FlowActionGizmos
    {
        public bool Scene { get; }
        public bool Game { get; }
        public FlowActionGizmos(bool scene, bool game) { Scene = scene; Game = game; }
    }

    public sealed class FlowAction : FlowNode
    {
        public string FastCaptureTarget { get; }
        public string Prepare { get; }
        public string OnMatchStartAt { get; }
        public string StepId { get; }
        public string Subtitle { get; }
        public string TypeIdentity { get; }
        public string ImplementationRevision { get; }
        public string ArgumentsJson { get; }
        public string ArgumentEncoding { get; }
        public string MetadataJson { get; }
        public string BindingsJson { get; }
        public long TimeoutMs { get; }
        public long CleanupTimeoutMs { get; }
        public long PollIntervalMs { get; }
        public bool AllowSkipped { get; }
        public FlowActionGizmos Gizmos { get; }
        public int PhaseProtocolVersion { get; }
        public FlowAction(string id, string stepId, string typeIdentity, string revision, string argumentsJson,
            string encoding, string metadataJson, string bindingsJson, long timeout, long cleanup, long poll, bool allowSkipped)
            : this(id, stepId, typeIdentity, revision, argumentsJson, encoding, metadataJson, bindingsJson, timeout, cleanup, poll, allowSkipped, null) { }
        public FlowAction(string id, string stepId, string typeIdentity, string revision, string argumentsJson,
            string encoding, string metadataJson, string bindingsJson, long timeout, long cleanup, long poll, bool allowSkipped, FlowActionGizmos gizmos)
            : this(id, stepId, typeIdentity, revision, argumentsJson, encoding, metadataJson, bindingsJson, timeout, cleanup, poll, allowSkipped, gizmos, 0) { }
        public FlowAction(string id, string stepId, string typeIdentity, string revision, string argumentsJson,
            string encoding, string metadataJson, string bindingsJson, long timeout, long cleanup, long poll, bool allowSkipped,
            FlowActionGizmos gizmos, int phaseProtocolVersion, string prepare = "", string onMatchStartAt = "")
            : this(id, stepId, typeIdentity, revision, argumentsJson, encoding, metadataJson, bindingsJson,
                timeout, cleanup, poll, allowSkipped, gizmos, phaseProtocolVersion, prepare, onMatchStartAt, "") { }
        public FlowAction(string id, string stepId, string typeIdentity, string revision, string argumentsJson,
            string encoding, string metadataJson, string bindingsJson, long timeout, long cleanup, long poll, bool allowSkipped,
            FlowActionGizmos gizmos, int phaseProtocolVersion, string prepare, string onMatchStartAt, string subtitle, string fastCaptureTarget = "")
            : base("Action", id, prepare == "check" ? 0 : checked(timeout + cleanup))
        {
            FastCaptureTarget = fastCaptureTarget ?? "";
            Subtitle = subtitle?.Trim() ?? "";
            Prepare = prepare; OnMatchStartAt = onMatchStartAt;
            StepId = stepId; TypeIdentity = typeIdentity; ImplementationRevision = revision;
            ArgumentsJson = argumentsJson; ArgumentEncoding = encoding; MetadataJson = metadataJson; BindingsJson = bindingsJson;
            TimeoutMs = timeout; CleanupTimeoutMs = cleanup; PollIntervalMs = poll; AllowSkipped = allowSkipped;
            Gizmos = gizmos != null && (gizmos.Scene || gizmos.Game) ? gizmos : null;
            PhaseProtocolVersion = phaseProtocolVersion;
        }
    }

    public sealed class FlowSequence : FlowNode
    {
        public IReadOnlyList<FlowNode> Children { get; }
        public long PrepareTimeoutMs { get; }
        /// <summary>Selected candidate is stored once; derive its entry from the frozen plan.</summary>
        public int PrepareEntry(int selectedCandidate)
        {
            if (selectedCandidate <= 0) return 0;
            var selected = (FlowAction)Children[selectedCandidate - 1];
            return selected.OnMatchStartAt == "$end" ? Children.Count
                : Children.Select((node, index) => new { node, index }).Single(item => item.node.NodeId == selected.OnMatchStartAt).index;
        }
        public FlowSequence(string id, IEnumerable<FlowNode> children, long budget, long prepareTimeoutMs = 0) : base("Sequence", id, budget)
        { Children = Array.AsReadOnly(children.ToArray()); PrepareTimeoutMs = prepareTimeoutMs; }
    }

    public sealed class FlowIf : FlowNode
    {
        public string PredicateJson { get; }
        public FlowNode Then { get; }
        public FlowNode Else { get; }
        public FlowIf(string id, string predicate, FlowNode thenNode, FlowNode elseNode, long budget) : base("If", id, budget)
        { PredicateJson = predicate; Then = thenNode; Else = elseNode; }
    }

    public sealed class FlowBoundedLoop : FlowNode
    {
        public int MaxIterations { get; }
        public string PredicateJson { get; }
        public FlowNode Probe { get; }
        public FlowNode Body { get; }
        public long? TimeoutMs { get; }
        public bool FinalProbeOnLimit { get; }
        public FlowBoundedLoop(string id, int iterations, string predicate, FlowNode probe, FlowNode body, long budget)
            : this(id, iterations, predicate, probe, body, budget, null, false) { }
        public FlowBoundedLoop(string id, int iterations, string predicate, FlowNode probe, FlowNode body, long budget,
            long? timeoutMs, bool finalProbeOnLimit) : base("BoundedLoop", id, budget)
        { MaxIterations = iterations; PredicateJson = predicate; Probe = probe; Body = body; TimeoutMs = timeoutMs; FinalProbeOnLimit = finalProbeOnLimit; }
    }

    public sealed class FlowCase
    {
        public string Subtitle { get; }
        public const long DefaultFinallyTimeoutMs = 120000;
        // Zero identifies a historical frozen plan, whose deadlines remain unchanged.
        public long FrameworkTimeoutMs => FinallyTimeoutMs > 0 ? WorstCaseMs - CaseTimeoutMs - FinallyTimeoutMs : 60000;
        public long CaseTimeoutMs { get; }
        public long FinallyTimeoutMs { get; }
        public string CaseId { get; }
        public string ParametersSchemaJson { get; }
        public string ParameterDefaultsJson { get; }
        public FlowNode Normal { get; }
        public FlowNode Finally { get; }
        public long WorstCaseMs { get; }
        public string LogPolicyJson { get; }
        public IReadOnlyList<string> ExpectedErrorCodes { get; }
        public string ExpectedResult { get; }
        // Preserve omission in historical canonical plans and their hashes.
        public bool ExpectedResultSpecified { get; }
        public FlowCase(string id, string schema, string defaults, FlowNode normal, FlowNode finallyNode, long budget)
            : this(id, schema, defaults, normal, finallyNode, budget, "[]", Array.Empty<string>()) { }
        public FlowCase(string id, string schema, string defaults, FlowNode normal, FlowNode finallyNode, long budget,
            string logPolicyJson, IEnumerable<string> expectedErrorCodes, long caseTimeoutMs = 0, long finallyTimeoutMs = 0)
            : this(id, schema, defaults, normal, finallyNode, budget, logPolicyJson, expectedErrorCodes, caseTimeoutMs, finallyTimeoutMs, "") { }
        public FlowCase(string id, string schema, string defaults, FlowNode normal, FlowNode finallyNode, long budget,
            string logPolicyJson, IEnumerable<string> expectedErrorCodes, long caseTimeoutMs, long finallyTimeoutMs, string subtitle,
            string expectedResult = null)
        {
            Subtitle = subtitle?.Trim() ?? "";
            CaseTimeoutMs = caseTimeoutMs; FinallyTimeoutMs = finallyTimeoutMs;
            CaseId = id; ParametersSchemaJson = schema; ParameterDefaultsJson = defaults; Normal = normal; Finally = finallyNode; WorstCaseMs = budget;
            LogPolicyJson = logPolicyJson ?? "[]";
            ExpectedErrorCodes = Array.AsReadOnly((expectedErrorCodes ?? Array.Empty<string>()).ToArray());
            ExpectedResultSpecified = expectedResult != null;
            ExpectedResult = expectedResult ?? (ExpectedErrorCodes.Count > 0 ? "Failed" : "Succeeded");
        }
    }

    public sealed class FlowCaseSelection
    {
        public string Subtitle { get; }
        public string SelectionId { get; }
        public string CaseId { get; }
        public string InputsJson { get; }
        public long WorstCaseMs { get; }
        public FlowCaseSelection(string id, string caseId, string inputsJson, long budget)
            : this(id, caseId, inputsJson, budget, "") { }
        public FlowCaseSelection(string id, string caseId, string inputsJson, long budget, string subtitle)
        { SelectionId = id; CaseId = caseId; InputsJson = inputsJson; WorstCaseMs = budget; Subtitle = subtitle?.Trim() ?? ""; }
    }

    public sealed class FlowSuite
    {
        public IReadOnlyList<FlowCaseSelection> Selection { get; }
        public bool ContinueOnCaseFailure { get; }
        public bool SkipIntermediateFinally { get; }
        public bool SkipsFinally(string selectionId) => SkipIntermediateFinally && Selection.Count > 0
            && Selection[Selection.Count - 1].SelectionId != selectionId;
        public IReadOnlyList<FlowFixtureGroup> FixtureGroups { get; }
        public FlowSuite(IEnumerable<FlowCaseSelection> selection) : this(selection, true) { }
        public FlowSuite(IEnumerable<FlowCaseSelection> selection, bool continueOnCaseFailure)
            : this(selection, continueOnCaseFailure, Array.Empty<FlowFixtureGroup>()) { }
        public FlowSuite(IEnumerable<FlowCaseSelection> selection, bool continueOnCaseFailure, IEnumerable<FlowFixtureGroup> fixtureGroups)
            : this(selection, continueOnCaseFailure, fixtureGroups, false) { }
        public FlowSuite(IEnumerable<FlowCaseSelection> selection, bool continueOnCaseFailure, IEnumerable<FlowFixtureGroup> fixtureGroups, bool skipIntermediateFinally)
        {
            SkipIntermediateFinally = skipIntermediateFinally;
            Selection = Array.AsReadOnly(selection.ToArray()); ContinueOnCaseFailure = continueOnCaseFailure;
            FixtureGroups = Array.AsReadOnly((fixtureGroups ?? throw new ArgumentNullException(nameof(fixtureGroups))).ToArray());
        }
    }

    public sealed class FlowPlan
    {
        public string Subtitle { get; }
        private readonly FlowRuntimeTimeouts _runtimeTimeouts;
        public FlowRuntimeTimeouts RuntimeTimeouts => _runtimeTimeouts.Copy();
        public long ReportTimeoutMs { get; }
        public long SuiteReportTimeoutMs => ReportTimeoutMs > 0 ? ReportTimeoutMs : 60000;
        public string Name { get; }
        public IReadOnlyList<FlowCase> Cases { get; }
        public FlowSuite Suite { get; }
        public string RequirementsJson { get; }
        public string SourceJson { get; }
        public string SourceMapJson { get; }
        public long TotalBudgetMs { get; }
        public long WorstCaseMs { get; }
        public string CanonicalJson { get; }
        public string PlanHash { get; }
        public string HashFormat => "upilot-flow-plan-json/1";
        public FlowExecutionPolicy ExecutionPolicy { get; }
        public FlowPlan(string name, IEnumerable<FlowCase> cases, FlowSuite suite, string requirements, string source,
            string sourceMap, long total, long worstCase, string canonicalJson, string planHash)
            : this(name, cases, suite, requirements, source, sourceMap, total, worstCase, canonicalJson, planHash, null) { }
        public FlowPlan(string name, IEnumerable<FlowCase> cases, FlowSuite suite, string requirements, string source,
            string sourceMap, long total, long worstCase, string canonicalJson, string planHash, FlowExecutionPolicy executionPolicy, long reportTimeoutMs = 0, FlowRuntimeTimeouts runtimeTimeouts = null)
            : this(name, cases, suite, requirements, source, sourceMap, total, worstCase, canonicalJson, planHash, executionPolicy, reportTimeoutMs, runtimeTimeouts, "") { }
        public FlowPlan(string name, IEnumerable<FlowCase> cases, FlowSuite suite, string requirements, string source,
            string sourceMap, long total, long worstCase, string canonicalJson, string planHash, FlowExecutionPolicy executionPolicy, long reportTimeoutMs, FlowRuntimeTimeouts runtimeTimeouts, string subtitle)
            : this(name, cases, suite, requirements, source, sourceMap, total, worstCase, canonicalJson, planHash, executionPolicy, reportTimeoutMs, runtimeTimeouts, subtitle, false) { }
        public bool LegacyConsolePolicy { get; }
        public FlowPlan(string name, IEnumerable<FlowCase> cases, FlowSuite suite, string requirements, string source,
            string sourceMap, long total, long worstCase, string canonicalJson, string planHash, FlowExecutionPolicy executionPolicy, long reportTimeoutMs, FlowRuntimeTimeouts runtimeTimeouts, string subtitle, bool legacyConsolePolicy)
        {
            LegacyConsolePolicy = legacyConsolePolicy;
            Subtitle = subtitle?.Trim() ?? "";
            _runtimeTimeouts = (runtimeTimeouts ?? new FlowRuntimeTimeouts()).Copy();
            ReportTimeoutMs = reportTimeoutMs;
            Name = name; Cases = Array.AsReadOnly(cases.ToArray()); Suite = suite; RequirementsJson = requirements;
            SourceJson = source; SourceMapJson = sourceMap; TotalBudgetMs = total; WorstCaseMs = worstCase;
            CanonicalJson = canonicalJson; PlanHash = planHash; ExecutionPolicy = executionPolicy;
        }
    }

    public sealed class FlowCompileDiagnostic
    {
        public string Code { get; }
        public string Path { get; }
        public string Message { get; }
        public string Severity { get; }
        public string Stage { get; }
        public string CaseId { get; }
        public string SelectionId { get; }
        public string NodeId { get; }
        public string StepId { get; }
        public string ArgumentPath { get; }
        public string ValueOrigin { get; }
        public FlowCompileDiagnostic(string code, string path, string message, string severity = "error")
            : this(code, path, message, severity, "definition", "", "", "", "", "") { }
        public FlowCompileDiagnostic(string code, string path, string message, string severity,
            string stage, string caseId, string selectionId, string nodeId, string stepId, string argumentPath, string valueOrigin = "")
        { Code = code; Path = path; Message = message; Severity = severity; Stage = stage;
            CaseId = caseId; SelectionId = selectionId; NodeId = nodeId; StepId = stepId; ArgumentPath = argumentPath; ValueOrigin = valueOrigin; }
    }

    public sealed class FlowCompileResult
    {
        public bool Ok => Plan != null;
        public FlowPlan Plan { get; }
        public IReadOnlyList<FlowCompileDiagnostic> Diagnostics { get; }
        public IReadOnlyList<FlowDeferredArgumentCheck> DeferredChecks { get; }
        /// <summary>Original validation failure for the caller's diagnostics sink; never a persistence DTO field.</summary>
        public Exception Exception { get; }
        public FlowCompileResult(FlowPlan plan, IEnumerable<FlowCompileDiagnostic> diagnostics)
            : this(plan, diagnostics, null) { }
        public FlowCompileResult(FlowPlan plan, IEnumerable<FlowCompileDiagnostic> diagnostics, Exception exception)
            : this(plan, diagnostics, exception, Array.Empty<FlowDeferredArgumentCheck>()) { }
        public FlowCompileResult(FlowPlan plan, IEnumerable<FlowCompileDiagnostic> diagnostics, Exception exception,
            IEnumerable<FlowDeferredArgumentCheck> deferredChecks)
        { Plan = plan; Diagnostics = Array.AsReadOnly(diagnostics.ToArray()); Exception = exception;
            DeferredChecks = Array.AsReadOnly(deferredChecks.ToArray()); }
    }
}
