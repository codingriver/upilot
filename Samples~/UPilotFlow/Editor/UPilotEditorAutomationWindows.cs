#if UNITY_EDITOR
using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
namespace CodingRiver.UPilot.Flow.Examples
{
    public abstract class UPilotEditorAutomationWindow : EditorWindow
    {
        [SerializeField] private string _fixtureTitle;
        [SerializeField] public bool Owned;
        [SerializeField] public string OwnerRunId = "";
        [SerializeField] public string Draft = "original";
        [SerializeField] public string Saved = "original";
        [SerializeField] public int SaveClicks;
        [SerializeField] public int NoEffectClicks;
        public void SetFixtureTitle(string title)
        {
            _fixtureTitle = title;
            titleContent = new GUIContent(title);
        }

        protected void ApplyTitle(string displayTitle) =>
            titleContent = new GUIContent(string.IsNullOrEmpty(_fixtureTitle) ? displayTitle : _fixtureTitle);

        protected void Save() { Saved = Draft; SaveClicks++; }
    }

    public sealed class UPilotEditorAutomationToolkitWindow : UPilotEditorAutomationWindow
    {
        public const string DisplayTitle = "UPilot · Editor UI Toolkit";
        public static readonly Vector2 OpeningSize = new Vector2(680, 760);

        [SerializeField] public string Token;
        [SerializeField] public int PointerDowns, KeyDowns, KeyUps, Wheels;
        [SerializeField] public Vector2 Delta;
        [SerializeField] private int _page;
        private VisualElement _content;
        private IDisposable _pageResources;
        private Button[] _tabs;

        private void OnEnable()
        {
            ApplyTitle(DisplayTitle);
#if UNITY_6000_3_OR_NEWER
            minSize = OpeningSize;
#else
            minSize = new Vector2(420, 300);
#endif
        }

        private void CreateGUI()
        {
            var bar = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            _tabs = new[]
            {
                new Button(ShowForm) { name = "fixture-form", text = "表单与字段" },
                new Button(ShowCollections) { name = "fixture-collections", text = "集合与布局" },
                new Button(ShowInput) { name = "fixture-input", text = "菜单与输入" }
            };
            foreach (var tab in _tabs)
            {
                tab.style.flexGrow = 1;
                bar.Add(tab);
            }
#if !UNITY_6000_3_OR_NEWER
            _tabs[1].style.display = DisplayStyle.None;
#endif
            rootVisualElement.Add(bar);
            _content = new VisualElement();
            _content.style.flexGrow = 1;
            _content.style.paddingLeft = 12;
            _content.style.paddingRight = 12;
            _content.style.paddingTop = 8;
            rootVisualElement.Add(_content);
            SelectPage(_page, reset: false);
        }

        public void ShowForm() => SelectPage(0, reset: true);
        public void ShowCollections() => SelectPage(1, reset: true);
        public void ShowInput() => SelectPage(2, reset: true);

        private void SelectPage(int page, bool reset)
        {
            _page = page;
            if (_content == null)
                return;

            _content.focusController?.focusedElement?.Blur();
            _content.Clear();
            DisposePage();
            for (int i = 0; i < _tabs.Length; i++)
                _tabs[i].style.unityFontStyleAndWeight = i == page ? FontStyle.Bold : FontStyle.Normal;

            switch (page)
            {
                case 0:
                    if (reset)
                    {
                        Draft = Saved = "original";
                        SaveClicks = NoEffectClicks = 0;
                    }
                    BuildFormPage();
                    break;
                case 1:
#if UNITY_6000_3_OR_NEWER
                    var collections = new ToolkitCollectionsPage();
                    _pageResources = collections;
                    collections.Build(_content);
#endif
                    break;
                case 2:
                    if (reset)
                    {
                        PointerDowns = KeyDowns = KeyUps = Wheels = 0;
                        Delta = Vector2.zero;
                    }
                    BuildInputPage();
                    break;
            }
        }

        private void OnDisable() => DisposePage();

        private void DisposePage()
        {
            _pageResources?.Dispose();
            _pageResources = null;
        }

        private void BuildFormPage()
        {
            var input = new TextField("Draft") { name = "input", value = Draft };
            input.RegisterValueChangedCallback(change => Draft = change.newValue);
            var saved = new Label(Saved) { name = "saved" };
            var actions = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            actions.Add(new Button(() => { Save(); saved.text = Saved; }) { name = "save", text = "Save" });
            actions.Add(new Button(() => NoEffectClicks++) { name = "no-effect", text = "No effect" });
            actions.Add(saved);
            _content.Add(input);
            _content.Add(actions);

            var panels = new VisualElement { style = { flexDirection = FlexDirection.Row, flexGrow = 1, minHeight = 0 } };
            var examples = new VisualElement { style = { flexGrow = 1, flexBasis = 0, marginRight = 8 } };
            var fields = new ScrollView { style = { flexGrow = 1, flexBasis = 0 } };
            panels.Add(examples);
            panels.Add(fields);
            _content.Add(panels);

            var username = new TextField("Username") { name = "username-input" };
            var password = new TextField("Password") { name = "password-input", isPasswordField = true };
            var status = new Label("Idle") { name = "status-label" };
            var submit = new Button { name = "login-button", text = "Login" };
            submit.RegisterCallback<MouseUpEvent>(_ => status.text =
                string.IsNullOrWhiteSpace(username.value) || string.IsNullOrWhiteSpace(password.value)
                    ? "Missing credentials"
                    : $"Welcome {username.value}");
            examples.Add(username);
            examples.Add(password);
            examples.Add(submit);
            examples.Add(status);

            var selectorSample = new VisualElement { name = "selector-sample" };
            var selectorList = new VisualElement { name = "selector-list" };
            foreach (string item in new[] { "Overview", "Reports", "Settings" })
            {
                var label = new Label(item);
                label.AddToClassList("selector-item");
                selectorList.Add(label);
            }
            selectorSample.Add(selectorList);
            var inspectStatus = new Label("Inspect ready") { name = "selector-status" };
            var inspect = new Button(() => inspectStatus.text = "Inspect ready")
            {
                name = "inspect-button", text = "Inspect", tooltip = "Inspect",
                userData = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["data-role"] = "primary"
                }
            };
            selectorSample.Add(inspect);
            selectorSample.Add(inspectStatus);
            examples.Add(selectorSample);

            var toastHost = new VisualElement { name = "toast-host" };
            IVisualElementScheduledItem dismiss = null;
            var showToast = new Button { name = "save-button", text = "Show temporary status" };
            showToast.RegisterCallback<MouseUpEvent>(_ =>
            {
                dismiss?.Pause();
                toastHost.Clear();
                toastHost.Add(new Label("Saved") { name = "toast-message" });
                dismiss = toastHost.schedule.Execute(toastHost.Clear).StartingIn(20000);
            });
            examples.Add(showToast);
            examples.Add(toastHost);

#if UNITY_6000_3_OR_NEWER
            var fieldPage = new ToolkitFieldsPage();
            _pageResources = fieldPage;
            fieldPage.Build(fields);
#endif
        }

        private void BuildInputPage()
        {
            var receiver = new VisualElement { name = "receiver", focusable = true, tabIndex = 0 };
            receiver.style.height = 44;
            receiver.style.minHeight = 44;
            receiver.Add(new Label("F8 / scroll") { pickingMode = PickingMode.Ignore });
            var receipt = new Label { name = "regression-input-receipt" };
            void Readback() => receipt.text = $"{KeyDowns}/{KeyUps}/{Wheels}/" +
                (Delta == new Vector2(1, 2) ? "matched" : "not-matched");
            receiver.RegisterCallback<PointerDownEvent>(_ => { PointerDowns++; receiver.Focus(); });
            receiver.RegisterCallback<KeyDownEvent>(e => { if (e.keyCode == KeyCode.F8) { KeyDowns++; Readback(); } });
            receiver.RegisterCallback<KeyUpEvent>(e => { if (e.keyCode == KeyCode.F8) { KeyUps++; Readback(); } });
            receiver.RegisterCallback<WheelEvent>(e => { Wheels++; Delta += new Vector2(e.delta.x, e.delta.y); Readback(); });
            _content.Add(receiver);
            _content.Add(receipt);
            Readback();
#if UNITY_6000_3_OR_NEWER
            var controls = new ScrollView();
            controls.style.flexGrow = 1;
            _content.Add(controls);
            ToolkitInputControls.Build(controls, rootVisualElement);
#endif
        }
    }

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
        }

        public void ShowSavePage()
        {
            _page = 1;
            Repaint();
        }

        private string _projectName = "";
        private bool _enableFeature = false;
        private int _qualityIndex = 0;
        private float _scaleValue = 1.0f;
        private string _statusLabel = "Ready";
        private int _doubleClickCount = 0;
        private float _lastClickTime = 0f;
        private const float DoubleClickThreshold = 0.3f;

        private readonly string[] _qualityOptions = { "Low", "Medium", "High", "Ultra" };

        private string _focusedControl;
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
            GUILayout.Space(40);

            // Project name field
            GUILayout.BeginHorizontal();
            GUILayout.Label("Project Name:", GUILayout.Width(100));
            GUI.SetNextControlName("project-name-field");
            _projectName = GUILayout.TextField(_projectName, GUILayout.Width(250));
            GUILayout.EndHorizontal();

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
            bool generateClicked = GUILayout.Button("Generate", GUILayout.Width(120), GUILayout.Height(30));
            if (generateClicked)
            {
                float now = Time.realtimeSinceStartup;
                if (now - _lastClickTime < DoubleClickThreshold)
                {
                    _doubleClickCount++;
                    _lastClickTime = 0f;
                }
                else
                {
                    _lastClickTime = now;
                }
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
            GUILayout.EndScrollView();
        }

        private Vector2 _scrollPosition;
        private string _logText = "Waiting for actions...\n";

        private void OnGenerateClicked()
        {
            _statusLabel = $"Generated: {_projectName}, Quality={_qualityOptions[_qualityIndex]}, Scale={_scaleValue:F2}, DoubleClicks={_doubleClickCount}";
            _logText += $"[{System.DateTime.Now:HH:mm:ss}] Generated project: {_projectName}\n";
            if (_enableFeature)
            {
                _logText += $"  Feature enabled.\n";
            }
        }

        private void OnResetClicked()
        {
            _projectName = "";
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
            _enableFeature = false;
            _qualityIndex = 0;
            _scaleValue = 1.0f;
            _statusLabel = "Ready";
            _doubleClickCount = 0;
            _lastClickTime = 0f;
            _logText = "";
            _scrollPosition = Vector2.zero;
            Repaint();
        }
    }

}
#endif
