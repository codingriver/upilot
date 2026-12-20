using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowControlReducerTests
    {
        private static FlowAction Action(string id, bool allowSkip = false) => new(id, "step", "Fixture.Step, Tests", "revision",
            "{}", "json", "{}", "{}", 1000, 1000, 10, allowSkip);
        private static FlowSequence Sequence(string id, params FlowNode[] children) => new(id, children, 10000);
        private static FlowIf If(string id, FlowNode yes, FlowNode no = null) => new(id, "{}", yes, no, 10000);
        private static FlowBoundedLoop Loop(string id, int max, FlowNode body, FlowNode probe = null) => new(id, max, "{}", probe, body, 10000);
        private static FlowPlan Plan(FlowNode normal, FlowNode final = null) => new("test",
            new[] { new FlowCase("case", "{}", "{}", normal, final ?? Sequence("finally"), 100000) },
            new FlowSuite(new[] { new FlowCaseSelection("row", "case", "{}", 100000) }), "{}", "{}", "{}", 1000000, 100000, "{}", "frozen-hash");
        private static FlowControlActionCompletion Completed(FlowControlRequest action, FlowStepStatus status = FlowStepStatus.Succeeded,
            bool committed = true, bool terminal = true, bool verified = true, bool hard = false)
            => new(action.Id, status, committed, terminal, verified, hard);
        private static FlowControlPredicateEvidence Evidence(FlowControlRequest request, bool? value, FlowPredicateScope scope = null)
            => new(request.Id, request.NodeId, scope ?? request.Scope, new FlowPredicateResult(value,
                value.HasValue ? "" : "FLOW_OUTPUT_UNVERIFIED", "", null,
                new[] { new FlowPredicateOperandEvidence("output", "probe", request.Scope, "/exists", "producer-occurrence", "true", "source-hash") }));

        private sealed class Harness
        {
            public long Now = 1000, CaseDeadline = 1000000;
            public readonly FlowControlReducer Reducer;
            public FlowControlState State;
            public readonly List<FlowControlRequest> Actions = new();
            public readonly List<FlowControlRequest> Predicates = new();
            public Harness(FlowPlan plan)
            { Reducer = new FlowControlReducer(plan); State = new FlowControlState(plan.PlanHash, "run", "row", "case", "case-activation"); }
            public FlowControlReduction Next(FlowControlActionCompletion completion = null, FlowControlPredicateEvidence predicate = null,
                bool paused = false, int quota = FlowPlanCompiler.MaxTransitionsPerTick, string hardFinally = "", bool stop = false)
            {
                var ids = Enumerable.Range(0, FlowPlanCompiler.MaxTransitionsPerTick)
                    .Select(i => new FlowControlIdentityToken(State.NextOrdinal + i, "run/case-activation/" + (State.NextOrdinal + i))).ToArray();
                var result = Reducer.Reduce(State, new FlowControlFacts(State.Revision, ids, completion, predicate, paused, hardFinally, stop, Now, CaseDeadline), quota);
                State = result.State;
                if (result.Effect == FlowControlEffectKind.Action) Actions.Add(result.Request);
                if (result.Effect == FlowControlEffectKind.Predicate) Predicates.Add(result.Request);
                return result;
            }
            public FlowControlReduction Drain(Func<FlowControlRequest, bool?> condition = null,
                Func<FlowControlRequest, FlowStepStatus> action = null, int maxReductions = 500)
            {
                var result = Next();
                for (int i = 0; i < maxReductions; i++)
                {
                    if (result.Effect == FlowControlEffectKind.Completed || result.Effect == FlowControlEffectKind.Abandoned
                        || result.Effect == FlowControlEffectKind.Blocked) return result;
                    result = result.Effect == FlowControlEffectKind.Action ? Next(completion: Completed(result.Request, action?.Invoke(result.Request) ?? FlowStepStatus.Succeeded))
                        : result.Effect == FlowControlEffectKind.Predicate ? Next(predicate: Evidence(result.Request, condition?.Invoke(result.Request) ?? false)) : Next();
                }
                Assert.Fail("Control failed to yield a bounded completion in the authored fixture."); return null;
            }
        }

        [Test]
        public void SequenceRunsNormalThenFinallyWithoutRewritingAstOrCreatingExtraRuns()
        {
            var normal = Sequence("normal", Action("first"), Action("second"));
            var h = new Harness(Plan(normal, Action("restore"))); var result = h.Drain();
            Assert.That(result.Effect, Is.EqualTo(FlowControlEffectKind.Completed));
            Assert.That(h.Actions.Select(a => a.NodeId), Is.EqualTo(new[] { "first", "second", "restore" }));
            Assert.That(h.Actions.Select(a => a.Id).Distinct().Count(), Is.EqualTo(3));
            Assert.That(h.Actions.All(a => a.Scope.RunId == "run" && a.Scope.CaseActivationId == "case-activation"), Is.True);
            Assert.That(normal.Children.Select(n => n.NodeId), Is.EqualTo(new[] { "first", "second" }));
        }





























        [Test]
        public void FinallyActionFailureDoesNotRequestRemainingFinallyBusinessWork()
        {
            var h = new Harness(Plan(Sequence("normal"), Sequence("finally", Action("fail"), Action("must-not-finish-native"))));
            var result = h.Drain(action: p => FlowStepStatus.Failed);
            Assert.That(result.Effect, Is.EqualTo(FlowControlEffectKind.Abandoned));
            Assert.That(h.Actions.Select(a => a.NodeId), Is.EqualTo(new[] { "fail" }));
        }




















    }
}
