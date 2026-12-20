using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Acceptance
{
    public static class ToolkitGestureFixture
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        private static void Register() => UPilotRuntimeUiFixtureOwner.Factories["gestures-shared-panel"] = CreateSharedPanel;

        private static UPilotRuntimeUiFixtureOwner CreateSharedPanel(string runId)
        {
            var owner = UPilotRuntimeUiFixtureOwner.CreateToolkit(runId, true);
            var source = owner.GetComponent<UIDocument>();
            Build(owner, source.rootVisualElement);
            var targetObject = new GameObject("drop-document");
            targetObject.transform.SetParent(owner.transform, false);
            var target = targetObject.AddComponent<UIDocument>();
            target.panelSettings = source.panelSettings;
            var root = target.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.style.position = Position.Absolute;
            root.style.left = root.style.top = 0;
            root.style.width = Length.Percent(100);
            root.style.height = Length.Percent(100);
            var slot = source.rootVisualElement.Q("slot");
            slot.RemoveFromHierarchy();
            root.Add(slot);
            return owner;
        }

        static void Place(VisualElement element, float x, float y, float w, float h)
        {
            element.style.position = Position.Absolute;
            element.style.left = x;
            element.style.top = y;
            element.style.width = w;
            element.style.height = h;
        }

        public static UPilotRuntimeUiFixtureOwner Create(string runId)
        {
            var owner = UPilotRuntimeUiFixtureOwner.CreateToolkit(runId);
            owner.Backend = "gestures-toolkit";
            Build(owner, owner.GetComponent<UIDocument>().rootVisualElement);
            return owner;
        }

        internal static void Build(UPilotRuntimeUiFixtureOwner owner, VisualElement root, bool horizontal = false, bool holdOnly = false)
        {
            var evidence = owner.gestures = new UPilotRuntimeUiFixtureOwner.GestureEvidence();
            root.Clear();
            var shop = new ScrollView(horizontal ? ScrollViewMode.Horizontal : ScrollViewMode.Vertical) { name = "shop" };
            if (horizontal) shop.contentContainer.style.flexDirection = FlexDirection.Row;
            Place(shop, 5, 5, 485, 180);
            root.Add(shop);
            var result = new Label("initial") { name = "result" };
            Place(result, 20, 320, 250, 42);
            root.Add(result);
            for (int i = 0; i < 50; i++)
            {
                string name = "goods" + i;
                var button = new Button(() => result.text = name) { name = name, text = name };
                button.style.height = 48;
                if (horizontal) button.style.width = 112;
                button.style.flexShrink = 0;
                button.style.marginTop = button.style.marginBottom = 0;
                shop.Add(button);
            }

            var item = new Label("Item") { name = "item" };
            var slot = new Label("Slot") { name = "slot" };
            Place(item, 30, 200, 130, 60);
            Place(slot, 330, 200, 130, 60);
            root.Add(item);
            root.Add(slot);
            var slider = new Slider(0, 100) { name = "slider" };
            Place(slider, 20, 265, 400, 38);
            root.Add(slider);
            var close = new Button { name = "close", text = "Close" };
            Place(close, 30, 200, 130, 60);
            close.style.display = DisplayStyle.None;
            close.clicked += () => { close.style.display = DisplayStyle.None; result.text = "closed"; };
            root.Add(close);

            bool held = false;
            Vector2 origin = default;
            item.RegisterCallback<PointerDownEvent>(e => {
                item.CapturePointer(e.pointerId);
                evidence.item.Add("down");
                origin = e.position;
                held = true;
                item.schedule.Execute(() => {
                    if (!held) return;
                    close.style.display = DisplayStyle.Flex;
                    result.text = "details";
                }).StartingIn(850);
            });
            item.RegisterCallback<PointerMoveEvent>(e => {
                if ((e.pressedButtons & 1) == 0 || !item.HasPointerCapture(e.pointerId)) return;
                // The dedicated hold tab owns the captured press until Up/Cancel.
                // A desktop move during capture must not turn it into a drag.
                if (holdOnly) return;
                if (Vector2.Distance(e.position, origin) > 1) held = false;
                evidence.item.Add("move");
            });
            item.RegisterCallback<PointerCancelEvent>(e => {
                held = false;
                evidence.item.Add("cancel");
                item.ReleasePointer(e.pointerId);
            });
            item.RegisterCallback<PointerUpEvent>(e => {
                held = false;
                evidence.item.Add("up");
                item.ReleasePointer(e.pointerId);
                if (holdOnly || root.panel.Pick(e.position) != slot) return;
                evidence.slot.Add("drop");
                result.text = evidence.slot.Count == 1 ? "equipped" : "duplicate";
            });
            item.RegisterCallback<ClickEvent>(e => {
                evidence.item.Add("click" + e.clickCount);
                result.text = e.clickCount == 2 ? "used" : "clicked";
            });
        }
    }
}
