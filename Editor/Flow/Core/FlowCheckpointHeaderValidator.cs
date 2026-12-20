using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow.Core
{
    // Structural checks only. Existing owners retain all admission, receipts and restore decisions.
    internal static class FlowCheckpointHeaderValidator
    {
        internal static FlowCheckpointHeaderBinding Bind(FlowSuiteCheckpointV2 envelope, FlowPlan plan,
            IList<string> unsupportedReasons)
        {
            Require(envelope != null && plan != null && unsupportedReasons != null,
                "FLOW_CHECKPOINT_HEADER_INVALID", "$", "Envelope, decoded plan and unsupported collector are required.");
            var suite = envelope.suite;
            Require((envelope.storageFormatVersion == 2 || envelope.storageFormatVersion == 3) && suite != null && suite.version == 2,
                "FLOW_CHECKPOINT_VERSION", "suite", "The parent storage and run versions must be 2.");
            Require(envelope.revision > 0 && Present(envelope.commitId)
                && Same(envelope.commitId, suite.storageCommitId), "FLOW_CHECKPOINT_COMMIT", "commitId",
                "The parent revision and original storage commit must be present and match.");
            Require(suite.plan == null && suite.acceptanceSnapshot == null && suite.acceptanceSnapshotContractVersion == 0,
                "FLOW_CHECKPOINT_LEGACY_PLAN", "suite.plan", "Only the envelope may own the accepted v2 artifact.");
            Require(suite.budgetPolicyVersion == (plan.Suite.FixtureGroups.Count == 0 ? FlowStepSuiteLimits.BudgetPolicyVersion : plan.Suite.FixtureGroups[0].DefinitionContractVersion == FlowFixtureGroup.RuntimeContractVersion ? FlowFixtureGroup.RuntimeBudgetPolicyVersion : FlowFixtureGroup.BudgetPolicyVersion),
                "FLOW_CHECKPOINT_BUDGET_POLICY", "suite.budgetPolicyVersion", "The original current budget policy is required.");
            Require(Present(suite.suiteRunId) && Present(suite.operationId) && Present(suite.serviceLifecycleId)
                && Present(suite.editorIdentity), "FLOW_CHECKPOINT_IDENTITY", "suite",
                "Original Suite, operation, service lifetime and Editor identities are required.");
            Require(envelope.acceptedPlan != null && Same(envelope.acceptedPlan.sha256, plan.PlanHash)
                && Same(suite.planHash, plan.PlanHash), "FLOW_CHECKPOINT_PLAN_HASH", "suite.planHash",
                "The Suite and sole accepted artifact must reference the decoded plan.");
            Require(plan.TotalBudgetMs > 0 && suite.startedAtUtcMs > 0
                && suite.deadlineUtcMs == Add(suite.startedAtUtcMs, plan.TotalBudgetMs, "suite.deadlineUtcMs"),
                "FLOW_CHECKPOINT_DEADLINE", "suite.deadlineUtcMs", "The Suite retains its original accepted absolute deadline.");
            Require(suite.finishedAtUtcMs == 0 || suite.finishedAtUtcMs >= suite.startedAtUtcMs,
                "FLOW_CHECKPOINT_TIME", "suite.finishedAtUtcMs", "A retained finish cannot precede the original Suite start.");
            Require(suite.reportDeadlineUtcMs >= 0 && (suite.reportDeadlineUtcMs == 0
                || suite.reportDeadlineUtcMs <= suite.deadlineUtcMs), "FLOW_CHECKPOINT_DEADLINE", "suite.reportDeadlineUtcMs",
                "A retained report deadline cannot exceed the original Suite deadline.");
            if (suite.reportDeadlineUtcMs > 0)
                Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_SUITE_REPORT_ORIGIN_UNSUPPORTED");

            Require(plan.Suite != null && plan.Suite.Selection != null && suite.caseRuns != null
                && suite.caseRuns.Length == plan.Suite.Selection.Count && suite.caseRuns.Length > 0,
                "FLOW_CHECKPOINT_SELECTION", "suite.caseRuns", "Every accepted selection needs its original ordered Case receipt.");
            Require(suite.cursor >= 0 && suite.cursor <= suite.caseRuns.Length,
                "FLOW_CHECKPOINT_CURSOR", "suite.cursor", "The Suite cursor must remain within its receipt list.");
            var runIds = new HashSet<string>(StringComparer.Ordinal);
            var activations = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < suite.caseRuns.Length; i++)
            {
                var row = suite.caseRuns[i];
                var selection = plan.Suite.Selection[i];
                string path = "suite.caseRuns[" + i + "]";
                Require(row != null && selection != null && Same(row.rowId, selection.SelectionId)
                    && Same(row.caseId, selection.CaseId), "FLOW_CHECKPOINT_SELECTION", path,
                    "Receipt order, row ID and Case ID must match the accepted selection exactly.");
                Require(Present(row.runId) && runIds.Add(row.runId) && Present(row.caseInstanceId)
                    && activations.Add(row.caseInstanceId), "FLOW_CHECKPOINT_IDENTITY", path,
                    "Child run and Case activation identities must be retained and unique.");
                Require(!row.startCommitted || row.startIntent, "FLOW_CHECKPOINT_START_RECEIPT", path,
                    "A committed Case start requires its original start intent.");
                Require(row.startedAtUtcMs >= 0 && row.finishedAtUtcMs >= 0 && row.deadlineUtcMs >= 0,
                    "FLOW_CHECKPOINT_TIME", path, "Receipt timestamps cannot be negative.");
                if (row.startCommitted)
                {
                    Require(i <= suite.cursor && row.startedAtUtcMs >= suite.startedAtUtcMs
                        && row.deadlineUtcMs > row.startedAtUtcMs
                        && row.deadlineUtcMs == CaseDeadline(envelope, plan, i, row.startedAtUtcMs, selection, path),
                        "FLOW_CHECKPOINT_DEADLINE", path, "A committed Case retains its original dispatch-inclusive selection deadline.");
                }
                if (row.status == "Failed" && !row.startCommitted)
                {
                    Require(plan.Suite.SkipIntermediateFinally && i < suite.cursor && !row.startIntent && !row.startCommitted
                        && row.originalStatus == "NotRun" && row.businessOutcome == "NotRun" && !row.expectedFailureMatched
                        && row.startedAtUtcMs == 0 && row.deadlineUtcMs == 0 && row.finishedAtUtcMs >= suite.startedAtUtcMs
                        && Present(row.errorCode) && Present(row.detail) && row.executionBlocker == ""
                        && row.cleanupOutcome == "NotRequired" && row.evidenceOutcome == "NotRequired" && row.reportOutcome == "NotRequired"
                        && string.IsNullOrEmpty(row.reportDirectory) && string.IsNullOrEmpty(row.summarySha256)
                        && row.artifacts != null && row.artifacts.Length == 0,
                        "FLOW_CHECKPOINT_START_RECEIPT", path, "A refused Case has a reason and no execution or resource claims.");
                    continue;
                }
                Require(row.finishedAtUtcMs == 0 || (row.startedAtUtcMs > 0 && row.finishedAtUtcMs >= row.startedAtUtcMs),
                    "FLOW_CHECKPOINT_TIME", path + ".finishedAtUtcMs", "A completed receipt cannot precede its retained start.");
            }
            // The two identity domains may not collide, even across different accepted rows.
            foreach (string id in runIds)
                Require(!activations.Contains(id) && !Same(id, suite.suiteRunId),
                    "FLOW_CHECKPOINT_IDENTITY", "suite.caseRuns", "Run, Suite and Case activation identities cannot alias.");
            Require(!activations.Contains(suite.suiteRunId), "FLOW_CHECKPOINT_IDENTITY", "suite.caseRuns",
                "The Suite identity cannot alias a Case activation.");

            FlowFixtureCheckpointValidator.Validate(envelope, plan, unsupportedReasons);
            // These gates apply to the parent as well as the active-child branch.
            Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_SESSION_NATIVE_RECEIPTS_UNSUPPORTED");
            if (plan.Suite.Selection.Count > 1)
                Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_MULTICASE_LEGACY_HOST_UNSUPPORTED");
            if (envelope.activeChild == null)
            {
                FlowCheckpointParentPhaseValidator.Validate(envelope, unsupportedReasons);
                return null;
            }
            var child = envelope.activeChild;
            var header = child.header;
            Require(child.storageFormatVersion == envelope.storageFormatVersion && header != null && header.version == 2,
                "FLOW_CHECKPOINT_VERSION", "activeChild", "The child storage and run versions must be 2.");
            Require(Same(child.commitId, envelope.commitId) && child.parentRevision == envelope.revision
                && Same(child.parentSuiteRunId, suite.suiteRunId), "FLOW_CHECKPOINT_COMMIT", "activeChild",
                "The child must belong to this exact parent checkpoint; control revision is independent.");
            Require(header.plan == null, "FLOW_CHECKPOINT_LEGACY_PLAN", "activeChild.header.plan",
                "A child cannot own another accepted definition or a v1 plan projection.");
            Require(Same(child.planHash, plan.PlanHash) && Same(header.planHash, plan.PlanHash),
                "FLOW_CHECKPOINT_PLAN_HASH", "activeChild.planHash", "The child references the parent accepted plan hash.");
            Require(Present(header.runId) && Same(header.operationId, suite.operationId)
                && Same(header.serviceLifecycleId, suite.serviceLifecycleId) && Same(header.editorIdentity, suite.editorIdentity),
                "FLOW_CHECKPOINT_IDENTITY", "activeChild.header", "Parent and child retain the same operation, lifetime and Editor identity.");
            int activeIndex = -1;
            for (int i = 0; i < suite.caseRuns.Length; i++)
                if (Same(suite.caseRuns[i].runId, header.runId)) activeIndex = i;
            Require(activeIndex >= 0 && activeIndex <= suite.cursor, "FLOW_CHECKPOINT_IDENTITY", "activeChild.header.runId",
                "The active child's original receipt must exist at or before the Suite cursor.");
            var active = suite.caseRuns[activeIndex];
            var selected = plan.Suite.Selection[activeIndex];
            Require(active.startIntent && active.startCommitted && (activeIndex == suite.cursor || header.terminal),
                "FLOW_CHECKPOINT_START_RECEIPT", "activeChild", "An archived child must be terminal and retain its committed start.");
            Require(header.startedAtUtcMs >= suite.startedAtUtcMs && header.startedAtUtcMs == active.startedAtUtcMs
                && header.caseDeadlineUtcMs > header.startedAtUtcMs && header.caseDeadlineUtcMs == active.deadlineUtcMs
                && header.caseDeadlineUtcMs == CaseDeadline(envelope, plan, activeIndex, header.startedAtUtcMs, selected, "activeChild.header"),
                "FLOW_CHECKPOINT_DEADLINE", "activeChild.header.caseDeadlineUtcMs",
                "The original child start and dispatch-inclusive Case deadline must match the receipt.");
            Require(header.finishedAtUtcMs == 0 || header.finishedAtUtcMs >= header.startedAtUtcMs,
                "FLOW_CHECKPOINT_TIME", "activeChild.header.finishedAtUtcMs", "A child finish cannot precede its start.");
            Require(header.steps != null && header.cursor >= 0 && header.cursor <= header.steps.Count,
                "FLOW_CHECKPOINT_CURSOR", "activeChild.header.cursor", "The record cursor must remain within the sole action list.");
            Require(header.finalizationDeadlineUtcMs >= 0 && (header.finalizationDeadlineUtcMs == 0
                || header.finalizationDeadlineUtcMs <= header.caseDeadlineUtcMs),
                "FLOW_CHECKPOINT_DEADLINE", "activeChild.header.finalizationDeadlineUtcMs",
                "The existing finalization deadline cannot exceed the original Case cap.");
            if (header.finalizationDeadlineUtcMs > 0)
                Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_FINALIZATION_ORIGIN_UNSUPPORTED");

            ValidateFinallyHeader(child, envelope.phaseProtocolVersion, unsupportedReasons, plan.ReportTimeoutMs > 0 ? plan.ReportTimeoutMs : 5000);
            foreach (var record in header.steps)
            {
                Require(record != null, "FLOW_CHECKPOINT_RECORD", "activeChild.header.steps", "Null action records are invalid.");
                if (record.stage == "Completed" && record.finishedAtUtcMs == 0)
                    Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_ZERO_FINISH_HISTORY_UNSUPPORTED");
                if ((record.stage == "Cleaning" || record.stage == "ResourceCleaning") && record.cleanupStartedAtUtcMs == 0)
                    Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_CLEANUP_ORIGIN_UNSUPPORTED");
            }
            // Structural ranges are checked; the v2 owner has not yet locked consumption and fence integration.
            Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_STAGE_CURSOR_UNSUPPORTED");
            if (!suite.childInitializationCompleted)
                Unsupported(unsupportedReasons, "FLOW_CHECKPOINT_INITIALIZATION_RECEIPT_UNSUPPORTED");
            FlowCase definition = null;
            foreach (var item in plan.Cases)
                if (Same(item.CaseId, selected.CaseId)) definition = item;
            Require(definition != null, "FLOW_CHECKPOINT_SELECTION", "activeChild", "The selected Case definition must exist.");
            long shutdownWindow = FlowCaseTiming.ShutdownWindowMs(definition, selected);
            Require(header.finallyDeadlineUtcMs == 0 || definition.FinallyTimeoutMs > 0
                && header.finallyDeadlineUtcMs >= header.startedAtUtcMs + shutdownWindow
                && header.finallyDeadlineUtcMs <= FlowCaseTiming.NormalDeadline(header, definition, selected) + shutdownWindow,
                "FLOW_CHECKPOINT_FINALLY_BUDGET", "activeChild.header.finallyDeadlineUtcMs", "Shutdown keeps the original single Case reserve.");
            if (envelope.phaseProtocolVersion == 1 || envelope.phaseProtocolVersion == FlowFixtureGroup.RuntimeParentProtocolVersion) ValidateSafetyHeader(child, definition, plan.ReportTimeoutMs > 0 ? plan.ReportTimeoutMs : 5000);
            return new FlowCheckpointHeaderBinding(selected, definition);
        }

        internal static void ValidateActionTimes(FlowStepRun header, FlowStepRecord record, FlowAction action, string path)
        {
            Require(header != null && record != null && action != null, "FLOW_CHECKPOINT_TIME", path,
                "The original header, sole action record and accepted action are required.");
            Require(record.stage == "Pending" || record.stage == "Executing" || record.stage == "Cleaning"
                || record.stage == "ResourceCleaning" || record.stage == "Completed", "FLOW_CHECKPOINT_RECORD_STAGE", path + ".stage",
                "The action record stage is unknown.");
            Require(Enum.IsDefined(typeof(FlowStepStatus), record.outcome), "FLOW_CHECKPOINT_RECORD", path + ".outcome",
                "The retained action outcome is unknown.");
            CheckTime(record.admissionStartedAtUtcMs, header.startedAtUtcMs, path + ".admissionStartedAtUtcMs");
            CheckTime(record.startedAtUtcMs, header.startedAtUtcMs, path + ".startedAtUtcMs");
            CheckTime(record.cleanupStartedAtUtcMs, header.startedAtUtcMs, path + ".cleanupStartedAtUtcMs");
            CheckTime(record.finishedAtUtcMs, header.startedAtUtcMs, path + ".finishedAtUtcMs");
            CheckTime(record.executionLogCleanupFinishedAtUtcMs, header.startedAtUtcMs, path + ".executionLogCleanupFinishedAtUtcMs");
            Require(record.admissionStartedAtUtcMs == 0 || record.startedAtUtcMs == 0
                || record.startedAtUtcMs >= record.admissionStartedAtUtcMs, "FLOW_CHECKPOINT_TIME", path,
                "Execution cannot precede its original admission wait.");
            Require(record.cleanupStartedAtUtcMs == 0 || record.startedAtUtcMs == 0
                || record.cleanupStartedAtUtcMs >= record.startedAtUtcMs, "FLOW_CHECKPOINT_TIME", path,
                "A retained cleanup start cannot precede execution.");
            Require(record.cleanupStartedAtUtcMs == 0 || record.admissionStartedAtUtcMs == 0
                || record.cleanupStartedAtUtcMs >= record.admissionStartedAtUtcMs, "FLOW_CHECKPOINT_TIME", path,
                "Cleanup cannot precede the original admission wait, including failure before Execute.");
            Require(record.finishedAtUtcMs == 0 || (record.finishedAtUtcMs >= record.admissionStartedAtUtcMs
                && record.finishedAtUtcMs >= record.startedAtUtcMs && record.finishedAtUtcMs >= record.cleanupStartedAtUtcMs),
                "FLOW_CHECKPOINT_TIME", path, "A retained completion cannot precede its own recorded starts.");
            // TraceCleanupFinished is allowed after finishedAt in FreezeFinallyFailure. It is logging, not a second completion.
            Require(record.executionLogCleanupFinishedAtUtcMs == 0 || record.cleanupStartedAtUtcMs == 0
                || record.executionLogCleanupFinishedAtUtcMs >= record.cleanupStartedAtUtcMs,
                "FLOW_CHECKPOINT_TIME", path, "A retained cleanup log cannot precede its retained cleanup start.");
            if (record.stage == "Pending")
                Require(record.startedAtUtcMs == 0 && record.cleanupStartedAtUtcMs == 0 && record.finishedAtUtcMs == 0,
                    "FLOW_CHECKPOINT_RECORD_STAGE", path, "A pending record cannot already carry execution, cleanup or completion timestamps.");
            if (record.stage == "Executing")
                Require(record.startedAtUtcMs > 0 && record.finishedAtUtcMs == 0
                    && (record.cleanupStartedAtUtcMs == 0 || header.recoveryRequired),
                    "FLOW_CHECKPOINT_RECORD_STAGE", path,
                    "Execution retains its start; only failed restoration may have started resource cleanup before its stage update.");
            // Missing cleanup origin may be a preserved failed-restore fact. Bind marks it unsupported instead of inventing one.
            if (record.stage == "Cleaning" || record.stage == "ResourceCleaning")
                Require(record.finishedAtUtcMs == 0, "FLOW_CHECKPOINT_RECORD_STAGE", path,
                    "An unfinished cleanup record cannot already carry completion time.");
            Require(action.TimeoutMs > 0 && action.CleanupTimeoutMs > 0,
                "FLOW_CHECKPOINT_DEADLINE", path, "Accepted action budgets must remain positive.");
            long executionOrigin = record.admissionStartedAtUtcMs > 0 ? record.admissionStartedAtUtcMs : record.startedAtUtcMs;
            if (executionOrigin > 0) Capped(executionOrigin, action.TimeoutMs, header.caseDeadlineUtcMs, path + ".executionDeadline");
            if (record.cleanupStartedAtUtcMs > 0)
                Capped(record.cleanupStartedAtUtcMs, action.CleanupTimeoutMs, header.caseDeadlineUtcMs, path + ".cleanupDeadline");
            // Completion may be observed after expiry. Do not pretend timestamp comparison is callback-dispatch evidence.
            if (header.finallyFailureAtUtcMs > 0 && header.cursor >= 0 && header.cursor < header.steps.Count
                && ReferenceEquals(header.steps[header.cursor], record))
            {
                long expected = Capped(record.cleanupStartedAtUtcMs, action.CleanupTimeoutMs,
                    FlowCaseTiming.ShutdownDeadline(header), path + ".finallyCleanupDeadline");
                Require(header.finallyCleanupDeadlineUtcMs == expected,
                    "FLOW_CHECKPOINT_FINALLY_BUDGET", path, "Finally failure must retain this action's sole original cleanup budget.");
            }
        }

        private static void ValidateFinallyHeader(FlowRunCheckpointV2 child, int protocol, IList<string> unsupported, long reportMs)
        {
            var header = child.header;
            Require(header.finallyFailureAtUtcMs >= 0 && header.finallyCleanupDeadlineUtcMs >= 0,
                "FLOW_CHECKPOINT_FINALLY_BUDGET", "activeChild.header", "Finally markers cannot be negative.");
            if (header.finallyFailureAtUtcMs == 0)
            {
                Require(header.finallyCleanupDeadlineUtcMs == 0, "FLOW_CHECKPOINT_FINALLY_BUDGET", "activeChild.header",
                    "A Finally cleanup deadline requires its original failure marker.");
                return;
            }
            Require(header.terminal && header.finallyFailureAtUtcMs >= header.startedAtUtcMs
                && header.finishedAtUtcMs == header.finallyFailureAtUtcMs && header.finallyCleanupDeadlineUtcMs > 0
                && header.finallyCleanupDeadlineUtcMs <= header.caseDeadlineUtcMs
                && header.finalizationDeadlineUtcMs == (protocol == 1 || protocol == FlowFixtureGroup.RuntimeParentProtocolVersion
                    ? Capped(Math.Max(header.finallyFailureAtUtcMs, header.finallyCleanupDeadlineUtcMs), reportMs,
                        header.caseDeadlineUtcMs, "activeChild.header.finalizationDeadlineUtcMs") : 0)
                && header.cursor < header.steps.Count, "FLOW_CHECKPOINT_FINALLY_BUDGET", "activeChild.header",
                "A hard Finally failure retains its original cleanup deadline; protocol one permits only its exact separate frozen report IO cap.");
            var trigger = header.steps[header.cursor];
            Require(trigger != null && trigger.stage == "Completed" && trigger.finishedAtUtcMs == header.finallyFailureAtUtcMs
                && (trigger.outcome == FlowStepStatus.Failed || trigger.outcome == FlowStepStatus.TimedOut),
                "FLOW_CHECKPOINT_FINALLY_BUDGET", "activeChild.header.steps", "The original hard-failure record must remain completed at the freeze boundary.");
            bool found = false;
            if (child.occurrences != null)
                foreach (var occurrence in child.occurrences)
                    if (occurrence != null && occurrence.recordIndex == header.cursor)
                    {
                        Require(Same(occurrence.phase, "Finally"), "FLOW_CHECKPOINT_FINALLY_BUDGET", "activeChild.occurrences",
                            "The hard-failure source must belong to Finally.");
                        found = true;
                    }
            Require(found, "FLOW_CHECKPOINT_FINALLY_BUDGET", "activeChild.occurrences", "The Finally failure source occurrence must exist.");
            if (trigger.cleanupStartedAtUtcMs == 0)
                Unsupported(unsupported, "FLOW_CHECKPOINT_FINALLY_CLEANUP_ORIGIN_UNSUPPORTED");
            Unsupported(unsupported, "FLOW_CHECKPOINT_FINALLY_FENCE_UNSUPPORTED");
        }

        private static void ValidateSafetyHeader(FlowRunCheckpointV2 child, FlowCase definition, long reportMs)
        {
            var header = child.header;
            Require(header.compilationStartedAtUtcMs >= 0 && header.immediateStopRequestedAtUtcMs >= 0,
                "FLOW_CHECKPOINT_SAFETY_BUDGET", "activeChild.header", "Safety markers cannot be negative.");
            if (header.compilationStartedAtUtcMs == 0 && header.immediateStopRequestedAtUtcMs == 0) return;
            long marker = Math.Max(header.compilationStartedAtUtcMs, header.immediateStopRequestedAtUtcMs);
            Require((header.compilationStartedAtUtcMs == 0 || header.immediateStopRequestedAtUtcMs == 0)
                && header.finallyFailureAtUtcMs == 0 && marker >= header.startedAtUtcMs
                && header.terminal && header.finishedAtUtcMs == marker,
                "FLOW_CHECKPOINT_SAFETY_BUDGET", "activeChild.header", "Safety keeps one original freeze marker and cannot replace a hard Finally failure.");
            long cleanupCap = Capped(marker, 10000, header.caseDeadlineUtcMs, "activeChild.header.safetyCleanupCap");
            if (header.cursor < header.steps.Count && header.steps[header.cursor].cleanupStartedAtUtcMs > 0)
            {
                FlowOccurrenceCheckpoint current = null;
                if (child.occurrences != null)
                    foreach (var occurrence in child.occurrences)
                        if (occurrence != null && occurrence.recordIndex == header.cursor) current = occurrence;
                var action = current == null ? null : FindAction(definition.Normal, current.nodeId) ?? FindAction(definition.Finally, current.nodeId);
                Require(action != null, "FLOW_CHECKPOINT_SAFETY_BUDGET", "activeChild.occurrences", "Safety cleanup must retain the current original Action budget.");
                cleanupCap = Math.Min(cleanupCap, Capped(header.steps[header.cursor].cleanupStartedAtUtcMs,
                    action.CleanupTimeoutMs, header.caseDeadlineUtcMs, "activeChild.header.safetyCleanupCap"));
            }
            long reportCap = Capped(Math.Max(marker, cleanupCap), reportMs, header.caseDeadlineUtcMs, "activeChild.header.finalizationDeadlineUtcMs");
            Require(header.finalizationDeadlineUtcMs > 0 && header.finalizationDeadlineUtcMs <= reportCap,
                "FLOW_CHECKPOINT_SAFETY_BUDGET", "activeChild.header.finalizationDeadlineUtcMs",
                "Safety report IO cannot exceed its original cleanup cap plus its frozen report budget; a previously shorter accepted report budget remains shorter.");
        }

        private static FlowAction FindAction(FlowNode node, string id)
        {
            if (node == null) return null;
            if (node.NodeId == id) return node as FlowAction;
            if (node is FlowSequence sequence)
                foreach (var child in sequence.Children)
                {
                    var found = FindAction(child, id);
                    if (found != null) return found;
                }
            if (node is FlowIf branch) return FindAction(branch.Then, id) ?? FindAction(branch.Else, id);
            if (node is FlowBoundedLoop loop) return FindAction(loop.Probe, id) ?? FindAction(loop.Body, id);
            return null;
        }

        private static long CaseDeadline(FlowSuiteCheckpointV2 envelope, FlowPlan plan, int ordinal, long started, FlowCaseSelection selection, string path)
        {
            Require(selection.WorstCaseMs > 0, "FLOW_CHECKPOINT_DEADLINE", path, "The accepted selection budget must be positive.");
            long reportCap;
            try { reportCap = envelope.phaseProtocolVersion == FlowFixtureGroup.RuntimeParentProtocolVersion
                ? FlowFixtureRuntimeTransitions.CaseDeadlineCap(envelope, plan, ordinal)
                : checked(envelope.suite.deadlineUtcMs - plan.SuiteReportTimeoutMs); }
            catch (OverflowException failure) { throw new FlowCheckpointValidationException("FLOW_CHECKPOINT_DEADLINE_OVERFLOW", path, "The original report reserve overflowed.", failure); }
            // Selection.WorstCaseMs already includes CaseDispatchMs. Never substitute the Case AST budget.
            return Math.Min(reportCap, Add(started, selection.WorstCaseMs, path));
        }
        private static long Capped(long started, long budget, long cap, string path) => Math.Min(cap, Add(started, budget, path));
        private static long Add(long started, long budget, string path)
        {
            try { return checked(started + budget); }
            catch (OverflowException failure) { throw new FlowCheckpointValidationException("FLOW_CHECKPOINT_DEADLINE_OVERFLOW", path, "The original absolute deadline overflowed.", failure); }
        }
        private static void CheckTime(long value, long minimum, string path) =>
            Require(value == 0 || value >= minimum, "FLOW_CHECKPOINT_TIME", path, "A retained timestamp cannot be negative or precede the child start.");
        private static void Unsupported(IList<string> values, string code) { if (!values.Contains(code)) values.Add(code); }
        private static bool Present(string value) => !string.IsNullOrWhiteSpace(value);
        private static bool Same(string left, string right) => FlowCheckpointChecks.Same(left, right);
        private static void Require(bool condition, string code, string path, string message) =>
            FlowCheckpointChecks.Require(condition, code, path, message);
    }
}
