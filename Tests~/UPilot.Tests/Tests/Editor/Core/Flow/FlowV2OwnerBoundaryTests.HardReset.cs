using System;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private sealed partial class Host : IFlowStorageGenerationHost
        {
            public string FlowStorageGeneration { get; set; } = "0";
        }

        [Test]
        public async Task HardResetDisposalSkipsPollCancelCleanupFinallyAndLaterCases()
        {
            await WithFixture(async fixture => {
                fixture.Start();
                await fixture.Until(() => fixture.Effects == 1 && !fixture.StorageOwner.StorageWorkPending,
                    "Observe one actual business effect before reset");
                Assert.That(((IFlowResettableExecutor)fixture.Executor).HasResettableWork, Is.True);
                int polls = fixture.PollCalls;
                fixture.Owner.Dispose();
                fixture.AllowSuccess = true;
                for (int i = 0; i < 5; i++) fixture.Owner.Tick();
                Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
                Assert.That(fixture.PollCalls, Is.EqualTo(polls));
                Assert.That(fixture.CancelCalls + fixture.CleanupCalls, Is.Zero);
                Assert.That(((IFlowResettableExecutor)fixture.Executor).HasResettableWork, Is.False);
            }, Request.Replace("\"children\":[]", "\"children\":[" + ActionNode("must-not-finally") + "]"));
        }

        [Test]
        public async Task HardResetRevokesOriginalSuspendedWriterBeforeAnyBusinessEffect()
        {
            await WithFixture(async fixture => {
                var gate = new Gate(FlowStorageStage.BeforeWrite);
                fixture.Gate = gate;
                fixture.Start();
                await fixture.Until(() => gate.Reached.Task.IsCompleted, "Suspend the real original writer");
                Assert.That(fixture.StorageOwner.StorageWorkPending, Is.True);
                Assert.That(fixture.ExecuteCalls, Is.Zero);
                fixture.Owner.Dispose();
                gate.Release();
                await fixture.Until(() => !fixture.StorageOwner.StorageWorkPending, "Observe revoked writer termination");
                Assert.That(fixture.ExecuteCalls + fixture.CancelCalls + fixture.CleanupCalls, Is.Zero);
                Assert.That(((IFlowResettableExecutor)fixture.Executor).HasResettableWork, Is.False);
            });
        }

        [Test]
        public async Task HardResetNamespaceBypassesBrokenRecoveryAndReloadNeverAdoptsIt()
        {
            await WithFixture(async fixture => {
                string old = NamespacedStore(fixture) + ".suite";
                const string broken = "{broken checkpoint";
                await Task.Run(() => { Directory.CreateDirectory(Path.GetDirectoryName(old)); File.WriteAllText(old, broken); });
                await WithStorageOwner(fixture, true, async (core, owner) => {
                    owner.RestoreStored();
                    await fixture.UntilOwner(owner, () => !core.InitialRecoveryPending, "Observe failed original recovery");
                    Assert.That(core.InitialRecoveryError, Is.Not.Empty);
                    Assert.That(((IFlowResettableExecutor)core).HasResettableWork, Is.True);
                });
                fixture.Host.SetSessionString("UPilot.Flow.StorageRoutes/2:" + Path.GetFullPath(fixture.StorePath), "corrupt old route index");
                fixture.Host.FlowStorageGeneration = Guid.NewGuid().ToString("N");
                for (int reload = 0; reload < 2; reload++)
                    await WithStorageOwner(fixture, true, async (core, owner) => {
                        owner.RestoreStored();
                        await fixture.UntilOwner(owner, () => !core.InitialRecoveryPending, "Observe reset namespace recovery");
                        Assert.That(core.InitialRecoveryError, Is.Empty);
                        Assert.That(((IFlowResettableExecutor)core).HasResettableWork, Is.False);
                        Assert.That(BoundSuitePath(core), Does.Contain(fixture.Host.FlowStorageGeneration));
                        Assert.That(BoundSuitePath(core), Is.Not.EqualTo(old));
                    });
                Assert.That(await Task.Run(() => File.ReadAllText(old)), Is.EqualTo(broken), "Reset retains evidence.");
                Assert.That(fixture.ExecuteCalls + fixture.CancelCalls + fixture.CleanupCalls, Is.Zero);
            });
        }
    }
}
