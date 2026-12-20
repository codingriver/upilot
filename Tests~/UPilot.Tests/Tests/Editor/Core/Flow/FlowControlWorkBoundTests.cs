using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowControlWorkBoundTests
    {
        private const string True = "{\"op\":\"eq\",\"left\":{\"literal\":true},\"right\":{\"literal\":true}}";
        private sealed class Host : IFlowPlanValidationHost
        {
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan p, int i, FlowStepDescriptor d, Func<IFlowStep> create) => Array.Empty<FlowDiagnostic>();
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] r) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception ex, string node, int index) => Assert.Fail(ex.ToString());
        }
        private static string Seq(string id, params string[] children) => "{\"kind\":\"Sequence\",\"nodeId\":\"" + id + "\",\"children\":[" + string.Join(",", children) + "]}";
        private static string Action(string id) => "{\"kind\":\"Action\",\"nodeId\":\"" + id + "\",\"stepId\":\"step\",\"arguments\":{}}";
        private static string If(string id, string yes, string no = null) => "{\"kind\":\"If\",\"nodeId\":\"" + id + "\",\"predicate\":" + True
            + ",\"then\":" + yes + (no == null ? "" : ",\"else\":" + no) + "}";
        private static string Loop(string id, int max, string body, string probe = null) => "{\"kind\":\"BoundedLoop\",\"nodeId\":\"" + id
            + "\",\"maxIterations\":" + max + ",\"predicate\":" + True + ",\"body\":" + body + (probe == null ? "" : ",\"probe\":" + probe) + "}";
        private static FlowCompileResult Compile(string normal, int selections = 1, string final = null)
        {
            var registry = new FlowStepRegistry(new[] { new FlowStepRegistrationCandidate("step", new FlowStepDescriptor {
                stepId = "step", typeIdentity = "Fixture.Step, Tests", implementationRevision = "11111111-2222-3333-4444-555555555555",
                timeoutSeconds = 1, pollIntervalSeconds = 0.01,
            }, true, () => throw new InvalidOperationException("Pure bound validation must not create a business Step."),
                () => new FlowStepMetadata { argumentEncoding = "json", argumentSchema = "{}", readOnly = true }) }, ex => Assert.Fail(ex.ToString()));
            string rows = string.Join(",", Enumerable.Range(0, selections).Select(i => "{\"selectionId\":\"row" + i + "\",\"caseId\":\"case\",\"inputs\":{}}"));
            string json = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"budget\":{\"totalMs\":1000000000000},\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":"
                + normal + ",\"finally\":" + (final ?? Seq("finally")) + "}],\"selection\":[" + rows + "]}";
            return new FlowPlanCompiler(registry, new Host()).Compile(new FlowPlanRequest(json));
        }
        private static FlowPlan Valid(string normal, int selections = 1, string final = null)
        {
            var compiled = Compile(normal, selections, final);
            Assert.That(compiled.Ok, Is.True, string.Join(";", compiled.Diagnostics.Select(d => d.Code + ":" + d.Message))); return compiled.Plan;
        }
        private static long Bound(FlowPlan plan)
        {
            var root = FlowJsonCodec.ParseJson(plan.CanonicalJson);
            var policy = FlowJsonSchema.Property(root, "controlPolicy");
            Assert.That(policy, Is.Not.Null, "The compiled plan must declare its original control policy.");
            var bound = FlowJsonSchema.Property(policy, "worstCaseTransitions");
            Assert.That(bound, Is.Not.Null, "The original policy must retain its finite structural-work bound.");
            return long.Parse(bound.Value, CultureInfo.InvariantCulture);
        }
        private static long Measure(FlowPlan plan, Func<FlowControlRequest, bool> predicate, bool verifyWaiting = false)
        {
            var reducer = new FlowControlReducer(plan);
            var state = new FlowControlState(plan.PlanHash, "run", "row0", "case", "case-activation");
            FlowControlActionCompletion completion = null; FlowControlPredicateEvidence evidence = null;
            long count = 0;
            for (int i = 0; i < 100000; i++)
            {
                // These fixtures need at most eight fresh identities between externally supplied facts.
                var tokens = Enumerable.Range(0, 8).Select(n => new FlowControlIdentityToken(state.NextOrdinal + n, "run/case/" + (state.NextOrdinal + n)));
                var reduced = reducer.Reduce(state, new FlowControlFacts(state.Revision, tokens, completion, evidence));
                state = reduced.State; count = checked(count + reduced.Transitions); completion = null; evidence = null;
                Assert.That(reduced.Effect, Is.Not.EqualTo(FlowControlEffectKind.Blocked), reduced.ErrorCode);
                if (reduced.Effect == FlowControlEffectKind.Completed || reduced.Effect == FlowControlEffectKind.Abandoned) return count;
                if (reduced.Effect == FlowControlEffectKind.Action)
                    completion = new FlowControlActionCompletion(reduced.Request.Id, FlowStepStatus.Succeeded, true, true, true);
                else if (reduced.Effect == FlowControlEffectKind.Predicate)
                    evidence = new FlowControlPredicateEvidence(reduced.Request.Id, reduced.Request.NodeId, reduced.Request.Scope,
                        new FlowPredicateResult(predicate(reduced.Request), "", "", null, Array.Empty<FlowPredicateOperandEvidence>()));
                if (verifyWaiting && (completion != null || evidence != null))
                {
                    for (int repeat = 0; repeat < 3; repeat++)
                    {
                        var waiting = reducer.Reduce(state, new FlowControlFacts(state.Revision));
                        Assert.That(waiting.Transitions, Is.Zero); Assert.That(waiting.State, Is.SameAs(state));
                        Assert.That(waiting.Effect, Is.EqualTo(FlowControlEffectKind.Waiting));
                    }
                }
            }
            Assert.Fail("Pure fixture exceeded its observation bound."); return -1;
        }















        [Test]
        public void AbsorbingHardFinallyFactCostsZeroStructuralWork()
        {
            var plan = Valid(Seq("normal"), final: Action("finally-action")); var reducer = new FlowControlReducer(plan);
            var state = new FlowControlState(plan.PlanHash, "run", "row0", "case", "case-activation");
            var pending = reducer.Reduce(state, new FlowControlFacts(0,
                Enumerable.Range(0, 8).Select(i => new FlowControlIdentityToken(i, "run/case/" + i))));
            Assert.That(pending.Effect, Is.EqualTo(FlowControlEffectKind.Action));
            var frozen = reducer.Reduce(pending.State, new FlowControlFacts(pending.State.Revision, paused: true,
                hardFinallyFailureOccurrenceId: pending.Request.Id), 0);
            Assert.That(frozen.Transitions, Is.Zero); Assert.That(frozen.SafetyFactMerged, Is.True);
        }


    }
}
