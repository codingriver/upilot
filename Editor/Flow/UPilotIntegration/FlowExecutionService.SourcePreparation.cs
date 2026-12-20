using System;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        // Observation of pure source work only; never dispatches a Step or renews its deadline.
        internal static async Task<T> ObserveSourcePreparationAsync<T>(Func<CancellationToken, Task<T>> prepare,
            long deadlineUtcMs, CancellationToken token, Action<Task> retainPending = null)
        {
            token.ThrowIfCancellationRequested();
            long remaining = deadlineUtcMs - ClockNow;
            if (remaining <= 0) throw new TimeoutException("FLOW_SOURCE_PREPARATION_TIMEOUT");
            var budget = new CancellationTokenSource();
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => canceled.TrySetResult(true));
            using var timer = new CancellationTokenSource();
            Task<T> pending = null;
            try
            {
                pending = prepare(budget.Token) ?? throw new InvalidOperationException("FLOW_SOURCE_PREPARATION_TASK_REQUIRED");
                await Task.WhenAny(pending, canceled.Task, Task.Delay(TimeSpan.FromMilliseconds(remaining), timer.Token)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!pending.IsCompleted || ClockNow >= deadlineUtcMs)
                    throw new TimeoutException("FLOW_SOURCE_PREPARATION_TIMEOUT");
                return await pending.ConfigureAwait(false);
            }
            finally
            {
                timer.Cancel();
                if (pending == null || pending.IsCompleted) budget.Dispose();
                else
                {
                    // A user cancellation callback may block too. Revoke observation now;
                    // cancellation and late work are diagnostic, never an active request slot.
                    retainPending?.Invoke(pending);
                    var cancellation = Task.Run(() => budget.Cancel());
                    _ = Task.WhenAll(cancellation, pending).ContinueWith(done => {
                        _ = done.Exception; budget.Dispose();
                    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                }
            }
        }

        private static void RetainPendingSourcePreparation(Task task)
        {
            // Pure source work has lost publication permission. Late diagnostics cannot keep
            // a request active or reserve the next execution slot.
            _ = task.ContinueWith(done => Logger.ReportFailure("Flow", "已撤销的来源准备任务退出。", done.Exception, terminal: true),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        private static async Task<FlowSourceValidationResult> ValidateFlowSourceWithBudgetAsync(FlowSourceValidationRequest request,
            Func<Action, CancellationToken, Task> onMainThread, CancellationToken token, FlowRunnerExecutionPolicy policy = null)
        {
            long deadline = checked(ClockNow + UPilotFlowProjectSettings.PreparationTimeoutSnapshotMs);
            return await ObserveSourcePreparationAsync(bounded => ValidateFlowSourceAsyncCore(request, onMainThread, bounded,
                runnerPolicy: policy), deadline, token);
        }
    }
}
