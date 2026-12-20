using System;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowRuntimeCheckpointCodecTests
    {
        private static FlowSuiteCheckpointV2 Document(int protocol) => new() {
            storageFormatVersion = 2, phaseProtocolVersion = protocol,
            acceptedPlan = new FlowAcceptedPlanCheckpoint(), suite = new FlowStepSuiteRun { version = 2 },
            pause = protocol == 1 ? new FlowPauseCheckpoint { mode = "Running", commands = Array.Empty<FlowControlCommandCheckpoint>() } : null,
            activeChild = new FlowRunCheckpointV2 { storageFormatVersion = 2, header = new FlowStepRun { version = 2 },
                control = new FlowControlCheckpoint { storageFormatVersion = 1 },
                actionRuntime = protocol == 1 ? Array.Empty<FlowActionRuntimeCheckpoint>() : null,
                phaseReceipts = protocol == 1 ? Array.Empty<FlowPhaseCheckpoint>() : null,
                resourceReceipts = protocol == 1 ? Array.Empty<FlowResourceCheckpoint>() : null }
        };
        private static Exception Reject(string json)
        {
            try { new FlowV2PersistenceCodec().DeserializeSuiteCheckpoint(json); }
            catch (Exception exception) when (exception is FormatException || exception is InvalidDataException) { return exception; }
            Assert.Fail("Malformed closed runtime shape was accepted."); return null;
        }



        [Test]
        public void RuntimeShapeRoundtripsAllClosedReceiptFieldsWithoutSharedResultCopies()
        {
            var codec = new FlowV2PersistenceCodec(); var document = Document(1);
            document.activeChild.consolePolicyJson = "{\"originalPolicyEvidence\":true}";
            document.activeChild.actionRuntime = new[] { new FlowActionRuntimeCheckpoint { recordIndex = 3, occurrenceId = "occurrence",
                executeDispatched = true, executeObserved = true, cancelDispatched = true, cancelObserved = true, observationRevision = 7, plannedObservationRevision = 6 } };
            document.activeChild.phaseReceipts = new[] { new FlowPhaseCheckpoint { recordIndex = 3, occurrenceId = "occurrence", ticketId = "ticket",
                phaseKey = "phase", operation = "observe", payloadJson = "{}", purpose = "Business", state = "Observed", ordinal = 2, deadlineUtcMs = long.MaxValue } };
            document.activeChild.resourceReceipts = new[] { new FlowResourceCheckpoint { recordIndex = 3, instanceId = "occurrence", resourceId = "resource",
                kind = "Snapshot", operation = "Verify", state = "Observed", errorCode = "ORIGINAL_RESOURCE_DIAGNOSTIC", ownedFactsJson = "{}", payloadJson = "{\"originalRequest\":true}", ticketId = "resource-ticket", terminal = true, verified = true, deadlineUtcMs = long.MaxValue } };
            string json = codec.SerializeSuiteCheckpoint(document, false); var copy = codec.DeserializeSuiteCheckpoint(json);
            Assert.That(copy.phaseProtocolVersion, Is.EqualTo(1)); Assert.That(copy.activeChild.actionRuntime[0].observationRevision, Is.EqualTo(7));
            Assert.That(copy.activeChild.actionRuntime[0].executeObserved, Is.True); Assert.That(copy.activeChild.actionRuntime[0].cancelObserved, Is.True);
            Assert.That(copy.activeChild.phaseReceipts[0].deadlineUtcMs, Is.EqualTo(long.MaxValue)); Assert.That(copy.activeChild.resourceReceipts[0].verified, Is.True);
            Assert.That(copy.activeChild.resourceReceipts[0].errorCode, Is.EqualTo("ORIGINAL_RESOURCE_DIAGNOSTIC"));
            Assert.That(copy.activeChild.consolePolicyJson, Is.EqualTo(document.activeChild.consolePolicyJson));
            Assert.That(copy.activeChild.actionRuntime[0], Is.Not.SameAs(document.activeChild.actionRuntime[0]));
            Assert.That(codec.SerializeSuiteCheckpoint(copy, false), Is.EqualTo(json));
        }












    }
}
