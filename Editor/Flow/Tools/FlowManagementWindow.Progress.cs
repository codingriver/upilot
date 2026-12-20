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
        // Read-only presentation of existing run records, never execution or service state.
        internal enum ProgressIcon { NotRun, Running, Passed, Warning, Failed, Canceled, Skipped, Partial, Unknown }

        internal sealed class CatalogProgress
        {
            internal int? CatalogTotal;
            internal int Total, Completed, Passed, Failed, Skipped, Canceled;
            internal ProgressIcon Icon;
            internal string CountText, Tooltip, Scope;
            internal float Fraction => Total > 0 ? (float)Completed / Total : 0;
        }

        private readonly Dictionary<string, CatalogProgress> _catalogProgress = new(StringComparer.Ordinal);
        private FlowSourceCatalogFile[] _progressFiles = Array.Empty<FlowSourceCatalogFile>();
        private int _progressRevision, _capturedProgressRevision = -1;

        private void CaptureCatalogProgress(FlowExecutionService.CurrentSnapshot snapshot, FlowSourceCatalogFile[] files)
        {
            if (_capturedProgressRevision == _progressRevision && _progressFiles.SequenceEqual(files)) return;
            _capturedProgressRevision = _progressRevision; _progressFiles = files;
            _catalogProgress.Clear();
            // Resolve provenance and index rows once per sample, not once per file or tree row.
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string SourceKey(string source)
            {
                if (string.IsNullOrEmpty(source)) return "";
                if (source.StartsWith("csharp:", StringComparison.Ordinal)) return source;
                string path = AbsoluteSourceFilePath(projectRoot, source);
                return HistoryPathComparison == StringComparison.OrdinalIgnoreCase ? path.ToUpperInvariant() : path;
            }
            var candidates = files.Where(file => snapshot?.acceptedPlan != null
                && file.validation?.compiledPlan?.PlanHash == snapshot.acceptedPlan.PlanHash).Take(2).ToArray();
            var candidate = candidates.Length == 1 ? candidates[0] : null;
            var currentBySource = (KnownSnapshot(snapshot) && snapshot.suite != null
                ? snapshot.suite.caseRuns.Select(row => (Row: row, Origin: RuntimeOrigin(snapshot, row, candidate)))
                    .Where(item => item.Origin != null)
                : Enumerable.Empty<(FlowStepSuiteCaseResult Row, CatalogRunOrigin Origin)>())
                .ToLookup(item => SourceKey(item.Origin.sourcePath));
            var previousBySource = _lastRunRecords.Values.ToLookup(record => SourceKey(record.sourcePath));
            foreach (var file in files)
            {
                string source = SourceKey(file.sourcePath);
                var current = currentBySource[source].ToArray();
                var previous = previousBySource[source].ToArray();
                var currentCases = current.ToLookup(item => item.Origin.caseId, item => item.Row);
                var currentSelections = current.ToLookup(item => (item.Origin.caseId, item.Origin.selectionId), item => item.Row);
                var previousCases = previous.ToLookup(item => item.caseId, item => item.Result);
                var previousSelections = previous.ToLookup(item => (item.caseId, item.selectionId), item => item.Result);
                var tree = CatalogTree(file);
                bool InView(string caseId, string selectionId) => tree.Children.Any(child => child.CaseId == caseId
                    && (child.SourceLeaf || child.SelectionId == selectionId));
                foreach (var node in CatalogNodes(tree))
                {
                    bool root = node.Key == file.sourcePath;
                    var rows = root ? current.Where(item => InView(item.Origin.caseId, item.Origin.selectionId)).Select(item => item.Row) : node.SelectionId == null
                        ? currentCases[node.CaseId] : currentSelections[(node.CaseId, node.SelectionId)];
                    var oldRows = root ? previous.Where(item => InView(item.caseId, item.selectionId)).Select(item => item.Result) : node.SelectionId == null
                        ? previousCases[node.CaseId] : previousSelections[(node.CaseId, node.SelectionId)];
                    _catalogProgress[node.Key] = BuildCatalogProgress(file, node, snapshot, rows.ToArray(), oldRows.ToArray());
                }
            }
        }

        internal CatalogProgress CatalogNodeProgress(FlowSourceCatalogFile file, CatalogTreeNode node,
            FlowExecutionService.CurrentSnapshot snapshot)
        {
            bool root = node.Key == file.sourcePath;
            bool Matches(string caseId, string selectionId) => root ? node.Children.Any(child => child.CaseId == caseId
                && (child.SourceLeaf || child.SelectionId == selectionId)) : caseId == node.CaseId
                && (node.SelectionId == null || selectionId == node.SelectionId);
            var current = KnownSnapshot(snapshot) && snapshot.suite != null
                ? snapshot.suite.caseRuns.Select(row => (Row: row, Origin: RuntimeOrigin(snapshot, row, file)))
                    .Where(item => item.Origin != null && SameSource(item.Origin.sourcePath, file.sourcePath)
                        && Matches(item.Origin.caseId, item.Origin.selectionId)).Select(item => item.Row).ToArray()
                : Array.Empty<FlowStepSuiteCaseResult>();
            return BuildCatalogProgress(file, node, snapshot, current,
                _lastRunRecords.Values.Where(record => SameSource(record.sourcePath, file.sourcePath)
                    && Matches(record.caseId, record.selectionId)).Select(record => record.Result).ToArray());
        }

        private static CatalogProgress BuildCatalogProgress(FlowSourceCatalogFile file, CatalogTreeNode node,
            FlowExecutionService.CurrentSnapshot snapshot,
            FlowStepSuiteCaseResult[] current, FlowStepSuiteCaseResult[] previous)
        {
            // Definition counts are part of the cached tree, not a per-row scan of all definitions.
            int? catalogTotal = node.DefinitionCount;
            var rows = current;
            string scope = rows.Length > 0 ? "本次运行" : "暂无运行记录";
            if (rows.Length == 0 && KnownSnapshot(snapshot))
            {
                rows = previous;
                if (rows.Length > 0) scope = "上次记录";
            }
            string label = node.SelectionLeaf ? "1 个实例" : catalogTotal.HasValue ? catalogTotal + (node.SuiteRoot ? " 个执行项" : " 个用例")
                : file.csharpSource != null ? file.preview?.diagnostics.Any(item => item.severity == "error") == true ? "生成失败" : "待生成"
                : file.validationPending ? "读取中" : "数量未知";
            var result = SummarizeCatalogProgress(catalogTotal, rows, scope, label);
            if (snapshot != null && !KnownSnapshot(snapshot))
            { result.Icon = ProgressIcon.Unknown; result.Tooltip += "\n当前执行状态未知，未使用旧结果推断进度。"; }
            if (!catalogTotal.HasValue)
                result.Tooltip += file.validationPending ? "\n正在读取展示内容。"
                    : file.csharpSource != null ? "\n尚无可用 C# 展示计划；扫描或刷新会构建并轻量解析，失败时保留来源。"
                    : "\n没有可读取的用例定义数量；来源仍保留，运行时检查。";
            return result;
        }

        internal static CatalogProgress SummarizeCatalogProgress(int? catalogTotal, FlowStepSuiteCaseResult[] rows,
            string scope = "本次运行", string label = null)
        {
            bool Finished(FlowStepSuiteCaseResult row) => row.finishedAtUtcMs > 0 || row.status == "Skipped";
            var counts = FlowProgressProjection.Cases(rows);
            var result = new CatalogProgress {
                CatalogTotal = catalogTotal, Total = counts.total, Completed = counts.finished, Passed = counts.succeeded,
                Failed = counts.failed, Skipped = counts.skipped, Canceled = counts.canceled, Scope = scope
            };
            bool running = rows.Any(row => !Finished(row) && row.status == "Running");
            result.Icon = running ? ProgressIcon.Running : result.Failed > 0 ? ProgressIcon.Failed
                : result.Canceled > 0 ? ProgressIcon.Canceled
                : counts.warnings > 0 ? ProgressIcon.Warning
                : result.Total > 0 && result.Passed == result.Total ? ProgressIcon.Passed
                : result.Total > 0 && result.Skipped == result.Total ? ProgressIcon.Skipped
                : result.Completed > 0 ? ProgressIcon.Partial : ProgressIcon.NotRun;
            label ??= catalogTotal.HasValue ? catalogTotal + " 个用例" : "数量未知";
            result.CountText = label + (rows.Length == 0 ? "" : " · " + (scope == "上次记录" ? "上次实例 " : "实例 ")
                + result.Completed + "/" + result.Total);
            result.Tooltip = IconText(result.Icon) + "\n用例定义数：" + (catalogTotal?.ToString() ?? "未知")
                + "\n" + scope + (rows.Length > 0 ? "：实例已完成 " + result.Completed + "/" + result.Total : "")
                + "\n通过 " + result.Passed + "，失败 " + result.Failed + "，跳过 " + result.Skipped + "，取消 " + result.Canceled
                + (rows.Any(row => row.expectedFailureMatched) ? "\n其中符合预期 " + rows.Count(row => row.expectedFailureMatched) + "；原始错误保留在报告中。" : "")
                + "\n完成数包括失败、跳过和取消；完成不代表通过。";
            return result;
        }

        internal sealed class StepProgress
        {
            internal int Definitions, Generated, Completed, Failed, Skipped, Canceled;
            internal int? Total;
            internal string Text, Detail;
            internal ProgressIcon Icon;
            internal float Fraction => Total > 0 ? Mathf.Clamp01((float)Completed / Total.Value) : 0;
        }

        internal static StepProgress DescribeStepProgress(FlowCase definition, FlowStepRun run, FlowStepSuiteCaseResult summary = null)
        {
            var counts = FlowProgressProjection.Steps(definition, run, summary);
            bool variable = counts.variable;
            var result = new StepProgress {
                Definitions = counts.definitions, Generated = counts.generated, Completed = counts.finished,
                Total = counts.totalKnown ? counts.total : (int?)null,
                Failed = counts.failed, Skipped = counts.skipped, Canceled = counts.canceled,
                Icon = run == null ? ProgressIcon.NotRun : run.terminal ? ResultIcon(run.status) : ProgressIcon.Running
            };
            string units = variable ? "步骤实例" : "步骤";
            result.Text = run == null
                ? summary?.finishedAtUtcMs > 0 ? "用例已结束 · 步骤完成数请查看上次运行" : "步骤定义 " + result.Definitions + " · 源码预览"
                : units + "已完成 " + result.Completed + "/" + (result.Total?.ToString() ?? "待确定")
                    + (!result.Total.HasValue ? "（已生成 " + result.Generated + "）" : "")
                    + (!run.terminal && result.Total > 0 && result.Completed == result.Total ? " · 用例仍在收尾" : "");
            result.Detail = "Normal 与 Finally 合计；定义 " + result.Definitions + "，失败 " + result.Failed
                + "，跳过 " + result.Skipped + "，取消 " + result.Canceled
                + (variable ? "。条件／循环的实际实例总数在结束前不固定。" : "。完成数包含已结束的失败、跳过与取消步骤。")
                + (run?.terminal == true ? " 用例已结束，未执行的步骤不会补记为完成。" : "");
            if (run == null && summary?.finishedAtUtcMs > 0)
            {
                result.Total = null; result.Icon = ResultIcon(summary.status);
                result.Detail = "计划步骤定义 " + result.Definitions + "；当前快照没有此用例的步骤记录，可在上次运行中加载报告详情。";
            }
            return result;
        }

        private void DrawStepProgress(StepProgress progress)
        {
            Rect rect = EditorGUILayout.GetControlRect(false, 20, GUILayout.MinWidth(0), GUILayout.ExpandWidth(true));
            DrawProgressCircle(new Rect(rect.x, rect.y + 2, 16, 16), progress.Icon, progress.Fraction, progress.Detail);
            rect.xMin += 20;
            EditorGUI.ProgressBar(rect, progress.Fraction, progress.Text);
            GUI.Label(rect, new GUIContent("", progress.Detail));
            ObserveAt("步骤进度", progress.Text, rect);
            Rect detail = EditorGUILayout.GetControlRect(false, 18, GUILayout.MinWidth(0), GUILayout.ExpandWidth(true));
            GUI.Label(detail, new GUIContent(progress.Detail, progress.Detail), EditorStyles.miniLabel);
        }

        private static ProgressIcon ResultIcon(string status) => status switch {
            "Running" => ProgressIcon.Running, "Succeeded" => ProgressIcon.Passed, "SucceededWithWarnings" => ProgressIcon.Warning,
            "Failed" or "TimedOut" or "Aborted" => ProgressIcon.Failed, "Canceled" => ProgressIcon.Canceled,
            "Skipped" => ProgressIcon.Skipped, "NotRun" => ProgressIcon.NotRun, _ => ProgressIcon.Unknown
        };

        private static ProgressIcon StepIcon(FlowStepRecord row) => row == null || row.stage == "Pending" ? ProgressIcon.NotRun
            : row.stage == "Completed" || row.finishedAtUtcMs > 0 ? ResultIcon(row.outcome.ToString()) : ProgressIcon.Running;

        private static string IconText(ProgressIcon icon) => icon switch {
            ProgressIcon.NotRun => "尚未运行", ProgressIcon.Running => "运行中", ProgressIcon.Passed => "通过",
            ProgressIcon.Warning => "通过（有警告）", ProgressIcon.Failed => "失败／超时／中止", ProgressIcon.Canceled => "已取消",
            ProgressIcon.Skipped => "已跳过", ProgressIcon.Partial => "部分完成", _ => "状态未知"
        };

        private static void DrawProgressCircle(Rect rect, ProgressIcon icon, float fraction, string tooltip, bool omitted = false)
        {
            Color color = icon switch {
                ProgressIcon.Running => new Color(.25f, .65f, 1), ProgressIcon.Passed => new Color(.25f, .8f, .35f),
                ProgressIcon.Failed => new Color(1, .3f, .3f),
                ProgressIcon.Warning or ProgressIcon.Canceled or ProgressIcon.Partial => new Color(1, .7f, .2f),
                _ => new Color(.65f, .65f, .65f)
            };
            if (Event.current.type == EventType.Repaint)
            {
                Color previous = Handles.color;
                Handles.color = omitted ? OmittedRowColor : color;
                Vector3 center = rect.center;
                if (omitted)
                {
                    for (int angle = 0; angle < 360; angle += 60)
                        Handles.DrawWireArc(center, Vector3.forward, Quaternion.Euler(0, 0, angle) * Vector3.right, 34, 5);
                }
                else Handles.DrawWireDisc(center, Vector3.forward, 5);
                if (icon == ProgressIcon.Running || icon == ProgressIcon.Partial)
                {
                    if (fraction > 0) Handles.DrawSolidArc(center, Vector3.forward, Vector3.down, Mathf.Clamp01(fraction) * 360, 3.5f);
                    else if (icon == ProgressIcon.Running) Handles.DrawSolidDisc(center, Vector3.forward, 1.5f);
                }
                else if (icon == ProgressIcon.Passed)
                    Handles.DrawAAPolyLine(2, center + new Vector3(-3, 0), center + new Vector3(-1, 2), center + new Vector3(3, -2));
                else if (icon == ProgressIcon.Failed)
                {
                    Handles.DrawLine(center + new Vector3(-2, -2), center + new Vector3(2, 2));
                    Handles.DrawLine(center + new Vector3(-2, 2), center + new Vector3(2, -2));
                }
                else if (icon == ProgressIcon.Canceled || icon == ProgressIcon.Skipped)
                    Handles.DrawLine(center + Vector3.left * 3, center + Vector3.right * 3);
                else if (icon == ProgressIcon.Warning || icon == ProgressIcon.Unknown)
                { Handles.DrawLine(center + Vector3.up * 3, center); Handles.DrawSolidDisc(center + Vector3.down * 2, Vector3.forward, .7f); }
                Handles.color = previous;
            }
            GUI.Label(rect, new GUIContent("", tooltip));
        }

    }
}
