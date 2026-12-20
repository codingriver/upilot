// SPDX-License-Identifier: MIT
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal static class AssetWorkbenchProjectMenu
    {
        private const string Root = "Assets/AssetProbe/";

        [MenuItem(Root + "在资源工作台中查看", false, 2000)]
        private static void Open() => Run(() => AssetProbeWindow.OpenWorkbench(Selection.activeObject));
        [MenuItem(Root + "在资源工作台中查看", true)]
        private static bool CanOpen() => Enabled() && Selection.activeObject != null && EditorUtility.IsPersistent(Selection.activeObject);

        [MenuItem(Root + "加入收藏", false, 2001)]
        private static void Favorite() => Run(() =>
        {
            var targets = Selection.objects.Where(EditorUtility.IsPersistent).Take(201).ToArray();
            if (targets.Length > 200) throw new InvalidOperationException("一次最多收藏 200 个资源，请缩小选区。");
            foreach (var target in targets)
            {
                AssetWorkbenchNavigation.AddFavorite(target);
                if (!string.IsNullOrEmpty(AssetWorkbenchStore.Shared.LastError)) break;
            }
        });
        [MenuItem(Root + "加入收藏", true)]
        private static bool CanFavorite() => CanCopy();

        [MenuItem(Root + "复制资源路径", false, 2010)]
        private static void CopyPaths() => Run(() => EditorGUIUtility.systemCopyBuffer = string.Join("\n",
            Selection.objects.Where(EditorUtility.IsPersistent).Select(AssetDatabase.GetAssetPath).Where(p => !string.IsNullOrEmpty(p)).Distinct()));
        [MenuItem(Root + "复制资源路径", true)]
        private static bool CanCopyPaths() => CanCopy();

        [MenuItem(Root + "复制 GUID", false, 2011)]
        private static void CopyGuids() => Run(() => EditorGUIUtility.systemCopyBuffer = string.Join("\n",
            Selection.objects.Where(EditorUtility.IsPersistent).Select(AssetDatabase.GetAssetPath)
                .Where(p => !string.IsNullOrEmpty(p)).Select(path => AssetDatabase.AssetPathToGUID(path)).Distinct()));
        [MenuItem(Root + "复制 GUID", true)]
        private static bool CanCopyGuids() => CanCopy();

        private static bool CanCopy() => Enabled() && Selection.objects.Any(EditorUtility.IsPersistent);
        private static bool Enabled() => AuditPluginRuntime.Observe().enabled;
        private static void Run(Action action)
        {
            if (!Enabled()) return;
            try { action(); }
            catch (Exception error) { PackageDiagnostics.LogException("AssetProbe", new InvalidOperationException("[AssetProbe] 资源快捷操作失败。", error)); }
        }
    }
}
