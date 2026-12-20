using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static CodingRiver.UPilot.Acceptance.UPilotRuntimeUiUguiFixture;

namespace CodingRiver.UPilot.Acceptance
{
    // Real components and callbacks. Only the factory creates UI and only in an owned PlayMode fixture.
    public sealed class GestureEventRecorder : MonoBehaviour, IPointerDownHandler, IPointerUpHandler,
        IPointerClickHandler, IBeginDragHandler, IDragHandler, IEndDragHandler, IDropHandler
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        static void Register()
        {
            UPilotRuntimeUiFixtureOwner.Factories["gestures"] = CreateGestures;
#if UNITY_EDITOR
            // Only the explicit interruption probe requests a reload, after the first real Drag.
            UPilotRuntimeUiFixtureOwner.Factories["gestures-reload"] = id => {
                var owner = CreateGestures(id);
                owner.Backend = "gestures-reload";
                owner.transform.Find("item").GetComponent<GestureEventRecorder>().reloadOnDrag = true;
                return owner;
            };
#endif
        }

        public bool reloadOnDrag;
        static readonly string Domain = System.Guid.NewGuid().ToString("N");
        public UPilotRuntimeUiFixtureOwner fixture;
        public List<string> events => name == "item" ? fixture.gestures.item : fixture.gestures.slot;
        void OnEnable()
        {
            if (fixture && name == "item" && !string.IsNullOrEmpty(fixture.gestures.beforeReload))
                fixture.gestures.afterReload = Domain;
        }
        public readonly List<int> frames = new();
        public Text result;
        public GameObject details;
        double pressed;
        bool held;
        void Update()
        {
            if (held && details && !details.activeSelf && Time.realtimeSinceStartupAsDouble - pressed >= .9)
            {
                details.SetActive(true);
                result.text = "details";
            }
        }
        public void OnPointerDown(PointerEventData e) { held = true; pressed = Time.realtimeSinceStartupAsDouble; events.Add("down"); }
        public void OnPointerUp(PointerEventData e)
        {
            held = false;
            events.Add("up");
        }
        public void OnPointerClick(PointerEventData e)
        {
            events.Add("click" + e.clickCount);
            if (result) result.text = e.clickCount == 2 ? "used" : "clicked";
        }
        public void OnBeginDrag(PointerEventData e) { held = false; events.Add("begin"); }
        public void OnDrag(PointerEventData e)
        {
            events.Add("drag");
            frames.Add(Time.frameCount);
#if UNITY_EDITOR
            if (!reloadOnDrag) return;
            reloadOnDrag = false;
            fixture.gestures.beforeReload = Domain;
            events.Add("reload-request");
            UnityEditor.EditorUtility.RequestScriptReload();
#endif
        }
        public void OnEndDrag(PointerEventData e) => events.Add("end");
        public void OnDrop(PointerEventData e)
        {
            events.Add("drop");
            if (result && e.pointerDrag && e.pointerDrag.name == "item")
                result.text = events.Count == 1 ? "equipped" : "duplicate";
        }

        public static UPilotRuntimeUiFixtureOwner CreateGestures(string id)
        {
            var owner = CreateCanvas(id, "gestures");
            Build(owner, owner.transform);
            return owner;
        }

        internal static void Build(UPilotRuntimeUiFixtureOwner owner, Transform root, bool horizontal = false)
        {
            owner.gestures = new UPilotRuntimeUiFixtureOwner.GestureEvidence();
            var font = BuiltinFont();
            var result = Text(root, "result", "initial", font, false);
            Position(result.rectTransform, -122);
            foreach (var name in new[] { "item", "slot" })
            {
                var cell = Control(root, name, 0, true);
                var r = (RectTransform)cell.transform;
                r.sizeDelta = new Vector2(96, 40);
                r.anchoredPosition = new Vector2(name == "item" ? -75 : 75, -68);
                var recorder = cell.AddComponent<GestureEventRecorder>();
                recorder.fixture = owner;
                recorder.result = result;
            }
            var list = Control(root, "shop", 43, true);
            var view = (RectTransform)list.transform;
            view.sizeDelta = new Vector2(280, 152);
            list.AddComponent<RectMask2D>();
            var scroll = list.AddComponent<ScrollRect>();
            scroll.horizontal = horizontal;
            scroll.vertical = !horizontal;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 12;
            var content = (RectTransform)Control(view, "content", 0, false).transform;
            content.anchorMin = content.anchorMax = content.pivot = new Vector2(.5f, 1);
            content.sizeDelta = horizontal ? new Vector2(50 * 112, 152) : new Vector2(280, 50 * 48);
            if (horizontal) content.anchorMin = content.anchorMax = content.pivot = new Vector2(0, .5f);
            scroll.content = content;
            scroll.viewport = view;
            for (int i = 0; i < 50; ++i)
            {
                string name = "goods" + i;
                var button = Button(content, name, name, 0, () => result.text = name);
                var r = (RectTransform)button.transform;
                r.anchorMin = r.anchorMax = new Vector2(.5f, 1);
                r.anchoredPosition = new Vector2(0, -24 - i * 48);
                r.sizeDelta = new Vector2(264, 44);
                if (horizontal)
                {
                    r.anchorMin = r.anchorMax = new Vector2(0, .5f);
                    r.anchoredPosition = new Vector2(56 + i * 112, 0);
                    r.sizeDelta = new Vector2(104, 120);
                }
            }
            var close = Button(root, "close", "Close details", -68, () => result.text = "closed");
            close.onClick.AddListener(() => close.gameObject.SetActive(false));
            close.gameObject.SetActive(false);
            root.Find("item").GetComponent<GestureEventRecorder>().details = close.gameObject;
        }
    }
}
