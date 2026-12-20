using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal static class UPilotWindowPlacement
    {
        internal static T Open<T>(string title, Vector2 minimumSize, Vector2? openingSize = null)
            where T : EditorWindow
        {
            bool alreadyOpen = EditorWindow.HasOpenInstances<T>();
            var window = EditorWindow.GetWindow<T>(title);
            window.minSize = minimumSize;
            if (!alreadyOpen)
            {
                var mainWindow = EditorGUIUtility.GetMainWindowPosition();
                var size = Vector2.Max(openingSize ?? window.position.size, minimumSize);
                // Keep the top and left edges visible when the window is larger than its host.
                var offset = Vector2.Max(Vector2.zero, (mainWindow.size - size) * 0.5f);
                window.position = new Rect(mainWindow.position + offset, size);
            }

            return window;
        }
    }
}
