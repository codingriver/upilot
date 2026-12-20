using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// 检查场景和 Prefab 层级的 Layer、Tag 与基础命名规范。
    /// </summary>
    public sealed class HierarchyConventionAuditPage : AuditPageBase
    {
        private enum Scope
        {
            CurrentScene,
            LoadedScenes,
            SelectedRoot,
            PrefabFolder,
            SelectedPrefab
        }

        private Scope m_scope = Scope.CurrentScene;
        private Transform m_root;
        private GameObject m_prefab;
        private string m_prefabFolder = AuditConfigStore.DefaultScanFolder;
        private bool m_includeInactive = true;
        private string m_allowedLayers = string.Empty;
        private string m_allowedTags = string.Empty;
        private bool m_checkUnnamedLayer = true;
        private bool m_checkWhitespace = true;
        private bool m_checkDefaultNames = true;
        private bool m_checkDuplicateSiblings = true;
        private string m_defaultNames = "GameObject,Image,Text,Button,Panel";
        private string m_nameRegex = string.Empty;
        private Regex m_compiledNameRegex;

        public HierarchyConventionAuditPage() : base(AuditMode.HierarchyConvention,
            new PrefabSummaryResultViewDefinition(AuditMode.HierarchyConvention))
        {
            RestorePreferences();
        }

        public override AuditPageId PageId => AuditPageId.Convention;
        protected override string TargetName => m_scope == Scope.SelectedRoot && m_root != null ? m_root.name
            : m_scope == Scope.SelectedPrefab && m_prefab != null ? m_prefab.name : m_prefabFolder;
        protected override string ScopeDescription => m_scope == Scope.PrefabFolder ? m_prefabFolder
            : m_scope == Scope.SelectedPrefab && m_prefab != null ? AssetDatabase.GetAssetPath(m_prefab) : m_scope.ToString();
        protected override string ProgressContext =>
            m_scope == Scope.PrefabFolder || m_scope == Scope.SelectedPrefab ? "Prefab层级规范扫描" : "Scene层级规范扫描";

        protected override void DrawOptions()
        {
            EditorGUI.BeginChangeCheck();
            AuditScopeSelector.DrawRow("检查范围", ref m_scope,
                new[] { Scope.CurrentScene, Scope.LoadedScenes, Scope.SelectedRoot, Scope.PrefabFolder, Scope.SelectedPrefab },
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

            m_includeInactive = EditorGUILayout.ToggleLeft("包含未激活对象", m_includeInactive);
            EditorGUILayout.Space(3f);
            EditorGUILayout.LabelField("Layer / Tag", EditorStyles.boldLabel);
            m_allowedLayers = EditorGUILayout.TextField(new GUIContent("允许的Layer", "逗号分隔；留空表示不限制"), m_allowedLayers);
            m_allowedTags = EditorGUILayout.TextField(new GUIContent("允许的Tag", "逗号分隔；留空表示不限制"), m_allowedTags);
            m_checkUnnamedLayer = EditorGUILayout.ToggleLeft("检查未命名 Layer", m_checkUnnamedLayer);

            EditorGUILayout.Space(3f);
            EditorGUILayout.LabelField("命名", EditorStyles.boldLabel);
            m_checkWhitespace = EditorGUILayout.ToggleLeft("检查名称前后空白", m_checkWhitespace);
            m_checkDefaultNames = EditorGUILayout.ToggleLeft("检查默认/泛化名称", m_checkDefaultNames);
            if (m_checkDefaultNames)
            {
                m_defaultNames = EditorGUILayout.TextField("默认名称", m_defaultNames);
            }
            m_checkDuplicateSiblings = EditorGUILayout.ToggleLeft("检查同级重名", m_checkDuplicateSiblings);
            m_nameRegex = EditorGUILayout.TextField(new GUIContent("名称正则", "留空表示不检查；对象名称必须完整匹配"), m_nameRegex);
            if (EditorGUI.EndChangeCheck()) SavePagePreferences();
        }

        protected override bool ValidateInput(out string error)
        {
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

            if (m_scope == Scope.PrefabFolder &&
                !AuditEditorPrefs.TryNormalizeFolder(m_prefabFolder, out m_prefabFolder))
            {
                error = "Prefab目录不存在或不是有效的 Assets 目录。";
                return false;
            }
            m_compiledNameRegex = null;
            if (!string.IsNullOrWhiteSpace(m_nameRegex))
            {
                try
                {
                    m_compiledNameRegex = new Regex(m_nameRegex, RegexOptions.CultureInvariant);
                }
                catch (Exception exception)
                {
                    error = $"名称正则无效：{exception.Message}";
                    return false;
                }
            }

            bool hasCheck = m_checkUnnamedLayer || m_checkWhitespace || m_checkDefaultNames ||
                            m_checkDuplicateSiblings || m_compiledNameRegex != null ||
                            !string.IsNullOrWhiteSpace(m_allowedLayers) || !string.IsNullOrWhiteSpace(m_allowedTags);
            if (!hasCheck)
            {
                error = "至少启用一项规范检查。";
                return false;
            }

            error = null;
            return true;
        }

        protected override void SavePagePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            AuditEditorPrefs.SetEnum(scope, "Scope", m_scope);
            AuditEditorPrefs.SetSceneTransform(scope, "Root", m_root);
            AuditEditorPrefs.SetProjectAsset(scope, "Prefab", m_prefab);
            AuditEditorPrefs.SetFolder(scope, "PrefabFolder", m_prefabFolder);
            AuditEditorPrefs.SetBool(scope, "IncludeInactive", m_includeInactive);
            AuditEditorPrefs.SetString(scope, "AllowedLayers", m_allowedLayers);
            AuditEditorPrefs.SetString(scope, "AllowedTags", m_allowedTags);
            AuditEditorPrefs.SetBool(scope, "CheckUnnamedLayer", m_checkUnnamedLayer);
            AuditEditorPrefs.SetBool(scope, "CheckWhitespace", m_checkWhitespace);
            AuditEditorPrefs.SetBool(scope, "CheckDefaultNames", m_checkDefaultNames);
            AuditEditorPrefs.SetBool(scope, "CheckDuplicateSiblings", m_checkDuplicateSiblings);
            AuditEditorPrefs.SetString(scope, "DefaultNames", m_defaultNames);
            AuditEditorPrefs.SetString(scope, "NameRegex", m_nameRegex);
        }

        private void RestorePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            m_scope = AuditEditorPrefs.GetEnum(scope, "Scope", Scope.CurrentScene);
            m_root = AuditEditorPrefs.GetSceneTransform(scope, "Root");
            m_prefab = AuditEditorPrefs.GetPrefab(scope, "Prefab");
            m_prefabFolder = AuditEditorPrefs.GetFolder(scope, "PrefabFolder", AuditConfigStore.DefaultScanFolder);
            m_includeInactive = AuditEditorPrefs.GetBool(scope, "IncludeInactive", true);
            m_allowedLayers = AuditEditorPrefs.GetString(scope, "AllowedLayers", string.Empty);
            m_allowedTags = AuditEditorPrefs.GetString(scope, "AllowedTags", string.Empty);
            m_checkUnnamedLayer = AuditEditorPrefs.GetBool(scope, "CheckUnnamedLayer", true);
            m_checkWhitespace = AuditEditorPrefs.GetBool(scope, "CheckWhitespace", true);
            m_checkDefaultNames = AuditEditorPrefs.GetBool(scope, "CheckDefaultNames", true);
            m_checkDuplicateSiblings = AuditEditorPrefs.GetBool(scope, "CheckDuplicateSiblings", true);
            m_defaultNames = AuditEditorPrefs.GetString(scope, "DefaultNames", "GameObject,Image,Text,Button,Panel");
            m_nameRegex = AuditEditorPrefs.GetString(scope, "NameRegex", string.Empty);
            if (m_scope == Scope.SelectedRoot && m_root == null)
            {
                m_scope = Scope.CurrentScene;
                AuditEditorPrefs.SetEnum(scope, "Scope", m_scope);
            }
            if (m_scope == Scope.SelectedPrefab && !AuditEditorPrefs.IsValidPrefab(m_prefab))
            {
                m_scope = Scope.PrefabFolder;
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
                folder = m_prefabFolder,
                includeInactive = m_includeInactive,
                allowedLayers = m_allowedLayers,
                allowedTags = m_allowedTags,
                checkUnnamedLayer = m_checkUnnamedLayer,
                checkWhitespace = m_checkWhitespace,
                checkDefaultNames = m_checkDefaultNames,
                checkDuplicateSiblings = m_checkDuplicateSiblings,
                defaultNames = m_defaultNames,
                nameRegex = m_nameRegex,
                targetAssetPath = AssetDatabase.GetAssetPath(m_prefab),
                rootGlobalObjectId = AuditRequestIdentity.GlobalId(m_root),
                scope = m_scope.ToString()
            };
        }
    }
}
