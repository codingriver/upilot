using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        // All execution goes through the original Core callbacks and original writer.
        // The wrapper adds one real committed Cleanup phase for this controlled body.
        private sealed class LoopCleanupPhasedStep : IFlowPhasedStep
        {
            private readonly Fixture _fixture;
            private readonly PhasedStep _business;
            private readonly Action<FlowCommittedPhase> _cleanupEffect;
            internal LoopCleanupPhasedStep(Fixture fixture, bool readOnly, Action<FlowCommittedPhase> cleanupEffect)
            { _fixture = fixture; _business = new PhasedStep(fixture, readOnly); _cleanupEffect = cleanupEffect; }
            public string Validate(string run, string instance, string context, string arguments) => _business.Validate(run, instance, context, arguments);
            public void Execute(string run, string instance, string context, string arguments) => _business.Execute(run, instance, context, arguments);
            public string Poll(string run, string instance, string context, string arguments) => _business.Poll(run, instance, context, arguments);
            public string GetError(string run, string instance, string context, string error, string arguments) => _business.GetError(run, instance, context, error, arguments);
            public void Cancel(string run, string instance, string context, string arguments) => _business.Cancel(run, instance, context, arguments);
            public string Restore(string run, string instance, string context, string arguments) => _business.Restore(run, instance, context, arguments);
            public string Cleanup(string run, string instance, string context, string arguments)
            {
                if (Tag(arguments) != "body") return _business.Cleanup(run, instance, context, arguments);
                _fixture.Host.RequireMainThread(); _fixture.CleanupCalls++;
                var done = FlowJsonSchema.Property(FlowJsonCodec.ParseObject(FlowStepContextJson.Checkpoint(context)), "loopCleanupDone");
                if (done?.Value == "true") return "{\"status\":\"Succeeded\"}";
                _fixture.V2.RequestPhase(run, instance, new FlowPhaseRequest("loop-cleanup-once", "fixture.loop-cleanup", purpose: FlowPhasePurpose.Cleanup));
                return "{\"status\":\"Running\"}";
            }
            public void ExecuteCommittedPhase(FlowCommittedPhase phase)
            {
                if (phase.Purpose == FlowPhasePurpose.Business) { _business.ExecuteCommittedPhase(phase); return; }
                _fixture.Host.RequireMainThread();
                Assert.That(phase.Purpose, Is.EqualTo(FlowPhasePurpose.Cleanup));
                Assert.That(phase.Operation, Is.EqualTo("fixture.loop-cleanup"));
                _cleanupEffect(phase);
                _fixture.Executor.SaveCheckpoint(phase.RunId, phase.InstanceId, "{\"done\":true,\"loopCleanupDone\":true}");
            }
        }

        private static string TimedLoop(string id, long timeout, string body) => "{\"kind\":\"BoundedLoop\",\"nodeId\":\"" + id
            + "\",\"maxIterations\":1,\"timeoutMs\":" + timeout.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ",\"predicate\":" + Compare("{\"literal\":true}", "{\"literal\":true}") + ",\"body\":" + body + "}";

        private static void RequireValidLoopParent(FlowSuiteCheckpointV2 parent)
        {
            var validation = FlowV2CheckpointValidator.ValidateSuite(parent);
            Assert.That(validation.StructurallyValid, Is.True, validation.Exception?.ToString());
        }






    }
}
