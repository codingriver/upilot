using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    internal sealed class FlowReportExportWindow : EditorWindow
    {
        private FlowReportArtifact _record;
        private bool _manifest, _csv;
        private CancellationTokenSource _exporting;
        private string _notice, _report;
        private MessageType _severity;

        internal static void Open(FlowReportArtifact record)
        {
            var window = CreateInstance<FlowReportExportWindow>();
            window._record = record;
            window.titleContent = new GUIContent(record.recordType == "batchResult" ? "导出批次报告" : "导出 Suite 报告");
            window.minSize = new Vector2(420, 185); window.ShowUtility();
        }
        private void OnGUI()
        {
            if (_record == null) { EditorGUILayout.HelpBox("请从运行结果重新打开导出窗口。", MessageType.Info); return; }
            bool batch = _record.recordType == "batchResult";
            EditorGUILayout.LabelField(batch ? "整批结果（包含所有 Suite）" : "所选 Suite 的结果", EditorStyles.boldLabel);
            EditorGUILayout.SelectableLabel(batch ? _record.executionCommit : _record.suiteRunId, GUILayout.Height(EditorGUIUtility.singleLineHeight));
            EditorGUILayout.LabelField("默认仅导出 report.md；已有文件不会被覆盖。", EditorStyles.wordWrappedMiniLabel);
            using (new EditorGUI.DisabledScope(_exporting != null))
            {
                _manifest = EditorGUILayout.ToggleLeft("附带本次导出文件清单（JSON）", _manifest);
                _csv = EditorGUILayout.ToggleLeft("附带已采集的性能明细（CSV）", _csv);
                if (GUILayout.Button(_exporting != null ? "正在导出…" : "选择目录并导出…"))
                {
                    string parent = Path.GetDirectoryName(Path.GetDirectoryName(_record.path));
                    string target = EditorUtility.OpenFolderPanel(batch ? "选择批次报告导出目录" : "为 Suite 选择独立的导出目录", parent, "");
                    if (!string.IsNullOrEmpty(target)) _ = ExportAsync(target);
                }
            }
            if (!string.IsNullOrEmpty(_notice)) EditorGUILayout.HelpBox(_notice, _severity);
            if (!string.IsNullOrEmpty(_report) && GUILayout.Button("定位导出的报告")) EditorUtility.RevealInFinder(_report);
        }
        private async Task ExportAsync(string directory)
        {
            var owner = _exporting = new CancellationTokenSource();
            _report = _notice = null;
            try
            {
                var files = await UPilotFlowReportService.ExportRecordedAsync(_record, directory, _manifest, _csv, owner.Token);
                if (owner.IsCancellationRequested) return;
                _report = files[0]; _severity = MessageType.Info;
                _notice = "已导出：" + string.Join("、", files.Select(Path.GetFileName)) + "。";
                if (_csv && !files.Any(path => Path.GetFileName(path) == "performance.csv")) _notice += "本次运行未记录可导出的性能明细。";
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
            catch (Exception error)
            {
                _severity = MessageType.Error; _notice = "导出失败：" + error.Message;
                FlowExecutionService.ReportFlowPresentationFailure("FlowRunner.ReportExport", "导出 Flow 报告 " + _record.recordId, error);
            }
            finally { _exporting = null; owner.Dispose(); if (this != null) Repaint(); }
        }
        private void OnDisable() => _exporting?.Cancel();
    }
}
