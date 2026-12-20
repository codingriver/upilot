using System;
using System.Collections.Generic;
using System.Linq;
namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor : IFlowOccurrenceSnapshotSource, IFlowPlanSnapshotSource, IFlowActiveStepDisplaySource
    {
        public FlowPlan ReadAcceptedPlan()
        {
            RequireOwnerThread();
            return _acceptedV2 == null ? null : _v2Plan;
        }
        public IReadOnlyList<FlowOccurrenceSnapshot> ReadCurrentCaseOccurrences(string runId, string operationId)
        {
            RequireOwnerThread();
            var child = _acceptedV2?.activeChild;
            if (!IsV2Execution || child == null || string.IsNullOrEmpty(runId) || string.IsNullOrEmpty(operationId)
                || child.header.runId != runId || child.header.operationId != operationId)
                throw new InvalidOperationException("FLOW_CASE_OCCURRENCE_IDENTITY_MISMATCH");
            return Array.AsReadOnly(child.occurrences.Select(x => new FlowOccurrenceSnapshot(x.nodeId, x.occurrenceId, x.recordIndex)).ToArray());
        }

        FlowActiveStepDisplay IFlowActiveStepDisplaySource.ReadActiveStepForDisplay(FlowActiveStepDisplay previous)
        {
            RequireOwnerThread();
            var suite = _acceptedV2?.suite;
            var run = V2Child?.header;
            if (InitialRecoveryPending || ExecutionBlocked || _suiteStorageDisposed || _v2Plan == null
                || suite == null || suite.terminal || suite.serviceLifecycleId != _host.ServiceLifecycleId
                || run == null || run.terminal || run.stage == "Finalizing") return default;

            var record = V2Record;
            if (record == null || record.startedAtUtcMs <= 0 || record.finishedAtUtcMs != 0
                || record.stage is not ("Executing" or "Cleaning" or "ResourceCleaning")) return default;
            if (previous?.RunId == run.runId && previous?.InstanceId == record.instanceId) return previous;

            var row = suite.caseRuns[suite.cursor];
            var batchItem = SourceBatchActive ? _sourceBatch.items.ElementAtOrDefault(_sourceBatch.cursor) : null;
            bool inBatch = batchItem != null && suite.operationId == _sourceBatch.operationId + "/" + batchItem.id;
            var action = V2Action;
            return new FlowActiveStepDisplay(run.runId, record.instanceId,
                string.IsNullOrWhiteSpace(_v2Plan.Subtitle) ? _v2Plan.Name : _v2Plan.Subtitle,
                inBatch ? _sourceBatch.cursor + 1 : 1, inBatch ? _sourceBatch.items.Length : 1,
                row.displayName, suite.cursor + 1, suite.caseRuns.Length,
                string.IsNullOrWhiteSpace(action.Subtitle) ? action.StepId : action.Subtitle, run.cursor + 1,
                suite.startedAtUtcMs, record.startedAtUtcMs);
        }
    }
}
