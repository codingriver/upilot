using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    // Definition and persistence only: no executor or runtime-policy claims.
    public sealed class FlowPlanV2PolicyTests
    {
        private const string Revision = "11111111-2222-3333-4444-555555555555";
        private const string Predicate = "{\"op\":\"eq\",\"left\":{\"literal\":true},\"right\":{\"literal\":true}}";
        private const string EmptyGolden = "{\"budget\":{\"caseDispatchMs\":60000,\"caseEvidenceMs\":60000,\"policy\":\"suite-v1-complete/1\",\"suiteReportMs\":60000,\"totalMs\":500000,\"worstCaseMs\":180000},\"caseDefinitions\":[{\"caseId\":\"case\",\"finally\":{\"children\":[],\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"worstCaseMs\":0},\"normal\":{\"children\":[],\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"worstCaseMs\":0},\"parameterDefaults\":{},\"parametersSchema\":{\"additionalProperties\":false,\"properties\":{},\"type\":\"object\"},\"worstCaseMs\":60000}],\"controlPolicy\":{\"loopLimitOutcome\":\"LimitExceeded\",\"maxTransitionsPerTick\":256,\"unknownPredicateOutcome\":\"Failed\",\"worstCaseTransitions\":8},\"format\":\"upilot.flow.compiled\",\"name\":\"policy-fixture\",\"requirements\":{\"editorModes\":[\"EditMode\",\"Paused\",\"PlayMode\"],\"requiresReady\":true},\"schemaVersion\":2,\"selection\":[{\"caseId\":\"case\",\"inputs\":{},\"selectionId\":\"row\",\"worstCaseMs\":120000}]}";
        private const string EmptyHash = "856dc2c1fa0d8a518a5f8ce96b69c6456b835170fd04b379c01770c6b98720a8";
        private const string ActionGolden = "{\"budget\":{\"caseDispatchMs\":60000,\"caseEvidenceMs\":60000,\"policy\":\"suite-v1-complete/1\",\"suiteReportMs\":60000,\"totalMs\":500000,\"worstCaseMs\":191000},\"caseDefinitions\":[{\"caseId\":\"case\",\"finally\":{\"children\":[],\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"worstCaseMs\":0},\"normal\":{\"children\":[{\"allowSkipped\":false,\"arguments\":{},\"bindings\":{},\"cleanupTimeoutMs\":10000,\"implementationRevision\":\"11111111-2222-3333-4444-555555555555\",\"kind\":\"Action\",\"metadata\":{\"allowedModes\":[],\"argumentEncoding\":\"json\",\"argumentSchema\":{\"type\":\"object\"},\"completionKind\":\"observedResult\",\"declared\":true,\"inputSchema\":{},\"outputSchema\":{},\"readOnly\":true,\"recoverySupport\":\"unsupported\",\"requirements\":[],\"resourceClaims\":[],\"supportsBoundInputs\":false,\"version\":1},\"nodeId\":\"a\",\"pollIntervalMs\":0,\"stepId\":\"test.action\",\"timeoutMs\":1000,\"typeIdentity\":\"Policy.Does.Not.Exist, Policy.No.Assembly\",\"worstCaseMs\":11000}],\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"worstCaseMs\":11000},\"parameterDefaults\":{},\"parametersSchema\":{\"additionalProperties\":false,\"properties\":{},\"type\":\"object\"},\"worstCaseMs\":71000}],\"controlPolicy\":{\"loopLimitOutcome\":\"LimitExceeded\",\"maxTransitionsPerTick\":256,\"unknownPredicateOutcome\":\"Failed\",\"worstCaseTransitions\":11},\"format\":\"upilot.flow.compiled\",\"name\":\"policy-fixture\",\"requirements\":{\"editorModes\":[\"EditMode\",\"Paused\",\"PlayMode\"],\"requiresReady\":true},\"schemaVersion\":2,\"selection\":[{\"caseId\":\"case\",\"inputs\":{},\"selectionId\":\"row\",\"worstCaseMs\":131000}]}";
        private const string ActionHash = "f6a778fd7f9a10ca2f323cc4a12953182f495cd4af3049d1bb8eab513543fe05";
        private int _factoryCalls;
        private sealed class Host : IFlowPlanValidationHost
        {
            public int ArgumentCalls, PolicyCalls;
            public Func<FlowLogRule[], IEnumerable<FlowDiagnostic>> Policy;
            public readonly List<Exception> Errors = new();
            public FlowLogRule[] LastRules;
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index,
                FlowStepDescriptor descriptor, Func<IFlowStep> factory)
            { ArgumentCalls++; Assert.That(plan.steps.Length, Is.EqualTo(1)); return Array.Empty<FlowDiagnostic>(); }
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules)
            { PolicyCalls++; LastRules = rules; return Policy == null ? Array.Empty<FlowDiagnostic>() : Policy(rules); }
            public void ReportValidationException(Exception exception, string instanceId, int index) => Errors.Add(exception);
        }
        [SetUp] public void SetUp() => _factoryCalls = 0;
        [TearDown] public void NoBusinessFactoryWasCalled() => Assert.That(_factoryCalls, Is.Zero);
        private FlowCompileResult CompileResult(string json, Host host = null, bool historicalSnapshot = false)
        {
            FlowStepRegistrationCandidate Candidate(string id) => new(id, new FlowStepDescriptor {
                stepId = id, typeIdentity = "Policy.Does.Not.Exist, Policy.No.Assembly",
                implementationRevision = Revision, timeoutSeconds = 1, pollIntervalSeconds = 0,
            }, true, () => { _factoryCalls++; throw new InvalidOperationException("Policy path invoked business factory."); },
                () => new FlowStepMetadata { argumentEncoding = "json", argumentSchema = "{\"type\":\"object\"}", readOnly = true });
            var registry = new FlowStepRegistry(new[] { Candidate("test.action"), Candidate("upilot.console_capture_start") },
                exception => Assert.Fail(exception.ToString()));
            var compiler = new FlowPlanCompiler(registry, host ?? new Host());
            var request = new FlowPlanRequest(json);
            return historicalSnapshot
                ? (FlowCompileResult)typeof(FlowPlanCompiler).GetMethod("CompileSnapshot",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(compiler, new object[] { request })
                : compiler.Compile(request);
        }
        private FlowPlan Compile(string json, Host host = null, bool historicalSnapshot = false)
        { var r = CompileResult(json, host, historicalSnapshot); Assert.That(r.Ok, Is.True, Describe(r)); return r.Plan; }
        private static string Describe(FlowCompileResult r) => string.Join(";", r.Diagnostics.Select(d => d.Code + ":" + d.Message));
        private static void Rejected(FlowCompileResult r, string code = null)
        { Assert.That(r.Ok, Is.False, Describe(r)); Assert.That(r.Plan, Is.Null);
            if (code != null) Assert.That(r.Diagnostics.Any(d => d.Code == code), Is.True, Describe(r)); }
        private static string Seq(string id, params string[] children) =>
            "{\"kind\":\"Sequence\",\"nodeId\":\"" + id + "\",\"children\":[" + string.Join(",", children) + "]}";
        private static string Act(string id, string extra = "", string step = "test.action") =>
            "{\"kind\":\"Action\",\"nodeId\":\"" + id + "\",\"stepId\":\"" + step + "\",\"arguments\":{}" + extra + "}";
        private static string Capture() => Act("capture", step: "upilot.console_capture_start");
        private static string Branch(string thenNode, string elseNode = null) =>
            "{\"kind\":\"If\",\"nodeId\":\"if\",\"predicate\":" + Predicate + ",\"then\":" + thenNode
                + (elseNode == null ? "" : ",\"else\":" + elseNode) + "}";
        private static string Loop(string body, string probe = null) =>
            "{\"kind\":\"BoundedLoop\",\"nodeId\":\"loop\",\"maxIterations\":2,\"predicate\":" + Predicate
                + ",\"body\":" + body + (probe == null ? "" : ",\"probe\":" + probe) + "}";
        private static string Case(string normal, string extra = "", string final = null, string id = "case") =>
            "{\"caseId\":\"" + id + "\",\"normal\":" + normal + ",\"finally\":" + (final ?? Seq("finally")) + extra + "}";
        private static string Request(string normal = null, string caseExtra = "", string rootExtra = "", string final = null) =>
            "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"policy-fixture\",\"budget\":{\"totalMs\":500000},\"caseDefinitions\":["
            + Case(normal ?? Seq("normal"), caseExtra, final)
            + "],\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{}}]" + rootExtra + "}";
        private static string Logged(string rules, string normal = null, string final = null) =>
            Request(normal ?? Seq("normal", Capture(), Act("a")), ",\"logPolicy\":[" + rules + "]", final: final);
        private static FlowPlan Roundtrip(FlowPlan p)
        {
            var r = new FlowCompiledPlanReader().Read(p.CanonicalJson, p.HashFormat, p.PlanHash, p.SourceJson, p.SourceMapJson);
            Assert.That(r.Ok, Is.True, Describe(r)); Assert.That(r.Plan.CanonicalJson, Is.EqualTo(p.CanonicalJson));
            Assert.That(r.Plan.PlanHash, Is.EqualTo(p.PlanHash)); Assert.That(r.Plan.WorstCaseMs, Is.EqualTo(p.WorstCaseMs)); return r.Plan;
        }
        private static XElement Prop(XElement value, string name) => FlowJsonSchema.Property(value, name);
        private static void Set(XElement value, string name, string json) => FlowJsonCodec.SetProperty(value, name, FlowJsonCodec.ParseJson(json));
        private static XElement FirstCase(XElement root) => Prop(root, "caseDefinitions").Elements().First();
        private static XElement FindAction(XElement root, string id = "a") => root.Descendants()
            .Single(v => Prop(v, "kind")?.Value == "Action" && Prop(v, "nodeId")?.Value == id);
        private static FlowCompileResult Rehashed(FlowPlan p, Action<XElement> change)
        {
            var root = FlowJsonCodec.ParseJson(p.CanonicalJson); change(root); string json = FlowCanonicalJson.Write(root);
            var r = new FlowCompiledPlanReader().Read(json, p.HashFormat, FlowCanonicalJson.Hash(json), p.SourceJson, p.SourceMapJson);
            Assert.That(r.Diagnostics.Any(d => d.Code == "FLOW_HASH_MISMATCH"), Is.False, Describe(r)); return r;
        }
        private static bool HasOriginal(Exception e, Exception expected) => ReferenceEquals(e, expected) ||
            e != null && (HasOriginal(e.InnerException, expected) || e is AggregateException a && a.InnerExceptions.Any(x => HasOriginal(x, expected)));

        [Test]
        public void SourceImplementationProvenanceRoundtripsIndependentlyOfStepIdentity()
        {
            const string generatorRevision = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
            var plan = Compile(Request(Seq("normal", Act("a")), rootExtra:
                ",\"source\":{\"format\":\"csharp\",\"path\":\"csharp:Fixture/Build\",\"implementationRevision\":\"" + generatorRevision + "\"}"));
            var restored = Roundtrip(plan);
            Assert.That(restored.SourceJson, Is.EqualTo(plan.SourceJson));
            Assert.That(restored.SourceJson, Does.Contain(generatorRevision));
            Assert.That(restored.CanonicalJson, Does.Contain(Revision));
            Assert.That(restored.CanonicalJson, Does.Not.Contain(generatorRevision));
        }

        [TestCase("\"not-a-revision\"")]
        [TestCase("\"00000000-0000-0000-0000-000000000000\"")]
        public void InvalidSourceImplementationProvenanceIsRejected(string revision)
        {
            Rejected(CompileResult(Request(rootExtra:
                ",\"source\":{\"implementationRevision\":" + revision + "}")), "FLOW_SOURCE_INVALID");
        }





        [Test]
        public void AuthoredSuiteDefaultsToContinueAndMatchesExplicitTrue()
        {
            var implicitPlan = Compile(Request());
            var explicitPlan = Compile(Request(rootExtra: ",\"continueOnCaseFailure\":true"));
            Assert.That(implicitPlan.Suite.ContinueOnCaseFailure, Is.True);
            Assert.That(implicitPlan.CanonicalJson, Is.EqualTo(explicitPlan.CanonicalJson));
            Assert.That(implicitPlan.PlanHash, Is.EqualTo(explicitPlan.PlanHash));
            Assert.That(Prop(FlowJsonCodec.ParseJson(implicitPlan.CanonicalJson), "continueOnCaseFailure")?.Value, Is.EqualTo("true"));
            Assert.That(Roundtrip(implicitPlan).Suite.ContinueOnCaseFailure, Is.True);
            Assert.That(new FlowSuite(Array.Empty<FlowCaseSelection>()).ContinueOnCaseFailure, Is.True);
            Assert.That(new FlowSuite(Array.Empty<FlowCaseSelection>(), false).ContinueOnCaseFailure, Is.False);
            Assert.That(new FlowStepSuiteRequest().continueOnCaseFailure, Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExplicitFalsePreservesHistoricalCompiledBytesAndHash(bool withAction)
        {
            var plan = Compile(Request(withAction ? Seq("normal", Act("a")) : null,
                rootExtra: ",\"continueOnCaseFailure\":false"), historicalSnapshot: true);
            Assert.That(plan.Suite.ContinueOnCaseFailure, Is.False);
            Assert.That(plan.CanonicalJson, Is.EqualTo(withAction ? ActionGolden : EmptyGolden));
            Assert.That(plan.PlanHash, Is.EqualTo(withAction ? ActionHash : EmptyHash));
            Assert.That(Roundtrip(plan).Suite.ContinueOnCaseFailure, Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HistoricalCompiledSnapshotsKeepTheirOriginalStopPolicy(bool withAction)
        {
            string json = withAction ? ActionGolden : EmptyGolden;
            string hash = withAction ? ActionHash : EmptyHash;
            var result = new FlowCompiledPlanReader().Read(json, FlowCanonicalJson.Format, hash);
            Assert.That(result.Ok, Is.True, Describe(result));
            Assert.That(result.Plan.Suite.ContinueOnCaseFailure, Is.False);
            Assert.That(result.Plan.CanonicalJson, Is.EqualTo(json));
            Assert.That(result.Plan.PlanHash, Is.EqualTo(hash));
        }

        [TestCase("null")]
        [TestCase("1")]
        [TestCase("\"true\"")]
        public void InvalidSuitePolicyDoesNotFallBackToTrue(string value) =>
            Rejected(CompileResult(Request(rootExtra: ",\"continueOnCaseFailure\":" + value)), "FLOW_SUITE_POLICY_INVALID");

        [Test]
        public void AllPoliciesRoundtripTogetherWithoutChangingOriginalBudget()
        {
            var plain = Compile(Request(Seq("normal", Capture(), Act("a")))); var h = new Host();
            var p = Compile(Request(Seq("normal", Capture(), Act("a", ",\"gizmos\":{\"game\":true}")),
                ",\"expectedErrorCodes\":[\"EXPECTED_A\",\"expected_b\"],\"logPolicy\":[{\"id\":\"r\",\"levels\":[\"Error\"],\"nodeIds\":[\"a\"],\"phaseIds\":[\"Normal\"],\"maximumCount\":2}]",
                ",\"continueOnCaseFailure\":true"), h);
            var d = Roundtrip(p); Assert.That(d.WorstCaseMs, Is.EqualTo(plain.WorstCaseMs));
            Assert.That(d.TotalBudgetMs, Is.EqualTo(plain.TotalBudgetMs)); Assert.That(d.Suite.ContinueOnCaseFailure, Is.True);
            Assert.That(d.Cases[0].ExpectedErrorCodes, Is.EqualTo(new[] { "EXPECTED_A", "expected_b" }));
            Assert.That(d.Cases[0].LogPolicyJson, Is.EqualTo(p.Cases[0].LogPolicyJson)); Assert.That(p.PlanHash, Is.Not.EqualTo(plain.PlanHash));
            Assert.That(h.PolicyCalls, Is.EqualTo(1)); Assert.That(h.LastRules[0].caseIds, Is.EqualTo(new[] { "a" }));
        }

        [TestCase("Succeeded", null)]
        [TestCase("Failed", "EXPECTED")]
        [TestCase("TimedOut", "STEP_TIMEOUT")]
        [TestCase("TimedOut", "FLOW_CASE_TIMEOUT")]
        [TestCase("TimedOut", "STEP_CLEANUP_TIMEOUT")]
        [TestCase("TimedOut", "FLOW_FINALLY_TIMEOUT")]
        public void ExpectedResultRoundtripsWithoutChangingBudget(string expected, string code)
        {
            var plain = Compile(Request());
            var plan = Compile(Request(caseExtra: ",\"expectedResult\":\"" + expected + "\""
                + (code == null ? "" : ",\"expectedErrorCodes\":[\"" + code + "\"]")));
            var restored = Roundtrip(plan);
            Assert.That(restored.Cases[0].ExpectedResult, Is.EqualTo(expected));
            Assert.That(restored.Cases[0].ExpectedResultSpecified, Is.True);
            Assert.That(restored.WorstCaseMs, Is.EqualTo(plain.WorstCaseMs));
        }

        [Test]
        public void OmittedExpectedResultPreservesDefaultAndLegacyErrorCodePolicy()
        {
            var plain = Roundtrip(Compile(Request()));
            Assert.That(plain.Cases[0].ExpectedResult, Is.EqualTo("Succeeded"));
            Assert.That(plain.CanonicalJson, Does.Not.Contain("expectedResult"));
            var legacy = Roundtrip(Compile(Request(caseExtra: ",\"expectedErrorCodes\":[\"EXPECTED\"]")));
            Assert.That(legacy.Cases[0].ExpectedResult, Is.EqualTo("Failed"));
            Assert.That(legacy.CanonicalJson, Does.Not.Contain("expectedResult"));
        }

        [TestCase("null")]
        [TestCase("true")]
        [TestCase("1")]
        [TestCase("\"successed\"")]
        [TestCase("\"Canceled\"")]
        [TestCase("\"\"")]
        public void InvalidExpectedResultIsRejected(string value) =>
            Rejected(CompileResult(Request(caseExtra: ",\"expectedResult\":" + value)), "FLOW_EXPECTED_RESULT_INVALID");

        [TestCase("Failed", "[]")]
        [TestCase("TimedOut", "[]")]
        [TestCase("Succeeded", "[\"EXPECTED\"]")]
        public void ExpectedResultRejectsAmbiguousOrUnsafeErrorCodes(string expected, string codes) =>
            Rejected(CompileResult(Request(caseExtra: ",\"expectedResult\":\"" + expected + "\",\"expectedErrorCodes\":" + codes)),
                "FLOW_EXPECTED_ERRORS_INVALID");



































    }
}
