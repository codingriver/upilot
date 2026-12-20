using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private static FlowSuiteCheckpointV2 SnapshotParent(Fixture fixture) =>
            (FlowSuiteCheckpointV2)Fixture.AcceptedField.GetValue(fixture.Executor);
        private static FlowResourceCheckpoint SnapshotReceipt(Fixture fixture) =>
            SnapshotParent(fixture)?.activeChild?.resourceReceipts.SingleOrDefault(item => item.kind == "Snapshot");
        private static long OriginalActionDeadline(Fixture fixture) =>
            (long)typeof(FlowStepExecutor).GetProperty("V2CurrentDeadline", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(fixture.Executor);

        private static async Task ReachSnapshotVerifyIntent(Fixture fixture)
        {
            fixture.RequestedNativeKind = FlowNativeResourceKind.Snapshot;
            fixture.Host.Resources.Enabled = fixture.Host.Resources.EnableAsyncSnapshot =
                fixture.Host.Resources.EnableSnapshotLifecycle = true;
            fixture.Start();
            await fixture.Until(() => fixture.Host.Resources.NativeStarted.Task.IsCompleted, "Suspend native Snapshot acquire");
            var native = fixture.Host.Resources.OriginalAsyncTask;
            var worker = fixture.OriginalNativeTask();
            long deadline = SnapshotReceipt(fixture).deadlineUtcMs;
            Assert.That(native.IsCompleted || worker.IsCompleted, Is.False);
            await fixture.Pump(2);
            Assert.That(SnapshotReceipt(fixture).deadlineUtcMs, Is.EqualTo(deadline));
            Assert.That(fixture.Host.Resources.SnapshotReleaseCalls, Is.Zero);
            fixture.Host.Resources.ReleaseNative();
            await fixture.Until(() => SnapshotReceipt(fixture)?.operation == "Verify"
                && SnapshotReceipt(fixture).state == "IntentCommitted" && !fixture.StorageOwner.StorageWorkPending,
                "Commit original Verify intent after capture completion");
            Assert.That(native.IsCompleted && worker.IsCompleted, Is.True);
            Assert.That(fixture.Host.Resources.NativeOwnedHandles, Is.Zero);
            Assert.That(fixture.Host.Resources.NativeReleaseEffects, Is.EqualTo(1));
            Assert.That(fixture.Host.Resources.ExecutedOperations.Count(item => item == FlowNativeResourceOperation.Acquire), Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SnapshotVerifyTimeoutUsesOriginalReleaseBudgetAndNeverReplays(bool expireFinalization)
        {
            await WithFixture(async fixture => {
                await ReachSnapshotVerifyIntent(fixture);
                string resourceId = SnapshotReceipt(fixture).resourceId;
                long verifyDeadline = SnapshotReceipt(fixture).deadlineUtcMs;
                fixture.AdvanceClock(verifyDeadline - fixture.Now);
                await fixture.Until(() => SnapshotReceipt(fixture)?.state == "Unknown"
                    && !fixture.StorageOwner.StorageWorkPending, "Observe expired original Verify");
                Assert.That(SnapshotReceipt(fixture).operation, Is.EqualTo("Verify"));
                Assert.That(SnapshotReceipt(fixture).deadlineUtcMs, Is.EqualTo(verifyDeadline));
                Assert.That(fixture.Host.Resources.SnapshotVerifyCalls, Is.Zero, "Expired Verify must not dispatch.");
                var timeout = fixture.Host.Failures.OfType<TimeoutException>().First(error => error.Message.StartsWith("STEP_TIMEOUT:"));
                Assert.That(timeout.Message, Does.Contain("kind=Snapshot").And.Contain("operation=Verify")
                    .And.Contain("nativePhase=captured").And.Contain("persistenceStatus=pending"));
                Assert.That(timeout.Message, Does.Not.Contain("test-only-private"));
                await fixture.Until(() => SnapshotParent(fixture)?.activeChild?.header.finalizationDeadlineUtcMs > 0
                    && !fixture.StorageOwner.StorageWorkPending, "Commit original finalization budget");
                long releaseDeadline = SnapshotParent(fixture).activeChild.header.finalizationDeadlineUtcMs;
                if (expireFinalization) fixture.AdvanceClock(releaseDeadline - fixture.Now);
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy,
                    "Finish failed Snapshot under its original owner");
                Assert.That(fixture.Executor.SuiteState.status, Is.Not.EqualTo("Succeeded"));
                Assert.That(fixture.Executor.SuiteState.evidenceOutcome, Is.EqualTo("Unverified"));
                Assert.That(fixture.Host.Resources.SnapshotVerifyCalls, Is.Zero);
                Assert.That(fixture.Host.Resources.SnapshotReleaseCalls, Is.EqualTo(expireFinalization ? 0 : 1));
                if (!expireFinalization)
                {
                    Assert.That(fixture.Host.Resources.SnapshotReleaseResourceId, Is.EqualTo(resourceId));
                    Assert.That(fixture.Host.Resources.SnapshotReleaseDeadline, Is.EqualTo(releaseDeadline));
                }
                await fixture.Pump(3);
                Assert.That(fixture.Host.Resources.SnapshotReleaseCalls, Is.EqualTo(expireFinalization ? 0 : 1));
            });
        }

        [Test]
        public async Task SnapshotVerifyWorkerDeadlineDoesNotPermitReplayReleaseOrLateAdoption()
        {
            await WithFixture(async fixture => {
                await ReachSnapshotVerifyIntent(fixture);
                long deadline = SnapshotReceipt(fixture).deadlineUtcMs;
                string ticket = SnapshotReceipt(fixture).ticketId;
                fixture.Gate = new Gate(FlowStorageStage.PreparedBeforePermit);
                await fixture.Until(() => fixture.Gate.Reached.Task.IsCompleted, "Suspend actual Verify worker before permit");
                var worker = fixture.OriginalNativeTask();
                Assert.That(worker.IsCompleted, Is.False);
                Assert.That(fixture.Host.Resources.SnapshotVerifyCalls, Is.EqualTo(1));
                fixture.AdvanceClock(deadline - fixture.Now);
                await fixture.Pump(2);
                Assert.That(worker.IsCompleted, Is.False);
                Assert.That(fixture.StorageOwner.StorageWorkPending, Is.True);
                Assert.That(SnapshotReceipt(fixture).ticketId, Is.EqualTo(ticket));
                Assert.That(SnapshotReceipt(fixture).deadlineUtcMs, Is.EqualTo(deadline));
                Assert.That(fixture.Host.Resources.SnapshotReleaseCalls, Is.Zero);
                fixture.Gate.Release();
                await fixture.Until(() => !fixture.StorageOwner.StorageWorkPending, "Observe late original worker termination");
                Assert.That(worker.IsCompleted, Is.True);
                Assert.That(SnapshotReceipt(fixture).verified, Is.False, "Expired worker result cannot be adopted.");
                await fixture.Pump(3);
                Assert.That(fixture.Host.Resources.SnapshotVerifyCalls, Is.EqualTo(1));
                Assert.That(fixture.Host.Resources.SnapshotReleaseCalls, Is.Zero);
                Assert.That(fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue).storageFailed, Is.True);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task StepTimeoutDiagnosticRetainsOriginalDeadlineAndPhase(bool cleanup)
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = cleanup;
                if (cleanup) fixture.CleanupRunningTags.Add("action");
                long deadline = 0;
                if (cleanup) fixture.Host.CallbackEntering = core => {
                    if (fixture.CleanupCalls == 0) return;
                    var draft = typeof(FlowStepExecutor).GetField("_v2Callback", Private).GetValue(core);
                    if ((string)draft.GetType().GetField("Purpose", Private).GetValue(draft) != "Cleanup") return;
                    fixture.Host.CallbackEntering = null;
                    deadline = OriginalActionDeadline(fixture);
                    fixture.AdvanceClock(deadline - fixture.Now);
                };
                fixture.Start();
                string stage = cleanup ? "Cleaning" : "Executing";
                if (!cleanup)
                {
                    await fixture.Until(() => fixture.Effects == 1 && fixture.Executor.State?.steps[0].stage == stage
                        && !fixture.StorageOwner.StorageWorkPending, "Reach timed phase");
                    deadline = OriginalActionDeadline(fixture);
                    fixture.AdvanceClock(deadline - fixture.Now);
                }
                string code = cleanup ? "STEP_CLEANUP_TIMEOUT" : "STEP_TIMEOUT";
                await fixture.Until(() => fixture.Host.Failures.OfType<TimeoutException>()
                    .Any(error => error.Message.StartsWith(code + ":")), "Observe original timeout diagnosis");
                var error = fixture.Host.Failures.OfType<TimeoutException>().Single(value => value.Message.StartsWith(code + ":"));
                Assert.That(error.Message, Does.Contain("stage=" + stage).And.Contain("deadlineUtcMs=" + deadline)
                    .And.Contain("admissionElapsedMs=").And.Contain("executionElapsedMs=")
                    .And.Contain("cleanupElapsedMs=").And.Contain("resources=0"));
            });
        }

        [Test]
        public async Task SnapshotTimeoutDiagnosticBoundsResourcesAndOmitsPrivateFacts()
        {
            await WithFixture(async fixture => {
                fixture.Start();
                await fixture.Until(() => fixture.Effects == 1 && !fixture.StorageOwner.StorageWorkPending, "Reach active occurrence");
                var child = Json<FlowSuiteCheckpointV2>.Read(Json<FlowSuiteCheckpointV2>.Write(SnapshotParent(fixture))).activeChild;
                var record = child.header.steps[child.header.cursor];
                child.resourceReceipts = Enumerable.Range(0, 9).Select(index => new FlowResourceCheckpoint {
                    resourceId = "diagnostic-resource-" + index, instanceId = record.instanceId, kind = "Snapshot",
                    operation = "Verify", state = "Unknown", deadlineUtcMs = OriginalActionDeadline(fixture),
                    ownedFactsJson = index == 7 ? "{invalid" : NativeResources.SnapshotFacts,
                }).ToArray();
                var method = typeof(FlowStepExecutor).GetMethod("V2TimeoutDiagnostic", BindingFlags.Instance | BindingFlags.NonPublic);
                string message = (string)method.Invoke(fixture.Executor, new object[] { child, record, "STEP_TIMEOUT", fixture.Now });
                Assert.That(message, Does.Contain("resources=9").And.Contain("resourcesTruncated=true")
                    .And.Contain("nativeTimingUnavailable=").And.Contain("nativeStartedAtUtcMs=100").And.Contain("nativeEndedAtUtcMs=200"));
                Assert.That(message, Does.Not.Contain("diagnostic-resource-8").And.Not.Contain("test-only-private")
                    .And.Not.Contain("ownerToken"));
            });
        }
    }
}
