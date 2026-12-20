using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private static FlowLastRunCache s_lastRunCache;
        private readonly Dictionary<string, FlowLastRunRecord> _lastRunRecords = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _lastRunStamps = new(StringComparer.Ordinal);
        private string _lastRunSuiteKey, _lastRunRequestedKey, _lastRunNotice = "";
        private long _lastRunAutoGeneration = -1;
        [NonSerialized] private FlowLastRunRecord _selectedLastRun, _guiLastRun;
        private sealed class LastRunStepDisplay
        {
            internal FlowReportCase step;
            internal GUIContent elapsed;
            internal string name, state, timeout, phase;
            internal string branchNodeId; // Header without an executed child record.
            internal PublicStepGroup[] groups;
        }
        private LastRunStepDisplay[] _lastRunSteps = Array.Empty<LastRunStepDisplay>(), _guiLastRunSteps;
        private string _guiLastRunNotice;
        private bool _guiLastRunLoading;
        private CancellationTokenSource _lastRunCancellation;
        internal Func<string, CancellationToken, Task<FlowLastRunRecord>> ReadLatestRun = (key, token) => LastRunCache.LoadAsync(key, token);

        private static string FlowProjectRoot => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        private static FlowLastRunCache LastRunCache => s_lastRunCache ??= new FlowLastRunCache(FlowProjectRoot);

        [InitializeOnLoadMethod]
        private static void RegisterLastRunRecorder()
        {
            FlowExecutionService.RunCompletedForPresentation -= RecordCompletedRun;
            FlowExecutionService.RunCompletedForPresentation += RecordCompletedRun;
        }

        private static void RecordCompletedRun(FlowExecutionService.CurrentSnapshot snapshot)
        {
            string root = FlowProjectRoot;
            var cache = LastRunCache;
            _ = SaveCompletedRunAsync(snapshot, root, cache);
        }

        private static async Task SaveCompletedRunAsync(FlowExecutionService.CurrentSnapshot snapshot, string projectRoot, FlowLastRunCache cache)
        {
            try
            {
                await Task.Run(async () => {
                    var plan = snapshot.acceptedPlan;
                    if (!KnownSnapshot(snapshot) || plan == null || plan.PlanHash != snapshot.suite?.planHash) return;
                    var map = FlowStepJsonCodec.ParseObject(plan.SourceMapJson);
                    string fallback = null;
                    bool fallbackRead = false;
                    for (int index = 0; index < plan.Suite.Selection.Count; index++)
                    {
                        var selection = plan.Suite.Selection[index];
                        var item = snapshot.suite.caseRuns.SingleOrDefault(row => row.caseId == selection.CaseId && row.rowId == selection.SelectionId);
                        if (!IsCompletedLastRun(item)) continue;
                        string source = FlowSchemaApi.Property(FlowSchemaApi.Property(map, "selection[" + index.ToString(CultureInfo.InvariantCulture) + "]"), "sourcePath")?.Value;
                        if (source == null)
                        {
                            if (!fallbackRead) { fallback = FlowSchemaApi.Property(FlowStepJsonCodec.ParseObject(plan.SourceJson), "path")?.Value; fallbackRead = true; }
                            source = fallback;
                        }
                        if (string.IsNullOrEmpty(source)) continue;
                        var origin = CreateRunOrigin(source, item.caseId, item.rowId);
                        try { await cache.SaveAsync(CreateLastRunRecord(snapshot, item, origin, projectRoot)).ConfigureAwait(false); }
                        catch (Exception error)
                        { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.LastRun", "保存最近结果，runId=" + item.runId, error); }
                    }
                });
            }
            catch (Exception error)
            { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.LastRun", "记录已结束任务的最近结果，suiteRunId=" + snapshot.suite?.suiteRunId, error); }
        }

        private static bool IsCompletedLastRun(FlowStepSuiteCaseResult item) => item?.finishedAtUtcMs > 0
            && !string.IsNullOrEmpty(item.runId) && item.status != "NotRun" && item.status != "Skipped";

        private static FlowLastRunRecord CreateLastRunRecord(FlowExecutionService.CurrentSnapshot snapshot,
            FlowStepSuiteCaseResult item, CatalogRunOrigin origin, string projectRoot, bool includeDeclaration = true)
        {
            var record = new FlowLastRunRecord {
                selectionKey = FlowLastRunCache.SelectionKey(projectRoot, origin.sourcePath, origin.caseId, origin.selectionId),
                sourcePath = origin.sourcePath, caseId = origin.caseId, selectionId = origin.selectionId,
                suiteReport = SuiteExportReference(snapshot.suite),
                suite = new FlowStepSuiteRun {
                    suiteRunId = snapshot.suite.suiteRunId, operationId = snapshot.suite.operationId,
                    serviceLifecycleId = snapshot.suite.serviceLifecycleId, planHash = snapshot.suite.planHash,
                    status = snapshot.suite.status, terminal = snapshot.suite.terminal,
                    reportDirectory = snapshot.suite.reportDirectory, caseRuns = new[] { item }
                }
            };
            if (includeDeclaration) PrepareLastRunDeclaration(record, snapshot, projectRoot);
            return record;
        }

        private static void PrepareLastRunDeclaration(FlowLastRunRecord record, FlowExecutionService.CurrentSnapshot snapshot, string projectRoot)
        {
            if (record.Result.artifacts?.Any(item => item.kind == "summary") != true)
            { record.unavailableReason = "本次运行尚无可核验的报告详情。"; return; }
            try { record.request = CreateHistoryRequest(snapshot.suite, record.Result, projectRoot, snapshot.acceptedPlan); }
            catch (Exception error)
            {
                record.unavailableReason = "本次运行没有可核验的报告详情，请查看 Console 和报告目录。";
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.LastRun", "记录最近结果的报告声明，runId=" + record.Result.runId, error);
            }
        }

        private void RememberLastRuns(FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (!KnownSnapshot(snapshot) || snapshot.suite == null) return;
            string suiteKey = SuiteHistoryIdentity(snapshot.suite);
            if (_lastRunSuiteKey != suiteKey) { _lastRunSuiteKey = suiteKey; _lastRunStamps.Clear(); }
            string suiteReportId = SuiteExportReference(snapshot.suite)?.recordId;
            foreach (var item in snapshot.suite.caseRuns)
            {
                if (!IsCompletedLastRun(item)) continue;
                string stamp = item.summarySha256 + ":" + item.status + ":" + item.reportOutcome + ":" + item.finishedAtUtcMs + ":" + suiteReportId;
                if (_lastRunStamps.TryGetValue(item.runId, out string previous) && previous == stamp) continue;
                _lastRunStamps[item.runId] = stamp;
                try
                {
                    var origin = RuntimeOrigin(snapshot, item);
                    if (string.IsNullOrEmpty(origin?.sourcePath)) continue;
                    string key = FlowLastRunCache.SelectionKey(FlowProjectRoot, origin.sourcePath, origin.caseId, origin.selectionId);
                    _lastRunRecords.TryGetValue(key, out var newer);
                    // Freeze the accepted declaration while its matching plan is available. No report IO here.
                    var record = CreateLastRunRecord(snapshot, item, origin, FlowProjectRoot, false);
                    string identity = CaseHistoryIdentity(record.suite, record.Result);
                    if (_retainedRuns.TryGetValue(identity, out var retained) && retained.request?.sha256 == item.summarySha256)
                        record.request = retained.request;
                    if (record.request == null && item.artifacts?.Any(artifact => artifact.kind == "summary") == true)
                        PrepareLastRunDeclaration(record, snapshot, FlowProjectRoot);
                    _retainedRuns[identity] = record;
                    if (newer == null || newer.Result.finishedAtUtcMs <= item.finishedAtUtcMs) _lastRunRecords[key] = record;
                }
                catch (Exception error)
                { FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.LastRun", "记录最近运行，runId=" + item.runId, error); }
            }
        }

        private void RequestLastRunSelection(bool reload = false, bool selectLatest = false)
        {
            string key = DetailSelectionKey();
            if (key == null) return;
            if (selectLatest) _lastRunAutoGeneration = _detailSelectionGeneration;
            if (selectLatest && _lastRunRecords.TryGetValue(key, out var available))
            { SelectRunRecord(available); return; }
            if (!reload && key != null && key == _lastRunRequestedKey
                && (_lastRunCancellation != null || _lastRunRecords.ContainsKey(key))) return;
            var previous = _lastRunCancellation;
            _lastRunCancellation = null;
            previous?.Cancel();
            _lastRunRequestedKey = key;
            _ = LoadLastRunSelectionAsync(key, reload);
            Repaint();
        }

        private async Task LoadLastRunSelectionAsync(string key, bool reload)
        {
            var owner = _lastRunCancellation = new CancellationTokenSource();
            int timeoutMs = HistoryReadTimeoutMs;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            Task<FlowLastRunRecord> pending = null;
            bool observedRead = false;
            try
            {
                // One small pointer file for this selection; no report-directory enumeration.
                if (!_lastRunRecords.TryGetValue(key, out var record) || reload)
                {
                    pending = ReadLatestRun(key, owner.Token);
                    var timeout = Task.Delay(timeoutMs, owner.Token);
                    await Task.WhenAny(pending, timeout);
                    owner.Token.ThrowIfCancellationRequested();
                    if (!pending.IsCompleted)
                    {
                        throw new TimeoutException("读取上次运行摘要超时；后台读取是否结束尚未确认，可手动重试。");
                    }
                    observedRead = true;
                    record = await pending;
                    if (_lastRunRecords.TryGetValue(key, out var observed) && (observed.Result.finishedAtUtcMs > (record?.Result.finishedAtUtcMs ?? 0)
                        || observed.Result.finishedAtUtcMs == record?.Result.finishedAtUtcMs && observed.request != null)) record = observed;
                }
                if (this == null || !ReferenceEquals(_lastRunCancellation, owner) || key != _lastRunRequestedKey) return;
                if (record == null) return;
                _lastRunRecords[key] = record;
                _retainedRuns[CaseHistoryIdentity(record.suite, record.Result)] = record;
                _progressRevision++;
                if (_lastRunAutoGeneration == _detailSelectionGeneration && key == DetailSelectionKey()
                    && _detailContent == DetailContent.Definition)
                {
                    int remainingMs = timeoutMs - (int)Math.Min(timeoutMs, elapsed.ElapsedMilliseconds);
                    if (remainingMs <= 0) throw new TimeoutException("最近运行读取超时，未继续读取报告。");
                    SelectRunRecord(record, remainingMs);
                }
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (ReferenceEquals(_lastRunCancellation, owner) && key == DetailSelectionKey())
                    _lastRunNotice = "最近运行摘要读取失败；当前查看内容保持不变。";
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.LastRun", "读取所选用例最近结果：" + key.Replace('\n', '/'), error);
            }
            finally
            {
                owner.Cancel();
                if (ReferenceEquals(_lastRunCancellation, owner)) _lastRunCancellation = null;
                owner.Dispose();
                if (pending != null && !observedRead) _ = ObserveDetachedLastRunRead(pending);
                if (this != null) Repaint();
            }
        }

        private static async Task ObserveDetachedLastRunRead(Task<FlowLastRunRecord> task)
        {
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(new IOException("上次运行摘要在视图取消或超时后读取失败。", error)); }
        }

        private void ClearLastRunView()
        {
            var pending = _lastRunCancellation; _lastRunCancellation = null; pending?.Cancel();
            _lastRunRecords.Clear(); _lastRunStamps.Clear();
            _retainedRuns.Clear();
            _pinnedExecution = _guiPinnedExecution = null;
            _selectedLastRun = _guiLastRun = null;
            _lastRunRequestedKey = _lastRunSuiteKey = null;
            _lastRunNotice = _guiLastRunNotice = "";
            _lastRunSteps = _guiLastRunSteps = Array.Empty<LastRunStepDisplay>();
        }

        private void PrepareLastRunStepDisplay(HistoryRequest request, HistorySummary summary)
        {
            var definitions = request.steps.ToDictionary(row => row.instanceId, StringComparer.Ordinal);
            var memberships = (request.publicGroups ?? Array.Empty<PublicStepMembership>()).ToDictionary(row => row.nodeId, row => row.groups, StringComparer.Ordinal);
            var rows = summary.steps.Select(step => {
                definitions.TryGetValue(request.native ? step.nodeId : step.id, out var definition);
                memberships.TryGetValue(step.nodeId ?? "", out var groups);
                return new LastRunStepDisplay {
                    step = step, name = step.stepId, state = OutcomeText(step.outcome), groups = groups, phase = step.phaseId,
                    elapsed = new GUIContent(step.startedAtUtcMs > 0 && step.finishedAtUtcMs >= step.startedAtUtcMs
                        ? ((step.finishedAtUtcMs - step.startedAtUtcMs) / 1000d).ToString("0.000", CultureInfo.InvariantCulture) + " s" : "—"),
                    timeout = definition == null ? "未知" : definition.timeoutSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s"
                };
            }).ToList();

            // Keep recorded occurrences in order. Insert headers for branches with no Step record
            // immediately before the next observed action in declaration order (or at phase end).
            if (request.branches?.Length > 0 && summary.evaluatedPredicates != null)
            {
                var represented = new HashSet<string>(rows.Where(row => row.groups != null)
                    .SelectMany(row => row.groups).Where(group => group.branchPart == "if").Select(group => group.nodeId), StringComparer.Ordinal);
                var firstOccurrence = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int index = rows.Count - 1; index >= 0; index--) firstOccurrence[rows[index].step.nodeId] = index;
                var insertions = new List<(int index, LastRunStepDisplay row)>();
                int next = rows.Count;
                int action = request.steps.Length - 1;
                for (int index = request.branches.Length - 1; index >= 0; index--)
                {
                    var branch = request.branches[index];
                    while (action >= branch.actionIndex)
                    {
                        if (firstOccurrence.TryGetValue(request.steps[action].instanceId, out int position)) next = position;
                        action--;
                    }
                    if (represented.Contains(branch.nodeId)) continue;
                    insertions.Add((next, new LastRunStepDisplay { branchNodeId = branch.nodeId, phase = branch.phase,
                        groups = memberships[branch.nodeId] }));
                    foreach (var group in memberships[branch.nodeId])
                        if (group.branchPart == "if") represented.Add(group.nodeId);
                }
                // Merge by occurrence position without sorting or moving actual Step records.
                insertions.Reverse();
                var headersAt = insertions.ToLookup(entry => entry.index, entry => entry.row);
                var merged = new List<LastRunStepDisplay>(rows.Count + insertions.Count);
                for (int index = 0; index <= rows.Count; index++)
                {
                    merged.AddRange(headersAt[index]);
                    if (index < rows.Count) merged.Add(rows[index]);
                }
                rows = merged;
            }
            _lastRunSteps = rows.ToArray();
        }

        private void DrawUnavailableRecord(string reason)
        {
            EditorGUILayout.Space(8);
            GUILayout.Label("所选运行记录不可用", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(reason, EditorStyles.wordWrappedLabel);
            Observe("记录不可用", reason);
            var definition = _guiDetailChoices.FirstOrDefault(choice => choice.definitionKey != null);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (definition != null && GUILayout.Button("查看用例定义", GUILayout.ExpandWidth(false)))
                { SelectDetailChoice(definition); GUIUtility.ExitGUI(); }
                if (definition == null && _runnerPane == RunnerPane.Run && GUILayout.Button("返回用例清单", GUILayout.ExpandWidth(false)))
                { SwitchRunnerPane(RunnerPane.Catalog); GUIUtility.ExitGUI(); }
                if (_guiDetailChoices.Any(choice => choice.key != _guiDetailTarget && (choice.record != null || choice.item != null))
                    && GUILayout.Button("选择其他运行记录…", GUILayout.ExpandWidth(false))) CreateDetailMenu().ShowAsContext();
            }
        }

        private void DrawLastRunDetail()
        {
            if (!string.IsNullOrEmpty(_guiLastRunNotice))
                EditorGUILayout.HelpBox(_guiLastRunNotice, _guiLastRunNotice.Contains("失败") ? MessageType.Error : MessageType.Info);
            var record = _guiLastRun;
            if (record == null) { DrawUnavailableRecord("这条记录未在本窗口保留；这不代表用例没有运行过。"); return; }
            var item = record.Result;
            GUILayout.Label(new GUIContent(DisplayTitle(record.Result.displayName, record.caseId + " / " + record.selectionId),
                record.caseId + " / " + record.selectionId), EditorStyles.boldLabel);
            EditorGUILayout.LabelField("验收结果", CaseOutcomeText(item));
            if (record.suiteReport?.suiteRunId == record.suite.suiteRunId && record.suiteReport?.recordType == "suiteResult"
                && GUILayout.Button("导出所属 Suite 报告…")) FlowReportExportWindow.Open(record.suiteReport);
            if (item.expectedFailureMatched)
                EditorGUILayout.LabelField("预期错误 / 原始结果", item.errorCode + " / " + OutcomeText(item.originalStatus));
            if (!string.IsNullOrEmpty(item.errorCode) || !string.IsNullOrEmpty(item.detail))
                EditorGUILayout.HelpBox((item.expectedFailureMatched ? "预期错误已验证：" : "") + item.errorCode + "：" + item.detail,
                    item.expectedFailureMatched || item.status == "Canceled" ? MessageType.Info : item.status == "SucceededWithWarnings" ? MessageType.Warning : MessageType.Error);
            bool loaded = _guiHistory != null && _guiHistoryRequest?.key == record.request?.key
                && _guiHistoryRequest?.sha256 == record.request?.sha256;
            if (!loaded)
            {
                if (_guiHistoryUnavailable)
                {
                    EditorGUILayout.HelpBox(_guiHistoryNotice, MessageType.Warning);
                    Observe("历史报告状态", "不可用");
                    return;
                }
                GUILayout.Label(_guiLastRunLoading ? "正在加载报告详情…" : "报告详情未能加载，可重新加载或打开报告目录。", EditorStyles.wordWrappedMiniLabel);
                if (!string.IsNullOrEmpty(_guiHistoryNotice)) EditorGUILayout.HelpBox(_guiHistoryNotice, MessageType.Warning);
                return;
            }
            DrawStepHeader();
            using var scroll = new EditorGUILayout.ScrollViewScope(_detailScroll, false, true);
            _detailScroll = scroll.scrollPosition;
            DrawInputParameters("run:" + SuiteHistoryIdentity(record.suite) + ":" + item.runId,
                (record.request.native ? "已接受 Selection 输入" : "冻结 Case 输入", record.request.parametersJson, "无参数", "本次运行输入"));
            var groupIds = new HashSet<string>((_guiHistoryRequest.publicGroups ?? Array.Empty<PublicStepMembership>())
                .SelectMany(row => row.groups).Where(group => group.branchPart == null).Select(group => group.nodeId), StringComparer.Ordinal);
            foreach (string preparation in _guiHistory.prepare.Where(value => !groupIds.Any(id => value.StartsWith(id + ": ", StringComparison.Ordinal))))
                EditorGUILayout.LabelField("准备入口（本次记录）", preparation, EditorStyles.wordWrappedMiniLabel);
            foreach (var phase in (_guiLastRunSteps ?? Array.Empty<LastRunStepDisplay>()).GroupBy(display => display.phase))
            {
                string phaseKey = RunPhaseKey(item.runId, item.caseId, phase.Key);
                var steps = phase.ToArray();
                if (!DrawStepGroup(phaseKey, PhaseTitle(phase.Key) + " · " + steps.Count(display => display.step != null) + " 个步骤记录")) continue;
                DrawHistorySteps(steps, 0, steps.Length, phaseKey, 0);
            }
            if (SuiteFoldout("last-outcomes", "清理、证据与运行标识"))
            {
                DrawIdentity("业务 / 清理 / 证据 / 报告", item.businessOutcome + " / " + item.cleanupOutcome + " / " + item.evidenceOutcome + " / " + item.reportOutcome);
                DrawIdentity("Run ID", item.runId);
                DrawIdentity("Operation ID", record.suite.operationId);
                DrawIdentity("Plan Hash", record.suite.planHash);
            }
        }

        private void DrawHistorySteps(LastRunStepDisplay[] steps, int first, int end, string phaseKey,
            int depth, PublicGroupGuide guide = null)
        {
            for (int index = first; index < end;)
            {
                var display = steps[index];
                var groups = display.groups;
                if (groups == null || groups.Length <= depth)
                {
                    if (display.step != null) DrawHistoryStep(display, depth, guide);
                    index++;
                    continue;
                }

                // Group only adjacent records so repeated loop occurrences keep their recorded order.
                PublicStepGroup group = groups[depth];
                int next = index + 1;
                while (next < end && steps[next].groups is { } membership && membership.Length > depth
                    && membership[depth].nodeId == group.nodeId && membership[depth].branchPart == group.branchPart) next++;
                string key = "history-group:" + phaseKey + ":" + (display.step?.id ?? display.branchNodeId) + ":" + group.nodeId;
                bool expanded;
                if (group.branchPart == "else")
                {
                    DrawElseLabel(depth);
                    expanded = true;
                }
                else if (group.branchPart == "if")
                    expanded = DrawStepGroup(key, "条件分支", group.nodeId, depth, treeIndent: true,
                        pending: _guiHistory.evaluatedPredicates?.Contains(group.nodeId) == false);
                else
                {
                    string planKey = PlanPublicGroupKey(_guiRunId, group.nodeId);
                    bool defaultExpanded = _publicGroupExpansionOverrides.TryGetValue(planKey, out bool manual)
                        ? manual
                        : Array.FindIndex(steps, index, next - index, row => IsFailedResult(row.step?.outcome)) >= 0;
                    var observation = new PublicGroupObservation();
                    for (int member = index; member < next; member++)
                    {
                        var step = steps[member].step;
                        if (step == null) continue;
                        observation.Add(PublicGroupStepState(step.outcome, step.cleanupState, step.startedAtUtcMs),
                            step.startedAtUtcMs, step.finishedAtUtcMs);
                    }
                    expanded = DrawRunPublicGroup(key, group, depth, guide, defaultExpanded, observation.State("未知"), observation);
                }
                if (expanded)
                {
                    var childGuide = new PublicGroupGuide(depth);
                    DrawHistorySteps(steps, index, next, phaseKey, depth + 1, childGuide);
                    childGuide.Finish(this, key);
                }
                index = next;
            }
        }

        private void DrawHistoryStep(LastRunStepDisplay display, int depth, PublicGroupGuide guide)
        {
            var step = display.step;
            DrawStepRow(step.id, display.name, display.state, display.elapsed, display.timeout, icon: ResultIcon(step.outcome),
                subtitle: step.subtitle, previewDepth: depth, guide: guide);
            if (_selectedWorkspaceStep != step.id) return;
            DrawPublicGroupDetails(display.groups?.Where(group => group.branchPart == null).ToArray(), history: _guiHistory);
            DrawIdentity("Instance ID", step.id);
            DrawIdentity("Node ID", step.nodeId);
            DrawIdentity("清理结果", Recorded(step.cleanupState));
            DrawIdentity("执行开始", TimestampText(step.startedAtUtcMs));
            DrawIdentity("清理开始", TimestampText(step.cleanupStartedAtUtcMs));
            DrawIdentity("完成时间", TimestampText(step.finishedAtUtcMs));
            if (!string.IsNullOrEmpty(step.arguments)) DrawValue("原始参数", step.arguments);
            if (!string.IsNullOrEmpty(step.errorCode) || !string.IsNullOrEmpty(step.errorDiagnostic))
                DrawValue("步骤错误", step.errorCode + "\n" + step.detail + "\n" + step.errorDiagnostic);
            DrawStepEvidence(step.checkpointJson, step.boundInputsJson, step.boundInputSourcesJson);
        }

        internal static string CaseOutcomeText(FlowStepSuiteCaseResult item) => RunNodeStatus(item?.status, item?.expectedFailureMatched == true);
        private static string OutcomeText(string status) => status switch {
            "Succeeded" => "通过", "SucceededWithWarnings" => "通过（有警告）", "Failed" => "失败",
            "Aborted" => "已中止", "Canceled" => "已取消", "TimedOut" => "已超时", "Skipped" => "已跳过",
            "Running" => "运行中", "NotRun" => "未执行", _ => status ?? "未知"
        };
    }
}
