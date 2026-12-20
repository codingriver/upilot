using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Codingriver.AssetProbe.Editor
{
    public sealed class SceneAuditPage : AuditPageBase
    {
        private enum Scope
        {
            CurrentScene,
            LoadedScenes,
            SelectedRoot,
            PrefabFolder,
            SelectedPrefab
        }

        private UnityEngine.Object m_target;
        private Transform m_root;
        private GameObject m_prefab;
        private Scope m_scope = Scope.CurrentScene;
        private string m_prefabFolder = AuditConfigStore.DefaultScanFolder;
        private bool m_includeInactive = true;
        private bool m_includeDisabled = true;
        private MonoScript m_componentScript;
        private string m_componentName = string.Empty;
        private Type m_componentType;

        public SceneAuditPage(AuditMode mode) : base(mode,
            mode == AuditMode.ComponentUsage
                ? new PrefabSummaryResultViewDefinition(mode)
                : null)
        {
            RestorePreferences();
        }

        public override AuditPageId PageId => AuditPageId.Scene;
        protected override string TargetName => m_target != null ? m_target.name
            : m_prefab != null && m_scope == Scope.SelectedPrefab ? m_prefab.name : m_componentType?.Name ?? string.Empty;
        protected override string TargetId => AuditUtility.GetStableObjectId(m_target);
        protected override string ScopeDescription => m_scope == Scope.PrefabFolder ? m_prefabFolder
            : m_scope == Scope.SelectedPrefab && m_prefab != null ? AssetDatabase.GetAssetPath(m_prefab) : m_scope.ToString();
        protected override string ProgressContext
        {
            get
            {
                if (m_scope == Scope.PrefabFolder || m_scope == Scope.SelectedPrefab) return "Prefab组件扫描";
                switch (Mode)
                {
                    case AuditMode.SceneObjectReference: return "Scene引用扫描";
                    case AuditMode.ComponentUsage: return "Scene组件扫描";
                    case AuditMode.SceneObjectStatistics: return "Scene统计扫描";
                    default: return base.ProgressContext;
                }
            }
        }

        protected override void DrawOptions()
        {
            EditorGUI.BeginChangeCheck();
            if (Mode == AuditMode.SceneObjectReference)
            {
                m_target = EditorGUILayout.ObjectField("目标场景对象", m_target, typeof(UnityEngine.Object), true);
            }
            else if (Mode == AuditMode.ComponentUsage)
            {
                m_componentScript = (MonoScript)EditorGUILayout.ObjectField("组件脚本", m_componentScript, typeof(MonoScript), false);
                m_componentName = EditorGUILayout.TextField("组件名称", m_componentName);
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("解析组件类型", GUILayout.Width(100f))) ResolveComponentType();
                if (GUILayout.Button("读取当前选择", GUILayout.Width(100f))) ReadCurrentSelectionType();
                EditorGUILayout.LabelField(m_componentType != null ? m_componentType.FullName : "未选择组件", EditorStyles.miniLabel);
                EditorGUILayout.EndHorizontal();
            }

            Scope[] supportedScopes = Mode == AuditMode.ComponentUsage
                ? new[] { Scope.CurrentScene, Scope.LoadedScenes, Scope.SelectedRoot, Scope.PrefabFolder, Scope.SelectedPrefab }
                : new[] { Scope.CurrentScene, Scope.LoadedScenes, Scope.SelectedRoot };
            AuditScopeSelector.DrawRow("检查范围", ref m_scope, supportedScopes,
                AuditScopeSelector.GetDisplayName,
                selectedScope =>
                {
                    if (selectedScope == Scope.SelectedRoot)
                    {
                        m_root = (Transform)EditorGUILayout.ObjectField(GUIContent.none, m_root,
                            typeof(Transform), true);
                    }
                    else if (selectedScope == Scope.PrefabFolder)
                    {
                        AuditUtility.DrawAssetFolderField(ref m_prefabFolder, string.Empty, false);
                    }
                    else if (selectedScope == Scope.SelectedPrefab)
                    {
                        m_prefab = (GameObject)EditorGUILayout.ObjectField(GUIContent.none, m_prefab,
                            typeof(GameObject), false);
                    }
                });

            EditorGUILayout.BeginHorizontal();
            m_includeInactive = EditorGUILayout.ToggleLeft("包含未激活对象", m_includeInactive, GUILayout.Width(120f));
            if (Mode == AuditMode.ComponentUsage)
            {
                m_includeDisabled = EditorGUILayout.ToggleLeft("包含禁用组件", m_includeDisabled, GUILayout.Width(110f));
            }
            EditorGUILayout.EndHorizontal();
            if (EditorGUI.EndChangeCheck()) SavePagePreferences();
        }

        protected override bool ValidateInput(out string error)
        {
            if (Mode == AuditMode.SceneObjectReference)
            {
                string assetPath = AssetDatabase.GetAssetPath(m_target);
                if (m_target == null || !string.IsNullOrEmpty(assetPath))
                {
                    error = "请选择 Hierarchy 中的 GameObject 或 Component。";
                    return false;
                }
            }

            if (Mode == AuditMode.ComponentUsage)
            {
                ResolveComponentType();
                if (m_componentType == null || !typeof(Component).IsAssignableFrom(m_componentType))
                {
                    error = "请选择或输入有效的 Component 类型。";
                    return false;
                }
            }

            if (m_scope == Scope.SelectedRoot && m_root == null)
            {
                error = "选择根节点范围时必须指定根节点。";
                return false;
            }

            if (m_scope == Scope.SelectedPrefab && !AuditEditorPrefs.IsValidPrefab(m_prefab))
            {
                error = "选中 Prefab 范围必须指定有效的 Prefab。";
                return false;
            }

            if (m_scope == Scope.PrefabFolder && Mode != AuditMode.ComponentUsage)
            {
                error = "Prefab 目录范围仅用于组件使用检查。";
                return false;
            }

            if (m_scope == Scope.PrefabFolder &&
                !AuditEditorPrefs.TryNormalizeFolder(m_prefabFolder, out m_prefabFolder))
            {
                error = "Prefab目录不存在或不是有效的 Assets 目录。";
                return false;
            }
            error = null;
            return true;
        }

        protected override void SavePagePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            AuditEditorPrefs.SetSceneObject(scope, "Target", m_target);
            AuditEditorPrefs.SetSceneTransform(scope, "Root", m_root);
            AuditEditorPrefs.SetProjectAsset(scope, "Prefab", m_prefab);
            AuditEditorPrefs.SetEnum(scope, "Scope", m_scope);
            AuditEditorPrefs.SetFolder(scope, "PrefabFolder", m_prefabFolder);
            AuditEditorPrefs.SetBool(scope, "IncludeInactive", m_includeInactive);
            AuditEditorPrefs.SetBool(scope, "IncludeDisabled", m_includeDisabled);
            AuditEditorPrefs.SetProjectAsset(scope, "ComponentScript", m_componentScript);
            AuditEditorPrefs.SetString(scope, "ComponentName", m_componentName);
        }

        private void RestorePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            m_target = AuditEditorPrefs.GetSceneObject(scope, "Target");
            m_root = AuditEditorPrefs.GetSceneTransform(scope, "Root");
            m_prefab = AuditEditorPrefs.GetPrefab(scope, "Prefab");
            m_scope = AuditEditorPrefs.GetEnum(scope, "Scope", Scope.CurrentScene);
            m_prefabFolder = AuditEditorPrefs.GetFolder(scope, "PrefabFolder", AuditConfigStore.DefaultScanFolder);
            m_includeInactive = AuditEditorPrefs.GetBool(scope, "IncludeInactive", true);
            m_includeDisabled = AuditEditorPrefs.GetBool(scope, "IncludeDisabled", true);
            m_componentScript = AuditEditorPrefs.GetMonoScript(scope, "ComponentScript");
            m_componentName = AuditEditorPrefs.GetString(scope, "ComponentName", string.Empty);
            if (m_scope == Scope.SelectedRoot && m_root == null)
            {
                m_scope = Scope.CurrentScene;
                AuditEditorPrefs.SetEnum(scope, "Scope", m_scope);
            }
            if (m_scope == Scope.PrefabFolder && Mode != AuditMode.ComponentUsage)
            {
                m_scope = Scope.CurrentScene;
                AuditEditorPrefs.SetEnum(scope, "Scope", m_scope);
            }
            if (m_scope == Scope.SelectedPrefab &&
                (Mode != AuditMode.ComponentUsage || !AuditEditorPrefs.IsValidPrefab(m_prefab)))
            {
                m_scope = Scope.CurrentScene;
                AuditEditorPrefs.SetEnum(scope, "Scope", m_scope);
            }
            ResolveComponentType();
        }







        private void ResolveComponentType()
        {
            if (m_componentScript != null)
            {
                Type scriptType = m_componentScript.GetClass();
                if (scriptType != null && typeof(Component).IsAssignableFrom(scriptType))
                {
                    m_componentType = scriptType;
                    m_componentName = scriptType.Name;
                    return;
                }
            }

            if (string.IsNullOrWhiteSpace(m_componentName)) return;
            IEnumerable<Type> types = TypeCache.GetTypesDerivedFrom<Component>();
            m_componentType = types.FirstOrDefault(type => string.Equals(type.Name, m_componentName, StringComparison.OrdinalIgnoreCase)) ??
                              types.FirstOrDefault(type => type.FullName != null && type.FullName.IndexOf(m_componentName, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private void ReadCurrentSelectionType()
        {
            if (Selection.activeObject is MonoScript monoScript)
            {
                m_componentScript = monoScript;
                ResolveComponentType();
                return;
            }

            if (Selection.activeObject is Component component)
            {
                m_componentType = component.GetType();
                m_componentName = m_componentType.Name;
                return;
            }

            if (Selection.activeGameObject != null)
            {
                Component[] components = Selection.activeGameObject.GetComponents<Component>();
                m_componentType = components.FirstOrDefault(item => item != null && !(item is Transform))?.GetType();
                if (m_componentType != null) m_componentName = m_componentType.Name;
            }
        }




        protected override AuditRequest CaptureRequest()
        {
            return new AuditRequest
            {
                mode = Mode.ToString(),
                rules = AuditConfigStore.ActiveTemplate.Clone(AuditConfigStore.ActiveTemplate.Name),
                indexSettings = AuditConfigStore.DependencyIndexSettings.Clone(),
                folder = m_prefabFolder,
                includeInactive = m_includeInactive,
                includeDisabled = m_includeDisabled,
                targetGlobalObjectId = AuditRequestIdentity.GlobalId(m_target),
                targetAssetPath = AssetDatabase.GetAssetPath(m_prefab),
                rootGlobalObjectId = AuditRequestIdentity.GlobalId(m_root),
                scope = m_scope.ToString(),
                componentType = m_componentType?.FullName ?? m_componentName
            };
        }
    }
}
