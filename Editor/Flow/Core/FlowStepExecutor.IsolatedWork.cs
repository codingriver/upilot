using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        // Revoked work is diagnostic only. Its completion cannot wake the runner,
        // retain the active slot, publish a result or reopen the old task.
        private readonly ConcurrentDictionary<Task, byte> _isolatedWork = new();
        private void RetainIsolatedWork(Task task)
        {
            if (task == null || !_isolatedWork.TryAdd(task, 0)) return;
            Action wake = null;
            try { wake = (_host as IFlowStorageWakeHost)?.CaptureStorageWake(() => !_v2NativeDiagnostics.IsEmpty); }
            catch (Exception error) { _v2NativeDiagnostics.Enqueue(error); }
            _ = task.ContinueWith(done => {
                _isolatedWork.TryRemove(done, out _);
                if (!done.IsFaulted) return;
                _v2NativeDiagnostics.Enqueue(done.Exception);
                try { wake?.Invoke(); } catch (Exception error) { _v2NativeDiagnostics.Enqueue(error); }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        private void IsolatePreparation()
        {
            var task = _sourcePreparation; var cancellation = _sourcePreparationCancel;
            _sourcePreparation = null; _sourcePreparationCancel = null;
            // Cancellation callbacks are project code too; do not join them on the Editor thread.
            var cancel = cancellation == null ? Task.CompletedTask : Task.Run(() => cancellation.Cancel());
            RetainIsolatedWork(cancel);
            RetainIsolatedWork(task);
            _ = Task.WhenAll(cancel, task ?? Task.CompletedTask).ContinueWith(done => {
                _ = done.Exception; cancellation?.Dispose();
            }, TaskScheduler.Default);
        }
    }
}
