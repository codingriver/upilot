using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowActionBindingResolverTests
    {
        private const string TypeIdentity = "Project.Step, Project";
        private const string Revision = "11111111-2222-3333-4444-555555555555";
        private const string Output = "{\"output\":{\"nodeId\":\"producer\",\"scope\":\"currentCase\",\"path\":\"/ready\"}}";
        private sealed class Host : IFlowPlanValidationHost
        {
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan p, int i, FlowStepDescriptor d, Func<IFlowStep> f) => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception e, string n, int i) => Assert.Fail(e.ToString());
        }
        private sealed class Resolver : IFlowPredicateOutputResolver
        {
            internal readonly List<FlowPredicateOutputQuery> Queries = new();
            internal Func<FlowPredicateOutputQuery, FlowPredicateOutputLookup> Read;
            internal Resolver() => Read = q => new FlowPredicateOutputLookup(FlowPredicateOutputStatus.Available,
                new FlowPredicateOutputOccurrence(q.PlanHash, q.Scope, q.ProducerNodeId, q.TypeIdentity, q.ImplementationRevision,
                    "producer-occurrence", FlowPredicateProducerOutcome.Succeeded, true, true, "{\"ready\":true}", FlowCanonicalJson.Hash("{\"ready\":true}")));
            public FlowPredicateOutputLookup Resolve(FlowPredicateOutputQuery query) { Queries.Add(query); return Read(query); }
        }
        private static FlowPredicateScope Scope() => new("run", "row", "case", "activation");
        private static FlowPlan Plan()
        {
            var registry = new FlowStepRegistry(new[] { new FlowStepRegistrationCandidate("step", new FlowStepDescriptor {
                stepId = "step", typeIdentity = TypeIdentity, implementationRevision = Revision, timeoutSeconds = 1, pollIntervalSeconds = .01,
            }, true, () => throw new InvalidOperationException("Factory must stay unused"), () => new FlowStepMetadata {
                supportsBoundInputs = true, readOnly = true,
                inputSchema = "{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\"},\"ready\":{\"type\":\"boolean\"}},\"additionalProperties\":false}",
                outputSchema = "{\"type\":\"object\",\"properties\":{\"ready\":{\"type\":\"boolean\"}},\"required\":[\"ready\"],\"additionalProperties\":false}",
            }, 1) }, e => Assert.Fail(e.ToString()));
            string action = "{\"kind\":\"Action\",\"nodeId\":\"producer\",\"stepId\":\"step\",\"arguments\":{}}";
            string consumer = "{\"kind\":\"Action\",\"nodeId\":\"consumer\",\"stepId\":\"step\",\"arguments\":{},\"bindings\":{\"count\":{\"input\":{\"name\":\"count\"}},\"ready\":" + Output + "}}";
            string condition = "{\"kind\":\"If\",\"nodeId\":\"condition\",\"predicate\":{\"op\":\"eq\",\"left\":" + Output + ",\"right\":{\"literal\":true}},\"then\":{\"kind\":\"Sequence\",\"nodeId\":\"then\",\"children\":[]}}";
            string json = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"budget\":{\"totalMs\":500000},\"caseDefinitions\":[{\"caseId\":\"case\",\"parametersSchema\":{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\"}},\"required\":[\"count\"],\"additionalProperties\":false},\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":[" + action + "," + consumer + "," + condition + "]},\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],\"selection\":[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{\"count\":9007199254740993}}]}";
            var compiled = new FlowPlanCompiler(registry, new Host()).Compile(new FlowPlanRequest(json));
            Assert.That(compiled.Ok, Is.True, string.Join(";", compiled.Diagnostics.Select(x => x.Message))); return compiled.Plan;
        }
        private static FlowActionBindingResult Bind(FlowPlan plan, IFlowPredicateOutputResolver resolver) =>
            new FlowPredicateEvaluator().ResolveActionBindings(plan, "consumer", Scope(), resolver);







        private static FlowSuiteCheckpointV2 Parent(FlowPlan plan)
        {
            var record = new FlowStepRecord { instanceId = "producer-occurrence", typeIdentity = TypeIdentity, stage = "Completed",
                outcome = FlowStepStatus.Succeeded, cleanupState = "Verified", outputsCommitted = true,
                outputsJson = "{\"ready\":true}", outputsSha256 = FlowCanonicalJson.Hash("{\"ready\":true}") };
            return new FlowSuiteCheckpointV2 {
                commitId = "commit", revision = 7, acceptedPlan = new FlowAcceptedPlanCheckpoint { sha256 = plan.PlanHash },
                suite = new FlowStepSuiteRun { suiteRunId = "suite", planHash = plan.PlanHash,
                    caseRuns = new[] { new FlowStepSuiteCaseResult { runId = "run", rowId = "row", caseId = "case",
                        caseInstanceId = "activation", startIntent = true, startCommitted = true } } },
                activeChild = new FlowRunCheckpointV2 { commitId = "commit", parentRevision = 7, parentSuiteRunId = "suite", planHash = plan.PlanHash,
                    header = new FlowStepRun { runId = "run", planHash = plan.PlanHash, steps = new List<FlowStepRecord> { record } },
                    control = new FlowControlCheckpoint { runId = "run", planHash = plan.PlanHash, selectionId = "row", caseId = "case", caseActivationId = "activation" },
                    occurrences = new[] { new FlowOccurrenceCheckpoint { recordIndex = 0, occurrenceId = "producer-occurrence", nodeId = "producer",
                        implementationRevision = Revision, phase = "Normal", loopAncestry = Array.Empty<FlowLoopCoordinateCheckpoint>() } } }
            };
        }
        private static FlowPredicateOutputQuery Query(FlowPlan plan) => new(plan.PlanHash, Scope(), "producer", TypeIdentity, Revision);

        [Test]
        public void AcceptedResolverDetachesParentAndRequiresEarlierCompletedVerifiedRecord()
        {
            var plan = Plan(); var parent = Parent(plan); var resolver = new FlowAcceptedOutputResolver(plan, parent, 1);
            parent.activeChild.header.steps[0].outputsJson = "changed";
            Assert.That(resolver.Resolve(Query(plan)).Status, Is.EqualTo(FlowPredicateOutputStatus.Available));
            Assert.That(new FlowAcceptedOutputResolver(plan, Parent(plan), 0).Resolve(Query(plan)).Status, Is.EqualTo(FlowPredicateOutputStatus.Missing));
        }


    }
}
