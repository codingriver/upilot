using CodingRiver.UPilot.Flow.Editor;
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
namespace CodingRiver.UPilot.Flow
{
    /// <summary>Standalone UTF fixture utility. It owns no Flow run, UiSession or business sequencing.
    /// The test owns the returned window and must close it in teardown. Flow plans use their declared Host fixture.</summary>
    public static class FlowTestWindowHost
    {
        private static Type ResolveType(string name)
        {
            var types = TypeCache.GetTypesDerivedFrom<EditorWindow>()
                .Where(t => !t.IsAbstract && (t.FullName == name || t.AssemblyQualifiedName == name)).ToArray();
            if (types.Length != 1) throw new UPilotFlowException(ErrorCodes.HostWindowTypeInvalid,
                "An exact, unambiguous EditorWindow type is required: " + name);
            return types[0];
        }
        public static async Task<(EditorWindow window, VisualElement root)> OpenAsync(HostWindowDefinition definition)
        {
            if (definition == null) throw new ArgumentNullException(nameof(definition));
            if (System.Threading.SynchronizationContext.Current == null)
                throw new InvalidOperationException("FLOW_TEST_WINDOW_MAIN_THREAD_REQUIRED");
            var type = ResolveType(definition.Type);
            if (definition.ReopenIfOpen)
                foreach (var old in Resources.FindObjectsOfTypeAll(type).Cast<EditorWindow>()) old.Close();
            bool existing = Resources.FindObjectsOfTypeAll(type).Length != 0;
            var window = EditorWindow.GetWindow(type);
            window.Show();
            if (!existing && !window.docked)
                window.position = FlowFixtureWindowPlacement.CenteredRect(Vector2.Max(window.position.size, window.minSize));
            type.GetMethod("PrepareForAutomatedTest", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null)?.Invoke(window, null);
            double deadline = EditorApplication.timeSinceStartup + 10;
            while (window != null && window.rootVisualElement?.panel == null && EditorApplication.timeSinceStartup < deadline)
                await Task.Yield();
            if (window == null || window.rootVisualElement?.panel == null)
                throw new UPilotFlowException(ErrorCodes.FixtureRootMissing, "The test window did not attach before its deadline.");
            return (window, window.rootVisualElement);
        }
    }
}
