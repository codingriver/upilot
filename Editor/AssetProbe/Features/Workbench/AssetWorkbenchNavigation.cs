// SPDX-License-Identifier: MIT
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    // Navigation prepares a page draft. Only its existing Start action can accept a scan.
    internal interface IAuditTargetPage
    {
        bool TrySetTarget(Object target, out string error);
    }

    internal static class AssetWorkbenchNavigation
    {
        internal static IEnumerable<AuditMode> GetSupportedModes(Object target)
        {
            if (target == null || !EditorUtility.IsPersistent(target)) yield break;
            string path = AssetDatabase.GetAssetPath(target);
            if (string.IsNullOrEmpty(path)) yield break;
            bool folder = AssetDatabase.IsValidFolder(path);
            if (folder && (path == "Assets" || path.StartsWith("Assets/", StringComparison.Ordinal))) yield return AuditMode.CleanupCandidates;
            if (!folder)
            {
                yield return AuditMode.DirectDependency;
                yield return AuditMode.RecursiveDependency;
                yield return AuditMode.DependencyHierarchy;
                yield return AuditMode.DirectReverseDependency;
                yield return AuditMode.RecursiveReverseDependency;
                yield return AuditMode.ReverseDependencyHierarchy;
                if (target is Sprite) yield return AuditMode.SpriteExactReference;
            }
            if (folder || target is GameObject && path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                yield return AuditMode.PrefabNested;
                yield return AuditMode.PrefabVariant;
                yield return AuditMode.PrefabOverride;
                yield return AuditMode.PrefabReference;
                yield return AuditMode.PrefabColliderStatistics;
                if (folder) yield return AuditMode.PrefabDependencyHealth;
            }
        }

        internal static bool ValidateTarget(Object target, AuditMode mode, bool running, out string error)
        {
            if (running) { error = "该页面正在检查，请结束原检查后再切换目标。"; return false; }
            if (!GetSupportedModes(target).Contains(mode))
            { error = "当前资源不适用于此审计页面。"; return false; }
            error = null;
            return true;
        }

        internal static void AddAuditMenuItems(GenericMenu menu, Object target, Action<Object, AuditMode> navigate)
        {
            if (target is Sprite sprite)
                menu.AddItem(new GUIContent("资源编辑/替换此 Sprite"), false,
                    () => AssetProbeWindow.OpenSpriteReplace(sprite));
            var modes = GetSupportedModes(target).ToArray();
            if (modes.Length == 0) { menu.AddDisabledItem(new GUIContent("无适用审计")); return; }
            foreach (AuditMode mode in modes)
            {
                AuditMode selectedMode = mode;
                menu.AddItem(new GUIContent("审计/" + AuditNames.GetTitle(mode)), false,
                    () => navigate(target, selectedMode));
            }
        }

        internal static void Navigate(Object target, AuditMode mode) => AssetProbeWindow.OpenAuditTarget(target, mode);

        internal static void AddFavorite(Object target)
        {
            if (!AuditPluginRuntime.Observe().enabled) return;
            if (!AssetWorkbenchIdentity.TryCreate(target, out var entry, out var error))
            { PackageDiagnostics.Log("AssetProbe", LogType.Error, "[AssetProbe] 无法收藏资源：" + error); return; }
            // Keep an existing user-defined group when the same resource is bookmarked again.
            var store = AssetWorkbenchStore.Shared;
            string group = store.Favorites.FirstOrDefault(item => item.Id == entry.Id)?.group ?? "";
            store.AddFavorite(entry, group);
        }

        internal static Object ResolveResultAsset(AuditResultItem item)
        {
            if (item == null) return null;
            // Findings about scene/prefab components refer to their containing asset here.
            if (!string.IsNullOrEmpty(item.Guid))
            {
                var exact = AssetWorkbenchIdentity.Resolve(new AssetWorkbenchEntry
                    { guid = item.Guid, localFileId = item.LocalFileId });
                if (exact != null && !(exact is Component)) return exact;
                if (exact == null && item.LocalFileId != 0) return null;
                string currentPath = AssetDatabase.GUIDToAssetPath(item.Guid);
                return string.IsNullOrEmpty(currentPath) ? null : AssetDatabase.LoadMainAssetAtPath(currentPath);
            }
            string path = !string.IsNullOrEmpty(item.AssetPath) ? item.AssetPath : item.ScenePath;
            return string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadMainAssetAtPath(path);
        }
    }
}
