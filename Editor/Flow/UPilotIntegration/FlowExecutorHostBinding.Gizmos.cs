using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{






    internal sealed class FlowGizmosWindow
    {
        internal string id, view;
        internal EditorWindow native;
    }

    // Kept internal so isolated executor tests never mutate the actual Editor UI.
    internal interface IFlowUnityGizmosAccess
    {
        FlowGizmosWindow[] Find(bool scene, bool game);
        bool Read(FlowGizmosWindow window);
        void Set(FlowGizmosWindow window, bool enabled);
    }

    internal sealed class UnityFlowGizmosAccess : IFlowUnityGizmosAccess
    {
        private static readonly Type GameViewType = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
        private static readonly PropertyInfo GameDrawGizmos = GameViewType?.GetProperty("drawGizmos",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        public FlowGizmosWindow[] Find(bool scene, bool game) => Resources.FindObjectsOfTypeAll<EditorWindow>()
            .Where(w => w != null && ((scene && w is SceneView) || (game && w.GetType().FullName == "UnityEditor.GameView")))
            .Select(w => new FlowGizmosWindow
            {
                id = UPilotEntityIds.ToWireId(w).ToString(CultureInfo.InvariantCulture),
                view = w is SceneView ? "scene" : "game", native = w,
            }).ToArray();

        public bool Read(FlowGizmosWindow window)
        {
            RequireWindow(window);
            if (window.native is SceneView scene) return scene.drawGizmos;
            if (GameDrawGizmos?.GetGetMethod(true) == null) throw new MissingMemberException("GameView.drawGizmos getter is unavailable.");
            return (bool)GameDrawGizmos.GetValue(window.native);
        }

        public void Set(FlowGizmosWindow window, bool enabled)
        {
            RequireWindow(window);
            if (window.native is SceneView scene) scene.drawGizmos = enabled;
            else
            {
                if (GameDrawGizmos?.GetSetMethod(true) == null) throw new MissingMemberException("GameView.drawGizmos setter is unavailable.");
                GameDrawGizmos.SetValue(window.native, enabled);
            }
            window.native.Repaint();
        }

        private static void RequireWindow(FlowGizmosWindow window)
        {
            if (window.native == null || UPilotEntityIds.ToWireId(window.native).ToString(CultureInfo.InvariantCulture) != window.id)
                throw new InvalidOperationException("Gizmos target window is no longer available.");
        }
    }

}
