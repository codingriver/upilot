using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    [Parallelizable(ParallelScope.None)]
    public sealed class FlowManagementToolsTests
    {
        private static FlowAction Action(string id) => new(id, "project." + id, "type", "rev", "{}", "json", "{}", "{}", 1000, 1000, 10, false);
        private static FlowResetTarget Target() => new() { projectPath = "project", serviceLifecycleId = "life", generation = "0",
            batchId = "batch", suiteRunId = "suite", pendingIntentIds = new[] { "pending" } };
        private static FlowExecutionService.CurrentSnapshot Snapshot()
        {
            var definition = new FlowCase("case", "{}", "{}", new FlowSequence("normal", new[] { Action("first"), Action("second") }, 4000), Action("finally"), 10000);
            return new FlowExecutionService.CurrentSnapshot {
                initialized = true, busy = true, hasResettableWork = true,
                acceptedPlan = new FlowPlan("plan", new[] { definition }, new FlowSuite(new[] { new FlowCaseSelection("row", "case", "{}", 10000) }), "{}", "{}", "{}", 10000, 10000, "{}", "hash"),
                sourceBatch = new FlowSourceBatchCheckpoint { batchId = "batch", operationId = "batch-op", cursor = 1, items = new[] {
                    new FlowSourceBatchItem { id = "done", status = "Failed" },
                    new FlowSourceBatchItem { id = "current", displayName = "Current", status = "Executing", suiteRunId = "suite" } } },
                suite = new FlowStepSuiteRun { suiteRunId = "suite", operationId = "batch-op/current", caseRuns = new[] {
                    new FlowStepSuiteCaseResult { caseId = "case", caseInstanceId = "selection", rowId = "row", runId = "case-run", status = "Running" } } },
                run = new FlowStepRun { runId = "case-run", operationId = "batch-op/current", cursor = 1, stage = "Normal", steps = new List<FlowStepRecord> {
                    new() { instanceId = "one", stage = "Completed", outcome = FlowStepStatus.Succeeded, finishedAtUtcMs = 5 },
                    new() { instanceId = "two", stage = "Cleaning", startedAtUtcMs = 6 } } },
                occurrences = new[] { new FlowOccurrenceSnapshot("first", "one", 0), new FlowOccurrenceSnapshot("second", "two", 1) },
                responsibility = new FlowResponsibilitySnapshot { isolatedWorkPending = 1,
                    executor = new FlowTaskResponsibility { scope = "Executor", status = "Busy" },
                    faults = new[] { new FlowFailureAttribution { faultId = "original", ownerScope = "Case", code = "FAILED" } } }
            };
        }

        [Test]
        public void NativeSnapshotKeepsBatchCaseStepIdentitiesAndDetachedResponsibility()
        {
            var snapshot = Snapshot();
            var result = FlowExecutionService.ProjectFlowStatus(snapshot, Target(), "full", 123);
            Assert.That(result.batch.id, Is.EqualTo("batch")); Assert.That(result.currentItem.ordinal, Is.EqualTo(2));
            Assert.That(result.batchProgress.finished, Is.EqualTo(1)); Assert.That(result.batchProgress.failed, Is.EqualTo(1));
            Assert.That(result.@case.runId, Is.EqualTo("case-run")); Assert.That(result.currentStep.stepId, Is.EqualTo("project.second"));
            Assert.That(result.currentStep.stage, Is.EqualTo("Cleaning")); Assert.That(result.currentStep.ordinal, Is.EqualTo(2));
            Assert.That(result.stepProgress.total, Is.EqualTo(3)); Assert.That(result.stepProgress.finished, Is.EqualTo(1));
            result.responsibility.faults[0].code = "changed";
            Assert.That(snapshot.responsibility.faults[0].code, Is.EqualTo("FAILED"));
            var brief = FlowExecutionService.ProjectFlowStatus(snapshot, Target(), "summary", 124);
            Assert.That(brief.items, Is.Empty); Assert.That(brief.responsibility.isolatedWorkPending, Is.EqualTo(1));
            Assert.That(snapshot.responsibility.faults.Length, Is.EqualTo(1));
        }

        [Test]
        public void PreparingNextSourceNeverDisplaysPreviousCaseAsCurrent()
        {
            var snapshot = Snapshot(); snapshot.sourceBatch.items[1].suiteRunId = ""; snapshot.sourceBatch.items[1].status = "Preparing";
            var result = FlowExecutionService.ProjectFlowStatus(snapshot, Target(), "full", 123);
            Assert.That(result.currentItem.status, Is.EqualTo("Preparing")); Assert.That(result.suite.present, Is.False);
            Assert.That(result.@case.present, Is.False); Assert.That(result.currentStep.present, Is.False);
            Assert.That(result.stepProgress.available, Is.False); Assert.That(result.cases, Is.Empty);
        }

        [Test]
        public void RunButtonBadgeSplitsTheCountFromItsLabel()
        {
            FlowManagementWindow.SplitRunBadge("运行全部（5）", out var text, out var badge);
            Assert.That(text, Is.EqualTo("运行全部"));
            Assert.That(badge, Is.EqualTo("5"));

            FlowManagementWindow.SplitRunBadge("运行全部", out text, out badge);
            Assert.That(text, Is.EqualTo("运行全部"));
            Assert.That(badge, Is.Null);
        }

        [Test]
        public void BatchProgressExposesTheCurrentRunningTestItemOrdinal()
        {
            var batch = Snapshot().sourceBatch;
            Assert.That(FlowManagementWindow.TryBatchCurrentItem(batch, out int ordinal, out var item), Is.True);
            Assert.That(ordinal, Is.EqualTo(2));
            Assert.That(item.displayName, Is.EqualTo("Current"));
            var view = new FlowManagementWindow.BatchTimingView(batch, default, true);
            Assert.That(FlowManagementWindow.BatchOverviewTooltip(view), Does.Contain("当前测试项 2/2：Current"));
            Assert.That(FlowManagementWindow.BatchProgressBarText(batch, FlowProgressProjection.Batch(batch), true),
                Is.EqualTo("测试项 2/2"));

            batch.items[1].status = "Succeeded";
            Assert.That(FlowManagementWindow.TryBatchCurrentItem(batch, out _, out _), Is.False);
            Assert.That(FlowManagementWindow.BatchProgressBarText(batch, FlowProgressProjection.Batch(batch), true),
                Is.EqualTo("完成 2/2"));
            Assert.That(FlowManagementWindow.BatchProgressBarText(batch, FlowProgressProjection.Batch(batch), false),
                Is.EqualTo("2/2"));
            batch.items[1].status = "Executing"; batch.terminal = true;
            Assert.That(FlowManagementWindow.TryBatchCurrentItem(batch, out _, out _), Is.False);
        }

        [Test]
        public void DynamicStepCountsAndTerminalReportingDoNotClaimUnobservedCompletion()
        {
            var snapshot = Snapshot();
            var definition = new FlowCase("case", "{}", "{}", new FlowBoundedLoop("loop", 10, "{}", Action("probe"), Action("body"), 20000), Action("finally"), 30000);
            var progress = FlowProgressProjection.Steps(definition, snapshot.run);
            Assert.That(progress.totalKnown, Is.False); Assert.That(progress.generated, Is.EqualTo(2)); Assert.That(progress.finished, Is.EqualTo(1));
            snapshot.sourceBatch.terminal = true; snapshot.sourceBatch.reportOutcome = "Pending";
            var result = FlowExecutionService.ProjectFlowStatus(snapshot, Target(), "summary", 123);
            Assert.That(result.batch.phase, Is.EqualTo("Reporting")); Assert.That(result.busy, Is.True);
            Assert.That(result.batchProgress.finished, Is.EqualTo(1));
            snapshot.run.terminal = true;
            Assert.That(FlowProgressProjection.Steps(definition, snapshot.run).totalKnown, Is.True);
            var unknown = FlowExecutionService.ProjectFlowStatus(new FlowExecutionService.CurrentSnapshot { error = "recovering" }, Target(), "summary", 1);
            Assert.That(unknown.initialized, Is.False); Assert.That(unknown.error, Is.EqualTo("recovering"));
        }

        [Test]
        public void ResetIdentityRejectsNewOwnersPendingStartsAndOldGeneration()
        {
            var original = Target();
            foreach (string field in new[] { "projectPath", "serviceLifecycleId", "generation", "batchId", "suiteRunId" })
            {
                var changed = JsonUtility.FromJson<FlowResetTarget>(JsonUtility.ToJson(original));
                typeof(FlowResetTarget).GetField(field).SetValue(changed, "different");
                Assert.Throws<InvalidOperationException>(() => FlowExecutionService.RequireResetTarget(original, changed));
            }
            var pending = Target(); pending.pendingIntentIds = new[] { "successor" };
            Assert.Throws<InvalidOperationException>(() => FlowExecutionService.RequireResetTarget(original, pending));
            Assert.Throws<ArgumentException>(() => FlowExecutionService.RequireResetTarget(new FlowResetTarget(), original));
            FlowExecutionService.RequireResetTarget(original, Target());
        }

        [Test]
        public async Task QueryAndExplicitResetShareTheOwnerAndKeepTheServiceLifetime()
        {
            var before = JsonUtility.FromJson<FlowStatusSnapshot>(FlowExecutionService.StatusFlowJson());
            Assert.That(before.busy || before.hasResettableWork, Is.False, "Do not reset unrelated Flow work.");
            var pending = FlowExecutionService.BeginPendingFlow("flow-management-test");
            try
            {
                var observed = JsonUtility.FromJson<FlowStatusSnapshot>(FlowExecutionService.StatusFlowJson());
                Assert.That(observed.requestPending, Is.True);
                Assert.That(observed.resetTarget.generation, Is.EqualTo(before.resetTarget.generation));
                var result = FlowExecutionService.ResetExpectedFlows(observed.resetTarget, "targeted test owns this pending intent");
                Assert.That(result.executionRevoked, Is.True); Assert.That(result.businessCleanup, Is.EqualTo("Skipped"));
                Assert.That(result.targetAfter.serviceLifecycleId, Is.EqualTo(before.resetTarget.serviceLifecycleId));
                Assert.That(result.targetAfter.generation, Is.Not.EqualTo(observed.resetTarget.generation));
                Assert.That(result.technicalReleaseErrors, Is.Empty);
                Assert.Throws<InvalidOperationException>(() => FlowExecutionService.ResetExpectedFlows(observed.resetTarget, "stale request"));
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!FlowExecutionService.GetCurrentSnapshot().initialized && DateTime.UtcNow < deadline) await Task.Delay(10);
                var final = JsonUtility.FromJson<FlowStatusSnapshot>(FlowExecutionService.StatusFlowJson());
                Assert.That(final.initialized, Is.True); Assert.That(final.hasResettableWork, Is.False);
            }
            finally { pending.Dispose(); }
        }
    }
}
