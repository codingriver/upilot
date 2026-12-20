// SPDX-License-Identifier: MIT
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        internal enum ProcessCommandLineOutcome
        {
            Succeeded, DeadlineElapsed, HelperStartFailed, HelperTimedOut, OutputTimedOut,
            HelperExitFailed, EmptyValue, InvalidOutput, QueryFailed, UnsupportedPlatform, HelperCleanupFailed,
        }

        internal sealed class ProcessCommandLineQueryObservation
        {
            internal bool Exited, StdoutComplete;
            internal int? ExitCode, StderrLength, HelperProcessId;
            internal string Stdout = "", FailureStage = "";
            internal Exception Exception, CleanupException;
        }

        internal sealed class ProcessCommandLineReadResult
        {
            internal ProcessCommandLineOutcome Outcome;
            internal int ProcessId;
            internal long ElapsedMs, DeadlineUtcMs, RemainingBudgetMs;
            internal int? ExitCode, OsError, StdoutLength, StderrLength, HelperProcessId, HelperCleanupOsError;
            internal string CommandLine = "", Stage = "", Provider = "wmic";
            internal string[] Arguments;
            internal Exception Exception, CleanupException;
            internal bool Succeeded => Outcome == ProcessCommandLineOutcome.Succeeded;
            internal string LegacyValue => Succeeded ? CommandLine : Outcome == ProcessCommandLineOutcome.EmptyValue
                ? "(空)" : Outcome == ProcessCommandLineOutcome.UnsupportedPlatform
                ? "(当前平台未实现命令行读取)" : "(读取命令行失败)";
            internal string SafeDetail => $"provider={Provider} outcome={Outcome} stage={Stage} targetPid={ProcessId} elapsedMs={ElapsedMs} " +
                $"deadlineUtcMs={(DeadlineUtcMs > 0 ? DeadlineUtcMs.ToString() : "unknown")} remainingBudgetMs={(DeadlineUtcMs > 0 ? RemainingBudgetMs.ToString() : "unknown")} " +
                $"exitCode={ExitCode?.ToString() ?? "unknown"} osError={OsError?.ToString() ?? "unknown"} " +
                $"stdoutChars={StdoutLength?.ToString() ?? "unknown"} stderrChars={StderrLength?.ToString() ?? "unknown"} " +
                $"helperPid={HelperProcessId?.ToString() ?? "unknown"} helperCleanupOsError={HelperCleanupOsError?.ToString() ?? "unknown"}";
        }

        // The seam supplies query observations only; tests never launch WMIC or inspect another process.
        internal static ProcessCommandLineReadResult ProbeProcessCommandLine(int pid, long deadlineUtcMs = 0,
            Func<int, long, ProcessCommandLineQueryObservation> queryOverride = null,
            Func<long> utcClockOverride = null, string diagnosticScope = "", CancellationToken token = default,
            int helperTimeoutMs = 1000, Func<long> monotonicClockOverride = null) =>
            ProbeProcessCommandLine(pid, MonotonicProbeBudget.FromUtcDeadline(deadlineUtcMs, int.MaxValue,
                utcClockOverride, monotonicClockOverride), queryOverride, diagnosticScope, token, helperTimeoutMs);

        internal static ProcessCommandLineReadResult ProbeProcessCommandLine(int pid, MonotonicProbeBudget budget,
            Func<int, long, ProcessCommandLineQueryObservation> queryOverride = null,
            string diagnosticScope = "", CancellationToken token = default, int helperTimeoutMs = 1000)
        {
            var started = Stopwatch.GetTimestamp();
            var result = new ProcessCommandLineReadResult { ProcessId = pid, DeadlineUtcMs = budget.DiagnosticDeadlineUtcMs, Stage = "before_query" };
            var interrupted = false;
            try
            {
                token.ThrowIfCancellationRequested();
                if (budget.RemainingMilliseconds() == 0)
                {
                    result.Outcome = ProcessCommandLineOutcome.DeadlineElapsed;
                    return result;
                }
#if UNITY_EDITOR_OSX
                if (queryOverride == null)
                {
                    result.Provider = "sysctl";
                    result.Stage = "process_arguments";
                    result.Arguments = DarwinProcessEvidence.ReadArguments(pid);
                    token.ThrowIfCancellationRequested();
                    result.Outcome = budget.RemainingMilliseconds() == 0
                        ? ProcessCommandLineOutcome.DeadlineElapsed : ProcessCommandLineOutcome.Succeeded;
                    if (result.Succeeded) result.CommandLine = DarwinProcessEvidence.DisplayArguments(result.Arguments);
                    return result;
                }
#elif !UNITY_EDITOR_WIN
                if (queryOverride == null)
                {
                    result.Outcome = ProcessCommandLineOutcome.UnsupportedPlatform;
                    return result;
                }
#endif
                var observed = queryOverride != null ? queryOverride(pid, budget.DiagnosticDeadlineUtcMs) :
                    ExecuteProcessCommandLineQuery(pid, budget, token, helperTimeoutMs);
                if (observed == null) throw new InvalidOperationException("Process command-line query returned no observation.");
                result.Stage = observed.FailureStage ?? "";
                result.ExitCode = observed.ExitCode;
                result.StdoutLength = observed.StdoutComplete ? (int?)observed.Stdout.Length : null;
                result.StderrLength = observed.StderrLength;
                result.HelperProcessId = observed.HelperProcessId;
                result.CleanupException = observed.CleanupException;
                result.HelperCleanupOsError = (observed.CleanupException as Win32Exception)?.NativeErrorCode;
                result.Exception = observed.Exception;
                result.OsError = (observed.Exception as Win32Exception)?.NativeErrorCode;
                if (observed.Exception is ThreadAbortException ||
                    (observed.Exception is OperationCanceledException && token.IsCancellationRequested))
                    ExceptionDispatchInfo.Capture(observed.Exception).Throw();
                token.ThrowIfCancellationRequested();
                if (observed.Exception != null)
                    result.Outcome = result.Stage == "start" ? ProcessCommandLineOutcome.HelperStartFailed : ProcessCommandLineOutcome.QueryFailed;
                else if (budget.RemainingMilliseconds() == 0)
                    result.Outcome = ProcessCommandLineOutcome.DeadlineElapsed;
                else if (!observed.Exited)
                    result.Outcome = ProcessCommandLineOutcome.HelperTimedOut;
                else if (observed.ExitCode != 0)
                    result.Outcome = ProcessCommandLineOutcome.HelperExitFailed;
                else if (!observed.StdoutComplete)
                    result.Outcome = ProcessCommandLineOutcome.OutputTimedOut;
                else
                {
                    result.Stage = "parse_output";
                    var output = observed.Stdout.Trim().TrimStart('\uFEFF').TrimStart();
                    const string marker = "CommandLine=";
                    if (output.Length == 0) result.Outcome = ProcessCommandLineOutcome.EmptyValue;
                    else if (output.Length > 64 * 1024 || !output.StartsWith(marker, StringComparison.OrdinalIgnoreCase))
                        result.Outcome = ProcessCommandLineOutcome.InvalidOutput;
                    else
                    {
                        result.CommandLine = output.Substring(marker.Length).Trim();
                        result.Outcome = result.CommandLine.Length == 0 ? ProcessCommandLineOutcome.EmptyValue : ProcessCommandLineOutcome.Succeeded;
                    }
                }
                if (result.Succeeded && budget.RemainingMilliseconds() == 0)
                    result.Outcome = ProcessCommandLineOutcome.DeadlineElapsed;
                if (result.Succeeded && result.CleanupException != null)
                    result.Outcome = ProcessCommandLineOutcome.HelperCleanupFailed;
                return result;
            }
            catch (ThreadAbortException) { interrupted = true; throw; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { interrupted = true; throw; }
            catch (Exception ex)
            {
                result.Outcome = ProcessCommandLineOutcome.QueryFailed;
                result.Exception = ex;
                result.OsError = (ex as Win32Exception)?.NativeErrorCode;
                return result;
            }
            finally
            {
                result.ElapsedMs = Logger.LifecycleElapsedMs(started);
                result.RemainingBudgetMs = budget.RemainingMilliseconds();
                var scope = string.IsNullOrEmpty(diagnosticScope) ? "process-command-line|" + pid : diagnosticScope;
                if (!interrupted && !result.Succeeded)
                {
                    var failure = result.Exception != null && result.CleanupException != null
                        ? new AggregateException(result.Exception, result.CleanupException)
                        : result.Exception ?? result.CleanupException ?? new InvalidOperationException(
                        "Process command-line query failed: " + result.Outcome + " stage=" + result.Stage);
                    Logger.LifecycleFailure("process_command_line_failed", result.SafeDetail, failure,
                        scope: scope);
                }
                else if (interrupted && result.CleanupException != null)
                    Logger.LifecycleFailure("process_command_line_helper_cleanup_failed", result.SafeDetail,
                        result.CleanupException, scope: scope);
                else if (!interrupted) Logger.CloseDiagnostics(scope);
            }
        }

        private static ProcessCommandLineQueryObservation ExecuteProcessCommandLineQuery(int pid, MonotonicProbeBudget budget,
            CancellationToken token, int helperTimeoutMs)
        {
            var observation = new ProcessCommandLineQueryObservation { FailureStage = "start" };
            Process process = null;
            var interrupted = false;
            try
            {
                token.ThrowIfCancellationRequested();
                var waitBudget = budget.Cap(helperTimeoutMs);
                waitBudget.ThrowIfExpired("Process command-line query deadline elapsed before helper start.");
                process = Process.Start(new ProcessStartInfo
                {
                    FileName = "wmic", Arguments = $"process where ProcessId={pid} get CommandLine /value",
                    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                });
                if (process == null) throw new InvalidOperationException("WMIC did not return a helper process.");
                observation.HelperProcessId = process.Id;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                _ = stdout.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                _ = stderr.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                observation.FailureStage = "process_exit";
                observation.Exited = WaitForProcessQuery(() => process.WaitForExit(0), waitBudget, token);
                if (!observation.Exited) return observation;
                observation.ExitCode = process.ExitCode;
                observation.FailureStage = "stdout_read";
                var outputBudget = budget.Cap(100);
                observation.StdoutComplete = WaitForProcessQuery(() => stdout.IsCompleted, outputBudget, token);
                if (observation.StdoutComplete) observation.Stdout = stdout.GetAwaiter().GetResult();
                if (stderr.Status == TaskStatus.RanToCompletion) observation.StderrLength = stderr.Result.Length;
                return observation;
            }
            catch (ThreadAbortException) { interrupted = true; throw; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { interrupted = true; throw; }
            catch (Exception ex) { observation.Exception = ex; return observation; }
            finally
            {
                // Only this query helper is terminated; the target PID is read-only evidence.
                if (process != null)
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(); // Process owns the helper handle; never kill the inspected target PID.
                            var cleanupWait = budget.RemainingMilliseconds(250);
                            if (cleanupWait > 0 && !process.WaitForExit(cleanupWait))
                                throw new TimeoutException("The process command-line helper did not exit after termination.");
                        }
                    }
                    catch (Exception ex) { observation.CleanupException = ex; }
                    try { process.Dispose(); }
                    catch (Exception ex) { observation.CleanupException = observation.CleanupException == null ? ex :
                        new AggregateException(observation.CleanupException, ex); }
                    if (interrupted && observation.CleanupException != null)
                        Logger.LifecycleFailure("process_command_line_helper_cleanup_failed",
                            $"targetPid={pid} helperPid={observation.HelperProcessId}", observation.CleanupException,
                            scope: "process-command-line|" + pid);
                }
            }
        }

        internal static bool WaitForProcessQuery(Func<bool> completed, MonotonicProbeBudget budget,
            CancellationToken token, Action<int> waitOverride = null)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (budget.RemainingMilliseconds() == 0) return false;
                var done = completed();
                token.ThrowIfCancellationRequested();
                if (budget.RemainingMilliseconds() == 0) return false;
                if (done) return true;
                var remaining = budget.RemainingMilliseconds(100);
                if (remaining == 0) return false;
                if (waitOverride != null) waitOverride(remaining);
                else if (token.WaitHandle.WaitOne(remaining)) token.ThrowIfCancellationRequested();
            }
        }
    }
}
