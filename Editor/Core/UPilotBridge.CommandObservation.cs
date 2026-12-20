using System;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotBridge
    {
        internal sealed class CommandObservationRejectedException : InvalidOperationException
        {
            internal string Code { get; }
            internal CommandObservationRejectedException(string code)
                : base("Editor admission changed before queued observation: " + code) { Code = code; }
        }

        internal sealed class CommandObservationCallbackException : Exception
        {
            internal CommandObservationCallbackException(OperationCanceledException original)
                : base("Read-only observation threw an unexpected cancellation exception.", original) { }
        }

        // The control queue survives business-queue clearing. Its placement grants no
        // admission exemption: original identity and ordinary admission are checked at drain.
        internal Task<T> ObserveCommandOnMainThreadAsync<T>(string commandName,
            Func<T> observation, CancellationToken token)
        {
            var origin = RequestOrigin.Value;
            var lifetime = UPilotServiceLifetime.Id;
            return ObserveCommandOnQueueAsync(commandName,
                action => _controlQueue.Enqueue(() => {
                    var previous = RequestOrigin.Value;
                    try { RequestOrigin.Value = origin; action(); }
                    finally { RequestOrigin.Value = previous; }
                }),
                () => lifetime == UPilotServiceLifetime.Id && origin != null
                    && IsOriginCurrent(origin, !origin.MaintenanceControl),
                () => GetAdmissionErrorCode(commandName), observation, token);
        }

        internal static bool IsExpectedCommandCancellation(Exception exception, CancellationToken token,
            Func<bool> originalOriginCurrent) => exception is OperationCanceledException
                && (token.IsCancellationRequested || !originalOriginCurrent());

        // Shared production completion boundary, also exercised with fixture-owned queues.
        // This method does not own a queue, timer, worker, lifecycle state or retry policy.
        internal static async Task<T> ObserveCommandOnQueueAsync<T>(string commandName,
            Action<Action> enqueue, Func<bool> originalIdentityCurrent, Func<string> readAdmissionError,
            Func<T> observation, CancellationToken token)
        {
            if (enqueue == null) throw new ArgumentNullException(nameof(enqueue));
            if (originalIdentityCurrent == null) throw new ArgumentNullException(nameof(originalIdentityCurrent));
            if (readAdmissionError == null) throw new ArgumentNullException(nameof(readAdmissionError));
            if (observation == null) throw new ArgumentNullException(nameof(observation));
            token.ThrowIfCancellationRequested();
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => completion.TrySetCanceled(token)))
            {
                enqueue(() => {
                    if (completion.Task.IsCompleted) return;
                    try
                    {
                        if (token.IsCancellationRequested || !originalIdentityCurrent())
                        { completion.TrySetCanceled(token); return; }
                        var admissionError = readAdmissionError();
                        if (admissionError != null)
                        {
                            completion.TrySetException(new CommandObservationRejectedException(admissionError));
                            return;
                        }
                        if (token.IsCancellationRequested)
                        { completion.TrySetCanceled(token); return; }
                        // Cancellation can finish the logical wait while this synchronous
                        // callback is running. It cannot preempt or replay that callback.
                        completion.TrySetResult(observation());
                    }
                    catch (OperationCanceledException ex) when (token.IsCancellationRequested && ex.CancellationToken == token)
                    { completion.TrySetCanceled(token); }
                    catch (Exception ex)
                    {
                        // Async Task builders classify an escaping OCE as cancellation even
                        // when it came from a faulted TCS. Unexpected OCE must stay a fault
                        // across this await and the Router; retain its original object/stack.
                        Exception failure = ex is OperationCanceledException unexpectedCancellation
                            ? new CommandObservationCallbackException(unexpectedCancellation) : ex;
                        if (!completion.TrySetException(failure))
                            Logger.ReportFailure("COMMAND", "Read-only observation failed after cancellation: "
                                + commandName, ex, terminal: true);
                    }
                });
                return await completion.Task.ConfigureAwait(false);
            }
        }
    }
}
