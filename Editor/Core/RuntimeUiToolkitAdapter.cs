using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot
{
    internal sealed class RuntimeUiToolkitAdapter : IRuntimeUiAutomationAdapter, IRuntimeUiInputEventAdapter, IRuntimeUiTextSetter
    {
        public string Backend => "uitoolkit";
        private static readonly PropertyInfo WorldClip = typeof(VisualElement).GetProperty("worldClip",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        public RuntimeUiBinding Bind(GameObject owner, string elementName)
        {
            var documents = owner.GetComponents<UIDocument>();
            if (documents.Length > 1) throw RuntimeUiAutomationService.Error("RUNTIME_UI_TARGET_AMBIGUOUS", "Multiple UIDocuments exist on the target object.");
            if (documents.Length == 0) throw RuntimeUiAutomationService.Error("RUNTIME_UI_COMPONENT_MISSING", "The selected GameObject has no UIDocument.");
            var root = documents[0].rootVisualElement;
            if (root == null) throw RuntimeUiAutomationService.Error("RUNTIME_UI_ELEMENT_MISSING", "The UIDocument has not produced its root.");
            var matches = string.IsNullOrEmpty(elementName) ? new[] { root }
                : root.Query<VisualElement>(name: elementName).ToList().ToArray();
            if (matches.Length == 0) throw RuntimeUiAutomationService.Error("RUNTIME_UI_ELEMENT_MISSING", "No exact UI Toolkit element name matched.");
            if (matches.Length != 1) throw RuntimeUiAutomationService.Error("RUNTIME_UI_ELEMENT_AMBIGUOUS", "The UI Toolkit element name is not unique.");
            return new RuntimeUiBinding(owner, Backend, matches[0]) { NativeHost = documents[0], NativePanel = matches[0].panel };
        }

        internal static VisualElement Element(RuntimeUiBinding binding)
        {
            if (!binding.Owner) throw RuntimeUiAutomationService.Error("RUNTIME_UI_TARGET_STALE", "The runtime document owner was destroyed.");
            var element = binding.Control as VisualElement;
            var document = binding.Owner.GetComponent<UIDocument>();
            var root = document == null ? null : document.rootVisualElement;
            if (!(binding.NativeHost is UIDocument original) || original == null || document != original
                || root == null || element == null || element != root && !root.Contains(element))
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_TARGET_STALE", "The original element was detached or its UIDocument was replaced.");
            // A wait may bind before attachment. Only its first real panel can become the bound panel.
            if (element.panel != null)
            {
                if (binding.NativePanel == null) binding.NativePanel = element.panel;
                else if (!ReferenceEquals(binding.NativePanel, element.panel))
                    throw RuntimeUiAutomationService.Error("RUNTIME_UI_TARGET_STALE", "The original UI control moved to a different runtime panel.");
            }
            return element;
        }

        private static string Identify(VisualElement element)
        {
            if (element == null) return "";
            return element.GetType().Name + "#" + RuntimeUiClickEvidence.Label(element.name);
        }

        public RuntimeUiObservation Observe(RuntimeUiBinding binding)
        {
            var element = Element(binding);
            var document = (UIDocument)binding.NativeHost;
            var rect = element.worldBound;
            if (WorldClip == null || WorldClip.PropertyType != typeof(Rect))
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_VISIBILITY_UNAVAILABLE", "The runtime panel's computed clip cannot be observed on this Unity version.");
            bool clipped = !((Rect)WorldClip.GetValue(element)).Contains(rect.center);
            var hit = element.panel?.Pick(rect.center);
            var result = new RuntimeUiObservation
            {
                exists = true, enabled = document.isActiveAndEnabled && binding.Owner.activeInHierarchy && element.enabledInHierarchy,
                visible = document.isActiveAndEnabled && element.panel != null && binding.Owner.activeInHierarchy && element.visible && element.resolvedStyle.display != DisplayStyle.None
                    && element.resolvedStyle.opacity > 0 && rect.width > 0 && rect.height > 0 && !clipped,
                hasText = element is TextElement || element is TextField,
                text = (element as TextElement)?.text ?? "",
                focused = element.focusController?.focusedElement is VisualElement focus
                    && (focus == element || element.Contains(focus)),
            };
            // TextField.text is the editing buffer, even while a delayed field's value is still uncommitted.
            if (element is TextField textField) result.text = textField.text ?? "";
            for (var parent = element.parent; parent != null; parent = parent.parent)
                result.visible &= parent.visible && parent.resolvedStyle.display != DisplayStyle.None && parent.resolvedStyle.opacity > 0;
            result.interactable = result.enabled && result.visible && hit != null && (hit == element || element.Contains(hit));
            var trace = binding.ClickEvidence;
            if (trace != null)
            {
                trace.target = Identify(element);
                trace.coordinateSpace = "panel";
                string reason = element.panel == null ? "panelUnavailable" : !result.enabled ? "disabled" :
                    rect.width <= 0 || rect.height <= 0 ? "hidden" : clipped ? "clipped" : !result.visible ? "hidden" :
                    hit == null ? "noHit" : result.interactable ? "target" : "occluded";
                trace.Record(reason, rect.center, Identify(hit), element.panel != null);
            }
            switch (element)
            {
                case INotifyValueChanged<string> field: result.hasValue = true; result.value = field.value ?? ""; break;
                case INotifyValueChanged<bool> field: result.hasValue = true; result.valueType = "boolean"; result.value = field.value ? "true" : "false"; break;
                case INotifyValueChanged<int> field: result.hasValue = true; result.valueType = "integer"; result.value = field.value.ToString(CultureInfo.InvariantCulture); break;
                case INotifyValueChanged<float> field: result.hasValue = true; result.valueType = "number"; result.value = field.value.ToString("R", CultureInfo.InvariantCulture); break;
            }
            return result;
        }

        public RuntimeUiActionReceipt Click(RuntimeUiBinding binding)
        {
            var element = Element(binding);
            var trace = binding.ClickEvidence;
            var panel = element.panel;
            var root = panel?.visualTree;
            if (root == null) throw RuntimeUiAutomationService.Error("RUNTIME_UI_PANEL_UNAVAILABLE", "The runtime UI panel is not attached.");
            if (panel.GetCapturingElement(PointerId.mousePointerId) != null)
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_POINTER_BUSY", "An existing mouse pointer capture belongs to another interaction.");
            var mouse = new Event { type = EventType.MouseDown, mousePosition = element.worldBound.center, button = 0, clickCount = 1 };
            bool upSent = false;
            Exception dispatchFailure = null;
            IEventHandler ownedCapture = null;
            bool Related(IEventHandler capture) => capture is VisualElement owner
                && (owner == element || element.Contains(owner) || owner.Contains(element));
            try
            {
                RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
                if (trace != null) trace.stage = "pointerDown";
                using (var down = PointerDownEvent.GetPooled(mouse)) root.SendEvent(down);
                var capture = panel.GetCapturingElement(PointerId.mousePointerId);
                if (capture != null && !Related(capture))
                    throw RuntimeUiAutomationService.Error("RUNTIME_UI_POINTER_CAPTURE_CHANGED", "PointerDown transferred capture to another control; PointerUp was not redirected.");
                ownedCapture = capture;
                mouse.type = EventType.MouseUp;
                // Recheck exact host, panel and the original down position after all PointerDown callbacks.
                if (trace != null) trace.stage = "afterPointerDown";
                Element(binding);
                RuntimeUiAutomationService.RequireAction(binding);
                var hit = panel.Pick(mouse.mousePosition);
                bool panelChanged = !ReferenceEquals(element.panel, panel) || panel.visualTree != root;
                bool occluded = hit != null && hit != element && !element.Contains(hit);
                bool outside = !element.worldBound.Contains(mouse.mousePosition);
                trace?.Record(panelChanged ? "panelChanged" : hit == null ? "noHit" : occluded ? "occluded" :
                    outside ? "outsideTarget" : "target", mouse.mousePosition, Identify(hit));
                if (panelChanged || hit == null || occluded || outside)
                    throw RuntimeUiAutomationService.Error("RUNTIME_UI_TARGET_STALE", "The original pointer target changed before PointerUp.");
                RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
                upSent = true;
                if (trace != null) trace.stage = "pointerUp";
                using (var up = PointerUpEvent.GetPooled(mouse)) root.SendEvent(up);
            }
            catch (Exception failure) { dispatchFailure = failure; throw; }
            finally
            {
                Exception cleanupFailure = null;
                void RecordCleanupFailure(Exception error)
                {
                    if (dispatchFailure != null) Flow.FlowStepDiagnostics.Capture().Exception(error);
                    else if (cleanupFailure != null) Flow.FlowStepDiagnostics.Capture().Exception(cleanupFailure);
                    cleanupFailure = error;
                }
                var currentCapture = panel.GetCapturingElement(PointerId.mousePointerId);
                // No capture existed before down. Adopt only its original related owner, never a foreign capture.
                if (ownedCapture == null && !upSent && Related(currentCapture)) ownedCapture = currentCapture;
                if (ownedCapture != null && ReferenceEquals(currentCapture, ownedCapture))
                {
                    try
                    {
                        if (!upSent && ownedCapture is VisualElement owner)
                        {
                            RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
                            using (var cancel = PointerCancelEvent.GetPooled()) { cancel.target = owner; owner.SendEvent(cancel); }
                        }
                    }
                    catch (Exception releaseError) { RecordCleanupFailure(releaseError); }
                    finally
                    {
                        if (ReferenceEquals(panel.GetCapturingElement(PointerId.mousePointerId), ownedCapture))
                        {
                            try
                            {
                                RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
                                panel.ReleasePointer(PointerId.mousePointerId);
                            }
                            catch (Exception releaseError) { RecordCleanupFailure(releaseError); }
                        }
                    }
                }
                if (cleanupFailure != null && dispatchFailure == null)
                {
                    Flow.FlowStepDiagnostics.Capture().Rethrowing(cleanupFailure, "RUNTIME_UI_POINTER_RELEASE_UNVERIFIED");
                    throw new InvalidOperationException("RUNTIME_UI_POINTER_RELEASE_UNVERIFIED", cleanupFailure);
                }
            }
            return new RuntimeUiActionReceipt { dispatched = true, backend = binding.Backend, action = "click" };
        }

        public RuntimeUiActionReceipt Input(RuntimeUiBinding binding, string text, string mode)
        {
            var element = Element(binding);
            if (!(element is TextField field))
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_NOT_TEXT_INPUT", "UI Toolkit input currently requires a TextField.");
            if (field.isReadOnly) throw RuntimeUiAutomationService.Error("RUNTIME_UI_READ_ONLY", "The TextField is read-only.");
            var input = field.Q<VisualElement>(name: "unity-text-input") ?? field.Q<VisualElement>(className: "unity-text-input") ?? field;
            void VerifyFocus()
            {
                RuntimeUiAutomationService.CheckInputContinuation(binding);
                Element(binding);
                var focus = field.focusController?.focusedElement as VisualElement;
                if (focus == null || focus != field && !field.Contains(focus))
                    throw RuntimeUiAutomationService.Error("RUNTIME_UI_FOCUS_UNVERIFIED", "The bound TextField lost actual focus; remaining characters were not sent.");
            }
            void Key(KeyCode key, char character = '\0', EventModifiers modifiers = EventModifiers.None)
            {
                VerifyFocus();
                var target = field.focusController.focusedElement as VisualElement;
                var evt = new Event { type = EventType.KeyDown, keyCode = key, character = character, modifiers = modifiers };
                using (var down = KeyDownEvent.GetPooled(evt)) target.SendEvent(down);
                // KeyUp goes to the original receiver, never the unrelated newly focused field.
                evt.type = EventType.KeyUp;
                RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
                if (target.panel != null) using (var up = KeyUpEvent.GetPooled(evt)) target.SendEvent(up);
            }
            bool mac = Application.platform == RuntimePlatform.OSXEditor;
            if (mode == "replace")
            {
                Key(KeyCode.A, modifiers: mac ? EventModifiers.Command : EventModifiers.Control);
                Key(KeyCode.Backspace, '\b', EventModifiers.FunctionKey);
            }
            else Key(mac ? KeyCode.DownArrow : KeyCode.End, modifiers: mac ? EventModifiers.Command : EventModifiers.Control);
            foreach (char character in text) Key(KeyCode.None, character);
            return new RuntimeUiActionReceipt { dispatched = true, backend = binding.Backend, action = "input" };
        }

        public void SetText(RuntimeUiBinding binding, string value)
        {
            var control = Element(binding);
            if (!(control is TextField field))
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_NOT_TEXT_INPUT", "The bound control must be a TextField.");
            if (field.isReadOnly) throw RuntimeUiAutomationService.Error("RUNTIME_UI_READ_ONLY", "The field is read-only.");
            RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
            field.value = value;
        }

        public void PrepareInput(RuntimeUiBinding binding)
        {
            var element = Element(binding);
            if (!(element is TextField field))
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_NOT_TEXT_INPUT", "The bound UI Toolkit control must be a TextField.");
            if (field.isReadOnly) throw RuntimeUiAutomationService.Error("RUNTIME_UI_READ_ONLY", "The TextField is read-only.");
            var input = field.Q<VisualElement>(name: "unity-text-input") ?? field.Q<VisualElement>(className: "unity-text-input") ?? field;
            input.Focus();
        }

        public bool IsInputFocused(RuntimeUiBinding binding) => Observe(binding).focused;
        public bool UsesKeyUpEvents => true;
        public void DispatchInputEvent(RuntimeUiBinding binding, Event input)
        {
            RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
            var field = Element(binding) as TextField;
            if (field == null || field.isReadOnly || !IsInputFocused(binding))
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_FOCUS_UNVERIFIED", "The original text receiver is not focused and writable.");
            var receiver = field.focusController.focusedElement as VisualElement;
            if (input.type == EventType.KeyDown) { using var value = KeyDownEvent.GetPooled(input); receiver.SendEvent(value); }
            else { using var value = KeyUpEvent.GetPooled(input); receiver.SendEvent(value); }
        }
        public void RestoreInputSelection(RuntimeUiBinding binding, int cursor, int anchor)
        {
            var field = Element(binding) as TextField;
            RuntimeUiAutomationService.CheckCommittedPhaseContinuation();
            if (field == null || !IsInputFocused(binding))
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_FOCUS_UNVERIFIED", "The original text receiver is not focused.");
            field.SelectRange(cursor, anchor);
            if (field.cursorIndex != cursor || field.selectIndex != anchor)
                throw RuntimeUiAutomationService.Error("RUNTIME_UI_SELECTION_UNVERIFIED", "The original text selection could not be restored.");
        }
    }
}
