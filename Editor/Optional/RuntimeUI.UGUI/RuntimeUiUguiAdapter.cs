using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace CodingRiver.UPilot
{
    public interface IRuntimeUiTextInput
    {
        bool ReadOnly { get; }
        bool Focused { get; }
        void ProcessEvent(Event input);
        void RestoreSelection(int cursor, int anchor);
    }

    /// <summary>Shared EventSystem route used by optional uGUI and TMP adapters.</summary>
    public abstract class RuntimeUiUguiAdapterBase : IRuntimeUiAutomationAdapter, IRuntimeUiInputEventAdapter
    {
        public abstract string Backend { get; }
        protected abstract Component FindControl(GameObject owner);
        protected abstract IRuntimeUiTextInput TextInput(GameObject owner);
        protected static Component FindSelectableOrGraphic(GameObject owner)
        {
            var selectable = owner.GetComponents<Selectable>();
            if (selectable.Length > 1) throw RuntimeUiAutomationService.Error("RUNTIME_UI_COMPONENT_AMBIGUOUS", "The target has multiple selectable UI components.");
            if (selectable.Length == 1) return selectable[0];
            var graphics = owner.GetComponents<Graphic>();
            if (graphics.Length > 1) throw RuntimeUiAutomationService.Error("RUNTIME_UI_COMPONENT_AMBIGUOUS", "The target has multiple graphic UI components.");
            return graphics.SingleOrDefault();
        }
        protected virtual void ReadValue(GameObject owner, RuntimeUiObservation observation)
        {
            var input = owner.GetComponent<InputField>();
            var text = owner.GetComponent<Text>();
            var toggle = owner.GetComponent<Toggle>();
            var slider = owner.GetComponent<Slider>();
            if (input != null) { observation.hasValue = observation.hasText = true; observation.value = observation.text = input.text; }
            else if (text != null) { observation.hasText = true; observation.text = text.text; }
            else if (toggle != null)
            { observation.hasValue = true; observation.valueType = "boolean"; observation.value = toggle.isOn ? "true" : "false"; }
            else if (slider != null)
            { observation.hasValue = true; observation.valueType = "number"; observation.value = slider.value.ToString("R", CultureInfo.InvariantCulture); }
        }

        public RuntimeUiBinding Bind(GameObject owner, string elementName)
        {
            if (!string.IsNullOrEmpty(elementName))
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_SELECTOR_INVALID", "uGUI/TMP target identifies the exact control GameObject; elementName must be omitted.");
            var control = FindControl(owner);
            if (control == null) throw RuntimeUiAutomationService.Error("RUNTIME_UI_COMPONENT_MISSING", "The selected GameObject has no supported " + Backend + " control.");
            return new RuntimeUiBinding(owner, Backend, control);
        }

        protected void Verify(RuntimeUiBinding binding)
        {
            var control = binding.Control as Component;
            if (binding.Owner == null || control == null || control.gameObject != binding.Owner || FindControl(binding.Owner) != control)
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_TARGET_STALE", "The original runtime UI component was removed or replaced.");
        }

        private static Canvas CanvasFor(GameObject owner)
        {
            var graphic = owner.GetComponent<Graphic>();
            return graphic != null ? graphic.canvas : owner.GetComponentInParent<Canvas>();
        }

        // Overlay centers and root pixelRect share display coordinates. Screen
        // may temporarily describe an Editor dock instead of the Game view.
        internal static Rect Viewport(Canvas canvas, Rect screen) =>
            canvas.renderMode == RenderMode.ScreenSpaceOverlay && canvas.targetDisplay == 0
                ? canvas.rootCanvas.pixelRect : screen;

        protected static Vector2 ScreenPosition(GameObject owner)
        {
            var rect = owner.transform as RectTransform;
            var canvas = CanvasFor(owner);
            if (rect == null || canvas == null)
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_CANVAS_MISSING", "The UI control requires an active Canvas and RectTransform.");
            if (canvas.targetDisplay != 0)
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_DISPLAY_UNSUPPORTED", "Runtime UI events currently support Display 0 only.");
            return RectTransformUtility.WorldToScreenPoint(canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera,
                rect.TransformPoint(rect.rect.center));
        }

        private static GameObject TopHit(GameObject owner, Vector2 point)
        {
            var system = EventSystem.current;
            if (system == null) return null;
            var results = new List<RaycastResult>();
            system.RaycastAll(new PointerEventData(system) { position = point }, results);
            return results.Count > 0 ? results[0].gameObject : null;
        }

        private static string Identify(GameObject obj) => obj == null ? "" :
            UPilotEntityIds.ToWireId(obj) + "/" + RuntimeUiClickEvidence.Label(obj.name);

        private static string HitReason(GameObject owner, GameObject hit) => hit == null ? "noHit" :
            hit == owner || hit.transform.IsChildOf(owner.transform) ? "target" : "occluded";

        public RuntimeUiObservation Observe(RuntimeUiBinding binding)
        {
            Verify(binding);
            var owner = binding.Owner;
            var control = binding.Control as Behaviour;
            var selectable = owner.GetComponent<Selectable>();
            var graphic = owner.GetComponent<Graphic>();
            var canvas = CanvasFor(owner);
            var rect = owner.transform as RectTransform;
            var result = new RuntimeUiObservation { exists = true,
                enabled = owner.activeInHierarchy && (control == null || control.enabled) };
            var trace = binding.ClickEvidence;
            if (trace != null)
            {
                trace.target = Identify(owner);
                trace.coordinateSpace = "screen";
            }
            bool canSettle = false;
            if (canvas != null && rect != null && canvas.isActiveAndEnabled && canvas.targetDisplay == 0)
            {
                bool cameraReady = canvas.renderMode == RenderMode.ScreenSpaceOverlay
                    || canvas.worldCamera != null && canvas.worldCamera.isActiveAndEnabled;
                var point = ScreenPosition(owner);
                int width = Screen.width, height = Screen.height;
                var screen = new Rect(0, 0, width, height);
                var pixels = canvas.rootCanvas.pixelRect;
                bool insideScreen = screen.Contains(point);
                bool inViewport = Viewport(canvas, screen).Contains(point);
                bool culled = graphic != null && graphic.canvasRenderer.cull;
                bool shown = result.enabled && cameraReady && rect.rect.width > 0 && rect.rect.height > 0
                    && (graphic == null || graphic.color.a > 0);
                foreach (var group in owner.GetComponentsInParent<CanvasGroup>(includeInactive: true))
                    shown &= group.alpha > 0;
                result.visible = shown && inViewport && !culled;
                bool clipped = false;
                foreach (var mask in owner.GetComponentsInParent<RectMask2D>(includeInactive: true))
                    if (mask.isActiveAndEnabled)
                        clipped |= !RectTransformUtility.RectangleContainsScreenPoint(mask.rectTransform, point,
                            canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera);
                result.visible &= !clipped;
                var hit = TopHit(owner, point);
                bool selectableEnabled = selectable == null || selectable.IsInteractable();
                bool selectableReady = result.visible && selectableEnabled;
                result.interactable = selectableReady && hit != null && (hit == owner || hit.transform.IsChildOf(owner.transform));
                canSettle = selectableEnabled && shown && !clipped;
                bool mismatch = canvas.renderMode == RenderMode.ScreenSpaceOverlay && inViewport && !insideScreen;
                result.InteractionReason = !result.enabled ? "disabled" : !cameraReady ? "cameraUnavailable" :
                    !shown ? "hidden" : clipped ? "clipped" : !selectableEnabled ? "notInteractable" :
                    !inViewport ? "outsideScreen" : culled ? "rendererCulled" :
                    EventSystem.current == null ? "eventSystemMissing" : hit != null ? (result.interactable ? "target" : "occluded") :
                    mismatch ? "screenContextMismatch" : "noHit";
                result.CanvasFramePending = canSettle && inViewport && (culled || mismatch) && hit == null &&
                    EventSystem.current != null && graphic != null && graphic.isActiveAndEnabled && graphic.raycastTarget &&
                    canvas.renderMode == RenderMode.ScreenSpaceOverlay;

                var sample = trace ?? new RuntimeUiClickEvidence { stage = "observe" };
                sample.Record(result.InteractionReason, point, Identify(hit), EventSystem.current != null);
                var geometry = result.Geometry = sample.latest;
                geometry.screenWidth = width;
                geometry.screenHeight = height;
                geometry.canvasOrigin = pixels.position;
                geometry.canvasSize = pixels.size;
                geometry.insideScreen = insideScreen;
                geometry.insideCanvas = pixels.Contains(point);
                geometry.rendererCulled = culled;
                geometry.clipped = clipped;
                geometry.context = Event.current == null ? "update" : Event.current.type.ToString();
            }
            else
            {
                result.InteractionReason = canvas == null ? "canvasMissing" : rect == null ? "rectMissing" :
                    !canvas.isActiveAndEnabled ? "canvasInactive" : "displayUnsupported";
                trace?.Record(result.InteractionReason, default, "", false);
            }
            var input = TextInput(owner);
            bool selected = EventSystem.current != null && EventSystem.current.currentSelectedGameObject == owner;
            result.focused = selected && (input == null || input.Focused);
            // Selection precedes activation and the next Canvas render. A visible control
            // that fails the raycast is blocked, even if it still owns focus.
            if (selected && input != null && !input.ReadOnly && canSettle)
            {
                result.InputPending = result.CanvasFramePending || (result.interactable && !result.focused);
                if (result.interactable && !result.focused) result.InteractionReason = "activating";
            }
            ReadValue(owner, result);
            return result;
        }

        public RuntimeUiActionReceipt Click(RuntimeUiBinding binding)
        {
            Verify(binding);
            var system = EventSystem.current;
            if (system == null) throw RuntimeUiAutomationService.Error("RUNTIME_UI_EVENT_SYSTEM_MISSING", "An existing EventSystem is required; automation never creates one.");
            var owner = binding.Owner;
            var point = ScreenPosition(owner);
            var trace = binding.ClickEvidence;
            if (trace != null) trace.stage = "beforePointerDown";
            var hit = TopHit(owner, point);
            trace?.Record(HitReason(owner, hit), point, Identify(hit));
            if (hit == null || hit != owner && !hit.transform.IsChildOf(owner.transform))
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_OCCLUDED", "The original control is no longer the EventSystem raycast target.");
            var clickTarget = ExecuteEvents.GetEventHandler<IPointerClickHandler>(hit);
            if (clickTarget != owner)
            {
                trace?.Record("handlerMismatch", point, Identify(hit));
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_CLICK_HANDLER_MISMATCH", "The raycast resolves to another control's click handler.");
            }
            var pointer = new PointerEventData(system) { position = point, pressPosition = point,
                button = PointerEventData.InputButton.Left, clickCount = 1, clickTime = Time.unscaledTime,
                eligibleForClick = true, pointerId = -1, pointerEnter = hit };
            GameObject pressed = ExecuteEvents.GetEventHandler<IPointerDownHandler>(hit) ?? clickTarget;
            bool upSent = false;
            try
            {
                RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
                if (trace != null) trace.stage = "pointerDown";
                pressed = ExecuteEvents.ExecuteHierarchy(hit, pointer, ExecuteEvents.pointerDownHandler) ?? clickTarget;
                pointer.pointerPress = pressed;
                pointer.rawPointerPress = hit;
                Verify(binding);
                upSent = true;
                RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
                if (trace != null) trace.stage = "pointerUp";
                ExecuteEvents.Execute(pressed, pointer, ExecuteEvents.pointerUpHandler);
                Verify(binding);
                if (trace != null) trace.stage = "afterPointerUp";
                var observed = Observe(binding);
                var current = observed.interactable ? TopHit(owner, point) : null;
                bool sameHandler = current != null && ExecuteEvents.GetEventHandler<IPointerClickHandler>(current) == clickTarget;
                if (observed.interactable)
                    trace?.Record(current == null ? "noHit" : sameHandler ? "target" :
                        HitReason(owner, current) == "occluded" ? "occluded" : "handlerMismatch", point, Identify(current), EventSystem.current != null);
                if (!sameHandler)
                    throw RuntimeUiAutomationService.Error("RUNTIME_UI_TARGET_STALE", "The control changed during the original pointer dispatch.");
                RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
                ExecuteEvents.Execute(clickTarget, pointer, ExecuteEvents.pointerClickHandler);
            }
            finally
            {
                if (!upSent && pressed != null)
                {
                    try { RuntimeUiAutomationService.CheckCommittedPhaseContinuation(); ExecuteEvents.Execute(pressed, pointer, ExecuteEvents.pointerUpHandler); }
                    catch (Exception releaseError) { Flow.FlowStepDiagnostics.Capture().Exception(releaseError); }
                }
                pointer.eligibleForClick = false;
                pointer.pointerPress = null;
                pointer.rawPointerPress = null;
            }
            return new RuntimeUiActionReceipt { dispatched = true, backend = Backend, action = "click" };
        }

        public void PrepareInput(RuntimeUiBinding binding)
        {
            Verify(binding);
            var input = TextInput(binding.Owner);
            if (input == null) throw RuntimeUiAutomationService.Error("RUNTIME_UI_NOT_TEXT_INPUT", "The original control is not a supported text input.");
            if (input.ReadOnly) throw RuntimeUiAutomationService.Error("RUNTIME_UI_READ_ONLY", "The input control is read-only.");
            Click(binding); // Normal pointer/select route; native activation completes during a later player update.
        }

        public bool IsInputFocused(RuntimeUiBinding binding) { Verify(binding); return Observe(binding).focused; }
        public bool UsesKeyUpEvents => false;
        public void DispatchInputEvent(RuntimeUiBinding binding, Event value)
        {
            Verify(binding); RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
            var input = TextInput(binding.Owner);
            if (input == null || input.ReadOnly || !IsInputFocused(binding))
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_FOCUS_UNVERIFIED", "The original text receiver is not focused and writable.");
            input.ProcessEvent(value);
        }
        public void RestoreInputSelection(RuntimeUiBinding binding, int cursor, int anchor)
        {
            Verify(binding); RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
            if (!IsInputFocused(binding)) throw RuntimeUiAutomationService.Error("RUNTIME_UI_FOCUS_UNVERIFIED", "The original text receiver is not focused.");
            TextInput(binding.Owner).RestoreSelection(cursor, anchor);
        }

        public RuntimeUiActionReceipt Input(RuntimeUiBinding binding, string text, string mode)
        {
            var input = TextInput(binding.Owner);
            if (input == null) throw RuntimeUiAutomationService.Error("RUNTIME_UI_NOT_TEXT_INPUT", "The bound control has no text-input event route.");
            void Key(KeyCode key, char character = '\0', EventModifiers modifiers = EventModifiers.None)
            {
                RuntimeUiAutomationService.CheckInputContinuation(binding);
                Verify(binding);
                if (input.ReadOnly || !input.Focused || EventSystem.current?.currentSelectedGameObject != binding.Owner)
                    throw RuntimeUiAutomationService.Error("RUNTIME_UI_FOCUS_UNVERIFIED", "The original control lost focus; remaining characters were not sent.");
                input.ProcessEvent(new Event { type = EventType.KeyDown, keyCode = key, character = character, modifiers = modifiers });
            }
            bool mac = Application.platform == RuntimePlatform.OSXEditor;
            if (mode == "replace")
            { Key(KeyCode.A, modifiers: mac ? EventModifiers.Command : EventModifiers.Control); Key(KeyCode.Backspace, '\b'); }
            else Key(KeyCode.End);
            foreach (char character in text) Key(KeyCode.None, character);
            return new RuntimeUiActionReceipt { dispatched = true, backend = Backend, action = "input" };
        }
    }

    [InitializeOnLoad]
    public sealed partial class RuntimeUiUguiAdapter : RuntimeUiUguiAdapterBase, IRuntimeUiTextSetter
    {
        static RuntimeUiUguiAdapter()
        {
            RuntimeUiAutomationService.RegisterAdapter(new RuntimeUiUguiAdapter());
            Highlighting.HighlightTarget.ClipCanvas = ClipCanvasTarget;
        }

        private static Rect ClipCanvasTarget(RectTransform target, Canvas canvas, Rect pixels)
        {
            var camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
            var graphic = target.GetComponent<Graphic>();
            if (graphic && (!graphic.isActiveAndEnabled || graphic.color.a <= 0 || graphic.canvasRenderer.cull ||
                graphic.canvasRenderer.GetInheritedAlpha() <= 0)) return Rect.zero;
            using var masksLease = UnityEngine.Pool.ListPool<RectMask2D>.Get(out var masks);
            target.GetComponentsInParent(false, masks);
            foreach (var mask in masks)
            {
                if (!mask.isActiveAndEnabled) continue;
                var rect = mask.canvasRect;
                var root = canvas.transform;
                var a = RectTransformUtility.WorldToScreenPoint(camera, root.TransformPoint(rect.min));
                var b = RectTransformUtility.WorldToScreenPoint(camera, root.TransformPoint(rect.max));
                pixels = Highlighting.HighlightTarget.Clip(pixels, Rect.MinMaxRect(Mathf.Min(a.x,b.x), Mathf.Min(a.y,b.y),
                    Mathf.Max(a.x,b.x), Mathf.Max(a.y,b.y)));
            }
            return pixels;
        }
        public void SetText(RuntimeUiBinding binding, string value)
        {
            Verify(binding);
            var control = binding.Control;
            if (!(control is InputField field))
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_NOT_TEXT_INPUT", "The bound control must be a InputField.");
            if (field.readOnly) throw RuntimeUiAutomationService.Error("RUNTIME_UI_READ_ONLY", "The field is read-only.");
            RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
            field.text = value;
        }

        public override string Backend => "ugui";
        protected override Component FindControl(GameObject owner) => FindSelectableOrGraphic(owner);
        protected override IRuntimeUiTextInput TextInput(GameObject owner)
        { var field = owner.GetComponent<InputField>(); return field == null ? null : new TextInputEvents(field); }
        private sealed class TextInputEvents : IRuntimeUiTextInput
        {
            private readonly InputField _field;
            internal TextInputEvents(InputField field) => _field = field;
            public bool ReadOnly => _field.readOnly;
            public bool Focused => _field.isFocused;
            public void ProcessEvent(Event input) => _field.ProcessEvent(input);
            public void RestoreSelection(int cursor, int anchor)
            {
                _field.selectionAnchorPosition = anchor; _field.selectionFocusPosition = cursor;
                if (_field.selectionAnchorPosition != anchor || _field.selectionFocusPosition != cursor)
                    throw RuntimeUiAutomationService.Error("RUNTIME_UI_SELECTION_UNVERIFIED", "The original uGUI text selection could not be restored.");
            }
        }
    }
}
