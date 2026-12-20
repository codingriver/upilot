using System;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    // A native blocking dialog would also suspend EditorApplication.update for the original Flow.
    // Only this pending click awaits the decision. Closing, Reload and expiry are never approval.
    internal class FlowRunnerConfirmationWindow : EditorWindow
    {
        [NonSerialized] private TaskCompletionSource<bool> _decision;
        [NonSerialized] private Func<bool> _current;
        private string _description, _cancelLabel, _confirmLabel;
        private Vector2 _scroll;
        internal Task<bool> Decision => _decision.Task;
        internal static FlowRunnerConfirmationWindow OpenRescan(string text, Func<bool> current) =>
            ShowConfirmation<FlowRunnerConfirmationWindow>("Flow 测试项已变化", text, "暂不扫描", "重新扫描", current, new Vector2(450, 190));

        protected static T ShowConfirmation<T>(string title, string text, string cancelLabel, string confirmLabel, Func<bool> current, Vector2 size)
            where T : FlowRunnerConfirmationWindow
        {
            var window = CreateInstance<T>();
            window._description = text; window._current = current;
            window._decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            window._cancelLabel = cancelLabel; window._confirmLabel = confirmLabel;
            window.titleContent = new GUIContent(title);
            window.minSize = size;
            window.ShowUtility();
            return window;
        }
        protected void Update() { if (_current?.Invoke() != true) Close(); }
        protected void OnDisable() => _decision?.TrySetResult(false);
        protected void OnGUI()
        {
            if (Event.current.type == EventType.KeyDown && (Event.current.keyCode == KeyCode.Escape
                || Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter))
            { Event.current.Use(); Close(); return; }
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.HelpBox(_description ?? "此启动请求已失效。", MessageType.Warning);
            EditorGUILayout.EndScrollView();
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(_cancelLabel)) { Close(); return; }
                if (GUILayout.Button(_confirmLabel))
                { if (_current?.Invoke() == true) _decision?.TrySetResult(true); Close(); }
            }
        }
    }
}
