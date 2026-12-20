using System;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    // The existing Case receipt retains the complete pre-reserved envelope. Only the
    // shutdown deadline is mutable once, when Normal ends; historical plans use the old cap.
    internal static class FlowCaseTiming
    {
        // Older frozen selections retain the full Case budget, including on skipped items.
        internal static bool SharesFrameworkReserve(FlowCase definition, FlowCaseSelection selection) =>
            selection.WorstCaseMs < definition.WorstCaseMs;
        internal static long ShutdownWindowMs(FlowCase definition, FlowCaseSelection selection) =>
            SharesFrameworkReserve(definition, selection) ? definition.FrameworkTimeoutMs : definition.FinallyTimeoutMs;
        internal static long NormalDeadline(FlowStepRun run, FlowCase definition, FlowCaseSelection selection) => definition.FinallyTimeoutMs == 0
            ? run.caseDeadlineUtcMs : Math.Min(checked(run.startedAtUtcMs + definition.CaseTimeoutMs),
                run.caseDeadlineUtcMs - (selection.WorstCaseMs - definition.CaseTimeoutMs));
        internal static long ShutdownDeadline(FlowStepRun run) => run.finallyDeadlineUtcMs > 0
            ? Math.Min(run.finallyDeadlineUtcMs, run.caseDeadlineUtcMs) : run.caseDeadlineUtcMs;
        internal static void BeginShutdown(FlowStepRun run, FlowCase definition, FlowCaseSelection selection, long observedAt)
        {
            if (definition.FinallyTimeoutMs == 0 || run.finallyDeadlineUtcMs != 0) return;
            long origin = Math.Min(observedAt, NormalDeadline(run, definition, selection));
            run.finallyDeadlineUtcMs = checked(origin + ShutdownWindowMs(definition, selection));
        }
    }

    public sealed partial class FlowStepExecutor
    {
        private static bool V2FinallyTotalExpired(FlowStepRun run) => run.finallyDeadlineUtcMs > 0
            && run.immediateStopRequestedAtUtcMs >= run.finallyDeadlineUtcMs;
        private FlowCase V2CaseDefinition => V2Child == null ? null
            : _v2Plan.Cases.Single(item => item.CaseId == V2Child.control.caseId);
        private FlowCaseSelection V2CaseSelection => _v2Plan.Suite.Selection[_acceptedV2.suite.cursor];
        private long V2NormalDeadline => V2Child == null ? long.MaxValue : FlowCaseTiming.NormalDeadline(V2Child.header, V2CaseDefinition, V2CaseSelection);
        private long V2BusinessDeadline => V2Child?.header.finallyDeadlineUtcMs > 0
            ? FlowCaseTiming.ShutdownDeadline(V2Child.header) : V2NormalDeadline;
        private long V2CleanupDeadlineCap(FlowStepRun run) => run.finallyDeadlineUtcMs > 0
            ? FlowCaseTiming.ShutdownDeadline(run) : run.caseDeadlineUtcMs;
        private void V2BeginShutdown(FlowSuiteCheckpointV2 parent, long now)
        {
            if (parent.activeChild == null) return;
            var definition = _v2Plan.Cases.Single(item => item.CaseId == parent.activeChild.control.caseId);
            FlowCaseTiming.BeginShutdown(parent.activeChild.header, definition, _v2Plan.Suite.Selection[parent.suite.cursor], now);
        }

        // Called before pending storage/native observation as well as ordinary dispatch.
        // A blocked writer cannot postpone callback revocation or buy another timeout window.
        private void V2ObserveFinallyDeadline()
        {
            if (_v2SafetyStop || _v2Failure != null || _acceptedV2?.suite.terminal != false || V2Child == null
                || V2Child.header.terminal || V2Child.header.stage == "Finalizing"
                    && (_v2Plan.ReportTimeoutMs == 0 || !V2Child.header.cleanupPending)) return;
            long deadline = V2Child.header.finallyDeadlineUtcMs;
            if (deadline > 0 && _clock() >= deadline) V2FreezeSafety("FLOW_FINALLY_TIMEOUT");
        }

        private bool V2TickNormalDeadline()
        {
            if (V2CaseDefinition?.FinallyTimeoutMs <= 0 || V2Child == null || V2Child.header.terminal
                || V2Child.header.stage == "Finalizing" || V2Child.header.finallyDeadlineUtcMs > 0
                || _clock() < V2NormalDeadline) return false;
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            V2BeginShutdown(candidate, _clock());
            candidate.activeChild.header.error ??= new FlowStepError { code = "FLOW_CASE_TIMEOUT",
                message = "Normal Case deadline expired; the original reserved Finally budget starts at that deadline." };
            V2ReportFailure("Flow", candidate.activeChild.header.error.message, new TimeoutException("FLOW_CASE_TIMEOUT"),
                candidate.activeChild.header.runId, true, synthetic: true);
            QueueV2Parent(candidate, "CaseTimeout", V2PersistenceDeadline(candidate), evidenceOnly: true);
            return true;
        }
    }
}
