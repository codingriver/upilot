// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace CodingRiver.UPilot.UGUILayout
{
    public static class UGUILayoutIdentity
    {
        private static readonly string Domain = Guid.NewGuid().ToString("N");
        private static readonly Dictionary<string, UnityEngine.Object> Ephemeral = new Dictionary<string, UnityEngine.Object>();
        public static string Id(UnityEngine.Object value)
        {
            if (!value) return "";
            var gameObject = value as GameObject ?? (value as Component)?.gameObject;
            // Prefab Stage is a transient preview scene. Its scene-form GlobalObjectId is
            // not resolvable by Unity's ordinary global resolver, and must not bind to a
            // replacement Stage opened later under the same asset GUID/local file ID.
            bool stageObject = gameObject && PrefabStageUtility.GetPrefabStage(gameObject) != null;
            if (!stageObject)
            {
                var persistent = GlobalObjectId.GetGlobalObjectIdSlow(value);
                if (persistent.targetObjectId != 0 && persistent.assetGUID.ToString() != "00000000000000000000000000000000") return persistent.ToString();
            }
            foreach (var pair in Ephemeral) if (ReferenceEquals(pair.Value, value)) return pair.Key;
            var id = "ugui:" + Domain + ":" + Guid.NewGuid().ToString("N");
            Ephemeral.Add(id, value);
            return id;
        }
        public static UnityEngine.Object Resolve(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (id.StartsWith("ugui:", StringComparison.Ordinal)) return Ephemeral.TryGetValue(id, out var value) && value ? value : null;
            return GlobalObjectId.TryParse(id, out var parsed) ? GlobalObjectId.GlobalObjectIdentifierToObjectSlow(parsed) : null;
        }
        public static RectTransform Rect(string id)
        {
            var value = Resolve(id);
            var rect = value as RectTransform ?? (value as GameObject)?.GetComponent<RectTransform>();
            if (!rect) throw new InvalidOperationException("UGUI_TARGET_MISSING: " + id);
            return rect;
        }
        public static LayoutObjectInfo Inspect(RectTransform rect) => new LayoutObjectInfo {
            id = Id(rect), name = rect.name, parentId = Id(rect.parent), scene = rect.gameObject.scene.path,
            prefabPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(rect), siblingIndex = rect.GetSiblingIndex(),
            active = rect.gameObject.activeSelf, size = rect.rect.size, anchorMin = rect.anchorMin, anchorMax = rect.anchorMax,
            pivot = rect.pivot, localPosition = rect.localPosition, localScale = rect.localScale, localEuler = rect.localEulerAngles,
            driver = rect.drivenByObject ? rect.drivenByObject.GetType().FullName : ""
        };
    }
}
