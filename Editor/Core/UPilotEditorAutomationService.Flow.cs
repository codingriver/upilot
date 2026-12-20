using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot
{
    public static partial class UPilotEditorAutomationService
    {
        // Original native references live only for this implementation instance. Domain Reload cannot reselect them.
        internal sealed class PreparedTarget
        {
            internal string token, handle, inputValue, inputBuffer;
            internal EditorAutomationTarget target;
            internal EditorWindow window;
            internal VisualElement root, element;
            internal IPanel panel;
            internal Focusable keyboardFocus;
            internal bool freezeKeyboardFocus;
            internal WindowInputEvidence imgui;
        }
        internal static PreparedTarget PrepareBoundTarget(EditorAutomationTarget target, bool freezeKeyboardFocus)
        {
            var observed = Query(target);
            if (!string.IsNullOrEmpty(observed.errorCode) || !observed.interactable)
                throw new InvalidOperationException(observed.errorCode ?? "ELEMENT_NOT_INTERACTABLE");
            var window = ResolveWindow(target); var root = window.rootVisualElement;
            var binding = new PreparedTarget { token = Guid.NewGuid().ToString("N"), handle = observed.windowHandle,
                target = new EditorAutomationTarget { windowType = target.windowType, windowTitle = target.windowTitle,
                    windowHandle = observed.windowHandle, elementName = target.elementName },
                window = window, root = root, panel = root?.panel, freezeKeyboardFocus = freezeKeyboardFocus,
                keyboardFocus = root?.focusController?.focusedElement };
            if (!string.IsNullOrEmpty(target.elementName))
            {
                var elements = root?.Query<VisualElement>(name: target.elementName).ToList()
                    .Where(element => !(element is IMGUIContainer)).ToArray() ?? Array.Empty<VisualElement>();
                if (elements.Length > 1) throw new InvalidOperationException("ELEMENT_AMBIGUOUS");
                if (elements.Length == 1)
                {
                    binding.element = elements[0];
                    if (binding.element is TextField field)
                    {
                        binding.inputValue = field.value ?? "";
                        binding.inputBuffer = field.text ?? "";
                    }
                }
                else
                {
                    if (!UPilotWindowInputRegistry.TryFind(window, target.elementName, -1, out var evidence, out var error))
                        throw new InvalidOperationException(error);
                    binding.imgui = evidence;
                }
            }
            RequireBoundTarget(binding); return binding;
        }
        internal static void RequireBoundTarget(PreparedTarget binding, bool requireFresh = true)
        {
            if (binding == null || binding.window == null || ResolveWindow(binding.target) != binding.window
                || UPilotWindowInputRegistry.Handle(binding.window) != binding.handle
                || !ReferenceEquals(binding.window.rootVisualElement, binding.root) || !ReferenceEquals(binding.root?.panel, binding.panel))
                throw new InvalidOperationException("STEP_EDITOR_ORIGINAL_TARGET_STALE");
            if (binding.element != null)
            {
                var elements = binding.root.Query<VisualElement>(name: binding.target.elementName).ToList()
                    .Where(element => !(element is IMGUIContainer)).ToArray();
                if (elements.Length != 1 || !ReferenceEquals(elements[0], binding.element) || !binding.root.Contains(binding.element))
                    throw new InvalidOperationException("STEP_EDITOR_ORIGINAL_CONTROL_STALE");
            }
            if (binding.imgui != null)
            {
                // Repaint advances the sequence even when the original target's layout is unchanged.
                bool found = UPilotWindowInputRegistry.TryFind(binding.window, binding.target.elementName, -1, out var actual, out var reason,
                    requireFresh: requireFresh);
                if (!found || actual.layoutSequence < binding.imgui.layoutSequence || actual.localRect != binding.imgui.localRect
                    || actual.clipRect != binding.imgui.clipRect || actual.controlType != binding.imgui.controlType
                    || actual.windowHandle != binding.imgui.windowHandle)
                {
                    var failure = new InvalidOperationException("STEP_EDITOR_ORIGINAL_IMGUI_LAYOUT_STALE");
                    failure.Data["layoutDiagnostic"] = $"reason={(found ? "original_layout_changed" : reason)} "
                        + UPilotWindowInputRegistry.DescribeFrame(binding.window)
                        + $" originalSequence={binding.imgui.layoutSequence} actualSequence={actual?.layoutSequence}"
                        + $" originalRect={binding.imgui.localRect} actualRect={actual?.localRect} originalClip={binding.imgui.clipRect} actualClip={actual?.clipRect}";
                    throw failure;
                }
            }
            if (binding.freezeKeyboardFocus && binding.keyboardFocus is VisualElement keyboardTarget
                && !ReferenceEquals(keyboardTarget.panel, binding.panel))
                throw new InvalidOperationException("STEP_EDITOR_ORIGINAL_KEYBOARD_TARGET_STALE");
        }
        private static Action BoundGuard(PreparedTarget binding, Action checkOriginalOwner) => () =>
        { checkOriginalOwner(); RequireBoundTarget(binding); };
        internal static GenericOkPayload ClickPrepared(PreparedTarget binding, Action checkOriginalOwner) =>
            ClickCore(binding.target, BoundGuard(binding, checkOriginalOwner));
        internal static GenericOkPayload InputPrepared(PreparedTarget binding, string text, string mode, Action checkOriginalOwner) =>
            InputCore(binding.target, text, mode, BoundGuard(binding, checkOriginalOwner));

        // A stale timestamp may wait for a real repaint; identity, geometry and interactability never rebind.
        internal static bool IsBoundTargetFresh(PreparedTarget binding)
        {
            RequireBoundTarget(binding, false);
            return binding.imgui == null || UPilotWindowInputRegistry.TryFind(binding.window, binding.target.elementName, -1, out _, out _);
        }
        internal static System.Collections.Generic.IEnumerator<GenericOkPayload> BeginPreparedInput(PreparedTarget binding,
            string text, string mode, Action checkOriginalOwner, string strategy = "keyboard")
        {
            if (strategy == "keyboard")
                return InputRoutine(binding.target, text, mode,
                    () => { checkOriginalOwner(); RequireBoundTarget(binding, false); }).GetEnumerator();
            if (strategy != "set" && strategy != "focus_set") throw new ArgumentException(nameof(strategy));
            return AssignPreparedText(binding, text, mode, strategy == "focus_set", BoundGuard(binding, checkOriginalOwner));
        }

        private static System.Collections.Generic.IEnumerator<GenericOkPayload> AssignPreparedText(PreparedTarget binding,
            string text, string mode, bool requireFocus, Action guard)
        {
            guard();
            if (!(binding.element is TextField field))
            { yield return Rejected("ELEMENT_SET_UNSUPPORTED"); yield break; }
            string CheckWritable()
            {
                guard();
                RequireMutationAllowed();
                var current = Query(binding.target);
                if (!string.IsNullOrEmpty(current.errorCode)) return current.errorCode;
                if (!ReferenceEquals(current.element, field) || !current.interactable) return "ELEMENT_NOT_INTERACTABLE";
                return field.isReadOnly ? "ELEMENT_READ_ONLY" : null;
            }
            var error = CheckWritable();
            if (error != null) { yield return Rejected(error); yield break; }
            string before = binding.inputValue, buffer = binding.inputBuffer;
            bool Unchanged() => (field.value ?? "") == before && (field.text ?? "") == buffer;
            if (!Unchanged() || mode == "append" && before != buffer)
            { yield return Rejected("ELEMENT_INPUT_BASELINE_CHANGED"); yield break; }
            string expected = mode == "append" ? before + text : text;
            bool Focused() => HasInputFocus(binding.window, field, binding.target.elementName);
            var budget = requireFocus ? new Flow.FlowFocusBudget(UPilotFocusController.TargetKey(binding.window, field, binding.target.elementName)) : null;
            if (requireFocus && Focused()) budget.ObserveFocused();
            else if (requireFocus)
            {
                // One acquisition for this write, charged to the original Case-wide receiver.
                budget.BeforeAcquire("ELEMENT_FOCUS_RETRY_LIMIT_EXCEEDED");
                UPilotDesktopFocus.Ensure(binding.window, guard);
                yield return null;
                error = CheckWritable();
                if (error != null) { yield return Rejected(error); yield break; }
                if (!Focused())
                {
                    var input = field.Q<VisualElement>(name: "unity-text-input") ??
                        field.Q<VisualElement>(className: "unity-text-input") ?? field;
                    guard(); input.Focus(); guard();
                    yield return null;
                }
            }
            error = CheckWritable();
            if (error != null) { yield return Rejected(error); yield break; }
            if (requireFocus && !Focused()) { yield return Rejected("ELEMENT_FOCUS_UNVERIFIED"); yield break; }
            if (!Unchanged())
            { yield return Rejected("ELEMENT_INPUT_BASELINE_CHANGED"); yield break; }
            guard();
            field.value = expected;
            guard();
            yield return field.value == expected && field.text == expected
                ? new GenericOkPayload { ok = true, state = "valueVerified" }
                : Rejected("ELEMENT_INPUT_VALUE_MISMATCH");
        }
        internal static void ValidateFocusPrepared(PreparedTarget binding, bool os, bool view, bool control)
        {
            RequireBoundTarget(binding);
            if (!os && !view && !control || os && !view) throw new InvalidOperationException("FLOW_FOCUS_LAYERS_UNSUPPORTED");
            if (!control) return;
            if (binding.element != null) {
                var type = binding.element.GetType();
                if (type != typeof(TextField) && type != typeof(VisualElement) && type != typeof(Button)
                    && type != typeof(TextElement) && type != typeof(Label))
                    throw new NotSupportedException("FLOW_FOCUS_CONTROL_TYPE_UNSUPPORTED");
                if (!binding.element.focusable) throw new InvalidOperationException("FLOW_FOCUS_CONTROL_NOT_FOCUSABLE");
            }
            else if (binding.imgui == null || !os || !view
                || binding.imgui.controlType != "TextField" && binding.imgui.controlType != "TextArea")
                throw new NotSupportedException("FLOW_FOCUS_IMGUI_REQUIRES_DESKTOP_TEXT_RECEIVER");
        }
        internal static void EnsureFocusPrepared(PreparedTarget binding, bool os, bool view, bool control,
            CodingRiver.UPilot.Flow.FlowFocusBudget budget, Action checkOriginalOwner)
        {
            var guard = BoundGuard(binding, checkOriginalOwner); guard();
            ValidateFocusPrepared(binding, os, view, control);
            bool Focused() => binding.element != null
                ? binding.root.focusController?.focusedElement is VisualElement actual
                    && (ReferenceEquals(actual, binding.element) || binding.element.Contains(actual))
                : UPilotWindowInputRegistry.VerifyInputFocus(binding.window, binding.target.elementName);
            void FocusControl() {
                if (binding.element != null) binding.element.Focus();
                else {
                    var receipt = ClickCore(binding.target, guard);
                    if (!receipt.ok) throw new InvalidOperationException(receipt.state);
                }
            }
            UPilotFocusController.Ensure(binding.window, os, view, control, Focused, FocusControl, budget, guard);
        }
        internal static GenericOkPayload KeypressPrepared(PreparedTarget binding, KeyCode key, string[] modifiers, Action checkOriginalOwner)
        {
            var guard = BoundGuard(binding, checkOriginalOwner); guard();
            var target = binding.element ?? binding.keyboardFocus as VisualElement;
            if ((target == null || target is IMGUIContainer) && binding.imgui == null)
                throw new InvalidOperationException("STEP_EDITOR_EXPLICIT_KEYBOARD_RECEIVER_REQUIRED");
            // Core cannot depend on the optional UI Toolkit selectors assembly. Keep this
            // sequence's budget with its frozen native receiver and original owner guard.
            var focusBudget = new CodingRiver.UPilot.Flow.FlowFocusBudget(UPilotFocusController.TargetKey(binding.window, target, binding.target.elementName));
            bool Focused() => UPilotDesktopFocus.HasFocus(binding.window) && (binding.imgui != null
                ? UPilotWindowInputRegistry.VerifyInputFocus(binding.window, binding.target.elementName)
                : binding.root.focusController?.focusedElement is VisualElement actual
                    && (ReferenceEquals(actual, target) || target.Contains(actual)));
            void FocusGuard()
            {
                guard();
                while (!Focused())
                {
                    guard();
                    focusBudget.BeforeAcquire("STEP_EDITOR_FOCUS_RETRY_LIMIT_EXCEEDED");
                    if (focusBudget.RecoveryAttempts > 0)
                        Flow.FlowStepDiagnostics.Capture().Warning($"[UPilot Flow] Keyboard receiver focus recovery {focusBudget.RecoveryAttempts}/3; key events are not replayed.");
                    UPilotDesktopFocus.Ensure(binding.window, guard);
                    guard();
                    if (binding.imgui == null) { if (!Focused()) { guard(); target.Focus(); } }
                    else if (!Focused())
                    {
                        // Clicking a button or toggle to recover keyboard focus could repeat
                        // business effects. Only an explicitly mapped text receiver is safe.
                        if (binding.imgui.controlType != "TextField" && binding.imgui.controlType != "TextArea")
                            throw new InvalidOperationException("STEP_EDITOR_KEYBOARD_RECOVERY_UNSAFE");
                        var receipt = ClickCore(binding.target, guard);
                        if (!receipt.ok) throw new InvalidOperationException(receipt.state);
                    }
                    guard();
                }
                focusBudget.ObserveFocused();
            }
            FocusGuard();
            return UPilotKeyboardService.HandleKeyboardEvent(new KeyboardEventPayload {
                windowInstanceId = UPilotEntityIds.ToWireId(binding.window).ToString(), modifiers = modifiers }, "keypress", key, FocusGuard);
        }
        internal static GenericOkPayload ScrollPrepared(PreparedTarget binding, float x, float y, string[] modifiers, Action checkOriginalOwner) =>
            new UPilotPlayInputService().HandleMouseEvent(new MouseEventPayload { windowInstanceId = UPilotEntityIds.ToWireId(binding.window).ToString(),
                 elementName = binding.target.elementName, elementIndex = -1,
                action = "scroll", button = "left", scrollDeltaX = x, scrollDeltaY = y, modifiers = modifiers }, true, BoundGuard(binding, checkOriginalOwner));
    }
}
