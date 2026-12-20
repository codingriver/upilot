// SPDX-License-Identifier: MIT
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public sealed partial class AssetProbeWindow
    {
        private bool m_showSpriteReplace;
        private bool m_showOperations;
        private bool m_showRecipes;
        private AssetOperationPage m_operationPage;
        private IAssetProbeRecipePage m_recipePage;
        private AssetOperationPage OperationPage => m_operationPage ?? (m_operationPage = new AssetOperationPage(Repaint));
        private SpriteReplacePage m_spriteReplacePage;
        private SpriteReplacePage SpriteReplacePage => m_spriteReplacePage ??
            (m_spriteReplacePage = new SpriteReplacePage(Repaint));

        /// <summary>Open typed parameters and, optionally, their already accepted preview. Never starts a write.</summary>
        public static void OpenOperation(string operationId, object typedParameters, string taskId = null)
        {
            if (!AuditPluginRuntime.Observe().enabled) throw new InvalidOperationException("请先启用 AssetProbe 资源工作台。");
            OpenPluginWindow();
            var window = GetWindow<AssetProbeWindow>();
            window.SetWorkbenchVisible(false); window.m_showOperations = true;
            window.OperationPage.Prefill(operationId, typedParameters, taskId);
            window.Repaint();
        }

        /// <summary>Navigation only. It neither scans nor writes assets.</summary>
        public static void OpenSpriteReplace(Sprite source = null, string[] paths = null)
        {
            if (!AuditPluginRuntime.Observe().enabled)
            {
                PackageDiagnostics.Log("AssetProbe", LogType.Error, "[AssetProbe] 请先启用 AssetProbe 资源工作台。");
                return;
            }
            OpenPluginWindow();
            var window = GetWindow<AssetProbeWindow>();
            window.SetWorkbenchVisible(false);
            window.m_showSpriteReplace = true;
            window.SpriteReplacePage.Prefill(source, paths);
            window.Repaint();
        }

        private void DrawEditingNavigation()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                GUILayout.Label("资源编辑", EditorStyles.miniBoldLabel);
                if (GUILayout.Toggle(m_showSpriteReplace, "Sprite 引用替换", EditorStyles.miniButton,
                    GUILayout.Height(28f)) && !m_showSpriteReplace)
                {
                    SetWorkbenchVisible(false);
                    m_showSpriteReplace = true;
                }
                if (GUILayout.Toggle(m_showOperations, "资源批量操作", EditorStyles.miniButton, GUILayout.Height(28f)) && !m_showOperations)
                {
                    SetWorkbenchVisible(false);
                    m_showOperations = true;
                }
                if (GUILayout.Toggle(m_showRecipes, "资源管线配方", EditorStyles.miniButton, GUILayout.Height(28f)) && !m_showRecipes)
                {
                    SetWorkbenchVisible(false);
                    m_showRecipes = true;
                }
            }
        }

        [MenuItem("Assets/AssetProbe/替换此 Sprite", false, 2002)]
        private static void OpenSelectedSpriteReplace() => OpenSpriteReplace(Selection.activeObject as Sprite);

        [MenuItem("Assets/AssetProbe/替换此 Sprite", true)]
        private static bool CanOpenSelectedSpriteReplace() => AuditPluginRuntime.Observe().enabled &&
            Selection.activeObject is Sprite && EditorUtility.IsPersistent(Selection.activeObject);

        [MenuItem("Assets/AssetProbe/在所选 Prefab 范围替换 Sprite", false, 2003)]
        private static void OpenSelectedSpriteScope() => OpenSpriteReplace(null, SelectedSpriteScopes());

        [MenuItem("Assets/AssetProbe/在所选 Prefab 范围替换 Sprite", true)]
        private static bool CanOpenSelectedSpriteScope() => AuditPluginRuntime.Observe().enabled &&
            SelectedSpriteScopes().Length != 0;

        internal static string[] SelectedSpriteScopes() => Selection.objects
            .Where(EditorUtility.IsPersistent).Select(AssetDatabase.GetAssetPath)
            .Where(path => path.StartsWith("Assets/", StringComparison.Ordinal) || path == "Assets")
            .Where(path => AssetDatabase.IsValidFolder(path) || path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            .Distinct().ToArray();
    }
}
