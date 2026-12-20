using System;
using System.Diagnostics;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        private FlowPerformanceLedger _v2Performance = new FlowPerformanceLedger(false);
        private string _v2PerformanceSuite, _v2PerformanceRun, _v2PerformanceInstance;
        private string _v2PerformancePhase, _v2PerformanceReason;
        private long _v2PerformanceAt, _v2PerformancePollDue;
        private string _v2PerformanceReasonOverride;

        // Called only by the original owner. The observer does not query admission again.
        private void V2PerformanceObserve(bool finish = false, bool inTick = false)
        {
            if (!_v2Performance.Enabled) return;
            long now = Stopwatch.GetTimestamp();
            if (_v2PerformanceAt != 0)
                _v2Performance.AddObservedInterval(_v2PerformancePhase, _v2PerformanceReason,
                    _v2PerformanceRun, _v2PerformanceInstance, _v2PerformanceAt, now, _v2PerformancePollDue);
            _v2PerformanceAt = 0;
            var suite = _acceptedV2?.suite;
            // An idle owner has neither an accepted Suite nor a performance Suite id.
            // Two null ids must not establish ownership or dereference an absent checkpoint.
            bool observingAcceptedSuite = suite != null && suite.suiteRunId == _v2PerformanceSuite;
            if (finish || _v2Failure != null || observingAcceptedSuite && suite.terminal) return;
            var child = observingAcceptedSuite ? V2Child : null;
            var record = child == null ? null : V2Record;
            if (_acceptedV2 == null && _suiteStorageWork?.v2 == null) return;
            _v2PerformanceRun = child?.header.runId;
            _v2PerformanceInstance = record?.instanceId;
            _v2PerformancePhase = child == null ? (_acceptedV2?.suite.stage == "Finalizing" ? "suiteFinalization" : "betweenCases")
                : child.header.stage == "Finalizing" || child.header.terminal ? "caseFinalization"
                : record?.startedAtUtcMs > 0 && record.finishedAtUtcMs == 0 ? "step"
                : child.header.steps.Any(x => x.startedAtUtcMs > 0) ? "betweenSteps" : "beforeFirstStep";
            _v2PerformanceReason = inTick ? "ownerTick" : _v2PerformanceReasonOverride ?? (_suiteStorageWork?.v2?.NativeResourceTask?.IsCompleted == false ? "nativeResourcePending"
                : _suiteStorageWork != null ? "storagePending"
                : _acceptedV2?.pause?.mode == "Paused" ? "flowPaused"
                : _v2NextPoll > 0 && record?.finishedAtUtcMs == 0 && _v2PerformancePollDue > 0 ? "pollWait" : "unattributed");
            _v2PerformanceReasonOverride = null;
            _v2PerformanceAt = now;
        }
        private void V2PerformanceBegin(FlowSuiteCheckpointV2 parent, long started = 0)
        {
            string suiteId = parent.suite.suiteRunId;
            if (_v2PerformanceSuite == suiteId) return;
            var settings = FlowJsonCodec.ParseObject(parent.acceptedPlan?.executionSettingsJson ?? "{}");
            // A restored legacy plan predates the opt-in and retains its original policy.
            bool enabled = FlowJsonSchema.Property(settings, "flowReportTitle") == null || FlowJsonSchema.Property(settings, "flowPerformanceDetails")?.Value == "true";
            _v2Performance = new FlowPerformanceLedger(enabled); _v2PerformanceSuite = suiteId;
            _v2PerformanceAt = started; _v2PerformancePollDue = 0;
            _v2PerformancePhase = "suiteAdmission"; _v2PerformanceReason = "unattributed";
            _v2PerformanceRun = null; _v2PerformanceInstance = null; _v2PerformanceReasonOverride = null;
        }
        private void V2PerformanceSample(string dimension, string name, long started)
            => _v2Performance.Add(dimension, name, V2Child?.header.runId, V2Record?.instanceId, _v2Performance.Timestamp() - started);
        private IDisposable V2Measure(string name)
            => _v2Performance.Measure(name, V2Child?.header.runId, V2Record?.instanceId);
        private string V2MeasuredEditorIdentity()
        {
            using var measurement = V2Measure("editorIdentity");
            return _host.EditorIdentity;
        }
        private void V2PerformanceTerminal(FlowSuiteCheckpointV2 parent, string boundary)
        {
            V2PerformanceObserve(parent.suite.terminal);
            if (_v2Performance.Enabled && _host is IFlowJournalHost sink && V2LogEnabled(FlowDiagnosticLevel.Debug))
                sink.WriteFlowJournal(new FlowJournalEvent {
                    level = "DEBUG", outputDirectory = parent.suite.reportDirectory, minimumLevel = V2DiagnosticLevel.ToString(),
                    eventType = "execution.performance", operationId = parent.suite.operationId, suiteRunId = parent.suite.suiteRunId,
                    runId = parent.activeChild?.header.runId, commitId = parent.commitId,
                    detail = "Cumulative monotonic segment; final report write is included here, not rewritten into frozen reports.",
                    performance = _v2Performance.Snapshot(boundary, parent.suite.terminal)
                });
        }
    }
}
