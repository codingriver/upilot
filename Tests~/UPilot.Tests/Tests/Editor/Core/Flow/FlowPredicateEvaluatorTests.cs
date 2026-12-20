using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowPredicateEvaluatorTests
    {
        private const string TypeIdentity = "Project.OriginalStep, Original.Assembly";
        private const string Revision = "11111111-2222-3333-4444-555555555555";
        private const string AvailableJson = "{\"exists\":true}";
        private sealed class Host : IFlowPlanValidationHost
        {
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan p, int i, FlowStepDescriptor d, Func<IFlowStep> f) => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception ex, string node, int index) => Assert.Fail(ex.ToString());
        }
        private sealed class Resolver : IFlowPredicateOutputResolver
        {
            public readonly List<FlowPredicateOutputQuery> Queries = new();
            public Func<FlowPredicateOutputQuery, FlowPredicateOutputLookup> Read = q => new FlowPredicateOutputLookup(FlowPredicateOutputStatus.Available, Occurrence(q));
            public FlowPredicateOutputLookup Resolve(FlowPredicateOutputQuery query) { Queries.Add(query); return Read(query); }
        }
        private static FlowPredicateScope Scope(string loop = "", string activation = "", int iteration = -1) =>
            new("run", "row", "case", "case-activation", loop, activation, iteration);
        private static FlowPredicateOutputOccurrence Occurrence(FlowPredicateOutputQuery q, string json = AvailableJson,
            FlowPredicateScope scope = null, string producer = null, string planHash = null, string type = null,
            string revision = null, string occurrence = "occurrence-1", FlowPredicateProducerOutcome outcome = FlowPredicateProducerOutcome.Succeeded,
            bool committed = true, bool cleanup = true, string hash = null) =>
            new(planHash ?? q.PlanHash, scope ?? q.Scope, producer ?? q.ProducerNodeId, type ?? q.TypeIdentity,
                revision ?? q.ImplementationRevision, occurrence, outcome, committed, cleanup, json, hash ?? FlowCanonicalJson.Hash(json));
        private static string Literal(string json) => "{\"literal\":" + json + "}";
        private static string Output(string scope = "currentCase", string path = "/exists") =>
            "{\"output\":{\"nodeId\":\"producer\",\"scope\":\"" + scope + "\",\"path\":\"" + path + "\"}}";
        private static string Compare(string left, string right, string op = "eq") => "{\"op\":\"" + op + "\",\"left\":" + left + ",\"right\":" + right + "}";
        private static string Action => "{\"kind\":\"Action\",\"nodeId\":\"producer\",\"stepId\":\"probe\",\"arguments\":{}}";
        private static FlowPlan Plan(string predicate, bool producer = false, bool loop = false, string outputType = "boolean", bool requiredOutput = true, bool caseProducerBeforeLoop = false, bool outerLoop = false)
        {
            string schema = "{\"type\":\"object\",\"properties\":{\"exists\":{\"type\":\"" + outputType + "\"},\"a/b~c\":{\"type\":\"boolean\"}}"
                + (requiredOutput ? ",\"required\":[\"exists\"]" : "") + ",\"additionalProperties\":false}";
            var registry = new FlowStepRegistry(new[] { new FlowStepRegistrationCandidate("probe", new FlowStepDescriptor {
                stepId = "probe", typeIdentity = TypeIdentity, implementationRevision = Revision, timeoutSeconds = 1, pollIntervalSeconds = 0.01,
            }, true, () => throw new InvalidOperationException("Pure predicate test attempted to create a Step."),
            () => new FlowStepMetadata { argumentEncoding = "json", argumentSchema = "{}", outputSchema = schema, readOnly = true }) }, ex => Assert.Fail(ex.ToString()));
            string condition = "{\"kind\":\"If\",\"nodeId\":\"condition\",\"predicate\":" + predicate
                + ",\"then\":{\"kind\":\"Sequence\",\"nodeId\":\"yes\",\"children\":[]}}";
            string normal = "{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":[" + (producer ? Action + "," : "") + condition + "]}";
            if (loop) normal = "{\"kind\":\"BoundedLoop\",\"nodeId\":\"condition\",\"maxIterations\":3,\"predicate\":" + predicate
                + (caseProducerBeforeLoop ? "" : ",\"probe\":" + Action) + ",\"body\":{\"kind\":\"Sequence\",\"nodeId\":\"body\",\"children\":[]}}";
            if (loop && caseProducerBeforeLoop) normal = "{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":[" + Action + "," + normal + "]}";
            if (outerLoop) normal = "{\"kind\":\"BoundedLoop\",\"nodeId\":\"outer\",\"maxIterations\":2,\"predicate\":" + Compare(Literal("true"), Literal("true")) + ",\"body\":" + normal + "}";
            string request = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"budget\":{\"totalMs\":500000},\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":" + normal
                + ",\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]},\"parametersSchema\":{\"type\":\"object\",\"properties\":{\"enabled\":{\"type\":\"boolean\"}},\"required\":[\"enabled\"],\"additionalProperties\":false}}],"
                + "\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{\"enabled\":true}}]}";
            var result = new FlowPlanCompiler(registry, new Host()).Compile(new FlowPlanRequest(request));
            Assert.That(result.Ok, Is.True, string.Join("; ", result.Diagnostics.Select(d => d.Code + ":" + d.Message)));
            return result.Plan;
        }
        private static FlowPredicateResult Evaluate(FlowPlan plan, Resolver resolver = null, FlowPredicateScope scope = null, string node = "condition") =>
            new FlowPredicateEvaluator().Evaluate(plan, node, scope ?? Scope(), resolver);
        private static void Unknown(FlowPredicateResult result, string code = null)
        {
            Assert.That(result.Ok, Is.False); Assert.That(result.Value, Is.Null);
            Assert.That(result.ErrorCode, Is.Not.Empty); if (code != null) Assert.That(result.ErrorCode, Is.EqualTo(code));
        }





        [Test]
        public void InputReadsFrozenSelectedValuesAndRecordsTheirProvenance()
        {
            var resolver = new Resolver();
            var result = Evaluate(Plan(Compare("{\"input\":{\"name\":\"enabled\"}}", Literal("true"))), resolver);
            Assert.That(result.Value, Is.True); Assert.That(resolver.Queries, Is.Empty);
            var input = result.Operands[0];
            Assert.That(input.Kind, Is.EqualTo("input")); Assert.That(input.Reference, Is.EqualTo("enabled"));
            Assert.That(input.ValueJson, Is.EqualTo("true")); Assert.That(input.SourceSha256, Is.EqualTo(FlowCanonicalJson.Hash("{\"enabled\":true}")));
            Assert.That(input.Scope.CaseActivationId, Is.EqualTo("case-activation")); Assert.That(input.Scope.Iteration, Is.EqualTo(-1));
        }
































    }
}
