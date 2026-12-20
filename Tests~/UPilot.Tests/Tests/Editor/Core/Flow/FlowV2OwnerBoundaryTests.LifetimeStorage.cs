using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task PhaseEffectWaitsForDurableObservationAndIsNotDispatchedOnStorageFailure(bool failStorage)
        {
            var fixture = new Fixture();
            int dispatches = 0;
            var gate = new Gate(FlowStorageStage.BeforeWrite, armed: false);
            fixture.Gate = gate;
            fixture.AfterEffect = gate.Arm;
            fixture.AfterCommittedPhase = phase => phase.AfterObservation(() => {
                fixture.Host.RequireMainThread();
                var fence = fixture.Host.DecodeV2SessionFence(fixture.Host.OnlySessionValue);
                Assert.That(fence.storagePending, Is.False);
                Assert.That(fence.storageFailed, Is.False);
                Assert.That(fence.terminationReceiptId, Is.Not.Empty);
                var accepted = (FlowSuiteCheckpointV2)Fixture.AcceptedField.GetValue(fixture.Executor);
                Assert.That(accepted.activeChild.phaseReceipts.Single(p => p.ticketId == phase.TicketId).state, Is.EqualTo("Observed"));
                dispatches++;
            });
            try
            {
                fixture.Start();
                await fixture.Until(() => gate.Reached.Task.IsCompleted, "Hold the original PhaseObservation writer");
                Assert.That(fixture.Effects, Is.EqualTo(1));
                Assert.That(dispatches, Is.Zero, "A pending observation must not trigger Domain Reload.");
                fixture.Host.FailSessionWrites = failStorage;
                gate.Release();
                await fixture.Until(() => !fixture.StorageOwner.StorageWorkPending, "Observe the original writer termination");
                Assert.That(dispatches, Is.EqualTo(failStorage ? 0 : 1));
                Assert.That(fixture.Host.Failures.Any(), Is.EqualTo(failStorage));
                if (!failStorage)
                {
                    fixture.AllowSuccess = true;
                    await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true, "Complete the original occurrence");
                    Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Succeeded"));
                    Assert.That(dispatches, Is.EqualTo(1), "The deferred effect cannot replay.");
                }
            }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected cancellation: " + error); }
            finally
            {
                fixture.Host.FailSessionWrites = false;
                gate.Release();
                await fixture.Close();
            }
        }

        [Test]
        public async Task CurrentLifetimeRecoveryIgnoresHistoricalCorruptionAndRejectsCurrentCorruption()
        {
            await WithFixture(async fixture => {
                string current = NamespacedStore(fixture);
                string historical = Path.Combine(fixture.DirectoryPath, "Flow", "lifetimes",
                    FlowStepRunStore.HashText("retired-service"), "active.json");
                string routeKey = "UPilot.Flow.StorageRoutes/2:" + Path.GetFullPath(fixture.StorePath);
                string historicalFence = "UPilot.SuiteStorage:" + historical + ".suite";
                const string invalid = "{\"storageFormatVersion\":1,\"legacyOptions\":{}}";
                await Task.Run(() => {
                    Directory.CreateDirectory(Path.GetDirectoryName(historical));
                    File.WriteAllText(historical + ".suite", invalid);
                });
                fixture.Host.SetSessionString(routeKey, "2\n" + historical);
                fixture.Host.SetSessionString(historicalFence, invalid);
                for (int reload = 0; reload < 2; reload++)
                    await WithStorageOwner(fixture, true, async (core, owner) => {
                        owner.RestoreStored();
                        await fixture.UntilOwner(owner, () => !core.InitialRecoveryPending,
                            "Observe current-lifetime recovery without adopting historical work");
                        Assert.That(core.InitialRecoveryError, Is.Empty);
                        Assert.That(BoundSuitePath(core), Is.EqualTo(current + ".suite"));
                    });
                foreach (bool corruptFence in new[] { false, true })
                {
                    if (corruptFence)
                        fixture.Host.SetSessionString("UPilot.SuiteStorage:" + current + ".suite", invalid);
                    else await Task.Run(() => {
                        Directory.CreateDirectory(Path.GetDirectoryName(current));
                        File.WriteAllText(current + ".suite", invalid);
                    });
                    await WithStorageOwner(fixture, true, async (core, owner) => {
                        owner.RestoreStored();
                        await fixture.UntilOwner(owner, () => !core.InitialRecoveryPending,
                            "Observe refusal of the original corrupt current-lifetime record");
                        Assert.That(core.InitialRecoveryError, Does.Contain("FLOW_STORAGE_RECOVERY_UNVERIFIED"));
                    });
                }
                Assert.That(fixture.ExecuteCalls + fixture.Effects, Is.Zero);
                Assert.That(fixture.Host.GetSessionString(historicalFence, ""), Is.EqualTo(invalid));
                Assert.That(await Task.Run(() => File.ReadAllText(historical + ".suite")), Is.EqualTo(invalid));
                Assert.That(await Task.Run(() => File.ReadAllText(current + ".suite")), Is.EqualTo(invalid));
            });
        }

        private sealed partial class Host : IFlowLifetimeStorageHost
        {
            public bool UseServiceLifetimeStorage { get; set; }
            internal Func<string, string, Func<bool>> StorageEligibilityCapture;
            Func<bool> IFlowV2ExecutorHost.CaptureWorkerEligibility(string service, string editor)
            {
                RequireMainThread();
                return StorageEligibilityCapture == null ? CaptureWorkerEligibility(service, editor) : StorageEligibilityCapture(service, editor);
            }
            // Isolated fake Session dictionary only; this never touches Unity SessionState.
            internal void SimulateNewEditorSession() { RequireMainThread(); _session.Clear(); }
        }

        private static string NamespacedStore(Fixture f) => Path.Combine(f.DirectoryPath, "Flow", "lifetimes",
            FlowStepRunStore.HashText(f.Host.ServiceLifecycleId), "active.json");
        private static string BoundSuitePath(IFlowExecutor executor) => (string)executor.GetType()
            .GetField("_suiteStoragePath", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(executor);
        private static async Task WithStorageOwner(Fixture fixture, bool useLifetimeStorage,
            Func<IFlowExecutor, IFlowExecutorOwner, Task> body)
        {
            fixture.Host.UseServiceLifetimeStorage = useLifetimeStorage;
            var core = FlowStepExecutor.Create(fixture.Registry, fixture.StorePath, fixture.Host, out var owner, () => fixture.Now);
            Exception primary = null;
            try { await body(core, owner); }
            catch (OperationCanceledException error) { primary = error; Assert.Fail("Unexpected cancellation: " + error); }
            catch (Exception error) { primary = error; throw; }
            finally
            {
                try
                {
                    owner.Dispose();
                    await fixture.UntilOwner(owner, () => !((IFlowV2ExecutorOwner)owner).StorageWorkPending
                        && core.GetType().GetField("_suiteHistoryTask", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(core) == null,
                        "Observe the original storage/history workers during owned cleanup");
                }
                catch (Exception cleanup)
                {
                    if (primary == null) Assert.Fail("Storage cleanup termination unverified: " + cleanup);
                    else TestContext.WriteLine("Original failure retained; cleanup unverified: " + cleanup);
                }
            }
        }











    }
}
