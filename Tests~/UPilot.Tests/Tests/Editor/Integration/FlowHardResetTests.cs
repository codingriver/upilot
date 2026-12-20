using System;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowHardResetTests
    {
        [Test]
        public async Task ResetRevokesSuspendedStartAndSurvivesScopeRecreation()
        {
            string saved = "0";
            var scope = new FlowResetScope("service", saved, value => saved = value);
            string generation = scope.Begin("mcp-pending", scope.Generation);
            var entered = new TaskCompletionSource<bool>();
            var release = new TaskCompletionSource<bool>();
            int starts = 0;
            async Task StartAfterValidation()
            {
                entered.SetResult(true);
                await release.Task;
                scope.RequireCurrent(generation);
                starts++;
            }
            var task = StartAfterValidation();
            try
            {
                await entered.Task;
                Assert.That(task.IsCompleted, Is.False);
                Assert.That(scope.PendingCount, Is.EqualTo(1));
                scope.Reset();
                Assert.That(scope.PendingCount, Is.Zero);
                release.SetResult(true);
                try { await task; Assert.Fail("The suspended request must be revoked."); }
                catch (OperationCanceledException error) { Assert.That(error.Message, Is.EqualTo("FLOW_HARD_RESET")); }
                Assert.That(starts, Is.Zero);
                var reloaded = new FlowResetScope("service", saved, value => saved = value);
                Assert.Throws<OperationCanceledException>(() => reloaded.Begin("old-queued-start", generation));
                reloaded.Begin("new-start", reloaded.Generation);
                Assert.That(reloaded.PendingCount, Is.EqualTo(1));
            }
            finally
            {
                release.TrySetResult(true);
                try { await task; } catch (OperationCanceledException) { }
            }
        }

        [Test]
        public void LateIntentReleaseCannotRemoveASuccessorWithTheSameId()
        {
            var scope = new FlowResetScope("service", "0", _ => { });
            string original = scope.Begin("same-id", scope.Generation);
            scope.Reset();
            scope.Begin("same-id", scope.Generation);
            scope.End("same-id", original);
            Assert.That(scope.PendingCount, Is.EqualTo(1));
            scope.End("same-id", scope.Generation);
            Assert.That(scope.PendingCount, Is.Zero);
        }

        [Serializable] private sealed class BoundaryEnvelope { public FlowResetSnapshot flowReset; }

        [Test]
        public void AuthoritativeHeartbeatCarriesTheCommittedFlowResetBoundary()
        {
            var method = typeof(UPilotBridge).GetMethod("BuildExecutionStatePayload",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var payload = method.Invoke(UPilotBridge.Instance, new object[] { "flow-reset-test-observation" });
            var serialized = JsonUtility.FromJson<BoundaryEnvelope>(JsonUtility.ToJson(payload));
            var expected = FlowExecutionService.ObserveResetBoundary();
            Assert.That(expected.serviceLifecycleId, Is.Not.Empty);
            Assert.That(serialized.flowReset.serviceLifecycleId, Is.EqualTo(expected.serviceLifecycleId));
            Assert.That(serialized.flowReset.generation, Is.EqualTo(expected.generation));
        }

        [Test]
        public void FailedPersistenceDoesNotPublishAPretendReset()
        {
            var scope = new FlowResetScope("service", "0", _ => throw new InvalidOperationException("disk"));
            scope.Begin("original", "0");
            Assert.Throws<InvalidOperationException>(() => scope.Reset());
            Assert.That(scope.Generation, Is.EqualTo("0"));
            Assert.That(scope.PendingCount, Is.EqualTo(1));
        }

        [Test]
        public void ToolbarRefreshFindsMcpWorkFromIdleAndClearsAfterReset()
        {
            var window = ScriptableObject.CreateInstance<FlowManagementWindow>();
            window.RestoreCatalogOnOpen = false;
            try
            {
                var snapshot = new FlowExecutionService.CurrentSnapshot { initialized = true };
                window.ReadCurrent = () => snapshot;
                window.Refresh(10);
                Assert.That(FlowManagementWindow.CanHardReset(window.Latest), Is.False);
                snapshot = new FlowExecutionService.CurrentSnapshot { initialized = false, error = "recovery failed", hasResettableWork = true };
                window.RefreshIfDue(10 + FlowManagementWindow.RefreshIntervalSeconds);
                Assert.That(FlowManagementWindow.CanHardReset(window.Latest), Is.True);
                int resets = 0;
                window.ResetAllFlows = () => { resets++; snapshot = new FlowExecutionService.CurrentSnapshot { initialized = true }; return new FlowExecutionService.StopReply { changed = true, status = "stopped" }; };
                window.HardResetFlows();
                Assert.That(resets, Is.EqualTo(1));
                Assert.That(FlowManagementWindow.CanHardReset(window.Latest), Is.False);
            }
            finally { EditorWindowTestCleanup.Close(window); }
        }

        [Test]
        public async Task ServiceResetRevokesAllPendingEntrypointsWithoutRestartingServiceOrNUnit()
        {
            var before = FlowExecutionService.GetCurrentSnapshot();
            Assert.That(!before.hasResettableWork || !before.initialized && before.failure != null && !string.IsNullOrEmpty(before.error),
                Is.True, "Only idle or diagnosed frozen recovery is eligible; never interrupt unrelated live Flow work.");
            string lifetime = FlowExecutionService.CurrentFlowServiceLifetime;
            string oldGeneration = FlowExecutionService.CurrentResetGeneration;
            var eligible = FlowExecutionService.CaptureResetEligibility();
            using var runner = FlowExecutionService.BeginPendingFlow("test-runner");
            using var mcp = FlowExecutionService.BeginPendingFlow("test-mcp");
            Assert.That(FlowExecutionService.GetCurrentSnapshot().hasResettableWork, Is.True);
            Assert.That(FlowExecutionService.HardResetAllFlows().changed, Is.True);
            Assert.That(eligible(), Is.False);
            Assert.That(FlowExecutionService.CurrentFlowServiceLifetime, Is.EqualTo(lifetime));
            Assert.That(FlowExecutionService.CurrentResetGeneration, Is.Not.EqualTo(oldGeneration));
            var rejected = FlowStepJsonCodec.ParseObject(FlowExecutionService.RouteFlowRequestJson("start", "invalid plan",
                "queued-before-reset", "", "", "", oldGeneration));
            Assert.That(FlowSchemaApi.Property(rejected, "code")?.Value, Is.EqualTo("FLOW_HARD_RESET"));
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!FlowExecutionService.GetCurrentSnapshot().initialized && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.That(FlowExecutionService.GetCurrentSnapshot().initialized, Is.True);
            Assert.That(FlowExecutionService.GetCurrentSnapshot().hasResettableWork, Is.False);
            Assert.That(FlowExecutionService.HardResetAllFlows().changed, Is.False);
        }
    }
}
