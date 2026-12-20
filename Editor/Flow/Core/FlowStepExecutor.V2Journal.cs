using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private readonly long[] _v2StoragePerformanceTicks = new long[14];
        private long _v2StoragePerformanceTotal, _v2StoragePerformanceLastFlush;
        private int _v2StoragePerformanceCount, _v2StoragePerformanceMaxBytes;
        private string _v2StoragePerformanceSuite;

        // Fixed-size diagnostic aggregation, emitted only when real commits occur. No extra
        // checkpoint, timer, polling log, file or lifecycle authority is introduced.
        private void V2JournalStoragePerformance(V2StorageTransaction transaction, FlowSuiteCheckpointV2 before,
            FlowSuiteCheckpointV2 checkpoint)
        {
            try
            {
                if (!transaction.Performance.Enabled) return;
                long now = transaction.Performance.Timestamp();
                long frequency = System.Diagnostics.Stopwatch.Frequency;
                string[] names = V2StoragePerformanceNames;
                for (int i = 0; i < names.Length; i++)
                    transaction.Performance.Add("storage", transaction.Fence.storagePhase + "/" + names[i],
                        transaction.PerformanceRun, transaction.PerformanceInstance, transaction.PerformanceTicks[i]);
                transaction.Performance.Add("transaction", transaction.Fence.storagePhase,
                    transaction.PerformanceRun, transaction.PerformanceInstance, now - transaction.PerformanceStarted, transaction.PerformanceBytes);
                if (!(_host is IFlowJournalHost sink) || !V2LogEnabled(FlowDiagnosticLevel.Debug)) return;
                if (_v2StoragePerformanceSuite != checkpoint.suite.suiteRunId)
                {
                    Array.Clear(_v2StoragePerformanceTicks, 0, _v2StoragePerformanceTicks.Length);
                    _v2StoragePerformanceTotal = 0; _v2StoragePerformanceCount = 0;
                    _v2StoragePerformanceMaxBytes = 0;
                    _v2StoragePerformanceSuite = checkpoint.suite.suiteRunId;
                    _v2StoragePerformanceLastFlush = transaction.PerformanceStarted;
                }
                for (int i = 0; i < _v2StoragePerformanceTicks.Length; i++)
                    _v2StoragePerformanceTicks[i] += transaction.PerformanceTicks[i];
                _v2StoragePerformanceTotal += now - transaction.PerformanceStarted;
                _v2StoragePerformanceCount++;
                _v2StoragePerformanceMaxBytes = Math.Max(_v2StoragePerformanceMaxBytes, transaction.PerformanceBytes);
                bool terminalBoundary = checkpoint.suite.terminal && before?.suite.terminal != true
                    || checkpoint.activeChild?.header.terminal == true && before?.activeChild?.header.terminal != true;
                if (!terminalBoundary
                    && now - _v2StoragePerformanceLastFlush < 30 * frequency) return;
                string durations = V2StoragePerformanceDetail(_v2StoragePerformanceTicks);
                sink.WriteFlowJournal(new FlowJournalEvent {
                    eventType = "checkpoint.performance", operationId = checkpoint.suite.operationId,
                    suiteRunId = checkpoint.suite.suiteRunId, commitId = checkpoint.commitId,
                    level = "DEBUG", outputDirectory = checkpoint.suite.reportDirectory, minimumLevel = V2DiagnosticLevel.ToString(), outcome = "Committed", durationMs = _v2StoragePerformanceTotal * 1000 / frequency,
                    // Periodic logging must not re-encode the entire growing ledger on
                    // the owner thread. Full samples remain in reports/failure evidence.
                    performance = _v2Performance.Snapshot("checkpoint.currentOccurrence",
                        runId: transaction.PerformanceRun ?? "", instanceId: transaction.PerformanceInstance ?? ""),
                    detail = "commits=" + _v2StoragePerformanceCount + " maxBytes=" + _v2StoragePerformanceMaxBytes
                        + " " + durations + " (aggregate; total also includes scheduling/native work/adoption; samples=current occurrence; full ledger=report)",
                });
                Array.Clear(_v2StoragePerformanceTicks, 0, _v2StoragePerformanceTicks.Length);
                _v2StoragePerformanceTotal = 0; _v2StoragePerformanceCount = 0; _v2StoragePerformanceMaxBytes = 0;
                _v2StoragePerformanceLastFlush = now;
            }
            catch (Exception error) { try { _host.ReportDiagnosticFailure(error); } catch { } }
        }

        private static readonly string[] V2StoragePerformanceNames = { "freeze", "candidateValidate", "read", "prepare", "permitWait", "writeReadback",
            "decode", "readbackValidate", "evidenceFreeze", "workerTransform", "transformedValidate", "workerQueue", "adoptionWait", "nativeWait" };
        private static string V2StoragePerformanceDetail(long[] ticks)
        {
            var names = V2StoragePerformanceNames;
            return string.Join(" ", names.Select((name, i) => name + "Ms="
                + (System.Threading.Interlocked.Read(ref ticks[i]) * 1000 / System.Diagnostics.Stopwatch.Frequency)));
        }

        private void V2ReportFailure(string category, string message, Exception exception, string scope, bool terminal,
            bool synthetic = false, bool alreadyReported = false, string code = null, string expectedInfo = null)
        {
            var severity = exception == null || synthetic ? FlowDiagnosticLevel.Error : FlowDiagnosticLevel.Exception;
            // Use original owner coordinates even before acceptance. Never borrow a predecessor's Case.
            var parent = _acceptedV2 != null && (_acceptedV2.suite.suiteRunId == scope
                || _acceptedV2.activeChild?.header.runId == scope || V2Record?.instanceId == scope
                || _acceptedV2.suite.caseRuns?.Any(row => row.runId == scope) == true) ? _acceptedV2 : null;
            var minimum = parent == null ? (_host as IFlowScopedDiagnosticHost)?.ProjectLogLevel ?? FlowDiagnosticLevel.Info : V2DiagnosticLevel;
            if (_host is IFlowJournalHost sink)
            {
                try
                {
                    var fence = new[] { _suiteStorageWork?.v2?.Fence, _suiteStorageWork?.restoreV2?.Fence, _v2LastFence }
                        .FirstOrDefault(item => item != null && item.suiteRunId == scope);
                    var child = parent?.activeChild;
                    var archived = child == null ? parent?.suite.caseRuns?.FirstOrDefault(row => row.runId == scope) : null;
                    sink.WriteFlowJournal(new FlowJournalEvent {
                        outputDirectory = parent?.suite.reportDirectory, minimumLevel = minimum.ToString(),
                        eventType = "execution.error", level = severity.ToString().ToUpperInvariant(), outcome = "Unverified",
                        operationId = fence?.operationId ?? parent?.suite.operationId,
                        suiteRunId = fence?.suiteRunId ?? parent?.suite.suiteRunId ?? scope,
                        runId = child?.header.runId ?? archived?.runId, caseId = child?.control.caseId ?? archived?.caseId,
                        instanceId = child != null && scope == V2Record?.instanceId ? scope : null,
                        selectionId = child?.control.selectionId, phase = fence?.storagePhase ?? child?.header.stage,
                        detail = message, diagnostic = exception?.ToString(),
                        errorCode = code ?? _v2Failure ?? _v2SafetyCode,
                        performance = _v2Performance.Snapshot("execution.failure.incomplete"),
                    });
                }
                catch (Exception error) { try { _host.ReportDiagnosticFailure(error); } catch { } }
            }
            if (alreadyReported) return;
            if (expectedInfo != null) { V2ReportInfo(expectedInfo, scope); return; }
            if (_host is IFlowScopedDiagnosticHost diagnostics)
                diagnostics.WriteFlowDiagnostic(severity, minimum, category, message, synthetic ? null : exception, scope, terminal);
            else _host.ReportFailure(category, message, exception, scope, terminal);
        }

        // Invoked only after the original parent commit is adopted. No polling or extra state owner.
        private void V2JournalCommitted(FlowSuiteCheckpointV2 before, FlowSuiteCheckpointV2 after)
        {
            using var measurement = V2Measure("journalCommit");
            if (!(_host is IFlowJournalHost sink)) return;
            try
            {
                var suite = after.suite;
                void Emit(string kind, string detail = null, string outcome = null, FlowRunCheckpointV2 child = null,
                    FlowStepRecord record = null, int index = -1)
                {
                    var occurrence = index < 0 ? null : child?.occurrences.FirstOrDefault(item => item.recordIndex == index);
                    var action = occurrence == null ? null : V2FindNode(occurrence.nodeId) as FlowAction;
                    // A successful Finally action and stage changes must not inherit an earlier Step's fault.
                    var error = kind == "case.completed" ? child?.header.error
                        : kind == "step.error" || kind == "step.completed" ? record?.error : null;
                    string level = error != null || outcome == "Failed" || outcome == "TimedOut" || outcome == "Aborted" ? "ERROR"
                        : outcome == "Skipped" || outcome == "SucceededWithWarnings" ? "WARNING"
                        : kind.StartsWith("step.", StringComparison.Ordinal) || kind == "case.phase" || kind == "prepare.selected" || kind == "control.decision" ? "DEBUG" : "INFO";
                    bool enabled = Enum.TryParse<FlowDiagnosticLevel>(level, true, out var severity) && V2LogEnabled(severity);
                    sink.WriteFlowJournal(new FlowJournalEvent {
                        outputDirectory = suite.reportDirectory, minimumLevel = V2DiagnosticLevel.ToString(),
                        eventType = kind, operationId = suite.operationId, suiteRunId = suite.suiteRunId,
                        commitId = after.commitId, runId = child?.header.runId, caseId = child?.control.caseId,
                        selectionId = child?.control.selectionId, instanceId = record?.instanceId,
                        stepId = action?.StepId, nodeId = occurrence?.nodeId, phase = occurrence?.phase ?? child?.header.stage,
                        loop = !enabled || occurrence == null ? null : string.Join(",", occurrence.loopAncestry.Select(item => item.nodeId + "#" + item.iteration)),
                        outcome = outcome, detail = enabled ? detail : null, argumentsJson = enabled && V2LogEnabled(FlowDiagnosticLevel.Debug) ? action?.ArgumentsJson : null,
                        inputsJson = enabled && V2LogEnabled(FlowDiagnosticLevel.Debug) ? record?.boundInputsJson ?? (kind == "case.started" ? _v2Plan.Suite.Selection.First(item => item.SelectionId == child.control.selectionId).InputsJson : null) : null, outputsJson = enabled && V2LogEnabled(FlowDiagnosticLevel.Debug) ? record?.outputsJson : null,
                        errorCode = error?.code, diagnostic = error?.diagnostic,
                        level = level,
                        durationMs = record != null && record.finishedAtUtcMs > 0 && record.startedAtUtcMs > 0
                            ? record.finishedAtUtcMs - record.startedAtUtcMs : 0,
                        timeoutMs = action?.TimeoutMs ?? 0, reportDirectory = child?.header.reportDirectory ?? suite.reportDirectory,
                    });
                }
                if (before == null || before.suite.suiteRunId != suite.suiteRunId)
                    Emit("suite.started", "整轮执行已接纳，用例数=" + suite.caseRuns.Length, suite.status);
                if (before?.pause?.mode != after.pause?.mode)
                    Emit("control.changed", "调度控制=" + after.pause?.mode);
                if (suite.cancelRequested && before?.suite.cancelRequested != true)
                    Emit("cancel.accepted", "已接纳取消，沿原期限清理");
                var child = after.activeChild;
                var previous = before?.activeChild;
                if (child != null)
                {
                    if (previous?.header.runId != child.header.runId)
                    {
                        previous = null;
                        Emit("case.started", "用例开始", child: child);
                    }
                    if (previous?.header.stage != child.header.stage)
                        Emit("case.phase", "阶段=" + child.header.stage, child: child);
                    var indices = new HashSet<int> { child.header.cursor, previous?.header.cursor ?? -1 };
                    for (int i = previous?.header.steps.Count ?? 0; i < child.header.steps.Count; i++) indices.Add(i);
                    if (child.header.terminal) for (int i = 0; i < child.header.steps.Count; i++) indices.Add(i);
                    foreach (int i in indices.OrderBy(value => value))
                    {
                        if (i < 0 || i >= child.header.steps.Count) continue;
                        var record = child.header.steps[i];
                        var old = previous != null && i < previous.header.steps.Count ? previous.header.steps[i] : null;
                        if (record.startedAtUtcMs > 0 && (old?.startedAtUtcMs ?? 0) == 0)
                            Emit("step.started", "步骤开始，参数绑定与运行时校验已完成", child: child, record: record, index: i);
                        if (record.error != null && (old?.error == null || old.error.code != record.error.code || old.error.diagnostic != record.error.diagnostic))
                            Emit("step.error", record.error.message, child: child, record: record, index: i);
                        if (record.cleanupStartedAtUtcMs > 0 && (old?.cleanupStartedAtUtcMs ?? 0) == 0)
                            Emit("step.cleanup", "步骤清理开始", child: child, record: record, index: i);
                        if (record.finishedAtUtcMs > 0 && (old?.finishedAtUtcMs ?? 0) == 0)
                            Emit("step.completed", "步骤结束；清理=" + record.cleanupState, record.outcome.ToString(), child, record, i);
                    }
                    if (V2LogEnabled(FlowDiagnosticLevel.Debug)) foreach (var frame in child.control.frames.Where(item => item.prepareDeadlineUtcMs > 0 && item.selectedBranch >= 0))
                        if (before?.activeChild?.control.frames.FirstOrDefault(item => item.activationId == frame.activationId)?.selectedBranch < 0)
                        {
                            var sequence = (FlowSequence)V2FindNode(frame.nodeId);
                            int entry = sequence.PrepareEntry(frame.selectedBranch);
                            string match = frame.selectedBranch == 0 ? "none" : sequence.Children[frame.selectedBranch - 1].NodeId;
                            string checks = string.Join(",", sequence.Children.Select((node, index) => new { node, index })
                                .Where(item => item.node is FlowAction action && action.Prepare != "")
                                .Select(item => item.node.NodeId + "=" + (frame.selectedBranch == 0 || item.index >= frame.selectedBranch
                                    ? "notMatched" : item.index == frame.selectedBranch - 1 ? "matched" : "notChecked")));
                            string skipped = string.Join(",", sequence.Children.Take(entry).OfType<FlowAction>()
                                .Where(action => action.Prepare == "true").Select(action => action.NodeId));
                            Emit("prepare.selected", "sequence=" + frame.nodeId + "; matched=" + match
                                + "; entry=" + (entry == sequence.Children.Count ? "$end" : sequence.Children[entry].NodeId)
                                + "; checks=[" + checks + "]; skipped=[" + skipped + "]; unmarked=execute", child: child);
                        }
                    if (child.predicateDecisions.Length > (previous?.predicateDecisions.Length ?? 0))
                        Emit("control.decision", "条件/循环判定已提交，序号=" + child.predicateDecisions.Length, child: child);
                    if (child.header.terminal && previous?.header.terminal != true)
                        Emit("case.completed", "用例结束；清理=" + child.header.cleanupOutcome + "；证据=" + child.header.evidenceOutcome
                            + "；原因=" + child.header.error?.message, child.header.status, child);
                }
                if (after.suite.stage == "CaseArchived" && before?.suite.stage != "CaseArchived")
                {
                    V2PerformanceTerminal(after, "case.archived");
                    var row = suite.caseRuns[suite.cursor - 1];
                    if (row.expectedFailureMatched)
                        sink.WriteFlowJournal(new FlowJournalEvent {
                            eventType = "case.expected_failure_matched", level = "INFO", minimumLevel = V2DiagnosticLevel.ToString(),
                            outputDirectory = suite.reportDirectory, operationId = suite.operationId, suiteRunId = suite.suiteRunId,
                            runId = row.runId, caseId = row.caseId, commitId = after.commitId, outcome = row.status,
                            errorCode = row.errorCode, detail = "用例通过（符合预期） originalStatus=" + row.originalStatus
                        });
                }
                if (suite.terminal && before?.suite.terminal != true)
                {
                    V2PerformanceTerminal(after, "suite.committed");
                    foreach (var row in suite.caseRuns.Where(item => item.status == "NotRun" || item.status == "Skipped"))
                        Emit("case.not_run", "用例=" + row.caseId + "；数据行=" + row.rowId + "；原因=" + (row.detail ?? suite.detail), row.status);
                    Emit("suite.completed", "用例统计=" + string.Join(",", suite.caseRuns.GroupBy(item => item.status).Select(group => group.Key + ":" + group.Count()))
                        + "；耗时ms=" + (suite.finishedAtUtcMs - suite.startedAtUtcMs) + "；清理=" + suite.cleanupOutcome
                        + "；证据=" + suite.evidenceOutcome + "；报告=" + suite.reportOutcome + "；错误=" + suite.errorCode + " " + suite.detail, suite.status);
                }
            }
            catch (Exception error) { try { _host.ReportDiagnosticFailure(error); } catch { /* A broken diagnostic observer cannot undo a committed owner state. */ } }
        }

        private void V2JournalRestored()
        {
            if (!(_host is IFlowJournalHost sink) || _acceptedV2 == null || _acceptedV2.suite.terminal) return;
            try
            {
                V2PerformanceBegin(_acceptedV2);
                _v2Performance.MarkResumed();
                sink.WriteFlowJournal(new FlowJournalEvent {
                    outputDirectory = _acceptedV2.suite.reportDirectory, minimumLevel = V2DiagnosticLevel.ToString(),
                    eventType = "execution.resumed", operationId = _acceptedV2.suite.operationId,
                    suiteRunId = _acceptedV2.suite.suiteRunId, runId = V2Child?.header.runId,
                    caseId = V2Child?.control.caseId, selectionId = V2Child?.control.selectionId,
                    instanceId = V2Record?.instanceId, commitId = _acceptedV2.commitId,
                    detail = "读取原持久化执行；不重放已提交步骤，不续期；阶段=" + _acceptedV2.suite.stage,
                });
            }
            catch (Exception error) { try { _host.ReportDiagnosticFailure(error); } catch { } }
        }
    }
}
