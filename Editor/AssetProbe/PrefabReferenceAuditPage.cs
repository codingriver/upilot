using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// 汇总 Prefab 的 Variant、嵌套实例和组件序列化字段引用。
    /// </summary>
    public sealed class PrefabReferenceAuditPage : AuditPageBase, IAuditTargetPage
    {
        private UnityEngine.Object m_target;
        private string m_folder = AuditConfigStore.DefaultScanFolder;
        private AuditPrefabScope m_scope = AuditPrefabScope.PrefabFolder;

        public PrefabReferenceAuditPage() : this(true) { }

        internal PrefabReferenceAuditPage(bool restorePreferences) : base(AuditMode.PrefabReference,
            new PrefabSummaryResultViewDefinition(AuditMode.PrefabReference), restorePreferences)
        {
            if (restorePreferences) RestorePreferences();
        }

        public bool TrySetTarget(UnityEngine.Object target, out string error)
        {
            if (!AssetWorkbenchNavigation.ValidateTarget(target, Mode, IsRunning, out error)) return false;
            string path = AssetDatabase.GetAssetPath(target);
            bool folder = AssetDatabase.IsValidFolder(path);
            m_scope = folder ? AuditPrefabScope.PrefabFolder : AuditPrefabScope.SelectedPrefab;
            if (folder) m_folder = path;
            m_target = folder ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
            ResetNavigationResult();
            return true;
        }

        public override AuditPageId PageId => AuditPageId.Prefab;
        protected override string TargetName => m_scope == AuditPrefabScope.SelectedPrefab && m_target != null
            ? m_target.name
            : m_folder;
        protected override string TargetId => AuditUtility.GetStableObjectId(m_target);
        protected override string ScopeDescription => m_scope == AuditPrefabScope.SelectedPrefab && m_target != null
            ? AssetDatabase.GetAssetPath(m_target)
            : m_folder;

        protected override void DrawOptions()
        {
            EditorGUI.BeginChangeCheck();
            AuditScopeSelector.DrawRow("检查范围", ref m_scope,
                new[] { AuditPrefabScope.PrefabFolder, AuditPrefabScope.SelectedPrefab },
                AuditScopeSelector.GetDisplayName,
                selectedScope =>
                {
                    if (selectedScope == AuditPrefabScope.SelectedPrefab)
                    {
                        m_target = EditorGUILayout.ObjectField(GUIContent.none, m_target, typeof(GameObject), false);
                    }
                    else
                    {
                        AuditUtility.DrawAssetFolderField(ref m_folder, string.Empty, false);
                    }
                });
            if (EditorGUI.EndChangeCheck()) SavePagePreferences();
        }

        protected override bool ValidateInput(out string error)
        {
            if (m_scope == AuditPrefabScope.SelectedPrefab && !AuditEditorPrefs.IsValidPrefab(m_target))
            {
                error = "选中 Prefab 范围必须指定有效的 Prefab。";
                return false;
            }

            if (m_scope == AuditPrefabScope.PrefabFolder &&
                !AuditEditorPrefs.TryNormalizeFolder(m_folder, out m_folder))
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
            AuditEditorPrefs.SetEnum(scope, "Scope", m_scope);
            AuditEditorPrefs.SetPrefabOrFolder(scope, "Target", m_target);
            AuditEditorPrefs.SetFolder(scope, "ScanFolder", m_folder);
        }

        private void RestorePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            m_target = AuditEditorPrefs.GetPrefabOrFolder(scope, "Target");
            m_folder = AuditEditorPrefs.GetFolder(scope, "ScanFolder", AuditConfigStore.DefaultScanFolder);
            m_scope = AuditEditorPrefs.GetEnum(scope, "Scope",
                AuditEditorPrefs.IsValidPrefab(m_target) ? AuditPrefabScope.SelectedPrefab : AuditPrefabScope.PrefabFolder);
            if (m_scope == AuditPrefabScope.SelectedPrefab && !AuditEditorPrefs.IsValidPrefab(m_target))
            {
                m_scope = AuditPrefabScope.PrefabFolder;
                AuditEditorPrefs.SetEnum(scope, "Scope", m_scope);
            }
        }






        protected override AuditRequest CaptureRequest()
        {
            return new AuditRequest
            {
                mode = Mode.ToString(),
                rules = AuditConfigStore.ActiveTemplate.Clone(AuditConfigStore.ActiveTemplate.Name),
                indexSettings = AuditConfigStore.DependencyIndexSettings.Clone(),
                folder = m_folder,
                targetAssetPath = AssetDatabase.GetAssetPath(m_target),
                targetGlobalObjectId = AuditRequestIdentity.GlobalId(m_target),
                scope = m_scope.ToString()
            };
        }
    }
}
