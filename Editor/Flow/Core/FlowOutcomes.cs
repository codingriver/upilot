using System;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Read-only result projections; no execution, resource release, lifecycle or persistence decisions.</summary>
    public static class FlowOutcomes
    {
        public static string ProjectBusinessOutcome(FlowStepRun run)
        {
            if (!string.IsNullOrEmpty(run.disposition?.requestId)) return "Unknown";
            if (!run.terminal) return "Pending";
            return ProjectCompletedBusinessOutcome(run);
        }

        public static string ProjectCompletedBusinessOutcome(FlowStepRun run)
        {
            if (!string.IsNullOrEmpty(run.disposition?.requestId)) return "Unknown";
            if (run.steps == null || run.steps.Count == 0) return "Unknown";
            if (System.Linq.Enumerable.Any(run.steps, s => s.outcome == FlowStepStatus.TimedOut)) return "TimedOut";
            if (System.Linq.Enumerable.Any(run.steps, s => s.outcome == FlowStepStatus.Failed)) return "Failed";
            if (System.Linq.Enumerable.Any(run.steps, s => s.outcome == FlowStepStatus.Canceled)) return "Canceled";
            if (!System.Linq.Enumerable.All(run.steps, s => s.stage == "Completed")) return "Unknown";
            // An accepted cancellation may skip every Normal item, or arrive after Normal
            // completed while Finally still runs. Neither requires a canceled Step result.
            if (run.cancelRequested && run.status == "Canceled") return "Canceled";
            if (!System.Linq.Enumerable.Any(run.steps, s => s.outcome == FlowStepStatus.Succeeded
                || s.outcome == FlowStepStatus.SucceededWithWarnings)) return "Unknown";
            return System.Linq.Enumerable.Any(run.steps, s => s.outcome == FlowStepStatus.Skipped
                || s.outcome == FlowStepStatus.SucceededWithWarnings) ? "SucceededWithWarnings" : "Succeeded";
        }

        public static string ProjectSuiteBusinessOutcome(FlowStepSuiteRun suite)
        {
            var outcomes = suite.caseRuns.Select(c => c.businessOutcome ?? "Unknown").ToArray();
            if (!suite.terminal && suite.caseRuns.Any(c => c.status == "Running" || c.status == "NotRun")) return "Pending";
            foreach (var failure in new[] { "TimedOut", "Failed" })
                if (outcomes.Contains(failure)) return failure;
            if (suite.caseRuns.Any(c => c.startIntent && !c.startCommitted)) return "Unknown";
            if (suite.terminal && suite.status == "TimedOut") return "TimedOut";
            if (outcomes.Contains("Canceled") || (suite.terminal && suite.status == "Canceled")) return "Canceled";
            if (outcomes.Length == 0 || outcomes.Any(s => s != "Succeeded" && s != "SucceededWithWarnings")) return "Unknown";
            return outcomes.Contains("SucceededWithWarnings") ? "SucceededWithWarnings" : "Succeeded";
        }

        public static void StampSuiteOutcomes(FlowStepSuiteRun suite)
        {
            suite.acceptanceSnapshotOutcome = suite.acceptanceSnapshotContractVersion == 1
                ? "Verified" : "Unknown";
            suite.businessOutcome = ProjectSuiteBusinessOutcome(suite);
            bool knownStarts = suite.caseRuns.All(c => !c.startIntent || c.startCommitted);
            var started = suite.caseRuns.Where(c => c.startCommitted).ToArray();
            suite.cleanupOutcome = !suite.terminal || suite.reportWorkPending || suite.caseVerificationWorkPending || suite.storageWorkPending ? "Pending"
                : suite.persistenceOutcome == "Unverified" ? "Unverified" : !knownStarts ? "Unknown" : started.Length == 0 ? "NotRequired"
                : started.Any(c => c.cleanupOutcome != "Verified" && c.cleanupOutcome != "NotRequired") ? "Unverified"
                : started.All(c => c.cleanupOutcome == "NotRequired") ? "NotRequired" : "Verified";
            // Child evidence is an independent observed fact. A hashed report never upgrades missing evidence.
            suite.evidenceOutcome = !suite.terminal ? "Pending"
                : !knownStarts ? "Unknown"
                : started.Any(c => c.evidenceOutcome == "Unverified") ? "Unverified"
                : started.Any(c => c.evidenceOutcome != "Verified" && c.evidenceOutcome != "NotRequired") ? "Unknown"
                : started.All(c => c.evidenceOutcome == "NotRequired") ? "NotRequired" : "Verified";
        }
    }
}
