// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMonoHookWindow
    {
        private UnityEngine.Object _uiTarget;
        private int _uiScope;
        private bool _uiCaptureCalls = true, _uiSampleDeltas, _uiOnlyChanged, _uiIncludeUnknown = true, _uiStack, _uiPaused;
        private double _uiDuration = 30;
        private int _uiStackEvery = 1, _uiStackFrames = 16;
        private readonly HashSet<string> _uiProperties = new HashSet<string>(StringComparer.Ordinal) { "RectTransform.sizeDelta" };
        private string _uiDiagnosticId;
        private Vector2 _uiScroll;
        private List<UPilotMonoHookEvent> _uiView = new List<UPilotMonoHookEvent>();
        private long _uiAfterSequence, _uiExpanded = -1;
        private string _uiError;
        private bool _uiExporting;
        private string _uiPropertyGroup = "All", _uiSceneFilter = "";
        private int _uiDomainFilter;

        /// <summary>Navigation only. It never starts capture, changes global settings, or expands the live selection.</summary>
        public static void OpenUiProperties(UnityEngine.Object target)
        {
            var window = UPilotWindowPlacement.Open<UPilotMonoHookWindow>("UPilot 追踪器", new Vector2(650, 500));
            window._selectedTab = WindowTab.UiProperties;
            window._uiTarget = target;
            window.Repaint();
        }

        [MenuItem("GameObject/UPilot/追踪 UI 属性", false, 30)]
        private static void OpenSelectedUiProperties() => OpenUiProperties(Selection.activeGameObject);

        private void OnInspectorUpdate()
        {
            if (_selectedTab == WindowTab.UiProperties && !_uiPaused) Repaint();
        }

        private void DrawUiPropertiesTab()
        {
            _uiScroll = EditorGUILayout.BeginScrollView(_uiScroll);
            EditorGUILayout.HelpBox("开始时固定目标与属性。方法调用保留真实调用证据；差值采样没有调用栈，可能漏掉两次采样间的往返变化。关闭窗口不会停止采集。", MessageType.Info);
            _uiTarget = EditorGUILayout.ObjectField("目标", _uiTarget, typeof(UnityEngine.Object), true);
            if (GUILayout.Button("使用当前选择")) _uiTarget = Selection.activeGameObject;
            _uiScope = EditorGUILayout.Popup("范围", _uiScope, new[] { "当前对象", "当前子树（最多 128 对象）", "指定 Canvas 子树" });
            _uiDuration = EditorGUILayout.DoubleField("采集秒数（0–300）", _uiDuration);
            _uiCaptureCalls = EditorGUILayout.Toggle("托管调用", _uiCaptureCalls);
            _uiSampleDeltas = EditorGUILayout.Toggle("采样差值", _uiSampleDeltas);
            _uiOnlyChanged = EditorGUILayout.Toggle("仅已变化", _uiOnlyChanged);
            _uiIncludeUnknown = EditorGUILayout.Toggle("包含未知值", _uiIncludeUnknown);
            _uiStack = EditorGUILayout.Toggle("采集真实调用栈", _uiStack);
            if (_uiStack)
            {
                _uiStackFrames = EditorGUILayout.IntSlider("最多栈帧", _uiStackFrames, 1, 64);
                _uiStackEvery = EditorGUILayout.IntField("每 N 次调用采样", _uiStackEvery);
            }
            EditorGUILayout.LabelField("属性与当前入口能力", EditorStyles.boldLabel);
            var capabilities = UPilotUiTraceCatalog.Describe();
            var groups = new[] { "All" }.Concat(capabilities.Select(c => UiPropertyGroup(c.propertyName)).Distinct().OrderBy(g => g, StringComparer.Ordinal)).ToArray();
            _uiPropertyGroup = groups[EditorGUILayout.Popup("属性分组（目录/显示）", Math.Max(0, Array.IndexOf(groups, _uiPropertyGroup)), groups)];
            EditorGUILayout.LabelField("已勾选属性（含隐藏分组）", _uiProperties.Count.ToString());
            foreach (var capability in capabilities.Where(c => _uiPropertyGroup == "All" || UiPropertyGroup(c.propertyName) == _uiPropertyGroup))
            {
                bool selected = _uiProperties.Contains(capability.propertyName);
                bool next = EditorGUILayout.ToggleLeft(new GUIContent(capability.propertyName + (capability.managedCallSupported ? "  [托管调用 / 差值]" : "  [差值]"), capability.callReason), selected);
                if (next) _uiProperties.Add(capability.propertyName); else _uiProperties.Remove(capability.propertyName);
            }
            using (new EditorGUI.DisabledScope(_uiTarget == null))
                if (GUILayout.Button("开始临时诊断")) UiAction(() =>
                {
                    var result = _controller.StartUiDiagnostic(new UPilotUiTraceRequest { requestId = Guid.NewGuid().ToString("N"),
                        targetInstanceIds = new[] { UPilotEntityIds.ToWireId(_uiTarget) }, scope = new[] { "object", "subtree", "canvas" }[_uiScope],
                        propertyNames = _uiProperties.ToArray(), captureCalls = _uiCaptureCalls, sampleDeltas = _uiSampleDeltas,
                        durationSeconds = _uiDuration, onlyChanged = _uiOnlyChanged, includeUnknown = _uiIncludeUnknown,
                        captureStackTrace = _uiStack, stackTraceMaxFrames = _uiStackFrames, stackTraceSampleEveryN = _uiStackEvery });
                    _uiDiagnosticId = result.diagnosticSessionId; _uiAfterSequence = 0; _uiPaused = false;
                });
            if (!string.IsNullOrEmpty(_uiError)) EditorGUILayout.HelpBox(_uiError, MessageType.Error);
            var diagnostics = _controller.GetUiDiagnostics();
            if (diagnostics.Length > 0)
            {
                int selected = Array.FindIndex(diagnostics, d => d.diagnosticSessionId == _uiDiagnosticId);
                int next = EditorGUILayout.Popup("诊断记录", Math.Max(0, selected), diagnostics.Select(d => d.startedAtUtc + " · " + d.state + " · " + d.diagnosticSessionId.Substring(0, 8)).ToArray());
                if (selected != next) { _uiDiagnosticId = diagnostics[next].diagnosticSessionId; _uiAfterSequence = 0; _uiView.Clear(); }
                DrawUiDiagnostic(_controller.GetUiDiagnostic(_uiDiagnosticId));
            }
            EditorGUILayout.EndScrollView();
        }

        private void DrawUiDiagnostic(UPilotUiTraceSnapshot diagnostic)
        {
            EditorGUILayout.LabelField(diagnostic.state + " · " + diagnostic.reason + " · 剩余 " + diagnostic.remainingSeconds.ToString("F1") + "s", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("固定对象 " + diagnostic.targetCount + " · 已入缓冲 " + diagnostic.publishedEvents + " · 过滤/限流 " + diagnostic.rejectedEvents + " · 未释放句柄 " + diagnostic.retainedHandleCount);
            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(diagnostic.state != "capturing"))
                if (GUILayout.Button("停止")) UiAction(() => _controller.StopUiDiagnostic(diagnostic.diagnosticSessionId));
            _uiPaused = GUILayout.Toggle(_uiPaused, "暂停显示", "Button");
            if (GUILayout.Button("清空当前视图"))
            {
                _uiAfterSequence = UPilotMonoHookTelemetry.Snapshot(1).Select(e => e.sequence).DefaultIfEmpty(0).Max();
                _uiView.Clear();
            }
            using (new EditorGUI.DisabledScope(_uiExporting))
            if (GUILayout.Button(_uiExporting ? "正在导出…" : "导出仍保留的事件"))
            {
                string path = EditorUtility.SaveFilePanel("导出 UI 诊断", "", "ui-trace-" + diagnostic.diagnosticSessionId + ".json", "json");
                if (!string.IsNullOrEmpty(path)) _ = ExportUiTraceAsync(path, diagnostic.diagnosticSessionId);
            }
            EditorGUILayout.EndHorizontal();
            foreach (var coverage in diagnostic.coverage)
                EditorGUILayout.LabelField(new GUIContent(coverage.propertyName + " · " + coverage.callState + " · 差值 " + coverage.sampledDelta + " · 对象 " + coverage.targetCount, coverage.reason));
            EditorGUILayout.HelpBox("显示与导出仅包含共享缓冲仍保留的记录。共享丢弃计数：" + UPilotMonoHookTelemetry.DroppedCount + "；本次保留完整性未知。暂停显示不暂停采集，清空视图不清空共享缓冲。", MessageType.None);
            _uiDomainFilter = EditorGUILayout.Popup("显示对象域", _uiDomainFilter, new[] { "全部", "EditMode Scene", "PlayMode Scene", "Prefab Stage" });
            _uiSceneFilter = EditorGUILayout.TextField("显示场景/Prefab路径包含", _uiSceneFilter);
            EditorGUILayout.HelpBox("分组、对象域和路径筛选仅改变显示；不改变本次固定目标、采集参数或导出范围。", MessageType.None);
            if (!_uiPaused) _uiView = _controller.ExportUiDiagnostic(diagnostic.diagnosticSessionId).events.Where(e => e.sequence > _uiAfterSequence).ToList();
            foreach (var e in _uiView.Where(e => MatchesUiViewFilters(e, _uiPropertyGroup, _uiDomainFilter, _uiSceneFilter)))
            {
                string changed = e.valueChangedKnown ? e.valueChanged ? "已变化" : "同值调用" : "未知";
                if (GUILayout.Button(e.timestampUtc + " f" + e.frame + " · " + e.objectName + " · " + e.propertyName + " · " + e.observationSource + " · " + changed, EditorStyles.miniButton)) _uiExpanded = _uiExpanded == e.sequence ? -1 : e.sequence;
                EditorGUILayout.LabelField((e.beforeKnown ? e.beforeValue : "?") + " → 请求 " + (e.requestedValue ?? "—") + " → " + (e.afterKnown ? e.afterValue : "?"), EditorStyles.wordWrappedMiniLabel);
                if (_uiExpanded != e.sequence) continue;
                EditorGUILayout.SelectableLabel(JsonUtility.ToJson(e, true), EditorStyles.textArea, GUILayout.Height(180));
                EditorGUILayout.BeginHorizontal();
                using (new EditorGUI.DisabledScope(e.target == null))
                {
                    if (GUILayout.Button("定位")) EditorGUIUtility.PingObject(e.target);
                    if (GUILayout.Button("选择")) Selection.activeObject = e.target;
                }
                bool hasSource = TryGetUiSourceFrame(e.stackTrace, out string sourcePath, out int sourceLine);
                using (new EditorGUI.DisabledScope(!hasSource))
                    if (GUILayout.Button("打开首个源码帧")) UiAction(() => UnityEditorInternal.InternalEditorUtility.OpenFileAtLineExternal(sourcePath, sourceLine));
                EditorGUILayout.EndHorizontal();
            }
        }

        private void UiAction(Action action)
        {
            try { action(); _uiError = null; }
            catch (Exception error) { _uiError = error.Message; PackageDiagnostics.LogException("Tracer", error); }
        }

        internal static bool TryGetUiSourceFrame(string stackTrace, out string path, out int line)
        {
            path = null; line = 0;
            foreach (Match match in Regex.Matches(stackTrace ?? "", @"(?: at | in |\(at )([^\r\n]+?\.cs):(?:line )?(\d+)"))
            {
                if (!int.TryParse(match.Groups[2].Value, out int candidate) || candidate <= 0) continue;
                path = match.Groups[1].Value; line = candidate; return true;
            }
            return false;
        }

        internal static string UiPropertyGroup(string property)
        {
            int separator = (property ?? "").IndexOf('.');
            return separator < 0 ? property ?? "" : property.Substring(0, separator);
        }

        internal static bool MatchesUiViewFilters(UPilotMonoHookEvent value, string group, int domain, string path)
        {
            if (value == null || group != "All" && UiPropertyGroup(value.propertyName) != group) return false;
            if (domain != 0 && value.eventSource != (domain == 1 ? "EditMode" : domain == 2 ? "PlayMode" : "PrefabStage")) return false;
            return string.IsNullOrEmpty(path) || (value.scenePath ?? "").IndexOf(path, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (value.prefabStagePath ?? "").IndexOf(path, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private async Task ExportUiTraceAsync(string path, string diagnosticSessionId)
        {
            _uiExporting = true;
            try
            {
                string json = JsonUtility.ToJson(_controller.ExportUiDiagnostic(diagnosticSessionId), true);
                await Task.Run(() => File.WriteAllText(path, json));
                _uiError = null;
            }
            catch (Exception error) { _uiError = error.Message; PackageDiagnostics.LogException("Tracer", error); }
            finally { _uiExporting = false; if (this != null) Repaint(); }
        }
    }
}
