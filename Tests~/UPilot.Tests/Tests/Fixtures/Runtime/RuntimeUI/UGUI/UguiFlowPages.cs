using System;
using UnityEngine;
using UnityEngine.UI;
using static CodingRiver.UPilot.Acceptance.UPilotRuntimeUiUguiFixture;

namespace CodingRiver.UPilot.Acceptance
{
    public sealed class UguiFlowPages : MonoBehaviour
    {
        private UPilotRuntimeUiFixtureOwner owner;
        private Text title, receipt;
        private Transform body;
        private string selectedTab;
        private readonly Button[] tabs = new Button[RuntimeUiPages.Names.Length];
        private RectTransform indicator;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        private static void Register() => UPilotRuntimeUiFixtureOwner.Factories["pages-ugui"] = Create;

        private static UPilotRuntimeUiFixtureOwner Create(string id)
        {
            var root = CreateCanvas(id, "pages-ugui");
            var scaler = root.gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(740, 520);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;
            var pages = root.gameObject.AddComponent<UguiFlowPages>();
            pages.owner = root;
            root.PrepareScenario = pages.PrepareScenario;
            pages.Build();
            return root;
        }

        private static void Place(Transform target, float x, float y, float w, float h)
        {
            var rect = (RectTransform)target;
            rect.sizeDelta = new Vector2(w, h);
            rect.anchoredPosition = new Vector2(x, y);
        }

        private void Build()
        {
            var background = Control(transform, "background", 0, true).GetComponent<Image>();
            background.color = RuntimeUiPages.Background;
            background.raycastTarget = false;
            background.rectTransform.anchorMin = Vector2.zero;
            background.rectTransform.anchorMax = Vector2.one;
            background.rectTransform.offsetMin = background.rectTransform.offsetMax = Vector2.zero;
            int index = 0;
            foreach (string tabName in RuntimeUiPages.Names)
            {
                var tab = Button(transform, "tab-" + tabName, tabName, 0, () => Show(RuntimeUiPages.DefaultScenario(tabName)));
                tabs[index] = tab;
                tab.GetComponentInChildren<Text>().fontSize = 16;
                Place(tab.transform, -270, 231 - index++ * 33, 160, 29);
            }
            var mark = Control(transform, "active-tab", 0, true).GetComponent<Image>();
            mark.color = Color.white;
            mark.raycastTarget = false;
            indicator = mark.rectTransform;
            indicator.anchorMin = Vector2.zero;
            indicator.anchorMax = Vector2.up;
            indicator.offsetMin = Vector2.zero;
            indicator.offsetMax = new Vector2(5, 0);
            title = Text(transform, "page", "", BuiltinFont(), false);
            title.fontSize = 24;
            title.fontStyle = FontStyle.Bold;
            title.color = RuntimeUiPages.Highlight;
            receipt = Text(transform, "receipt", "", BuiltinFont(), false);
            receipt.fontSize = 16;
            receipt.color = RuntimeUiPages.Caption;
            Place(title.transform, 90, 204, 440, 46);
            Place(receipt.transform, 90, -212, 470, 46);
            Show("states");
        }

        private void LateUpdate()
        {
            if (receipt) receipt.text = RuntimeUiPages.Receipt(owner);
        }

        private void PrepareScenario(string scenario)
        {
            if (RuntimeUiPages.TabFor(scenario) != selectedTab)
                throw new InvalidOperationException("Select the runtime UI tab before resetting its scenario.");
            Show(scenario);
        }

        private void Show(string page)
        {
            if (body)
            {
                body.name = "retiring";
                body.gameObject.SetActive(false);
                Destroy(body.gameObject);
            }
            RuntimeUiPages.Reset(owner, page);
            selectedTab = RuntimeUiPages.TabFor(page);
            title.text = page;
            // The page stays selected when the EventSystem transfers focus to a form field.
            for (int i = 0; i < tabs.Length; i++)
            {
                bool selected = RuntimeUiPages.Names[i] == selectedTab;
                var tab = tabs[i];
                tab.targetGraphic.color = selected ? RuntimeUiPages.Highlight : RuntimeUiPages.Tab;
                var caption = tab.GetComponentInChildren<Text>();
                caption.color = selected ? RuntimeUiPages.Ink : RuntimeUiPages.Caption;
                caption.fontStyle = selected ? FontStyle.Bold : FontStyle.Normal;
                if (selected) indicator.SetParent(tab.transform, false);
            }
            body = Control(transform, "body", 0, false).transform;
            Place(body, 90, 0, 480, 360);
            if (page == "values")
            {
                var tick = Control(body, "toggle", 80, true);
                var toggle = tick.AddComponent<Toggle>();
                toggle.targetGraphic = tick.GetComponent<Image>();
                var caption = Text(tick.transform, "caption", "Music off", BuiltinFont(), true);
                toggle.isOn = false;
                toggle.onValueChanged.AddListener(on => caption.text = on ? "Music on" : "Music off");
                var track = Control(body, "volume", 0, true);
                var knob = Control(track.transform, "knob", 0, true);
                Place(knob.transform, 0, 0, 18, 40);
                knob.GetComponent<Image>().color = Color.cyan;
                var slider = track.AddComponent<Slider>();
                slider.handleRect = (RectTransform)knob.transform;
                slider.targetGraphic = knob.GetComponent<Image>();
                slider.maxValue = 100;
                slider.value = 25;
            }
            else if (page is "states" or "click" or "input" or "fast-input" or "focus")
            {
                BuildForm(owner, body);
                var counter = Text(body, "changes", "0", BuiltinFont(), false);
                Place(counter.rectTransform, 188, 120, 64, 40);
                int changes = 0;
                body.Find("input").GetComponent<InputField>().onValueChanged.AddListener(_ => counter.text = (++changes).ToString());
                body.Find("no-effect").GetComponent<Button>().interactable = page != "states";
                Button(body, "covered", "Covered", -120, () => owner.NoEffectClicks++);
                Control(body, "shield", -120, true);
            }
            else GestureEventRecorder.Build(owner, body, page == "horizontal");
        }
    }
}
