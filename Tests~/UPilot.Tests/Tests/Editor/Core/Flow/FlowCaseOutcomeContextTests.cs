using System;
using System.Collections.Generic;
using NUnit.Framework;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowCaseOutcomeContextTests
    {
        private static FlowRunCheckpointV2 Child(FlowStepStatus outcome, string error = "") => new FlowRunCheckpointV2 {
            header = new FlowStepRun { runId = "original-child", operationId = "original-operation", cursor = 1,
                error = string.IsNullOrEmpty(error) ? null : new FlowStepError { code = error },
                steps = new List<FlowStepRecord> {
                    new FlowStepRecord { instanceId = "original-normal", stage = "Completed", outcome = outcome, finishedAtUtcMs = 100,
                        error = new FlowStepError { code = "original-failure" } },
                    new FlowStepRecord { instanceId = "original-finally", stage = "Executing", outcome = FlowStepStatus.Running } } },
            control = new FlowControlCheckpoint { phase = "Finally" },
            occurrences = new[] { new FlowOccurrenceCheckpoint { recordIndex = 0, phase = "Normal", nodeId = "normal" },
                new FlowOccurrenceCheckpoint { recordIndex = 1, phase = "Finally", nodeId = "evidence" } } };
        private static string Field(string json, string name) => FlowJsonSchema.Property(
            FlowJsonSchema.Property(FlowJsonCodec.ParseObject(json), "caseExecution"), name)?.Value;
        [Test]
        public void FailureContextKeepsOriginalIdentitiesAndDetachedCommittedFailures()
        {
            var child = Child(FlowStepStatus.Failed, "original-failure");
            string detached = FlowCaseOutcomeContextJson.Append("{\"shared\":{}}", child);
            Assert.That(Field(detached, "runId"), Is.EqualTo("original-child"));
            Assert.That(Field(detached, "operationId"), Is.EqualTo("original-operation"));
            Assert.That(Field(detached, "instanceId"), Is.EqualTo("original-finally"));
            Assert.That(Field(detached, "normalFailed"), Is.EqualTo("true"));
            Assert.That(detached, Does.Contain("original-normal"));
            child.header.steps[0].outcome = FlowStepStatus.Succeeded;
            Assert.That(Field(detached, "normalFailed"), Is.EqualTo("true"), "The published JSON cannot become a writable outcome mirror.");
            Assert.That(child.header.cursor, Is.EqualTo(1));
        }



    }
}
