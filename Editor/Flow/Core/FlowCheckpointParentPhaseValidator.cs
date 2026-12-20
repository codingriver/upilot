using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow.Core
{
    // Call-local checks of existing owner fields only. No history, owner receipt or execution authority.
    internal static class FlowCheckpointParentPhaseValidator
    {
        internal static void Validate(FlowSuiteCheckpointV2 envelope, IList<string> unsupportedReasons)
        {
            Require(envelope != null && envelope.suite != null && envelope.activeChild == null && unsupportedReasons != null,
                "FLOW_CHECKPOINT_PARENT_PHASE", "$", "A detached parent without a child and an unsupported collector are required.");
            var suite = envelope.suite;
            var rows = suite.caseRuns;
            Require(rows != null && rows.Length > 0 && suite.cursor >= 0 && suite.cursor <= rows.Length,
                "FLOW_CHECKPOINT_PARENT_PHASE", "suite.cursor", "Common parent receipt checks must precede the phase checks.");
            bool between = suite.stage == "BetweenCases", starting = suite.stage == "StartingCase";
            bool archived = suite.stage == "CaseArchived", finalizing = suite.stage == "Finalizing", completed = suite.stage == "Completed";
            bool currentExists = suite.cursor < rows.Length;
            Require(!currentExists || rows[suite.cursor] != null, "FLOW_CHECKPOINT_PARENT_RECEIPT", "suite.caseRuns",
                "The current receipt cannot be null.");
            if (suite.stage == "ExecutingCase" || suite.stage == "VerifyingCase"
                || (currentExists && rows[suite.cursor].startCommitted))
            {
                Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_NO_ACTIVE_CHILD_UNSUPPORTED");
                Require(false, "FLOW_CHECKPOINT_NO_ACTIVE_CHILD_UNSUPPORTED", "activeChild",
                    "An executing/verifying phase or current committed Case requires its original child checkpoint.");
            }
            Require(between || starting || archived || finalizing || completed,
                "FLOW_CHECKPOINT_PARENT_PHASE", "suite.stage", "The retained parent phase is unknown.");

            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                string path = "suite.caseRuns[" + i + "]";
                Require(row != null, "FLOW_CHECKPOINT_PARENT_RECEIPT", path, "A receipt row cannot be null.");
                if (i < suite.cursor)
                {
                    if (row.status == "Failed" && !row.startCommitted) continue; // Validated by the common header checks.
                    Require(row.startIntent && row.startCommitted && TerminalStatus(row.status) && TerminalStatus(row.originalStatus)
                        && row.startedAtUtcMs > 0 && row.finishedAtUtcMs >= row.startedAtUtcMs,
                        "FLOW_CHECKPOINT_PARENT_RECEIPT", path, "An archived prefix retains its intent, committed start and terminal summary.");
                    if (row.expectedFailureMatched)
                    {
                        Require((row.originalStatus == "Failed" || row.originalStatus == "TimedOut") && Passed(row.status),
                            "FLOW_CHECKPOINT_PARENT_RECEIPT", path, "An expected-failure projection retains its original failed status.");
                        Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_EXPECTED_FAILURE_POLICY_UNSUPPORTED");
                    }
                    else if (row.status != row.originalStatus)
                    {
                        Require(Passed(row.originalStatus) && row.status == "Failed"
                            && row.errorCode == "SUITE_EXPECTED_FAILURE_NOT_OBSERVED",
                            "FLOW_CHECKPOINT_PARENT_RECEIPT", path, "Only the owner's missing-expected-failure projection may downgrade an original pass.");
                        Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_EXPECTED_FAILURE_POLICY_UNSUPPORTED");
                    }
                    continue;
                }

                Require(!row.startCommitted && (i == suite.cursor || !row.startIntent),
                    "FLOW_CHECKPOINT_PARENT_RECEIPT", path, "An unarchived suffix cannot contain another committed or future-intent Case.");
                Require(row.status == "NotRun" && row.originalStatus == "NotRun"
                    && row.startedAtUtcMs == 0 && row.finishedAtUtcMs == 0 && row.deadlineUtcMs == 0
                    && !row.expectedFailureMatched && Empty(row.reportDirectory) && Empty(row.summarySha256)
                    && row.artifacts != null && row.artifacts.Length == 0 && Unknown(row.businessOutcome)
                    && Unknown(row.cleanupOutcome) && Unknown(row.evidenceOutcome) && Unknown(row.reportOutcome),
                    "FLOW_CHECKPOINT_PARENT_RECEIPT", path, "An uncommitted Case retains non-execution and cannot claim resource/report/evidence work.");
                // Stop reasons on unexecuted rows are real retained annotations, not execution evidence.
                if (row.startIntent)
                {
                    Require(starting || (between && suite.cancelRequested) || finalizing || completed,
                        "FLOW_CHECKPOINT_PARENT_PHASE", path + ".startIntent", "The current uncommitted intent contradicts its retained phase.");
                    Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_CASE_START_INTENT_UNVERIFIED");
                }
            }
            if (suite.cursor > 0) Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_PRIOR_CASE_HISTORY_UNVERIFIED");

            if (between || starting || archived)
                Require(!suite.terminal && suite.status == "Running" && suite.finishedAtUtcMs == 0 && suite.reportDeadlineUtcMs == 0,
                    "FLOW_CHECKPOINT_PARENT_STATUS", "suite", "A Case boundary remains running without a Suite finish or report deadline.");
            else
            {
                Require(suite.terminal == completed && TerminalStatus(suite.status) && suite.finishedAtUtcMs > 0
                    && suite.finishedAtUtcMs >= suite.startedAtUtcMs,
                    "FLOW_CHECKPOINT_PARENT_STATUS", "suite", "Finalizing/Completed must retain their original terminal outcome and finish boundary.");
                if (finalizing)
                    Require(suite.reportDeadlineUtcMs > 0, "FLOW_CHECKPOINT_PARENT_STATUS", "suite.reportDeadlineUtcMs",
                        "Finalizing retains its already accepted report deadline; no origin is manufactured.");
            }
            if (starting)
                Require(currentExists && rows[suite.cursor].startIntent,
                    "FLOW_CHECKPOINT_PARENT_PHASE", "suite.cursor", "StartingCase must retain its current uncommitted intent.");
            if (archived)
                Require(suite.cursor > 0, "FLOW_CHECKPOINT_PARENT_PHASE", "suite.cursor", "CaseArchived requires an existing terminal prefix.");
            if (starting || suite.cursor == 0)
                Require(!suite.childInitializationCompleted, "FLOW_CHECKPOINT_PARENT_INITIALIZATION", "suite.childInitializationCompleted",
                    "An initial parent or new intent cannot claim a completed child initialization.");

            bool pending = !Empty(suite.pendingCompletionStatus);
            Require(!pending ? Empty(suite.pendingCompletionCode) && Empty(suite.pendingCompletionDetail)
                : TerminalStatus(suite.pendingCompletionStatus) && !between && !starting,
                "FLOW_CHECKPOINT_PARENT_PENDING", "suite.pendingCompletionStatus", "The retained pending completion tuple contradicts its phase or status.");
            if (suite.status == "Canceled")
                Require(suite.cancelRequested, "FLOW_CHECKPOINT_PARENT_STATUS", "suite.cancelRequested",
                    "A canceled Suite retains its accepted cancellation flag.");
            if (Passed(suite.status))
            {
                Require(suite.cursor == rows.Length && !suite.cancelRequested && Empty(suite.pendingCompletionStatus)
                    && Empty(suite.pendingCompletionCode) && Empty(suite.pendingCompletionDetail),
                    "FLOW_CHECKPOINT_PARENT_STATUS", "suite.status", "A successful Suite requires every selected Case to have been archived.");
                bool warnings = false;
                foreach (var row in rows)
                {
                    Require(Passed(row.status), "FLOW_CHECKPOINT_PARENT_STATUS", "suite.caseRuns",
                        "A successful Suite cannot contain an unpassed Case summary.");
                    warnings |= row.status == "SucceededWithWarnings";
                }
                Require(suite.status == (warnings ? "SucceededWithWarnings" : "Succeeded"),
                    "FLOW_CHECKPOINT_PARENT_STATUS", "suite.status", "The successful summary must preserve retained Case warnings.");
                if (completed)
                    Require(suite.reportOutcome == "Written" && suite.reportDeadlineUtcMs > 0,
                        "FLOW_CHECKPOINT_PARENT_STATUS", "suite.reportOutcome", "Completed success retains its report claim and original report deadline.");
            }
        }

        private static bool TerminalStatus(string value) => Passed(value) || value == "Failed" || value == "Canceled"
            || value == "TimedOut" || value == "Aborted";
        private static bool Passed(string value) => value == "Succeeded" || value == "SucceededWithWarnings";
        private static bool Empty(string value) => string.IsNullOrEmpty(value);
        private static bool Unknown(string value) => Empty(value) || value == "Unknown";
        private static void Unsupported(IList<string> values, string code) { if (!values.Contains(code)) values.Add(code); }
        private static void Require(bool condition, string code, string path, string message) =>
            FlowCheckpointChecks.Require(condition, code, path, message);
    }
}
