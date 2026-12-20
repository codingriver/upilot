using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowControlStateValidationTests
    {
        private static FlowAction Action(string id) => new(id, "step", "Fixture.Step, Tests", "revision", "{}", "json", "{}", "{}", 1000, 1000, 10, false);
        private static FlowSequence Seq(string id, params FlowNode[] nodes) => new(id, nodes, 10000);
        private static FlowPlan Plan() => new("state", new[] { new FlowCase("case", "{}", "{}",
            Seq("normal", Action("normal-action"), new FlowIf("normal-if", "{}", Seq("normal-yes"), null, 0),
                new FlowBoundedLoop("normal-loop", 2, "{}", null, Seq("normal-body"), 0)),
            Seq("finally", Action("finally-action"), new FlowIf("finally-if", "{}", Seq("finally-yes"), null, 0),
                new FlowBoundedLoop("finally-loop", 2, "{}", null, Seq("finally-body"), 0)), 100000) },
            new FlowSuite(new[] { new FlowCaseSelection("row", "case", "{}", 100000) }), "{}", "{}", "{}", 1000000, 100000, "{}", "hash");
        private static FlowControlFrame[] ActionBoundary(bool final = false)
        {
            string prefix = final ? "finally" : "normal";
            return new[] { new FlowControlFrame(prefix, prefix + "-root-id", "case-activation", FlowControlStage.SequenceNext, 1),
                new FlowControlFrame(prefix + "-action", prefix + "-action-id", prefix + "-root-id", FlowControlStage.WaitingAction) };
        }
        private static FlowControlFrame[] PredicateBoundary(bool final = false)
        {
            string prefix = final ? "finally" : "normal";
            return new[] { new FlowControlFrame(prefix, prefix + "-root-id", "case-activation", FlowControlStage.SequenceNext, 2),
                new FlowControlFrame(prefix + "-if", prefix + "-if-id", prefix + "-root-id", FlowControlStage.PredicatePending) };
        }
        private static FlowControlState State(FlowControlPhase phase = FlowControlPhase.Finally, bool started = false,
            IEnumerable<FlowControlFrame> frames = null, IEnumerable<FlowControlAbandonment> abandoned = null,
            string action = "", string predicate = "", long ordinal = 20)
            => new("hash", "run", "row", "case", "case-activation", 7, ordinal, phase, started, frames, action, predicate, abandoned);
        private static FlowControlReduction Check(FlowControlState state) => new FlowControlReducer(Plan())
            .Reduce(state, new FlowControlFacts(state.Revision, paused: true), 0);
        private static void Blocked(FlowControlState state, string code)
        {
            FlowControlReduction result = null;
            Assert.DoesNotThrow(() => result = Check(state));
            Assert.That(result.Effect, Is.EqualTo(FlowControlEffectKind.Blocked)); Assert.That(result.ErrorCode, Is.EqualTo(code));
            Assert.That(result.State, Is.SameAs(state)); Assert.That(result.Transitions, Is.Zero); Assert.That(result.Request, Is.Null);
        }























        [Test]
        public void CompletedRequiresItsFinallyCompletionMarker()
            => Blocked(State(FlowControlPhase.Completed), "FLOW_CONTROL_COMPLETED_STATE");
















    }
}
