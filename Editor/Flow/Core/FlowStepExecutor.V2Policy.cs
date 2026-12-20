using System;
using System.IO;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private const string V2FailurePausePrefix = "flow-policy/failure/";
        private FlowExecutionSettings V2RunOptions => _v2Plan?.ExecutionPolicy?.RunOptions;

        // Path calculation only on the owner thread. The original file worker
        // verifies every existing ancestor and actual bytes before committing.
        private static string V2PolicyOutputRoot(string projectRoot, string requested)
        {
            string root = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string path = Path.GetFullPath(Path.IsPathRooted(requested) ? requested : Path.Combine(root, requested));
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, comparison))
                throw new InvalidDataException("FLOW_POLICY_OUTPUT_OUTSIDE_PROJECT");
            return path;
        }

        private FlowStepRecord V2ActiveFailurePauseRecord()
        {
            var last = _acceptedV2?.pause?.commands?.LastOrDefault();
            if (V2RunOptions == null || _acceptedV2.pause.mode != "Paused" || last?.kind != "Pause"
                || last.commandId == null || !last.commandId.StartsWith(V2FailurePausePrefix, StringComparison.Ordinal)) return null;
            string occurrence = last.commandId.Substring(V2FailurePausePrefix.Length);
            return V2Child?.header.steps.SingleOrDefault(record => record.instanceId == occurrence && record.stage == "Completed"
                && record.finishedAtUtcMs > 0);
        }

        private long V2FailurePauseDeadline(FlowStepRecord record)
        {
            var options = V2RunOptions;
            if (record == null || options == null) return 0;
            // Pausing never grants additional Case/Suite time, including manual pauses.
            long cap = Math.Min(V2BusinessDeadline, _acceptedV2.suite.deadlineUtcMs);
            if (!options.Unattended || options.PauseTimeoutMs == 0 || options.PauseTimeoutPolicy == "manual") return cap;
            return V2Deadline(record.finishedAtUtcMs, options.PauseTimeoutMs, cap);
        }

        private bool V2TickFailurePolicy(FlowControlState control)
        {
            var options = V2RunOptions;
            var record = V2Record;
            if (options == null || record == null || string.IsNullOrEmpty(control.PendingOccurrenceId)) return false;
            if (V2Child.header.cancelRequested || _acceptedV2.suite.cancelRequested
                || _clock() >= V2BusinessDeadline || _clock() >= _acceptedV2.suite.deadlineUtcMs) return false;
            var active = V2ActiveFailurePauseRecord();
            if (active != null)
            {
                long deadline = V2FailurePauseDeadline(active);
                if (_clock() < deadline) return true;
                if (options.Unattended && options.PauseTimeoutMs > 0 && options.PauseTimeoutPolicy != "manual")
                {
                    var candidate = FlowExecutionDraft.Create(_acceptedV2);
                    string policy = options.PauseTimeoutPolicy;
                    string commandId = "flow-policy/" + policy + "/" + active.instanceId;
                    if (candidate.pause.commands.Length >= 256) throw new InvalidOperationException("FLOW_V2_CONTROL_COMMAND_LIMIT");
                    candidate.pause.commands = candidate.pause.commands.Concat(new[] { new FlowControlCommandCheckpoint {
                        commandId = commandId, kind = "Resume", grantId = "" } }).ToArray();
                    candidate.pause.mode = "Running"; candidate.pause.grantId = "";
                    candidate.pause.grantedOccurrenceId = ""; candidate.pause.caseBoundaryStop = false;
                    if (policy == "auto_abort")
                    {
                        candidate.suite.cancelRequested = true;
                        candidate.activeChild.header.cancelRequested = true;
                        V2BeginShutdown(candidate, _clock());
                    }
                    QueueV2Parent(candidate, "FailurePauseTimeout", V2PersistenceDeadline(candidate), evidenceOnly: true);
                    return true;
                }
                return false;
            }
            bool failure = record.outcome == FlowStepStatus.Failed || record.outcome == FlowStepStatus.TimedOut;
            bool verified = record.cleanupState == "Verified" || record.cleanupState == "NotRequired";
            if (!options.Headed || !options.DebugOnFailure || !failure || !verified || V2Occurrence.phase != "Normal"
                || record.error?.code == "STEP_CLEANUP_TIMEOUT" || V2Child.header.finallyFailureAtUtcMs > 0) return false;
            string receipt = V2FailurePausePrefix + record.instanceId;
            if (_acceptedV2.pause.commands.Any(command => command.commandId == receipt)) return false;
            // User Pause/SingleStep owns its current boundary; a failed single
            // step must stop once under that grant rather than creating a second pause.
            if (_acceptedV2.pause.mode != "Running") return false;
            if (_acceptedV2.pause.commands.Length >= 256) throw new InvalidOperationException("FLOW_V2_CONTROL_COMMAND_LIMIT");
            var paused = FlowExecutionDraft.Create(_acceptedV2);
            paused.pause.commands = paused.pause.commands.Concat(new[] { new FlowControlCommandCheckpoint {
                commandId = receipt, kind = "Pause", grantId = "" } }).ToArray();
            paused.pause.mode = "Paused"; paused.pause.grantId = ""; paused.pause.grantedOccurrenceId = "";
            paused.pause.caseBoundaryStop = false;
            QueueV2Parent(paused, "FailurePolicyPause", V2PersistenceDeadline(paused), evidenceOnly: true);
            return true;
        }

        private bool V2StopAtSourceBoundary(FlowSuiteCheckpointV2 candidate)
        {
            var policy = _v2Plan.ExecutionPolicy;
            int cursor = candidate.suite.cursor;
            if (policy?.RunOptions.StopOnFirstFailure != true || cursor == 0) return false;
            string previous = _v2Plan.Suite.Selection[cursor - 1].SelectionId;
            var group = policy.SourceGroups.Single(source => source.SelectionIds.Contains(previous));
            if (group.SelectionIds.Last() != previous) return false;
            var failures = candidate.suite.caseRuns.Take(cursor).Where(row => group.SelectionIds.Contains(row.rowId)
                && !SuitePassed(row.status)).ToArray();
            if (failures.Length == 0) return false;
            var first = failures[0];
            candidate.suite.pendingCompletionStatus = first.status == "TimedOut" ? "TimedOut" : "Failed";
            candidate.suite.pendingCompletionCode = first.errorCode;
            candidate.suite.pendingCompletionDetail = first.detail;
            return true;
        }

        // Only new acceptances carry the project level; old snapshots retain their per-run override.
        internal static FlowDiagnosticLevel AcceptedDiagnosticLevel(string settingsJson, FlowExecutionSettings options)
        {
            var settings = FlowJsonCodec.ParseObject(settingsJson ?? "{}");
            string value = FlowJsonSchema.Property(settings, "projectLogLevel")?.Value ?? options?.LogLevel
                ?? FlowJsonSchema.Property(settings, "flowLogLevel")?.Value;
            return Enum.TryParse<FlowDiagnosticLevel>(value, out var level) ? level : FlowDiagnosticLevel.Info;
        }

        private string _v2LogSuite;
        private FlowDiagnosticLevel _v2LogLevel = FlowDiagnosticLevel.Info;
        private FlowDiagnosticLevel V2DiagnosticLevel
        {
            get
            {
                if (_acceptedV2 == null) return (_host as IFlowScopedDiagnosticHost)?.ProjectLogLevel ?? FlowDiagnosticLevel.Info;
                if (_v2LogSuite == _acceptedV2.suite.suiteRunId) return _v2LogLevel;
                _v2LogLevel = AcceptedDiagnosticLevel(_acceptedV2.acceptedPlan.executionSettingsJson, V2RunOptions);
                _v2LogSuite = _acceptedV2.suite.suiteRunId;
                return _v2LogLevel;
            }
        }
        FlowDiagnosticLevel IFlowCallbackDiagnosticContext.DiagnosticMinimum => V2DiagnosticLevel;
        string IFlowCallbackDiagnosticContext.DiagnosticInstanceId => V2Record?.instanceId;

        private void V2ReportInfo(string message, string scope)
        {
            if (V2LogEnabled(FlowDiagnosticLevel.Info) && _host is IFlowScopedDiagnosticHost diagnostics)
                diagnostics.WriteFlowDiagnostic(FlowDiagnosticLevel.Info, V2DiagnosticLevel, "Flow", message, null, scope, false);
        }

        private void V2ReportWarning(string category, string message, string scope)
        {
            if (_host is IFlowScopedDiagnosticHost diagnostics)
                diagnostics.WriteFlowDiagnostic(FlowDiagnosticLevel.Warning, V2DiagnosticLevel, category, message, null, scope, false);
            else _host.ReportWarning(category, message, scope);
        }

        private bool V2LogEnabled(FlowDiagnosticLevel level) => level >= V2DiagnosticLevel;

        private void V2Verbose(FlowStepRun run, FlowStepRecord record, string eventType)
        {
            if (!V2LogEnabled(FlowDiagnosticLevel.Debug)) return;
            try
            {
                string message = "runId=" + run.runId + " operationId=" + run.operationId + " occurrenceId=" + record.instanceId
                    + " event=" + eventType + " outcome=" + record.outcome + " cleanup=" + record.cleanupState;
                if (_host is IFlowVerboseLogHost verbose) verbose.WriteFlowVerbose(message);
                else _host.ReportDiagnosticFailure(new InvalidOperationException("FLOW_VERBOSE_LOG_HOST_UNAVAILABLE"));
            }
            catch (Exception error) { _host.ReportDiagnosticFailure(error); }
        }
    }
}
