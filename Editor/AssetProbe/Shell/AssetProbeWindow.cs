using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// AssetProbe 主窗口。
    /// </summary>
    public sealed partial class AssetProbeWindow : EditorWindow
    {
        private const string WindowTitle = "AssetProbe 资源工作台";
        private const float NavigationWidth = 238f;
        private const float StatusBarHeight = 24f;
        private const string PrefsPrefix = "AssetProbe.";

        private sealed class NavigationGroup
        {
            public readonly string Name;
            public readonly AuditMode[] Modes;
            public bool Expanded;

            public NavigationGroup(string name, bool expanded, params AuditMode[] modes)
            {
                Name = name;
                Expanded = expanded;
                Modes = modes;
            }
        }

        private readonly Dictionary<AuditMode, IAuditPage> m_pages = new Dictionary<AuditMode, IAuditPage>();
        private readonly Dictionary<AuditMode, Vector2> m_pageScrollPositions = new Dictionary<AuditMode, Vector2>();
        private NavigationGroup[] m_groups;
        private AuditMode m_currentMode = AuditMode.DirectReverseDependency;
        private Vector2 m_navigationScroll;
        private GUIStyle m_navigationTitleStyle;
        private GUIStyle m_navigationSubtitleStyle;
        private GUIStyle m_navigationCountStyle;
        private GUIStyle m_navigationGroupStyle;
        private GUIStyle m_navigationItemStyle;
        private GUIStyle m_navigationItemSelectedStyle;
        private GUIStyle m_transparentButtonStyle;
        private bool m_dependencyIndexSessionOpen;
        private bool m_showWorkbench;
        private AssetWorkbenchPage m_workbench;

        internal static void OpenPluginWindow()
        {
            if (!AuditPluginRuntime.Observe().enabled) { PackageDiagnostics.Log("AssetProbe", LogType.Error, "[AssetProbe] 请先在 UPilot 插件设置启用 AssetProbe。"); return; }
            AssetProbeWindow window = GetWindow<AssetProbeWindow>();
            window.titleContent = new GUIContent(WindowTitle);
            window.minSize = new Vector2(920f, 560f);
            window.Show();
        }

        internal static void OpenWorkbench(UnityEngine.Object target = null)
        {
            if (!AuditPluginRuntime.Observe().enabled) return;
            OpenPluginWindow();
            AssetProbeWindow window = GetWindow<AssetProbeWindow>();
            window.SetWorkbenchVisible(true);
            if (target != null) window.Workbench.ShowTarget(target);
            window.Repaint();
        }

        internal static void OpenAuditTarget(UnityEngine.Object target, AuditMode mode)
        {
            if (!AuditPluginRuntime.Observe().enabled) return;
            try
            {
                OpenPluginWindow();
                AssetProbeWindow window = GetWindow<AssetProbeWindow>();
                window.EnsureInitialized();
                if (!window.m_pages.TryGetValue(mode, out var page) || !(page is IAuditTargetPage targetPage))
                    throw new InvalidOperationException("该审计页面不支持资源快捷导航。");
                if (!targetPage.TrySetTarget(target, out string error))
                {
                    window.ShowNotification(new GUIContent(error));
                    return;
                }
                window.m_currentMode = mode;
                window.SetWorkbenchVisible(false);
                EditorPrefs.SetInt(PrefsPrefix + "CurrentMode", (int)mode);
                foreach (var group in window.m_groups)
                    if (Array.IndexOf(group.Modes, mode) >= 0) group.Expanded = true;
                window.Repaint();
            }
            catch (Exception error)
            { PackageDiagnostics.LogException("AssetProbe", new InvalidOperationException("[AssetProbe] 打开资源审计页面失败。", error)); }
        }

        private AssetWorkbenchPage Workbench => m_workbench ??
            (m_workbench = new AssetWorkbenchPage(AssetWorkbenchNavigation.Navigate, Repaint));

        private void SetWorkbenchVisible(bool visible)
        {
            m_showSpriteReplace = false;
            m_showOperations = false;
            m_showRecipes = false;
            m_showWorkbench = visible;
            AuditEditorPrefs.SetBool("Workbench", "Visible", visible);
        }

        private void OnEnable()
        {
            if (!AuditPluginRuntime.Observe().enabled) return;
            if (!m_dependencyIndexSessionOpen)
            {
                DependencyGuidIndexService.OpenWindowSession();
                m_dependencyIndexSessionOpen = true;
            }
            titleContent = new GUIContent(WindowTitle);
            minSize = new Vector2(920f, 560f);
            BuildNavigation();
            CreatePages();
            m_showWorkbench = AuditEditorPrefs.GetBool("Workbench", "Visible", !EditorPrefs.HasKey(PrefsPrefix + "CurrentMode"));

            int savedMode = EditorPrefs.GetInt(PrefsPrefix + "CurrentMode", (int)AuditMode.DirectReverseDependency);
            if (Enum.IsDefined(typeof(AuditMode), savedMode) && m_pages.ContainsKey((AuditMode)savedMode))
            {
                m_currentMode = (AuditMode)savedMode;
            }
        }

        private void OnDisable()
        {
            m_spriteReplacePage?.Dispose();
            m_spriteReplacePage = null;
            m_operationPage?.Dispose();
            m_operationPage = null;
            m_recipePage?.Dispose();
            m_recipePage = null;
            m_workbench?.Dispose();
            m_workbench = null;
            DisposePages();
            if (m_dependencyIndexSessionOpen)
            {
                DependencyGuidIndexService.CloseWindowSession();
                m_dependencyIndexSessionOpen = false;
            }
        }

        private void OnInspectorUpdate()
        {
            if (m_showSpriteReplace || m_showOperations || m_showRecipes) { Repaint(); return; }
            if (!m_showWorkbench && m_pages.TryGetValue(m_currentMode, out IAuditPage page) && page.IsRunning)
            {
                Repaint();
            }
        }

        private void OnGUI()
        {
            if (!AuditPluginRuntime.Observe().enabled)
            {
                m_workbench?.Dispose();
                m_workbench = null;
                EditorGUILayout.HelpBox("AssetProbe 插件已停用。请在 UPilot 插件设置中启用。", MessageType.Info);
                SpriteReplacePage.DrawCurrentResult();
                OperationPage.DrawResult();
                m_recipePage?.Draw();
                return;
            }
            EnsureInitialized();

            Rect contentRect = new Rect(0f, 0f, position.width, Mathf.Max(0f, position.height - StatusBarHeight));
            Rect navigationRect = new Rect(0f, 0f, NavigationWidth, contentRect.height);
            Rect splitterRect = new Rect(NavigationWidth, 0f, 1f, contentRect.height);
            Rect pageRect = new Rect(NavigationWidth + 1f, 0f, Mathf.Max(0f, contentRect.width - NavigationWidth - 1f), contentRect.height);

            DrawNavigation(navigationRect);
            EditorGUI.DrawRect(splitterRect, EditorGUIUtility.isProSkin ? new Color(0.12f, 0.12f, 0.12f) : new Color(0.62f, 0.62f, 0.62f));
            DrawPage(pageRect);
            DrawStatusBar(new Rect(0f, contentRect.yMax, position.width, StatusBarHeight));
        }

        private void BuildNavigation()
        {
            m_groups = new[]
            {
                CreateGroup("被依赖分析", true,
                    AuditMode.DirectReverseDependency,
                    AuditMode.RecursiveReverseDependency,
                    AuditMode.ReverseDependencyHierarchy,
                    AuditMode.SpriteExactReference),
                CreateGroup("依赖分析", false,
                    AuditMode.DirectDependency,
                    AuditMode.RecursiveDependency,
                    AuditMode.DependencyHierarchy,
                    AuditMode.CleanupCandidates, AuditMode.DependencyManifest),
                CreateGroup("Prefab审计", false,
                    AuditMode.PrefabNested,
                    AuditMode.PrefabVariant,
                    AuditMode.PrefabOverride,
                    AuditMode.PrefabReference,
                    AuditMode.PrefabDependencyHealth,
                    AuditMode.PrefabColliderStatistics),
                CreateGroup("Scene审计", false,
                    AuditMode.SceneObjectReference,
                    AuditMode.ComponentUsage,
                    AuditMode.SceneObjectStatistics,
                    AuditMode.HierarchyConvention,
                    AuditMode.UITextLocalization),
                CreateGroup("Missing检查", false,
                    AuditMode.MissingScript,
                    AuditMode.MissingSprite,
                    AuditMode.MissingReference),
                CreateGroup("统计报告", false,
                    AuditMode.CurrentResultStatistics,
                    AuditMode.SessionStatistics),
                CreateGroup("配置", false,
                    AuditMode.AuditConfiguration)
            };
        }

        private static NavigationGroup CreateGroup(string name, bool defaultExpanded, params AuditMode[] modes)
        {
            bool expanded = EditorPrefs.GetBool(PrefsPrefix + "Group." + name, defaultExpanded);
            return new NavigationGroup(name, expanded, modes);
        }

        private void CreatePages()
        {
            DisposePages();

            AddPage(new ReverseDependencyAuditPage(AuditMode.DirectReverseDependency));
            AddPage(new ReverseDependencyAuditPage(AuditMode.RecursiveReverseDependency));
            AddPage(new ReverseDependencyAuditPage(AuditMode.ReverseDependencyHierarchy));
            AddPage(new ReverseDependencyAuditPage(AuditMode.SpriteExactReference));

            AddPage(new DependencyAuditPage(AuditMode.DirectDependency));
            AddPage(new DependencyAuditPage(AuditMode.RecursiveDependency));
            AddPage(new DependencyAuditPage(AuditMode.DependencyHierarchy));
            AddPage(new CleanupCandidatesPage());
            AddPage(new DependencyManifestPage());

            AddPage(new PrefabAuditPage(AuditMode.PrefabNested));
            AddPage(new PrefabAuditPage(AuditMode.PrefabVariant));
            AddPage(new PrefabAuditPage(AuditMode.PrefabOverride));
            AddPage(new PrefabReferenceAuditPage());
            AddPage(new PrefabDependencyHealthPage());
            AddPage(new PrefabColliderStatisticsPage());

            AddPage(new SceneAuditPage(AuditMode.SceneObjectReference));
            AddPage(new SceneAuditPage(AuditMode.ComponentUsage));
            AddPage(new SceneAuditPage(AuditMode.SceneObjectStatistics));
            AddPage(new HierarchyConventionAuditPage());
            AddPage(new UITextAuditPage());

            AddPage(new MissingAuditPage(AuditMode.MissingScript));
            AddPage(new MissingAuditPage(AuditMode.MissingSprite));
            AddPage(new MissingAuditPage(AuditMode.MissingReference));

            AddPage(new StatisticsAuditPage(AuditMode.CurrentResultStatistics));
            AddPage(new StatisticsAuditPage(AuditMode.SessionStatistics));

            AddPage(new AuditConfigPage());
        }

        private void AddPage(IAuditPage page)
        {
            page.RepaintRequested = Repaint;
            m_pages.Add(page.Mode, page);
        }

        private void DisposePages()
        {
            foreach (IAuditPage page in m_pages.Values)
            {
                page.Dispose();
            }
            m_pages.Clear();
        }

        private void EnsureInitialized()
        {
            if (m_groups == null) BuildNavigation();
            if (m_pages.Count == 0) CreatePages();
            if (!m_pages.ContainsKey(m_currentMode)) m_currentMode = AuditMode.DirectReverseDependency;
        }

        private void DrawNavigation(Rect rect)
        {
            EnsureNavigationStyles();

            Color navigationBackground = EditorGUIUtility.isProSkin
                ? new Color(0.145f, 0.15f, 0.16f)
                : new Color(0.91f, 0.92f, 0.93f);
            Color headerBackground = EditorGUIUtility.isProSkin
                ? new Color(0.18f, 0.19f, 0.205f)
                : new Color(0.82f, 0.85f, 0.88f);
            Color accentColor = EditorGUIUtility.isProSkin
                ? new Color(0.24f, 0.58f, 0.88f)
                : new Color(0.12f, 0.43f, 0.78f);

            EditorGUI.DrawRect(rect, navigationBackground);

            Rect headerRect = new Rect(rect.x, rect.y, rect.width, 68f);
            EditorGUI.DrawRect(headerRect, headerBackground);
            EditorGUI.DrawRect(new Rect(headerRect.x + 12f, headerRect.y + 12f, 4f, 38f), accentColor);
            GUI.Label(new Rect(headerRect.x + 25f, headerRect.y + 9f, headerRect.width - 36f, 25f),
                WindowTitle, m_navigationTitleStyle);
            GUI.Label(new Rect(headerRect.x + 25f, headerRect.y + 34f, headerRect.width - 36f, 20f),
                "资源分析 · 编辑 · 执行", m_navigationSubtitleStyle);
            EditorGUI.DrawRect(new Rect(headerRect.x, headerRect.yMax - 1f, headerRect.width, 1f),
                EditorGUIUtility.isProSkin ? new Color(0.08f, 0.08f, 0.08f) : new Color(0.65f, 0.67f, 0.69f));

            Rect scrollRect = new Rect(rect.x + 8f, rect.y + 76f, rect.width - 16f, Mathf.Max(0f, rect.height - 84f));
            GUILayout.BeginArea(scrollRect);
            m_navigationScroll = EditorGUILayout.BeginScrollView(m_navigationScroll, false, false);
            using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox))
            {
                if (GUILayout.Toggle(m_showWorkbench, "资源工作台", EditorStyles.miniButton, GUILayout.Height(28f)) && !m_showWorkbench)
                    SetWorkbenchVisible(true);
            }
            DrawEditingNavigation();
            GUILayout.Space(6f);
            for (int groupIndex = 0; groupIndex < m_groups.Length; groupIndex++)
            {
                DrawNavigationGroup(m_groups[groupIndex]);
            }
            EditorGUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        private void DrawNavigationGroup(NavigationGroup group)
        {
            Rect layoutRect = EditorGUILayout.GetControlRect(false, 30f);
            Rect headerRect = new Rect(layoutRect.x + 1f, layoutRect.y, layoutRect.width - 2f, 28f);
            bool hover = headerRect.Contains(Event.current.mousePosition);

            Color background = EditorGUIUtility.isProSkin
                ? hover ? new Color(0.25f, 0.26f, 0.28f) : new Color(0.205f, 0.21f, 0.225f)
                : hover ? new Color(0.78f, 0.81f, 0.84f) : new Color(0.84f, 0.86f, 0.88f);
            EditorGUI.DrawRect(headerRect, background);

            if (GUI.Button(headerRect, GUIContent.none, m_transparentButtonStyle))
            {
                group.Expanded = !group.Expanded;
                EditorPrefs.SetBool(PrefsPrefix + "Group." + group.Name, group.Expanded);
            }

            GUI.Label(new Rect(headerRect.x + 8f, headerRect.y + 4f, 15f, 20f),
                group.Expanded ? "▾" : "▸", m_navigationGroupStyle);
            GUI.Label(new Rect(headerRect.x + 25f, headerRect.y + 4f, headerRect.width - 62f, 20f),
                group.Name, m_navigationGroupStyle);

            Rect countRect = new Rect(headerRect.xMax - 32f, headerRect.y + 5f, 24f, 18f);
            EditorGUI.DrawRect(countRect, EditorGUIUtility.isProSkin
                ? new Color(0.13f, 0.14f, 0.15f)
                : new Color(0.69f, 0.72f, 0.75f));
            GUI.Label(countRect, group.Modes.Length.ToString(), m_navigationCountStyle);

            if (group.Expanded)
            {
                for (int modeIndex = 0; modeIndex < group.Modes.Length; modeIndex++)
                {
                    DrawNavigationItem(group.Modes[modeIndex]);
                }
            }

            GUILayout.Space(5f);
        }

        private void DrawNavigationItem(AuditMode mode)
        {
            bool selected = !m_showWorkbench && !m_showSpriteReplace && !m_showOperations && !m_showRecipes && mode == m_currentMode;
            Rect layoutRect = EditorGUILayout.GetControlRect(false, 29f);
            Rect itemRect = new Rect(layoutRect.x + 7f, layoutRect.y, layoutRect.width - 9f, 27f);
            bool hover = itemRect.Contains(Event.current.mousePosition);

            if (selected)
            {
                EditorGUI.DrawRect(itemRect, EditorGUIUtility.isProSkin
                    ? new Color(0.16f, 0.35f, 0.52f)
                    : new Color(0.58f, 0.76f, 0.92f));
                EditorGUI.DrawRect(new Rect(itemRect.x, itemRect.y, 3f, itemRect.height),
                    EditorGUIUtility.isProSkin ? new Color(0.25f, 0.67f, 1f) : new Color(0.04f, 0.38f, 0.75f));
            }
            else if (hover)
            {
                EditorGUI.DrawRect(itemRect, EditorGUIUtility.isProSkin
                    ? new Color(0.22f, 0.23f, 0.25f)
                    : new Color(0.80f, 0.83f, 0.86f));
            }

            if (GUI.Button(itemRect, GUIContent.none, m_transparentButtonStyle))
            {
                m_currentMode = mode;
                SetWorkbenchVisible(false);
                EditorPrefs.SetInt(PrefsPrefix + "CurrentMode", (int)mode);
                GUI.FocusControl(null);
            }

            GUI.Label(new Rect(itemRect.x + 14f, itemRect.y + 3f, itemRect.width - 20f, 21f),
                AuditNames.GetTitle(mode), selected ? m_navigationItemSelectedStyle : m_navigationItemStyle);
        }

        private void DrawPage(Rect rect)
        {
            EditorGUI.DrawRect(rect, EditorGUIUtility.isProSkin
                ? new Color(0.19f, 0.195f, 0.205f)
                : new Color(0.94f, 0.94f, 0.94f));

            Rect pageArea = new Rect(rect.x + 12f, rect.y + 8f,
                Mathf.Max(0f, rect.width - 24f), Mathf.Max(0f, rect.height - 16f));
            GUILayout.BeginArea(pageArea);

            if (m_showRecipes)
            {
                if (m_recipePage == null && AssetProbeRecipePageAccess.Create != null) m_recipePage = AssetProbeRecipePageAccess.Create(Repaint);
                if (m_recipePage != null) m_recipePage.Draw();
                else EditorGUILayout.HelpBox("当前未加载 AssetProbe 的 Flow 配方扩展。", MessageType.Info);
                GUILayout.EndArea();
                return;
            }

            if (m_showOperations)
            {
                OperationPage.Draw();
                GUILayout.EndArea();
                return;
            }

            if (m_showSpriteReplace)
            {
                SpriteReplacePage.Draw();
                GUILayout.EndArea();
                return;
            }

            if (m_showWorkbench)
            {
                Workbench.Draw(pageArea.height);
                GUILayout.EndArea();
                return;
            }

            if (!m_pageScrollPositions.TryGetValue(m_currentMode, out Vector2 pageScroll))
            {
                pageScroll = Vector2.zero;
            }

            pageScroll = EditorGUILayout.BeginScrollView(pageScroll, false, true,
                GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
            EditorGUILayout.BeginVertical(GUILayout.ExpandWidth(true));
            if (m_pages.TryGetValue(m_currentMode, out IAuditPage page))
            {
                page.Draw(Mathf.Max(420f, pageArea.height - 8f));
            }
            else
            {
                EditorGUILayout.HelpBox("当前审计页面未初始化。", MessageType.Error);
            }
            GUILayout.Space(12f);
            EditorGUILayout.EndVertical();
            EditorGUILayout.EndScrollView();
            m_pageScrollPositions[m_currentMode] = pageScroll;
            GUILayout.EndArea();
        }

        private void EnsureNavigationStyles()
        {
            if (m_navigationTitleStyle != null) return;

            Color normalText = EditorGUIUtility.isProSkin
                ? new Color(0.86f, 0.87f, 0.89f)
                : new Color(0.13f, 0.15f, 0.17f);
            Color secondaryText = EditorGUIUtility.isProSkin
                ? new Color(0.60f, 0.63f, 0.67f)
                : new Color(0.35f, 0.38f, 0.41f);
            Color selectedText = EditorGUIUtility.isProSkin ? Color.white : new Color(0.05f, 0.12f, 0.19f);

            m_navigationTitleStyle = new GUIStyle(EditorStyles.boldLabel)
            {
                fontSize = 14,
                alignment = TextAnchor.MiddleLeft
            };
            m_navigationTitleStyle.normal.textColor = normalText;

            m_navigationSubtitleStyle = new GUIStyle(EditorStyles.miniLabel)
            {
                alignment = TextAnchor.MiddleLeft
            };
            m_navigationSubtitleStyle.normal.textColor = secondaryText;

            m_navigationCountStyle = new GUIStyle(m_navigationSubtitleStyle)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold
            };

            m_navigationGroupStyle = new GUIStyle(EditorStyles.boldLabel)
            {
                fontSize = 12,
                alignment = TextAnchor.MiddleLeft
            };
            m_navigationGroupStyle.normal.textColor = normalText;

            m_navigationItemStyle = new GUIStyle(EditorStyles.label)
            {
                fontSize = 12,
                alignment = TextAnchor.MiddleLeft
            };
            m_navigationItemStyle.normal.textColor = normalText;

            m_navigationItemSelectedStyle = new GUIStyle(m_navigationItemStyle)
            {
                fontStyle = FontStyle.Bold
            };
            m_navigationItemSelectedStyle.normal.textColor = selectedText;

            m_transparentButtonStyle = new GUIStyle(GUIStyle.none);
        }

        private void DrawStatusBar(Rect rect)
        {
            EditorGUI.DrawRect(rect, EditorGUIUtility.isProSkin ? new Color(0.15f, 0.15f, 0.15f) : new Color(0.83f, 0.83f, 0.83f));
            if (m_showRecipes)
            {
                GUI.Label(new Rect(rect.x + 8f, rect.y + 2f, rect.width - 16f, rect.height - 4f),
                    "资源管线配方  |  由 Flow 执行和持有原运行  |  失败不补偿、不重放", EditorStyles.miniLabel);
                return;
            }
            if (m_showOperations)
            {
                var operation = AssetOperationService.Observe();
                GUI.Label(new Rect(rect.x + 8f, rect.y + 2f, rect.width - 16f, rect.height - 4f),
                    "资源批量操作  |  " + operation.status + "  |  首错停止，无自动重试", EditorStyles.miniLabel);
                return;
            }
            if (m_showSpriteReplace)
            {
                GUI.Label(new Rect(rect.x + 8f, rect.y + 2f, rect.width - 16f, rect.height - 4f),
                    "Sprite 引用替换  |  预览后执行  |  失败停止并记录错误，由用户处理后重新开始", EditorStyles.miniLabel);
                return;
            }
            if (m_showWorkbench)
            {
                GUI.Label(new Rect(rect.x + 8f, rect.y + 2f, rect.width - 16f, rect.height - 4f),
                    "资源工作台  |  收藏按当前项目与用户保存  |  审计快捷入口仅填充目标，点击开始检查后执行", EditorStyles.miniLabel);
                return;
            }
            if (!m_pages.TryGetValue(m_currentMode, out IAuditPage page)) return;

            AuditResultSet result = page.CurrentResult;
            string state = page.IsRunning ? "检查中" : result.Items.Count > 0 ? "检查完成" : "就绪";
            string text = $"状态：{state}  |  页面：{AuditNames.GetTitle(m_currentMode)}  |  模板：{result.ConfigTemplateName}  |  结果：{result.Items.Count} 项  |  忽略：{result.IgnoredCount} 项  |  耗时：{result.ElapsedSeconds:F2}s";
            GUI.Label(new Rect(rect.x + 8f, rect.y + 2f, rect.width - 16f, rect.height - 4f), text, EditorStyles.miniLabel);
        }
    }
}
