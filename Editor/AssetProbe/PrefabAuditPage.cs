using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public sealed class PrefabAuditPage : AuditPageBase, IAuditTargetPage
    {
        private UnityEngine.Object m_target;
        private string m_folder = AuditConfigStore.DefaultScanFolder;
        private AuditPrefabScope m_scope = AuditPrefabScope.PrefabFolder;
        private bool m_includePropertyOverrides = true;
        private bool m_includeAddedComponents = true;
        private bool m_includeRemovedComponents = true;
        private bool m_includeAddedObjects = true;
        private bool m_includeAnimator = true;
        private string m_navigationError;

        public PrefabAuditPage(AuditMode mode) : this(mode, true) { }

        internal PrefabAuditPage(AuditMode mode, bool restorePreferences) : base(mode,
            mode == AuditMode.PrefabNested || mode == AuditMode.PrefabOverride
                ? new PrefabSummaryResultViewDefinition(mode)
                : null, restorePreferences)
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
            : Path.GetFileName(m_folder);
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

            if (Mode == AuditMode.PrefabOverride)
            {
                EditorGUILayout.BeginHorizontal();
                m_includePropertyOverrides = EditorGUILayout.ToggleLeft("属性覆盖", m_includePropertyOverrides, GUILayout.Width(90f));
                m_includeAddedComponents = EditorGUILayout.ToggleLeft("添加组件", m_includeAddedComponents, GUILayout.Width(90f));
                m_includeRemovedComponents = EditorGUILayout.ToggleLeft("删除组件", m_includeRemovedComponents, GUILayout.Width(90f));
                m_includeAddedObjects = EditorGUILayout.ToggleLeft("添加对象", m_includeAddedObjects, GUILayout.Width(90f));
                m_includeAnimator = EditorGUILayout.ToggleLeft("Animator", m_includeAnimator, GUILayout.Width(80f));
                EditorGUILayout.EndHorizontal();
            }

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

        protected override float ResultActionsHeight => Mode == AuditMode.PrefabOverride ? 76f : 0f;
        protected override void DrawResultActions()
        {
            if (Mode != AuditMode.PrefabOverride) return;
            EditorGUILayout.LabelField("仅预填所选属性。Apply 的来源文件必须由用户明确加入新预览范围；不执行 Apply All/Revert All。", EditorStyles.wordWrappedMiniLabel);
            var rows = CheckedResultItems.Count > 0 ? CheckedResultItems : SelectedResultItems;
            using (new EditorGUILayout.HorizontalScope())
            using (new EditorGUI.DisabledScope(IsRunning || rows.Count == 0))
            {
                if (GUILayout.Button("准备所选属性 Apply")) OpenOverride(rows, "apply");
                if (GUILayout.Button("准备所选属性 Revert")) OpenOverride(rows, "revert");
            }
            if (!string.IsNullOrEmpty(m_navigationError)) EditorGUILayout.HelpBox(m_navigationError, MessageType.Error);
        }

        private void OpenOverride(IEnumerable<AuditResultItem> rows, string action)
        {
            try { AssetProbeWindow.OpenOperation("prefab_override", AssetAuditRepairNavigation.Overrides(rows, action)); m_navigationError = null; }
            catch (Exception error) { m_navigationError = error.Message; PackageDiagnostics.LogException("AssetProbe", error); }
        }

        protected override void SavePagePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            AuditEditorPrefs.SetEnum(scope, "Scope", m_scope);
            AuditEditorPrefs.SetPrefabOrFolder(scope, "Target", m_target);
            AuditEditorPrefs.SetFolder(scope, "ScanFolder", m_folder);
            AuditEditorPrefs.SetBool(scope, "PropertyOverrides", m_includePropertyOverrides);
            AuditEditorPrefs.SetBool(scope, "AddedComponents", m_includeAddedComponents);
            AuditEditorPrefs.SetBool(scope, "RemovedComponents", m_includeRemovedComponents);
            AuditEditorPrefs.SetBool(scope, "AddedObjects", m_includeAddedObjects);
            AuditEditorPrefs.SetBool(scope, "Animator", m_includeAnimator);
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
            m_includePropertyOverrides = AuditEditorPrefs.GetBool(scope, "PropertyOverrides", true);
            m_includeAddedComponents = AuditEditorPrefs.GetBool(scope, "AddedComponents", true);
            m_includeRemovedComponents = AuditEditorPrefs.GetBool(scope, "RemovedComponents", true);
            m_includeAddedObjects = AuditEditorPrefs.GetBool(scope, "AddedObjects", true);
            m_includeAnimator = AuditEditorPrefs.GetBool(scope, "Animator", true);
        }







        protected override AuditRequest CaptureRequest()
        {
            return new AuditRequest
            {
                mode = Mode.ToString(),
                rules = AuditConfigStore.ActiveTemplate.Clone(AuditConfigStore.ActiveTemplate.Name),
                indexSettings = AuditConfigStore.DependencyIndexSettings.Clone(),
                folder = m_folder,
                includePropertyOverrides = m_includePropertyOverrides,
                includeAddedComponents = m_includeAddedComponents,
                includeRemovedComponents = m_includeRemovedComponents,
                includeAddedObjects = m_includeAddedObjects,
                includeAnimator = m_includeAnimator,
                targetAssetPath = AssetDatabase.GetAssetPath(m_target),
                targetGlobalObjectId = AuditRequestIdentity.GlobalId(m_target),
                scope = m_scope.ToString()
            };
        }
    }
}
