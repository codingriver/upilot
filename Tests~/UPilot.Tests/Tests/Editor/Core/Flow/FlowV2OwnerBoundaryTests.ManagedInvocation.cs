using System;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private sealed partial class Host : IFlowManagedInvocationHost
        {
            internal ManagedInvocationFixture ManagedInvocation;
            public void AdvanceAcceptedInvocation(IFlowExecutor executor, FlowPlan plan, FlowInvocationIdentity identity,
                FlowFixtureSnapshot fixtures, bool ending, long now, Action originalOwner) =>
                ManagedInvocation?.Advance(identity, fixtures, ending);
            public FlowInvocationDisposition CheckScopedInvocation(IFlowExecutor executor, FlowPlan plan,
                FlowInvocationIdentity identity, FlowFixtureSnapshot fixtures) => ManagedInvocation == null
                ? CheckAcceptedInvocation(executor, plan, identity) : ManagedInvocation.Check(identity, fixtures);
        }

        // Controlled native resource observations. No NUnit context is fabricated and no
        // business callbacks run here. Actual production owner/worker calls suspend at
        // the acquisition/release gates under one fixture observation deadline.
        private sealed class ManagedInvocationFixture
        {
            internal readonly TaskCompletionSource<bool> Started = NewSignal(), Acquire = NewSignal();
            internal readonly TaskCompletionSource<bool> ReleaseStarted = NewSignal(), Release = NewSignal();
            internal FlowInvocationIdentity Identity;
            internal FlowFixtureGroupSnapshot Original;
            internal int Launches;
            internal bool ReleaseUnverified;
            private bool _ending;
            private static FlowFixtureGroupSnapshot Group(FlowFixtureSnapshot fixtures) => fixtures?.Groups.Single();
            internal void Advance(FlowInvocationIdentity identity, FlowFixtureSnapshot fixtures, bool ending)
            {
                _ending |= ending;
                var group = Group(fixtures);
                if (group?.State == "Acquiring" && Identity == null && !ending)
                {
                    Assert.That(group.ActivationId, Is.Not.Empty);
                    Assert.That(group.AcquireDeadlineUtcMs, Is.GreaterThan(0));
                    Identity = identity; Original = group; Launches++; Started.TrySetResult(true);
                }
                if (Identity != null)
                {
                    Assert.That(identity.Matches(Identity), Is.True, "A native wait must preserve its original parent/deadline.");
                    if (group?.State == "Completed" || ending) ReleaseStarted.TrySetResult(true);
                }
            }
            internal FlowInvocationDisposition Check(FlowInvocationIdentity identity, FlowFixtureSnapshot fixtures)
            {
                if (ReleaseUnverified) return FlowInvocationDisposition.ReleaseUnverified;
                if (_ending) return FlowInvocationDisposition.NotRequired;
                var group = Group(fixtures);
                if (group == null || group.State == "NotAcquired") return FlowInvocationDisposition.NotRequired;
                if (Identity == null || !Acquire.Task.IsCompleted) return FlowInvocationDisposition.Deferred;
                if (group.State == "Completed") return Release.Task.IsCompleted
                    ? FlowInvocationDisposition.NotRequired : FlowInvocationDisposition.Deferred;
                return FlowInvocationDisposition.Authorized;
            }
            internal void Close() { Acquire.TrySetResult(true); Release.TrySetResult(true); }
        }

        private static string ManagedMixedRequest()
        {
            var request = FlowJsonCodec.ParseObject(BoundaryFixtureRequest());
            var rows = FlowJsonSchema.Property(request, "selection");
            rows.AddFirst(FlowJsonCodec.ParseJson("{\"selectionId\":\"before\",\"caseId\":\"case\",\"inputs\":{}}"));
            rows.Add(FlowJsonCodec.ParseJson("{\"selectionId\":\"after\",\"caseId\":\"case\",\"inputs\":{}}"));
            return FlowCanonicalJson.Write(request);
        }

        [Test]
        public Task ManagedNativeBoundaryPreservesSerialOrderAndSharedFixtureUntilVerifiedRelease()
            => WithFixture(async fixture => {
                var host = fixture.Host.ManagedInvocation = new ManagedInvocationFixture();
                fixture.Host.Resources.EnableFixtureSequence = true;
                fixture.AllowSuccess = true;
                try
                {
                    fixture.Start();
                    await fixture.Until(() => host.Started.Task.IsCompleted, "Original native host acquisition requested");
                    Assert.That(host.Acquire.Task.IsCompleted, Is.False);
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(1), "Only the preceding ordinary Case may run.");
                    Assert.That(fixture.Host.Resources.NativeEffects, Is.Zero);
                    for (int i = 0; i < 3; i++) fixture.Owner.Tick();
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
                    Assert.That(host.Launches, Is.EqualTo(1));
                    host.Acquire.TrySetResult(true);
                    await fixture.Until(() => host.ReleaseStarted.Task.IsCompleted, "Both shared members and fixture release completed");
                    Assert.That(host.Release.Task.IsCompleted, Is.False);
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(3));
                    Assert.That(fixture.Host.Resources.ExecutedOperations.Count(op => op == FlowNativeResourceOperation.Create), Is.EqualTo(1));
                    Assert.That(fixture.Host.Resources.ExecutedOperations.Count(op => op == FlowNativeResourceOperation.Dispose), Is.EqualTo(1));
                    for (int i = 0; i < 3; i++) fixture.Owner.Tick();
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(3), "RunFinished without verified Runner release cannot admit the following Case.");
                    host.Release.TrySetResult(true);
                    await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy,
                        "Original mixed batch completion");
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(4));
                    Assert.That(fixture.Executor.SuiteState.caseRuns.Select(row => row.rowId), Is.EqualTo(new[] { "before", "row0", "row1", "after" }));
                    Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Succeeded"));
                    Assert.That(host.Launches, Is.EqualTo(1));
                }
                finally { host.Close(); }
            }, ManagedMixedRequest());

        [Test]
        public Task ManagedNativeCancellationDoesNotStartRemainingCases()
            => WithFixture(async fixture => {
                var host = fixture.Host.ManagedInvocation = new ManagedInvocationFixture();
                fixture.Host.Resources.EnableFixtureSequence = true;
                fixture.AllowSuccess = true;
                try
                {
                    fixture.Start();
                    await fixture.Until(() => host.Started.Task.IsCompleted, "Native host request");
                    fixture.AllowSuccess = false;
                    host.Acquire.TrySetResult(true);
                    await fixture.Until(() => fixture.ExecuteCalls == 2 && !fixture.StorageOwner.StorageWorkPending,
                        "First native member actually suspended");
                    Assert.That(fixture.Executor.SuiteState.terminal, Is.False);
                    fixture.Executor.RequestSuiteCancel();
                    fixture.AllowSuccess = true;
                    await fixture.Until(() => host.ReleaseStarted.Task.IsCompleted, "Canceled fixture release");
                    Assert.That(host.Release.Task.IsCompleted, Is.False);
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(2));
                    host.Release.TrySetResult(true);
                    await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Canceled mixed batch terminal");
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(2));
                    Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Canceled"));
                    Assert.That(fixture.Executor.SuiteState.caseRuns.Skip(2).All(row => !row.startIntent), Is.True);
                }
                finally { host.Close(); }
            }, ManagedMixedRequest());

        [Test]
        public Task ManagedNativeReleaseFailureStopsFollowingCaseAndReportsUnverifiedCleanup()
            => WithFixture(async fixture => {
                var host = fixture.Host.ManagedInvocation = new ManagedInvocationFixture();
                fixture.Host.Resources.EnableFixtureSequence = true;
                fixture.AllowSuccess = true;
                try
                {
                    fixture.Start();
                    await fixture.Until(() => host.Started.Task.IsCompleted, "Native acquisition suspended");
                    host.Acquire.TrySetResult(true);
                    await fixture.Until(() => host.ReleaseStarted.Task.IsCompleted, "Fixture released but native Runner still suspended");
                    Assert.That(host.Release.Task.IsCompleted, Is.False);
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(3));
                    host.ReleaseUnverified = true;
                    await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Unverified native release report");
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(3));
                    Assert.That(host.Launches, Is.EqualTo(1));
                    Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Aborted"));
                    Assert.That(fixture.Executor.SuiteState.errorCode, Is.EqualTo("FLOW_ORIGINAL_INVOCATION_RELEASE_UNVERIFIED"));
                    Assert.That(fixture.Executor.SuiteState.cleanupOutcome, Is.EqualTo("Unverified"));
                    Assert.That(fixture.Executor.SuiteState.caseRuns.Last().startIntent, Is.False);
                }
                finally { host.Close(); }
            }, ManagedMixedRequest());

        [Test]
        public Task ManagedNativeDisposalEndsHostWithoutBusinessCleanupOrReplay()
            => WithFixture(async fixture => {
                var host = fixture.Host.ManagedInvocation = new ManagedInvocationFixture();
                fixture.Host.Resources.EnableFixtureSequence = true;
                fixture.AllowSuccess = true;
                try
                {
                    fixture.Start();
                    await fixture.Until(() => host.Started.Task.IsCompleted, "Native acquisition actually suspended before reset");
                    Assert.That(host.Acquire.Task.IsCompleted, Is.False);
                    int polls = fixture.PollCalls, cleanup = fixture.CleanupCalls;
                    fixture.Owner.Dispose();
                    Assert.That(host.ReleaseStarted.Task.IsCompleted, Is.True, "Disposal must stop the original native host.");
                    host.Close();
                    for (int i = 0; i < 3; i++) fixture.Owner.Tick();
                    Assert.That(host.Launches, Is.EqualTo(1));
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
                    Assert.That(fixture.PollCalls, Is.EqualTo(polls));
                    Assert.That(fixture.CleanupCalls, Is.EqualTo(cleanup));
                    Assert.That(fixture.CancelCalls, Is.Zero);
                    Assert.That(fixture.Host.Resources.NativeEffects, Is.Zero);
                }
                finally { host.Close(); }
            }, ManagedMixedRequest());

        [Test]
        public Task ManagedNativeAcquireTimeoutKeepsOriginalDeadlineAndNeverReplaysLaunch()
            => WithFixture(async fixture => {
                var host = fixture.Host.ManagedInvocation = new ManagedInvocationFixture();
                fixture.Host.Resources.EnableFixtureSequence = true;
                fixture.AllowSuccess = true;
                try
                {
                    fixture.Start();
                    await fixture.Until(() => host.Started.Task.IsCompleted, "Native host waiting at original acquisition gate");
                    Assert.That(host.Acquire.Task.IsCompleted, Is.False);
                    fixture.AdvanceClock(host.Original.AcquireDeadlineUtcMs - fixture.Now);
                    await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Original acquire deadline failure");
                    Assert.That(fixture.ExecuteCalls, Is.EqualTo(1));
                    Assert.That(fixture.Host.Resources.NativeEffects, Is.Zero);
                    Assert.That(host.Launches, Is.EqualTo(1));
                    Assert.That(fixture.Executor.SuiteState.status, Is.EqualTo("Aborted"));
                    Assert.That(fixture.Executor.SuiteState.errorCode, Is.EqualTo("FLOW_FIXTURE_ORIGINAL_PHASE_DEADLINE_EXPIRED"));
                }
                finally { host.Close(); }
            }, ManagedMixedRequest());
    }
}
