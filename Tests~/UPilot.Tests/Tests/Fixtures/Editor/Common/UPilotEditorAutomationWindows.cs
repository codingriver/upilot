#if UNITY_EDITOR && UPILOT
using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
namespace CodingRiver.UPilot.Acceptance
{
    public sealed class UPilotEditorAutomationImguiWindow : UPilotEditorAutomationWindow
    {
        public const string DisplayTitle = "UPilot · Editor IMGUI";
        public static readonly Vector2 OpeningSize = new Vector2(500, 440);
        [SerializeField] private int _page;
        private static readonly string[] Pages = { "基础控件", "保存与焦点" };

        private void OnEnable()
        {
            ApplyTitle(DisplayTitle);
            minSize = new Vector2(400, 300);
            wantsMouseMove = true;
        }

        public void ShowSavePage()
        {
            _page = 1;
            Repaint();
        }

        private string _projectName = "";
        private string _notes = "";
        private bool _enableFeature = false;
        private int _qualityIndex = 0;
        private float _scaleValue = 1.0f;
        private string _statusLabel = "Ready";
        private int _doubleClickCount, _generateClicks;
        private Rect _generateRect, _scrollRect;
        private bool _hoverReceived, _rightClickReceived, _doubleClickPressed, _f2Received, _shiftF3Received;

        private readonly string[] _qualityOptions = { "Low", "Medium", "High", "Ultra" };

        private string _focusedControl;
        private bool _clearDemoFocus;

        public void PrepareDemoCase()
        {
            _page = 0;
            _clearDemoFocus = true;
            ResetDemo();
        }

        private int _updates, _repaintRequests, _repaints, _mouseDowns, _keyDowns;
        private double _lastUpdateAt, _lastRepaintRequestAt, _lastRepaintAt;
        private void Update()
        {
            if (!Owned || string.IsNullOrEmpty(OwnerRunId)) return;
            _updates++;
            _lastUpdateAt = EditorApplication.timeSinceStartup;
            _repaintRequests++;
            _lastRepaintRequestAt = _lastUpdateAt;
            Repaint();
        }
        public string LayoutEvidenceJson() => Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            runId = OwnerRunId, windowHandle = UPilotWindowInputRegistry.Handle(this),
            updateCount = _updates, lastUpdateAt = _lastUpdateAt,
            repaintRequestCount = _repaintRequests, lastRepaintRequestAt = _lastRepaintRequestAt,
            repaintCount = _repaints, lastRepaintAt = _lastRepaintAt,
            observedAt = EditorApplication.timeSinceStartup,
            lastRepaintAge = EditorApplication.timeSinceStartup - _lastRepaintAt,
            mouseDownCount = _mouseDowns, keyDownCount = _keyDowns,
            draft = Draft, saved = Saved, saveClicks = SaveClicks, noEffectClicks = NoEffectClicks,
        });
        private void OnGUI()
        {
            if (_clearDemoFocus)
            {
                GUI.FocusControl(null);
                _clearDemoFocus = false;
            }
            if (Event.current.type == EventType.MouseDown) _mouseDowns++;
            if (Event.current.type == EventType.KeyDown) _keyDowns++;
            int page = GUI.Toolbar(new Rect(12, 6, position.width - 24, 24), _page, Pages);
            if (page != _page)
            {
                _page = page;
                GUI.FocusControl(null);
                ResetDemo();
                Draft = Saved = "original";
                SaveClicks = NoEffectClicks = 0;
                Repaint();
                return;
            }

            if (_page == 0)
            {
                // Clear stale controls from the other page; the public IMGUI selector uses
                // Unity's real GUILayout controls on the demo page.
                if (Event.current.type == EventType.Repaint)
                    using (UPilotWindowInputRegistry.BeginFrame(this)) { }
                DrawDemo();
                return;
            }

            var input = new Rect(20, 44, 350, 25);
            var save = new Rect(20, 83, 150, 28);
            var noEffect = new Rect(200, 83, 150, 28);
            var saved = new Rect(20, 126, 350, 25);
            GUI.SetNextControlName("input");
            Draft = GUI.TextField(input, Draft);
            if (GUI.Button(save, "Save")) Save();
            if (GUI.Button(noEffect, "No effect")) NoEffectClicks++;
            GUI.Label(saved, Saved);
            _focusedControl = GUI.GetNameOfFocusedControl();
            GUI.Label(new Rect(20, 159, 350, 25), "Focus: " + (_focusedControl ?? ""));
            GUI.Label(new Rect(20, 184, 350, 25), $"MouseDown: {_mouseDowns}    KeyDown: {_keyDowns}");
            GUI.Label(new Rect(20, 209, 350, 25), $"Update: {_updates}    Repaint: {_repaints}");
            if (Event.current.type != EventType.Repaint) return;
            using (var frame = UPilotWindowInputRegistry.BeginFrame(this))
            {
                var clip = new Rect(Vector2.zero, position.size);
                Rect WindowRect(Rect rect) => new Rect(GUIUtility.GUIToScreenPoint(rect.position) - position.position, rect.size);
                frame.Add("input", "TextField", WindowRect(input), clip, true, Draft, () => _focusedControl == "input", () => Draft);
                frame.Add("save", "Button", WindowRect(save), clip, true);
                frame.Add("no-effect", "Button", WindowRect(noEffect), clip, true);
                frame.Add("saved", "Label", WindowRect(saved), clip, true, Saved);
            }
            _repaints++;
            _lastRepaintAt = EditorApplication.timeSinceStartup;
        }

        private void DrawDemo()
        {
            bool demoKey = ObserveDemoKeyboard(Event.current);
            GUILayout.Space(40);

            // Project name field
            GUILayout.BeginHorizontal();
            GUILayout.Label("Project Name:", GUILayout.Width(100));
            GUI.SetNextControlName("project-name-field");
            _projectName = GUILayout.TextField(_projectName, GUILayout.Width(250));
            GUILayout.EndHorizontal();
            _notes = GUI.TextArea(new Rect(372, 40, 112, 44), _notes);

            GUILayout.Space(8);

            // Feature toggle
            GUILayout.BeginHorizontal();
            GUILayout.Label("Enable Feature:", GUILayout.Width(100));
            GUI.SetNextControlName("feature-toggle");
            _enableFeature = GUILayout.Toggle(_enableFeature, "");
            GUILayout.EndHorizontal();

            GUILayout.Space(8);

            // Quality popup
            GUILayout.BeginHorizontal();
            GUILayout.Label("Quality:", GUILayout.Width(100));
            GUI.SetNextControlName("quality-popup");
            _qualityIndex = EditorGUILayout.Popup(_qualityIndex, _qualityOptions, GUILayout.Width(250));
            GUILayout.EndHorizontal();

            GUILayout.Space(8);

            // Scale slider
            GUILayout.BeginHorizontal();
            GUILayout.Label("Scale:", GUILayout.Width(100));
            GUI.SetNextControlName("scale-slider");
            _scaleValue = GUILayout.HorizontalSlider(_scaleValue, 0.5f, 2.0f, GUILayout.Width(200));
            GUILayout.Label(_scaleValue.ToString("F2"), GUILayout.Width(50));
            GUILayout.EndHorizontal();

            GUILayout.Space(16);

            // Action buttons
            GUILayout.BeginHorizontal();
            GUI.SetNextControlName("generate-button");
            var input = Event.current;
            EventType eventType = input.type;
            bool rightClick = false;
            if (_generateRect.Contains(input.mousePosition))
            {
                if (eventType == EventType.MouseMove) _hoverReceived = true;
                rightClick = input.button == 1 && eventType == EventType.MouseUp;
                if (input.button == 0 && eventType == EventType.MouseDown)
                    _doubleClickPressed = input.clickCount == 2;
            }
            bool generateClicked = GUILayout.Button("Generate", GUILayout.Width(120), GUILayout.Height(30));
            if (eventType == EventType.Repaint) _generateRect = GUILayoutUtility.GetLastRect();
            if (generateClicked && (eventType != EventType.MouseUp || input.button == 0))
            {
                _generateClicks++;
                if (_doubleClickPressed) _doubleClickCount++;
                OnGenerateClicked();
            }

            GUI.SetNextControlName("reset-button");
            if (GUILayout.Button("Reset", GUILayout.Width(120), GUILayout.Height(30)))
            {
                OnResetClicked();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(16);

            // Status label
            GUILayout.BeginVertical("box");
            GUI.SetNextControlName("status-label");
            GUILayout.Label($"Status: {_statusLabel}", EditorStyles.wordWrappedLabel);
            GUILayout.EndVertical();

            // Scroll view demo
            GUILayout.Space(10);
            GUILayout.Label("Log Output", EditorStyles.boldLabel);
            _scrollPosition = GUILayout.BeginScrollView(_scrollPosition, GUILayout.Height(80));
            GUILayout.Label(_logText, EditorStyles.miniLabel);
            GUILayout.Space(160);
            GUILayout.EndScrollView();
            if (eventType == EventType.Repaint) _scrollRect = GUILayoutUtility.GetLastRect();
            GUI.Label(new Rect(_scrollRect.x + 8, _scrollRect.y + 48, 90, 20), "Scroll probe");
            GUI.Label(new Rect(10, 381, 112, 20), _hoverReceived ? "Hover received" : "No hover");
            GUI.Label(new Rect(124, 381, 145, 20), _rightClickReceived ? "Right click received" : "No right click");
            GUI.Label(new Rect(270, 381, 214, 20), _doubleClickCount == 1
                ? $"Double click: {_generateClicks} activations" : "No double click");
            GUI.Label(new Rect(10, 402, 112, 20), _scrollPosition.y > 0 ? "Scroll moved" : "No scrolling");
            GUI.Label(new Rect(124, 402, 145, 20), _f2Received ? "F2 received" : "No F2");
            GUI.Label(new Rect(270, 402, 214, 20), _shiftF3Received ? "Shift+F3 received" : "No Shift+F3");
            if (rightClick)
            {
                _rightClickReceived = true;
                input.Use();
            }
            if (demoKey && input.type != EventType.Used) input.Use();
        }

        private bool ObserveDemoKeyboard(Event input)
        {
            if ((input.type != EventType.KeyDown && input.type != EventType.KeyUp)
                || GUI.GetNameOfFocusedControl() != "project-name-field") return false;
            if (input.keyCode == KeyCode.F2 && input.modifiers == EventModifiers.None)
            {
                if (input.type == EventType.KeyDown) _f2Received = true;
                return true;
            }
            if (input.keyCode == KeyCode.F3 && input.modifiers == EventModifiers.Shift)
            {
                if (input.type == EventType.KeyDown) _shiftF3Received = true;
                return true;
            }
            return false;
        }

        private Vector2 _scrollPosition;
        private string _logText = "Waiting for actions...\n";

        private void OnGenerateClicked()
        {
            _statusLabel = FormattableString.Invariant($"Generated: {_projectName}, Quality={_qualityOptions[_qualityIndex]}, Scale={_scaleValue:F2}, DoubleClicks={_doubleClickCount}");
            _logText += $"[{System.DateTime.Now:HH:mm:ss}] Generated project: {_projectName}\n";
            if (_enableFeature)
            {
                _logText += $"  Feature enabled.\n";
            }
        }

        private void OnResetClicked()
        {
            _projectName = "";
            _notes = "";
            _enableFeature = false;
            _qualityIndex = 0;
            _scaleValue = 1.0f;
            _statusLabel = "Reset";
            _logText += $"[{System.DateTime.Now:HH:mm:ss}] Reset all fields.\n";
        }

        /// <summary>
        /// Resets the window to initial state for automated tests.
        /// </summary>
        private void ResetDemo()
        {
            _projectName = "";
            _notes = "";
            _enableFeature = false;
            _qualityIndex = 0;
            _scaleValue = 1.0f;
            _statusLabel = "Ready";
            _doubleClickCount = 0;
            _generateClicks = 0;
            _hoverReceived = _rightClickReceived = _doubleClickPressed = _f2Received = _shiftF3Received = false;
            _logText = "";
            _scrollPosition = Vector2.zero;
            Repaint();
        }
    }

}
#endif
