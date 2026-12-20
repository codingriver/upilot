using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// 检查 UGUI Text 与可选 TMP 文本的内容和本地化接入状态。
    /// </summary>
    public sealed class UITextAuditPage : AuditPageBase
    {
        private enum Scope
        {
            CurrentScene,
            LoadedScenes,
            SelectedRoot,
            PrefabFolder,
            SelectedPrefab
        }

        private sealed class TextRecord
        {
            public string Id;
            public string Text;
            public string AssetPath;
            public string ScenePath;
            public string SceneName;
            public string HierarchyPath;
            public string ComponentType;
            public bool Active;
            public bool Enabled;
            public bool HasLocalizationMarker;
            public GameObject SceneObject;
        }

        private Scope m_scope = Scope.CurrentScene;
        private Transform m_root;
        private GameObject m_prefab;
        private string m_prefabFolder = AuditConfigStore.DefaultScanFolder;
        private bool m_includeInactive = true;
        private bool m_includeTmp = true;
        private bool m_checkHardcoded = true;
        private bool m_checkEmpty = true;
        private bool m_checkDuplicate = true;
        private bool m_checkDisabled = true;
        private bool m_ignoreNumericOnly = true;
        private int m_maxLength = 80;
        private string m_localizationComponents = "LocalizeStringEvent,LocalizedText,LocalizationText";
        private string m_localizationKeyRegex = string.Empty;
        private Regex m_compiledKeyRegex;

        public UITextAuditPage() : base(
            AuditMode.UITextLocalization,
            new PrefabSummaryResultViewDefinition(AuditMode.UITextLocalization))
        {
            RestorePreferences();
        }

        public override AuditPageId PageId => AuditPageId.Text;
        protected override string TargetName => m_scope == Scope.SelectedRoot && m_root != null ? m_root.name
            : m_scope == Scope.SelectedPrefab && m_prefab != null ? m_prefab.name : m_prefabFolder;
        protected override string ScopeDescription => m_scope == Scope.PrefabFolder ? m_prefabFolder
            : m_scope == Scope.SelectedPrefab && m_prefab != null ? AssetDatabase.GetAssetPath(m_prefab) : m_scope.ToString();
        protected override string ProgressContext =>
            m_scope == Scope.PrefabFolder || m_scope == Scope.SelectedPrefab ? "Prefab UI文本扫描" : "Scene UI文本扫描";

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

            EditorGUILayout.BeginHorizontal();
            m_includeInactive = EditorGUILayout.ToggleLeft("包含未激活对象", m_includeInactive, GUILayout.Width(120f));
            m_includeTmp = EditorGUILayout.ToggleLeft("包含 TMP", m_includeTmp, GUILayout.Width(90f));
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.BeginHorizontal();
            m_checkHardcoded = EditorGUILayout.ToggleLeft("硬编码文本", m_checkHardcoded, GUILayout.Width(105f));
            m_checkEmpty = EditorGUILayout.ToggleLeft("空文本", m_checkEmpty, GUILayout.Width(80f));
            m_checkDuplicate = EditorGUILayout.ToggleLeft("重复文本", m_checkDuplicate, GUILayout.Width(90f));
            m_checkDisabled = EditorGUILayout.ToggleLeft("禁用组件", m_checkDisabled, GUILayout.Width(90f));
            EditorGUILayout.EndHorizontal();
            m_maxLength = Mathf.Max(0, EditorGUILayout.IntField(new GUIContent("最大文本长度", "0 表示不检查"), m_maxLength));
            m_ignoreNumericOnly = EditorGUILayout.ToggleLeft("硬编码检查忽略纯数字", m_ignoreNumericOnly);
            m_localizationComponents = EditorGUILayout.TextField(new GUIContent("本地化组件", "逗号分隔，组件类型名包含任一值即视为已接入"), m_localizationComponents);
            m_localizationKeyRegex = EditorGUILayout.TextField(new GUIContent("本地化Key正则", "文本匹配时不视为硬编码；留空表示关闭"), m_localizationKeyRegex);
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

            if (!m_checkHardcoded && !m_checkEmpty && !m_checkDuplicate && !m_checkDisabled && m_maxLength <= 0)
            {
                error = "至少启用一项文本检查。";
                return false;
            }

            if (m_scope == Scope.PrefabFolder &&
                !AuditEditorPrefs.TryNormalizeFolder(m_prefabFolder, out m_prefabFolder))
            {
                error = "Prefab目录不存在或不是有效的 Assets 目录。";
                return false;
            }
            m_compiledKeyRegex = null;
            if (!string.IsNullOrWhiteSpace(m_localizationKeyRegex))
            {
                try
                {
                    m_compiledKeyRegex = new Regex(m_localizationKeyRegex, RegexOptions.CultureInvariant);
                }
                catch (Exception exception)
                {
                    error = $"本地化 Key 正则无效：{exception.Message}";
                    return false;
                }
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
            AuditEditorPrefs.SetBool(scope, "IncludeTmp", m_includeTmp);
            AuditEditorPrefs.SetBool(scope, "CheckHardcoded", m_checkHardcoded);
            AuditEditorPrefs.SetBool(scope, "CheckEmpty", m_checkEmpty);
            AuditEditorPrefs.SetBool(scope, "CheckDuplicate", m_checkDuplicate);
            AuditEditorPrefs.SetBool(scope, "CheckDisabled", m_checkDisabled);
            AuditEditorPrefs.SetBool(scope, "IgnoreNumericOnly", m_ignoreNumericOnly);
            AuditEditorPrefs.SetInt(scope, "MaxLength", m_maxLength, 0, 100000);
            AuditEditorPrefs.SetString(scope, "LocalizationComponents", m_localizationComponents);
            AuditEditorPrefs.SetString(scope, "LocalizationKeyRegex", m_localizationKeyRegex);
        }

        private void RestorePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            m_scope = AuditEditorPrefs.GetEnum(scope, "Scope", Scope.CurrentScene);
            m_root = AuditEditorPrefs.GetSceneTransform(scope, "Root");
            m_prefab = AuditEditorPrefs.GetPrefab(scope, "Prefab");
            m_prefabFolder = AuditEditorPrefs.GetFolder(scope, "PrefabFolder", AuditConfigStore.DefaultScanFolder);
            m_includeInactive = AuditEditorPrefs.GetBool(scope, "IncludeInactive", true);
            m_includeTmp = AuditEditorPrefs.GetBool(scope, "IncludeTmp", true);
            m_checkHardcoded = AuditEditorPrefs.GetBool(scope, "CheckHardcoded", true);
            m_checkEmpty = AuditEditorPrefs.GetBool(scope, "CheckEmpty", true);
            m_checkDuplicate = AuditEditorPrefs.GetBool(scope, "CheckDuplicate", true);
            m_checkDisabled = AuditEditorPrefs.GetBool(scope, "CheckDisabled", true);
            m_ignoreNumericOnly = AuditEditorPrefs.GetBool(scope, "IgnoreNumericOnly", true);
            m_maxLength = AuditEditorPrefs.GetInt(scope, "MaxLength", 80, 0, 100000);
            m_localizationComponents = AuditEditorPrefs.GetString(scope, "LocalizationComponents",
                "LocalizeStringEvent,LocalizedText,LocalizationText");
            m_localizationKeyRegex = AuditEditorPrefs.GetString(scope, "LocalizationKeyRegex", string.Empty);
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
                includeTmp = m_includeTmp,
                checkHardcoded = m_checkHardcoded,
                checkEmpty = m_checkEmpty,
                checkDuplicate = m_checkDuplicate,
                checkDisabled = m_checkDisabled,
                ignoreNumericOnly = m_ignoreNumericOnly,
                maxLength = m_maxLength,
                localizationComponents = m_localizationComponents,
                localizationKeyRegex = m_localizationKeyRegex,
                targetAssetPath = AssetDatabase.GetAssetPath(m_prefab),
                rootGlobalObjectId = AuditRequestIdentity.GlobalId(m_root),
                scope = m_scope.ToString()
            };
        }
    }
}
