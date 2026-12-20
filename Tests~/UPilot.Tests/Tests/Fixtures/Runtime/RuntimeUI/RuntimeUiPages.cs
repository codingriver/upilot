using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Acceptance
{
    // These receipts are computed from the real handlers. No page knows a Flow expectation.
    public static class RuntimeUiPages
    {
        public static readonly Color Background = new Color32(18, 27, 42, 255);
        public static readonly Color Tab = new Color32(43, 60, 82, 255);
        public static readonly Color Highlight = new Color32(93, 232, 211, 255);
        public static readonly Color Ink = new Color32(9, 42, 54, 255);
        public static readonly Color Caption = new Color32(230, 239, 250, 255);

        public static readonly string[] Names = { "form", "list", "gestures", "checkout" };

        public static string TabFor(string scenario) => scenario switch
        {
            "states" or "click" or "input" or "fast-input" or "focus" or "values" => "form",
            "swipe" or "wheel" or "horizontal" or "position" or "viewport" => "list",
            "drag" or "hold" or "double" => "gestures",
            "checkout" => "checkout",
            _ => throw new ArgumentException("Unknown runtime UI test scenario.", nameof(scenario))
        };

        public static string DefaultScenario(string tab) => tab switch
        {
            "form" => "states",
            "list" => "swipe",
            "gestures" => "drag",
            "checkout" => "checkout",
            _ => throw new ArgumentException("Unknown runtime UI tab.", nameof(tab))
        };

        public static void Reset(UPilotRuntimeUiFixtureOwner owner, string page)
        {
            owner.SaveClicks = owner.NoEffectClicks = owner.FocusLosses = 0;
            owner.Saved = "original";
            owner.InterruptNextInput = page == "focus";
            owner.gestures = null;
        }

        public static string Receipt(UPilotRuntimeUiFixtureOwner owner)
        {
            var events = owner.gestures;
            return events == null
                ? $"save={owner.SaveClicks} other={owner.NoEffectClicks} focus={owner.FocusLosses}"
                : $"drops={events.slot.Count} clicks={string.Join(",", events.item.FindAll(s => s.StartsWith("click", StringComparison.Ordinal)))}";
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        private static void Register()
        {
            UPilotRuntimeUiFixtureOwner.Factories["pages-toolkit"] = id => Create(id, true);
            UPilotRuntimeUiFixtureOwner.Factories["pages-texture"] = id => Create(id, false);
        }

        private static UPilotRuntimeUiFixtureOwner Create(string id, bool screen)
        {
            var owner = UPilotRuntimeUiFixtureOwner.CreateToolkit(id, screen);
            var document = owner.GetComponent<UIDocument>();
            var root = document.rootVisualElement;
            root.Clear();
            var panel = document.panelSettings;
            panel.scaleMode = PanelScaleMode.ScaleWithScreenSize;
            panel.referenceResolution = new Vector2Int(740, 520);
            panel.screenMatchMode = PanelScreenMatchMode.Expand;
            // Fill the panel, keeping the interaction area centered at its reference size.
            root.style.width = Length.Percent(100);
            root.style.height = Length.Percent(100);
            root.style.flexDirection = FlexDirection.Row;
            root.style.justifyContent = Justify.Center;
            root.style.alignItems = Align.Center;
            root.style.backgroundColor = Background;
            var tabs = new VisualElement { style = { width = 180, height = 520, paddingTop = 12 } };
            var content = new VisualElement { style = { width = 550, height = 520, paddingLeft = 12, paddingTop = 14 } };
            var title = new Label { name = "page", style = { fontSize = 24, height = 42, color = Highlight,
                unityFontStyleAndWeight = FontStyle.Bold } };
            var body = new VisualElement { style = { height = 378, width = 520 } };
            var receipt = new Label { name = "receipt", style = { fontSize = 16, color = Caption } };
            root.Add(tabs);
            root.Add(content);
            content.Add(title);
            content.Add(body);
            content.Add(receipt);
            string selectedTab = "";
            void Show(string page)
            {
                body.Clear();
                Reset(owner, page);
                selectedTab = TabFor(page);
                title.text = page;
                foreach (var tab in tabs.Children())
                {
                    bool selected = tab.name == "tab-" + selectedTab;
                    tab.style.backgroundColor = selected ? Highlight : Tab;
                    tab.style.color = selected ? Ink : Caption;
                    tab.style.unityFontStyleAndWeight = selected ? FontStyle.Bold : FontStyle.Normal;
                    tab.style.borderLeftColor = selected ? Color.white : Tab;
                }
                if (page == "values")
                {
                    body.Add(new Toggle("Music") { name = "toggle" });
                    body.Add(new Slider("Volume", 0, 100) { name = "volume", value = 25 });
                    body.Add(new IntegerField("Count") { name = "count", value = 3 });
                    body.Add(new TextField("Delayed") { name = "delayed", value = "old", isDelayed = true });
                    body.Add(new Button { name = "commit", text = "Commit" });
                }
                else if (page is "states" or "click" or "input" or "fast-input" or "focus")
                {
                    UPilotRuntimeUiFixtureOwner.BuildForm(owner, body);
                    var input = body.Q<TextField>("input");
                    int changes = 0;
                    var counter = new Label("0") { name = "changes" };
                    counter.style.position = Position.Absolute;
                    counter.style.top = 310;
                    body.Add(counter);
                    input.RegisterValueChangedCallback(_ => counter.text = (++changes).ToString());
                    body.Q<Button>("no-effect").SetEnabled(page != "states");
                    var covered = new Button { name = "covered", text = "Covered" };
                    var shield = new Label("Overlay") { name = "shield" };
                    foreach (var item in new VisualElement[] { covered, shield })
                    {
                        item.style.position = Position.Absolute;
                        item.style.top = 252;
                        item.style.left = 12;
                        item.style.width = 180;
                        item.style.height = 34;
                        body.Add(item);
                    }
                }
                else ToolkitGestureFixture.Build(owner, body, horizontal: page == "horizontal", holdOnly: page == "hold");
                // Keep the native controls' theme, but give labels drawn directly on the dark panel contrast.
                foreach (var child in body.Children())
                {
                    if (child is not Label label) continue;
                    label.style.color = Caption;
                    if (label.name is "item" or "slot" or "shield")
                    {
                        label.style.backgroundColor = Tab;
                        label.style.unityTextAlign = TextAnchor.MiddleCenter;
                    }
                }
                body.Query<Label>(className: "unity-base-field__label").ForEach(label => label.style.color = Caption);
                receipt.text = Receipt(owner);
            }
            owner.PrepareScenario = scenario =>
            {
                if (TabFor(scenario) != selectedTab)
                    throw new InvalidOperationException("Select the runtime UI tab before resetting its scenario.");
                Show(scenario);
            };
            foreach (string tabName in Names)
            {
                var tab = new Button(() => Show(DefaultScenario(tabName))) { name = "tab-" + tabName, text = tabName };
                var style = tab.style;
                style.width = 160;
                style.height = 29;
                style.marginTop = style.marginBottom = 2;
                style.marginLeft = 15;
                style.fontSize = 16;
                style.backgroundImage = StyleKeyword.None;
                style.borderTopWidth = style.borderBottomWidth = style.borderRightWidth = 0;
                style.borderLeftWidth = 5;
                style.borderTopLeftRadius = style.borderTopRightRadius = style.borderBottomLeftRadius = style.borderBottomRightRadius = 0;
                tabs.Add(tab);
            }
            receipt.schedule.Execute(() => receipt.text = Receipt(owner)).Every(40);
            Show("states");
            return owner;
        }
    }
}
