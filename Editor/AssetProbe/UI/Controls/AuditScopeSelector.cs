using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal enum AuditPrefabScope
    {
        PrefabFolder,
        SelectedPrefab
    }

    internal enum AuditColliderScope
    {
        PrefabFolder,
        SelectedPrefab,
        CurrentScene,
        SelectedRoot
    }

    /// <summary>
    /// 资产审计页面共享的检查范围行绘制器。只负责范围选择和同一行的依赖输入，业务扫描逻辑由页面负责。
    /// </summary>
    internal static class AuditScopeSelector
    {
        public static bool DrawRow<T>(string label, ref T value, IReadOnlyList<T> options,
            Func<T, string> displayName, Action<T> drawInput) where T : struct
        {
            if (options == null || options.Count == 0) return false;

            int currentIndex = 0;
            for (int i = 0; i < options.Count; i++)
            {
                if (EqualityComparer<T>.Default.Equals(options[i], value))
                {
                    currentIndex = i;
                    break;
                }
            }

            var names = new GUIContent[options.Count];
            for (int i = 0; i < options.Count; i++)
            {
                string name = displayName != null ? displayName(options[i]) : options[i].ToString();
                names[i] = new GUIContent(name ?? string.Empty);
            }

            EditorGUILayout.BeginHorizontal();
            int selectedIndex = EditorGUILayout.Popup(new GUIContent(label), currentIndex, names,
                GUILayout.Width(Mathf.Max(170f, EditorGUIUtility.labelWidth + 20f)));
            T selected = options[Mathf.Clamp(selectedIndex, 0, options.Count - 1)];
            bool changed = !EqualityComparer<T>.Default.Equals(selected, value);
            if (changed) value = selected;
            drawInput?.Invoke(value);
            EditorGUILayout.EndHorizontal();
            return changed;
        }

        public static void DrawFixedRow(string label, string scopeName, Action drawInput)
        {
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField(new GUIContent(label), new GUIContent(scopeName),
                GUILayout.Width(Mathf.Max(170f, EditorGUIUtility.labelWidth + 20f)));
            drawInput?.Invoke();
            EditorGUILayout.EndHorizontal();
        }

        public static string GetDisplayName<T>(T value) where T : struct
        {
            switch (value.ToString())
            {
                case "CurrentScene": return "当前场景";
                case "LoadedScenes": return "已加载场景";
                case "SelectedRoot": return "选中节点及子节点";
                case "PrefabFolder": return "Prefab目录";
                case "SelectedPrefab": return "选中Prefab";
                default: return value.ToString();
            }
        }
    }
}
