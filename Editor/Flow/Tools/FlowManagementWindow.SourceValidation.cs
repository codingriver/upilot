using System;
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
        private string _sourceValidationPath = "", _sourceSelectionIds = "";
        private int _sourceFormatIndex;
        private CancellationTokenSource _sourceValidationCts;
        [NonSerialized] private FlowSourceValidationResult _sourceValidation;

        private void DrawSourceValidation(FlowExecutionService.CurrentSnapshot snapshot)
        {
            EditorGUILayout.LabelField("原生 Flow JSON / YAML", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("选择原生 FlowPlan 文件，校验语法、所选数据行参数及业务约束。", EditorStyles.wordWrappedMiniLabel);
            using (new EditorGUI.DisabledScope(_sourceValidationCts != null))
            {
                EditorGUI.BeginChangeCheck();
                EditorGUILayout.BeginHorizontal();
                _sourceValidationPath = EditorGUILayout.TextField("文件", _sourceValidationPath);
                if (GUILayout.Button("浏览", GUILayout.Width(60)))
                {
                    string chosen = EditorUtility.OpenFilePanel("选择 Flow JSON / YAML", Application.dataPath, "");
                    if (!string.IsNullOrEmpty(chosen))
                    {
                        _sourceValidationPath = chosen;
                        _sourceFormatIndex = Path.GetExtension(chosen).Equals(".json", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                        _sourceValidation = null;
                    }
                }
                EditorGUILayout.EndHorizontal();
                _sourceFormatIndex = EditorGUILayout.Popup("格式", _sourceFormatIndex, new[] { "JSON", "YAML" });
                _sourceSelectionIds = EditorGUILayout.TextField("Selection IDs（可选）", _sourceSelectionIds);
                EditorGUILayout.LabelField("留空校验全部数据行；多个 ID 以逗号分隔并保留顺序。", EditorStyles.wordWrappedMiniLabel);
                if (EditorGUI.EndChangeCheck()) _sourceValidation = null;
                if (GUILayout.Button("校验原生 Flow 文件")) _ = ValidateSourceForWindowAsync();
            }
            if (_sourceValidationCts != null) EditorGUILayout.LabelField("正在校验…");
            DrawSourceValidationResult(_sourceValidation);
            using (new EditorGUI.DisabledScope(_sourceValidationCts != null || _sourceValidation?.ok != true
                || !_sourceValidation.executionSupported || snapshot?.initialized != true || snapshot.busy || !string.IsNullOrEmpty(snapshot.error)))
            {
                if (GUILayout.Button("运行已校验的原生 Flow 快照"))
                {
                    var accepted = _sourceValidation; _sourceValidation = null;
                    try
                    {
                        var reply = FlowStepJsonCodec.ParseObject(FlowExecutionService.RouteFlowRequestJson("start", accepted.authoredPlanJson,
                            "editor-source-" + Guid.NewGuid().ToString("N"), "", accepted.planHash, accepted.hashFormat,
                            omitJUnit: !UPilotFlowProjectSettings.instance.RunnerGenerateJUnit));
                        _suiteNotice = FlowSchemaApi.Property(reply, "started")?.Value == "false"
                            ? "启动未通过：" + FlowSchemaApi.Property(reply, "message")?.Value : "已提交原生 Flow，正在观察原执行。";
                        Refresh(EditorApplication.timeSinceStartup);
                    }
                    catch (Exception error) { SuiteUiFailure(error); }
                }
            }
            EditorGUILayout.Space();
        }

        private async Task ValidateSourceForWindowAsync()
        {
            if (_sourceValidationCts != null) return;
            var owner = _sourceValidationCts = new CancellationTokenSource();
            _sourceValidation = null;
            var request = new FlowSourceValidationRequest { sourceFormat = _sourceFormatIndex == 0 ? "json" : "yaml",
                sourcePath = _sourceValidationPath,
                selectionIds = string.IsNullOrWhiteSpace(_sourceSelectionIds) ? null : SplitIds(_sourceSelectionIds) };
            try
            {
                var result = await FlowExecutionService.ValidateFlowSourceAsync(request, owner.Token);
                if (ReferenceEquals(_sourceValidationCts, owner)) _sourceValidation = result;
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
            catch (Exception error) { if (this != null) SuiteUiFailure(error); else CodingRiver.UPilot.Logger.LogException(error); }
            finally
            {
                if (ReferenceEquals(_sourceValidationCts, owner)) _sourceValidationCts = null;
                owner.Dispose();
                if (this != null) Repaint();
            }
        }

        private void CancelSourceValidationPresentation()
        {
            var pending = _sourceValidationCts; _sourceValidationCts = null;
            pending?.Cancel(); _sourceValidation = null;
        }

        internal static void DrawSourceValidationResult(FlowSourceValidationResult result)
        {
            if (result == null) return;
            EditorGUILayout.LabelField(result.sourcePath ?? "Flow 校验", EditorStyles.boldLabel);
            string status = !result.ok ? "校验未通过" : result.argumentsComplete ? "静态校验通过" : "静态校验通过，含运行时待检查项";
            EditorGUILayout.HelpBox(status + "；本次校验未启动执行。", result.ok ? MessageType.Info : MessageType.Error);
            if (result.ok) EditorGUILayout.LabelField("本结果对应校验时的源快照；Flow Runner 运行前会重新读取并校验。", EditorStyles.wordWrappedMiniLabel);
            foreach (var item in result.diagnostics ?? Array.Empty<FlowSourceDiagnostic>())
            {
                string context = string.Join(" / ", new[] { item.stage, item.caseId, item.selectionId, item.nodeId, item.stepId, item.valueOrigin }
                    .Where(value => !string.IsNullOrEmpty(value)));
                EditorGUILayout.HelpBox(item.code + ": " + item.message + "\n" + context + "\n" + item.sourcePath + " / " + item.path
                    + (item.line > 0 ? " (" + item.line + ":" + item.column + ")" : ""),
                    item.severity == "error" ? MessageType.Error : item.severity == "warning" ? MessageType.Warning : MessageType.Info);
            }
            foreach (var item in result.deferredChecks ?? Array.Empty<FlowDeferredArgumentCheck>())
                EditorGUILayout.HelpBox("待运行时检查：" + item.selectionId + " / " + item.nodeId + " / " + item.stepId
                    + "\n" + string.Join(", ", item.fields) + "；输出绑定解析后、Step 业务开始前检查。", MessageType.Warning);
            if (result.ok && !result.executionSupported)
                EditorGUILayout.HelpBox("定义校验通过；当前执行器不支持该计划的全部执行能力：" + result.executionRejectionCode, MessageType.Warning);
        }
    }
}
