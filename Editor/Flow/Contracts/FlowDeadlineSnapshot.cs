using System;
namespace CodingRiver.UPilot.Flow
{
    [Serializable] public sealed class FlowDeadlineSnapshot
    {
        public string operationId = "", batchId = "", runId = "", phase = "";
        public long deadlineUtcMs, remainingMs;
        public bool active;
    }
    public interface IFlowDeadlineSnapshotSource { FlowDeadlineSnapshot ReadDeadlineSnapshot(); }
    public interface IFlowDeadlineStateSource { FlowDeadlineSnapshot ObserveFlowDeadline(); }
}
