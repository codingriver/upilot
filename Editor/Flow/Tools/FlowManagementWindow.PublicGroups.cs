using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow
    {
        [Serializable] internal sealed class PublicStepGroup
        {
            internal string nodeId, sourcePath;
            [System.Runtime.Serialization.OptionalField] internal string branchPart;
            [System.Runtime.Serialization.OptionalField] internal long worstCaseMs;
            [NonSerialized] internal FlowSequence sequence;
            [NonSerialized] internal string previewLocation;
        }

        [Serializable] internal sealed class PublicStepMembership
        {
            internal string nodeId;
            internal PublicStepGroup[] groups;
        }

        private Dictionary<string, PublicStepGroup[]> _displayedPublicGroups = new(StringComparer.Ordinal);
        private readonly Dictionary<string, PublicGroupObservation> _observedPublicGroups = new(StringComparer.Ordinal);
        private GUIStyle _publicGroupLabelStyle, _omittedTitleStyle;
        private static Color OmittedRowColor => EditorGUIUtility.isProSkin
            ? (Color)new Color32(160, 160, 160, 255) : new Color32(96, 96, 96, 255);

        internal Func<string, CancellationToken, Task<(string Path, FlowSourcePreviewStep[] Steps)>> ReadPublicGroupPreview =
            FlowExecutionService.ReadStepGroupPreviewAsync;
        private readonly HashSet<string> _expandedPublicGroupReferences = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _publicGroupExpansionOverrides = new(StringComparer.Ordinal);
        private readonly Dictionary<string, PublicGroupPreview> _publicGroupPreviews = new(StringComparer.Ordinal);
        private Dictionary<string, PublicGroupPreview> _guiPublicGroupPreviews = new(StringComparer.Ordinal);
        private CancellationTokenSource _publicGroupPreviewOwner;
        private bool _publicGroupPreviewsChanged;

        private sealed class PublicGroupPreview
        {
            internal string Path, Error;
            internal FlowSourcePreviewStep[] Steps;
        }

        private void CapturePublicGroupPreviewGui()
        {
            if (!_publicGroupPreviewsChanged) return;
            _guiPublicGroupPreviews = new Dictionary<string, PublicGroupPreview>(_publicGroupPreviews, StringComparer.Ordinal);
            _publicGroupPreviewsChanged = false;
        }

        private void ClearPublicGroupPreviews()
        {
            var owner = _publicGroupPreviewOwner;
            _publicGroupPreviewOwner = null;
            owner?.Cancel();
            owner?.Dispose();
            _expandedPublicGroupReferences.Clear();
            _publicGroupPreviews.Clear();
            _publicGroupPreviewsChanged = true;
        }

        private async Task LoadPublicGroupPreviewAsync(string path)
        {
            if (_publicGroupPreviews.ContainsKey(path)) return;
            var owner = _publicGroupPreviewOwner ??= new CancellationTokenSource();
            _publicGroupPreviews.Add(path, null);
            _publicGroupPreviewsChanged = true;
            PublicGroupPreview preview;
            try
            {
                var result = await ReadPublicGroupPreview(path, owner.Token);
                preview = new PublicGroupPreview { Path = result.Path, Steps = result.Steps };
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (!ReferenceEquals(owner, _publicGroupPreviewOwner) || this == null) return;
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.Preview", "读取公共组：" + path, error);
                preview = new PublicGroupPreview { Error = error.Message };
            }
            if (!ReferenceEquals(owner, _publicGroupPreviewOwner) || this == null) return;
            _publicGroupPreviews[path] = preview;
            _publicGroupPreviewsChanged = true;
            Repaint();
        }

        private sealed class PublicGroupGuide
        {
            internal readonly int ParentDepth;
            private Rect _pending;
            private float _branchBottom;

            internal PublicGroupGuide(int parentDepth) { ParentDepth = parentDepth; }

            internal void Add(Rect segment, float horizontalBottom)
            {
                // The next branch confirms that the previous segment continues down to it.
                if (_pending.height > 0f) EditorGUI.DrawRect(_pending, PreviewGuideColor);
                _pending = segment;
                _branchBottom = horizontalBottom;
            }

            internal void Finish(FlowManagementWindow window, string key)
            {
                if (_pending.height <= 0f) return;
                _pending.yMax = _branchBottom;
                EditorGUI.DrawRect(_pending, PreviewGuideColor);
                window.ObserveAt("public-group-guide-end:" + key, "", _pending);
            }
        }

        private static string PlanPublicGroupKey(string runId, string nodeId) => "run-group:" + runId + ":" + nodeId;

        private sealed class PublicGroupObservation
        {
            private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
            private long _elapsedMs;
            private bool _hasTiming, _missingTiming;

            internal void Add(string state, long startedAtUtcMs, long finishedAtUtcMs)
            {
                _counts.TryGetValue(state, out int count);
                _counts[state] = count + 1;
                if (startedAtUtcMs == 0 && state is ("未开始" or "未执行" or "已跳过" or "已停止")) return;
                if (!TryTimestamp(startedAtUtcMs, out _) || !TryTimestamp(finishedAtUtcMs, out _)
                    || finishedAtUtcMs < startedAtUtcMs)
                {
                    _missingTiming = true;
                    return;
                }
                _hasTiming = true;
                _elapsedMs += finishedAtUtcMs - startedAtUtcMs;
            }

            internal bool HasActiveStep => _counts.ContainsKey("运行中");

            internal string State(string fallback)
            {
                foreach (string state in PublicGroupResultOrder)
                    if (_counts.ContainsKey(state)) return state;
                return _counts.ContainsKey("未执行") ? "未执行" : fallback;
            }

            internal string StateDetails => string.Join(" · ", _counts.Select(pair => pair.Key + " " + pair.Value + " 步"));

            internal GUIContent Elapsed => new(_hasTiming && !_missingTiming ? FormatStepDuration(_elapsedMs) : "—",
                "组内步骤实际耗时合计，包含执行、等待 Poll 和步骤清理。"
                + (_missingTiming ? "\n部分步骤缺少可确认的起止时间。" : ""));
        }

        private static readonly string[] PublicGroupResultOrder = { "已超时", "已失败", "已停止", "有警告", "未知", "已执行", "已跳过" };

        private static string PublicGroupStepState(string outcome, string cleanupState, long startedAtUtcMs) =>
            cleanupState == "SkippedByImmediateStop" ? startedAtUtcMs > 0 ? "已停止" : "未执行" : outcome switch
            {
                "Succeeded" => "已执行",
                "SucceededWithWarnings" => "有警告",
                "Skipped" => "已跳过",
                "Failed" => "已失败",
                "TimedOut" => "已超时",
                "Canceled" => "已停止",
                "NotRun" => "未执行",
                _ => "未知"
            };

        private bool DrawRunPublicGroup(string key, PublicStepGroup group, int depth, PublicGroupGuide guide,
            bool defaultExpanded, string state, PublicGroupObservation observation, bool omitted = false, bool showBudget = true)
        {
            string path = group.sourcePath ?? "";
            bool expanded = _publicGroupExpansionOverrides.TryGetValue(key, out bool manual) ? manual : defaultExpanded;
            string details = observation?.StateDetails;
            bool hasBudget = showBudget && group.worstCaseMs > 0;
            string budget = hasBudget ? "预算 " + (group.worstCaseMs / 1000d).ToString("0.###", CultureInfo.InvariantCulture) + " s" : "—";
            if (DrawStepRow(key, PublicGroupName(path), state, observation?.Elapsed ?? PreviewDuration, budget,
                publicGroupPath: path, groupExpanded: expanded, previewDepth: depth, guide: guide, omitted: omitted,
                stateTooltip: string.IsNullOrEmpty(details) ? state : state + "\n组内步骤：" + details,
                timeoutTooltip: hasBudget ? "冻结计划中公共组单次引用的编译预算，仍受外层期限约束。" : null) != expanded)
            {
                _publicGroupExpansionOverrides[key] = !expanded;
                Repaint();
                GUIUtility.ExitGUI();
            }
            return expanded;
        }

        private PublicGroupPreview DrawPublicGroupReference(FlowSourcePreviewStep step, string location, int depth, string[] ancestors,
            PublicGroupGuide guide)
        {
            string path = step.stepGroupPath ?? "";
            string name = string.IsNullOrEmpty(path) ? DisplayTitle(step.nodeId, "公共组引用") : PublicGroupName(path);
            bool expanded = _expandedPublicGroupReferences.Contains(location);
            if (DrawStepRow(location, name, "公共组", PreviewDuration, "—", publicGroupPath: path, groupExpanded: expanded,
                previewDepth: depth, guide: guide) != expanded)
            {
                if (expanded) _expandedPublicGroupReferences.Remove(location);
                else
                {
                    _expandedPublicGroupReferences.Add(location);
                    if (path.Length > 0 && ancestors.Length < 64) _ = LoadPublicGroupPreviewAsync(path);
                }
                Repaint();
                GUIUtility.ExitGUI();
            }

            if (!expanded) return null;
            _guiPublicGroupPreviews.TryGetValue(path, out var preview);
            string error = path.Length == 0 ? "来源未记录，请刷新用例。"
                : ancestors.Length >= 64 ? "公共组嵌套超过 64 层。"
                : preview?.Error;
            if (error == null && preview != null && ancestors.Contains(preview.Path, StringComparer.OrdinalIgnoreCase))
                error = "循环引用：" + string.Join(" → ", ancestors.Concat(new[] { preview.Path }));
            if (error == null && preview?.Steps.Length > 0) return preview;

            string message = error != null ? (path.Length == 0 ? error : path + "\n" + error)
                : preview == null ? "正在读取公共组…" : "公共组没有步骤。";
            using (new EditorGUI.IndentLevelScope(Math.Min(depth + 1, 16)))
                EditorGUILayout.HelpBox(message, error != null ? MessageType.Error : MessageType.Info);
            Observe("public-group-message:" + location, message);
            return null;
        }

        private static bool IsPublicGroupSource(string source) => !string.IsNullOrEmpty(source)
            && source.IndexOf(".stepgroup.", StringComparison.OrdinalIgnoreCase) >= 0;

        internal static string PublicGroupName(string source)
        {
            string name = (source ?? "").Replace('\\', '/').Split('/').Last();
            int extension = name.IndexOf(".stepgroup.", StringComparison.OrdinalIgnoreCase);
            return extension < 0 ? name : name.Substring(0, extension);
        }

        internal static Dictionary<string, PublicStepGroup[]> PublicGroupMembership(FlowCase definition, string sourceMapJson,
            List<HistoryBranch> historyBranches = null)
        {
            var sources = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in FlowStepJsonCodec.ParseObject(sourceMapJson ?? "{}").Elements())
                sources[FlowSchemaApi.Name(field)] = FlowSchemaApi.Property(field, "sourcePath")?.Value;
            var result = new Dictionary<string, PublicStepGroup[]>(StringComparer.Ordinal);
            string phase = "Normal";
            int actionIndex = 0;
            void Visit(FlowNode node, PublicStepGroup[] groups)
            {
                if (node == null) return;
                if (node is FlowSequence sequence && sources.TryGetValue(node.NodeId, out string source)
                    && IsPublicGroupSource(source) && groups.LastOrDefault(group => group.branchPart == null)?.sourcePath != source)
                    groups = groups.Concat(new[] { new PublicStepGroup {
                        nodeId = node.NodeId, sourcePath = source, sequence = sequence, worstCaseMs = sequence.WorstCaseMs } }).ToArray();
                if (historyBranches != null && node is FlowIf)
                {
                    historyBranches.Add(new HistoryBranch { nodeId = node.NodeId, phase = phase, actionIndex = actionIndex });
                    groups = groups.Append(new PublicStepGroup { nodeId = node.NodeId, branchPart = "if" }).ToArray();
                }
                if (node is FlowAction) actionIndex++;
                result[node.NodeId] = groups;
                if (node is FlowSequence children) foreach (var child in children.Children) Visit(child, groups);
                else if (node is FlowIf branch)
                {
                    Visit(branch.Then, groups);
                    if (branch.Else != null)
                        Visit(branch.Else, historyBranches == null ? groups
                            : groups.Append(new PublicStepGroup { nodeId = branch.NodeId, branchPart = "else" }).ToArray());
                }
                else if (node is FlowBoundedLoop loop) { Visit(loop.Probe, groups); Visit(loop.Body, groups); }
            }
            Visit(definition.Normal, Array.Empty<PublicStepGroup>());
            phase = "Finally";
            Visit(definition.Finally, Array.Empty<PublicStepGroup>());
            return result;
        }

        private static string PublicGroupSuffix(PublicStepGroup[] groups) => groups?.Length > 0
            ? "（公共组：" + string.Join(" / ", groups.Select(group => PublicGroupName(group.sourcePath))) + "）" : "";

        private void DrawPublicGroupDetails(PublicStepGroup[] groups, FlowExecutionService.CurrentSnapshot observation = null,
            HistorySummary history = null)
        {
            foreach (var group in groups ?? Array.Empty<PublicStepGroup>())
            {
                DrawValue("所属公共组", PublicGroupName(group.sourcePath));
                DrawValue("公共组节点", group.nodeId);
                DrawValue("公共组来源", group.sourcePath);
                if (GUILayout.Button("打开公共组源文件", EditorStyles.miniButton)) OpenCatalogSource(group.sourcePath, 1);
                if (history == null && group.sequence != null) DrawPrepareDetails(group.sequence, observation, readable: true);
                else if (history != null)
                    foreach (var preparation in history.prepareDetails.Where(item => item.sequenceId == group.nodeId))
                    {
                        EditorGUILayout.LabelField("准备入口（本次记录）", preparation.description, EditorStyles.wordWrappedMiniLabel);
                        Observe("准备入口（本次记录）", preparation.description);
                    }
            }
        }

        private void DrawPrepareDetails(FlowSequence sequence, FlowExecutionService.CurrentSnapshot observation, bool readable = false)
        {
            if (!sequence.Children.OfType<FlowAction>().Any(action => action.Prepare != "")) return;
            string key = "plan:" + _guiRunId + ":" + sequence.NodeId;
            var choice = observation?.control?.PrepareSelections.FirstOrDefault(item => item.nodeId == sequence.NodeId);
            string preparation = observation == null ? "待判定（计划预览）" : "尚无可确认的判定记录";
            string Title(FlowNode node) => readable && node is FlowAction action ? DisplayTitle(action.Subtitle, action.StepId) : node.NodeId;
            if (choice != null)
            {
                int entry = sequence.PrepareEntry(choice.selected);
                preparation = (choice.selected == 0 ? "无匹配" : "命中 " + Title(sequence.Children[choice.selected - 1]))
                    + " → " + (entry == sequence.Children.Count ? readable ? "组结束" : "$end" : Title(sequence.Children[entry]));
            }
            EditorGUILayout.LabelField("准备入口", preparation, EditorStyles.wordWrappedMiniLabel);
            Observe("prepare:" + sequence.NodeId, preparation);
            if (!DrawPrepareRuleToggle(key)) return;
            foreach (var candidate in sequence.Children.OfType<FlowAction>().Where(item => item.Prepare != ""))
            {
                string rule = DisplayTitle(candidate.Subtitle, candidate.StepId) + " [" + candidate.NodeId + "] → " + candidate.OnMatchStartAt
                    + (candidate.Prepare == "check" ? " · 仅检查" : " · 可省略的准备步骤");
                EditorGUILayout.LabelField(rule, EditorStyles.wordWrappedMiniLabel);
                Observe("prepare-rule:" + candidate.NodeId, rule);
            }
        }

        private static void DrawPublicGroupIcon(Rect rect, bool omitted)
        {
            if (Event.current.type != EventType.Repaint) return;

            float x = Mathf.Floor(rect.center.x) - 5;
            float y = Mathf.Floor(rect.center.y) - 5;
            Color color = omitted ? OmittedRowColor : EditorGUIUtility.isProSkin ? new Color(.60f, .73f, .86f) : new Color(.24f, .40f, .56f);
            // Back square. Leave a gap where the front square overlaps it.
            Edge(x, y, 8, 1);
            Edge(x, y + 1, 1, 7);
            Edge(x + 7, y + 1, 1, 2);
            Edge(x + 1, y + 7, 2, 1);
            // Front square.
            Edge(x + 3, y + 3, 8, 1);
            Edge(x + 3, y + 4, 1, 6);
            Edge(x + 10, y + 4, 1, 6);
            Edge(x + 3, y + 10, 8, 1);

            void Edge(float left, float top, int width, int height)
            {
                if (!omitted) { EditorGUI.DrawRect(new Rect(left, top, width, height), color); return; }
                int length = Math.Max(width, height);
                for (int offset = 0; offset < length; offset += 4)
                {
                    int dash = Math.Min(2, length - offset);
                    EditorGUI.DrawRect(width > 1 ? new Rect(left + offset, top, dash, 1)
                        : new Rect(left, top + offset, 1, dash), color);
                }
            }
        }

        private void DrawPublicStepLabel(Rect rect, string title, string suffix, string tooltip, GUIStyle titleStyle)
        {
            if (string.IsNullOrEmpty(suffix)) { DrawStepLabel(rect, title, tooltip, titleStyle); return; }
            _publicGroupLabelStyle ??= new GUIStyle(EditorStyles.miniLabel) { clipping = TextClipping.Clip, wordWrap = false, richText = false };
            var color = EditorStyles.label.normal.textColor;
            color.a *= .65f;
            _publicGroupLabelStyle.normal.textColor = color;
            float suffixWidth = Mathf.Min(_publicGroupLabelStyle.CalcSize(new GUIContent(suffix)).x, rect.width * .5f);
            float titleWidth = Mathf.Min(titleStyle.CalcSize(new GUIContent(title)).x, Mathf.Max(0, rect.width - suffixWidth));
            DrawStepLabel(new Rect(rect.x, rect.y, titleWidth, rect.height), title, tooltip, titleStyle);
            DrawStepLabel(new Rect(rect.x + titleWidth, rect.y, suffixWidth, rect.height), suffix, tooltip, _publicGroupLabelStyle);
        }
    }
}
