using System;
using System.Threading.Tasks;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task PluginResourceReleaseUsesOriginalOccurrenceAndPhaseDeadline(bool cleaning)
        {
            await WithFixture(async fixture => {
                fixture.AllowSuccess = cleaning;
                if (cleaning) fixture.CleanupRunningTags.Add("action");
                fixture.Start();
                await fixture.Until(() => fixture.Effects == 1 && !fixture.StorageOwner.StorageWorkPending
                    && fixture.Executor.State?.steps[0].stage == (cleaning ? "Cleaning" : "Executing"), "Original plugin resource phase");
                var state = fixture.Executor.State;
                string occurrence = state.steps[0].instanceId;
                var guard = (IFlowPluginResourceReleaseGuard)fixture.Executor;
                Assert.DoesNotThrow(() => guard.RequirePluginResourceRelease(state.runId, occurrence));
                Assert.Throws<InvalidOperationException>(() => guard.RequirePluginResourceRelease("another-run", occurrence));
                Assert.Throws<InvalidOperationException>(() => guard.RequirePluginResourceRelease(state.runId, "another-occurrence"));
                long originalDeadline = fixture.Executor.ExecutionDeadlineUtcMs;
                fixture.AdvanceClock(originalDeadline - fixture.Now);
                Assert.Throws<TimeoutException>(() => guard.RequirePluginResourceRelease(state.runId, occurrence));
                Assert.That(fixture.Executor.ExecutionDeadlineUtcMs, Is.EqualTo(originalDeadline), "Queries must not renew a cleanup budget.");
            });
        }

        [Test]
        public async Task PluginResourceReleaseIsRevokedWhenTheOriginalOccurrenceEnds()
        {
            await WithFixture(async fixture => {
                fixture.Start();
                await fixture.Until(() => fixture.Effects == 1 && !fixture.StorageOwner.StorageWorkPending, "Original effect");
                var state = fixture.Executor.State;
                string occurrence = state.steps[0].instanceId;
                var guard = (IFlowPluginResourceReleaseGuard)fixture.Executor;
                Assert.DoesNotThrow(() => guard.RequirePluginResourceRelease(state.runId, occurrence));
                fixture.AllowSuccess = true;
                await fixture.Until(() => fixture.Executor.SuiteState?.terminal == true && !fixture.Executor.Busy, "Original complete release and report");
                Assert.Throws<InvalidOperationException>(() => guard.RequirePluginResourceRelease(state.runId, occurrence));
            });
        }
    }
}
