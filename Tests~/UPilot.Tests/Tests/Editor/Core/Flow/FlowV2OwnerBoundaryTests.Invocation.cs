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
        // Generic Core eligibility fixture, not a fabricated NUnit execution context.
        private sealed partial class Host
        {
            internal bool InvocationRequired, InvocationAuthorized, InvocationRevoked;
            internal IFlowExecutor InvocationExecutor;
            internal FlowInvocationIdentity InvocationIdentity;
            public void BindAcceptedInvocation(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity)
            {
                RequireMainThread();
                if (!InvocationRequired) return;
                if (!InvocationAuthorized || InvocationRevoked) throw new InvalidOperationException("FIXTURE_INVOCATION_REQUIRED");
                InvocationExecutor = executor; InvocationIdentity = identity;
            }
            public FlowInvocationDisposition CheckAcceptedInvocation(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity)
            {
                RequireMainThread();
                if (!InvocationRequired) return FlowInvocationDisposition.NotRequired;
                if (InvocationRevoked || !ReferenceEquals(executor, InvocationExecutor) || InvocationIdentity == null || !InvocationIdentity.Matches(identity))
                    return FlowInvocationDisposition.Revoked;
                return InvocationAuthorized ? FlowInvocationDisposition.Authorized : FlowInvocationDisposition.Deferred;
            }
        }
        private static Task PreparedOriginal(Fixture fixture)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            object work = typeof(FlowStepExecutor).GetField("_suiteStorageWork", flags).GetValue(fixture.Executor);
            object transaction = work.GetType().GetField("v2", flags).GetValue(work);
            object prepared = transaction.GetType().GetField("Prepared", flags).GetValue(transaction);
            return (Task)prepared.GetType().GetProperty("Task").GetValue(prepared);
        }
        private static async Task ObservePreparedWithoutOwnerTick(Fixture fixture)
        {
            while (!PreparedOriginal(fixture).IsCompleted)
            {
                Assert.That(fixture.ObservationBudget.Elapsed.TotalSeconds, Is.LessThan(50), "Original prepare did not complete.");
                await Task.Delay(1);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public Task DeferredTimeoutFailureUsesOriginalEvidenceDeadline(bool expireEvidence)
            => WithFixture(async fixture => {
                fixture.Host.InvocationRequired = fixture.Host.InvocationAuthorized = true;
                fixture.AllowSuccess = false;
                fixture.Start();
                await fixture.Until(() => fixture.ExecuteCalls == 1 && !fixture.StorageOwner.StorageWorkPending,
                    "Original action entered");
                long actionDeadline = (long)typeof(FlowStepExecutor).GetProperty("V2CurrentDeadline", Private).GetValue(fixture.Executor);
                fixture.Gate = new Gate(FlowStorageStage.BeforePrepare);
                fixture.AdvanceClock(actionDeadline - fixture.Now);
                fixture.Owner.Tick();
                await fixture.Until(() => fixture.Gate.Reached.Task.IsCompleted, "Failure evidence worker suspended");
                Assert.That(fixture.Gate.Released.Task.IsCompleted, Is.False);
                Assert.That(fixture.StorageOwner.StorageWorkPending, Is.True);
                object work = PrivateField<object>(fixture.Executor, "_suiteStorageWork");
                long deadline = (long)work.GetType().GetField("deadline").GetValue(work);
                int callbacks = fixture.ExecuteCalls + fixture.PollCalls + fixture.CleanupCalls + fixture.CancelCalls;
                fixture.Host.InvocationAuthorized = false;
                try
                {
                    fixture.Owner.Tick();
                    Assert.That(PrivateField<string>(fixture.Executor, "_v2Failure"), Is.Null);
                    Assert.That(PrivateField<object>(fixture.Executor, "_suiteStorageWork"), Is.SameAs(work));
                    Assert.That((long)work.GetType().GetField("deadline").GetValue(work), Is.EqualTo(deadline));
                    if (expireEvidence)
                    {
                        fixture.AdvanceClock(deadline - fixture.Now);
                        fixture.Owner.Tick();
                        Assert.That(PrivateField<string>(fixture.Executor, "_v2Failure"), Is.EqualTo("FLOW_V2_STORAGE_UNVERIFIED"));
                    }
                    Assert.That(fixture.ExecuteCalls + fixture.PollCalls + fixture.CleanupCalls + fixture.CancelCalls, Is.EqualTo(callbacks));
                }
                finally
                {
                    fixture.Host.InvocationAuthorized = true;
                    fixture.Gate.Release();
                }
                if (!expireEvidence)
                {
                    await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy,
                        "Original timeout evidence and cleanup completed");
                    Assert.That(fixture.Executor.SuiteState.caseRuns.Single().errorCode, Is.EqualTo("STEP_TIMEOUT"));
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
                }
            });





        private static string InvocationFixtureDeadlineRequest()
        {
            // One ordinary Case; same explicit Host/session boundary lifecycle.
            const string lifecycle = "{\"version\":1,\"providerId\":\"controlled-invocation-provider\",\"acquire\":["
                + "{\"key\":\"baseline\",\"resource\":\"Host\",\"operation\":\"Prepare\",\"arguments\":{}},"
                + "{\"key\":\"session\",\"resource\":\"UiSession\",\"operation\":\"Create\",\"arguments\":{}},"
                + "{\"key\":\"bind\",\"resource\":\"UiSession\",\"operation\":\"Bind\",\"arguments\":{}}],\"release\":["
                + "{\"key\":\"detach\",\"resource\":\"UiSession\",\"operation\":\"Detach\",\"arguments\":{}},"
                + "{\"key\":\"dispose\",\"resource\":\"UiSession\",\"operation\":\"Dispose\",\"arguments\":{}}]}";
            return RuntimeFixtureRequest(lifecycle);
        }

    }
}
