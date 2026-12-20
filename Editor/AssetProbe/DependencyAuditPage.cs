using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public sealed class DependencyAuditPage : AuditPageBase, IAuditTargetPage
    {
        private UnityEngine.Object m_target;
        private bool m_filterScripts = true;
        private bool m_filterCode = true;
        private bool m_includePackages = AuditConfigStore.DefaultIncludePackages;
        private int m_maxDepth;
        private DependencyScanStrategy m_scanStrategy = AuditConfigStore.DefaultDependencyScanStrategy;
        private bool m_strategyOverridden;
        private DependencyGuidIndexBuildHandle m_progressIndexHandle;
        private bool m_progressIndexReady;
        private string m_progressFallbackContext;

        public DependencyAuditPage(AuditMode mode) : this(mode, true) { }

        internal DependencyAuditPage(AuditMode mode, bool restorePreferences) : base(mode, null, restorePreferences)
        {
            if (restorePreferences) RestorePreferences();
        }

        public bool TrySetTarget(UnityEngine.Object target, out string error)
        {
            if (!AssetWorkbenchNavigation.ValidateTarget(target, Mode, IsRunning, out error)) return false;
            m_target = target;
            ResetNavigationResult();
            return true;
        }

        public override AuditPageId PageId => AuditPageId.Dependency;
        protected override string TargetName => m_target != null ? m_target.name : string.Empty;
        protected override string TargetId => AuditUtility.GetStableObjectId(m_target);
        protected override string ScopeDescription =>
            $"{AssetDatabase.GetAssetPath(m_target)}，策略：{DependencyScanStrategyToolbar.GetDisplayName(m_scanStrategy)}";
        protected override string ProgressContext
        {
            get
            {
                if (!string.IsNullOrEmpty(m_progressFallbackContext)) return m_progressFallbackContext;

                return DependencyScanStrategyToolbar.GetDisplayName(m_scanStrategy);
            }
        }

        protected override string ProgressExecutionContext
        {
            get
            {
                if (!string.IsNullOrEmpty(m_progressFallbackContext)) return "执行：Unity AssetDatabase";
                if (m_scanStrategy == DependencyScanStrategy.UnityAssetDatabase)
                {
                    return "执行：Unity AssetDatabase";
                }

                int workerCount = m_progressIndexHandle?.WorkerCount ?? 0;
                bool indexReady = m_progressIndexReady || (m_progressIndexHandle?.IsCached ?? false);
                string state = indexReady ? "索引已就绪" : "索引构建中";
                return workerCount > 0 ? $"线程 {workerCount}｜{state}" : state;
            }
        }

        protected override void DrawOptions()
        {
            EditorGUI.BeginChangeCheck();
            DependencyScanStrategyToolbar.Draw(ref m_scanStrategy, ref m_strategyOverridden,
                IsRunning, "Assets", m_includePackages);
            m_target = EditorGUILayout.ObjectField("目标资源", m_target, typeof(UnityEngine.Object), false);
            EditorGUILayout.BeginHorizontal();
            m_filterScripts = EditorGUILayout.ToggleLeft("过滤脚本", m_filterScripts, GUILayout.Width(90f));
            m_filterCode = EditorGUILayout.ToggleLeft("过滤代码", m_filterCode, GUILayout.Width(90f));
            m_includePackages = EditorGUILayout.ToggleLeft("包含 Packages", m_includePackages, GUILayout.Width(110f));
            EditorGUILayout.EndHorizontal();

            if (Mode != AuditMode.DirectDependency)
            {
                m_maxDepth = EditorGUILayout.IntField(new GUIContent("最大深度", "0 表示不限制"), Mathf.Max(0, m_maxDepth));
            }

            if (EditorGUI.EndChangeCheck()) SavePagePreferences();
        }

        protected override bool ValidateInput(out string error)
        {
            string path = AssetDatabase.GetAssetPath(m_target);
            if (m_target == null || string.IsNullOrEmpty(path) || AssetDatabase.IsValidFolder(path))
            {
                error = "请选择 Project 中的资源文件。";
                return false;
            }

            error = null;
            return true;
        }

        protected override void SavePagePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            AuditEditorPrefs.SetProjectAsset(scope, "Target", m_target);
            AuditEditorPrefs.SetBool(scope, "FilterScripts", m_filterScripts);
            AuditEditorPrefs.SetBool(scope, "FilterCode", m_filterCode);
            AuditEditorPrefs.SetBool(scope, "IncludePackages", m_includePackages);
            AuditEditorPrefs.SetInt(scope, "MaxDepth", m_maxDepth, 0, 10000);
            AuditEditorPrefs.SetEnum(scope, "ScanStrategy", m_scanStrategy);
            AuditEditorPrefs.SetBool(scope, "StrategyOverridden", m_strategyOverridden);
        }

        private void RestorePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            m_target = AuditEditorPrefs.GetProjectAsset(scope, "Target", typeof(UnityEngine.Object),
                (_, path) => !AssetDatabase.IsValidFolder(path));
            m_filterScripts = AuditEditorPrefs.GetBool(scope, "FilterScripts", true);
            m_filterCode = AuditEditorPrefs.GetBool(scope, "FilterCode", true);
            m_includePackages = AuditEditorPrefs.GetBool(scope, "IncludePackages", AuditConfigStore.DefaultIncludePackages);
            m_maxDepth = AuditEditorPrefs.GetInt(scope, "MaxDepth", 0, 0, 10000);
            m_scanStrategy = AuditEditorPrefs.GetEnum(scope, "ScanStrategy", AuditConfigStore.DefaultDependencyScanStrategy);
            m_strategyOverridden = AuditEditorPrefs.GetBool(scope, "StrategyOverridden", false);
        }

        protected override void ResetPageState()
        {
            m_progressIndexHandle = null;
            m_progressIndexReady = false;
            m_progressFallbackContext = null;
        }






        protected override AuditRequest CaptureRequest()
        {
            return new AuditRequest
            {
                mode = Mode.ToString(),
                rules = AuditConfigStore.ActiveTemplate.Clone(AuditConfigStore.ActiveTemplate.Name),
                indexSettings = AuditConfigStore.DependencyIndexSettings.Clone(),
                includePackages = m_includePackages,
                filterScripts = m_filterScripts,
                filterCode = m_filterCode,
                maxDepth = m_maxDepth,
                targetAssetPath = AssetDatabase.GetAssetPath(m_target),
                targetGlobalObjectId = AuditRequestIdentity.GlobalId(m_target),
                strategy = m_scanStrategy.ToString()
            };
        }
    }
}
