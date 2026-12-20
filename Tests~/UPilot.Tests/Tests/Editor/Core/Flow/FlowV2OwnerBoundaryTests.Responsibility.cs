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
        [Test]
        public async Task CaseFailureHasOneOwnerAndIndependentSuccessorStarts()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.FailureTags.Add("action"); fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "failed Case terminal");
                var diagnostic = ((IFlowResponsibilityDiagnostics)fixture.Executor).GetResponsibilitySnapshot();
                var fault = diagnostic.faults.Single(item => item.ownerScope == "Case");
                Assert.That(diagnostic.suite.ownFaultIds, Is.Empty);
                Assert.That(diagnostic.suite.childFaultIds, Does.Contain(fault.faultId));
                Assert.That(fault.stepId, Is.EqualTo("fixture.phased"));
                Assert.That(fault.occurrenceId, Is.Not.Empty);
                Assert.That(diagnostic.@case.ownFaultIds, Does.Contain(fault.faultId));
                Assert.That(diagnostic.executionBlocked, Is.False);
                fixture.FailureTags.Clear();
                fixture.V2.StartAccepted(fixture.Artifact, "independent-after-case-failure");
                await fixture.Until(() => fixture.Executor.SuiteState?.operationId == "independent-after-case-failure"
                    && fixture.Executor.SuiteState.terminal, "independent successor completed");
                Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Succeeded"));
                Assert.That(fixture.ExecuteCalls, Is.EqualTo(2));
            });
        }

        [Test]
        public async Task IncompatibleFinallyModeFailsTheCaseNotTheExecutor()
        {
            string request = Request.Replace(ActionNodePlaceholder, Sequence("normal")).Replace("\"children\":[]}}],", "\"children\":[" + ActionNode("restore") + "]}}],");
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.Host.ActionAdmissionError = "STEP_MODE_NOT_SUPPORTED"; fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "mode-refused Finally finished");
                var state = ((IFlowResponsibilityDiagnostics)fixture.Executor).GetResponsibilitySnapshot();
                Assert.That(state.executionBlocked, Is.False);
                Assert.That(state.faults.Any(f => f.code == "STEP_MODE_NOT_SUPPORTED" && f.ownerScope == "Case"), Is.True);
                Assert.That(fixture.ExecuteCalls, Is.Zero);
                fixture.Host.ActionAdmissionError = "";
                fixture.V2.StartAccepted(fixture.Artifact, "successor-after-mode-refusal");
                await fixture.Until(() => fixture.Executor.SuiteState?.operationId == "successor-after-mode-refusal" && fixture.Executor.SuiteState.terminal, "successor allowed");
                Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Succeeded"));
            }, request);
        }
        private const string ActionNodePlaceholder = "{\"kind\":\"Action\",\"nodeId\":\"action\",\"stepId\":\"fixture.phased\",\"arguments\":{}}";

        [Test]
        public async Task MissingHistoricalReportDoesNotBlockIndependentSuccessor()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.Start();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "complete predecessor");
                var report = fixture.Executor.SuiteState.artifacts.First(item => item.kind == "suiteSummary");
                File.Delete(report.path);
                fixture.V2.StartAccepted(fixture.Artifact, "independent-after-missing-report");
                await fixture.Until(() => fixture.Executor.SuiteState?.operationId == "independent-after-missing-report"
                    && fixture.Executor.SuiteState.terminal, "successor without historical report dependency");
                Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Succeeded"));
            });
        }

        [Test]
        public async Task PreparationTimeoutReleasesBatchAndIgnoresLateResult()
        {
            await WithFixture(async fixture => {
                var started = NewSignal(); var release = NewSignal(); Task<FlowAcceptedPlanCheckpoint> original = null;
                fixture.Host.PrepareSource = (payload, token) => {
                    original = Prepare(); fixture.IsolatedTestTasks.Add(original); return original;
                };
                async Task<FlowAcceptedPlanCheckpoint> Prepare() { started.TrySetResult(true); await release.Task; return fixture.Artifact; }
                var batchOwner = (IFlowSourceBatchExecutor)fixture.Executor;
                try
                {
                    batchOwner.StartSourceBatch(Batch(fixture, false));
                    await fixture.Until(() => started.Task.IsCompleted, "actual preparation suspended");
                    Assert.That(original.IsCompleted, Is.False);
                    var id = batchOwner.SourceBatch.batchId;
                    fixture.AdvanceClock(10001);
                    await fixture.Until(() => batchOwner.SourceBatch.terminal && batchOwner.SourceBatch.reportOutcome != "Pending", "timed out batch ended");
                    Assert.That(batchOwner.SourceBatch.status, Is.EqualTo("Failed"));
                    Assert.That(fixture.Executor.Busy, Is.False);
                    var diagnostic = ((IFlowResponsibilityDiagnostics)fixture.Executor).GetResponsibilitySnapshot();
                    Assert.That(diagnostic.faults.Single(item => item.ownerScope == "Suite").ownerId, Is.EqualTo(id + "/first"));
                    Assert.That(diagnostic.executionBlocked, Is.False);
                    fixture.AllowSuccess = true;
                    fixture.V2.StartAccepted(fixture.Artifact, "after-preparation-timeout");
                    release.TrySetResult(true);
                    await fixture.Until(() => original.IsCompleted && fixture.Executor.SuiteState?.terminal == true, "new run and late original completion");
                    Assert.That(batchOwner.SourceBatch.status, Is.EqualTo("Failed"));
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
                }
                finally { release.TrySetResult(true); }
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ReportTimeoutIsolatesUnpermittedWriterAndSurvivesReload(bool reload)
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.Start();
                await fixture.Until(() => !string.IsNullOrEmpty(fixture.Executor.State?.reportCommitJson)
                    && !fixture.StorageOwner.StorageWorkPending, "original report intent committed");
                fixture.Gate = new Gate(FlowStorageStage.BeforePrepare);
                IFlowExecutorOwner restoredOwner = null;
                try
                {
                    await fixture.Until(() => fixture.Gate.Reached.Task.IsCompleted, "actual report writer suspended");
                    var original = fixture.OriginalNativeTask();
                    fixture.IsolatedTestTasks.Add(original);
                    Assert.That(original.IsCompleted, Is.False);
                    var pending = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                    Assert.That(pending.storagePhase, Is.EqualTo("ReportCommit"));
                    Assert.That(pending.writePermitted, Is.False);
                    fixture.AdvanceClock(pending.deadlineUtcMs - fixture.Now + 1);
                    await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "bounded task termination");
                    Assert.That(original.IsCompleted, Is.False, "A timeout does not claim physical termination.");
                    var terminal = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                    Assert.That(terminal.taskTermination.writerIsolation, Is.EqualTo("RevokedBeforePermit"));
                    Assert.That(terminal.deadlineUtcMs, Is.EqualTo(pending.deadlineUtcMs));
                    Assert.That(((IFlowHandoffDiagnostics)fixture.Executor).GetHandoffDiagnostic().blocksSuccessor, Is.False);
                    IFlowExecutor core = fixture.Executor;
                    if (reload)
                    {
                        fixture.Owner.Dispose();
                        core = FlowStepExecutor.Create(fixture.Registry, fixture.StorePath, fixture.Host, out restoredOwner, () => fixture.Now);
                        fixture.AdditionalOwners.Add(restoredOwner);
                        restoredOwner.RestoreStored();
                        await fixture.UntilOwner(restoredOwner, () => core.SuiteState?.terminal == true || !string.IsNullOrEmpty(core.InitialRecoveryError), "restore terminal receipt");
                        Assert.That(core.InitialRecoveryError, Is.Empty, string.Join("\n", fixture.Host.Failures));
                        Assert.That(core.SuiteState.status, Is.EqualTo("TimedOut"));
                    }
                    if (reload) ((IFlowInitialControlExecutor)core).StartAccepted(fixture.Artifact, "after-report-timeout", "paused-successor", FlowControlCommandKind.Pause);
                    else ((IFlowV2Executor)core).StartAccepted(fixture.Artifact, "after-report-timeout");
                    fixture.Gate.Release();
                    if (reload) await fixture.UntilOwner(restoredOwner, () => ((IFlowV2Executor)core).StartReceipt.Status == FlowStartStatus.Accepted, "restored successor accepted once");
                    else await fixture.Until(() => core.SuiteState?.operationId == "after-report-timeout" && core.SuiteState.terminal, "successor after isolated report");
                    Assert.That(core.SuiteState.status, Is.EqualTo(reload ? "Running" : "Succeeded"), string.Join("\n", fixture.Host.Failures));
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(reload ? 1 : 2));
                }
                finally { fixture.Gate?.Release(); }
            });
        }

        [Test]
        public async Task BatchRetainsCaseFaultIdentityAcrossSuccessorAndReload()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.FailureTags.Add("action");
                fixture.Host.PrepareSource = (payload, token) => {
                    if (payload == "second") fixture.FailureTags.Clear();
                    return Task.FromResult(fixture.Artifact);
                };
                var batchOwner = (IFlowSourceBatchExecutor)fixture.Executor;
                batchOwner.StartSourceBatch(Batch(fixture));
                await fixture.Until(() => batchOwner.SourceBatch.terminal && batchOwner.SourceBatch.reportOutcome != "Pending", "failed first and successful second source");
                var batch = batchOwner.SourceBatch;
                Assert.That(batch.items.Select(item => item.status), Is.EqualTo(new[] { "Failed", "Succeeded" }));
                var fault = batch.items[0].faults.Single();
                Assert.That(fault.ownerScope, Is.EqualTo("Case"));
                Assert.That(fault.suiteRunId, Is.EqualTo(batch.items[0].suiteRunId));
                Assert.That(fault.stepId, Is.EqualTo("fixture.phased"));
                var diagnostic = ((IFlowResponsibilityDiagnostics)fixture.Executor).GetResponsibilitySnapshot();
                Assert.That(diagnostic.batch.ownFaultIds, Is.Empty);
                Assert.That(diagnostic.batch.childFaultIds, Is.EqualTo(new[] { fault.faultId }));
                Assert.That(diagnostic.suite.status, Is.EqualTo("Succeeded"));
                fixture.Owner.Dispose();
                await WithStorageOwner(fixture, false, async (core, owner) => {
                    owner.RestoreStored();
                    await fixture.UntilOwner(owner, () => core.SuiteState?.terminal == true && ((IFlowSourceBatchExecutor)core).SourceBatch != null, "restore batch diagnosis");
                    var restored = ((IFlowResponsibilityDiagnostics)core).GetResponsibilitySnapshot();
                    Assert.That(restored.faults.Select(item => item.faultId), Is.EqualTo(new[] { fault.faultId }));
                    Assert.That(restored.executionBlocked, Is.False);
                });
            });
        }

        [Test]
        public async Task ExpiredSuiteBudgetIsTaskFailureAndAllowsSuccessor()
        {
            await WithFixture(async fixture => {
                await AcceptBeforeAnyBusiness(fixture);
                fixture.AdvanceClock(fixture.Executor.SuiteState.deadlineUtcMs - fixture.Now + 1);
                await fixture.Until(() => fixture.Executor.SuiteState.terminal, "original Suite deadline ended task");
                var diagnostic = ((IFlowResponsibilityDiagnostics)fixture.Executor).GetResponsibilitySnapshot();
                Assert.That(diagnostic.faults.Single().ownerScope, Is.EqualTo("Suite"));
                Assert.That(diagnostic.faults.Single().code, Is.EqualTo("SUITE_TIMEOUT"));
                Assert.That(diagnostic.executionBlocked, Is.False);
                fixture.AllowSuccess = true; fixture.V2.StartAccepted(fixture.Artifact, "after-suite-timeout");
                await fixture.Until(() => fixture.Executor.SuiteState.operationId == "after-suite-timeout" && fixture.Executor.SuiteState.terminal, "new Suite after timeout");
                Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
            });
        }

        [Test]
        public async Task InternalExecutorFailureHasOneOwnerAndRemainsBlockedAfterReload()
        {
            await WithFixture(async fixture => {
                await AcceptBeforeAnyBusiness(fixture);
                var field = fixture.Executor.GetType().GetField("_v2Plan", Private);
                var original = field.GetValue(fixture.Executor);
                try { field.SetValue(fixture.Executor, null); fixture.Owner.Tick(); }
                finally { field.SetValue(fixture.Executor, original); }
                var stopping = ((IFlowResponsibilityDiagnostics)fixture.Executor).GetResponsibilitySnapshot();
                Assert.That(stopping.suite.terminal, Is.False, "Fault ownership must be visible before bounded finalization completes.");
                Assert.That(stopping.executionBlocked, Is.True);
                Assert.That(stopping.executor.status, Is.EqualTo("Faulted"));
                Assert.That(stopping.faults.Single().ownerScope, Is.EqualTo("Executor"));
                Assert.That(stopping.blockingFaultId, Is.EqualTo(stopping.faults.Single().faultId));
                await fixture.Until(() => fixture.Executor.SuiteState.terminal, "core invariant failure terminal");
                var diagnostic = ((IFlowResponsibilityDiagnostics)fixture.Executor).GetResponsibilitySnapshot();
                Assert.That(diagnostic.executionBlocked, Is.True);
                Assert.That(diagnostic.faults.Single().ownerScope, Is.EqualTo("Executor"));
                Assert.That(diagnostic.faults.Single().code, Is.EqualTo("FLOW_V2_EXECUTOR_EXCEPTION"));
                Assert.That(diagnostic.blockingFaultId, Is.EqualTo(stopping.blockingFaultId));
                Assert.That(diagnostic.suite.ownFaultIds, Is.Empty);
                Assert.That(diagnostic.suite.affectedByFaultIds, Does.Contain(diagnostic.blockingFaultId));
                fixture.Owner.Dispose();
                await WithStorageOwner(fixture, false, async (core, owner) => {
                    owner.RestoreStored();
                    await fixture.UntilOwner(owner, () => core.SuiteState?.terminal == true, "restore original executor fault");
                    var restored = ((IFlowResponsibilityDiagnostics)core).GetResponsibilitySnapshot();
                    Assert.That(restored.executionBlocked, Is.True);
                    Assert.That(restored.faults.Single().faultId, Is.EqualTo(diagnostic.faults.Single().faultId));
                });
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ReportFailureOwnershipDependsOnOriginalWritePermit(bool afterPermit)
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true; fixture.Start();
                await fixture.Until(() => !string.IsNullOrEmpty(fixture.Executor.State?.reportCommitJson)
                    && !fixture.StorageOwner.StorageWorkPending, "original report intent");
                fixture.Gate = new Gate(afterPermit ? FlowStorageStage.BeforeWrite : FlowStorageStage.BeforePrepare);
                try
                {
                    await fixture.Until(() => fixture.Gate.Reached.Task.IsCompleted, "report IO actually suspended");
                    var original = fixture.OriginalNativeTask(); fixture.IsolatedTestTasks.Add(original);
                    Assert.That(original.IsCompleted, Is.False);
                    Assert.That(fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue).writePermitted, Is.EqualTo(afterPermit));
                    fixture.Gate.Released.TrySetException(new IOException("controlled original report IO failure"));
                    await fixture.Until(() => !fixture.StorageOwner.StorageWorkPending, "original failed report task terminated");
                    var diagnostic = ((IFlowResponsibilityDiagnostics)fixture.Executor).GetResponsibilitySnapshot();
                    Assert.That(diagnostic.executionBlocked, Is.EqualTo(afterPermit));
                    Assert.That(diagnostic.faults.Single().ownerScope, Is.EqualTo(afterPermit ? "Executor" : "Case"));
                    if (!afterPermit)
                    {
                        Assert.That(fixture.Executor.SuiteState.terminal, Is.True);
                        fixture.V2.StartAccepted(fixture.Artifact, "after-report-failure");
                        await fixture.Until(() => fixture.Executor.SuiteState.operationId == "after-report-failure" && fixture.Executor.SuiteState.terminal, "successor after task-local IO failure");
                        Assert.That(fixture.ExecuteCalls, Is.EqualTo(2));
                    }
                }
                finally { fixture.Gate?.Release(); }
            });
        }

        [Test]
        public async Task BatchReportDeadlineFailureBelongsToBatch()
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = true;
                fixture.Host.PrepareSource = (payload, token) => Task.FromResult(fixture.Artifact);
                var batchOwner = (IFlowSourceBatchExecutor)fixture.Executor;
                batchOwner.StartSourceBatch(Batch(fixture));
                await fixture.Until(() => batchOwner.SourceBatch.terminal, "batch report original dispatch");
                Assert.That(batchOwner.SourceBatch.reportOutcome, Is.EqualTo("Pending"));
                var report = (Task)fixture.Executor.GetType().GetField("_sourceBatchReport", Private).GetValue(fixture.Executor);
                fixture.IsolatedTestTasks.Add(report);
                fixture.AdvanceClock(batchOwner.SourceBatch.reportDeadlineUtcMs - fixture.Now + 1);
                await fixture.Until(() => batchOwner.SourceBatch.reportOutcome == "Unverified", "report deadline observed");
                var diagnostic = ((IFlowResponsibilityDiagnostics)fixture.Executor).GetResponsibilitySnapshot();
                Assert.That(diagnostic.faults.Single().ownerScope, Is.EqualTo("Batch"));
                Assert.That(diagnostic.batch.status, Is.EqualTo("Failed"));
                Assert.That(diagnostic.executionBlocked, Is.False);
                Assert.That(fixture.Executor.Busy, Is.False);
                Assert.That(batchOwner.SourceBatch.items.All(item => item.status == "Succeeded"), Is.True);
            });
        }

        [TestCase("Host", "hostLease", "closed")]
        [TestCase("UiSession", "sessionLease", "disposed")]
        public void FixtureLeaseRequiresNativeReleaseFacts(string kind, string lease, string released)
        {
            var check = typeof(FlowStepExecutor).GetMethod("V2ResourceExecutionBlocker", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var resource = new FlowResourceCheckpoint { resourceId = "actual-fixture-resource", kind = kind,
                operation = "Verify", state = "Observed", terminal = true, verified = true,
                ownedFactsJson = "{\"" + lease + "\":\"original-lease\",\"" + released + "\":false}" };
            Assert.That((string)check.Invoke(null, new object[] { resource }), Does.Contain("actual-fixture-resource"));
            resource.ownedFactsJson = "{\"" + lease + "\":\"original-lease\",\"" + released + "\":true}";
            Assert.That((string)check.Invoke(null, new object[] { resource }), Is.Empty);
        }

        [Test]
        public async Task UndispatchedSharedFixtureTimeoutBelongsToSuiteAndSkipsCases()
        {
            await WithFixture(async fixture => {
                fixture.Host.Resources.Enabled = true;
                await SeedFixtureOwner(fixture);
                var parent = await fixture.ReadParent();
                Assert.That(fixture.Host.Resources.NativeEffects, Is.Zero);
                fixture.AdvanceClock(parent.fixtureGroups[0].runtime.acquireDeadlineUtcMs - fixture.Now + 1);
                await fixture.Until(() => fixture.Executor.SuiteState.terminal, "shared fixture original budget ended");
                var diagnostic = ((IFlowResponsibilityDiagnostics)fixture.Executor).GetResponsibilitySnapshot();
                Assert.That(diagnostic.faults.Single().ownerScope, Is.EqualTo("Suite"));
                Assert.That(diagnostic.faults.Single().code, Does.StartWith("FLOW_FIXTURE_"));
                Assert.That(diagnostic.cases.All(item => item.terminal && item.status == "Skipped" && item.ownFaultIds.Length == 0), Is.True);
                Assert.That(diagnostic.executionBlocked, Is.False, diagnostic.blockingReason);
                ((IFlowInitialControlExecutor)fixture.Executor).StartAccepted(fixture.Artifact, "after-undispatched-fixture", "pause-successor", FlowControlCommandKind.Pause);
                await fixture.Until(() => fixture.V2.StartReceipt.Status == FlowStartStatus.Accepted, "new task accepted after failed fixture");
                Assert.That(fixture.ExecuteCalls + fixture.Host.Resources.NativeEffects, Is.Zero);
            }, RuntimeFixtureRequest());
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task LegacySourceBatchWithoutFaultsRestoresWithoutWeakeningUnknownFieldChecks(bool omitVerification)
        {
            await WithFixture(async fixture => {
                fixture.Host.PrepareSource = (payload, token) => throw new InvalidOperationException("controlled preparation failure");
                ((IFlowSourceBatchExecutor)fixture.Executor).StartSourceBatch(Batch(fixture, false));
                string key = (string)fixture.Executor.GetType().GetProperty("SourceBatchKey", Private).GetValue(fixture.Executor);
                var raw = FlowJsonCodec.ParseObject(fixture.Host.GetSessionString(key, ""));
                foreach (var item in FlowJsonSchema.Property(raw, "items").Elements())
                {
                    FlowJsonSchema.Property(item, "faults").Remove();
                    if (omitVerification) foreach (string field in new[] { "cleanupOutcome", "evidenceOutcome", "reportOutcome" })
                        FlowJsonSchema.Property(item, field).Remove();
                }
                string legacy = FlowCanonicalJson.Write(raw);
                fixture.Host.SetSessionString(key, legacy); fixture.Owner.Dispose();
                await WithStorageOwner(fixture, false, async (core, owner) => {
                    owner.Tick();
                    Assert.That(((IFlowSourceBatchExecutor)core).SourceBatch, Is.Not.Null, string.Join("\n", fixture.Host.Failures));
                    Assert.That(((IFlowSourceBatchExecutor)core).SourceBatch.items[0].status, Is.EqualTo("Failed"));
                    Assert.That(((IFlowSourceBatchExecutor)core).SourceBatch.items[0].cleanupOutcome, Is.Null.Or.Empty);
                    Assert.That(((IFlowResponsibilityDiagnostics)core).GetResponsibilitySnapshot().executionBlocked, Is.False);
                    await fixture.UntilOwner(owner, () => ((IFlowSourceBatchExecutor)core).SourceBatch.reportOutcome == "Written", "legacy batch bounded report");
                });
                FlowJsonCodec.SetProperty(raw, "unrecognizedOwner", FlowJsonCodec.ParseJson("true"));
                fixture.Host.SetSessionString(key, FlowCanonicalJson.Write(raw));
                await WithStorageOwner(fixture, false, (core, owner) => {
                    owner.Tick();
                    Assert.That(((IFlowResponsibilityDiagnostics)core).GetResponsibilitySnapshot().executionBlocked, Is.True);
                    Assert.That(fixture.Host.Failures.Any(error => error.Message.Contains("FLOW_SOURCE_BATCH_RESTORE_INVALID")), Is.True);
                    return Task.CompletedTask;
                });
            });
        }
    }
}
