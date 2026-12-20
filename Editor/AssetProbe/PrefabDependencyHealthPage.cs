using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// 对扫描目录内的 Prefab 直接依赖图执行结构健康检查。
    /// </summary>
    public sealed class PrefabDependencyHealthPage : AuditPageBase, IAuditTargetPage
    {
        private string m_folder = AuditConfigStore.DefaultScanFolder;
        private int m_highFanIn = 10;
        private int m_highFanOut = 10;
        private bool m_reportRoots;
        private bool m_reportLeaves;
        private bool m_reportIsolated = true;

        public PrefabDependencyHealthPage() : this(true) { }

        internal PrefabDependencyHealthPage(bool restorePreferences) : base(
            AuditMode.PrefabDependencyHealth,
            new PrefabSummaryResultViewDefinition(AuditMode.PrefabDependencyHealth), restorePreferences)
        {
            if (restorePreferences) RestorePreferences();
        }

        public bool TrySetTarget(UnityEngine.Object target, out string error)
        {
            if (!AssetWorkbenchNavigation.ValidateTarget(target, Mode, IsRunning, out error)) return false;
            m_folder = AssetDatabase.GetAssetPath(target);
            ResetNavigationResult();
            return true;
        }

        public override AuditPageId PageId => AuditPageId.Graph;
        protected override string TargetName => m_folder;
        protected override string ScopeDescription => m_folder;

        protected override void DrawOptions()
        {
            EditorGUI.BeginChangeCheck();
            AuditScopeSelector.DrawFixedRow("检查范围", "Prefab目录",
                () => AuditUtility.DrawAssetFolderField(ref m_folder, string.Empty, false));
            EditorGUILayout.BeginHorizontal();
            m_highFanIn = Mathf.Max(1, EditorGUILayout.IntField("高扇入阈值", m_highFanIn));
            m_highFanOut = Mathf.Max(1, EditorGUILayout.IntField("高扇出阈值", m_highFanOut));
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.BeginHorizontal();
            m_reportRoots = EditorGUILayout.ToggleLeft("报告根节点", m_reportRoots, GUILayout.Width(100f));
            m_reportLeaves = EditorGUILayout.ToggleLeft("报告叶子节点", m_reportLeaves, GUILayout.Width(105f));
            m_reportIsolated = EditorGUILayout.ToggleLeft("报告孤立节点", m_reportIsolated, GUILayout.Width(110f));
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.HelpBox("循环检测和扇入/扇出统计仅覆盖扫描目录内的 Prefab；目录外依赖不会参与拓扑判断。", MessageType.None);
            if (EditorGUI.EndChangeCheck()) SavePagePreferences();
        }

        protected override bool ValidateInput(out string error)
        {
            if (!AuditEditorPrefs.TryNormalizeFolder(m_folder, out m_folder))
            {
                error = "Prefab扫描目录不存在或不是有效的 Assets 目录。";
                return false;
            }
            error = null;
            return true;
        }

        protected override void SavePagePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            AuditEditorPrefs.SetFolder(scope, "ScanFolder", m_folder);
            AuditEditorPrefs.SetInt(scope, "HighFanIn", m_highFanIn, 1, 100000);
            AuditEditorPrefs.SetInt(scope, "HighFanOut", m_highFanOut, 1, 100000);
            AuditEditorPrefs.SetBool(scope, "ReportRoots", m_reportRoots);
            AuditEditorPrefs.SetBool(scope, "ReportLeaves", m_reportLeaves);
            AuditEditorPrefs.SetBool(scope, "ReportIsolated", m_reportIsolated);
        }

        private void RestorePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            m_folder = AuditEditorPrefs.GetFolder(scope, "ScanFolder", AuditConfigStore.DefaultScanFolder);
            m_highFanIn = AuditEditorPrefs.GetInt(scope, "HighFanIn", 10, 1, 100000);
            m_highFanOut = AuditEditorPrefs.GetInt(scope, "HighFanOut", 10, 1, 100000);
            m_reportRoots = AuditEditorPrefs.GetBool(scope, "ReportRoots", false);
            m_reportLeaves = AuditEditorPrefs.GetBool(scope, "ReportLeaves", false);
            m_reportIsolated = AuditEditorPrefs.GetBool(scope, "ReportIsolated", true);
        }




        protected override AuditRequest CaptureRequest()
        {
            return new AuditRequest
            {
                mode = Mode.ToString(),
                rules = AuditConfigStore.ActiveTemplate.Clone(AuditConfigStore.ActiveTemplate.Name),
                indexSettings = AuditConfigStore.DependencyIndexSettings.Clone(),
                folder = m_folder,
                highFanIn = m_highFanIn,
                highFanOut = m_highFanOut,
                reportRoots = m_reportRoots,
                reportLeaves = m_reportLeaves,
                reportIsolated = m_reportIsolated
            };
        }
    }
}
