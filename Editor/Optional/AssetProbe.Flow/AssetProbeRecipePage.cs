// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using Codingriver.AssetProbe.Editor;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.AssetProbe
{
    [InitializeOnLoad]
    internal static class AssetProbeRecipePageRegistration
    {
        static AssetProbeRecipePageRegistration() { AssetProbeRecipePageAccess.Create = repaint => new AssetProbeRecipePage(repaint); }
    }

    internal sealed class AssetProbeRecipePage : IAssetProbeRecipePage
    {
        // UI-only receipt projection. Closing the page never cancels, restores or resubmits the original Flow.
        private sealed class Receipt { internal string OperationId, RunId, StateJson, ArtifactsJson; internal bool Terminal; }
        private static Receipt Last;
        private readonly Action _repaint;
        private readonly AssetOperationParameterForm _form = new AssetOperationParameterForm();
        private int _recipe;
        private object _parameters;
        private string _plan, _validation, _hash, _hashFormat, _error;
        private bool _valid, _showPlan, _showDetails;
        private double _nextObservation;
        private Vector2 _scroll;

        internal AssetProbeRecipePage(Action repaint)
        {
            _repaint = repaint; SelectRecipe(0); EditorApplication.update += Observe;
        }
        public void Dispose()
        {
            EditorApplication.update -= Observe;
            FlowExecutionService.CloseFlowPresentationDiagnostics("assetprobe-recipes-ui");
        }
        private void SelectRecipe(int index)
        {
            _recipe = index;
            _parameters = index == 0 ? (object)new AssetSpriteRecipeParameters() : new TextureImporterParameters();
            _plan = _validation = _hash = _hashFormat = null; _valid = false; _form.Clear();
        }
        public void Draw()
        {
            var recipes = AssetProbeRecipes.Catalog();
            bool enabled = AuditPluginRuntime.Observe().enabled;
            bool originalPending = Last != null && !Last.Terminal;
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.LabelField("资源批处理配方", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("执行使用现有 Flow：固定目标、一次预览与提交、显式验证和报告。失败停止后续业务，仅释放本次资源；无恢复、重试或续作。关闭页面不取消原配方。", MessageType.Info);
            using (new EditorGUI.DisabledScope(!enabled || originalPending))
            {
                int next = EditorGUILayout.Popup("配方", _recipe, recipes.Select(r => r.label).ToArray());
                if (next != _recipe) SelectRecipe(next);
                EditorGUI.BeginChangeCheck();
                _form.Draw(_parameters, recipes[_recipe].id);
                if (EditorGUI.EndChangeCheck()) { _valid = false; _plan = _validation = null; }
                if (GUILayout.Button("使用 Project 选中路径")) Execute("select paths", () =>
                {
                    _parameters.GetType().GetField("paths").SetValue(_parameters, Selection.objects.Select(AssetDatabase.GetAssetPath)
                        .Where(p => p == "Assets" || p.StartsWith("Assets/", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToArray());
                    _valid = false; _plan = _validation = null;
                });
                if (GUILayout.Button("生成并验证配方")) Execute("validate recipe", () =>
                {
                    _plan = AssetProbeRecipes.BuildPlan(recipes[_recipe].id, AssetExecutionJson.Write(_parameters));
                    _validation = AssetProbeRecipes.Validate(_plan);
                    var validation = FlowAuthoringServices.ParseValue(_validation);
                    _valid = validation.Boolean("ok") && validation.Boolean("executionSupported");
                    _hash = validation.String("planHash"); _hashFormat = validation.String("hashFormat");
                    if (!_valid) throw new InvalidOperationException("Recipe validation did not permit execution. " + _validation);
                });
                using (new EditorGUI.DisabledScope(!_valid))
                    if (GUILayout.Button("开始配方（一次）")) Execute("start recipe", () =>
                    {
                        string admissionJson = AssetProbeRecipes.Admission(_plan, _hash, _hashFormat);
                        if (!FlowAuthoringServices.ParseValue(admissionJson).Boolean("ok")) throw new InvalidOperationException("Recipe admission rejected: " + admissionJson);
                        Last = new Receipt { OperationId = Guid.NewGuid().ToString("N") }; _valid = false;
                        // Store identity before dispatch. An uncertain response is observed, never replayed.
                        AcceptState(AssetProbeRecipes.Start(Last.OperationId, _plan, _hash, _hashFormat));
                    });
            }
            if (!enabled) EditorGUILayout.HelpBox("AssetProbe 已停用。仍可观察或取消此前启动的配方。", MessageType.Warning);
            if (!string.IsNullOrEmpty(_error)) EditorGUILayout.HelpBox(_error, MessageType.Error);
            if (_plan != null)
            {
                _showPlan = EditorGUILayout.Foldout(_showPlan, "冻结计划与校验结果", true);
                if (_showPlan) { EditorGUILayout.SelectableLabel(_plan, EditorStyles.textArea, GUILayout.Height(150)); EditorGUILayout.SelectableLabel(_validation ?? "", EditorStyles.textArea, GUILayout.Height(100)); }
            }
            if (Last != null)
            {
                EditorGUILayout.LabelField("原操作", Last.OperationId);
                EditorGUILayout.LabelField("原运行", Last.RunId ?? "等待原受理证据");
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("刷新原状态")) Execute("observe recipe", () => AcceptState(AssetProbeRecipes.Status(Last.RunId ?? "", Last.OperationId)));
                using (new EditorGUI.DisabledScope(Last.Terminal))
                    if (GUILayout.Button("取消原配方")) Execute("cancel recipe", () => AcceptState(AssetProbeRecipes.Cancel(Last.RunId ?? "", Last.OperationId)));
                if (GUILayout.Button("查看报告与产物")) Execute("recipe artifacts", () => Last.ArtifactsJson = AssetProbeRecipes.Artifacts(Last.RunId ?? "", Last.OperationId));
                EditorGUILayout.EndHorizontal();
                _showDetails = EditorGUILayout.Foldout(_showDetails, Last.Terminal ? "原运行终态" : "原运行进度", true);
                if (_showDetails) EditorGUILayout.SelectableLabel(Last.StateJson ?? "原响应未知；请观察此操作身份。", EditorStyles.textArea, GUILayout.Height(200));
                if (Last.ArtifactsJson != null) EditorGUILayout.SelectableLabel(Last.ArtifactsJson, EditorStyles.textArea, GUILayout.Height(150));
            }
            EditorGUILayout.EndScrollView();
        }
        private void Observe()
        {
            if (Last == null || Last.Terminal || EditorApplication.timeSinceStartup < _nextObservation) return;
            _nextObservation = EditorApplication.timeSinceStartup + .25;
            Execute("observe recipe", () => AcceptState(AssetProbeRecipes.Status(Last.RunId ?? "", Last.OperationId)));
            _repaint?.Invoke();
        }
        private static void AcceptState(string json)
        {
            var state = FlowAuthoringServices.ParseValue(json);
            if (state.String("operationId") != Last.OperationId) throw new InvalidOperationException("Original Flow operation identity mismatch.");
            string run = state.String("suiteRunId");
            if (!string.IsNullOrEmpty(Last.RunId) && run != Last.RunId) throw new InvalidOperationException("Original Flow run identity mismatch.");
            if (!string.IsNullOrEmpty(run)) Last.RunId = run;
            Last.StateJson = json; Last.Terminal = state.Boolean("terminal");
        }
        private void Execute(string operation, Action action)
        {
            try { action(); _error = null; }
            catch (Exception error)
            {
                _error = error.Message;
                FlowExecutionService.ReportFlowPresentationFailure("assetprobe-recipes-ui", operation, error);
            }
        }
    }
}
