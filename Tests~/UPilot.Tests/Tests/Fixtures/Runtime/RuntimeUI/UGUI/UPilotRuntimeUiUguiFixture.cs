using System;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace CodingRiver.UPilot.Acceptance
{
    public static class UPilotRuntimeUiUguiFixture
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        private static void Register()
        {
            UPilotRuntimeUiFixtureOwner.Factories["ugui"] = Create;
            UPilotRuntimeUiFixtureOwner.Factories["gestures-camera"] = id => CreateCameraGestures(id, RenderMode.ScreenSpaceCamera);
            UPilotRuntimeUiFixtureOwner.Factories["gestures-world"] = id => CreateCameraGestures(id, RenderMode.WorldSpace);
        }

        private static UPilotRuntimeUiFixtureOwner CreateCameraGestures(string runId, RenderMode mode)
        {
            var owner = CreateCanvas(runId, "ugui");
            var cameraObject = new GameObject("UPilot UI fixture camera", typeof(Camera));
            owner.OwnedResources = new UnityEngine.Object[] { cameraObject };
            var camera = cameraObject.GetComponent<Camera>();
            camera.orthographic = true;
            camera.orthographicSize = Mathf.Max(220, 170f * Screen.height / Mathf.Max(Screen.width, 1));
            camera.transform.position = new Vector3(0, 0, -50);
            camera.depth = 100;
            var canvas = owner.GetComponent<Canvas>();
            canvas.renderMode = mode;
            canvas.worldCamera = camera;
            if (mode == RenderMode.WorldSpace)
            {
                var rect = (RectTransform)owner.transform;
                rect.sizeDelta = new Vector2(420, 380);
                rect.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                rect.localScale = Vector3.one;
            }
            GestureEventRecorder.Build(owner, owner.transform);
            return owner;
        }

        public static UPilotRuntimeUiFixtureOwner Create(string runId)
        {
            var owner = CreateCanvas(runId, "ugui");
            BuildForm(owner, owner.transform);
            return owner;
        }

        internal static void BuildForm(UPilotRuntimeUiFixtureOwner owner, Transform root)
        {
            var font = BuiltinFont();
            var inputObject = Control(root, "input", 120, true);
            var input = inputObject.AddComponent<InputField>();
            input.textComponent = Text(inputObject.transform, "text", "original", font, true);
            input.targetGraphic = inputObject.GetComponent<Image>();
            input.text = "original";
            var saved = Text(root, "saved", owner.Saved, font, false);
            Position(saved.rectTransform, -60);
            var save = Button(root, "save", "Save", 60, () => { owner.SaveClicks++; owner.Saved = input.text; saved.text = owner.Saved; });
            input.onValueChanged.AddListener(value => { if (owner.ConsumeFocusInterference(value)) EventSystem.current.SetSelectedGameObject(save.gameObject); });
            Button(root, "no-effect", "No effect", 0, () => owner.NoEffectClicks++);
        }

        public static UPilotRuntimeUiFixtureOwner CreateCanvas(string runId, string backend)
        {
            if (!Application.isPlaying) throw new InvalidOperationException("Runtime fixtures require PlayMode.");
            var root = new GameObject(UPilotRuntimeUiFixtureOwner.RootName, typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
            var owner = root.AddComponent<UPilotRuntimeUiFixtureOwner>(); owner.OwnerRunId = runId; owner.Backend = backend;
            var canvas = root.GetComponent<Canvas>(); canvas.renderMode = RenderMode.ScreenSpaceOverlay; canvas.sortingOrder = 30000;
            if (EventSystem.current == null)
            {
                var events = new GameObject("owned-event-system", typeof(EventSystem));
                events.transform.SetParent(root.transform, false);
            }
            return owner;
        }

        public static GameObject Control(Transform parent, string name, float top, bool image)
        {
            var go = new GameObject(name, typeof(RectTransform)); go.transform.SetParent(parent, false);
            Position((RectTransform)go.transform, top);
            if (image) go.AddComponent<Image>().color = new Color(.2f, .25f, .3f, 1);
            return go;
        }
        public static void Position(RectTransform rect, float y)
        { rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(.5f, .5f); rect.sizeDelta = new Vector2(300, 44); rect.anchoredPosition = new Vector2(0, y); }
        public static void Stretch(RectTransform rect)
        { rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one; rect.offsetMin = new Vector2(8, 3); rect.offsetMax = new Vector2(-8, -3); }
        public static UnityEngine.UI.Button Button(Transform parent, string name, string caption, float y, Action clicked)
        {
            var go = Control(parent, name, y, true); var button = go.AddComponent<UnityEngine.UI.Button>();
            button.targetGraphic = go.GetComponent<Image>();
            button.onClick.AddListener(() => clicked());
            var label = Text(go.transform, "caption", caption, BuiltinFont(), true);
            label.alignment = TextAnchor.MiddleCenter;
            return button;
        }
        public static Font BuiltinFont()
        {
#if UNITY_2022_2_OR_NEWER
            return Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
#else
            return Resources.GetBuiltinResource<Font>("Arial.ttf");
#endif
        }
        internal static Text Text(Transform parent, string name, string value, Font font, bool stretch)
        {
            var go = Control(parent, name, 0, false); var text = go.AddComponent<Text>();
            text.font = font; text.fontSize = 20; text.color = Color.white; text.text = value; text.raycastTarget = false;
            text.alignment = TextAnchor.MiddleLeft;
            if (stretch) Stretch(text.rectTransform);
            return text;
        }
    }
}
