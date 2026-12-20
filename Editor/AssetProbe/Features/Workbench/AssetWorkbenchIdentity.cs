// SPDX-License-Identifier: MIT
using System;
using System.Globalization;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    internal static class AssetWorkbenchIdentity
    {
        internal static bool IsGuid(string value)
        {
            if (value == null || value.Length != 32) return false;
            bool nonzero = false;
            foreach (char character in value)
            {
                if (!Uri.IsHexDigit(character)) return false;
                nonzero |= character != '0';
            }
            return nonzero;
        }

        internal static bool TryCreate(Object target, out AssetWorkbenchEntry entry, out string error)
        {
            entry = null;
            error = string.Empty;
            if (target == null || !EditorUtility.IsPersistent(target))
            { error = "请选择 Project 中的资产或子资源。"; return false; }
            string path = AssetDatabase.GetAssetPath(target);
            if (!IsAssetPath(path) || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target, out string guid, out long localId) || !IsGuid(guid))
            { error = "该对象没有可持久化的资产 GUID 与 localFileId。"; return false; }
            entry = new AssetWorkbenchEntry
            { guid = guid.ToLowerInvariant(), localFileId = localId, name = target.name, path = path, group = string.Empty };
            return true;
        }

        internal static Object Resolve(AssetWorkbenchEntry entry)
        {
            if (entry == null || !IsGuid(entry.guid)) return null;
            string path = AssetDatabase.GUIDToAssetPath(entry.guid);
            if (!IsAssetPath(path)) return null;
            Object main = AssetDatabase.LoadMainAssetAtPath(path);
            if (Matches(main, entry)) return main;
            // Never substitute the main asset for a missing or changed subasset.
            foreach (Object candidate in AssetDatabase.LoadAllAssetsAtPath(path))
                if (Matches(candidate, entry)) return candidate;
            return null;
        }

        internal static bool TryResolveInput(string input, out Object target, out string error)
        {
            target = null;
            error = string.Empty;
            string value = (input ?? string.Empty).Trim().Replace('\\', '/');
            if (IsAssetPath(value)) target = AssetDatabase.LoadMainAssetAtPath(value);
            else if (IsGuid(value)) target = AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GUIDToAssetPath(value));
            else
            {
                int colon = value.IndexOf(':');
                if (colon == 32 && IsGuid(value.Substring(0, colon)) &&
                    long.TryParse(value.Substring(colon + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long localId))
                    target = Resolve(new AssetWorkbenchEntry { guid = value.Substring(0, colon), localFileId = localId });
                else
                { error = "请输入 Assets/Packages 资产路径、32 位 GUID 或 GUID:localFileId。"; return false; }
            }
            if (target == null)
            { error = "未找到该资产或精确子资源；它可能已删除或当前不可用。"; return false; }
            return true;
        }

        private static bool Matches(Object target, AssetWorkbenchEntry entry) => target != null &&
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target, out string guid, out long localId) &&
            string.Equals(guid, entry.guid, StringComparison.OrdinalIgnoreCase) && localId == entry.localFileId;

        private static bool IsAssetPath(string path)
        {
            if (string.IsNullOrEmpty(path) || !(path == "Assets" || path.StartsWith("Assets/", StringComparison.Ordinal) ||
                path.StartsWith("Packages/", StringComparison.Ordinal))) return false;
            foreach (string segment in path.Split('/'))
                if (segment == ".." || segment == "." || segment.Length == 0) return false;
            return true;
        }
    }
}
