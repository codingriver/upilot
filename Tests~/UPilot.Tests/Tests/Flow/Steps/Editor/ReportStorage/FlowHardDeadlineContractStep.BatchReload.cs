#if UNITY_EDITOR && UPILOT
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.flow_batch_reload", Subtitle = "批次重载与 Runner 终态", Description = "验证恢复成功、实现变更中止、清单刷新和历史报告回读。")]
    public sealed class FlowBatchReloadContractStep : FlowObjectStepBase
    {
        private Task _checks;
        protected override string[] AllowedModes => new[] { "edit" };
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context) => _checks = Verify();
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (!_checks.IsCompleted) return;
            _checks.GetAwaiter().GetResult();
            Succeed();
        }
        private static async Task Verify()
        {
            await FlowHardDeadlineContractStep.CheckBatchReload(true);
            await FlowHardDeadlineContractStep.CheckBatchReload(false);
            await CheckRunner();
        }
        private static void Require(bool condition, string detail)
        {
            if (!condition) throw new InvalidOperationException("FLOW_BATCH_RELOAD_CONTRACT: " + detail);
        }
        [Serializable] private sealed class Footer
        {
            public int recordVersion = 1;
            public string recordType = "batchResult", batchId, recordId, executionCommit, runId = "", suiteRunId = "";
            public FlowSourceBatchCheckpoint value;
        }
        private static async Task CheckRunner()
        {
            string root = Path.Combine(Path.GetTempPath(), "UPilot-RunnerReload-" + Guid.NewGuid().ToString("N"));
            string output = Path.Combine(root, "runs");
            Directory.CreateDirectory(output);
            try
            {
                var batch = new FlowSourceBatchCheckpoint {
                    batchId = "batch", operationId = "operation", serviceLifecycleId = "lifetime", startedAtUtcMs = 10, cursor = 2,
                    outputDirectory = output, outputLayoutVersion = 8,
                    items = Enumerable.Range(0, 13).Select(i => new FlowSourceBatchItem {
                        id = "item" + i, displayName = "source" + i, suiteRunId = i <= 2 ? "suite" + i : "",
                        status = i == 0 ? "Succeeded" : i == 1 ? "Failed" : i == 2 ? "Executing" : "Prepared"
                    }).ToArray()
                };
                var live = new FlowExecutionService.CurrentSnapshot { initialized = true, busy = true, sourceBatch = batch };
                var session = FlowManagementWindow.BuildRunSession(live, null, root);
                session.nodes[2].status = "Running"; session.nodes[2].runId = "case2";
                var cache = new FlowRunSessionCache(root);
                await cache.SaveAsync(session);
                var footer = new Footer { batchId = batch.batchId, recordId = "batch:batchResult:", executionCommit = batch.batchId,
                    value = JsonUtility.FromJson<FlowSourceBatchCheckpoint>(JsonUtility.ToJson(batch)) };
                footer.value.status = "Failed"; footer.value.version = 3; footer.value.finishedAtUtcMs = 30; footer.value.reportOutcome = "Written";
                footer.value.errorCode = "FLOW_SOURCE_BATCH_EXECUTION_UNVERIFIED";
                foreach (var rest in footer.value.items.Skip(3)) rest.status = "Skipped";
                string file = Path.Combine(output, "report-batch.jsonl");
                footer.value.operationId = "other";
                await File.WriteAllTextAsync(file, JsonUtility.ToJson(footer) + "\n", new UTF8Encoding(false));
                Require(!(await cache.LoadAsync(default)).terminal, "other operation cannot close this cache");
                footer.value.operationId = batch.operationId;
                string original = JsonUtility.ToJson(footer);
                await File.WriteAllTextAsync(file, original, new UTF8Encoding(false));
                Require(!(await cache.LoadAsync(default)).terminal, "unsealed report cannot close this cache");
                await File.AppendAllTextAsync(file, "\n");
                var restored = await cache.LoadAsync(default);
                Require(restored.terminal && restored.nodes[2].status == "Aborted" && restored.nodes[2].result == null
                    && restored.nodes.Count(n => n.status == "Skipped") == 10, "reopened cache must show interruption and ten skips");
                Require(await File.ReadAllTextAsync(file) == original + "\n", "reading preserves historical evidence");
                var projected = new FlowExecutionService.CurrentSnapshot { error = "FLOW_V2_RESTORE_UNVERIFIED", sourceBatch = restored.batch, hasResettableWork = true,
                    flowReset = new FlowResetSnapshot { serviceLifecycleId = batch.serviceLifecycleId } };
                Require(FlowManagementWindow.IsIdleExecutorFault(projected)
                    && FlowManagementWindow.ExecutionStatusContent(projected).tooltip.Contains("左上角“重置执行器”")
                    && FlowManagementWindow.RunSelectionBlockedReason(projected, false, false, 1).Contains("左上角“重置执行器”"),
                    "a stopped executor fault offers reset and still blocks new work");
                projected.requestPending = true;
                Require(!FlowManagementWindow.IsIdleExecutorFault(projected), "pending work keeps the stop control");
                projected.requestPending = false;
                Require(!FlowManagementWindow.IsIdleExecutorFault(live), "running batch keeps the stop control");
                Require(FlowManagementWindow.RunSessionKey(projected) == session.key && !FlowManagementWindow.ShowRunningTab(projected),
                    "faulted executor can present only its own terminal batch");
                var updated = FlowManagementWindow.BuildRunSession(projected, session, root);
                Require(updated.terminal && updated.nodes[2].status == "Aborted" && updated.nodes[2].runId == "case2"
                    && FlowManagementWindow.SourceBatchSummary(updated.batch).Contains("13/13"), "terminal rows win over stale run IDs");
                var status = FlowExecutionService.ProjectFlowStatus(projected, new FlowResetTarget(), "full", 31);
                Require(!status.busy && status.items[2].terminal && !status.items[2].active && status.items[2].cleanupOutcome == "Unverified"
                    && status.items[2].evidenceOutcome == "Unverified" && status.items[2].reportOutcome == "Unverified",
                    "read-only status exposes the same interruption and verification dimensions");
                var overview = FlowRunnerResultOverview.Build(updated, default);
                Require(overview.Summary.Contains("失败 2（含中止 1）") && overview.Failures.Any(row => row.status == "Aborted" && row.sourceOnly),
                    "result overview identifies interruption without counting a verified Case failure");
                Require(FlowManagementWindow.BuildRunSession(live, updated, root).terminal, "late active snapshot cannot reopen batch");
                projected.flowReset.serviceLifecycleId = "other";
                Require(FlowManagementWindow.RunSessionKey(projected) == null, "other lifetime refused");
                projected.flowReset.serviceLifecycleId = batch.serviceLifecycleId; projected.sourceBatch = batch;
                Require(FlowManagementWindow.RunSessionKey(projected) == null && !FlowManagementWindow.BuildRunSession(projected, session, root).terminal,
                    "temporary recovery is not a terminal outcome");
            }
            finally { Directory.Delete(root, true); }
        }
    }

    public sealed partial class FlowHardDeadlineContractStep
    {
        internal static async Task CheckBatchReload(bool changedImplementation)
        {
            var fixture = new Fixture();
            try
            {
                var request = fixture.RequestBatch();
                request.items = new[] {
                    new FlowSourceBatchItem { id = "current", displayName = "current", payloadJson = "first", preparedPlan = fixture.Plan },
                    new FlowSourceBatchItem { id = "next", displayName = "next", payloadJson = "next", preparedPlan = fixture.Plan }
                };
                fixture.Batch.StartSourceBatch(request);
                await fixture.Until(() => fixture.Batch.SourceBatch.items[0].status == "Executing" && !fixture.Storage.StorageWorkPending, "original source executing");
                int before = fixture.Executed;
                fixture.Reload(changedImplementation);
                await fixture.Until(() => fixture.Batch.SourceBatch?.terminal == true && fixture.Batch.SourceBatch.reportOutcome == "Written", "restored batch footer");
                var batch = fixture.Batch.SourceBatch;
                if (changedImplementation)
                {
                    var row = batch.items[0];
                    Check(batch.status == "Failed" && row.status == "Aborted" && row.errorCode == "FLOW_V2_RESTORE_UNVERIFIED"
                        && row.cleanupOutcome == "Unverified" && row.evidenceOutcome == "Unverified" && row.summary == null, "unverified source closed without a Case receipt");
                    Check(batch.items[1].status == "Skipped" && !fixture.Executor.Busy && fixture.Executed == before, "successor skipped and callback not replayed");
                }
                else Check(batch.status == "Succeeded" && batch.items.All(item => item.status == "Succeeded") && fixture.Executed == 2,
                    "compatible domain reload resumes original batch once");
            }
            finally { await ReleaseFixture(fixture); }
        }
    }
}
#endif
