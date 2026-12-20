using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private sealed partial class Host : IFlowSourceBatchHost
        {
            internal Func<string, CancellationToken, Task<FlowAcceptedPlanCheckpoint>> PrepareSource;
            public string EncodeSourceBatch(FlowSourceBatchCheckpoint value) => Json<FlowSourceBatchCheckpoint>.Write(value);
            public FlowSourceBatchCheckpoint DecodeSourceBatch(string json) => Json<FlowSourceBatchCheckpoint>.Read(json);
            public string CheckSourceBatchPlanAdmission(FlowPlan plan) => "";
            public Task<FlowAcceptedPlanCheckpoint> PrepareSourceBatchItemAsync(string payload, Action<string> progress, CancellationToken token)
            { RequireMainThread(); return PrepareSource(payload, token); }
        }

        private static FlowSourceBatchCheckpoint Batch(Fixture fixture, bool continueOnFailure = true, bool firstPrepared = false) => new() {
            operationId = "batch-operation", deadlineUtcMs = fixture.Now + 4000000,
            preparationTimeoutMs = 10000, continueOnFailure = continueOnFailure,
            items = new[] {
                new FlowSourceBatchItem { id = "first", displayName = "first", payloadJson = "first", preparedPlan = firstPrepared ? fixture.Artifact : null },
                new FlowSourceBatchItem { id = "second", displayName = "second", payloadJson = "second" }
            }
        };

        [Test]
        public async Task DisplayFollowsActiveSourceBatchItemAndResetsStepNumberForEachCase()
        {
            await WithFixture(async fixture => {
                var source = (IFlowActiveStepDisplaySource)fixture.Executor;
                var owner = (IFlowSourceBatchExecutor)fixture.Executor;
                fixture.Host.PrepareSource = (_, _) => Task.FromResult(fixture.Artifact);
                Assert.That(source.ReadActiveStepForDisplay(null), Is.Null);
                owner.StartSourceBatch(Batch(fixture, firstPrepared: true));
                FlowActiveStepDisplay display = null;
                for (int expected = 1; expected <= 2; expected++)
                {
                    await fixture.Until(() => {
                        var current = source.ReadActiveStepForDisplay(display);
                        if (current?.SuiteNumber != expected) return false;
                        display = current;
                        return true;
                    }, "Observe active Step in batch item " + expected);
                    Assert.That(display.SuiteTitle, Is.EqualTo("owner boundary"));
                    Assert.That(display.SuiteCount, Is.EqualTo(2));
                    Assert.That(display.TestTitle, Is.EqualTo("case"));
                    Assert.That(display.TestNumber, Is.EqualTo(1));
                    Assert.That(display.TestCount, Is.EqualTo(1));
                    Assert.That(display.StepNumber, Is.EqualTo(1));
                    Assert.That(source.ReadActiveStepForDisplay(display), Is.SameAs(display));
                    fixture.AllowSuccess = true;
                }
                await fixture.Until(() => owner.SourceBatch.terminal && owner.SourceBatch.reportOutcome == "Written", "Finish display fixture batch");
                Assert.That(source.ReadActiveStepForDisplay(display), Is.Null);
                var completed = owner.SourceBatch;
                Assert.That(completed.items[0].suiteStartedAtUtcMs, Is.GreaterThan(0));
                Assert.That(completed.items[0].suiteFinishedAtUtcMs, Is.GreaterThanOrEqualTo(completed.items[0].suiteStartedAtUtcMs));
                Assert.That(completed.items[1].suiteStartedAtUtcMs, Is.GreaterThanOrEqualTo(completed.items[0].suiteFinishedAtUtcMs));
            });
        }

        [TestCase("success")]
        [TestCase("failure")]
        [TestCase("timeout")]
        public async Task SourceBatchRecordsFinalTimeOnlyAfterReportConclusion(string outcome)
        {
            await WithFixture(async fixture => {
                var gate = fixture.Gate = new Gate(FlowStorageStage.BeforeWrite);
                var owner = (IFlowSourceBatchExecutor)fixture.Executor;
                fixture.Host.PrepareSource = (_, _) => throw new InvalidOperationException("fixture preparation failure");
                try
                {
                    var batch = Batch(fixture, continueOnFailure: false);
                    batch.reportTimeoutMs = 5000;
                    owner.StartSourceBatch(batch);
                    await fixture.Until(() => gate.Reached.Task.IsCompleted, "batch report worker suspended");
                    Assert.That(gate.Released.Task.IsCompleted, Is.False);
                    var reportWorker = (Task)typeof(FlowStepExecutor).GetField("_sourceBatchReport",
                        BindingFlags.Instance | BindingFlags.NonPublic).GetValue(fixture.Executor);
                    Assert.That(reportWorker.IsCompleted, Is.False);
                    var pending = owner.SourceBatch;
                    Assert.That(pending.terminal, Is.True);
                    Assert.That(pending.reportOutcome, Is.EqualTo("Pending"));
                    Assert.That(pending.reportFinalizedAtUtcMs, Is.Zero);
                    fixture.AdvanceClock(outcome == "timeout" ? 6000 : 2000);
                    if (outcome == "success") gate.Release();
                    if (outcome == "failure") gate.Released.TrySetException(new InvalidOperationException("fixture report failure"));
                    await fixture.Until(() => owner.SourceBatch.reportOutcome != "Pending", "batch report concluded");
                    var completed = owner.SourceBatch;
                    Assert.That(completed.reportOutcome, Is.EqualTo(outcome == "success" ? "Written" : "Unverified"));
                    Assert.That(completed.finishedAtUtcMs, Is.EqualTo(pending.finishedAtUtcMs));
                    Assert.That(completed.reportFinalizedAtUtcMs, Is.GreaterThanOrEqualTo(pending.finishedAtUtcMs + 2000));
                    Assert.That(completed.reportFinalizedAtUtcMs, Is.EqualTo(fixture.Now));
                    gate.Release();
                    await fixture.Until(() => reportWorker.IsCompleted, "original report worker settled");
                    Assert.That(owner.SourceBatch.reportFinalizedAtUtcMs, Is.EqualTo(completed.reportFinalizedAtUtcMs));
                }
                finally { gate.Release(); }
            });
        }

        [Test]
        public async Task DeferredStaleSourceRetainsItsCodeWithoutStartingACase()
        {
            await WithFixture(async fixture => {
                int preparations = 0;
                fixture.Host.PrepareSource = (_, token) => {
                    preparations++;
                    throw new FlowSourceSelectionChangedException("Assets/catalog.flow.yaml", "测试项已变化：contracts");
                };
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                executor.StartSourceBatch(Batch(fixture, continueOnFailure: false));
                await fixture.Until(() => executor.SourceBatch.terminal && executor.SourceBatch.reportOutcome == "Written", "stale selection reported");
                var batch = executor.SourceBatch;
                Assert.That(batch.errorCode, Is.EqualTo(FlowSourceSelectionChangedException.ErrorCode));
                Assert.That(batch.items[0].errorCode, Is.EqualTo(batch.errorCode));
                Assert.That(batch.items[0].detail, Does.Contain("contracts").And.Contain("Assets/catalog.flow.yaml"));
                Assert.That(batch.items[0].suiteRunId, Is.Null.Or.Empty);
                Assert.That(batch.items[1].status, Is.EqualTo("Skipped"));
                Assert.That(preparations, Is.EqualTo(1)); Assert.That(fixture.ExecuteCalls, Is.Zero);
            });
        }

        [Test]
        public async Task SourceBatchStorageFailureStillCompletesBatchAndReport()
        {
            await WithFixture(async fixture => {
                int calls = 0;
                fixture.Host.PrepareSource = (payload, token) => { calls++; return Task.FromResult(fixture.Artifact); };
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                executor.StartSourceBatch(Batch(fixture));
                SetPrivate(fixture.Executor, "_v2Failure", "FLOW_V2_STORAGE_UNVERIFIED");
                Assert.That(((IFlowExecutorUpdateSource)fixture.Executor).RequiresTick, Is.True);
                await fixture.Until(() => executor.SourceBatch.terminal, "failed batch completion");
                await fixture.Until(() => executor.SourceBatch.reportOutcome != "Pending", "failed batch report");
                Assert.That(executor.SourceBatch.status, Is.EqualTo("Failed"));
                Assert.That(executor.SourceBatch.errorCode, Is.EqualTo("FLOW_SOURCE_BATCH_EXECUTION_UNVERIFIED"));
                Assert.That(executor.SourceBatch.reportOutcome, Is.EqualTo("Written"));
                var footer = executor.SourceBatch.reportSummary;
                var result = FlowJsonCodec.ParseObject(await Task.Run(() => FlowReportStream.ReadValue(footer, () => { })));
                var rows = FlowJsonSchema.Property(result, "items").Elements().ToArray();
                Assert.That(rows.Length, Is.EqualTo(2));
                Assert.That(rows.All(row => FlowJsonSchema.Property(row, "status").Value == "Skipped" && FlowJsonSchema.Property(row, "suiteResult") == null), Is.True);
                Assert.That(calls, Is.Zero);
                Assert.That(fixture.ExecuteCalls, Is.Zero);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SourceBatchReportsOriginalFailureAfterAdvancingPastLastItem(bool lastSucceeds)
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                fixture.FailureTags.Add("action");
                fixture.Host.PrepareSource = (payload, token) => {
                    Assert.That(payload, Is.EqualTo("second"));
                    if (lastSucceeds) fixture.FailureTags.Clear();
                    return Task.FromResult(fixture.Artifact);
                };
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                executor.StartSourceBatch(Batch(fixture, firstPrepared: true));
                await fixture.Until(() => executor.SourceBatch.terminal && executor.SourceBatch.reportOutcome == "Written", "original batch failure report");
                var batch = executor.SourceBatch;
                Assert.That(batch.cursor, Is.EqualTo(2));
                Assert.That(batch.status, Is.EqualTo("Failed"));
                Assert.That(batch.errorCode, Is.EqualTo("FLOW_SOURCE_BATCH_CASE_FAILED"));
                Assert.That(batch.items[1].status, Is.EqualTo(lastSucceeds ? "Succeeded" : "Failed"));
                var first = batch.items[0];
                Assert.That(first.errorCode, Is.Null.Or.Empty, "The original Suite can aggregate a Case failure without its own error code.");
                Assert.That(first.faults.Any(fault => fault.code == "FIXTURE_BUSINESS_FAILURE" && fault.ownerScope == "Case"), Is.True);
                var messages = fixture.Host.FailureMessages.Where(message => message.StartsWith("Flow 批次")).ToArray();
                Assert.That(messages, Has.Length.EqualTo(1));
                Assert.That(messages[0], Does.Contain("原始错误码=FIXTURE_BUSINESS_FAILURE").And.Contain("sourceItemId=first")
                    .And.Contain("suiteRunId=" + first.suiteRunId).And.Contain("sourceReportDirectory=" + first.reportDirectory)
                    .And.Contain("原始详情：fixture"));
                if (!lastSucceeds) Assert.That(messages[0], Does.Contain("其他失败项：second").And.Contain("sourceItemId=second"));
                var exported = FlowJsonCodec.ParseObject(await Task.Run(() => FlowReportStream.ReadValue(batch.reportSummary, () => { })));
                Assert.That(FlowJsonSchema.Property(exported, "errorCode").Value, Is.EqualTo(batch.errorCode));
                Assert.That(FlowJsonSchema.Property(exported, "items").Elements().All(item => FlowJsonSchema.Property(item, "cleanupOutcome").Value == "Verified"
                    && FlowJsonSchema.Property(item, "evidenceOutcome").Value == "Verified" && FlowJsonSchema.Property(item, "reportOutcome").Value == "Written"), Is.True);
                fixture.Owner.Dispose();
                await WithStorageOwner(fixture, false, (core, owner) => {
                    owner.Tick();
                    var restored = ((IFlowSourceBatchExecutor)core).SourceBatch;
                    Assert.That(restored.items[0].cleanupOutcome, Is.EqualTo(first.cleanupOutcome));
                    Assert.That(restored.items[0].evidenceOutcome, Is.EqualTo(first.evidenceOutcome));
                    Assert.That(restored.items[0].reportOutcome, Is.EqualTo(first.reportOutcome));
                    Assert.That(fixture.Host.FailureMessages.Count(message => message.StartsWith("Flow 批次")), Is.EqualTo(1));
                    return Task.CompletedTask;
                });
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task CommittedPhasePreservesDeclaredFailureCodeAndOriginalException(bool declared)
        {
            await WithFixture(async fixture => {
                Exception original = declared ? new FlowStepException("DECLARED_FAILURE", "controlled business failure",
                    new InvalidOperationException("original inner cause")) : new InvalidOperationException("ordinary callback failure");
                fixture.AfterEffect = () => throw original;
                fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "original exception completes");
                var row = fixture.Executor.SuiteState.caseRuns.Single();
                Assert.That(row.errorCode, Is.EqualTo(declared ? "DECLARED_FAILURE" : "STEP_COMMITTED_PHASE_EXCEPTION"));
                Assert.That(fixture.Host.Failures.Contains(original), Is.True, "The original exception and its stack must reach the host.");
                Assert.That(fixture.Effects, Is.EqualTo(1));
                Assert.That(row.cleanupOutcome, Is.EqualTo("Verified"));
            });
        }

        [Test]
        public async Task SourceBatchPreservesDesktopInputReasonInStepLogAndReport()
        {
            await WithFixture(async fixture => {
                const string detail = "UNITY_DESKTOP_FOCUS_INPUT_HELD virtualKey=0x01 [MOUSE_BUTTON_HELD] 鼠标按键=鼠标左键(0x01) 按下";
                var original = new InvalidOperationException(detail);
                fixture.UseDefaultErrorDetails = true;
                fixture.AfterEffect = () => throw original;
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                executor.StartSourceBatch(Batch(fixture, continueOnFailure: false, firstPrepared: true));
                await fixture.Until(() => executor.SourceBatch.terminal && executor.SourceBatch.reportOutcome == "Written", "write the focus failure report");

                var batch = executor.SourceBatch;
                Assert.That(batch.items[0].faults.Any(fault => fault.code == "STEP_COMMITTED_PHASE_EXCEPTION" && fault.message == detail), Is.True);
                Assert.That(fixture.Host.Failures, Does.Contain(original));
                var stepLog = fixture.Host.FailureMessages.Single(message => message.StartsWith("STEP_COMMITTED_PHASE_EXCEPTION", StringComparison.Ordinal));
                var batchLog = fixture.Host.FailureMessages.Single(message => message.StartsWith("Flow 批次", StringComparison.Ordinal));
                Assert.That(stepLog, Does.Contain(detail));
                Assert.That(batchLog, Does.Contain(detail));
                var suiteReference = batch.items[0].summary;
                var batchReport = await Task.Run(() => FlowReportStream.ReadValue(batch.reportSummary, () => { }));
                Assert.That(batchReport, Does.Contain(suiteReference.recordId));
                var suiteReport = await Task.Run(() => FlowReportStream.ReadValue(suiteReference, () => { }));
                Assert.That(suiteReport, Does.Contain("[MOUSE_BUTTON_HELD]").And.Contain("鼠标左键"));
            });
        }

        [Test]
        public async Task SourceBatchPreservesUnverifiedCleanupSeparatelyFromReleasedResources()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.CleanupRunningTags.Add("action");
                fixture.Host.CallbackEntering = core => {
                    if (fixture.CleanupCalls == 0) return;
                    var draft = typeof(FlowStepExecutor).GetField("_v2Callback", Private).GetValue(core);
                    if ((string)draft.GetType().GetField("Purpose", Private).GetValue(draft) != "Cleanup") return;
                    fixture.Host.CallbackEntering = null;
                    fixture.AdvanceClock(OriginalActionDeadline(fixture) - fixture.Now);
                };
                var batch = Batch(fixture, firstPrepared: true); batch.items = batch.items.Take(1).ToArray();
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                executor.StartSourceBatch(batch);
                await fixture.Until(() => executor.SourceBatch.terminal && executor.SourceBatch.reportOutcome == "Written", "bounded cleanup failure report");
                Assert.That(fixture.CleanupCalls, Is.GreaterThan(0), "The original Cleanup actually returned Running before expiry.");
                var item = executor.SourceBatch.items.Single();
                Assert.That(item.cleanupOutcome, Is.EqualTo("Unverified"));
                Assert.That(item.evidenceOutcome, Is.EqualTo("Verified"));
                Assert.That(item.reportOutcome, Is.EqualTo("Written"));
                Assert.That(((IFlowResponsibilityDiagnostics)fixture.Executor).GetResponsibilitySnapshot().executionBlocked, Is.False);
                Assert.That(fixture.Executor.Busy, Is.False);
                var footer = executor.SourceBatch.reportSummary;
                var exported = FlowJsonCodec.ParseObject(await Task.Run(() => FlowReportStream.ReadValue(footer, () => { })));
                Assert.That(FlowJsonSchema.Property(FlowJsonSchema.Property(exported, "items").Elements().Single(), "cleanupOutcome").Value, Is.EqualTo("Unverified"));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SourceBatchAdmitsCompleteDemandWithinParentCapAndPreservesOriginalArtifact(bool prepared)
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                var original = fixture.Artifact;
                var plan = new FlowCompiledPlanReader().Read(original.canonicalJson, original.hashFormat, original.sha256,
                    original.sourceJson, original.sourceMapJson).Plan;
                long remaining = plan.WorstCaseMs + 1000;
                Assert.That(remaining, Is.LessThan(plan.TotalBudgetMs));
                var bounded = FlowStepExecutor.FitSourceBatchPlanBudget(original, plan, remaining);
                var restored = new FlowCompiledPlanReader().Read(bounded.canonicalJson, bounded.hashFormat, bounded.sha256,
                    bounded.sourceJson, bounded.sourceMapJson);
                Assert.That(restored.Ok, Is.True);
                Assert.That(restored.Plan.TotalBudgetMs, Is.EqualTo(remaining));
                Assert.That(restored.Plan.WorstCaseMs, Is.EqualTo(plan.WorstCaseMs));
                Assert.That(original.canonicalJson, Is.EqualTo(plan.CanonicalJson));
                Assert.That(bounded.sourceJson, Is.EqualTo(original.sourceJson));
                var batch = Batch(fixture, firstPrepared: prepared);
                batch.items = batch.items.Take(1).ToArray(); batch.reportTimeoutMs = 5000;
                batch.deadlineUtcMs = fixture.Now + remaining + batch.reportTimeoutMs;
                fixture.Host.PrepareSource = (_, token) => Task.FromResult(original);
                var owner = (IFlowSourceBatchExecutor)fixture.Executor;
                owner.StartSourceBatch(batch);
                await fixture.Until(() => owner.SourceBatch.terminal && owner.SourceBatch.reportOutcome == "Written", "bounded source plan finished");
                Assert.That(owner.SourceBatch.items[0].status, Is.EqualTo("Succeeded"));
                Assert.That(owner.SourceBatch.deadlineUtcMs, Is.EqualTo(batch.deadlineUtcMs));
                Assert.That(fixture.Executor.SuiteState.deadlineUtcMs, Is.LessThanOrEqualTo(batch.deadlineUtcMs - 5000));
            });
        }

        [Test]
        public async Task SourceBatchInsufficientDemandReportsAdmissionFailureWithoutDispatch()
        {
            await WithFixture(async fixture => {
                var original = fixture.Artifact;
                var plan = new FlowCompiledPlanReader().Read(original.canonicalJson, original.hashFormat, original.sha256,
                    original.sourceJson, original.sourceMapJson).Plan;
                var batch = Batch(fixture, firstPrepared: true);
                batch.items = batch.items.Take(1).ToArray(); batch.reportTimeoutMs = 5000;
                batch.deadlineUtcMs = fixture.Now + plan.WorstCaseMs - 1 + batch.reportTimeoutMs;
                var owner = (IFlowSourceBatchExecutor)fixture.Executor;
                owner.StartSourceBatch(batch);
                await fixture.Until(() => owner.SourceBatch.terminal && owner.SourceBatch.reportOutcome == "Written", "insufficient demand rejected");
                var item = owner.SourceBatch.items[0];
                Assert.That(item.status, Is.EqualTo("Failed"));
                Assert.That(item.errorCode, Is.EqualTo("FLOW_SOURCE_BATCH_REMAINING_BUDGET_INSUFFICIENT"));
                Assert.That(item.detail, Does.Contain("requiredMs=").And.Contain("remainingMs="));
                Assert.That(fixture.ExecuteCalls, Is.Zero);
                Assert.That(item.suiteRunId, Is.Empty);
            });
        }

        [Test]
        public async Task SourceBatchCancellationIsolatesSuspendedPreparationAndDoesNotStartNext()
        {
            await WithFixture(async fixture => {
                var started = NewSignal(); var release = NewSignal(); int calls = 0;
                CancellationToken captured = default;
                fixture.Host.PrepareSource = async (payload, token) => {
                    calls++; captured = token; started.TrySetResult(true); await release.Task; return fixture.Artifact;
                };
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                try
                {
                    executor.StartSourceBatch(Batch(fixture));
                    Assert.That(calls, Is.Zero);
                    await fixture.Until(() => started.Task.IsCompleted, "preparation entered");
                    Assert.That(release.Task.IsCompleted, Is.False);
                    fixture.Executor.RequestCancel();
                    await fixture.Until(() => captured.IsCancellationRequested && executor.SourceBatch.terminal
                        && executor.SourceBatch.reportOutcome != "Pending", "canceled source isolated and report completed");
                    Assert.That(release.Task.IsCompleted, Is.False, "Pure source may outlive logical termination.");
                    Assert.That(fixture.Executor.Busy, Is.False);
                    release.TrySetResult(true);
                    Assert.That(executor.SourceBatch.status, Is.EqualTo("Canceled"));
                    Assert.That(calls, Is.EqualTo(1)); Assert.That(fixture.ExecuteCalls, Is.Zero);
                }
                finally { release.TrySetResult(true); }
            });
        }

        [Test]
        public async Task SourceBatchMixedModesWaitForVerifiedPredecessorBeforePreparingNext()
        {
            await WithFixture(async fixture => {
                int calls = 0; fixture.AllowSuccess = true;
                fixture.Host.PrepareSource = (payload, token) => {
                    Assert.That(payload, Is.EqualTo("second"));
                    Assert.That(fixture.Executor.SuiteState.terminal, Is.True);
                    Assert.That(((IFlowHandoffDiagnostics)fixture.Executor).GetHandoffDiagnostic().terminalChecksSatisfied, Is.True);
                    calls++; return Task.FromResult(fixture.Artifact);
                };
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                executor.StartSourceBatch(Batch(fixture, firstPrepared: true));
                Assert.That(calls, Is.Zero);
                await fixture.Until(() => executor.SourceBatch.terminal, "both original suites complete");
                await fixture.Until(() => executor.SourceBatch.reportOutcome != "Pending", "batch report");
                Assert.That(executor.SourceBatch.reportOutcome, Is.EqualTo("Written"));
                Assert.That(executor.SourceBatch.status, Is.EqualTo("Succeeded"), string.Join("\n", fixture.Host.Failures));
                Assert.That(calls, Is.EqualTo(1)); Assert.That(fixture.ExecuteCalls, Is.EqualTo(2));
                Assert.That(executor.SourceBatch.items.Select(item => item.suiteRunId).Distinct().Count(), Is.EqualTo(2));
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task SourceBatchPreparationFailureUsesFrozenContinuationPolicy(bool continueOnFailure)
        {
            await WithFixture(async fixture => {
                int calls = 0;
                fixture.Host.PrepareSource = (payload, token) => {
                    calls++; throw new InvalidOperationException("deliberate preparation failure");
                };
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                var request = Batch(fixture, continueOnFailure);
                executor.StartSourceBatch(request);
                request.continueOnFailure = !continueOnFailure;
                await fixture.Until(() => executor.SourceBatch.terminal, "preparation failures complete");
                await fixture.Until(() => executor.SourceBatch.reportOutcome != "Pending", "batch failure report");
                Assert.That(calls, Is.EqualTo(continueOnFailure ? 2 : 1));
                Assert.That(executor.SourceBatch.status, Is.EqualTo("Failed"));
                Assert.That(fixture.ExecuteCalls, Is.Zero);
            });
        }

        [Test]
        public async Task SourceBatchTimeoutDiscardsLatePreparedPlan()
        {
            await WithFixture(async fixture => {
                var started = NewSignal(); var release = NewSignal(); CancellationToken captured = default;
                fixture.Host.PrepareSource = async (payload, token) => {
                    captured = token; started.TrySetResult(true); await release.Task; return fixture.Artifact;
                };
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                try
                {
                    executor.StartSourceBatch(Batch(fixture, false));
                    await fixture.Until(() => started.Task.IsCompleted, "preparation suspended");
                    Assert.That(release.Task.IsCompleted, Is.False);
                    long original = executor.SourceBatch.items[0].preparationDeadlineUtcMs;
                    fixture.AdvanceClock(original - fixture.Now + 1);
                    await fixture.Pump(1);
                    await fixture.Until(() => captured.IsCancellationRequested && executor.SourceBatch.terminal
                        && executor.SourceBatch.reportOutcome != "Pending", "timed out source isolated and report completed");
                    Assert.That(release.Task.IsCompleted, Is.False);
                    release.TrySetResult(true);
                    Assert.That(executor.SourceBatch.items[0].preparationDeadlineUtcMs, Is.EqualTo(original));
                    Assert.That(executor.SourceBatch.status, Is.EqualTo("Failed"));
                    Assert.That(fixture.ExecuteCalls, Is.Zero);
                }
                finally { release.TrySetResult(true); }
            });
        }

        [Test]
        public async Task SourceBatchCancellationDuringExecutionCancelsRemainderAfterCleanup()
        {
            await WithFixture(async fixture => {
                int preparations = 0;
                fixture.Host.PrepareSource = (payload, token) => { preparations++; return Task.FromResult(fixture.Artifact); };
                var executor = (IFlowSourceBatchExecutor)fixture.Executor;
                executor.StartSourceBatch(Batch(fixture, firstPrepared: true));
                await fixture.Until(() => fixture.ExecuteCalls == 1, "first original case executing");
                fixture.Executor.RequestCancel();
                await fixture.Until(() => executor.SourceBatch.terminal && executor.SourceBatch.reportOutcome != "Pending", "cancel and original cleanup");
                Assert.That(executor.SourceBatch.status, Is.EqualTo("Canceled"), string.Join("\n", fixture.Host.Failures));
                Assert.That(preparations, Is.Zero);
                Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
                Assert.That(executor.SourceBatch.items[1].status, Is.EqualTo("Skipped"));
                Assert.That(executor.SourceBatch.items[0].status, Is.EqualTo("Canceled"));
                Assert.That(((IFlowResponsibilityDiagnostics)fixture.Executor).GetResponsibilitySnapshot().faults, Is.Empty);
            });
        }

        [Test]
        public async Task SourceBatchReloadDoesNotReplayDispatchedPreparation()
        {
            await WithFixture(async fixture => {
                var started = NewSignal(); var release = NewSignal(); int calls = 0;
                fixture.Host.PrepareSource = async (payload, token) => {
                    calls++; started.TrySetResult(true); await release.Task; return fixture.Artifact;
                };
                IFlowExecutorOwner restoredOwner = null;
                try
                {
                    ((IFlowSourceBatchExecutor)fixture.Executor).StartSourceBatch(Batch(fixture, false));
                    await fixture.Until(() => started.Task.IsCompleted, "original preparation entered");
                    Assert.That(release.Task.IsCompleted, Is.False);
                    fixture.Owner.Dispose();
                    var restored = FlowStepExecutor.Create(fixture.Registry, fixture.StorePath, fixture.Host, out restoredOwner, () => fixture.Now);
                    restoredOwner.Tick();
                    var batch = ((IFlowSourceBatchExecutor)restored).SourceBatch;
                    await fixture.UntilOwner(restoredOwner, () => ((IFlowSourceBatchExecutor)restored).SourceBatch.reportOutcome != "Pending", "restored batch report");
                    var completed = ((IFlowSourceBatchExecutor)restored).SourceBatch;
                    Assert.That(completed.startedAtUtcMs, Is.EqualTo(batch.startedAtUtcMs));
                    Assert.That(completed.reportFinalizedAtUtcMs, Is.GreaterThanOrEqualTo(completed.finishedAtUtcMs).And.GreaterThan(0));
                    Assert.That(batch.terminal, Is.True);
                    Assert.That(batch.items[0].detail, Does.Contain("FLOW_SOURCE_PREPARATION_INTERRUPTED"));
                    Assert.That(calls, Is.EqualTo(1)); Assert.That(fixture.ExecuteCalls, Is.Zero);
                }
                finally { release.TrySetResult(true); restoredOwner?.Dispose(); }
            });
        }
    }
}
