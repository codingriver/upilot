using System;
using System.Threading;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        // Immutable references only; Bridge heartbeats read this even when Unity stops pumping.
        // This projection neither dispatches callbacks nor claims to kill blocked native work.
        private static FlowDeadlineSnapshot s_deadlineSnapshot, s_preparationSnapshot;
        private static void PublishDeadlineSnapshot(IFlowExecutor executor = null)
        {
            RequireMainThread();
            var value = ((executor ?? s_executor?.CoreExecutor) as IFlowDeadlineSnapshotSource)?.ReadDeadlineSnapshot();
            var prior = Volatile.Read(ref s_deadlineSnapshot);
            Volatile.Write(ref s_deadlineSnapshot, value);
            if (prior?.active != value?.active || prior?.operationId != value?.operationId || prior?.deadlineUtcMs != value?.deadlineUtcMs)
                _ = PublishDeadlineTransitionAsync();
        }
        private static async System.Threading.Tasks.Task PublishDeadlineTransitionAsync()
        {
            try { await UPilotBridge.Instance.PublishExecutionStateAsync("flow_deadline_changed", CancellationToken.None); }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); }
        }
        internal static FlowDeadlineSnapshot ObserveDeadlineSnapshot()
        {
            var value = Volatile.Read(ref s_deadlineSnapshot);
            if (value?.active != true) value = Volatile.Read(ref s_preparationSnapshot) ?? value;
            if (value == null) return null;
            return new FlowDeadlineSnapshot { operationId = value.operationId, batchId = value.batchId, runId = value.runId,
                phase = value.phase, active = value.active, deadlineUtcMs = value.deadlineUtcMs,
                remainingMs = Math.Max(0, value.deadlineUtcMs - ClockNow) };
        }
    }
}
