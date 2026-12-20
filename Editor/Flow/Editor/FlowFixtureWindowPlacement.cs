using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow.Editor
{
    public static class FlowFixtureWindowPlacement
    {
        /// <summary>Calculate a floating fixture's position at the time it is shown.</summary>
        public static Rect CenteredRect(Vector2 size)
        {
            var mainWindow = EditorGUIUtility.GetMainWindowPosition();
            var offset = Vector2.Max(Vector2.zero, (mainWindow.size - size) * 0.5f);
            return new Rect(mainWindow.position + offset, size);
        }

        /// <summary>Show a newly allocated fixture window as a floating utility window.</summary>
        public static void ShowUtility(EditorWindow window, Vector2 size)
        {
            window.ShowUtility();
            window.position = CenteredRect(Vector2.Max(size, window.minSize));
        }
    }
}
