using System;
using System.Linq;
using UnityEngine;
namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        internal static FlowActiveStepDisplay ReadActiveStepForDisplay(FlowActiveStepDisplay previous)
        {
            RequireMainThread();
            return s_executor?.CoreExecutor is IFlowActiveStepDisplaySource source
                ? source.ReadActiveStepForDisplay(previous)
                : default;
        }

        [Serializable] private sealed class SourceOccurrence { public string nodeId, instanceId; public int recordIndex; }
        [Serializable] private sealed class CaseOccurrences
        {
            public string contract = "upilot.flow.case-occurrences/1", runId, operationId;
            public SourceOccurrence[] entries;
        }
        /// <summary>Read exact current Case coordinates; never initializes, polls or advances execution.</summary>
        public static string CurrentCaseOccurrencesJson(string runId, string operationId)
        {
            RequireMainThread();
            if (!(s_executor?.CoreExecutor is IFlowOccurrenceSnapshotSource source))
                throw new InvalidOperationException("FLOW_EXECUTOR_UNAVAILABLE");
            return JsonUtility.ToJson(new CaseOccurrences { runId = runId, operationId = operationId,
                entries = source.ReadCurrentCaseOccurrences(runId, operationId).Select(x => new SourceOccurrence {
                    nodeId = x.NodeId, instanceId = x.InstanceId, recordIndex = x.RecordIndex }).ToArray() });
        }
    }
}
