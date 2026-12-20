using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private sealed partial class Host : IFlowV2RestoreAdmissionHost
        {
            internal Action RestoreWorkerProbe;
            internal bool RestoreAdmissionPending;
            internal string RestoreAdmissionError;
            internal int RestoreAdmissionCalls;
            public string CheckAcceptedRestoreAdmission(IFlowExecutor executor, FlowPlan plan,
                string expectedServiceLifetime, out bool pending)
            {
                RequireMainThread(); RestoreAdmissionCalls++;
                pending = RestoreAdmissionPending;
                return Lifecycle != expectedServiceLifetime ? "FLOW_SERVICE_LIFETIME_CHANGED"
                    : RestoreAdmissionError ?? PlanAdmissionError;
            }
        }

        // Only the test-owned worker probe blocks. No main-thread wait, Unity APIs,
        // production test stages, extra restore worker or renewable timeout is introduced.
        private sealed class RestoreReadGate : IDisposable
        {
            private readonly Fixture _fixture;
            private readonly ManualResetEventSlim _release = new(false);
            private int _entered;
            internal readonly TaskCompletionSource<bool> Started = NewSignal();
            internal RestoreReadGate(Fixture fixture) { _fixture = fixture; }
            internal void Probe()
            {
                if (Interlocked.CompareExchange(ref _entered, 1, 0) != 0) return;
                if (Thread.CurrentThread.ManagedThreadId == _fixture.Host.MainThreadId)
                    throw new InvalidOperationException("Restore read unexpectedly ran on the owner thread.");
                Started.TrySetResult(true);
                TimeSpan remaining = TimeSpan.FromSeconds(55) - _fixture.ObservationBudget.Elapsed;
                if (remaining <= TimeSpan.Zero || !_release.Wait(remaining))
                    throw new TimeoutException("The original fixture total budget expired while holding the real restore read.");
            }
            internal void Release() => _release.Set();
            public void Dispose() => _release.Dispose();
        }

        private sealed class RestoreIdentity
        {
            private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            internal readonly object Work, Transaction;
            internal readonly Task NativeTask;
            internal readonly string WorkId, WorkerId;
            internal readonly long Deadline;
            internal RestoreIdentity(IFlowExecutor executor)
            {
                Work = executor.GetType().GetField("_suiteStorageWork", Flags).GetValue(executor);
                Assert.That(Work, Is.Not.Null);
                Transaction = Work.GetType().GetField("restoreV2", Flags).GetValue(Work);
                Assert.That(Transaction, Is.Not.Null);
                object Read(string name) => Transaction.GetType().GetField(name, Flags).GetValue(Transaction);
                NativeTask = (Task)Read("NativeTask"); WorkId = (string)Read("WorkId");
                WorkerId = (string)Read("WorkerId"); Deadline = (long)Read("Deadline");
            }
            internal void AssertOriginal(IFlowExecutor executor)
            {
                var current = new RestoreIdentity(executor);
                Assert.That(current.Work, Is.SameAs(Work)); Assert.That(current.Transaction, Is.SameAs(Transaction));
                Assert.That(current.NativeTask, Is.SameAs(NativeTask)); Assert.That(current.WorkId, Is.EqualTo(WorkId));
                Assert.That(current.WorkerId, Is.EqualTo(WorkerId)); Assert.That(current.Deadline, Is.EqualTo(Deadline));
            }
        }

        private static async Task WithRestoredOwner(Fixture fixture,
            Func<IFlowExecutor, IFlowExecutorOwner, IFlowV2ExecutorOwner, Task> body, bool missingRegistry = false)
        {
            fixture.Owner.Dispose();
            var registry = missingRegistry ? new FlowStepRegistry(Array.Empty<FlowStepRegistrationCandidate>(),
                error => Assert.Fail(error.ToString())) : fixture.Registry;
            var restored = FlowStepExecutor.Create(registry, fixture.StorePath, fixture.Host, out var owner, () => fixture.Now);
            var storage = (IFlowV2ExecutorOwner)owner;
            Exception primary = null;
            try { await body(restored, owner, storage); }
            catch (OperationCanceledException error) { primary = error; Assert.Fail("Unexpected restore test cancellation: " + error); }
            catch (Exception error) { primary = error; throw; }
            finally
            {
                fixture.Host.RestoreWorkerProbe = null;
                try
                {
                    owner.Dispose();
                    await fixture.UntilOwner(owner, () => !storage.StorageWorkPending,
                        "Observe original restore worker termination under the fixture total budget");
                }
                catch (Exception cleanup)
                {
                    fixture.Host.ReportDiagnosticFailure(cleanup);
                    if (primary == null) Assert.Fail("Original restore cleanup termination unverified: " + cleanup);
                    else TestContext.Error.WriteLine("Original failure retained; restore cleanup unverified: " + cleanup);
                }
            }
        }

        private static async Task AcceptBeforeAnyBusiness(Fixture fixture)
        {
            fixture.Start();
            await fixture.Until(() => fixture.V2.StartReceipt.Status == FlowStartStatus.Accepted
                && !fixture.StorageOwner.StorageWorkPending, "Adopt the exact initial parent before business dispatch");
            Assert.That(fixture.ExecuteCalls, Is.Zero);
        }







        private static async Task CompleteForTerminalRestore(Fixture f, string status)
        {
            if (status == "Failed") f.FailureTags.Add("action");
            f.AllowSuccess = status == "Succeeded"; f.Start();
            if (status == "TimedOut")
            {
                await f.Until(() => f.Effects == 1 && !f.StorageOwner.StorageWorkPending,
                    "Commit the real action observation before expiring its original execution allowance");
                f.AdvanceClock(120001);
            }
            await f.Until(() => f.Executor.SuiteState?.terminal == true && !f.Executor.Busy,
                "Finish original business outcome and all verified report/cleanup workers");
            Assert.That(f.Executor.SuiteState.status, Is.EqualTo(status));
        }






    }
}
