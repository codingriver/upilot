using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public sealed class MissingAuditPage : AuditPageBase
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
        private UnityEngine.Object m_prefab;
        private string m_folder = AuditConfigStore.DefaultScanFolder;
        private bool m_includeInactive = true;
        private bool m_checkImage = true;
        private bool m_checkSpriteRenderer = true;
        private bool m_checkCustomSprite = true;
        private UnityEngine.Object m_replacement;
        private string m_navigationError;

        public MissingAuditPage(AuditMode mode) : base(mode,
            new PrefabSummaryResultViewDefinition(mode))
        {
            RestorePreferences();
        }

        public override AuditPageId PageId => AuditPageId.Missing;
        protected override string TargetName => m_scope == Scope.SelectedPrefab && m_prefab != null
            ? m_prefab.name
            : m_scope == Scope.PrefabFolder
                ? Path.GetFileName(m_folder)
                : m_root != null ? m_root.name : string.Empty;
        protected override string TargetId => AuditUtility.GetStableObjectId(m_prefab != null ? m_prefab : m_root);
        protected override string ScopeDescription => m_scope == Scope.PrefabFolder ? m_folder
            : m_scope == Scope.SelectedPrefab && m_prefab != null ? AssetDatabase.GetAssetPath(m_prefab)
            : m_scope.ToString();
        protected override string ProgressContext =>
            m_scope == Scope.PrefabFolder || m_scope == Scope.SelectedPrefab
                ? "Prefab内容扫描"
                : "Scene内容扫描";

        protected override void DrawOptions()
        {
            EditorGUI.BeginChangeCheck();
            AuditScopeSelector.DrawRow("检查范围", ref m_scope,
                new[] { Scope.CurrentScene, Scope.LoadedScenes, Scope.SelectedRoot, Scope.PrefabFolder, Scope.SelectedPrefab },
                AuditScopeSelector.GetDisplayName,
                selectedScope =>
                {
                    switch (selectedScope)
                    {
                        case Scope.SelectedRoot:
                            m_root = (Transform)EditorGUILayout.ObjectField(GUIContent.none, m_root,
                                typeof(Transform), true);
                            break;
                        case Scope.SelectedPrefab:
                            m_prefab = EditorGUILayout.ObjectField(GUIContent.none, m_prefab,
                                typeof(GameObject), false);
                            break;
                        case Scope.PrefabFolder:
                            AuditUtility.DrawAssetFolderField(ref m_folder, string.Empty, false);
                            break;
                    }
                });

            m_includeInactive = EditorGUILayout.ToggleLeft("包含未激活对象", m_includeInactive);
            if (Mode == AuditMode.MissingSprite)
            {
                EditorGUILayout.BeginHorizontal();
                m_checkImage = EditorGUILayout.ToggleLeft("UIImage", m_checkImage, GUILayout.Width(90f));
                m_checkSpriteRenderer = EditorGUILayout.ToggleLeft("SpriteRenderer", m_checkSpriteRenderer, GUILayout.Width(120f));
                m_checkCustomSprite = EditorGUILayout.ToggleLeft("自定义Sprite字段", m_checkCustomSprite, GUILayout.Width(130f));
                EditorGUILayout.EndHorizontal();
            }

            if (EditorGUI.EndChangeCheck()) SavePagePreferences();
        }

        protected override bool ValidateInput(out string error)
        {
            if (m_scope == Scope.SelectedRoot && m_root == null)
            {
                error = "请选择场景根节点。";
                return false;
            }

            if (m_scope == Scope.SelectedPrefab)
            {
                if (!AuditEditorPrefs.IsValidPrefab(m_prefab))
                {
                    error = "请选择 Project 中的 Prefab。";
                    return false;
                }
            }

            if (Mode == AuditMode.MissingSprite && !m_checkImage && !m_checkSpriteRenderer && !m_checkCustomSprite)
            {
                error = "至少选择一种 Sprite 组件类型。";
                return false;
            }

            if (m_scope == Scope.PrefabFolder &&
                !AuditEditorPrefs.TryNormalizeFolder(m_folder, out m_folder))
            {
                error = "Prefab目录不存在或不是有效的 Assets 目录。";
                return false;
            }
            error = null;
            return true;
        }

        protected override float ResultActionsHeight => 92f;
        protected override void DrawResultActions()
        {
            EditorGUILayout.LabelField("修复候选仅预填参数；需要基于当前资源重新预览。Scene 结果不作为 Prefab 写入候选。", EditorStyles.wordWrappedMiniLabel);
            var rows = CheckedResultItems.Count > 0 ? CheckedResultItems : SelectedResultItems;
            using (new EditorGUILayout.HorizontalScope())
            using (new EditorGUI.DisabledScope(IsRunning || rows.Count == 0))
            {
                if (Mode != AuditMode.MissingScript)
                    m_replacement = EditorGUILayout.ObjectField("明确替换为", m_replacement, typeof(UnityEngine.Object), false);
                if (GUILayout.Button(Mode == AuditMode.MissingScript ? "准备 Missing Script 清理" : "准备明确字段赋值", GUILayout.Width(185f)))
                {
                    try
                    {
                        if (Mode == AuditMode.MissingScript) AssetProbeWindow.OpenOperation("missing_script", AssetAuditRepairNavigation.MissingScripts(rows));
                        else AssetProbeWindow.OpenOperation("missing_reference", AssetAuditRepairNavigation.MissingReferences(rows, m_replacement));
                        m_navigationError = null;
                    }
                    catch (Exception error) { m_navigationError = error.Message; PackageDiagnostics.LogException("AssetProbe", error); }
                }
            }
            if (!string.IsNullOrEmpty(m_navigationError)) EditorGUILayout.HelpBox(m_navigationError, MessageType.Error);
        }

        protected override void SavePagePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            AuditEditorPrefs.SetEnum(scope, "Scope", m_scope);
            AuditEditorPrefs.SetSceneTransform(scope, "Root", m_root);
            AuditEditorPrefs.SetProjectAsset(scope, "Prefab", m_prefab);
            AuditEditorPrefs.SetFolder(scope, "PrefabFolder", m_folder);
            AuditEditorPrefs.SetBool(scope, "IncludeInactive", m_includeInactive);
            AuditEditorPrefs.SetBool(scope, "CheckImage", m_checkImage);
            AuditEditorPrefs.SetBool(scope, "CheckSpriteRenderer", m_checkSpriteRenderer);
            AuditEditorPrefs.SetBool(scope, "CheckCustomSprite", m_checkCustomSprite);
        }

        private void RestorePreferences()
        {
            string scope = AuditEditorPrefs.Scope(Mode);
            m_scope = AuditEditorPrefs.GetEnum(scope, "Scope", Scope.CurrentScene);
            m_root = AuditEditorPrefs.GetSceneTransform(scope, "Root");
            m_prefab = AuditEditorPrefs.GetPrefab(scope, "Prefab");
            m_folder = AuditEditorPrefs.GetFolder(scope, "PrefabFolder", AuditConfigStore.DefaultScanFolder);
            m_includeInactive = AuditEditorPrefs.GetBool(scope, "IncludeInactive", true);
            m_checkImage = AuditEditorPrefs.GetBool(scope, "CheckImage", true);
            m_checkSpriteRenderer = AuditEditorPrefs.GetBool(scope, "CheckSpriteRenderer", true);
            m_checkCustomSprite = AuditEditorPrefs.GetBool(scope, "CheckCustomSprite", true);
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
                folder = m_folder,
                includeInactive = m_includeInactive,
                checkImage = m_checkImage,
                checkSpriteRenderer = m_checkSpriteRenderer,
                checkCustomSprite = m_checkCustomSprite,
                targetAssetPath = AssetDatabase.GetAssetPath(m_prefab),
                rootGlobalObjectId = AuditRequestIdentity.GlobalId(m_root),
                scope = m_scope.ToString()
            };
        }
    }
}
