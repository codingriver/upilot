#if UNITY_EDITOR && UPILOT
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.flow_source_preparation", Subtitle = "验证用例来源准备", Description = "验证有界的用例来源准备、取消、延迟返回结果和原始截止时间。")]
    public sealed class FlowSourcePreparationContractStep : FlowObjectStepBase
    {
        private Task _checks;
        private int _count;
        protected override string[] AllowedModes => new[] { "edit" };
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context) { _checks = CheckAsync(); Finish(); }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context) => Finish();
        private void Finish()
        {
            if (!_checks.IsCompleted) return;
            _checks.GetAwaiter().GetResult(); // completed contract task; never blocks Unity
            Succeed();
        }
        private void Check(bool value, string message)
        { _count++; if (!value) throw new InvalidOperationException("FLOW_SOURCE_PREPARATION_CONTRACT: " + message); }
        private static Task<int> Prepare(Func<CancellationToken, Task<int>> work, long deadline, CancellationToken token, Action<Task> retain = null)
            => (Task<int>)typeof(FlowExecutionService).GetMethod("ObserveSourcePreparationAsync", BindingFlags.NonPublic | BindingFlags.Static)
                .MakeGenericMethod(typeof(int)).Invoke(null, new object[] { work, deadline, token, retain });
        // Construct every deadline in the same UTC-shaped monotonic domain as its observer.
        private static readonly Func<long> ReadOwnerClock = (Func<long>)typeof(FlowExecutionService)
            .GetProperty("ClockNow", BindingFlags.Static | BindingFlags.NonPublic).GetGetMethod(true).CreateDelegate(typeof(Func<long>));
        private static long Now => ReadOwnerClock();
        private async Task CheckAsync()
        {
            long deadline = Now + 5000;
            Check(await Prepare(_ => Task.FromResult(7), deadline, default) == 7, "successful result");
            int dispatches = 0;
            try { await Prepare(_ => { dispatches++; return Task.FromResult(0); }, Now - 1, default); throw new Exception("expired accepted"); }
            catch (TimeoutException) { Check(dispatches == 0, "expired deadline forbids dispatch"); }
            using var cancel = new CancellationTokenSource();
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task retained = null;
            var pending = Prepare(token => { dispatches++; started.TrySetResult(true); return gate.Task; }, deadline, cancel.Token, task => retained = task);
            await started.Task;
            Check(!pending.IsCompleted && !gate.Task.IsCompleted, "actual pending work before cancellation");
            try
            {
                cancel.Cancel();
                try { await pending; throw new Exception("cancel accepted late result"); }
                catch (OperationCanceledException) { Check(ReferenceEquals(retained, gate.Task), "original pending task retained"); }
                gate.TrySetResult(99); await gate.Task;
                Check(pending.IsCanceled && dispatches == 1, "late result does not revive or replay");
            }
            finally { gate.TrySetResult(0); }
            var timeoutGate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken captured = default;
            retained = null;
            long originalDeadline = Now + 150;
            var timed = Prepare(token => { captured = token; return timeoutGate.Task; }, originalDeadline, default, task => retained = task);
            Check(!timed.IsCompleted, "timeout fixture genuinely suspended");
            try
            {
                try { await timed; throw new Exception("timeout accepted"); }
                catch (TimeoutException) {
                    var cancellationObservation = System.Diagnostics.Stopwatch.StartNew();
                    while (!captured.IsCancellationRequested && cancellationObservation.ElapsedMilliseconds < 1000) await Task.Delay(1);
                    Check(captured.IsCancellationRequested && ReferenceEquals(retained, timeoutGate.Task), "deadline cancels and retains original task");
                }
                try { await Prepare(_ => { dispatches++; return Task.FromResult(0); }, originalDeadline, default); throw new Exception("deadline renewed"); }
                catch (TimeoutException) { Check(dispatches == 1, "next phase cannot renew original deadline"); }
            }
            finally { timeoutGate.TrySetResult(0); await timeoutGate.Task; }
        }
    }
}
#endif
