using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotInputProbeWindow : EditorWindow
    {
        public int First;
        public int Second;
        internal Color Background = Color.magenta;
        private void OnGUI()
        {
            EditorGUI.DrawRect(new Rect(0, 0, position.width, position.height), Background);
            var first = new Rect(15, 30, 120, 25);
            var second = new Rect(15, 65, 120, 25);
            if (GUI.Button(first, "Stop")) First++;
            if (GUI.Button(second, "Stop")) Second++;
            if (Event.current.type == EventType.Repaint)
            {
                using (var frame = UPilotWindowInputRegistry.BeginFrame(this))
                {
                    frame.Add("Stop", "Button", first, new Rect(Vector2.zero, position.size), true);
                    frame.Add("Stop", "Button", second, new Rect(Vector2.zero, position.size), true);
                    frame.Add("Disabled", "Button", new Rect(15, 100, 120, 25), new Rect(Vector2.zero, position.size), false);
                    frame.Add("Clipped", "Button", new Rect(15, 300, 120, 25), new Rect(Vector2.zero, position.size), true);
                }
            }
        }
    }

    public sealed class UPilotWindowGeometryMarkerProbe : EditorWindow
    {
        internal const int MarkerThickness = 8;

        private void OnGUI()
        {
            var width = Mathf.Max(1f, position.width);
            var height = Mathf.Max(1f, position.height);
            EditorGUI.DrawRect(new Rect(0, 0, width, height), Color.magenta);
            EditorGUI.DrawRect(new Rect(0, 0, MarkerThickness, height), Color.red);
            EditorGUI.DrawRect(new Rect(width - MarkerThickness, 0, MarkerThickness, height), Color.green);
            EditorGUI.DrawRect(new Rect(0, 0, width, MarkerThickness), Color.blue);
            EditorGUI.DrawRect(new Rect(0, height - MarkerThickness, width, MarkerThickness), Color.yellow);
        }
    }

    public sealed class UPilotWindowInputContractTests
    {




        private static UPilotBridge CreateIsolatedModeBridge()
        {
            // Constructors restore shared state and subscribe live callbacks; do neither here.
            var bridge = (UPilotBridge)FormatterServices.GetUninitializedObject(typeof(UPilotBridge));
            var compile = (UPilotCompileService)FormatterServices.GetUninitializedObject(typeof(UPilotCompileService));
            typeof(UPilotCompileService).GetField("_lastErrors", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(compile, new List<CompileErrorItemPayload>());
            SetIsolatedModeField(bridge, "_compileService", compile);
            SetIsolatedModeField(bridge, "_businessHost", new UPilotBridgeBusinessHost(bridge, compile, false));
            SetIsolatedModeField(bridge, "_mainThreadQueue", new ConcurrentQueue<Action>());
            SetIsolatedModeField(bridge, "_producerEpoch", "isolated-mode-test");
            SetIsolatedModeField(bridge, "_stateSequence", 100L);
            SetIsolatedModeField(bridge, "_lastMainThreadPumpAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return bridge;
        }

        private static void SetIsolatedModeField(UPilotBridge bridge, string name, object value) =>
            typeof(UPilotBridge).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(bridge, value);









        public sealed class ScrollProbe : EditorWindow
        {
            public Vector2 Scroll;
            public int Clicks;
            private void OnGUI()
            {
                var clip = new Rect(10, 15, 240, 150);
                var button = new Rect(20, 350, 130, 25);
                Scroll = GUI.BeginScrollView(clip, Scroll, new Rect(0, 0, 210, 600));
                if (GUI.Button(button, "Scrolled action")) Clicks++;
                GUI.EndScrollView();
                if (Event.current.type == EventType.Repaint)
                {
                    using (var frame = UPilotWindowInputRegistry.BeginFrame(this))
                        frame.Add("Scrolled action", "Button",
                            new Rect(clip.position + button.position - Scroll, button.size), clip, GUI.enabled);
                }
            }
        }





        public sealed class MixedInputProbe : EditorWindow
        {
            public int ToolkitClicks;
            public int ImguiClicks;
            public void CreateGUI()
            {
                var button = new UnityEngine.UIElements.Button(() => ToolkitClicks++) { name = "toolkit", text = "Toolkit" };
                button.style.height = 40;
                rootVisualElement.Add(button);
                var imgui = new UnityEngine.UIElements.IMGUIContainer(() =>
                {
                    if (GUILayout.Button("IMGUI", GUILayout.Height(40))) ImguiClicks++;
                }) { name = "imgui" };
                imgui.style.height = 60;
                rootVisualElement.Add(imgui);
            }
        }
















    }
}
