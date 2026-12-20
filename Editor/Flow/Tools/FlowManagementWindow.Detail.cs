using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        private enum DetailContent { Definition, Execution, Record }
        [SerializeField] private DetailContent _detailContent;
        private DetailContent _guiDetailContent;
        private string _guiDetailTarget;
        private long _detailSelectionGeneration;
        [NonSerialized] private FlowExecutionService.CurrentSnapshot _pinnedExecution, _guiPinnedExecution;
        private readonly Dictionary<string, FlowLastRunRecord> _retainedRuns = new(StringComparer.Ordinal);
        private DetailChoice[] _guiDetailChoices = Array.Empty<DetailChoice>();

        internal sealed class DetailChoice
        {
            internal string key, label, definitionKey, caseId;
            internal FlowExecutionService.CurrentSnapshot snapshot;
            internal FlowStepSuiteCaseResult item;
            internal FlowLastRunRecord record;
        }

        internal string DetailTarget => _detailContent == DetailContent.Definition ? "definition:" + _sourceDetailKey
            : "run:" + _inspectedSuiteKey + ":" + (_selectedLastRun?.Result.caseInstanceId ?? SelectedExecutionItem()?.caseInstanceId) + ":" + _inspectedRunId;

        private FlowStepSuiteCaseResult SelectedExecutionItem() => _pinnedExecution?.suite?.caseRuns
            .FirstOrDefault(item => item.runId == _inspectedRunId);

        private CatalogRunOrigin DetailOrigin()
        {
            if (!string.IsNullOrEmpty(_sourceDetailKey))
            {
                var file = _sourceFiles.FirstOrDefault(entry => _sourceDetailKey.StartsWith(entry.sourcePath + "\n", StringComparison.Ordinal));
                var node = file == null ? null : CatalogTree(file).Children.FirstOrDefault(entry => entry.Key == _sourceDetailKey);
                return node?.SelectionId == null ? null : CreateRunOrigin(file.sourcePath, node.CaseId, node.SelectionId);
            }
            if (_selectedLastRun != null)
                return CreateRunOrigin(_selectedLastRun.sourcePath, _selectedLastRun.caseId, _selectedLastRun.selectionId);
            var item = SelectedExecutionItem();
            return item == null ? null : RuntimeOrigin(_pinnedExecution, item);
        }

        private string DetailSelectionKey()
        {
            var origin = DetailOrigin();
            return origin == null ? null : FlowLastRunCache.SelectionKey(FlowProjectRoot, origin.sourcePath, origin.caseId, origin.selectionId);
        }

        private string DefinitionTarget(out string caseId)
        {
            caseId = _inspectedCaseId;
            if (!string.IsNullOrEmpty(_sourceDetailKey)) return _sourceDetailKey;
            var origin = DetailOrigin();
            var file = origin == null ? null : _sourceFiles.FirstOrDefault(entry => SameSource(entry.sourcePath, origin.sourcePath));
            if (file == null) return null;
            caseId = origin.caseId;
            var node = CatalogTree(file).Children.FirstOrDefault(entry => entry.CaseId == origin.caseId && entry.SelectionId == origin.selectionId);
            return node?.InspectKey;
        }

        internal DetailChoice[] DetailChoices()
        {
            var choices = new List<DetailChoice>();
            string definition = DefinitionTarget(out string caseId);
            if (definition != null) choices.Add(new DetailChoice { key = "definition", label = "用例定义", definitionKey = definition, caseId = caseId });
            string selectionKey = DetailSelectionKey();
            var origin = DetailOrigin();
            if (KnownSnapshot(Latest))
            {
                var item = origin == null ? Latest.suite?.caseRuns.FirstOrDefault(row => row.runId == _inspectedRunId)
                    : FindCatalogRun(Latest, _sourceFiles.FirstOrDefault(file => SameSource(file.sourcePath, origin.sourcePath))
                        ?? new FlowSourceCatalogFile { sourcePath = origin.sourcePath }, origin.caseId, origin.selectionId);
                if (item != null && item.finishedAtUtcMs == 0)
                    choices.Add(new DetailChoice { key = "run:" + CaseHistoryIdentity(Latest.suite, item),
                        label = "当前运行 · " + CaseOutcomeText(item), snapshot = Latest, item = item });
            }
            if (selectionKey != null)
            {
                _lastRunRecords.TryGetValue(selectionKey, out var latest);
                foreach (var record in _retainedRuns.Values.Where(record => record.selectionKey == selectionKey)
                    .OrderByDescending(record => record.Result.finishedAtUtcMs))
                    choices.Add(new DetailChoice { key = "run:" + CaseHistoryIdentity(record.suite, record.Result), record = record,
                        label = (ReferenceEquals(record, latest) ? "最近一次运行" : "运行记录") + " · "
                            + TimestampText(record.Result.startedAtUtcMs > 0 ? record.Result.startedAtUtcMs : record.Result.finishedAtUtcMs)
                            + " · " + CaseOutcomeText(record.Result) });
            }
            if (_detailContent != DetailContent.Definition && choices.All(choice => choice.key != DetailTarget))
            {
                if (_selectedLastRun != null) choices.Add(new DetailChoice { key = DetailTarget, label = "所选运行记录 · " + CaseOutcomeText(_selectedLastRun.Result), record = _selectedLastRun });
                else if (SelectedExecutionItem() is { } selected) choices.Add(new DetailChoice { key = DetailTarget,
                    label = ExecutionRevoked(_pinnedExecution, Latest) ? "所选运行 · 已停止（保留快照）" : "所选运行 · 已保留快照",
                    snapshot = _pinnedExecution, item = selected });
            }
            return choices.GroupBy(choice => choice.key, StringComparer.Ordinal).Select(group => group.First()).ToArray();
        }

        internal void ChooseDetail(string key)
        {
            var choice = DetailChoices().FirstOrDefault(item => item.key == key);
            if (choice != null) SelectDetailChoice(choice);
        }

        private void ResetDetailExpansion()
        {
            _detailScroll = Vector2.zero;
            _selectedWorkspaceStep = "";
            SelectedHistoryStep = "";
            _expandedInputGroups.Clear();
            _expandedPrepareRules.Clear();
            _expandedPublicGroupReferences.Clear();
            _publicGroupExpansionOverrides.Clear();
            _expandedSuiteItems.Clear();
            _collapsedPlanGroups.Clear();
            _taskDetails = false;
        }

        private void SelectDetailChoice(DetailChoice choice)
        {
            ShowDetailPane();
            _followCurrent = false;
            ++_detailSelectionGeneration;
            ResetDetailExpansion();
            if (choice.definitionKey != null)
            {
                InvalidateHistory();
                _selectedLastRun = null;
                _detailContent = DetailContent.Definition;
                _sourceDetailKey = choice.definitionKey;
                _inspectedCaseId = choice.caseId;
                _inspectedRunId = "";
                _pinnedExecution = null;
            }
            else if (choice.record != null) SelectRunRecord(choice.record);
            else if (choice.item != null) SelectExecution(choice.snapshot, choice.item);
            Repaint();
        }

        private void SelectExecution(FlowExecutionService.CurrentSnapshot snapshot, FlowStepSuiteCaseResult item)
        {
            InvalidateHistory();
            _selectedLastRun = null;
            _detailContent = DetailContent.Execution;
            _inspectedRunId = item.runId;
            _inspectedSuiteKey = SuiteHistoryIdentity(snapshot.suite);
            _pinnedExecution = snapshot;
            if (IsCompletedLastRun(item) && _retainedRuns.TryGetValue(CaseHistoryIdentity(snapshot.suite, item), out var record))
                SelectRunRecord(record);
        }

        private void SelectRunRecord(FlowLastRunRecord record, int reportTimeoutMs = 0)
        {
            if (_detailContent == DetailContent.Definition || _inspectedRunId != record.Result.runId
                || _inspectedSuiteKey != SuiteHistoryIdentity(record.suite)) ResetDetailExpansion();
            _detailContent = DetailContent.Record;
            _selectedLastRun = record;
            _inspectedRunId = record.Result.runId;
            _inspectedSuiteKey = SuiteHistoryIdentity(record.suite);
            if (record.request == null && record.unavailableReason == null && _inspectedSuiteKey == SuiteHistoryIdentity(Latest?.suite))
                PrepareLastRunDeclaration(record, Latest, FlowProjectRoot);
            _lastRunNotice = record.unavailableReason ?? "";
            if (record.request != null && (_historyRequest?.key != record.request.key || _historyRequest?.sha256 != record.request.sha256))
                _ = LoadLastRunHistoryAsync(record, reportTimeoutMs > 0 ? reportTimeoutMs : HistoryReadTimeoutMs);
            else if (record.request == null) InvalidateHistory();
            Repaint();
        }

        private void SelectCatalogDefault()
        {
            var origin = DetailOrigin();
            var file = origin == null ? null : _sourceFiles.FirstOrDefault(entry => SameSource(entry.sourcePath, origin.sourcePath));
            var item = file == null ? null : FindCatalogRun(Latest, file, origin.caseId, origin.selectionId);
            if (item != null) SelectExecution(Latest, item);
            else RequestLastRunSelection(selectLatest: true);
        }

        private void UpdatePinnedExecution(FlowExecutionService.CurrentSnapshot snapshot)
        {
            if (_detailContent == DetailContent.Definition || _inspectedSuiteKey != SuiteHistoryIdentity(snapshot.suite)) return;
            if (snapshot.suite == null && snapshot.run?.runId == _inspectedRunId)
            { _pinnedExecution = snapshot; return; }
            var item = snapshot.suite?.caseRuns.FirstOrDefault(row => row.runId == _inspectedRunId);
            if (item == null) return;
            bool matchingRun = snapshot.run?.runId == _inspectedRunId;
            _pinnedExecution = new FlowExecutionService.CurrentSnapshot {
                initialized = snapshot.initialized, busy = snapshot.busy, suite = snapshot.suite, acceptedPlan = snapshot.acceptedPlan,
                observedAtUtcMs = matchingRun ? snapshot.observedAtUtcMs : _pinnedExecution?.observedAtUtcMs ?? 0,
                flowReset = snapshot.flowReset,
                run = matchingRun ? snapshot.run : _pinnedExecution?.run,
                occurrences = matchingRun ? snapshot.occurrences : _pinnedExecution?.occurrences,
                control = matchingRun ? snapshot.control : _pinnedExecution?.control
            };
            if (IsCompletedLastRun(item) && _retainedRuns.TryGetValue(CaseHistoryIdentity(snapshot.suite, item), out var record)
                && !ReferenceEquals(record, _selectedLastRun)) SelectRunRecord(record);
        }

        private static bool ExecutionRevoked(FlowExecutionService.CurrentSnapshot retained, FlowExecutionService.CurrentSnapshot current) =>
            retained?.flowReset != null && current?.flowReset != null
            && (retained.flowReset.serviceLifecycleId != current.flowReset.serviceLifecycleId
                || retained.flowReset.generation != current.flowReset.generation);

        private bool LiveDetailExecution => _guiPriorityExecution && _gui?.run?.terminal == false
            && _gui.run.runId == _guiRunId && _guiPinnedExecution?.run?.runId == _guiRunId
            && SuiteHistoryIdentity(_gui.suite) == _guiSuiteKey;

        private static bool ActiveStepRecord(FlowStepRecord record) => record?.finishedAtUtcMs == 0
            && (record.stage == "Executing" || record.stage == "Cleaning" || record.stage == "ResourceCleaning");

        private string DetailStepState(FlowStepRecord record) => !LiveDetailExecution && ActiveStepRecord(record)
            ? ExecutionRevoked(_guiPinnedExecution, _gui) ? "已停止（保留快照）" : "状态未知（保留快照）"
            : StepState(record);

        private ProgressIcon DetailStepIcon(FlowStepRecord record) => !LiveDetailExecution && ActiveStepRecord(record)
            ? ExecutionRevoked(_guiPinnedExecution, _gui) ? ProgressIcon.Canceled : ProgressIcon.Unknown
            : StepIcon(record);

        private void GetDetailStepTiming(FlowStepRecord record, out GUIContent duration) =>
            GetStepTiming(record, out _, out duration,
                LiveDetailExecution ? _guiNow : _guiPinnedExecution?.observedAtUtcMs ?? 0, LiveDetailExecution);

        internal GenericMenu CreateDetailMenu()
        {
            var menu = new GenericMenu();
            foreach (var choice in _guiDetailChoices.Length > 0 ? _guiDetailChoices : DetailChoices())
            {
                var frozen = choice;
                menu.AddItem(new GUIContent(choice.label.Replace('/', '／')), choice.key == (_guiDetailContent == DetailContent.Definition ? "definition" : _guiDetailTarget),
                    () => SelectDetailChoice(frozen));
            }
            return menu;
        }

        private void DrawDetailSelector()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            var definition = _guiDetailChoices.FirstOrDefault(choice => choice.definitionKey != null);
            bool viewingDefinition = _guiDetailContent == DetailContent.Definition;
            if (definition != null || viewingDefinition)
            {
                if (GUILayout.Toggle(viewingDefinition, "用例定义", EditorStyles.toolbarButton, GUILayout.Width(66)) && !viewingDefinition && definition != null)
                { SelectDetailChoice(definition); GUIUtility.ExitGUI(); }
                if (viewingDefinition) DrawTabUnderline(GUILayoutUtility.GetLastRect());
            }
            string key = _guiDetailContent == DetailContent.Definition ? "definition" : _guiDetailTarget;
            string label = _guiDetailChoices.FirstOrDefault(choice => choice.key == key)?.label
                ?? (_guiDetailContent == DetailContent.Definition ? "用例定义" : "所选运行记录暂不可用");
            bool hasRecords = _guiDetailChoices.Any(choice => choice.item != null || choice.record != null);
            using (new EditorGUI.DisabledScope(!hasRecords && definition == null))
            {
                string selector = viewingDefinition || !hasRecords ? "运行记录" : label;
                if (GUILayout.Button(new GUIContent(selector, label),
                    EditorStyles.toolbarDropDown, GUILayout.MinWidth(0), GUILayout.ExpandWidth(true)))
                    CreateDetailMenu().ShowAsContext();
                if (!viewingDefinition) DrawTabUnderline(GUILayoutUtility.GetLastRect());
                Observe("查看选择器", GUI.enabled.ToString());
            }
            Observe("查看内容", label);
            Observe("查看目标", key);
            if (_guiDetailContent != DetailContent.Definition)
            {
                var record = _guiLastRun;
                if (record != null)
                    using (new EditorGUI.DisabledScope(_guiLastRunLoading))
                    {
                        if (GUILayout.Button("重新加载", EditorStyles.toolbarButton, GUILayout.Width(64))) ReloadSelectedRunRecord();
                        Observe("重新加载", GUI.enabled.ToString());
                    }
                string directory = record?.Result.reportDirectory
                    ?? _guiPinnedExecution?.suite?.caseRuns.FirstOrDefault(item => item.runId == _guiRunId)?.reportDirectory;
                if (!string.IsNullOrEmpty(directory))
                {
                    if (GUILayout.Button(new GUIContent("用例报告目录", "定位当前所选用例记录的报告目录。"), EditorStyles.toolbarButton, GUILayout.Width(88))) EditorUtility.RevealInFinder(Path.GetFullPath(directory));
                    Observe("用例报告目录", GUI.enabled.ToString());
                }
                if (record != null)
                {
                    if (GUILayout.Button("复制结果", EditorStyles.toolbarButton, GUILayout.Width(64)))
                        EditorGUIUtility.systemCopyBuffer = ResultClipboardJson(CatalogNodePath(record.sourcePath, record.caseId, record.selectionId),
                            new FlowExecutionService.CurrentSnapshot { initialized = true, suite = record.suite }, new[] { record.Result }, false);
                    Observe("复制结果", GUI.enabled.ToString());
                }
            }
            EditorGUILayout.EndHorizontal();
        }

        private void ReloadSelectedRunRecord()
        {
            if (InspectPriorityExecution(Latest)) return;
            if (_selectedLastRun == null) return;
            if (_selectedLastRun.request == null && _inspectedSuiteKey == SuiteHistoryIdentity(Latest?.suite))
            { _selectedLastRun.unavailableReason = null; PrepareLastRunDeclaration(_selectedLastRun, Latest, FlowProjectRoot); }
            if (_selectedLastRun.request != null) _ = LoadLastRunHistoryAsync(_selectedLastRun, HistoryReadTimeoutMs);
        }

        private static string RunPhaseKey(string runId, string caseId, string phase) => "run-phase:" + runId + ":" + caseId + ":" + phase.ToLowerInvariant();
    }
}
