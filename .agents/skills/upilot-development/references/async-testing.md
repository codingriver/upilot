# Unity main thread and asynchronous tests

Apply the standing [repository rules](../../../../AGENTS.md#unity-main-thread-and-async-test-safety)
when changing asynchronous Editor code or its direct regression tests. Review the actual
entry thread, incomplete awaits, completion producers and cleanup before starting the
narrow targeted run. An `async` method can still do blocking work before its first await
or between awaits. `Task.FromResult(Work())` calls `Work()` on the caller; it does not move
it to a worker. `ConfigureAwait(false)` changes one continuation, not every dependency
or the caller's synchronous wait. Capture Unity state on the main thread before moving
ordinary IO/CPU/process work to a worker, then receive results asynchronously using the
original identity and deadline. Never use `Task.Run` to move Unity API calls off-thread
or synchronously wait on that worker from the main thread.

### Await exceptions and cancellation directly

Use `[Test]`/`[TestCase] async Task` only with verified support in the target project's
installed Runner. The inspected Test Framework 1.7.0 and 1.4.6 implementations route an
exact `Task` return type through frame-yielding execution; do not assume the same for
`Task<T>`, `ValueTask` or `async void`. For frame-dependent behavior, use
`[UnityTest] IEnumerator`, yield frames while observing the original deadline, and read
the result only after completion; directly yielding a Task is not a substitute.

For example, inside an `async Task` cancellation test, `operation` is the actual tested
Task and `originalDeadline` is one timeout Task created before starting that operation:

```csharp
await Task.WhenAny(operation, originalDeadline);
Assert.That(operation.IsCompleted, Is.True,
    "Observation expired; operation termination is unverified.");

OperationCanceledException cancellation = null;
try { await operation; }
catch (OperationCanceledException ex) { cancellation = ex; }

Assert.That(cancellation, Is.Not.Null);
Assert.That(operation.IsCanceled, Is.True);
// Retain the operation-specific token, dispatch-count and cleanup assertions.
```

For another expected exception, catch that specific type and assert its required fields;
an unexpected exception must propagate as failure. Do not replace this with NUnit
`ThrowsAsync`, `CatchAsync` or `DoesNotThrowAsync` around potentially incomplete work,
even inside an outer `async Task` test. In every test that does not expect cancellation,
including tests expecting other exception types, unexpected cancellation must be converted
to an explicit assertion failure. The inspected Task wrapper checks faults
but does not reject a canceled test Task, so returning cancellation is not a valid
cancellation assertion.

### Make the fixture genuinely suspend

An injected test-local probe can expose a started signal and a separate release gate:

```csharp
var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

async Task ProbeAsync(CancellationToken token)
{
    using var registration = token.Register(() => release.TrySetCanceled(token));
    started.TrySetResult(true);
    await release.Task;
}
```

1. Create one deadline before dispatch, for example `Task.Delay(TimeSpan.FromSeconds(5))`
   for a test whose total budget is five seconds, and a test-owned cancellation source.
   Inject `ProbeAsync` into the actual production method under test; merely calling the
   local probe does not validate that production method's waiting behavior.
2. Await `Task.WhenAny(started.Task, originalDeadline)`, assert the started task completed,
   then assert the production operation is still incomplete before canceling or releasing
   the gate. A started signal alone is insufficient: it can complete before the first
   await. Do not use a short sleep/delay to guess when work started.
3. Cancel the owned source, observe the production Task using the same deadline and the
   direct-await pattern above, and retain dispatch, identity, token and resource assertions.
   For timeout or late-callback coverage, control the relevant signal explicitly while
   preserving the production operation's original deadline.
4. In `finally`, release/cancel the owned gate and token, then observe cleanup only within
   that same deadline. After `WhenAny`, inspect the target's `IsCompleted`: both tasks can
   finish together. Consume completed fault information without letting an expected
   cancellation escape `finally` and overwrite an earlier assertion failure. If work is
   still incomplete, retain a worker-scheduled fault observer for any eventual exception,
   record termination as unverified and fail the test while preserving the first failure
   and separate cleanup evidence. Do not restart the deadline or silently abandon work.

These are test-local signals, not a new runner or production recovery mechanism.
`[Timeout]`, a cancellation token or an outer `WhenAny` cannot interrupt a synchronous
call that blocks before returning its Task. Synchronous file reads, process creation and
system waits can also outlast cooperative budget checks; a configured timeout is not a
main-thread responsiveness guarantee.

### Review boundaries and hang handling

Completed-task reads after `IsCompleted`/await/completion callbacks, synchronous parameter
guards that always fail before suspension, and bounded worker waits without a reverse
dependency are valid exceptions. Inspect the real path rather than banning keywords.
Keep short in-memory locks without IO, waits or external callbacks unchanged.

On suspected hang, preserve the original request/run identities and use the existing
[Hang diagnostics and safety workflow](../../../../skills/upilot-mcp/references/safety.md).
Cancellation accepted, a terminal queue result and a responsive Editor are separate facts;
do not treat any one as proof of the others. Retain diagnostics without blindly replaying
tests or automatically restarting Unity/services. A rules/documentation-only change needs
diff and reference checks, not Unity compilation or test execution. This repository-only
procedure does not change distributed templates, check policy or maintenance authorization.

