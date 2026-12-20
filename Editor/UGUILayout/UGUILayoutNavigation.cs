using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

namespace CodingRiver.UPilot.UGUILayout
{
    // Optional adapters register navigation only; opening another page has no asset effects.
    public static class UGUILayoutNavigation
    {
        public static Action<Sprite> OpenSpriteReplace;
        public static Action<UnityEngine.Object> OpenPropertyTrace;
    }

    public sealed partial class UGUILayoutWindow
    {
        private void DrawRelatedTools()
        {
            var selected = Selected;
            var target = selected.Length == 1 ? selected[0] : null;
            var selectedImage = target ? target.GetComponent<Image>() : null;
            var source = selectedImage ? selectedImage.sprite : null;
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!source || UGUILayoutNavigation.OpenSpriteReplace == null))
                    if (GUILayout.Button("跨 Prefab 替换此 Sprite"))
                        try { UGUILayoutNavigation.OpenSpriteReplace(source); } catch (Exception error) { Report(error); }
                using (new EditorGUI.DisabledScope(!target || UGUILayoutNavigation.OpenPropertyTrace == null))
                    if (GUILayout.Button("追踪此对象"))
                        try { UGUILayoutNavigation.OpenPropertyTrace(target); } catch (Exception error) { Report(error); }
            }
        }
    }
}
