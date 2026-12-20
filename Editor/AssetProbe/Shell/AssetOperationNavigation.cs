using System;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>Optional host diagnostics and read-only navigation; never opens editing documents or executes an operation.</summary>
    public static class AssetOperationNavigation
    {
        // The host owns daily-log selection and missing-file reporting. Standalone AssetProbe does not guess paths.
        public static Action RevealLogFile;

        internal static Object ResolveTarget(string objectId, string assetPath, string sourceAssetPath = null)
        {
            if (!string.IsNullOrEmpty(objectId) && GlobalObjectId.TryParse(objectId, out var stableId))
            {
                var target = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(stableId);
                if (target != null) return target;
            }
            var asset = LoadNavigationAsset(assetPath);
            return asset != null ? asset : LoadNavigationAsset(sourceAssetPath);
        }

        private static Object LoadNavigationAsset(string path)
        {
            if (string.IsNullOrEmpty(path) || !(path == "Assets" || path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal)) ||
                path.Contains('\\') || path.Contains(':') || Array.Exists(path.Split('/'), segment => segment == ".." || segment == "." || segment == "")) return null;
            // Loading the persistent asset for Ping does not open a Scene/Prefab Stage or load editable Prefab contents.
            return AssetDatabase.LoadMainAssetAtPath(path);
        }

        internal static void Ping(string objectId, string assetPath, string sourceAssetPath = null)
        {
            var target = ResolveTarget(objectId, assetPath, sourceAssetPath);
            if (target == null) throw new InvalidOperationException("原对象及记录的资源路径已不可定位；未打开、重建或修改任何资源。");
            EditorGUIUtility.PingObject(target);
        }

        internal static void OpenLogLocation()
        {
            var reveal = RevealLogFile;
            if (reveal == null) throw new InvalidOperationException("当前宿主未提供文件日志位置，请在 Console 查看错误。");
            reveal();
        }
    }
}
