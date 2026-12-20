using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private static FlowRunListSession s_runSession;
        private static FlowRunSessionCache s_runSessionCache;
        private static string s_runSessionStamp;
        private static Task<FlowRunListSession> s_runSessionRestore;
        private static readonly Queue<FlowExecutionService.CurrentSnapshot> s_runSessionQueue = new();
        private static bool s_recordingRunSession;
        internal static FlowRunListSession RecordedRunSession => s_runSession;
        private FlowRunListSession _runSession, _guiRunSession;
        private static FlowRunSessionCache RunSessionCache => s_runSessionCache ??= new FlowRunSessionCache(FlowProjectRoot);

        [InitializeOnLoadMethod] private static void RegisterRunSessionRecorder()
        {
            FlowExecutionService.RunSessionForPresentation -= RecordRunSession;
            FlowExecutionService.RunSessionForPresentation += RecordRunSession;
        }
        private static void RecordRunSession(FlowExecutionService.CurrentSnapshot snapshot)
        {
            s_runSessionQueue.Enqueue(snapshot);
            if (!s_recordingRunSession) DrainRunSessionQueue();
        }
        private static async Task<FlowRunListSession> RestoreRecordedRunSessionAsync()
        {
            if (s_runSessionRestore == null) s_runSessionRestore = LoadRecordedRunSessionAsync();
            var restored = await s_runSessionRestore;
            return s_runSession ??= restored;
        }
        private static async Task<FlowRunListSession> LoadRecordedRunSessionAsync()
        {
            try { return await RunSessionCache.LoadAsync(CancellationToken.None); }
            catch (Exception error)
            {
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Session", "恢复运行清单记录器", error);
                return null;
            }
        }
        private static async void DrainRunSessionQueue()
        {
            s_recordingRunSession = true;
            try
            {
                await RestoreRecordedRunSessionAsync();
                while (s_runSessionQueue.Count > 0)
                {
                    var session = BuildRunSession(s_runSessionQueue.Dequeue(), s_runSession, FlowProjectRoot);
                    if (session == null) continue;
                    string stamp = RunSessionStamp(session);
                    if (stamp == s_runSessionStamp) continue;
                    s_runSession = session; s_runSessionStamp = stamp;
                    try { await RunSessionCache.SaveAsync(session); }
                    catch (Exception error) { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Session", "保存运行清单", error); }
                }
            }
            catch (Exception error) { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Session", "保存运行清单", error); }
            finally { s_recordingRunSession = false; }
        }
        private static string RunSessionStamp(FlowRunListSession value) => value.key + ":" + value.status + ":" + value.terminal + ":" + value.cleared
            + ":" + value.finishedAtUtcMs + ":" + value.batch?.reportOutcome + ":" + value.batch?.reportFinalizedAtUtcMs
            + ":" + string.Join("|", value.nodes.Select(node => node.key + ":" + node.status + ":" + node.runId + ":" + node.expectedFailureMatched
                + ":" + node.timing.state + ":" + (node.timing.state == FlowRunTimingState.Recorded ? node.timing.milliseconds : 0)))
            + ":" + string.Join("|", value.records.Select(record => record.request?.sha256 ?? record.Result.summarySha256));

        private static string BatchSessionKey(FlowSourceBatchCheckpoint batch) =>
            batch.serviceLifecycleId + ":" + batch.operationId + ":batch:" + batch.batchId;

        // The executor can reject new work while still publishing its own terminal source batch.
        private static bool HasConfirmedTerminalBatch(FlowExecutionService.CurrentSnapshot snapshot)
        {
            var batch = snapshot?.sourceBatch;
            return batch?.terminal == true && batch.finishedAtUtcMs > 0 && FlowProgressProjection.IsTerminal(batch.status)
                && !string.IsNullOrEmpty(batch.batchId) && !string.IsNullOrEmpty(batch.operationId)
                && !string.IsNullOrEmpty(batch.serviceLifecycleId) && batch.serviceLifecycleId == snapshot.flowReset?.serviceLifecycleId
                && !snapshot.requestPending
                && (snapshot.suite == null || snapshot.suite.operationId?.StartsWith(batch.operationId + "/", StringComparison.Ordinal) == true)
                && (snapshot.run == null || snapshot.run.operationId?.StartsWith(batch.operationId + "/", StringComparison.Ordinal) == true);
        }
        internal static string RunSessionKey(FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (!KnownSnapshot(snapshot)) return HasConfirmedTerminalBatch(snapshot) ? BatchSessionKey(snapshot.sourceBatch) : null;
            var batch = snapshot.sourceBatch; var suite = snapshot.suite;
            bool relatedBatch = batch != null && !string.IsNullOrEmpty(batch.batchId)
                && (BatchTimingActive(batch) || suite == null && snapshot.run == null
                    // A newer batch may finish in preparation without ever replacing the old child.
                    || (suite?.terminal ?? snapshot.run?.terminal) == true && (suite?.finishedAtUtcMs ?? snapshot.run?.finishedAtUtcMs) is long end
                        && end > 0 && end < batch.startedAtUtcMs
                    || (suite?.operationId ?? snapshot.run?.operationId)?.StartsWith(batch.operationId + "/", StringComparison.Ordinal) == true);
            if (relatedBatch) return BatchSessionKey(batch);
            if (!string.IsNullOrEmpty(suite?.suiteRunId)) return SuiteHistoryIdentity(suite);
            return snapshot.run == null ? null : Key(snapshot.run);
        }

        internal static FlowRunListSession BuildRunSession(FlowExecutionService.CurrentSnapshot snapshot,
            FlowRunListSession previous, string root)
            => BuildRunSession(snapshot, previous, root, RunSessionKey(snapshot));

        internal static FlowRunListSession FromRecordedBatch(FlowSourceBatchCheckpoint batch, FlowRunListSession previous)
            => BuildRunSession(new FlowExecutionService.CurrentSnapshot { sourceBatch = batch, observedAtUtcMs = batch.finishedAtUtcMs },
                previous, previous.projectRoot, BatchSessionKey(batch));

        private static FlowRunListSession BuildRunSession(FlowExecutionService.CurrentSnapshot snapshot,
            FlowRunListSession previous, string root, string key)
        {
            if (key == null) return previous;
            bool same = previous?.key == key;
            if (same && previous.cleared) return previous;
            var batch = key.Contains(":batch:", StringComparison.Ordinal) ? snapshot.sourceBatch : null;
            if (same && previous.terminal && batch?.terminal == false) return previous;
            var nodes = new List<FlowRunListNode>();
            var priorNodes = (same ? previous.nodes.Where(node => !node.group) : Enumerable.Empty<FlowRunListNode>()).ToLookup(node => node.itemId);
            var priorGroups = (same ? previous.nodes.Where(node => node.group) : Enumerable.Empty<FlowRunListNode>()).ToDictionary(node => node.key);
            long observation = KnownSnapshot(snapshot) ? snapshot.observedAtUtcMs : 0;
            var records = (same ? previous.records : Array.Empty<FlowLastRunRecord>()).ToDictionary(
                record => CaseHistoryIdentity(record.suite, record.Result), StringComparer.Ordinal);
            bool matchingSuite = snapshot.suite != null && (batch == null || snapshot.suite.operationId?.StartsWith(batch.operationId + "/", StringComparison.Ordinal) == true);
            if (matchingSuite)
                foreach (var row in snapshot.suite.caseRuns ?? Array.Empty<FlowStepSuiteCaseResult>())
                {
                    if (row.finishedAtUtcMs <= 0 || string.IsNullOrEmpty(row.runId)) continue;
                    string identity = CaseHistoryIdentity(snapshot.suite, row);
                    if (records.TryGetValue(identity, out var known) && known.Result.summarySha256 == row.summarySha256
                        && known.Result.status == row.status && known.request != null) continue;
                    var origin = RunRecordOrigin(snapshot, row, batch);
                    string source = origin?.sourcePath ?? "";
                    var record = new FlowLastRunRecord {
                        selectionKey = string.IsNullOrEmpty(source) ? "run:" + identity : FlowLastRunCache.SelectionKey(root, source, origin.caseId, origin.selectionId),
                        sourcePath = source, caseId = origin?.caseId ?? row.caseId, selectionId = origin?.selectionId ?? row.rowId,
                        suite = new FlowStepSuiteRun {
                            serviceLifecycleId = snapshot.suite.serviceLifecycleId, suiteRunId = snapshot.suite.suiteRunId,
                            operationId = snapshot.suite.operationId, planHash = snapshot.suite.planHash,
                            terminal = snapshot.suite.terminal, status = snapshot.suite.status,
                            reportDirectory = snapshot.suite.reportDirectory, caseRuns = new[] { row }
                        }
                    };
                    if (snapshot.acceptedPlan != null || snapshot.suite.plan != null) PrepareLastRunDeclaration(record, snapshot, root);
                    else record.unavailableReason = "该实例的冻结报告声明不可用，保留运行摘要。";
                    records[identity] = record;
                }
            if (batch != null)
            {
                string lastGroup = null, groupKey = null;
                var groupItems = new Dictionary<string, List<FlowSourceBatchItem>>(StringComparer.Ordinal);
                var activeSuite = matchingSuite ? snapshot.suite : null;
                foreach (var item in batch.items ?? Array.Empty<FlowSourceBatchItem>())
                {
                    var display = item.display;
                    if (display?.suite == true)
                    {
                        if (groupKey == null || lastGroup != display.groupId)
                        {
                            groupKey = key + ":group:" + item.id;
                            groupItems.Add(groupKey, new List<FlowSourceBatchItem>());
                            nodes.Add(new FlowRunListNode { key = groupKey, group = true, title = display.title,
                                sourcePath = display.sourcePath, status = item.status });
                        }
                        groupItems[groupKey].Add(item);
                        lastGroup = display.groupId;
                    }
                    else { lastGroup = null; groupKey = null; }
                    var suite = SourceItemSuite(batch, item, activeSuite);
                    var old = priorNodes[item.id].ToArray();
                    var entries = display?.entries ?? Array.Empty<FlowSourceRunEntry>();
                    int count = suite?.caseRuns?.Length ?? (old.Length > 0 ? old.Length : Math.Max(1, entries.Length));
                    for (int index = 0; index < count; index++)
                    {
                        var row = suite?.caseRuns[index];
                        var prior = old.ElementAtOrDefault(index); var entry = entries.ElementAtOrDefault(index);
                        string status = row?.status ?? (!string.IsNullOrEmpty(prior?.runId) ? prior.status : item.status);
                        if (batch.terminal && RunNodeFinished(item.status) && !RunNodeFinished(row?.status))
                        {
                            // A stopped source closes the list row, without manufacturing a per-Case result.
                            if (!string.IsNullOrEmpty(prior?.runId) && RunNodeFinished(prior.status)) status = prior.status;
                            else if (row?.status == "NotRun" && suite.terminal) status = "Skipped";
                            else if (item.status == "Aborted" && count > 1 && string.IsNullOrEmpty(row?.runId) && string.IsNullOrEmpty(prior?.runId))
                                status = "Unverified";
                            else status = item.status;
                        }
                        string selectionId = row?.rowId ?? prior?.selectionId ?? entry?.selectionId;
                        string shortTitle = prior?.listTitle ?? (display?.suite == false ? entry?.shortTitle ?? entry?.title
                            : DisplayTitle(entry?.selectionSubtitle, selectionId));
                        string title = row != null && snapshot.acceptedPlan != null
                            ? AcceptedCaseTitle(snapshot.acceptedPlan, row.caseId, display?.suite != false ? row.rowId : null, " · ", out shortTitle)
                            : prior?.title ?? entry?.title ?? display?.title ?? item.displayName;
                        nodes.Add(new FlowRunListNode {
                            key = key + ":item:" + item.id + ":" + index, parent = groupKey, itemId = item.id,
                            title = title, listTitle = shortTitle,
                            sourcePath = display?.sourcePath, caseId = row?.caseId ?? prior?.caseId ?? entry?.caseId,
                            selectionId = selectionId,
                            caseInstanceId = row?.caseInstanceId ?? prior?.caseInstanceId, runId = row?.runId ?? prior?.runId,
                            suiteRunId = suite?.suiteRunId ?? prior?.suiteRunId ?? item.suiteRunId,
                            operationId = suite?.operationId ?? prior?.operationId,
                            pendingExpansion = suite == null && entries.Length == 0 && (prior == null || prior.pendingExpansion),
                            status = status,
                            result = row != null && suite.terminal ? FlowRunnerResultRow.FromCase(row, display?.sourcePath) : prior?.result,
                            expectedFailureMatched = row?.expectedFailureMatched ?? prior?.expectedFailureMatched ?? false,
                            timing = CaseRowTiming(row, suite, snapshot.run, batch.terminal ? 0 : observation, prior)
                        });
                    }
                }
                foreach (var group in nodes.Where(node => node.group))
                {
                    var items = groupItems[group.key];
                    group.timing = SourceGroupTiming(batch, items, activeSuite, observation, priorGroups.GetValueOrDefault(group.key));
                    group.status = items.Any(item => item.status == "Preparing") ? "Preparing"
                        : items.Any(item => !RunNodeFinished(item.status) && item.status != "Waiting") ? "Running"
                        : items.Any(item => item.status == "Failed" || item.status == "TimedOut" || item.status == "Aborted") ? "Failed"
                        : items.Any(item => !RunNodeFinished(item.status)) ? "Waiting"
                        : items.All(item => item.status == "Skipped") ? "Skipped"
                        : items.Any(item => item.status == "Canceled") ? "Canceled"
                        : items.Any(item => item.status == "SucceededWithWarnings") ? "SucceededWithWarnings" : "Succeeded";
                }
            }
            else if (matchingSuite)
            {
                var suite = snapshot.suite;
                string group = suite.caseRuns.Length > 1 ? key + ":suite" : null;
                if (group != null) nodes.Add(new FlowRunListNode { key = group, group = true,
                    title = DisplayTitle(snapshot.acceptedPlan?.Subtitle, snapshot.acceptedPlan?.Name ?? suite.plan?.displayName ?? "Flow"), status = suite.status,
                    timing = SuiteTiming(suite, observation, priorGroups.GetValueOrDefault(group)?.timing ?? default) });
                var priorCases = priorNodes[null].ToDictionary(node => node.key);
                for (int index = 0; index < suite.caseRuns.Length; index++)
                {
                    var row = suite.caseRuns[index];
                    string rowKey = key + ":case:" + row.caseInstanceId + ":" + index;
                    nodes.Add(new FlowRunListNode { key = rowKey,
                        parent = group, title = AcceptedCaseTitle(snapshot.acceptedPlan, row.caseId, row.rowId, " / ", out string shortTitle),
                        listTitle = shortTitle,
                        caseId = row.caseId, selectionId = row.rowId, caseInstanceId = row.caseInstanceId, runId = row.runId,
                        suiteRunId = suite.suiteRunId, operationId = suite.operationId, status = row.status,
                        result = suite.terminal ? FlowRunnerResultRow.FromCase(row) : null, expectedFailureMatched = row.expectedFailureMatched,
                        timing = CaseRowTiming(row, suite, snapshot.run, observation, priorCases.GetValueOrDefault(rowKey)) });
                }
            }
            else if (snapshot.run != null)
                nodes.Add(new FlowRunListNode { key = key, title = snapshot.run.runId, runId = snapshot.run.runId, status = snapshot.run.status,
                    result = snapshot.run.terminal ? FlowRunnerResultRow.FromRun(snapshot.run) : null,
                    timing = ObservedTiming(snapshot.run.startedAtUtcMs, snapshot.run.finishedAtUtcMs, snapshot.run.terminal ? 0 : observation,
                        priorNodes[null].FirstOrDefault()?.timing ?? default) });
            return new FlowRunListSession {
                key = key, projectRoot = root, batch = batch, startedAtUtcMs = batch?.startedAtUtcMs ?? snapshot.suite?.startedAtUtcMs ?? snapshot.run?.startedAtUtcMs ?? 0,
                finishedAtUtcMs = batch?.finishedAtUtcMs ?? snapshot.suite?.finishedAtUtcMs ?? snapshot.run?.finishedAtUtcMs ?? 0,
                resultTitle = batch == null && matchingSuite ? DisplayTitle(snapshot.acceptedPlan?.Subtitle, snapshot.acceptedPlan?.Name ?? snapshot.suite.plan?.displayName) : null,
                observedAtUtcMs = observation > 0 ? observation : same ? previous.observedAtUtcMs : 0,
                terminal = batch?.terminal ?? snapshot.suite?.terminal ?? snapshot.run?.terminal ?? false,
                status = batch?.status ?? snapshot.suite?.status ?? snapshot.run?.status,
                nodes = nodes.ToArray(), records = records.Values.ToArray(), view = same ? previous.view : null
            };
        }

        private static FlowStepSuiteRun SourceItemSuite(FlowSourceBatchCheckpoint batch, FlowSourceBatchItem item, FlowStepSuiteRun suite) =>
            suite != null && suite.serviceLifecycleId == batch.serviceLifecycleId && suite.operationId == batch.operationId + "/" + item.id
                && (string.IsNullOrEmpty(item.suiteRunId) || item.suiteRunId == suite.suiteRunId) ? suite : null;

        private static FlowRunTiming SourceGroupTiming(FlowSourceBatchCheckpoint batch, List<FlowSourceBatchItem> items,
            FlowStepSuiteRun activeSuite, long observation, FlowRunListNode prior)
        {
            FlowRunTiming aggregate = default;
            foreach (var item in items)
            {
                var suite = SourceItemSuite(batch, item, activeSuite);
                var timing = suite != null ? SuiteTiming(suite, batch.terminal ? 0 : observation)
                    : FlowRunTiming.FromTimes(item.suiteStartedAtUtcMs, item.suiteFinishedAtUtcMs);
                if (timing.state == FlowRunTimingState.Unknown)
                {
                    if (!string.IsNullOrEmpty(item.suiteRunId) || suite?.startedAtUtcMs > 0)
                        return prior?.timing.Freeze() ?? default;
                    continue;
                }
                aggregate.milliseconds += timing.milliseconds;
                if (aggregate.state != FlowRunTimingState.Running) aggregate.state = timing.state;
            }
            return aggregate;
        }

        private static FlowRunTiming SuiteTiming(FlowStepSuiteRun suite, long observation, FlowRunTiming prior = default) =>
            ObservedTiming(suite.startedAtUtcMs, suite.finishedAtUtcMs, suite.terminal ? 0 : observation, prior);

        private static FlowRunTiming CaseRowTiming(FlowStepSuiteCaseResult row, FlowStepSuiteRun suite, FlowStepRun run,
            long observation, FlowRunListNode prior)
        {
            if (row == null)
            {
                var retained = prior?.timing ?? default;
                if (retained.state == FlowRunTimingState.Unknown && prior?.result != null)
                    return FlowRunTiming.FromTimes(prior.result.started, prior.result.finished);
                return retained.state == FlowRunTimingState.Running ? retained.Freeze() : retained;
            }
            bool ownsRun = run != null && !string.IsNullOrEmpty(row.runId) && run.runId == row.runId
                && run.operationId == suite.operationId && run.serviceLifecycleId == suite.serviceLifecycleId;
            long finish = row.finishedAtUtcMs;
            if (finish == 0 && ownsRun) finish = run.finishedAtUtcMs;
            bool active = !suite.terminal && row.status == "Running" && (!ownsRun || !run.terminal);
            var previous = prior?.runId == row.runId && prior?.caseInstanceId == row.caseInstanceId ? prior?.timing ?? default : default;
            return ObservedTiming(row.startedAtUtcMs, finish, active ? observation : 0, previous);
        }

        private static FlowRunTiming ObservedTiming(long start, long finish, long observation, FlowRunTiming previous)
        {
            var timing = FlowRunTiming.FromTimes(start, finish, observation);
            return start > 0 && finish == 0 && timing.state == FlowRunTimingState.Unknown ? previous.Freeze() : timing;
        }
        internal static bool RunNodeFinished(string status) => status == "Succeeded" || status == "SucceededWithWarnings"
            || status == "Failed" || status == "TimedOut" || status == "Aborted" || status == "Canceled" || status == "Skipped";

        private static CatalogRunOrigin RunRecordOrigin(FlowExecutionService.CurrentSnapshot snapshot, FlowStepSuiteCaseResult row,
            FlowSourceBatchCheckpoint batch)
        {
            string source = batch?.items?.FirstOrDefault(item => snapshot.suite.operationId == batch.operationId + "/" + item.id)?.display?.sourcePath;
            var plan = snapshot.acceptedPlan;
            if (source == null && plan != null && plan.PlanHash == snapshot.suite.planHash)
            {
                var map = FlowStepJsonCodec.ParseObject(plan.SourceMapJson);
                for (int index = 0; index < plan.Suite.Selection.Count; index++)
                {
                    var selection = plan.Suite.Selection[index];
                    if (selection.CaseId != row.caseId || selection.SelectionId != row.rowId) continue;
                    source = FlowSchemaApi.Property(FlowSchemaApi.Property(map, "selection[" + index + "]"), "sourcePath")?.Value;
                    break;
                }
                source ??= FlowSchemaApi.Property(FlowStepJsonCodec.ParseObject(plan.SourceJson), "path")?.Value;
            }
            return string.IsNullOrEmpty(source) ? null : CreateRunOrigin(source, row.caseId, row.rowId);
        }

        private void AcceptRunSessionSnapshot(FlowExecutionService.CurrentSnapshot snapshot)
        {
            string key = RunSessionKey(snapshot);
            if (key == _clearedRunSessionKey && !HasPriorityExecution(snapshot)) return;
            var seed = s_runSession != null && s_runSession.key == key && (_runSession?.key != key
                || (s_runSession.terminal != _runSession.terminal ? s_runSession.terminal : s_runSession.observedAtUtcMs >= _runSession.observedAtUtcMs)
                && s_runSession.records.Length >= _runSession.records.Length)
                ? s_runSession : _runSession;
            _runSession = BuildRunSession(snapshot, seed, FlowProjectRoot);
            if (_runSession == null) return;
            if (_runSession.cleared) { _clearedRunSessionKey = _runSession.key; _runSession = null; return; }
            foreach (var record in _runSession.records) _retainedRuns[CaseHistoryIdentity(record.suite, record.Result)] = record;
            if (key != null && key != _seenRunSessionKey && !_runSession.terminal)
            {
                if (_runnerPane == RunnerPane.Catalog) RememberCatalogView();
                _seenRunSessionKey = key; _runnerPane = RunnerPane.Run; _followCurrent = true;
                DismissBatchDetails();
                ClearRunListFilters(); _runSelectedKey = null; _runTree = null; _runTreeState = new();
            }
        }
        private async Task RestoreRunSessionAsync()
        {
            if (!RestoreCatalogOnOpen) return;
            int generation = _runViewGeneration;
            try
            {
                var value = await RestoreRecordedRunSessionAsync();
                if (this == null || !RestoreCatalogOnOpen || value == null || _runSession != null && _runSession.key != value.key) return;
                if (value.cleared) { _clearedRunSessionKey = value.key; _runSession = null; _runnerPane = RunnerPane.Catalog; Repaint(); return; }
                if (_runSession?.terminal == true && !value.terminal) value = _runSession;
                _runSession = value;
                foreach (var record in value.records) _retainedRuns[CaseHistoryIdentity(record.suite, record.Result)] = record;
                _ = RefreshResultOverviewAsync(Latest);
                if (value.view != null && generation == _runViewGeneration)
                {
                    _seenRunSessionKey = value.key;
                    _runnerPane = value.view.pane == 1 ? RunnerPane.Run : RunnerPane.Catalog;
                    _followCurrent = value.view.follow; _runSearch = value.view.search ?? ""; _runFailuresOnly = value.view.failuresOnly; _runSelectedKey = value.view.selectedKey;
                    _runTreeState.scrollPos = new Vector2(value.view.scrollX, value.view.scrollY);
                    _runRestoredExpanded = value.view.expandedKeys ?? Array.Empty<string>();
                    if (_runnerPane == RunnerPane.Run && _runSelectedKey != null) SelectRunListNode(_runSelectedKey, false);
                }
                Repaint();
            }
            catch (Exception error) { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Session", "恢复运行清单", error); }
        }
        private async Task SaveRunSessionViewAsync()
        {
            if (!RestoreCatalogOnOpen || _runSession == null) return;
            var current = _runSession;
            var view = new FlowRunListView { pane = (int)_runnerPane, follow = _followCurrent, failuresOnly = _runFailuresOnly,
                selectedKey = _runSelectedKey, search = _runSearch, expandedKeys = _runTree?.ExpandedKeys() ?? _runRestoredExpanded,
                scrollX = _runTreeState.scrollPos.x, scrollY = _runTreeState.scrollPos.y };
            try
            {
                await RestoreRecordedRunSessionAsync();
                if (s_runSession != null && (s_runSession.key != current.key || s_runSession.cleared)) return;
                var latest = s_runSession != null && (s_runSession.terminal != current.terminal
                    ? s_runSession.terminal : s_runSession.observedAtUtcMs >= current.observedAtUtcMs) ? s_runSession : current;
                var value = new FlowRunListSession {
                    key = latest.key, projectRoot = latest.projectRoot, status = latest.status, terminal = latest.terminal,
                    startedAtUtcMs = latest.startedAtUtcMs, finishedAtUtcMs = latest.finishedAtUtcMs, resultTitle = latest.resultTitle, observedAtUtcMs = latest.observedAtUtcMs,
                    batch = latest.batch, nodes = latest.nodes,
                    records = latest.records.Concat(current.records).GroupBy(record => CaseHistoryIdentity(record.suite, record.Result), StringComparer.Ordinal)
                        .Select(group => group.FirstOrDefault(record => record.request != null) ?? group.First()).ToArray(), view = view
                };
                if (this != null && _runSession?.key == value.key) _runSession = value;
                s_runSession = value;
                await RunSessionCache.SaveAsync(value);
            }
            catch (Exception error) { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Session", "保存运行清单查看位置", error); }
        }
    }
}
