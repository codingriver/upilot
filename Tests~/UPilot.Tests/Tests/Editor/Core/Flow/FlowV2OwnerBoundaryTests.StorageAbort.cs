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
        [TestCase(FlowStorageStage.BeforePrepare)]
        [TestCase(FlowStorageStage.BeforeWrite)]
        [TestCase(FlowStorageStage.AfterWriteBeforeComplete)]
        public async Task InterruptedCheckpointRestoresOnlyAbortUnderOriginalDeadlines(FlowStorageStage stage)
        {
            await WithFixture(async fixture => {
                var gate = new Gate(stage, armed: false);
                fixture.Gate = gate; fixture.AfterExecuteProposal = gate.Arm;
                fixture.Start();
                await fixture.Until(() => gate.Reached.Task.IsCompleted, "Suspend actual Execute observation writer");
                var original = fixture.OriginalNativeTask();
                Assert.That(original.IsCompleted, Is.False);
                var pending = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                long requestedAt = fixture.Now;
                int factories = fixture.FactoryCalls, polls = fixture.PollCalls;
                Assert.That(fixture.Owner.InterruptForCompilation(), Is.True);
                fixture.Owner.Dispose();
                await fixture.Pump(2);
                Assert.That(fixture.StorageOwner.StorageWorkPending, Is.True);
                Assert.That(fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue).terminationReceiptId, Is.Null.Or.Empty);
                gate.Release();
                await fixture.Until(() => !fixture.StorageOwner.StorageWorkPending, "Observe real worker termination without adopting old callback");
                var fence = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                Assert.That(fence.storageFailed, Is.True);
                Assert.That(fence.storagePending, Is.False);
                Assert.That(fence.terminationReceiptId, Is.Not.Empty);
                Assert.That(fence.storageAbort, Is.Not.Null, string.Join("\n", fixture.Host.Failures));
                Assert.That(fence.commitId, Is.EqualTo(pending.commitId));
                Assert.That(fence.storageWorkId, Is.EqualTo(pending.storageWorkId));
                Assert.That(fence.workerIdentity, Is.EqualTo(pending.workerIdentity));
                Assert.That(fence.deadlineUtcMs, Is.EqualTo(pending.deadlineUtcMs));
                Assert.That(fence.storageAbort.observedCommitId, Is.EqualTo(stage == FlowStorageStage.AfterWriteBeforeComplete
                    ? pending.commitId : pending.predecessorCommitId));
                Assert.That(fence.storageAbort.requestedAtUtcMs, Is.EqualTo(requestedAt));
                Assert.That(fence.storageAbort.reportDeadlineUtcMs, Is.EqualTo(requestedAt + FlowStepExecutor.ImmediateStopReleaseTimeoutMs + 5000));
                await WithStorageOwner(fixture, false, async (core, owner) => {
                    owner.RestoreStored();
                    await fixture.UntilOwner(owner, () => core.SuiteState?.terminal == true || !string.IsNullOrEmpty(core.InitialRecoveryError),
                        "Restore exact interrupted bytes and finalize Aborted");
                    Assert.That(core.InitialRecoveryError, Is.Empty, string.Join("\n", fixture.Host.Failures));
                    Assert.That(core.SuiteState.status, Is.EqualTo("Aborted"));
                    Assert.That(core.SuiteState.operationId, Is.EqualTo(pending.operationId));
                    Assert.That(core.SuiteState.suiteRunId, Is.EqualTo(pending.suiteRunId));
                    Assert.That(((IFlowHandoffDiagnostics)core).GetHandoffDiagnostic().terminalChecksSatisfied, Is.False,
                        "Skipped business cleanup remains incomplete task evidence.");
                    Assert.That(((IFlowHandoffDiagnostics)core).GetHandoffDiagnostic().blocksSuccessor, Is.False,
                        "No owned native work remains; skipped business cleanup alone cannot poison successor admission.");
                });
                Assert.That(fixture.FactoryCalls, Is.EqualTo(factories));
                Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
                Assert.That(fixture.PollCalls, Is.EqualTo(polls));
                Assert.That(fixture.Effects + fixture.CancelCalls + fixture.CleanupCalls + fixture.RestoreCalls, Is.Zero);
                Assert.That(fixture.Host.Journal.Count(item => item.eventType == "checkpoint.interrupted" && item.outcome == "AbortOnlyRestored"), Is.EqualTo(1));
                Assert.That(fixture.Host.Journal.Any(item => item.eventType == "execution.resumed"), Is.False);
            });
        }

        [Test]
        public async Task InterruptedSuiteFinalizationRemainsAbortedAndKeepsOriginalReportDeadline()
        {
            await WithFixture(async fixture => {
                var gate = new Gate(FlowStorageStage.AfterWriteBeforeComplete, armed: false);
                fixture.Gate = gate; fixture.AllowSuccess = true;
                fixture.Host.SessionWriteObserver = () => {
                    if (fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue).storagePhase == "SuiteFinalizationIntent") gate.Arm();
                };
                fixture.Start();
                await fixture.Until(() => gate.Reached.Task.IsCompleted, "Hold Suite finalization before adoption");
                Assert.That(fixture.OriginalNativeTask().IsCompleted, Is.False);
                var pending = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                fixture.AdvanceClock(pending.deadlineUtcMs - fixture.Now - 2000);
                int callbacks = fixture.ExecuteCalls + fixture.Effects + fixture.PollCalls + fixture.CleanupCalls;
                fixture.Owner.InterruptForCompilation(); fixture.Owner.Dispose(); gate.Release();
                await fixture.Until(() => !fixture.StorageOwner.StorageWorkPending, "Persist exact interrupted Suite finalization");
                var fence = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                Assert.That(fence.storageAbort, Is.Not.Null, string.Join("\n", fixture.Host.Failures));
                Assert.That(fence.storageAbort.reportDeadlineUtcMs, Is.EqualTo(pending.deadlineUtcMs));
                Assert.That(fence.storageAbort.releaseDeadlineUtcMs, Is.LessThanOrEqualTo(pending.deadlineUtcMs));
                await WithStorageOwner(fixture, false, async (core, owner) => {
                    owner.RestoreStored();
                    await fixture.UntilOwner(owner, () => core.SuiteState?.terminal == true || !string.IsNullOrEmpty(core.InitialRecoveryError),
                        "Write Aborted Suite report within its original budget");
                    Assert.That(core.InitialRecoveryError, Is.Empty, string.Join("\n", fixture.Host.Failures));
                    Assert.That(core.SuiteState.status, Is.EqualTo("Aborted"));
                    Assert.That(core.SuiteState.reportDeadlineUtcMs, Is.EqualTo(pending.deadlineUtcMs));
                    Assert.That(core.SuiteState.caseRuns.Single().originalStatus, Is.EqualTo("Succeeded"));
                });
                Assert.That(fixture.ExecuteCalls + fixture.Effects + fixture.PollCalls + fixture.CleanupCalls, Is.EqualTo(callbacks));
                Assert.That(fixture.RestoreCalls, Is.Zero);
            });
        }

        [Test]
        public async Task InterruptedCheckpointCanFinalizeWithoutReloadAndNeverRunAdoptionEffect()
        {
            await WithFixture(async fixture => {
                var gate = new Gate(FlowStorageStage.AfterWriteBeforeComplete, armed: false);
                fixture.Gate = gate; fixture.AfterEffect = gate.Arm;
                int adoptedEffects = 0;
                fixture.AfterCommittedPhase = phase => phase.AfterObservation(() => adoptedEffects++);
                fixture.Start();
                await fixture.Until(() => gate.Reached.Task.IsCompleted, "Suspend PhaseObservation after exact write");
                Assert.That(fixture.OriginalNativeTask().IsCompleted, Is.False);
                fixture.Owner.InterruptForCompilation();
                gate.Release();
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true
                    || !fixture.StorageOwner.StorageWorkPending && !string.IsNullOrEmpty(fixture.Executor.InitialRecoveryError),
                    "Finalize original interrupted run");
                Assert.That(fixture.Executor.InitialRecoveryError, Is.Empty, string.Join("\n", fixture.Host.Failures));
                Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Aborted"));
                Assert.That(adoptedEffects, Is.Zero);
                Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
                Assert.That(fixture.Effects, Is.EqualTo(1));
                Assert.That(fixture.CancelCalls + fixture.CleanupCalls + fixture.RestoreCalls, Is.Zero);
            });
        }

        [TestCase("bytes")]
        [TestCase("deadline")]
        [TestCase("owner")]
        public async Task InterruptedCheckpointRestoreRejectsChangedEvidence(string mutation)
        {
            await WithFixture(async fixture => {
                var gate = new Gate(FlowStorageStage.AfterWriteBeforeComplete, armed: false);
                fixture.Gate = gate; fixture.AfterExecuteProposal = gate.Arm;
                fixture.Start();
                await fixture.Until(() => gate.Reached.Task.IsCompleted, "Suspend original write before termination");
                Assert.That(fixture.OriginalNativeTask().IsCompleted, Is.False);
                fixture.Owner.InterruptForCompilation(); fixture.Owner.Dispose(); gate.Release();
                await fixture.Until(() => !fixture.StorageOwner.StorageWorkPending, "Persist original abort-only evidence");
                var fence = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                Assert.That(fence.storageAbort, Is.Not.Null, string.Join("\n", fixture.Host.Failures));
                if (mutation == "bytes") await Task.Run(() => File.AppendAllText(fixture.StorePath + ".suite", " "));
                if (mutation == "deadline") fixture.AdvanceClock(fence.storageAbort.reportDeadlineUtcMs - fixture.Now + 1);
                if (mutation == "owner") fixture.Host.Lifecycle = "different-owner";
                string raw = fixture.Host.OnlySessionValue;
                await WithStorageOwner(fixture, false, async (core, owner) => {
                    owner.RestoreStored();
                    await fixture.UntilOwner(owner, () => !core.InitialRecoveryPending, "Observe strict restore refusal");
                    Assert.That(core.InitialRecoveryError, Is.EqualTo("FLOW_V2_RESTORE_UNVERIFIED"));
                    Assert.That(core.SuiteState, Is.Null);
                });
                Assert.That(fixture.Host.OnlySessionValue, Is.EqualTo(raw));
                Assert.That(fixture.Effects + fixture.CancelCalls + fixture.CleanupCalls + fixture.RestoreCalls, Is.Zero);
            });
        }

        [Test]
        public async Task InterruptedCheckpointCannotRestoreOrOverwriteSessionWhileWriterIsPending()
        {
            await WithFixture(async fixture => {
                var gate = new Gate(FlowStorageStage.BeforeWrite, armed: false);
                fixture.Gate = gate; fixture.AfterExecuteProposal = gate.Arm;
                fixture.Start();
                await fixture.Until(() => gate.Reached.Task.IsCompleted, "Suspend original writer");
                var native = fixture.OriginalNativeTask();
                fixture.Owner.InterruptForCompilation(); fixture.Owner.Dispose();
                Assert.That(native.IsCompleted, Is.False);
                await WithStorageOwner(fixture, false, async (core, owner) => {
                    owner.RestoreStored();
                    await fixture.UntilOwner(owner, () => !core.InitialRecoveryPending, "Pending writer is never inferred terminated");
                    Assert.That(core.InitialRecoveryError, Is.EqualTo("FLOW_V2_RESTORE_UNVERIFIED"));
                });
                var changed = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                changed.detail = "controlled concurrent Session owner";
                string raw = fixture.Host.EncodeV2SessionFence(changed);
                fixture.Host.ReplaceOnlySessionValue(raw);
                gate.Release();
                await fixture.Until(() => !fixture.StorageOwner.StorageWorkPending, "Observe failed original owner without replacing changed Session");
                Assert.That(fixture.Host.OnlySessionValue, Is.EqualTo(raw));
                Assert.That(fixture.Host.Failures.Any(error => error.Message == "FLOW_V2_SESSION_PREDECESSOR_CHANGED"), Is.True);
                Assert.That(fixture.Effects + fixture.CancelCalls + fixture.CleanupCalls + fixture.RestoreCalls, Is.Zero);
            });
        }

        [Test]
        public async Task InterruptedNativeTaskRemainsBlockedUntilItsActualTermination()
        {
            await WithFixture(async fixture => {
                fixture.RequestedNativeKind = FlowNativeResourceKind.Snapshot;
                fixture.Host.Resources.Enabled = fixture.Host.Resources.EnableAsyncSnapshot = true;
                fixture.Host.Resources.ReturnPartialNativeFailure = true;
                fixture.Start();
                await fixture.Until(() => fixture.Host.Resources.NativeStarted.Task.IsCompleted, "Suspend actual native operation");
                var native = fixture.Host.Resources.OriginalAsyncTask;
                Assert.That(native.IsCompleted, Is.False);
                Assert.That(fixture.OriginalNativeTask().IsCompleted, Is.False);
                fixture.Owner.InterruptForCompilation(); fixture.Owner.Dispose();
                await fixture.Pump(2);
                var pending = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                Assert.That(pending.storagePending, Is.True);
                Assert.That(pending.terminationReceiptId, Is.Null.Or.Empty);
                Assert.That(pending.storageAbort, Is.Null);
                fixture.Host.Resources.ReleaseNative();
                await fixture.Until(() => !fixture.StorageOwner.StorageWorkPending, "Observe original native and writer termination");
                Assert.That(native.IsCompleted, Is.True);
                var ended = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                Assert.That(ended.terminationReceiptId, Is.Not.Empty);
                Assert.That(ended.storageFailed, Is.True);
                Assert.That(ended.storageAbort, Is.Null, "Native effects cannot be recovered by pure-checkpoint evidence.");
                Assert.That(fixture.Effects + fixture.Host.Resources.NativeEffects + fixture.CancelCalls + fixture.CleanupCalls, Is.Zero);
            });
        }

        [Test]
        public async Task FailedWriterTerminationAloneDoesNotAuthorizeRestore()
        {
            await WithFixture(async fixture => {
                fixture.Gate = new Gate(FlowStorageStage.BeforeWrite);
                fixture.Start();
                await fixture.Until(() => fixture.Gate.Reached.Task.IsCompleted, "Suspend real acceptance IO");
                Assert.That(fixture.OriginalNativeTask().IsCompleted, Is.False);
                fixture.Gate.Released.TrySetException(new IOException("controlled write failure without safety stop"));
                await fixture.Until(() => !fixture.StorageOwner.StorageWorkPending, "Observe physical termination despite failure");
                var fence = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                Assert.That(fence.storageFailed, Is.True);
                Assert.That(fence.storagePending, Is.False);
                Assert.That(fence.terminationReceiptId, Is.Not.Empty);
                Assert.That(fence.storageAbort, Is.Null);
                Assert.That(fixture.Host.OnlySessionValue, Does.Not.Contain("storageAbort"), "Legacy optional-field encoding remains exact.");
                fixture.Owner.Dispose();
                await WithStorageOwner(fixture, false, async (core, owner) => {
                    owner.RestoreStored();
                    await fixture.UntilOwner(owner, () => !core.InitialRecoveryPending, "Reject termination without a verified checkpoint");
                    Assert.That(core.InitialRecoveryError, Is.EqualTo("FLOW_V2_RESTORE_UNVERIFIED"));
                    Assert.That(fixture.Host.Failures.Last().Message, Is.EqualTo("FLOW_V2_STORAGE_RESULT_UNVERIFIED"),
                        "A proven ended writer must not be diagnosed as still unverified termination.");
                });
                Assert.That(fixture.ExecuteCalls + fixture.Effects, Is.Zero);
            });
        }
    }
}
