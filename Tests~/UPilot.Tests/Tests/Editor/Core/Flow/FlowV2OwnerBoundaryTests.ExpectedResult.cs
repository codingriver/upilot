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
        private sealed partial class Host : IFlowScopedDiagnosticHost
        {
            public FlowDiagnosticLevel ProjectLogLevel => FlowDiagnosticLevel.Info;
            internal readonly System.Collections.Generic.List<(FlowDiagnosticLevel Level, string Message)> Diagnostics = new();
            internal Action OnExpectedStep;
            public void WriteFlowDiagnostic(FlowDiagnosticLevel level, FlowDiagnosticLevel minimum, string category,
                string message, Exception exception, string scope, bool terminal)
            {
                RequireMainThread();
                Diagnostics.Add((level, message));
                if (level >= FlowDiagnosticLevel.Error) ReportFailure(category, message, exception, scope, terminal);
                if (message.StartsWith("预期错误已命中", StringComparison.Ordinal)) OnExpectedStep?.Invoke();
            }
        }

        [TestCase("Debug", true)]
        [TestCase("Info", true)]
        [TestCase("Warning", false)]
        [TestCase("Error", false)]
        [TestCase("Exception", false)]
        public async Task ExpectedRejectionIsImmediateAndPreservesTheRawJournal(string level, bool visible)
        {
            const string code = "FIXTURE_BUSINESS_FAILURE";
            await WithFixture(async fixture => {
                fixture.Host.Settings = "{\"projectLogLevel\":\"" + level + "\"}";
                fixture.FailureTags.Add("action");
                fixture.ReturnedFailure = new FlowStepError { code = code, message = "controlled rejection", diagnostic = "receipt" };
                int cleanupAtHit = -1;
                fixture.Host.OnExpectedStep = () => cleanupAtHit = fixture.CleanupCalls;
                FlowCommittedPhase phase = null;
                fixture.AfterCommittedPhase = value => phase = value;
                fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "negative diagnostic");
                Assert.That(phase.ExpectedBusinessErrorCodes, Does.Contain(code));
                Assert.That(cleanupAtHit, Is.EqualTo(visible ? 0 : -1));
                Assert.That(fixture.CleanupCalls, Is.EqualTo(1));
                var diagnostics = fixture.Host.Diagnostics;
                Assert.That(diagnostics.Count(item => item.Level == FlowDiagnosticLevel.Info && item.Message.Contains("controlled rejection")),
                    Is.EqualTo(visible ? 1 : 0));
                Assert.That(diagnostics.Count(item => item.Level == FlowDiagnosticLevel.Info && item.Message.StartsWith("用例通过")),
                    Is.EqualTo(visible ? 1 : 0));
                Assert.That(diagnostics.Any(item => item.Level >= FlowDiagnosticLevel.Warning), Is.False);
                var raw = fixture.Host.Journal.Single(item => item.eventType == "execution.error");
                Assert.That(raw.level, Is.EqualTo("ERROR"));
                Assert.That(raw.minimumLevel, Is.EqualTo(level));
                Assert.That(raw.detail, Does.Contain("receipt"));
                Assert.That(fixture.Host.Journal.Single(item => item.eventType == "step.completed").outcome, Is.EqualTo("Failed"));
                var accepted = fixture.Host.Journal.Single(item => item.eventType == "case.expected_failure_matched");
                Assert.That(accepted.level, Is.EqualTo("INFO"));
                Assert.That(accepted.runId, Is.EqualTo(raw.runId));
                Assert.That(fixture.Executor.SuiteState.caseRuns.Single().expectedFailureMatched, Is.True);
            }, ExpectResult(Request, null, code));
        }

        [Test]
        public async Task ExpectedFailureDoesNotMarkSuccessfulFinallyAsAnError()
        {
            string source = PlanRequest(Case("case", Sequence("normal", ActionNode("reject")), Sequence("finally", ActionNode("release"))));
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                fixture.FailureTags.Add("reject");
                fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "successful Finally");
                var journal = fixture.Host.Journal;
                Assert.That(journal.Single(item => item.eventType == "step.error").level, Is.EqualTo("ERROR"));
                Assert.That(journal.Single(item => item.eventType == "case.completed").level, Is.EqualTo("ERROR"));
                Assert.That(journal.Single(item => item.eventType == "step.completed" && item.nodeId == "release").outcome, Is.EqualTo("Succeeded"));
                Assert.That(journal.Where(item => item.nodeId == "release" || item.eventType == "case.phase" || item.eventType == "step.cleanup")
                    .All(item => item.level == "DEBUG" && string.IsNullOrEmpty(item.errorCode)), Is.True);
                Assert.That(fixture.Executor.SuiteState.caseRuns.Single().expectedFailureMatched, Is.True);
            }, ExpectResult(source, null, "FIXTURE_BUSINESS_FAILURE"));
        }

        [TestCase("STEP_TIMEOUT")]
        [TestCase("FLOW_WORKSPACE_IO_UNVERIFIED")]
        [TestCase("STEP_RESOURCE_OPERATION_FAILED")]
        public void DeclaredTechnicalFaultsKeepTheirOriginalSeverity(string code)
        {
            Assert.That(FlowBusinessDiagnostic.Matches(new[] { code }, code, null), Is.False);
            Assert.That(FlowBusinessDiagnostic.Matches(new[] { code }, code, new FlowStepException(code, "technical failure")), Is.False);
        }

        [Test]
        public async Task DeclaringWrappedFailureDoesNotHideOriginalException()
        {
            await WithFixture(async fixture => {
                var error = new FlowStepException("FIXTURE_BUSINESS_FAILURE", "wrapped", new IOException("original IO failure"));
                fixture.AfterEffect = () => throw error;
                fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "wrapped failure");
                Assert.That(fixture.Host.Failures.Count(item => ReferenceEquals(item, error)), Is.EqualTo(1));
                Assert.That(fixture.Host.Diagnostics.Any(item => item.Message.StartsWith("预期错误已命中")), Is.False);
            }, ExpectResult(Request, null, "FIXTURE_BUSINESS_FAILURE"));
        }

        private static string ExpectResult(string request, string expected, string code, long caseTimeout = 0)
        {
            var root = FlowJsonCodec.ParseObject(request);
            var definition = FlowJsonSchema.Property(root, "caseDefinitions").Elements().First();
            if (expected != null) FlowJsonCodec.SetProperty(definition, "expectedResult", FlowJsonCodec.ParseJson("\"" + expected + "\""));
            if (code != null) FlowJsonCodec.SetProperty(definition, "expectedErrorCodes", FlowJsonCodec.ParseJson("[\"" + code.Replace("|", "\",\"") + "\"]"));
            if (caseTimeout > 0) FlowJsonCodec.SetProperty(definition, "caseTimeoutMs", FlowJsonCodec.ParseJson(caseTimeout.ToString()));
            return FlowJsonCodec.WriteJson(root);
        }

        [TestCase("Failed", "FIXTURE_BUSINESS_FAILURE", true, true)]
        [TestCase("Failed", "FIXTURE_BUSINESS_FAILURE", false, false)]
        [TestCase("Failed", "OTHER_FAILURE", true, false)]
        [TestCase("Succeeded", null, true, false)]
        [TestCase("Succeeded", null, false, false)]
        [TestCase(null, "FIXTURE_BUSINESS_FAILURE", true, true)]
        public async Task ExpectedCaseResultPreservesOriginalAndControlsBatch(string expected, string code, bool fail, bool matched)
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                if (fail) fixture.FailureTags.Add("action");
                var batch = Batch(fixture, firstPrepared: true); batch.items = batch.items.Take(1).ToArray();
                var owner = (IFlowSourceBatchExecutor)fixture.Executor;
                owner.StartSourceBatch(batch);
                await fixture.Until(() => owner.SourceBatch.terminal && owner.SourceBatch.reportOutcome == "Written", "expected Case batch report");
                var suite = fixture.Executor.SuiteState;
                var row = suite.caseRuns.Single();
                string raw = fail ? "Failed" : "Succeeded";
                string result = matched ? "Succeeded" : fail || code != null ? "Failed" : "Succeeded";
                Assert.That(row.originalStatus, Is.EqualTo(raw));
                Assert.That(row.businessOutcome, Is.EqualTo(raw));
                Assert.That(row.expectedFailureMatched, Is.EqualTo(matched));
                Assert.That(row.status, Is.EqualTo(result));
                Assert.That(suite.status, Is.EqualTo(result));
                Assert.That(owner.SourceBatch.status == "Failed", Is.EqualTo(result == "Failed"));
                Assert.That(row.cleanupOutcome, Is.EqualTo("Verified"));
                Assert.That(row.reportOutcome, Is.EqualTo("Written"));
                Assert.That(fixture.Effects, Is.EqualTo(1));
                if (matched) { Assert.That(row.faults.Select(item => item.code), Does.Contain(code)); Assert.That(owner.SourceBatch.items[0].faults, Is.Empty); }
                if (!fail && code != null)
                {
                    Assert.That(row.errorCode, Is.EqualTo("SUITE_EXPECTED_FAILURE_NOT_OBSERVED"));
                    Assert.That(fixture.Host.Diagnostics.Count(item => item.Level == FlowDiagnosticLevel.Error
                        && item.Message.StartsWith(row.errorCode)), Is.EqualTo(1));
                }
                if (fail) Assert.That(fixture.Host.Diagnostics.Count(item => item.Level == FlowDiagnosticLevel.Error
                    && item.Message.StartsWith("FIXTURE_BUSINESS_FAILURE")), Is.EqualTo(matched ? 0 : 1));
                string path = Path.Combine(fixture.StorePath + ".suite.history", suite.suiteRunId, row.runId + ".json");
                var archive = await Task.Run(() => new FlowCheckpointFileStore(path).Read(fixture.CheckReadBudget)
                    .Decode(fixture.DirectoryPath, fixture.CheckReadBudget));
                Assert.That(archive.activeChild.header.status, Is.EqualTo(raw));
                Assert.That(archive.activeChild.header.steps.Single().outcome.ToString(), Is.EqualTo(raw));
            }, ExpectResult(Request, expected, code));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ExpectedNormalTimeoutPassesOnlyAfterOriginalCleanup(bool caseTimeout)
        {
            string code = caseTimeout ? "FLOW_CASE_TIMEOUT" : "STEP_TIMEOUT";
            await WithFixture(async fixture => {
                fixture.Start();
                await fixture.Until(() => fixture.PollCalls > 0 && !fixture.StorageOwner.StorageWorkPending, "original action returned Running");
                long deadline = caseTimeout ? (long)typeof(FlowStepExecutor).GetProperty("V2NormalDeadline", Private).GetValue(fixture.Executor)
                    : OriginalActionDeadline(fixture);
                fixture.AdvanceClock(deadline - fixture.Now);
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "original normal timeout finalization");
                var row = fixture.Executor.SuiteState.caseRuns.Single();
                Assert.That(row.originalStatus, Is.EqualTo("TimedOut"));
                Assert.That(row.status, Is.EqualTo("Succeeded"));
                Assert.That(row.expectedFailureMatched, Is.True);
                Assert.That(row.errorCode, Is.EqualTo(code));
                Assert.That(row.cleanupOutcome, Is.EqualTo("Verified"));
                Assert.That(row.reportOutcome, Is.EqualTo("Written"));
                Assert.That(fixture.CleanupCalls, Is.GreaterThan(0));
                Assert.That(fixture.Effects, Is.EqualTo(1));
                Assert.That(row.faults.Select(item => item.code), Does.Contain(code));
            }, ExpectResult(Request.Replace("\"arguments\":{}", "\"arguments\":{},\"pollIntervalMs\":100"),
                null, code, caseTimeout ? 1000 : 0));
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task ExpectedErrorsRequireEveryCleanupAndFinallyFault(bool hardFinally, bool match)
        {
            string source = Request;
            if (hardFinally)
            {
                string action = ActionNode("restore");
                action = action.Insert(action.Length - 1, ",\"timeoutMs\":1000,\"pollIntervalMs\":100");
                source = PlanRequest(Case("case", Sequence("normal"), Sequence("finally", action, ActionNode("must-skip"))));
            }
            await WithFixture(async fixture => {
                if (!hardFinally)
                {
                    fixture.FailureTags.Add("action"); fixture.CleanupRunningTags.Add("action");
                    fixture.Host.CallbackEntering = core => {
                        if (fixture.CleanupCalls == 0) return;
                        var draft = typeof(FlowStepExecutor).GetField("_v2Callback", Private).GetValue(core);
                        if ((string)draft.GetType().GetField("Purpose", Private).GetValue(draft) != "Cleanup") return;
                        fixture.Host.CallbackEntering = null;
                        fixture.AdvanceClock(OriginalActionDeadline(fixture) - fixture.Now);
                    };
                }
                fixture.Start();
                if (hardFinally)
                {
                    await fixture.Until(() => fixture.PollCalls > 0 && !fixture.StorageOwner.StorageWorkPending, "Finally action returned Running");
                    fixture.AdvanceClock(OriginalActionDeadline(fixture) - fixture.Now);
                }
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "bounded negative cleanup");
                var row = fixture.Executor.SuiteState.caseRuns.Single();
                Assert.That(row.expectedFailureMatched, Is.EqualTo(match));
                Assert.That(row.status == "Succeeded", Is.EqualTo(match));
                Assert.That(row.cleanupOutcome, Is.EqualTo("Unverified"));
                if (!hardFinally)
                {
                    Assert.That(row.faults.Select(item => item.code), Does.Contain("STEP_CLEANUP_TIMEOUT"));
                    Assert.That(fixture.Host.Diagnostics.Count(item => item.Level == FlowDiagnosticLevel.Info
                        && item.Message.StartsWith("预期错误已命中")), Is.EqualTo(1));
                    Assert.That(fixture.Host.Diagnostics.Count(item => item.Level == FlowDiagnosticLevel.Error
                        && item.Message.StartsWith("STEP_CLEANUP_TIMEOUT")), Is.EqualTo(1));
                }
                Assert.That(fixture.Effects, Is.EqualTo(1), "No later Finally business callback may execute.");
                if (match) { Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Succeeded")); Assert.That(row.faults, Is.Not.Empty); }
            }, ExpectResult(source, null, hardFinally ? match ? "STEP_TIMEOUT" : "OTHER_FAILURE"
                : match ? "FIXTURE_BUSINESS_FAILURE|STEP_CLEANUP_TIMEOUT" : "FIXTURE_BUSINESS_FAILURE"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ExpectedErrorsMatchDeclaredCallbackExceptionOnly(bool match)
        {
            await WithFixture(async fixture => {
                fixture.AfterEffect = () => throw new FlowStepException("FIXTURE_BUSINESS_FAILURE", "unexpected callback exception");
                fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "original unexpected exception");
                var row = fixture.Executor.SuiteState.caseRuns.Single();
                Assert.That(row.errorCode, Is.EqualTo("FIXTURE_BUSINESS_FAILURE"));
                Assert.That(fixture.Host.Diagnostics.Single(item => item.Message.Contains("unexpected callback exception")).Level,
                    Is.EqualTo(match ? FlowDiagnosticLevel.Info : FlowDiagnosticLevel.Exception));
                Assert.That(row.status, Is.EqualTo(match ? "Succeeded" : "Failed"));
                Assert.That(row.expectedFailureMatched, Is.EqualTo(match));
            }, ExpectResult(Request, null, match ? "FIXTURE_BUSINESS_FAILURE" : "OTHER_FAILURE"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ExpectedFinallyTotalTimeoutKeepsHardStopAndOriginalBudget(bool match)
        {
            string action = ActionNode("restore");
            action = action.Insert(action.Length - 1, ",\"pollIntervalMs\":100");
            string source = PlanRequest(Case("case", Sequence("normal"), Sequence("finally", action, ActionNode("must-skip"))));
            await WithFixture(async fixture => {
                fixture.Start();
                await fixture.Until(() => fixture.PollCalls > 0 && !fixture.StorageOwner.StorageWorkPending, "Finally running before total deadline");
                long deadline = SnapshotParent(fixture).activeChild.header.finallyDeadlineUtcMs;
                fixture.AdvanceClock(deadline - fixture.Now);
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "original hard-stop report");
                var suite = fixture.Executor.SuiteState;
                var row = suite.caseRuns.Single();
                Assert.That(row.originalStatus, Is.EqualTo("TimedOut"));
                Assert.That(row.expectedFailureMatched, Is.EqualTo(match));
                Assert.That(suite.status, Is.EqualTo(match ? "Succeeded" : "TimedOut"));
                Assert.That(row.cleanupOutcome, Is.EqualTo("Unverified"));
                Assert.That(row.evidenceOutcome, Is.EqualTo("Unverified"));
                Assert.That(suite.reportOutcome, Is.EqualTo("Written"));
                Assert.That(fixture.Effects, Is.EqualTo(1), "Matching never resumes the skipped Finally action.");
                Assert.That((bool)typeof(FlowStepExecutor).GetField("_v2SafetyStop", Private).GetValue(fixture.Executor), Is.True);
            }, ExpectResult(source, null, match ? "FLOW_FINALLY_TIMEOUT" : "STEP_TIMEOUT"));
        }

        [Test]
        public async Task ExpectedErrorsNeverConvertUserCancellation()
        {
            await WithFixture(async fixture => {
                fixture.Start();
                await fixture.Until(() => fixture.PollCalls > 0 && !fixture.StorageOwner.StorageWorkPending, "running before user cancellation");
                fixture.Executor.RequestCancel();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "original cancellation cleanup");
                Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Canceled"));
                Assert.That(fixture.Executor.SuiteState.caseRuns.Single().expectedFailureMatched, Is.False);
            }, ExpectResult(Request.Replace("\"arguments\":{}", "\"arguments\":{},\"pollIntervalMs\":100"), null, "STEP_CANCELED|SUITE_CANCELED"));
        }

        [Test]
        public async Task ExpectedTimeoutCannotHideUnverifiedSnapshotEvidence()
        {
            await WithFixture(async fixture => {
                fixture.RequestedNativeKind = FlowNativeResourceKind.Snapshot;
                fixture.Host.Resources.Enabled = fixture.Host.Resources.EnableAsyncSnapshot =
                    fixture.Host.Resources.EnableSnapshotLifecycle = true;
                fixture.Gate = new Gate(FlowStorageStage.PreparedBeforePermit);
                fixture.StorageOwner.StorageStageGate = stage => fixture.Host.Resources.SnapshotVerifyCalls > 0
                    ? fixture.Gate.Observe(stage) : Task.CompletedTask;
                fixture.Start();
                await fixture.Until(() => fixture.Host.Resources.NativeStarted.Task.IsCompleted, "Suspend original Snapshot capture");
                Assert.That(fixture.Host.Resources.OriginalAsyncTask.IsCompleted, Is.False);
                fixture.Host.Resources.ReleaseNative();
                await fixture.Until(() => fixture.Gate.Reached.Task.IsCompleted, "Suspend original Verify worker before persistence permit");
                var worker = fixture.OriginalNativeTask();
                var receipt = SnapshotReceipt(fixture);
                string ticket = receipt.ticketId;
                long deadline = receipt.deadlineUtcMs;
                Assert.That(receipt.operation, Is.EqualTo("Verify"));
                Assert.That(worker.IsCompleted, Is.False);
                fixture.AdvanceClock(deadline - fixture.Now);
                await fixture.Pump(2);
                Assert.That(worker.IsCompleted, Is.False);
                var fence = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                Assert.That(fence.storageFailed, Is.True);
                Assert.That(fence.taskTermination.code, Is.EqualTo("FLOW_V2_STORAGE_TIMEOUT"));
                Assert.That(receipt.ticketId, Is.EqualTo(ticket));
                Assert.That(receipt.deadlineUtcMs, Is.EqualTo(deadline));
                Assert.That(receipt.verified, Is.False);
                fixture.Gate.Release();
                await fixture.Until(() => worker.IsCompleted, "Observe expired original Verify worker termination");
                Assert.That(worker.IsCompleted, Is.True);
                Assert.That(SnapshotParent(fixture).activeChild, Is.Null, "The terminated child must not adopt the late Verify result.");
                Assert.That(fixture.Executor.SuiteState.caseRuns.Any(row => row.expectedFailureMatched), Is.False);
                Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("TimedOut"));
                Assert.That(fixture.Executor.SuiteState.evidenceOutcome, Is.EqualTo("Unverified"));
                Assert.That(fixture.Executor.SuiteState.reportOutcome, Is.EqualTo("Unverified"));
                await fixture.Pump(3);
                Assert.That(fixture.Host.Resources.SnapshotVerifyCalls, Is.EqualTo(1));
                Assert.That(fixture.Host.Resources.SnapshotReleaseCalls, Is.Zero, "Expired storage ownership cannot dispatch another resource effect.");
            }, ExpectResult(Request.Replace("\"arguments\":{}", "\"arguments\":{},\"pollIntervalMs\":100"), null, "FLOW_V2_STORAGE_TIMEOUT"));
        }
    }
}
