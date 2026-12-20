using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        // One cursor for the current batch or standalone Suite. Workers capture it before dispatch;
        // an expired worker can never mutate the successor's cache.
        private FlowReportStream _v2Reports = new();
        private bool V2QueueOwnedReleases(long deadline)
        {
            var owned = V2Child.resourceReceipts.FirstOrDefault(item => (item.state == "Observed" || item.state == "Unknown")
                && (V2MethodTimingNeedsRelease(item) || !item.verified && (item.kind == "Capture" || item.kind == "Snapshot" || item.kind == "Gizmos"))
                && item.operation != "Release"
                && (item.operation != "Verify" || item.kind == "Snapshot" && item.state == "Unknown")
                && V2HasOwnedResourceFacts(item));
            if (owned == null) return false;
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            V2SetResourceIntent(candidate.activeChild.resourceReceipts.Single(item => item.resourceId == owned.resourceId), "Release", deadline, allowOwnedUnknown: true);
            QueueV2Parent(candidate, "FrameworkReleaseIntent", deadline, evidenceOnly: true);
            return true;
        }
        private void V2TickFinallyFrozen()
        {
            // No Step method, planning or business phase is reachable from this branch.
            long deadline = V2Child.header.finallyCleanupDeadlineUtcMs;
            if (_clock() < deadline)
            {
                if (V2QueueOwnedReleases(deadline)) return;
                if (V2TickResources()) return;
            }
            V2TickCaseFinalization(boundedFailure: true);
        }
        private void V2TickCaseFinalization(bool boundedFailure = false, bool safetyFailure = false)
        {
            var header = V2Child.header;
            long deadline = header.finalizationDeadlineUtcMs;
            bool sharedCleanup = _v2Plan.ReportTimeoutMs > 0 && !boundedFailure && !safetyFailure;
            if (sharedCleanup && header.cleanupPending && _clock() >= FlowCaseTiming.ShutdownDeadline(header))
            { V2FreezeSafety("FLOW_FINALLY_TIMEOUT"); return; }
            if (deadline == 0) throw new InvalidDataException("FLOW_V2_FINALIZATION_ORIGIN_MISSING");
            if (_clock() >= deadline)
            {
                // No renewed IO budget and no new resource action after expiry. Preserve the
                // accepted failure plus an explicit unverified persistence/cleanup observation.
                V2TerminateTask("Case", "FLOW_CASE_FINALIZATION_TIMEOUT", "用例原收尾预算已耗尽，未验证的证据和资源保持原事实。");
                return;
            }
            if (header.stage == "Completed" && header.terminal) { V2ArchiveCase(); return; }
            long resourceDeadline = boundedFailure ? header.finallyCleanupDeadlineUtcMs : safetyFailure ? _v2SafetyDeadline : sharedCleanup ? header.cleanupPending ? FlowCaseTiming.ShutdownDeadline(header) : 0 : deadline;
            if (_clock() < resourceDeadline)
            {
                if (V2QueueOwnedReleases(resourceDeadline)) return;
                if (V2TickResources()) return;
            }
            else if (boundedFailure || safetyFailure)
            {
                var expired = V2Child.resourceReceipts.Where(item => item.state == "IntentCommitted"
                    || item.state == "Observed" && !item.verified && (item.operation == "Release" || item.operation == "Verify" || item.operation == "Observe"))
                    .Select(item => item.resourceId).ToArray();
                if (expired.Length > 0)
                {
                    var observation = FlowExecutionDraft.Create(_acceptedV2);
                    foreach (var resource in observation.activeChild.resourceReceipts.Where(item => expired.Contains(item.resourceId)))
                    { resource.state = "Unknown"; resource.verified = false; }
                    QueueV2Parent(observation, "CleanupBudgetExpiredObservation", deadline, evidenceOnly: true);
                    return;
                }
            }
            if (V2Child.resourceReceipts.Any(item => item.state == "IntentCommitted" || item.state == "Observed" && !item.verified
                && (item.operation == "Release" || item.operation == "Verify"))) return;
            if (sharedCleanup && header.cleanupPending)
            {
                var reporting = FlowExecutionDraft.Create(_acceptedV2);
                reporting.activeChild.header.cleanupPending = false;
                reporting.activeChild.header.finalizationDeadlineUtcMs = Math.Min(deadline, checked(_clock() + V2ReportIoMs));
                QueueV2Parent(reporting, "ReportBudget", reporting.activeChild.header.finalizationDeadlineUtcMs, evidenceOnly: true);
                return;
            }
            if (string.IsNullOrEmpty(header.reportCommitJson))
            {
                var candidate = FlowExecutionDraft.Create(_acceptedV2);
                var run = candidate.activeChild.header;
                run.unresolvedResources = candidate.activeChild.resourceReceipts.Where(item => !item.verified || V2MethodTimingNeedsRelease(item) || item.kind == "Workspace" && !V2FactBool(item.ownedFactsJson, "released")).Select(item => item.resourceId).ToArray();
                run.cleanupOutcome = run.unresolvedResources.Length > 0 || run.steps.Any(item => item.cleanupState != "Verified" && item.cleanupState != "NotRequired")
                    ? "Unverified" : "Verified";
                run.evidenceOutcome = boundedFailure || safetyFailure ? "Unverified" : candidate.activeChild.resourceReceipts.Length == 0 ? "NotRequired"
                    : run.unresolvedResources.Length == 0 && candidate.activeChild.resourceReceipts.All(item => string.IsNullOrEmpty(item.errorCode)
                        // Release verifies technical cleanup, never the failed Snapshot evidence.
                        && (item.kind != "Snapshot" || item.operation != "Release")) ? "Verified" : "Unverified";
                IReadOnlyList<FlowConsoleRecord> records = null;
                FlowReportArtifact textRange = null;
                FlowLogInterval[] projection = null;
                FlowLogRule[] rules = null;
                FlowLogEvidence evidence = null;
                if (!boundedFailure && !safetyFailure && !string.IsNullOrEmpty(run.captureSessionId))
                {
                    try
                    {
                        if (run.captureEndSequence < run.captureStartSequence) throw new InvalidDataException("FLOW_V2_CAPTURE_RANGE_UNCONFIRMED");
                        textRange = run.registeredArtifacts.SingleOrDefault(a => a.kind == FlowUnityLogFormat.Kind);
                        if (textRange != null)
                        {
                            if (!run.captureStopVerified || textRange.recordId != run.captureSessionId || textRange.runId != run.runId)
                                throw new InvalidDataException("FLOW_CAPTURE_RANGE_IDENTITY");
                            evidence = new FlowLogEvidence { expectedSessionId = run.captureSessionId, actualSessionId = textRange.recordId };
                        }
                        else
                        {
                            _collector ??= _host is IFlowTimedEvidenceHost timed
                                ? timed.CreateConsoleCollector(run.captureSessionId, run.captureStartSequence, run.captureEndSequence, RuntimeTimeouts.consoleReadMs)
                                : _host.CreateConsoleCollector(run.captureSessionId, run.captureStartSequence, run.captureEndSequence);
                            long collectStarted = _v2Performance.Timestamp();
                            try { _collector.Poll(); }
                            finally { V2PerformanceSample("span", "consoleCollect", collectStarted); }
                            if (!_collector.Complete) { _v2PerformanceReasonOverride = "consoleCollection"; return; }
                            records = _collector.Records;
                            evidence = _collector.Evidence;
                        }
                        // One evaluation across this Case activation. Repeated node occurrences share
                        // the same rule budget; only a detached interval projection changes labels.
                        projection = run.intervals.Select(interval => {
                            var item = CopyGraph(interval);
                            var occurrence = candidate.activeChild.occurrences.Single(value => value.occurrenceId == interval.caseId);
                            item.caseId = occurrence.nodeId; return item;
                        }).ToArray();
                        var definition = _v2Plan.Cases.Single(item => item.CaseId == candidate.activeChild.control.caseId);
                        if (run.error?.code == "FLOW_CAPTURE_MANUALLY_PREEMPTED" || run.secondaryErrors.Any(e => e.code == "FLOW_CAPTURE_MANUALLY_PREEMPTED"))
                        { evidence.pagesComplete = false; evidence.detail = "FLOW_CAPTURE_MANUALLY_PREEMPTED: only the sealed prefix is available"; }
                        rules = FlowCompiledPlanReader.ReadCaseLogPolicy(definition).ToArray();
                    }
                    catch (Exception error)
                    {
                        V2ReportFailure("Flow", "用例证据汇总失败：scope=Case caseRunId=" + run.runId,
                            error, run.runId, true);
                        V2TerminateTask("Case", "FLOW_CASE_EVIDENCE_FAILED", "用例证据汇总失败；原异常和堆栈已记录。", "Failed");
                        return;
                    }
                }
                run.finishedAtUtcMs = run.finishedAtUtcMs > 0 ? run.finishedAtUtcMs : _clock();
                run.cleanupPending = false;
                // Snapshot main-thread facts once. The original storage transaction owns all
                // policy CPU work, evidence files and deadline checks; no second worker owner.
                var reportActions = candidate.activeChild.occurrences.Select(item => item.nodeId).Distinct()
                    .ToDictionary(id => id, id => (FlowAction)V2FindNode(id));
                var reportCodec = _host.ReportCodec;
                var performance = _v2Performance;
                bool legacyConsolePolicy = _v2Plan.LegacyConsolePolicy;
                var reportStream = _v2Reports;
                string diagnosticSource = _host.DiagnosticObservationSource, evidenceRoot = _host.ProjectRoot;
                QueueV2Parent(candidate, "ReportIntent", deadline, evidenceOnly: true, workerTransform: (parent, guard) => {
                    var reportRun = parent.activeChild.header;
                    var bookmarks = FlowCaseCaptureBookmarks.From(parent.activeChild, textRange);
                    if (records != null || textRange != null)
                    {
                        long policyStarted = performance.Timestamp();
                        var document = new FlowConsolePolicyDocument {
                            runId = reportRun.runId, sessionId = reportRun.captureSessionId,
                            fromSequenceInclusive = reportRun.captureStartSequence, toSequenceExclusive = reportRun.captureEndSequence };
                        try
                        {
                            if (textRange != null)
                            {
                                // Use original writer headers for diagnostic-only policy, or verified bytes for strict policy. Keep merged decisions, never a copy of every stack.
                                parent.activeChild.consolePolicyJson = FlowConsolePolicyStorage.EncodeStream(document, reportRun.registeredArtifacts, guard,
                                    emit => FlowLogPolicy.EvaluateStream(null, projection, rules, evidence, diagnosticSource, guard,
                                        accept => {
                                            if (bookmarks != null) bookmarks.VisitPolicy(textRange, evidenceRoot, rules, legacyConsolePolicy, projection, accept, guard);
                                            else FlowCaptureEvidenceReader.VisitRange(textRange, evidenceRoot, document.fromSequenceInclusive, document.toSequenceExclusive, accept, guard);
                                        }, emit, legacyConsolePolicy));
                            }
                            else
                            {
                                document.policy = FlowLogPolicy.EvaluateStream(records, projection, rules, evidence, diagnosticSource, guard, null, null, legacyConsolePolicy);
                                parent.activeChild.consolePolicyJson = parent.storageFormatVersion >= 3
                                    ? FlowConsolePolicyStorage.EncodeGuarded(document, reportRun.registeredArtifacts, guard) : reportCodec.EncodeConsolePolicy(document);
                            }
                        }
                        finally { performance.Add("span", "consolePolicy", reportRun.runId, null, performance.Timestamp() - policyStarted, bookmarks?.PolicyReadBytes ?? 0); }
                        var policy = document.policy;
                        reportRun.logSummary = new FlowReportLogSummary {
                            sessionId = reportRun.captureSessionId, fromSequenceInclusive = reportRun.captureStartSequence,
                            toSequenceExclusive = reportRun.captureEndSequence, policyValid = policy.policyValid, passed = policy.passed,
                            evidenceComplete = policy.evidenceComplete, totalCount = policy.totalCount, allowedCount = policy.allowedCount,
                            blockedCount = policy.blockedCount, ignoredCount = policy.ignoredCount, lostRecordCount = evidence.lostRecordCount,
                            ruleSummaries = policy.ruleSummaries.ToArray(), diagnostics = policy.diagnostics.ToArray() };
                        if (!policy.passed)
                        {
                            if (legacyConsolePolicy || !policy.evidenceComplete || !policy.policyValid) reportRun.evidenceOutcome = "Unverified";
                            reportRun.error ??= new FlowStepError { code = policy.evidenceComplete ? "STEP_CONSOLE_POLICY_FAILED" : "STEP_EVIDENCE_INCOMPLETE",
                                message = "The frozen Case console policy did not pass." };
                        }
                    }
                    guard();
                    reportRun.status = V2CaseStatus(reportRun);
                    using (performance.Measure("reportSerialize", reportRun.runId))
                    {
                        string body = reportCodec.EncodeSummary(V2ReportSummary(parent, reportActions, bookmarks,
                            performance.Snapshot("case.reportFrozen", runId: reportRun.runId)), false);
                        reportRun.reportCommitJson = FlowRunOutput.Slim(parent) ? FlowRunOutput.CaseBody(body, performance.Enabled) : body;
                    }
                    using (performance.Measure("reportEvidenceFreeze", reportRun.runId))
                        FlowCheckpointEvidenceStore.Freeze(parent, evidenceRoot, guard);
                    if (bookmarks != null) reportStream.RememberVerifiedCapture(textRange);
                    return parent;
                });
                return;
            }
            bool slimCase = FlowRunOutput.Slim(_acceptedV2);
            if (!slimCase)
            {
                var frozenSummary = _host.ReportCodec.DecodeSummary(header.reportCommitJson);
                if (frozenSummary == null || frozenSummary.runId != header.runId || frozenSummary.operationId != header.operationId
                    || frozenSummary.finishedAtUtcMs != header.finishedAtUtcMs || frozenSummary.outcome != header.status)
                    throw new InvalidDataException("FLOW_V2_REPORT_INTENT_INVALID");
            }
            var reportCandidate = FlowExecutionDraft.Create(_acceptedV2);
            var codec = _host.ReportCodec; string projectRoot = _host.ProjectRoot;
            bool singleReport = V2RunOptions?.GenerateSingleReport == true;
            string screenshotRoot = string.IsNullOrWhiteSpace(V2RunOptions?.ScreenshotPath) ? null : V2PolicyOutputRoot(projectRoot, V2RunOptions.ScreenshotPath);
            var reportPerformance = _v2Performance; var reports = _v2Reports;
            string reportJson = header.reportCommitJson;
            string consolePolicyJson = V2Child.consolePolicyJson;
            if (header.logSummary != null && string.IsNullOrEmpty(consolePolicyJson))
                throw new InvalidDataException("FLOW_V2_CONSOLE_POLICY_EVIDENCE_MISSING");
            QueueV2Parent(reportCandidate, "ReportCommit", deadline, evidenceOnly: true, workerTransform: (parent, guard) => {
                var run = parent.activeChild.header;
                var summary = slimCase ? null : codec.DecodeSummary(reportJson);
                if (slimCase)
                {
                    // Validate the frozen bytes once on the original worker. The sparse report does not need rehydration to be published.
                    var body = FlowEvidenceJson.Parse(reportJson);
                    if (FlowEvidenceJson.String(body, "runId") != run.runId || FlowEvidenceJson.String(body, "operationId") != run.operationId
                        || FlowEvidenceJson.Integer(body, "finishedAtUtcMs") != run.finishedAtUtcMs || FlowEvidenceJson.String(body, "outcome") != run.status)
                        throw new InvalidDataException("FLOW_V2_REPORT_INTENT_INVALID");
                }
                FlowReportArtifact Write(string path, string kind, string content, string root, string commit, Action verify)
                {
                    using (reportPerformance.Measure("reportWrite/" + kind, run.runId))
                        return FlowV2ReportFiles.Write(path, kind, content, root, commit, verify);
                }
                var artifacts = new List<FlowReportArtifact>();
                artifacts.AddRange(FlowCheckpointEvidenceStore.PlanArtifacts(parent, projectRoot, guard));
                long verifyStarted = reportPerformance.Timestamp();
                try
                {
                    foreach (var a in run.registeredArtifacts.Where(reports.MissingReceipt))
                        if (FlowCaseCaptureBookmarks.From(parent.activeChild, a) != null) reports.RememberVerifiedCapture(a);
                    FlowV2ReportFiles.VerifyAll(run.registeredArtifacts, guard, reports.CheckPublishedCapture,
                        (a, read, ticks) => reportPerformance.Add("span", "captureReportRead", run.runId, null, ticks, read));
                    artifacts.AddRange(run.registeredArtifacts);
                }
                finally { reportPerformance.Add("span", "artifactVerify", run.runId, null, reportPerformance.Timestamp() - verifyStarted); }
                var screenshots = FlowV2PolicyReportFiles.ExportScreenshots(run, screenshotRoot,
                    parent.suite.suiteRunId, projectRoot, parent.commitId, guard);
                artifacts.AddRange(screenshots);
                string directory = run.reportDirectory;
                if (parent.storageFormatVersion >= 5)
                {
                    // A record hash covers only its frozen range, never a still-growing Suite file.
                    artifacts.Add(reports.Append(parent, "executionCheckpoint", "executionReference", run.runId,
                        FlowExecutionJournal.Pointer(parent, parent.revision), projectRoot, guard));
                    if (run.logSummary != null) artifacts.Add(reports.Append(parent, "consolePolicy", "consolePolicy",
                        run.runId, consolePolicyJson, projectRoot, guard));
                    artifacts.Add(reports.Append(parent, "summary", "caseResult", run.runId,
                        slimCase ? reportJson : codec.EncodeSummary(summary, false), projectRoot, guard));
                    run.artifacts = artifacts.ToArray(); run.reportOutcome = "Written"; run.terminal = true;
                    run.stage = "Completed"; run.cleanupPending = false;
                    guard(); return parent;
                }
                if (singleReport) {
                    var tables = new TimingTables(run.runId);
                    string body = FlowV2PolicyReportFiles.SingleCase(summary,screenshots) + string.Concat(artifacts.Where(a=>TimingEvidence.Supported(a.kind))
                        .Select(a=>TimingEvidence.RenderFile(tables,projectRoot,a.path,a.bytes,a.sha256,a.kind,run.runId,guard)));
                    if(tables.DetailCsv!=null) artifacts.Add(Write(Path.Combine(directory,tables.DetailFile),"roundTimings",tables.DetailCsv,projectRoot,parent.commitId,guard));
                    artifacts.Add(Write(Path.Combine(directory, UPilotOutputPaths.Files.SingleReport), "caseMarkdown",body,projectRoot,parent.commitId,guard));
                }
                // A derived export preserves every accepted control/phase/resource receipt and
                // binding/output hash. Restoration never reads this report as active authority.
                artifacts.Add(Write(Path.Combine(directory, UPilotOutputPaths.Files.ExecutionCheckpoint), "executionCheckpoint",
                    new FlowV2PersistenceCodec().SerializeSuiteCheckpoint(parent, false), projectRoot, parent.commitId, guard));
                if (singleReport) artifacts.Add(Write(Path.Combine(directory, FlowReportWriter.TextReportFileName), "report",
                    FlowReportExport.Text(summary) + V2FixtureReportText(parent), projectRoot, parent.commitId, guard));
                if (singleReport) artifacts.Add(Write(Path.Combine(directory, FlowReportWriter.TimingFileName), "timing", FlowReportExport.Timing(summary), projectRoot, parent.commitId, guard));
                artifacts.Add(Write(Path.Combine(directory, "performance.csv"), "performanceTiming",
                    FlowReportExport.PerformanceTiming(summary.performance), projectRoot, parent.commitId, guard));
                if (parent.storageFormatVersion == 3)
                {
                    if (run.logSummary != null) artifacts.Add(FlowCheckpointEvidenceStore.ToArtifact(parent.activeChild.consolePolicyRef, "consolePolicy", projectRoot));
                    artifacts.Add(FlowCheckpointEvidenceStore.ToArtifact(parent.activeChild.reportSummaryRef, "summary", projectRoot));
                }
                else
                {
                    if (run.logSummary != null)
                        artifacts.Add(Write(Path.Combine(directory, FlowReportWriter.ConsolePolicyFileName), "consolePolicy",
                            consolePolicyJson, projectRoot, parent.commitId, guard));
                    artifacts.Add(Write(Path.Combine(directory, UPilotOutputPaths.Files.Summary), "summary", codec.EncodeSummary(summary, true), projectRoot, parent.commitId, guard));
                }
                run.artifacts = artifacts.ToArray(); run.reportOutcome = "Written"; run.terminal = true;
                run.stage = "Completed"; run.cleanupPending = false;
                guard(); return parent;
            });
        }

        private static string V2CaseStatus(FlowStepRun run) => run.error?.code == "FLOW_LOOP_TIMEOUT" || run.error?.code == "FLOW_CASE_TIMEOUT" || V2FinallyTotalExpired(run) || run.steps.Any(item => item.outcome == FlowStepStatus.TimedOut) ? "TimedOut"
            : run.compilationStartedAtUtcMs > 0 || run.immediateStopRequestedAtUtcMs > 0 || run.recoveryRequired ? "Aborted"
            : run.error != null && !string.IsNullOrEmpty(run.error.code) ? run.error.code == "STEP_CANCELED" ? "Canceled" : "Failed"
            : run.steps.Any(item => item.outcome == FlowStepStatus.Failed) ? "Failed"
            : run.steps.Any(item => item.outcome == FlowStepStatus.Canceled) ? "Canceled"
            : run.steps.Any(item => item.outcome == FlowStepStatus.SucceededWithWarnings || item.outcome == FlowStepStatus.Skipped) ? "SucceededWithWarnings" : "Succeeded";
        private FlowReportSummary V2ReportSummary(FlowSuiteCheckpointV2 parent, IReadOnlyDictionary<string, FlowAction> actions, FlowCaseCaptureBookmarks bookmarks, FlowPerformanceSnapshot performance)
        {
            var run = parent.activeChild.header;
            bool slim = FlowRunOutput.Slim(parent);
            string businessFinally = run.finallyFailureAtUtcMs > 0 || V2FinallyTotalExpired(run) || V2ControlFinallyFault(parent.activeChild) ? "SkippedByFinallyFailure"
                        : run.compilationStartedAtUtcMs > 0 ? "SkippedByCompilation"
                        : run.immediateStopRequestedAtUtcMs > 0 ? "SkippedByImmediateStop" : _v2Plan.Suite.SkipsFinally(parent.activeChild.control.selectionId) ? "SkippedBySuitePolicy" : "Completed";
            return new FlowReportSummary { exportVersion = 1, runId = run.runId, operationId = run.operationId,
                performance = performance, captureRange = bookmarks?.CaseRange,
                captureVerificationMode = bookmarks?.VerificationMode, captureFullReadbackBytes = bookmarks?.FullReadbackBytes ?? 0,
                captureVerificationReason = bookmarks?.VerificationReason, captureRecoveryReadBytes = bookmarks?.RecoveryReadBytes ?? 0,
                captureSealHashReadBytes = bookmarks?.SealHashReadBytes ?? 0, capturePolicyReadBytes = bookmarks?.PolicyReadBytes ?? 0,
                evaluatedPredicateNodeIds = FlowControlSnapshot.EvaluatedPredicates(parent.activeChild).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
                prepare = parent.activeChild.prepareSelections.Select(item => {
                    var sequence = (FlowSequence)V2FindNode(item.nodeId);
                    int entry = sequence.PrepareEntry(item.selected);
                    var candidates = sequence.Children.Select((node, index) => new { node, index })
                        .Where(row => row.node is FlowAction action && action.Prepare != "").ToArray();
                    return new FlowReportPrepare { sequenceId = item.nodeId,
                        matchedNodeId = item.selected == 0 ? "" : sequence.Children[item.selected - 1].NodeId,
                        entryNodeId = entry == sequence.Children.Count ? "$end" : sequence.Children[entry].NodeId,
                        matched = candidates.Where(row => row.index == item.selected - 1).Select(row => row.node.NodeId).ToArray(),
                        notMatched = candidates.Where(row => item.selected == 0 || row.index >= item.selected).Select(row => row.node.NodeId).ToArray(),
                        notChecked = candidates.Where(row => row.index < item.selected - 1).Select(row => row.node.NodeId).ToArray(),
                        skipped = sequence.Children.Take(entry).OfType<FlowAction>().Where(action => action.Prepare == "true").Select(action => action.NodeId).ToArray() };
                }).ToArray(),
                startedAtUtcMs = run.startedAtUtcMs, finishedAtUtcMs = run.finishedAtUtcMs, outcome = run.status,
                failureSignature = run.error?.code, detail = run.error?.message,
                businessOutcome = run.status, cleanupOutcome = run.cleanupOutcome, evidenceOutcome = run.evidenceOutcome, reportOutcome = "Written",
                logSummary = run.logSummary, cases = run.steps.Select((record, index) => {
                    var occurrence = parent.activeChild.occurrences.Single(item => item.recordIndex == index);
                    var action = actions[occurrence.nodeId];
                    return new FlowReportCase { id = record.instanceId, nodeId = action.NodeId, stepId = action.StepId, phaseId = occurrence.phase,
                        optionalScreenshotsJson = record.optionalScreenshotsJson,
                        subtitle = action.Subtitle, captureRange = bookmarks?.Occurrence(record.instanceId),
                        stage = record.stage, startedAtUtcMs = record.startedAtUtcMs, cleanupStartedAtUtcMs = record.cleanupStartedAtUtcMs,
                        finishedAtUtcMs = record.finishedAtUtcMs, outcome = record.outcome.ToString(), errorCode = record.error?.code,
                        detail = record.error?.message ?? (action.StepId == "upilot.enter_edit_mode"
                            ? V2Fact(record.checkpointJson, "exitCompilationDiagnostic") : null),
                        cleanupState = record.cleanupState, arguments = slim ? null : V2Arguments(action), checkpointJson = record.checkpointJson,
                        errorDiagnostic = record.error?.diagnostic, boundInputsJson = record.boundInputsJson,
                        boundInputSourcesJson = record.boundInputSourcesJson, boundInputsSha256 = record.boundInputsSha256,
                        boundInputSourcesSha256 = record.boundInputSourcesSha256, outputsJson = record.outputsJson,
                        outputsSha256 = record.outputsSha256, outputsCommitted = record.outputsCommitted };
                }).ToArray(), cleanup = new FlowReportCleanupSummary {
                    frameworkReleaseOutcome = run.unresolvedResources.Length == 0 ? "Verified" : "Unverified",
                    stepCleanupOutcome = run.cleanupOutcome,
                    businessFinallyOutcome = businessFinally,
                    unresolvedResources = run.unresolvedResources },
                phases = new[] {
                    new FlowReportPhase { id = "businessFinally", outcome = businessFinally },
                    new FlowReportPhase { id = "frameworkRelease", outcome = run.unresolvedResources.Length == 0 ? "Verified" : "Unverified" }
                }.Concat(parent.phaseProtocolVersion == 3 ? parent.fixtureGroups
                    .Where(group => group.runtime.activationId != "" && group.state != "Completed")
                    .Select(group => new FlowReportPhase { id = "parentFixture/" + group.groupId,
                        outcome = group.state == "Ready" ? "RetainedForSuite" : "Unverified",
                        detail = "Parent-owned activation=" + group.runtime.activationId + "; cleanup=" + group.runtime.cleanupOutcome
                            + "; unverified=" + string.Join(",", group.runtime.unverifiedResourceIds) })
                    : Enumerable.Empty<FlowReportPhase>()).ToArray(),
                artifacts = run.registeredArtifacts.Select(item => new FlowReportArtifactReference { kind = item.kind,
                    instanceId = item.instanceId, path = item.projectRelativePath, bytes = item.bytes, sha256 = item.sha256,
                    diagnostic = item.referenceVersion == 2 && item.bytes > 0 ? FormattableString.Invariant($"unity.log:{item.firstLine}-{item.lastLine}") : null }).ToArray() };
        }

        private void V2ArchiveCase()
        {
            var child = V2Child; var run = child.header;
            long archiveDeadline = run.finalizationDeadlineUtcMs > 0 ? run.finalizationDeadlineUtcMs : run.caseDeadlineUtcMs;
            if (_clock() >= archiveDeadline)
            { V2TerminateTask("Case", "FLOW_CASE_FINALIZATION_TIMEOUT", "用例原归档预算已耗尽。"); return; }
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            var row = candidate.suite.caseRuns[candidate.suite.cursor];
            if (row.runId != run.runId) throw new InvalidDataException("FLOW_V2_CASE_ARCHIVE_IDENTITY");
            row.originalStatus = row.status = run.status; row.businessOutcome = run.status;
            row.finishedAtUtcMs = run.finishedAtUtcMs; row.errorCode = run.error?.code ?? ""; row.detail = run.error?.message ?? "";
            row.reportDirectory = run.reportDirectory; row.cleanupOutcome = run.cleanupOutcome;
            row.evidenceOutcome = run.evidenceOutcome; row.reportOutcome = run.reportOutcome;
            row.executionBlocker = V2ChildExecutionBlocker(child);
            row.artifacts = run.artifacts.Select(artifact => {
                var declared = CopyGraph(artifact);
                declared.instanceId = row.caseInstanceId + "/" + (artifact.instanceId ?? "");
                return declared;
            }).ToArray();
            row.summarySha256 = run.artifacts.FirstOrDefault(item => item.kind == "summary")?.sha256 ?? "";
            bool verified = (run.cleanupOutcome == "Verified" || run.cleanupOutcome == "NotRequired")
                && (run.evidenceOutcome == "Verified" || run.evidenceOutcome == "NotRequired") && run.reportOutcome == "Written";
            bool business = run.status == "Failed" && run.secondaryErrors.Count == 0
                && run.steps.Any(item => item.reportedBusinessFailure && item.outcome == FlowStepStatus.Failed && item.error?.code == row.errorCode);
            var definition = _v2Plan.Cases.Single(item => item.CaseId == child.control.caseId);
            var expected = definition.ExpectedErrorCodes;
            bool safety = run.finallyFailureAtUtcMs > 0 || V2ControlFinallyFault(child) || run.compilationStartedAtUtcMs > 0 || run.immediateStopRequestedAtUtcMs > 0;
            // Keep the complete original error inventory in the report, including secondary
            // errors. Matching affects acceptance only, never callbacks or raw cleanup facts.
            row.faults = CaseFaults(candidate.suite, row, child, _v2Plan);
            bool finallyTimeout = _v2SafetyStop && _v2SafetyCode == "FLOW_FINALLY_TIMEOUT";
            if (finallyTimeout && !row.faults.Any(item => item.code == _v2SafetyCode))
                row.faults = row.faults.Concat(new[] { ResponsibilityFault(candidate.suite, row, "Case", _v2SafetyCode,
                    V2SafetyReason(_v2SafetyCode), "Finally") }).ToArray();
            bool resourcesVerified = run.unresolvedResources.Length == 0 && string.IsNullOrEmpty(row.executionBlocker)
                && child.resourceReceipts.All(item => item.verified && string.IsNullOrEmpty(item.errorCode)
                    && (item.kind != "Workspace" || V2FactBool(item.ownedFactsJson, "released")));
            if ((run.status == "Failed" || run.status == "TimedOut") && expected.Contains(row.errorCode)
                && row.faults.Length > 0 && row.faults.All(item => !item.blocksExecutor && expected.Contains(item.code))
                && run.secondaryErrors.All(item => !string.IsNullOrEmpty(item?.code))
                && run.steps.Where(item => item.outcome == FlowStepStatus.Failed || item.outcome == FlowStepStatus.TimedOut)
                    .All(item => !string.IsNullOrEmpty(item.error?.code))
                && (!_v2SafetyStop || finallyTimeout && expected.Contains(_v2SafetyCode))
                && !run.cancelRequested && !_v2CancelRequested && (!candidate.suite.cancelRequested || finallyTimeout)
                && run.compilationStartedAtUtcMs == 0 && (run.immediateStopRequestedAtUtcMs == 0 || finallyTimeout)
                && resourcesVerified && run.reportOutcome == "Written"
                && (HandoffVerified(run.evidenceOutcome) || run.finallyFailureAtUtcMs > 0 || finallyTimeout || V2ControlFinallyFault(child)))
            { row.expectedFailureMatched = true; row.status = "Succeeded"; }
            else if (expected.Count > 0 && SuitePassed(run.status))
            {
                row.status = "Failed"; row.errorCode = "SUITE_EXPECTED_FAILURE_NOT_OBSERVED";
                row.detail = "预期结果未出现：预期=" + definition.ExpectedResult + "，实际=" + run.status + "，预期错误码=" + string.Join(",", expected);
            }
            else if (expected.Count > 0 && !row.expectedFailureMatched)
                row.detail = "预期未满足：预期=" + definition.ExpectedResult + "，实际=" + run.status
                    + "，预期错误码=" + string.Join(",", expected) + "，实际错误码=" + row.errorCode
                    + "；清理=" + run.cleanupOutcome + "，证据=" + run.evidenceOutcome + "，报告=" + run.reportOutcome + "。 " + row.detail;
            if (row.errorCode == "SUITE_EXPECTED_FAILURE_NOT_OBSERVED") row.faults = CaseFaults(candidate.suite, row, child, _v2Plan);
            candidate.suite.cursor++; candidate.suite.stage = "CaseArchived";
            bool policyContinue = _v2Plan.ExecutionPolicy != null && _v2Plan.Suite.ContinueOnCaseFailure
                && (row.status == "Failed" || row.status == "TimedOut") && run.secondaryErrors.Count == 0
                && run.steps.Any(item => (item.outcome == FlowStepStatus.Failed || item.outcome == FlowStepStatus.TimedOut)
                    && (item.cleanupState == "Verified" || item.cleanupState == "NotRequired"))
                && !run.steps.Any(item => item.error?.code == "STEP_CLEANUP_TIMEOUT");
            // Missing required logs still fails THIS Case. An explicit refusal before ownership is
            // not an unsafe handoff to the next independent Case (respect the source/stop policy).
            bool isolatedCaptureRefusal = row.errorCode == "FLOW_CAPTURE_OCCUPIED" && run.status == "Failed"
                && !safety && !run.cancelRequested && !candidate.suite.cancelRequested && run.secondaryErrors.Count == 0
                && HandoffVerified(run.cleanupOutcome) && run.reportOutcome == "Written" && run.unresolvedResources.Length == 0
                && string.IsNullOrEmpty(row.executionBlocker) && string.IsNullOrEmpty(run.captureSessionId)
                && child.resourceReceipts.Any(r => r.kind == "Capture" && r.operation == "Acquire" && r.state == "Observed"
                    && r.terminal && r.verified && r.errorCode == row.errorCode && !V2HasOwnedResourceFacts(r))
                && child.resourceReceipts.All(r => r.verified && (string.IsNullOrEmpty(r.errorCode) || r.kind == "Capture" && r.errorCode == row.errorCode));
            bool continueAfterItemError = _v2Plan.Suite.SkipsFinally(row.rowId) && _v2Plan.Suite.ContinueOnCaseFailure
                && resourcesVerified && verified && (row.status == "Failed" || row.status == "TimedOut");
            if (!row.expectedFailureMatched && ((!verified && !isolatedCaptureRefusal) || safety || !continueAfterItemError && row.errorCode == "SUITE_EXPECTED_FAILURE_NOT_OBSERVED"
                || !SuitePassed(row.status) && !(_v2Plan.Suite.ContinueOnCaseFailure && row.status == "Failed" && (business || isolatedCaptureRefusal) || policyContinue || continueAfterItemError)))
            {
                candidate.suite.pendingCompletionStatus = row.status == "TimedOut" || row.status == "Canceled" || row.status == "Aborted"
                    ? row.status : "Failed";
                candidate.suite.pendingCompletionCode = !verified && !isolatedCaptureRefusal ? "SUITE_CASE_FINALIZATION_FAILED" : row.errorCode;
                candidate.suite.pendingCompletionDetail = row.detail;
            }
            if (string.IsNullOrEmpty(candidate.suite.pendingCompletionStatus)) V2StopAtSourceBoundary(candidate);
            var archived = FlowExecutionDraft.Create(_acceptedV2);
            candidate.activeChild = null;
            string archivePath = Path.Combine(_suiteStoragePath + ".history", candidate.suite.suiteRunId, run.runId + ".json");
            string projectRoot = _host.ProjectRoot;
            QueueV2Parent(candidate, "CaseArchive", archiveDeadline,
                adopted: () => {
                    try {
                        _collector?.Dispose();
                        if (row.expectedFailureMatched) V2ReportInfo("用例通过（符合预期）：caseId=" + row.caseId
                            + " 预期错误码=" + string.Join(",", expected) + " 实际=" + row.originalStatus + " 错误码=" + row.errorCode
                            + " runId=" + row.runId, row.runId);
                        else if (row.errorCode == "SUITE_EXPECTED_FAILURE_NOT_OBSERVED" && SuitePassed(row.originalStatus))
                            V2ReportFailure("Flow", row.errorCode + " caseId=" + row.caseId + " runId=" + row.runId + " " + row.detail,
                                null, row.runId, true, code: row.errorCode);
                    }
                    catch (Exception error) { _host.ReportDiagnosticFailure(error); }
                    finally { _collector = null; _evidence = null; _v2Step = null; _v2StepOccurrence = null; }
                }, evidenceOnly: true, workerTransform: (parent, guard) => {
                // Evidence remains a task result. The archive preserves actual isolation facts.
                string bytes = new FlowV2PersistenceCodec().SerializeSuiteCheckpoint(archived, false);
                FlowV2ReportFiles.Write(archivePath, "caseArchive", bytes, projectRoot, archived.commitId, guard);
                return parent;
            });
        }
        private void V2BeginSuiteFinalization(FlowSuiteCheckpointV2 candidate = null)
        {
            candidate ??= FlowExecutionDraft.Create(_acceptedV2); var suite = candidate.suite;
            if (_clock() >= suite.deadlineUtcMs)
            { V2TerminateTask("Suite", "SUITE_TIMEOUT", "Suite 原总预算已耗尽。"); return; }
            V2CompleteUnacquiredFixtureGroups(candidate);
            suite.stage = "Finalizing"; suite.finishedAtUtcMs = _clock();
            suite.reportDeadlineUtcMs = Math.Min(suite.deadlineUtcMs, checked(_clock() + _v2Plan.SuiteReportTimeoutMs));
            suite.status = !string.IsNullOrEmpty(suite.pendingCompletionStatus) ? suite.pendingCompletionStatus
                : suite.cancelRequested ? "Canceled" : suite.cursor < suite.caseRuns.Length ? "TimedOut"
                : suite.caseRuns.Any(item => !SuitePassed(item.status)) ? "Failed"
                : suite.caseRuns.Any(item => item.status == "SucceededWithWarnings") ? "SucceededWithWarnings" : "Succeeded";
            suite.errorCode = suite.pendingCompletionCode; suite.detail = suite.pendingCompletionDetail;
            if (suite.status == "TimedOut" && string.IsNullOrEmpty(suite.errorCode)) suite.errorCode = "SUITE_TIMEOUT";
            suite.businessOutcome = suite.status;
            suite.cleanupOutcome = suite.errorCode != "FLOW_ORIGINAL_INVOCATION_RELEASE_UNVERIFIED"
                && V2FixturesCleanupVerified(candidate) && suite.caseRuns.Take(suite.cursor).All(item => item.expectedFailureMatched || HandoffVerified(item.cleanupOutcome)) ? "Verified" : "Unverified";
            suite.evidenceOutcome = V2FixturesCleanupVerified(candidate) && suite.caseRuns.Take(suite.cursor).All(item => item.expectedFailureMatched || HandoffVerified(item.evidenceOutcome)) ? "Verified" : "Unverified";
            if (!V2FixturesCleanupVerified(candidate))
            {
                suite.status = suite.businessOutcome = "Failed";
                if (string.IsNullOrEmpty(suite.errorCode)) suite.errorCode = "FLOW_FIXTURE_CLEANUP_UNVERIFIED";
                suite.detail = (suite.detail ?? "") + " Parent fixture disposition is unverified; no implicit Host/UiSession release was attempted.";
            }
            QueueV2Parent(candidate, "SuiteFinalizationIntent", suite.reportDeadlineUtcMs, evidenceOnly: true);
        }
        private void V2TickSuiteFinalization()
        {
            if (_clock() >= _acceptedV2.suite.reportDeadlineUtcMs)
            { V2TerminateTask("Suite", "FLOW_SUITE_REPORT_TIMEOUT", "Suite 原报告预算已耗尽。"); return; }
            var candidate = FlowExecutionDraft.Create(_acceptedV2);
            candidate.suite.stage = "Completed"; candidate.suite.terminal = true; candidate.suite.reportOutcome = "Written";
            var projectRoot = _host.ProjectRoot; var name = _v2Plan.Name; string directory = candidate.suite.reportDirectory;
            bool singleReport = V2RunOptions?.GenerateSingleReport == true;
            string acceptedSettings = _acceptedV2.acceptedPlan.executionSettingsJson;
            bool writeJUnit = acceptedSettings == null || FlowEvidenceJson.Property(FlowEvidenceJson.Parse(acceptedSettings), "flowOmitJUnit")?.Value != "true";
            bool sharedOutput = _sourceBatch?.outputDirectory == directory;
            bool batchMarkdown = sharedOutput && _sourceBatch.outputLayoutVersion >= FlowRunOutput.SharedBatchLayout;
            var suitePerformance = _v2Performance; var reports = _v2Reports;
            string suiteArchivePath = Path.Combine(_suiteStoragePath + ".history", candidate.suite.suiteRunId + ".json");
            QueueV2Parent(candidate, "SuiteReportCommit", candidate.suite.reportDeadlineUtcMs, evidenceOnly: true, workerTransform: (parent, guard) => {
                FlowReportArtifact Write(string path, string kind, string content, string root, string commit, Action verify)
                {
                    using (suitePerformance.Measure("reportWrite/" + kind))
                        return FlowV2ReportFiles.Write(path, kind, content, root, commit, verify);
                }
                var artifacts = new List<FlowReportArtifact>(FlowCheckpointEvidenceStore.PlanArtifacts(parent, projectRoot, guard));
                string SuiteTimingsMarkdown() {
                    var tables = new TimingTables(parent.suite.suiteRunId);
                    string body = FlowV2PolicyReportFiles.SingleSuite(parent.suite,name,projectRoot,tables,guard);
                    if(tables.DetailCsv!=null) artifacts.Add(Write(Path.Combine(directory,tables.DetailFile),"roundTimings",tables.DetailCsv,projectRoot,parent.commitId,guard));
                    return body;
                }
                var childArtifacts = parent.suite.caseRuns.SelectMany(item => item.artifacts).ToArray();
                reports.RestorePublishedCaptures(parent.suite, projectRoot, guard);
                FlowV2ReportFiles.VerifyAll(childArtifacts, guard, reports.CheckPublishedCapture,
                    (a, read, ticks) => suitePerformance.Add("span", "captureReportRead", a.runId, null, ticks, read));
                foreach (var artifact in childArtifacts) artifacts.Add(CopyGraph(artifact));
                if (parent.storageFormatVersion >= 5)
                {
                    if (parent.phaseProtocolVersion == 3)
                        artifacts.Add(reports.Append(parent, "fixtureSummary", "fixtureResult", "",
                            FlowExecutionJournal.Json(parent.fixtureGroups), projectRoot, guard));
                    if (suitePerformance.Enabled) artifacts.Add(reports.Append(parent, "suitePerformance", "performanceSummary", "",
                        FlowExecutionJournal.Json(suitePerformance.Snapshot("suite.reportFrozen")), projectRoot, guard));
                    bool slim = FlowRunOutput.Slim(parent);
                    // Child declarations already belong to their Case. Keep the public Suite inventory local.
                    parent.suite.artifacts = slim ? artifacts.Where(a => string.IsNullOrEmpty(a.instanceId)).ToArray() : artifacts.ToArray();
                    artifacts.Add(reports.Append(parent, slim || sharedOutput ? "suiteSummary" : "suiteResult", "suiteResult", "",
                        _host.SerializeSuiteRun(parent.suite, false), projectRoot, guard));
                    if (singleReport && !batchMarkdown)
                        artifacts.Add(Write(Path.Combine(directory, sharedOutput ? "report-" + parent.suite.suiteRunId + ".md" : "report.md"), "suiteMarkdown",
                            SuiteTimingsMarkdown(), projectRoot, parent.commitId, guard));
                    if (!sharedOutput)
                    {
                        if (writeJUnit)
                            artifacts.Add(Write(Path.Combine(directory, "junit.xml"), "junit", FlowV2ReportFiles.SuiteJUnit(parent.suite, name), projectRoot, parent.commitId, guard));
                        parent.suite.artifacts = artifacts.ToArray();
                        if (!slim) artifacts.Add(Write(Path.Combine(directory, "summary.json"), "suiteSummary", _host.SerializeSuiteRun(parent.suite, false), projectRoot, parent.commitId, guard));
                    }
                    parent.suite.artifacts = artifacts.ToArray();
                    Write(suiteArchivePath, "suiteArchive", new FlowV2PersistenceCodec().SerializeSuiteCheckpoint(parent, false), projectRoot, parent.commitId, guard);
                    if (!sharedOutput && HandoffVerified(parent.suite.cleanupOutcome) && HandoffVerified(parent.suite.evidenceOutcome))
                        UPilotOutputRetention.Complete(projectRoot, "flow/" + parent.suite.suiteRunId,
                            parent.suite.finishedAtUtcMs, new[] { directory }, Array.Empty<string>());
                    guard(); return parent;
                }
                if (singleReport)
                    artifacts.Add(Write(Path.Combine(directory, UPilotOutputPaths.Files.SingleReport), "suiteMarkdown",
                        SuiteTimingsMarkdown(), projectRoot, parent.commitId, guard));
                if (singleReport) artifacts.Add(Write(Path.Combine(directory, UPilotOutputPaths.Files.Report), "suiteReport", FlowV2ReportFiles.SuiteText(parent.suite, name) + V2FixtureReportText(parent), projectRoot, parent.commitId, guard));
                if (singleReport) artifacts.Add(Write(Path.Combine(directory, UPilotOutputPaths.Files.Timing), "suiteTiming", FlowSuiteReport.Timing(parent.suite), projectRoot, parent.commitId, guard));
                artifacts.Add(Write(Path.Combine(directory, UPilotOutputPaths.Files.JUnit), "junit", FlowV2ReportFiles.SuiteJUnit(parent.suite, name), projectRoot, parent.commitId, guard));
                // Public report field names retain their existing contract (status/stage).
                // The journal's compact result/state aliases are private storage fields.
                var raw = FlowExecutionJournal.IsJournal(parent.storageFormatVersion) ? null
                    : FlowJsonCodec.ParseObject(new FlowV2PersistenceCodec().SerializeSuiteCheckpoint(parent, false));
                string summary = raw == null ? _host.SerializeSuiteRun(parent.suite, false)
                    : FlowStepContextJson.ValueJson(FlowJsonSchema.Property(raw, "suite"));
                artifacts.Add(Write(Path.Combine(directory, UPilotOutputPaths.Files.SuiteSummary), "suiteSummary", summary, projectRoot, parent.commitId, guard));
                if (parent.phaseProtocolVersion == 3)
                    artifacts.Add(Write(Path.Combine(directory, UPilotOutputPaths.Files.FixtureSummary), "fixtureSummary",
                        raw == null ? FlowExecutionJournal.Json(parent.fixtureGroups)
                            : FlowCanonicalJson.Write(FlowJsonSchema.Property(raw, "fixtureGroups")), projectRoot, parent.commitId, guard));
                parent.suite.artifacts = artifacts.ToArray();
                artifacts.Add(Write(Path.Combine(directory, "performance.csv"), "suitePerformanceTiming",
                    FlowReportExport.PerformanceTiming(suitePerformance.Snapshot("suite.reportFrozen")), projectRoot, parent.commitId, guard));
                parent.suite.artifacts = artifacts.ToArray();
                string archive = new FlowV2PersistenceCodec().SerializeSuiteCheckpoint(parent, false);
                Write(suiteArchivePath,
                    "suiteArchive", archive, projectRoot, parent.commitId, guard);
                if (parent.suite.finishedAtUtcMs > 0 && HandoffVerified(parent.suite.cleanupOutcome) && HandoffVerified(parent.suite.evidenceOutcome)
                    && parent.suite.caseRuns.All(row => HandoffVerified(row.cleanupOutcome) && HandoffVerified(row.evidenceOutcome)))
                {
                    string outputRoot = UPilotOutputPaths.Resolve(UPilotOutputPaths.Root, projectRoot);
                    string[] references = artifacts.Select(item => item.path).Where(path =>
                        UPilotOutputRetention.IsInside(path, outputRoot) && !UPilotOutputRetention.IsInside(path, directory))
                        .Distinct().ToArray();
                    UPilotOutputRetention.Complete(projectRoot, "flow/" + parent.suite.suiteRunId,
                        parent.suite.finishedAtUtcMs, new[] { directory }, references);
                }
                return parent;
            });
        }
    }
}
