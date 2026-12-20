using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        [Test]
        public async Task RevokedStorageWithoutPerformanceSamplesPreservesOriginalReason()
        {
            await WithFixture(async fixture => {
                fixture.Host.Settings = "{\"flowPerformanceDetails\":false}";
                fixture.Gate = new Gate(FlowStorageStage.BeforePrepare);
                try
                {
                    fixture.Start();
                    await fixture.Until(() => fixture.Gate.Reached.Task.IsCompleted, "Original acceptance writer suspended");
                    Assert.That(fixture.OriginalNativeTask().IsCompleted, Is.False);
                    var work = PrivateField<object>(fixture.Executor, "_suiteStorageWork");
                    var transaction = work.GetType().GetField("v2").GetValue(work);
                    Assert.That(PrivateField<long[]>(transaction, "PerformanceTicks"), Is.Null);
                    SetPrivate(transaction, "Revoked", 1);
                    var failure = Assert.Throws<InvalidOperationException>(() => InvokePrivate(fixture.Executor, "V2StorageAdmissionRefusal", transaction));
                    Assert.That(failure.Message, Does.StartWith("FLOW_V2_STORAGE_OWNER_REVOKED: reason=revoked").And.Contain("workId="));
                    Assert.That(failure.Message, Does.Not.Contain("freezeMs="));
                    Assert.That(fixture.ExecuteCalls, Is.Zero);
                }
                finally { fixture.Gate.Release(); }
            });
        }

        [Test]
        public async Task JournalKeepsOriginalIdentityWhenAcceptanceWriterFails()
        {
            await WithFixture(async fixture => {
                fixture.Gate = new Gate(FlowStorageStage.AfterWriteBeforeComplete);
                try
                {
                    fixture.Start();
                    var receipt = fixture.V2.StartReceipt;
                    await fixture.Until(() => fixture.Gate.Reached.Task.IsCompleted, "Suspend original acceptance writer");
                    Assert.That(fixture.OriginalNativeTask().IsCompleted, Is.False);
                    fixture.Gate.Released.TrySetException(new IOException("controlled acceptance writer failure"));
                    await fixture.Until(() => !fixture.StorageOwner.StorageWorkPending, "Original failed writer terminates");
                    var failure = fixture.Host.Journal.Single(item => item.eventType == "execution.error");
                    Assert.That(failure.operationId, Is.EqualTo(receipt.OperationId));
                    Assert.That(failure.suiteRunId, Is.EqualTo(receipt.SuiteRunId));
                    Assert.That(failure.diagnostic, Does.Contain("controlled acceptance writer failure"));
                    Assert.That(failure.errorCode, Is.EqualTo("FLOW_V2_STORAGE_UNVERIFIED"));
                    Assert.That(fixture.Host.Journal.Any(item => item.eventType == "suite.started" || item.eventType == "case.started"), Is.False);
                    Assert.That(fixture.ExecuteCalls, Is.Zero);
                    Assert.That(fixture.V2.StartReceipt.Status, Is.EqualTo(FlowStartStatus.Unverified));
                }
                finally { fixture.Gate.Release(); }
            });
        }

        [Test]
        public async Task JournalCannotPublishAcceptanceBeforeOriginalWriteTerminates()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                fixture.Gate = new Gate(FlowStorageStage.AfterWriteBeforeComplete);
                try
                {
                    fixture.Start();
                    await fixture.Until(() => fixture.Gate.Reached.Task.IsCompleted, "Suspend original acceptance write");
                    Assert.That(fixture.OriginalNativeTask().IsCompleted, Is.False);
                    Assert.That(fixture.Host.Journal, Is.Empty, "No accepted execution may be logged before owner adoption.");
                }
                finally { fixture.Gate.Release(); }
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Original acceptance and execution finish");
                Assert.That(fixture.Host.Journal.Count(item => item.eventType == "suite.started"), Is.EqualTo(1));
            });
        }

        private sealed partial class Host : IFlowJournalHost
        {
            internal readonly List<FlowJournalEvent> Journal = new();
            internal bool JournalThrows;
            public void WriteFlowJournal(FlowJournalEvent item)
            {
                RequireMainThread();
                if (JournalThrows) throw new IOException("controlled journal failure");
                Journal.Add(item);
            }
        }

        [Test]
        public async Task JournalObservesCommittedBoundariesAndCompactReports()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                fixture.Host.Settings = "{\"flowLogLevel\":\"Debug\",\"flowPerformanceDetails\":true}";
                fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Journal terminal evidence");
                var events = fixture.Host.Journal;
                foreach (string kind in new[] { "suite.started", "case.started", "step.started", "step.completed", "case.completed", "suite.completed" })
                    Assert.That(events.Count(item => item.eventType == kind), Is.EqualTo(1), kind);
                var performance = events.Where(item => item.eventType == "checkpoint.performance").ToArray();
                Assert.That(performance, Is.Not.Empty);
                Assert.That(performance.All(item => item.suiteRunId == fixture.Executor.SuiteState.suiteRunId
                    && item.operationId == fixture.Executor.SuiteState.operationId && !string.IsNullOrEmpty(item.commitId)), Is.True);
                Assert.That(performance.All(item => item.durationMs >= 0 && item.detail.Contains("readbackValidateMs=")
                    && item.detail.Contains("permitWaitMs=")), Is.True);
                var begin = events.Single(item => item.eventType == "step.started");
                var end = events.Single(item => item.eventType == "step.completed");
                Assert.That(begin.instanceId, Is.EqualTo(end.instanceId));
                Assert.That(begin.stepId, Is.EqualTo("fixture.phased"));
                Assert.That(begin.inputsJson, Is.Not.Null.And.Not.Empty);
                Assert.That(begin.commitId, Is.Not.Null.And.Not.Empty);
                Assert.That(end.outcome, Is.EqualTo("Succeeded"));
                Assert.That(events.IndexOf(begin), Is.LessThan(events.IndexOf(end)));
                string directory = fixture.Executor.SuiteState.reportDirectory;
                var names = await Task.Run(() => Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToArray());
                Assert.That(names, Does.Not.Contain("summary.json").And.Contain("journal.jsonl").And.Contain("plan.json").And.Contain("resources.jsonl").And.Contain("junit.xml").And.Contain("flow.log"));
                Assert.That(names.Count(name => name.StartsWith("report-") && name.EndsWith(".jsonl")), Is.EqualTo(1));
                Assert.That(names, Does.Not.Contain("suite-summary.json").And.Not.Contain("execution-checkpoint.json").And.Not.Contain("performance.csv"));
                Assert.That(names, Does.Not.Contain("report.txt").And.Not.Contain("timing.csv").And.Not.Contain("events.jsonl").And.Not.Contain("single_reports.md"));
            });
        }

        [Test]
        public async Task JournalFailureCannotChangeExecutionResult()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.Host.JournalThrows = true;
                fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Journal failures do not control execution");
                Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Succeeded"));
                Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
                Assert.That(fixture.Host.Failures.Any(item => item.Message == "controlled journal failure"), Is.True);
            });
        }

        [Test]
        public async Task ReturnedStepFailureReachesTheTerminalLogExactlyOnceWithItsCodeAndDetails()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.FailureTags.Add("action");
                fixture.ReturnedFailure = new FlowStepError {
                    code = "FIXTURE_BUSINESS_FAILURE", message = "typed text did not match", diagnostic = "assert_text receipt"
                };
                fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Returned failure was committed");
                var messages = fixture.Host.FailureMessages.Where(text => text.Contains("typed text did not match")).ToArray();
                Assert.That(messages.Length, Is.EqualTo(1));
                Assert.That(messages[0], Does.Contain("FIXTURE_BUSINESS_FAILURE").And.Contain("occurrence=").And.Contain("assert_text receipt"));
                Assert.That(fixture.Executor.SuiteState.caseRuns.Single().errorCode, Is.EqualTo("FIXTURE_BUSINESS_FAILURE"));
            });
        }

        [Test]
        public async Task JournalKeepsBusinessFailureAndCleanupEvidence()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.FailureTags.Add("action");
                fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Original failed case finalization");
                var events = fixture.Host.Journal;
                Assert.That(events.Any(item => item.eventType == "step.error" && !string.IsNullOrEmpty(item.errorCode)), Is.True);
                Assert.That(events.Single(item => item.eventType == "step.completed").outcome, Is.EqualTo("Failed"));
                Assert.That(events.Single(item => item.eventType == "suite.completed").outcome, Is.EqualTo("Failed"));
                Assert.That(events.Any(item => item.eventType == "step.cleanup"), Is.True);
                Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
            });
        }
    }
}
