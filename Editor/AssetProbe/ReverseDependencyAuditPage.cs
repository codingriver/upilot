using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Codingriver.AssetProbe.Editor
{
    public sealed class ReverseDependencyAuditPage : AuditPageBase, IAuditTargetPage
    {
        private UnityEngine.Object m_target;
        private string m_folder = AuditConfigStore.DefaultScanFolder;
        private bool m_includePackages = AuditConfigStore.DefaultIncludePackages;
        private bool m_includeLoadedScenes = true;
        private int m_maxDepth;
        private DependencyScanStrategy m_scanStrategy = AuditConfigStore.DefaultDependencyScanStrategy;
        private bool m_strategyOverridden;
        private DependencyGuidIndexBuildHandle m_progressIndexHandle;
        private bool m_progressIndexReady;
        private string m_progressFallbackContext;

        public ReverseDependencyAuditPage(AuditMode mode) : this(mode, true) { }

        internal ReverseDependencyAuditPage(AuditMode mode, bool restorePreferences) : base(
            mode,
            new PrefabSummaryResultViewDefinition(
                mode,
                true,
                "Prefab视图",
                "来源Prefab视图"), restorePreferences)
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

        public override AuditPageId PageId => AuditPageId.ReverseDependency;
        protected override string TargetName => m_target != null ? m_target.name : string.Empty;
        protected override string TargetId => AuditUtility.GetStableObjectId(m_target);
        protected override string ScopeDescription =>
            $"{m_folder}，已加载场景：{(m_includeLoadedScenes ? "是" : "否")}，策略：" +
            (Mode == AuditMode.SpriteExactReference
                ? "GUID + localFileId"
                : DependencyScanStrategyToolbar.GetDisplayName(m_scanStrategy));
        protected override string ProgressContext
        {
            get
            {
                if (!string.IsNullOrEmpty(m_progressFallbackContext)) return m_progressFallbackContext;

                DependencyScanStrategy strategy = Mode == AuditMode.SpriteExactReference
                    ? DependencyScanStrategy.GuidIndex
                    : m_scanStrategy;
                return DependencyScanStrategyToolbar.GetDisplayName(strategy);
            }
        }

        protected override string ProgressExecutionContext
        {
            get
            {
                if (!string.IsNullOrEmpty(m_progressFallbackContext))
                {
                    return Mode == AuditMode.SpriteExactReference
                        ? "执行：文本扫描"
                        : "执行：Unity AssetDatabase";
                }

                DependencyScanStrategy strategy = Mode == AuditMode.SpriteExactReference
                    ? DependencyScanStrategy.GuidIndex
                    : m_scanStrategy;
                if (strategy == DependencyScanStrategy.UnityAssetDatabase)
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
            if (Mode == AuditMode.SpriteExactReference)
            {
                DependencyScanStrategyToolbar.DrawExactStatus(m_folder, m_includePackages);
            }
            else
            {
                DependencyScanStrategyToolbar.Draw(ref m_scanStrategy, ref m_strategyOverridden,
                    IsRunning, m_folder, m_includePackages);
            }
            Type targetType = Mode == AuditMode.SpriteExactReference ? typeof(Sprite) : typeof(UnityEngine.Object);
            m_target = EditorGUILayout.ObjectField("目标资源", m_target, targetType, false);
            AuditUtility.DrawAssetFolderField(ref m_folder, "扫描目录");
            EditorGUILayout.BeginHorizontal();
            m_includeLoadedScenes = EditorGUILayout.ToggleLeft("包含已加载 Scene", m_includeLoadedScenes, GUILayout.Width(130f));
            m_includePackages = EditorGUILayout.ToggleLeft("包含 Packages", m_includePackages, GUILayout.Width(110f));
            EditorGUILayout.EndHorizontal();
            if (Mode == AuditMode.RecursiveReverseDependency || Mode == AuditMode.ReverseDependencyHierarchy)
            {
                m_maxDepth = EditorGUILayout.IntField(new GUIContent("最大深度", "0 表示不限制"), Mathf.Max(0, m_maxDepth));
            }

            if (EditorGUI.EndChangeCheck()) SavePagePreferences();

            if (Mode == AuditMode.SpriteExactReference && m_target is Sprite sprite)
            {
                using (new EditorGUI.DisabledScope(IsRunning))
                    if (GUILayout.Button("在资源编辑中替换此 Sprite"))
                        AssetProbeWindow.OpenSpriteReplace(sprite, new[] { m_folder });
            }
        }

        protected override bool ValidateInput(out string error)
        {
            string targetPath = AssetDatabase.GetAssetPath(m_target);
            if (m_target == null || string.IsNullOrEmpty(targetPath))
            {
                error = "请选择 Project 中的目标资源。";
                return false;
            }

            if (Mode == AuditMode.SpriteExactReference && !(m_target is Sprite))
            {
                error = "Sprite 精确检查必须选择 Sprite 子资源。";
                return false;
            }

            if (!AuditEditorPrefs.TryNormalizeFolder(m_folder, out m_folder))
            {
                error = "扫描目录不存在或不是有效的 Assets 目录。";
                return false;
            }
            error = null;
            return true;
        }

        protected override void SavePagePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            AuditEditorPrefs.SetProjectAsset(scope, "Target", m_target);
            AuditEditorPrefs.SetFolder(scope, "ScanFolder", m_folder);
            AuditEditorPrefs.SetBool(scope, "IncludeLoadedScenes", m_includeLoadedScenes);
            AuditEditorPrefs.SetBool(scope, "IncludePackages", m_includePackages);
            AuditEditorPrefs.SetInt(scope, "MaxDepth", m_maxDepth, 0, 10000);
            AuditEditorPrefs.SetEnum(scope, "ScanStrategy", m_scanStrategy);
            AuditEditorPrefs.SetBool(scope, "StrategyOverridden", m_strategyOverridden);
        }

        private void RestorePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            Type targetType = Mode == AuditMode.SpriteExactReference ? typeof(Sprite) : typeof(UnityEngine.Object);
            m_target = AuditEditorPrefs.GetProjectAsset(scope, "Target", targetType);
            m_folder = AuditEditorPrefs.GetFolder(scope, "ScanFolder", AuditConfigStore.DefaultScanFolder);
            m_includeLoadedScenes = AuditEditorPrefs.GetBool(scope, "IncludeLoadedScenes", true);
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
                folder = m_folder,
                includePackages = m_includePackages,
                includeLoadedScenes = m_includeLoadedScenes,
                maxDepth = m_maxDepth,
                targetAssetPath = AssetDatabase.GetAssetPath(m_target),
                targetGlobalObjectId = AuditRequestIdentity.GlobalId(m_target),
                targetLocalFileId = AuditRequestIdentity.LocalId(m_target),
                strategy = m_scanStrategy.ToString()
            };
        }
    }
}
