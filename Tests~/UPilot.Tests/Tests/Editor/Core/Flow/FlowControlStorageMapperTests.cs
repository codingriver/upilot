using System;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowControlStorageMapperTests
    {
        private static FlowAction Action(string id) => new(id, "fixture", "Fixture, Tests", "mvid",
            "{}", "json", "{}", "{}", 1000, 1000, 10, false);
        private static FlowSequence Sequence(string id, params FlowNode[] children) => new(id, children, 10000);
        private static FlowPlan Plan(FlowNode normal, FlowNode final = null) => new("fixture",
            new[] { new FlowCase("case", "{}", "{}", normal, final ?? Sequence("finally"), 100000) },
            new FlowSuite(new[] { new FlowCaseSelection("row", "case", "{}", 100000) }),
            "{}", "{}", "{}", 1000000, 100000, "{}", "frozen-hash");
        private sealed class Harness
        {
            internal readonly FlowPlan Plan;
            internal readonly FlowControlReducer Reducer;
            internal FlowControlState State;
            internal Harness(FlowPlan plan, FlowControlState state = null)
            {
                Plan = plan; Reducer = new FlowControlReducer(plan);
                State = state ?? new FlowControlState(plan.PlanHash, "run", "row", "case", "activation");
            }
            internal FlowControlReduction Next(FlowControlActionCompletion completion = null,
                FlowControlPredicateEvidence predicate = null, string hard = "")
            {
                var tokens = Enumerable.Range(0, FlowPlanCompiler.MaxTransitionsPerTick)
                    .Select(i => new FlowControlIdentityToken(State.NextOrdinal + i, "activation/id/" + (State.NextOrdinal + i)));
                var result = Reducer.Reduce(State, new FlowControlFacts(State.Revision, tokens, completion, predicate,
                    hardFinallyFailureOccurrenceId: hard));
                State = result.State; return result;
            }
            internal FlowControlReduction Complete(FlowControlRequest request) => Next(new FlowControlActionCompletion(
                request.Id, FlowStepStatus.Succeeded, true, true, true));
        }
        private static FlowControlState RoundTrip(FlowPlan plan, FlowControlState state)
        {
            var fields = FlowControlStorageMapper.ToCheckpoint(plan, state);
            // Exercise the production field-only persistence graph policy, not the get-only model.
            var graph = FlowDtoGraph.Copy(fields, FlowPersistenceDtoPolicy.Instance);
            return FlowControlStorageMapper.FromCheckpoint(plan, graph);
        }
        private static FlowControlPredicateEvidence Evidence(FlowControlRequest request, bool value) =>
            new(request.Id, request.NodeId, request.Scope, new FlowPredicateResult(value, "", "", null,
                Array.Empty<FlowPredicateOperandEvidence>()));









        [Test]
        public void CheckpointAndRestoredStateDoNotShareMutableFieldGraphs()
        {
            var h = new Harness(Plan(Action("first"))); h.Next();
            var fields = FlowControlStorageMapper.ToCheckpoint(h.Plan, h.State);
            var copied = FlowDtoGraph.Copy(fields, FlowPersistenceDtoPolicy.Instance);
            var restored = FlowControlStorageMapper.FromCheckpoint(h.Plan, copied);
            fields.frames[0].nodeId = "corrupt-original";
            copied.frames[0].nodeId = "corrupt-copy"; copied.frames = Array.Empty<FlowControlFrameCheckpoint>();
            Assert.That(h.State.Frames.Single().NodeId, Is.EqualTo("first"));
            Assert.That(restored.Frames.Single().NodeId, Is.EqualTo("first"));
            Assert.That(new Harness(h.Plan, restored).Next().Effect, Is.EqualTo(FlowControlEffectKind.Waiting));
        }




    }
}
