// SPDX-License-Identifier: MIT
using System;
using TMPro;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.UGUILayout
{
    [InitializeOnLoad] internal static class UGUILayoutTmpAdapter
    {
        private static readonly IDisposable Registration;
        static UGUILayoutTmpAdapter()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            Registration = UGUILayoutAdapters.Register("tmpText", Create, typeof(TextMeshProUGUI));
            AssemblyReloadEvents.beforeAssemblyReload += () => Registration?.Dispose();
        }
        private static RectTransform Create(RectTransform parent, LayoutParameters p)
        {
            if (!TMP_Settings.defaultFontAsset) throw new InvalidOperationException("UGUI_TMP_FONT_REQUIRED: Configure a TMP default font; no package or essentials are imported automatically.");
            var go = new GameObject(GameObjectUtility.GetUniqueNameForSibling(parent, string.IsNullOrEmpty(p.name) ? "TMP Text" : p.name), typeof(RectTransform));
            Undo.RegisterCreatedObjectUndo(go, "UGUI TMP Text"); var rect = (RectTransform)go.transform; Undo.SetTransformParent(rect, parent, "UGUI TMP parent");
            rect.localRotation = Quaternion.identity; rect.localScale = Vector3.one; rect.localPosition = Vector3.zero; rect.sizeDelta = new Vector2(p.width, p.height);
            var text = Undo.AddComponent<TextMeshProUGUI>(go); text.text = p.text; text.font = TMP_Settings.defaultFontAsset; text.color = p.color; text.raycastTarget = p.raycastTarget; text.alignment = TextAlignmentOptions.Center;
            return rect;
        }
    }
}
