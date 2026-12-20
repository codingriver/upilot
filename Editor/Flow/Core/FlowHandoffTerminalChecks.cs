using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Pure projection of the owner's existing terminal facts. Performs no IO or recovery.</summary>
    internal static class FlowHandoffTerminalChecks
    {
        internal const int MaximumIssues = 64;
        internal static FlowHandoffDiagnostic Assess(FlowStepSuiteRun suite, string commitId, long revision)
        {
            var result = new FlowHandoffDiagnostic {
                predecessorSuiteRunId = suite?.suiteRunId ?? "", predecessorOperationId = suite?.operationId ?? "",
                predecessorCommitId = commitId ?? suite?.storageCommitId ?? "", predecessorRevision = revision,
                serviceLifecycleId = suite?.serviceLifecycleId ?? "", editorIdentity = suite?.editorIdentity ?? "",
                predecessorStatus = suite?.status ?? "",
                executionSafetySatisfied = true, checkpointIntegritySatisfied = true, reportCompletenessSatisfied = true
            };
            var issues = new List<FlowHandoffIssue>();
            bool suiteFailed = false;
            void Check(bool satisfied, string category, string code, string field, object actual, string expected,
                FlowStepSuiteCaseResult row = null)
            {
                if (satisfied) return;
                if (category == "ExecutionSafety") result.executionSafetySatisfied = false;
                else if (category == "CheckpointIntegrity") result.checkpointIntegritySatisfied = false;
                else result.reportCompletenessSatisfied = false;
                suiteFailed |= row == null;
                result.issueCount++;
                if (issues.Count < MaximumIssues)
                    issues.Add(new FlowHandoffIssue { category = category, code = code, field = field,
                        actual = actual == null ? "<missing>" : Convert.ToString(actual, CultureInfo.InvariantCulture),
                        expected = expected, caseId = row?.caseId ?? "", caseRunId = row?.runId ?? "" });
            }
            bool Verified(string outcome) => outcome == "Verified" || outcome == "NotRequired";
            if (suite == null)
            {
                // No facts exist from which either dimension could be verified.
                result.executionSafetySatisfied = false;
                result.reportCompletenessSatisfied = false;
                Check(false, "CheckpointIntegrity", "FLOW_HANDOFF_SUITE_MISSING", "suite", null, "present");
            }
            else
            {
                Check(suite.terminal, "ExecutionSafety", "FLOW_HANDOFF_SUITE_NOT_TERMINAL", "terminal", suite.terminal, "true");
                Check(suite.stage == "Completed", "ExecutionSafety", "FLOW_HANDOFF_SUITE_STAGE_INCOMPLETE", "stage", suite.stage, "Completed");
                Check(suite.finishedAtUtcMs > 0, "ExecutionSafety", "FLOW_HANDOFF_FINISH_UNOBSERVED", "finishedAtUtcMs", suite.finishedAtUtcMs, ">0");
                Check(!suite.storageWorkPending, "CheckpointIntegrity", "FLOW_HANDOFF_STORAGE_PENDING", "storageWorkPending", suite.storageWorkPending, "false");
                Check(!suite.caseVerificationWorkPending, "CheckpointIntegrity", "FLOW_HANDOFF_CASE_VERIFICATION_PENDING", "caseVerificationWorkPending", suite.caseVerificationWorkPending, "false");
                Check(suite.persistenceOutcome == "Verified", "CheckpointIntegrity", "FLOW_HANDOFF_PERSISTENCE_UNVERIFIED", "persistenceOutcome", suite.persistenceOutcome, "Verified");
                Check(Verified(suite.cleanupOutcome), "TaskOutcome", "FLOW_HANDOFF_CLEANUP_UNVERIFIED", "cleanupOutcome", suite.cleanupOutcome, "Verified|NotRequired");
                Check(Verified(suite.evidenceOutcome), "EvidenceCompleteness", "FLOW_HANDOFF_EVIDENCE_UNVERIFIED", "evidenceOutcome", suite.evidenceOutcome, "Verified|NotRequired");
                Check(!suite.reportWorkPending, "ReportCompleteness", "FLOW_HANDOFF_REPORT_PENDING", "reportWorkPending", suite.reportWorkPending, "false");
                Check(suite.reportOutcome == "Written", "ReportCompleteness", "FLOW_HANDOFF_REPORT_NOT_WRITTEN", "reportOutcome", suite.reportOutcome, "Written");
                Check(suite.artifacts?.Any(item => item?.kind == "suiteSummary") == true, "ReportCompleteness",
                    "FLOW_HANDOFF_SUITE_SUMMARY_MISSING", "artifacts.suiteSummary", "absent", "registered");
                bool validRows = suite.caseRuns != null && suite.cursor >= 0 && suite.cursor <= suite.caseRuns.Length;
                Check(validRows, "CheckpointIntegrity", "FLOW_HANDOFF_CASE_SELECTION_INVALID", "caseRuns/cursor", suite.cursor, "present rows and cursor within bounds");
                if (validRows)
                    foreach (var row in suite.caseRuns.Take(suite.cursor))
                    {
                        if (row == null)
                        {
                            Check(false, "CheckpointIntegrity", "FLOW_HANDOFF_CASE_MISSING", "caseRuns.item", null, "present");
                            continue;
                        }
                        Check(row.finishedAtUtcMs > 0, "ExecutionSafety", "FLOW_HANDOFF_CASE_FINISH_UNOBSERVED", "finishedAtUtcMs", row.finishedAtUtcMs, ">0", row);
                        Check(string.IsNullOrEmpty(row.executionBlocker), "ExecutionSafety", "FLOW_EXECUTOR_CASE_NOT_ISOLATED", "executionBlocker", row.executionBlocker, "empty", row);
                        Check(Verified(row.cleanupOutcome), "TaskOutcome", "FLOW_HANDOFF_CASE_CLEANUP_UNVERIFIED", "cleanupOutcome", row.cleanupOutcome, "Verified|NotRequired", row);
                        Check(Verified(row.evidenceOutcome), "EvidenceCompleteness", "FLOW_HANDOFF_CASE_EVIDENCE_UNVERIFIED", "evidenceOutcome", row.evidenceOutcome, "Verified|NotRequired", row);
                        if (row.status == "Failed" && row.originalStatus == "NotRun" && !row.startCommitted && row.reportOutcome == "NotRequired") continue;
                        Check(row.reportOutcome == "Written", "ReportCompleteness", "FLOW_HANDOFF_CASE_REPORT_NOT_WRITTEN", "reportOutcome", row.reportOutcome, "Written", row);
                        Check(!string.IsNullOrWhiteSpace(row.summarySha256), "ReportCompleteness", "FLOW_HANDOFF_CASE_SUMMARY_UNVERIFIED", "summarySha256", row.summarySha256, "nonempty", row);
                    }
            }
            result.terminalChecksSatisfied = result.issueCount == 0;
            result.blocksSuccessor = !result.executionSafetySatisfied || !result.checkpointIntegritySatisfied;
            result.code = result.terminalChecksSatisfied ? "" : suiteFailed
                ? "FLOW_HANDOFF_PREDECESSOR_NOT_VERIFIED_TERMINAL" : "FLOW_HANDOFF_CASE_NOT_VERIFIED_TERMINAL";
            result.issues = issues.ToArray(); result.issuesTruncated = result.issueCount > issues.Count;
            result.detail = Describe(result);
            return result;
        }

        internal static string Describe(FlowHandoffDiagnostic result) =>
            result.terminalChecksSatisfied ? "Terminal snapshot checks satisfied; physical handoff verification is still required."
                : result.code + " predecessorSuiteRunId=" + result.predecessorSuiteRunId
                    + " predecessorOperationId=" + result.predecessorOperationId + " commitId=" + result.predecessorCommitId
                    + " revision=" + result.predecessorRevision.ToString(CultureInfo.InvariantCulture) + " issues=" + result.issueCount.ToString(CultureInfo.InvariantCulture)
                    + ": " + string.Join("; ", result.issues.Select(item => item.category + "/" + item.code + " " + item.field
                        + "=" + item.actual + " expected=" + item.expected + (item.caseRunId == "" ? "" : " caseId=" + item.caseId + " caseRunId=" + item.caseRunId)))
                    + (result.issuesTruncated ? "; additional issues omitted" : "");
    }
}
