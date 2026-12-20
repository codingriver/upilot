using System;
using System.Linq;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed class FlowHandoffDiagnosticTests
    {
        private static FlowStepSuiteRun Complete() => new() {
            suiteRunId = "original-suite", operationId = "original-operation", serviceLifecycleId = "original-lifetime",
            editorIdentity = "original-editor", terminal = true, stage = "Completed", status = "Failed", finishedAtUtcMs = 100,
            cleanupOutcome = "Verified", evidenceOutcome = "NotRequired", persistenceOutcome = "Verified", reportOutcome = "Written",
            artifacts = new[] { new FlowReportArtifact { kind = "suiteSummary" } }, cursor = 1,
            caseRuns = new[] { new FlowStepSuiteCaseResult { caseId = "original-case", runId = "original-child",
                finishedAtUtcMs = 90, cleanupOutcome = "NotRequired", evidenceOutcome = "Verified", reportOutcome = "Written", summarySha256 = "original-summary" } }
        };

        [Test]
        public void FailedBusinessWithVerifiedFinalizationPassesSnapshotChecksWithoutGrantingExecution()
        {
            var result = FlowHandoffTerminalChecks.Assess(Complete(), "original-commit", 42);
            Assert.That(result.terminalChecksSatisfied, Is.True);
            Assert.That(result.executionSafetySatisfied && result.checkpointIntegritySatisfied && result.reportCompletenessSatisfied, Is.True);
            Assert.That(result.issues, Is.Empty); Assert.That(result.predecessorStatus, Is.EqualTo("Failed"));
            Assert.That(result.predecessorCommitId, Is.EqualTo("original-commit")); Assert.That(result.predecessorRevision, Is.EqualTo(42));
            Assert.That(result.detail, Does.Contain("physical handoff verification is still required"));
        }

        [Test]
        public void TaskEvidenceAndBusinessCleanupRemainIncompleteWithoutBlockingExecutor()
        {
            var suite = Complete();
            suite.cleanupOutcome = suite.evidenceOutcome = suite.reportOutcome = "Unverified";
            suite.caseRuns[0].cleanupOutcome = suite.caseRuns[0].evidenceOutcome = "Unverified";
            suite.caseRuns[0].executionBlocker = "";
            var result = FlowHandoffTerminalChecks.Assess(suite, "commit", 2);
            Assert.That(result.terminalChecksSatisfied, Is.False);
            Assert.That(result.reportCompletenessSatisfied, Is.False);
            Assert.That(result.executionSafetySatisfied, Is.True);
            Assert.That(result.blocksSuccessor, Is.False);
        }

        [Test]
        public void ActualUnisolatedNativeResourceBlocksExecutorWithCaseIdentity()
        {
            var suite = Complete();
            suite.caseRuns[0].executionBlocker = "FLOW_EXECUTOR_RESOURCE_NOT_ISOLATED: resourceId=original-capture";
            var result = FlowHandoffTerminalChecks.Assess(suite, "commit", 2);
            Assert.That(result.blocksSuccessor, Is.True);
            Assert.That(result.issues.Single(item => item.category == "ExecutionSafety").caseRunId, Is.EqualTo("original-child"));
        }

        [Test]
        public void UnverifiedCurrentCheckpointStillBlocksExecutor()
        {
            var suite = Complete(); suite.persistenceOutcome = "Unverified";
            Assert.That(FlowHandoffTerminalChecks.Assess(suite, "commit", 2).blocksSuccessor, Is.True);
        }










    }
}
