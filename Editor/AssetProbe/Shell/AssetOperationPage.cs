using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    // Forms are built only from registered operation DTOs. No reflected business methods execute here.
    internal sealed class AssetOperationPage : IDisposable
    {
        private readonly Action repaint;
        private string operationId, rawParameters = "{}", taskId, error;
        private object parameters;
        private AssetOperationStatus status;
        private AssetOperationResultPage page;
        private Vector2 scroll;
        private int offset;
        private bool attachedResult;
        private readonly AssetOperationParameterForm form = new AssetOperationParameterForm();

        internal AssetOperationPage(Action repaint)
        {
            this.repaint = repaint; EditorApplication.update += Poll;
            taskId = AssetOperationService.Observe().operationTaskId;
            if (!string.IsNullOrEmpty(taskId))
            {
                status = AssetOperationService.Status(taskId);
                operationId = status.operationId;
                attachedResult = true;
            }
        }

        internal void Draw()
        {
            var catalog = AssetOperationService.Catalog();
            var operations = catalog.operations;
            GUILayout.Label("资源批量操作", EditorStyles.boldLabel);
            if (attachedResult)
            {
                EditorGUILayout.LabelField("查看已有任务：" + operationId);
                DrawResult();
                using (new EditorGUI.DisabledScope(AuditPluginRuntime.Observe().hasActiveWork))
                    if (GUILayout.Button("建立新的操作参数")) { attachedResult = false; operationId = null; status = null; page = null; taskId = null; }
                return;
            }
            EditorGUILayout.HelpBox("预览冻结本次目标和修改字段。首次失败会停止后续操作并记录错误；已完成的修改保持现状，处理后请从当前资源重新预览。", MessageType.Info);
            if (operations.Count == 0) { EditorGUILayout.HelpBox("当前没有可用的资源操作适配器。", MessageType.Info); DrawResult(); return; }
            int current = Math.Max(0, operations.FindIndex(item => item.id == operationId));
            bool busy = AuditPluginRuntime.Observe().hasActiveWork;
            using (new EditorGUI.DisabledScope(busy))
            {
                int next = EditorGUILayout.Popup("操作", current, operations.Select(item => item.label).ToArray());
                if (operationId != operations[next].id) Select(operations[next]);
            }
            var descriptor = operations.First(item => item.id == operationId);
            EditorGUILayout.LabelField(descriptor.targets ?? "", EditorStyles.wordWrappedLabel);
            EditorGUILayout.LabelField(descriptor.effects ?? "", EditorStyles.wordWrappedLabel);
            EditorGUILayout.HelpBox(descriptor.limitation ?? "", MessageType.Info);
            if (!descriptor.available) EditorGUILayout.HelpBox(descriptor.unavailableReason ?? "当前不可用", MessageType.Warning);
            if (descriptor.previewKind != "full") EditorGUILayout.HelpBox("本操作只提供前置检查，不能完整预览实际产物。", MessageType.Warning);
            scroll = EditorGUILayout.BeginScrollView(scroll);
            using (new EditorGUI.DisabledScope(busy || !descriptor.available))
            {
                EditorGUI.BeginChangeCheck();
                if (parameters != null) form.Draw(parameters, operationId);
                else { EditorGUILayout.LabelField("注册动作参数 JSON"); rawParameters = EditorGUILayout.TextArea(rawParameters, GUILayout.MinHeight(100)); }
                if (EditorGUI.EndChangeCheck()) { status = null; page = null; error = null; }
                if (parameters != null && parameters.GetType().GetField("paths") is FieldInfo paths && paths.FieldType == typeof(string[]) && GUILayout.Button("范围使用 Project 选区"))
                {
                    paths.SetValue(parameters, Selection.objects.Where(EditorUtility.IsPersistent).Select(AssetDatabase.GetAssetPath)
                        .Where(path => path == "Assets" || path.StartsWith("Assets/", StringComparison.Ordinal)).Distinct().ToArray());
                    status = null; page = null;
                }
                if (parameters is AnimationSpriteReplaceParameters animation && Selection.activeObject is AnimationClip clip && GUILayout.Button("读取所选 AnimationClip 的对象引用曲线"))
                {
                    animation.curves = AnimationUtility.GetObjectReferenceCurveBindings(clip).Select(binding => new AnimationSpriteCurveTarget {
                        assetPath = AssetDatabase.GetAssetPath(clip), path = binding.path, typeName = binding.type.FullName, propertyName = binding.propertyName }).ToArray();
                    status = null; page = null;
                }
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("从当前资源预览", GUILayout.Height(26))) Run(() => {
                        status = AssetOperationService.Preview(new AssetOperationRequest { requestId = Guid.NewGuid().ToString("N"),
                            operationId = operationId, parametersJson = parameters == null ? rawParameters : AssetExecutionJson.Write(parameters) });
                        taskId = status.operationTaskId; page = null; offset = 0;
                    });
                    using (new EditorGUI.DisabledScope(status == null || status.kind != "operation_preview" || status.status != "completed" || string.IsNullOrEmpty(status.token)))
                        if (GUILayout.Button("执行此计划", GUILayout.Height(26))) Run(() => {
                            status = AssetOperationService.Apply(new AssetOperationApplyRequest { requestId = Guid.NewGuid().ToString("N"), planId = status.planId, token = status.token });
                            taskId = status.operationTaskId; page = null;
                        });
                }
            }
            DrawResult();
            EditorGUILayout.EndScrollView();
        }

        internal void Prefill(string id, object typedParameters, string previewTaskId)
        {
            var descriptor = AssetOperationService.Catalog().operations.Single(item => item.id == id);
            Select(descriptor);
            if (typedParameters == null) throw new ArgumentNullException(nameof(typedParameters));
            Type expected = Type.GetType(descriptor.parameterType, true);
            if (typedParameters.GetType() != expected) throw new ArgumentException("operation_parameters_type_mismatch");
            parameters = AssetExecutionJson.Read(AssetExecutionJson.Write(typedParameters), expected);
            attachedResult = false; taskId = null;
            if (string.IsNullOrEmpty(previewTaskId)) return;
            var original = AssetOperationService.Status(previewTaskId);
            if (original.operationId != id || original.kind != "operation_preview") throw new ArgumentException("preview_operation_mismatch");
            status = original; taskId = original.operationTaskId;
        }

        internal void DrawResult()
        {
            if (!string.IsNullOrEmpty(error)) EditorGUILayout.HelpBox(error, MessageType.Error);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("打开 Console")) EditorApplication.ExecuteMenuItem("Window/General/Console");
                using (new EditorGUI.DisabledScope(AssetOperationNavigation.RevealLogFile == null))
                    if (GUILayout.Button(new GUIContent("日志位置", "由宿主日志服务定位现有日志；未生成文件时保持明确提示。"))) Run(AssetOperationNavigation.OpenLogLocation, false);
            }
            if (status == null) return;
            EditorGUILayout.LabelField($"状态：{status.status} · 已保存 {status.savedCount} · 已验证 {status.verifiedCount}");
            EditorGUILayout.SelectableLabel("任务：" + status.operationTaskId, EditorStyles.miniLabel, GUILayout.Height(18));
            if (!string.IsNullOrEmpty(status.error)) EditorGUILayout.HelpBox(status.error, MessageType.Error);
            if (status.fileMayHaveChanged) EditorGUILayout.HelpBox("当前项可能已经修改，请自行检查。失败后没有自动恢复或重试。", MessageType.Warning);
            if (!status.terminal && GUILayout.Button("停止后续操作")) Run(() => status = AssetOperationService.Cancel(status.operationTaskId));
            if (page == null) return;
            EditorGUILayout.LabelField($"结果 {page.total} 项 · 覆盖 {page.coverage}");
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(offset == 0)) if (GUILayout.Button("上一页")) ReadPage(Math.Max(0, offset - 100));
                using (new EditorGUI.DisabledScope(!page.hasMore)) if (GUILayout.Button("下一页")) ReadPage(offset + 100);
            }
            foreach (var item in page.items)
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    EditorGUILayout.LabelField(item.assetPath ?? item.objectId ?? "", EditorStyles.boldLabel);
                    if (GUILayout.Button("定位目标", GUILayout.Width(90))) Run(() => AssetOperationNavigation.Ping(item.objectId, item.assetPath, item.sourceAssetPath), false);
                    EditorGUILayout.LabelField((item.propertyPath ?? "") + " · " + item.kind + " · " + item.status, EditorStyles.wordWrappedLabel);
                    if (!string.IsNullOrEmpty(item.beforeJson)) EditorGUILayout.LabelField("当前：" + item.beforeJson, EditorStyles.wordWrappedLabel);
                    if (!string.IsNullOrEmpty(item.afterJson)) EditorGUILayout.LabelField("目标：" + item.afterJson, EditorStyles.wordWrappedLabel);
                    if (!string.IsNullOrEmpty(item.sourceAssetPath)) EditorGUILayout.LabelField("来源：" + item.sourceAssetPath, EditorStyles.wordWrappedLabel);
                    if (!string.IsNullOrEmpty(item.reason)) EditorGUILayout.LabelField(item.reason, EditorStyles.wordWrappedLabel);
                }
        }

        private void Select(AssetOperationDescriptor descriptor)
        {
            operationId = descriptor.id; status = null; page = null; error = null; form.Clear(); parameters = null;
            Type declared = string.IsNullOrEmpty(descriptor.parameterType) ? null : Type.GetType(descriptor.parameterType, false);
            if (declared != null && declared.IsSerializable && declared.GetConstructor(Type.EmptyTypes) != null)
                parameters = Activator.CreateInstance(declared);
            // Descriptor schemas are explicit registered DTO names, never arbitrary user expressions.
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (parameters != null || string.IsNullOrEmpty(descriptor.schema) || descriptor.schema.StartsWith("{", StringComparison.Ordinal)) break;
                Type type = assembly.GetType("Codingriver.AssetProbe.Editor." + descriptor.schema) ??
                    assembly.GetType("CodingRiver.UPilot.AssetProbe." + descriptor.schema) ?? assembly.GetType(descriptor.schema ?? "");
                if (type == null || !type.IsSerializable || type.GetConstructor(Type.EmptyTypes) == null) continue;
                parameters = Activator.CreateInstance(type); break;
            }
            rawParameters = "{}";
        }


        private void Poll()
        {
            if (string.IsNullOrEmpty(taskId)) return;
            Run(() => {
                status = AssetOperationService.Status(taskId);
                if (status.terminal && !status.cleanupPending) { taskId = null; ReadPage(0); }
                repaint();
            });
        }
        private void ReadPage(int start) => Run(() => { page = AssetOperationService.Results(status.operationTaskId, start, 100); offset = start; });
        private void Run(Action action, bool stopPollingOnFailure = true)
        {
            try { error = null; action(); }
            catch (Exception exception)
            {
                error = exception.Message; if (stopPollingOnFailure) taskId = null;
                try { if (SpriteReplaceService.FailureLogger != null) SpriteReplaceService.FailureLogger("AssetProbe 操作页面失败", exception); else PackageDiagnostics.LogException("AssetProbe", exception); }
                catch (Exception logError) { PackageDiagnostics.LogException("AssetProbe", exception); PackageDiagnostics.LogException("AssetProbe", logError); }
            }
        }
        public void Dispose() => EditorApplication.update -= Poll;
    }
}
