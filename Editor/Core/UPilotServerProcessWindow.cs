// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal sealed class UPilotServerProcessWindow : EditorWindow
    {
        private UPilotServerProcessScan _scan;
        private Task<UPilotServerProcessScan> _scanTask;
        private Task<UPilotServerProcessCleanupResult[]> _cleanupTask;
        private CancellationTokenSource _scanCancellation;
        private UPilotServerProcessInfo[] _pendingTargets;
        private UPilotServerProcessInfo[] _lastTargets = Array.Empty<UPilotServerProcessInfo>();
        private Dictionary<string, UPilotServerProcessCleanupResult> _results = new();
        private bool _scanRequested;
        private string _error = "";
        private string _summary = "";
        private Vector2 _scroll;
        private GUIStyle _selectableStyle;
        private readonly HashSet<string> _expandedProcesses = new();
        private readonly HashSet<string> _selectedProcesses = new();

        // Window-local task observations only; service state belongs to the Manager/FSM.
        private UPilotServerProcessScan _guiScan;
        private UPilotServerProcessInfo[] _guiRows = Array.Empty<UPilotServerProcessInfo>();
        private UPilotServerProcessInfo[] _guiEligible = Array.Empty<UPilotServerProcessInfo>();
        private UPilotServerProcessInfo[] _guiSelected = Array.Empty<UPilotServerProcessInfo>();
        private Dictionary<string, UPilotServerProcessCleanupResult> _guiResults = new();
        private bool _guiBusy;
        private string _guiProgress = "", _guiError = "", _guiSummary = "";

        internal Func<CancellationToken, Task<UPilotServerProcessScan>> ScannerForTests;
        internal Func<IReadOnlyList<UPilotServerProcessInfo>, Task<UPilotServerProcessCleanupResult[]>> CleanupForTests;

        internal static void Open()
        {
            var window = GetWindow<UPilotServerProcessWindow>(true, "UPilot 服务进程", true);
            window.minSize = new Vector2(700, 440);
            window.RequestScan();
            window.Show();
            window.Focus();
        }

        private void OnEnable() => _scanRequested = true;

        private void OnDisable()
        {
            var cancellation = _scanCancellation;
            _scanCancellation = null;
            cancellation?.Cancel();
            if (cancellation != null)
            {
                // Native query helpers may still observe token.WaitHandle while unwinding cancellation.
                if (_scanTask == null || _scanTask.IsCompleted) cancellation.Dispose();
                else _ = _scanTask.ContinueWith(_ => cancellation.Dispose(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            // Accepted process effects remain owned by the Manager when the window closes.
            ObserveClosedTask(_scanTask);
            ObserveClosedTask(_cleanupTask);
        }

        private static void ObserveClosedTask(Task task)
        {
            if (task == null) return;
            _ = task.ContinueWith(failed =>
                ReportWindowFailure("关闭窗口后的进程操作", failed.Exception),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        internal void RequestScan()
        {
            if (_scanTask == null && _cleanupTask == null && _pendingTargets == null)
                _scanRequested = true;
        }

        internal bool IsExpanded(UPilotServerProcessInfo process) => _expandedProcesses.Contains(Key(process));

        internal void SetExpanded(UPilotServerProcessInfo process, bool expanded)
        {
            if (expanded) _expandedProcesses.Add(Key(process));
            else _expandedProcesses.Remove(Key(process));
        }

        private bool CanChangeSelection => _scan?.Supported == true && !_scanRequested &&
            _scanTask == null && _cleanupTask == null && _pendingTargets == null;

        internal bool IsSelected(UPilotServerProcessInfo process) => _selectedProcesses.Contains(Key(process));

        internal void SetSelected(UPilotServerProcessInfo process, bool selected)
        {
            if (!CanChangeSelection || process == null || !process.IdentityVerified ||
                !_scan.Processes.Any(item => item.IdentityVerified && Key(item) == Key(process))) return;
            if (selected) _selectedProcesses.Add(Key(process));
            else _selectedProcesses.Remove(Key(process));
        }

        internal void SetAllSelected(bool selected)
        {
            if (!CanChangeSelection) return;
            _selectedProcesses.Clear();
            if (selected)
                _selectedProcesses.UnionWith(_scan.Processes.Where(item => item.IdentityVerified).Select(Key));
        }

        internal UPilotServerProcessInfo[] SelectedTargets() => _scan?.Supported == true
            ? _scan.Processes.Where(item => item.IdentityVerified && IsSelected(item)).ToArray()
            : Array.Empty<UPilotServerProcessInfo>();

        internal void RequestEndSelected() => RequestEnd(SelectedTargets());

        internal static string PortSummary(UPilotServerProcessInfo process)
        {
            if (!process.PortsKnown) return "port:未知";
            var ports = process.ListeningPorts;
            if (ports.Length == 0) return "port:无监听";
            var remaining = ports.ToList();
            var parts = new List<string>();
            if (process.IdentityVerified &&
                UPilotMcpServerManager.TryMatchPortOwnerProcess(process.CommandLine, process.ExecutablePath,
                    out var entry, out var start) && entry != "upilot_mcp.main" &&
                UPilotMcpServerManager.TryStopTokens(process.CommandLine, out var tokens) &&
                !tokens.Skip(start).Any(token => token == "--"))
            {
                // Command-line roles are display hints; only the OS listener snapshot supplies ports.
                var http = UPilotServerProcessInspection.ReadDisplayPort(tokens, start, "--http-port");
                var ws = UPilotServerProcessInspection.ReadDisplayPort(tokens, start, "--port");
                if (http != ws)
                {
                    if (remaining.Remove(http)) parts.Add("HTTP:" + http);
                    if (remaining.Remove(ws)) parts.Add("WS:" + ws);
                }
            }
            if (remaining.Count != 0) parts.Add("port:" + string.Join(",", remaining));
            return string.Join(" · ", parts);
        }

        internal static string AssociationSummary(UPilotServerProcessInfo process)
        {
            if (!process.IdentityVerified || !process.PortsKnown || process.ListeningPorts.Length != 0)
                return "";
            var children = process.AssociatedListeningProcessIds;
            return children.Length == 0 ? "" : "关联监听 PID " + string.Join(", ", children);
        }

        internal static string VersionSummary(UPilotServerProcessInfo process) =>
            string.IsNullOrWhiteSpace(process.ServerVersion) ? "版本未知" :
            process.ServerVersion.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                ? process.ServerVersion : "v" + process.ServerVersion;

        internal static string ProcessTooltip(UPilotServerProcessInfo process)
        {
            var tooltip = "进程：" + process.Name + "\nPID：" + process.ProcessId +
                "\n端口：" + PortSummary(process) + "\n服务版本：" + VersionSummary(process) +
                "\n绑定项目：" + (string.IsNullOrWhiteSpace(process.ProjectPath) ? "未知" : process.ProjectPath);
            var association = AssociationSummary(process);
            return association.Length == 0 ? tooltip : tooltip + "\n" + association;
        }

        internal void RequestEnd(IReadOnlyList<UPilotServerProcessInfo> selected)
        {
            if (_scanRequested || _scanTask != null || _cleanupTask != null || _pendingTargets != null || _scan == null || !_scan.Supported || !_scan.CanEndSelected)
                return;
            var current = _scan.Processes.Where(item => item.IdentityVerified).ToDictionary(Key);
            _pendingTargets = (selected ?? Array.Empty<UPilotServerProcessInfo>())
                .Where(item => item != null && item.IdentityVerified && current.ContainsKey(Key(item)))
                .GroupBy(Key).Select(group => current[group.Key]).ToArray();
            if (_pendingTargets.Length == 0) _pendingTargets = null;
        }

        private void Update() => TickProcessWork();

        internal void TickProcessWork()
        {
            if (_scanTask?.IsCompleted == true)
            {
                var completed = _scanTask;
                _scanTask = null;
                try
                {
                    _scan = completed.GetAwaiter().GetResult();
                    // Retain only the same verified process identities, never a replacement that reused a PID.
                    _selectedProcesses.IntersectWith(_scan?.Supported == true
                        ? _scan.Processes.Where(item => item.IdentityVerified).Select(Key)
                        : Enumerable.Empty<string>());
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { RecordWindowFailure("扫描进程", error); }
                Repaint();
            }
            if (_cleanupTask?.IsCompleted == true)
            {
                var completed = _cleanupTask;
                _cleanupTask = null;
                try
                {
                    var results = completed.GetAwaiter().GetResult() ?? Array.Empty<UPilotServerProcessCleanupResult>();
                    _results = results.GroupBy(Key).ToDictionary(group => group.Key, group => group.Last());
                    var ended = results.Count(result => result.Status == UPilotServerProcessCleanupStatus.Terminated);
                    var exited = results.Count(result => result.Status == UPilotServerProcessCleanupStatus.AlreadyExited);
                    _summary = $"本次结果：已结束 {ended}，原已退出 {exited}，其他 {results.Length - ended - exited}。详情见各条目。";
                }
                catch (OperationCanceledException) { _summary = "本次清理观察已取消；未确认的结果请重新扫描。"; }
                catch (Exception error) { RecordWindowFailure("结束进程", error); }
                _scanRequested = true;
                Repaint();
            }
            if (_scanTask != null || _cleanupTask != null) return;
            if (_pendingTargets != null)
            {
                _lastTargets = _pendingTargets;
                _pendingTargets = null;
                _scanRequested = false;
                _error = "";
                _summary = "";
                _results = new Dictionary<string, UPilotServerProcessCleanupResult>();
                try
                {
                    _cleanupTask = CleanupForTests != null ? CleanupForTests(_lastTargets) :
                        UPilotMcpServerManager.Instance.EndInspectedProcessesAsync(_lastTargets);
                }
                catch (Exception error) { RecordWindowFailure("提交进程清理", error); }
                Repaint();
            }
            else if (_scanRequested)
            {
                _scanRequested = false;
                _scan = null; // A failed rescan cannot present or authorize the previous scan as current.
                _error = "";
                _scanCancellation?.Dispose();
                _scanCancellation = new CancellationTokenSource();
                try
                {
                    _scanTask = ScannerForTests != null ? ScannerForTests(_scanCancellation.Token) :
                        UPilotServerProcessInspection.ScanAsync(_scanCancellation.Token);
                }
                catch (Exception error) { RecordWindowFailure("提交进程扫描", error); }
                Repaint();
            }
        }

        internal void RefreshGuiSnapshot()
        {
            _guiScan = _scan;
            var live = _scan?.Processes ?? Array.Empty<UPilotServerProcessInfo>();
            _guiRows = live.Concat(_lastTargets.Where(item => _results.ContainsKey(Key(item))))
                .GroupBy(Key).Select(group => group.First()).ToArray();
            _guiEligible = _guiScan?.CanEndSelected == true
                ? live.Where(item => item.IdentityVerified).ToArray() : Array.Empty<UPilotServerProcessInfo>();
            _guiSelected = _guiEligible.Where(IsSelected).ToArray();
            _guiResults = _results;
            _guiBusy = _scanTask != null || _cleanupTask != null || _pendingTargets != null || _scanRequested;
            _guiProgress = _cleanupTask != null || _pendingTargets != null ? "正在结束选定进程…" :
                _scanTask != null || _scanRequested ? "正在扫描…" : "";
            _guiError = _error;
            _guiSummary = _summary;
        }

        private void OnGUI()
        {
            if (Event.current.type == EventType.Layout) RefreshGuiSnapshot();
            _selectableStyle ??= new GUIStyle(EditorStyles.textArea) { wordWrap = true };
            EditorGUILayout.HelpBox("全机扫描包含其他工程，结束进程会断开对应服务，且不会自动恢复。", MessageType.Warning);
            EditorGUILayout.LabelField("列表按进程显示，同一服务可能包含启动器和工作进程。", EditorStyles.wordWrappedLabel);
            if (!string.IsNullOrEmpty(_guiProgress)) EditorGUILayout.LabelField(_guiProgress);
            if (!string.IsNullOrEmpty(_guiError)) EditorGUILayout.HelpBox(_guiError, MessageType.Error);
            if (!string.IsNullOrEmpty(_guiSummary)) EditorGUILayout.HelpBox(_guiSummary, MessageType.Info);
            if (_guiScan?.CanEndSelected == false)
                EditorGUILayout.HelpBox("显示当前用户的服务进程。请在服务管理中停止当前工程的受管 macOS 服务。", MessageType.Info);
            if (_guiScan != null && (!_guiScan.Complete || !_guiScan.Supported))
                EditorGUILayout.HelpBox(_guiScan.Supported
                    ? "扫描不完整，已显示已确认结果；详细原因见 Console。"
                    : "当前平台不支持进程清理。", MessageType.Warning);

            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                using (new EditorGUI.DisabledScope(_guiBusy || _guiEligible.Length == 0 || _guiScan?.Supported != true))
                {
                    var previousMixed = EditorGUI.showMixedValue;
                    EditorGUI.showMixedValue = _guiSelected.Length > 0 && _guiSelected.Length < _guiEligible.Length;
                    try
                    {
                        EditorGUI.BeginChangeCheck();
                        var allSelected = EditorGUILayout.ToggleLeft("全选", _guiEligible.Length > 0 &&
                            _guiSelected.Length == _guiEligible.Length, GUILayout.Width(65));
                        if (EditorGUI.EndChangeCheck()) SetAllSelected(allSelected);
                    }
                    finally { EditorGUI.showMixedValue = previousMixed; }
                }
                GUILayout.Label($"已选 {_guiSelected.Length} / {_guiEligible.Length}", EditorStyles.miniLabel);
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(_guiBusy || _guiSelected.Length == 0 || _guiScan?.Supported != true))
                    if (GUILayout.Button("取消选择", EditorStyles.toolbarButton, GUILayout.Width(70))) SetAllSelected(false);
            }
            using (var scroll = new EditorGUILayout.ScrollViewScope(_scroll))
            {
                _scroll = scroll.scrollPosition;
                if (_guiRows.Length == 0 && !_guiBusy && _guiScan != null)
                    EditorGUILayout.LabelField(_guiScan.Complete ? "未发现可识别的 UPilot 服务进程。" :
                        "本次未取得可识别的进程结果，请查看诊断后重新扫描。", EditorStyles.wordWrappedLabel);
                foreach (var process in _guiRows) DrawProcess(process);
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(_guiBusy))
                    if (GUILayout.Button("重新扫描")) RequestScan();
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(_guiBusy || _guiEligible.Length == 0 || _guiScan?.Supported != true))
                {
                    var previous = GUI.backgroundColor;
                    GUI.backgroundColor = new Color(1f, 0.55f, 0.55f);
                    try
                    {
                        using (new EditorGUI.DisabledScope(_guiSelected.Length == 0))
                            if (GUILayout.Button($"结束所选（{_guiSelected.Length}）")) RequestEndSelected();
                        if (GUILayout.Button($"全部结束（{_guiEligible.Length}）")) RequestEnd(_guiEligible);
                    }
                    finally { GUI.backgroundColor = previous; }
                }
                if (GUILayout.Button("关闭", GUILayout.Width(70))) Close();
            }
        }

        private void DrawProcess(UPilotServerProcessInfo process)
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                var row = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight);
                var end = new Rect(row.xMax - 66, row.y, 66, row.height);
                var checkbox = new Rect(row.x, row.y, 18, row.height);
                var header = new Rect(checkbox.xMax + 4, row.y, end.x - checkbox.xMax - 10, row.height);
                var eligible = _guiEligible.Any(item => Key(item) == Key(process));
                using (new EditorGUI.DisabledScope(_guiBusy || !eligible || _guiScan?.Supported != true))
                {
                    var selected = IsSelected(process);
                    var nextSelected = EditorGUI.Toggle(checkbox, new GUIContent("", "选择此进程以批量结束"), selected);
                    if (nextSelected != selected) SetSelected(process, nextSelected);
                }
                SetExpanded(process, EditorGUI.Foldout(header, IsExpanded(process), GUIContent.none, true));

                var pid = "PID " + process.ProcessId;
                var port = "（" + PortSummary(process) + "）";
                var version = VersionSummary(process);
                var tooltip = ProcessTooltip(process);
                var association = AssociationSummary(process);
                var pidWidth = EditorStyles.boldLabel.CalcSize(new GUIContent(pid)).x;
                var portWidth = Mathf.Min(180, EditorStyles.label.CalcSize(new GUIContent(port)).x);
                var versionWidth = Mathf.Min(100, EditorStyles.label.CalcSize(new GUIContent(version)).x);
                var flexibleWidth = Mathf.Max(0, header.width - 16 - pidWidth - portWidth - versionWidth - 14 -
                    (association.Length == 0 ? 0 : 6));
                var nameMinimum = Mathf.Min(EditorStyles.boldLabel.CalcSize(new GUIContent(process.Name)).x,
                    Mathf.Min(180, flexibleWidth * 0.55f));
                var associationWidth = association.Length == 0 ? 0 :
                    Mathf.Min(EditorStyles.label.CalcSize(new GUIContent(association)).x,
                        Mathf.Max(0, flexibleWidth - nameMinimum));
                var nameWidth = flexibleWidth - associationWidth;
                var nameRect = new Rect(header.x + 16, row.y, nameWidth, row.height);
                var pidRect = new Rect(nameRect.xMax + 6, row.y, pidWidth, row.height);
                var portRect = new Rect(pidRect.xMax + 4, row.y, portWidth, row.height);
                var versionRect = new Rect(portRect.xMax + 4, row.y, versionWidth, row.height);
                var associationRect = new Rect(versionRect.xMax + 6, row.y, associationWidth, row.height);
                GUI.Label(nameRect, TruncatedContent(process.Name, EditorStyles.boldLabel, nameWidth, tooltip), EditorStyles.boldLabel);
                GUI.Label(pidRect, new GUIContent(pid, tooltip), EditorStyles.boldLabel);
                GUI.Label(portRect, TruncatedContent(port, EditorStyles.label, portWidth, tooltip), EditorStyles.label);
                GUI.Label(versionRect, TruncatedContent(version, EditorStyles.label, versionWidth, tooltip), EditorStyles.label);
                if (association.Length != 0)
                    GUI.Label(associationRect, TruncatedContent(association, EditorStyles.label, associationWidth, tooltip), EditorStyles.label);
                using (new EditorGUI.DisabledScope(_guiBusy || !eligible))
                    if (GUI.Button(end, "结束")) RequestEnd(new[] { process });

                if (IsExpanded(process))
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        GUILayout.Space(38);
                        using (new EditorGUILayout.VerticalScope())
                        {
                            // Layout rects have no resolved width; keep wrapped heights stable across GUI events.
                            var detailWidth = position.width - 92;
                            EditorGUILayout.LabelField("识别依据：" + process.Recognition, EditorStyles.wordWrappedMiniLabel);
                            EditorGUILayout.LabelField("父 PID：" + (process.ParentProcessKnown
                                ? process.ParentProcessId.ToString(CultureInfo.InvariantCulture) : "未知"), EditorStyles.wordWrappedMiniLabel);
                            DrawSelectable("程序路径", process.ExecutablePath, detailWidth);
                            DrawSelectable("启动参数", string.IsNullOrWhiteSpace(process.CommandLine) ? "未知" : process.CommandLine, detailWidth);
                        }
                    }
                }
                if (!process.IdentityVerified)
                    EditorGUILayout.HelpBox("进程身份未确认，不能结束。", MessageType.Warning);
                if (!string.IsNullOrWhiteSpace(process.Diagnostic))
                    EditorGUILayout.HelpBox(process.Diagnostic, MessageType.Warning);
                if (_guiResults.TryGetValue(Key(process), out var result))
                    EditorGUILayout.HelpBox("执行结果：" + StatusLabel(result.Status) + "。" + result.Message,
                        result.Status == UPilotServerProcessCleanupStatus.Failed || result.Status == UPilotServerProcessCleanupStatus.Unknown
                            ? MessageType.Error : MessageType.Info);
            }
        }

        internal static GUIContent TruncatedContent(string text, GUIStyle style, float width, string tooltip = null)
        {
            if (style.CalcSize(new GUIContent(text)).x <= width) return new GUIContent(text, tooltip ?? text);
            var low = 0;
            var high = text.Length;
            while (low < high)
            {
                var length = (low + high + 1) / 2;
                if (style.CalcSize(new GUIContent(text.Substring(0, length) + "…")).x <= width) low = length;
                else high = length - 1;
            }
            return new GUIContent(text.Substring(0, low) + "…", tooltip ?? text);
        }

        private void DrawSelectable(string label, string value, float width)
        {
            EditorGUILayout.LabelField(label, EditorStyles.miniBoldLabel);
            var text = string.IsNullOrWhiteSpace(value) ? "（未取得）" : value;
            var height = Mathf.Max(22, _selectableStyle.CalcHeight(new GUIContent(text), Mathf.Max(100, width)));
            EditorGUILayout.SelectableLabel(text, _selectableStyle, GUILayout.Height(height));
        }

        private static string StatusLabel(UPilotServerProcessCleanupStatus status) => status switch
        {
            UPilotServerProcessCleanupStatus.Terminated => "已结束",
            UPilotServerProcessCleanupStatus.AlreadyExited => "已退出",
            UPilotServerProcessCleanupStatus.Skipped => "已跳过",
            UPilotServerProcessCleanupStatus.Failed => "失败",
            _ => "结果未确认",
        };

        private static string Key(UPilotServerProcessInfo item) => item.ProcessId + ":" + item.CreatedAtTicks;
        private static string Key(UPilotServerProcessCleanupResult item) => item.ProcessId + ":" + item.CreatedAtTicks;

        private void RecordWindowFailure(string stage, Exception error)
        {
            _error = stage + "失败，请查看 Console，手动重试。";
            ReportWindowFailure(stage, error);
        }

        private static void ReportWindowFailure(string stage, Exception error) =>
            Logger.ReportFailure("SERVER", "进程列表操作失败；stage=" + stage,
                error, "process-window", terminal: true);
    }
}
