using System;
using CodingRiver.UPilot.UGUILayout;
using Codingriver.AssetProbe.Editor;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [InitializeOnLoad]
    internal static class AssetProbeLayoutAdapter
    {
        static AssetProbeLayoutAdapter()
        {
            UGUILayoutNavigation.OpenSpriteReplace = source => AssetProbeWindow.OpenSpriteReplace(source);
            SpriteReplaceService.DocumentAdmissionFailure = DocumentAdmissionFailure;
        }

        internal static string DocumentAdmissionFailure(string path)
        {
            foreach (var document in UGUILayoutRuntime.QueryDocuments(limit: 500).documents)
            {
                var root = UGUILayoutIdentity.Resolve(document.rootId);
                if (!root || EditorUtility.IsPersistent(root)) continue;
                var component = root as Component;
                var gameObject = root as GameObject;
                string scenePath = component ? component.gameObject.scene.path : gameObject ? gameObject.scene.path : null;
                if (string.Equals(document.assetPath, path, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(scenePath) && string.Equals(scenePath, path, StringComparison.OrdinalIgnoreCase)))
                    return "UGUILayout 正在编辑此资源文档，请先关闭文档：" + path;
            }
            return null;
        }
    }
}
