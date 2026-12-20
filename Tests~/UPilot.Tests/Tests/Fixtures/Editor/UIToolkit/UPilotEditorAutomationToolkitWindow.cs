#if UNITY_EDITOR && UPILOT
using System;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
namespace CodingRiver.UPilot.Acceptance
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
            minSize = new Vector2(560, 480);
#endif
        }

        [MenuItem("UPilot/开发工具/验收/UI Toolkit/Mark active form")]
        private static void MarkForm()
        {
            var window = focusedWindow as UPilotEditorAutomationToolkitWindow;
            if (!window) throw new InvalidOperationException("Focus the UI Toolkit acceptance window first.");
            window.rootVisualElement.Q<Label>("menu-state").text = "Menu received";
        }

        private void CreateGUI()
        {
            var bar = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            _tabs = new[]
            {
                new Button(ShowForm) { name = "fixture-form", text = "表单与字段" },
                new Button(ShowCollections) { name = "fixture-collections", text = "集合与布局" },
                new Button(ShowInput) { name = "fixture-input", text = "菜单与输入" },
                new Button(() => SelectPage(3, true)) { name = "fixture-version", text = "版本专项" },
                new Button(() => SelectPage(4, true)) { name = "fixture-drag", text = "跨窗拖放" },
                new Button(() => SelectPage(5, true)) { name = "fixture-capture", text = "截图" }
            };
            foreach (var tab in _tabs)
            {
                tab.style.flexGrow = 1;
                tab.style.flexBasis = 0;
                tab.style.height = 22;
                bar.Add(tab);
            }
#if !UNITY_6000_3_OR_NEWER
            _tabs[1].style.display = DisplayStyle.None;
#endif
#if !UNITY_2022_3 && !UNITY_6000_3 && !UNITY_6000_4
            _tabs[3].style.display = DisplayStyle.None;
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
                case 3:
                    BuildVersionPage();
                    break;
                case 4:
                    _content.Add(new Label("Drag source") {
                        name = "source-region", style = { width = 160, height = 80 }
                    });
                    break;
                case 5:
                    _content.Add(new Label("Capture window") { name = "capture-target" });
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
            int changes = 0, focuses = 0, keys = 0;
            var events = new Label { name = "input-events" };
            void Report() => events.text = $"changes={changes} focus={focuses} keys={keys}";
            Report();
            input.RegisterCallback<FocusInEvent>(_ => { focuses++; Report(); });
            input.RegisterCallback<KeyDownEvent>(_ => { keys++; Report(); }, TrickleDown.TrickleDown);
            input.RegisterValueChangedCallback(change => { Draft = change.newValue; changes++; Report(); });
            var saved = new Label(Saved) { name = "saved" };
            var actions = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            var counts = new Label("0/0") { name = "save-counts" };
            actions.Add(new Button(() => { Save(); saved.text = Saved; counts.text = $"{SaveClicks}/{NoEffectClicks}"; }) { name = "save", text = "Save" });
            actions.Add(new Button(() => { NoEffectClicks++; counts.text = $"{SaveClicks}/{NoEffectClicks}"; }) { name = "no-effect", text = "No effect" });
            actions.Add(saved);
            actions.Add(counts);
            _content.Add(input);
            _content.Add(events);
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
            examples.Add(new Label("Menu idle") { name = "menu-state" });
            var unavailable = new Button { name = "inactive-action", text = "Disabled" };
            unavailable.SetEnabled(false);
            examples.Add(unavailable);
            var options = new Foldout { name = "options", text = "Options", value = false };
            options.Add(new Label("Advanced") { name = "advanced" });
            examples.Add(options);
            examples.Add(new Label("Hidden") { name = "hidden-label", style = { display = DisplayStyle.None } });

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

        private void BuildVersionPage()
        {
            var choice = new DropdownField("Choice", new System.Collections.Generic.List<string> { "Alpha", "Beta" }, 0)
                { name = "choice-dropdown" };
            var mask = new MaskField
                { name = "feature-mask", choices = new System.Collections.Generic.List<string> { "One", "Two", "Three" }, value = 0 };
            var view = new MultiColumnListView { name = "scene-tree", style = { height = 80 } };
            var column = new Column { name = "node", title = "Node", width = 180 };
            view.columns.Add(column);
            var split = new TwoPaneSplitView(0, 180, TwoPaneSplitViewOrientation.Horizontal)
                { name = "workspace-split", style = { height = 72 } };
            var left = new VisualElement();
            var right = new VisualElement();
            left.Add(new Label("Left"));
            right.Add(new Label("Right"));
            split.Add(left);
            split.Add(right);
            var key = new VisualElement { name = "key-target", focusable = true, style = { height = 22 } };
            var keyStatus = new Label("Key idle") { name = "key-receipt" };
            key.Add(keyStatus);
            key.RegisterCallback<KeyUpEvent>(e => keyStatus.text = e.keyCode.ToString());
            var receipt = new Label { name = "version-receipt" };
            _content.Add(choice);
            _content.Add(mask);
            _content.Add(view);
            _content.Add(split);
            _content.Add(key);
            _content.Add(receipt);
            receipt.schedule.Execute(() => receipt.text = FormattableString.Invariant(
                $"{choice.value}/{mask.value}/{column.width.value}/{split.fixedPaneInitialDimension}")).Every(40);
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
            var deviceText = new TextField("Input device") { name = "device-text" };
            var chordReceipt = new Label("0/0") { name = "device-chord-receipt" };
            int chordDown = 0, chordUp = 0;
            deviceText.RegisterCallback<KeyDownEvent>(e => {
                if (e.keyCode == KeyCode.F9 && e.shiftKey) chordReceipt.text = $"{++chordDown}/{chordUp}";
            }, TrickleDown.TrickleDown);
            deviceText.RegisterCallback<KeyUpEvent>(e => {
                if (e.keyCode == KeyCode.F9 && e.shiftKey) chordReceipt.text = $"{chordDown}/{++chordUp}";
            }, TrickleDown.TrickleDown);
            _content.Add(deviceText);
            _content.Add(chordReceipt);
            Readback();
#if UNITY_6000_3_OR_NEWER
            var controls = new ScrollView();
            controls.style.flexGrow = 1;
            _content.Add(controls);
            ToolkitInputControls.Build(controls, rootVisualElement);
#endif
        }
    }

}
#endif
