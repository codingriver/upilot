using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class EditorAutomationTarget
    {
        public string windowType;
        public string windowTitle;
        public string windowHandle;
        public string elementName;
    }

    [Serializable]
    public sealed class EditorAutomationObservation
    {
        public bool windowExists, exists, enabled, visible, interactable, hasValue;
        public string text, value, windowHandle, errorCode, errorMessage;
        [NonSerialized] internal Exception failure;
        [NonSerialized] internal EditorWindow host;
        [NonSerialized] internal VisualElement element;
        [NonSerialized] internal WindowInputEvidence imgui;
    }

    /// <summary>Editor actions shared with the MCP input services. Queries never focus or repaint windows.</summary>
    public static partial class UPilotEditorAutomationService
    {
        private static readonly PropertyInfo WorldClipProperty = typeof(VisualElement).GetProperty(
            "worldClip", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        public static EditorWindow ResolveWindow(EditorAutomationTarget target, bool allowDestroyedBoundWindow = false)
        {
            if (target == null || string.IsNullOrWhiteSpace(target.windowType))
                throw new ArgumentException("An exact windowType is required.");
            bool Matches(EditorWindow window) => window != null && window.GetType().FullName == target.windowType
                && (string.IsNullOrEmpty(target.windowTitle) || window.titleContent?.text == target.windowTitle);
            if (!string.IsNullOrEmpty(target.windowHandle))
            {
                var bound = UPilotWindowInputRegistry.ResolveHandle(target.windowHandle);
                if (bound == null && allowDestroyedBoundWindow
                    && UPilotWindowInputRegistry.TryParseCurrentHandle(target.windowHandle, out _)) return null;
                if (!Matches(bound)) throw new InvalidOperationException("WINDOW_IDENTITY_STALE");
                return bound;
            }
            var matches = Resources.FindObjectsOfTypeAll<EditorWindow>().Where(Matches).ToArray();
            if (matches.Length > 1) throw new InvalidOperationException("WINDOW_AMBIGUOUS");
            return matches.SingleOrDefault();
        }

        public static EditorAutomationObservation Query(EditorAutomationTarget target, bool allowDestroyedBoundWindow = false)
        {
            var result = new EditorAutomationObservation();
            EditorWindow window;
            try { window = ResolveWindow(target, allowDestroyedBoundWindow); }
            catch (InvalidOperationException ex)
            { result.errorCode = ex.Message; result.errorMessage = ex.Message; result.failure = ex; return result; }
            if (window == null) return Error(result, "WINDOW_NOT_FOUND");
            result.host = window;
            result.windowExists = true;
            result.windowHandle = UPilotWindowInputRegistry.Handle(window);
            if (string.IsNullOrEmpty(target.elementName))
            {
                result.exists = result.enabled = result.visible = result.interactable = true;
                result.text = window.titleContent?.text ?? "";
                return result;
            }
            var root = window.rootVisualElement;
            var elements = root?.Query<VisualElement>(name: target.elementName).ToList()
                .Where(element => !(element is IMGUIContainer)).ToArray() ?? Array.Empty<VisualElement>();
            if (elements.Length > 1) return Error(result, "ELEMENT_AMBIGUOUS");
            if (elements.Length == 1)
            {
                var element = elements[0];
                result.exists = true;
                result.element = element;
                result.enabled = element.enabledInHierarchy;
                var rect = element.worldBound;
                if (!TryReadWorldClip(element, out var clip, out var clipFailure))
                {
                    result.failure = clipFailure;
                    return Error(result, "ELEMENT_VISIBILITY_UNSUPPORTED");
                }
                result.visible = element.visible && element.resolvedStyle.display != DisplayStyle.None
                    && rect.width > 0 && rect.height > 0 && root.worldBound.Contains(rect.center)
                    && clip.Contains(rect.center);
                var hit = root.panel?.Pick(rect.center);
                result.interactable = result.enabled && result.visible
                    && hit != null && (hit == element || element.Contains(hit));
                result.text = (element as TextElement)?.text ?? "";
                result.hasValue = ReadValue(element, out result.value);
                return result;
            }
            if (!UPilotWindowInputRegistry.TryFind(window, target.elementName, -1, out var evidence, out var error,
                includeNonInteractable: true))
                return Error(result, error == "IMGUI_LOCATOR_UNSUPPORTED" && root != null
                    && root.Query<IMGUIContainer>().ToList().Count == 0 ? "ELEMENT_NOT_FOUND" : error);
            result.exists = true;
            result.imgui = evidence;
            result.enabled = evidence.enabled;
            var local = evidence.localRect;
            result.visible = local.width > 0 && local.height > 0 && evidence.clipRect.Contains(local.center)
                && new Rect(Vector2.zero, window.position.size).Contains(local.center);
            result.interactable = result.enabled && result.visible;
            result.text = evidence.hasObservedValue && evidence.controlType == "Label"
                ? evidence.observedValue ?? "" : evidence.text ?? "";
            result.hasValue = evidence.hasObservedValue;
            result.value = evidence.observedValue ?? "";
            return result;
        }

        private static EditorAutomationObservation Error(EditorAutomationObservation result, string code)
        { result.errorCode = code; result.errorMessage = code; return result; }

        private static bool TryReadWorldClip(VisualElement element, out Rect clip, out Exception failure)
        {
            clip = default;
            failure = null;
            if (WorldClipProperty == null || WorldClipProperty.PropertyType != typeof(Rect)) return false;
            try
            {
                // Unity's computed clipping rectangle includes USS and all clipping ancestors.
                clip = (Rect)WorldClipProperty.GetValue(element);
                return true;
            }
            catch (Exception ex)
            {
                failure = ex;
                Flow.FlowStepDiagnostics.Capture().Exception(ex, "Reading computed Editor control clipping failed.");
                return false;
            }
        }

        private static bool ReadValue(VisualElement element, out string value)
        {
            value = "";
            switch (element)
            {
                case INotifyValueChanged<string> field: value = field.value ?? ""; return true;
                case INotifyValueChanged<bool> field: value = field.value ? "true" : "false"; return true;
                case INotifyValueChanged<int> field: value = field.value.ToString(CultureInfo.InvariantCulture); return true;
                case INotifyValueChanged<long> field: value = field.value.ToString(CultureInfo.InvariantCulture); return true;
                case INotifyValueChanged<float> field: value = field.value.ToString("R", CultureInfo.InvariantCulture); return true;
                case INotifyValueChanged<double> field: value = field.value.ToString("R", CultureInfo.InvariantCulture); return true;
                default: return false;
            }
        }

        /// <summary>Read the owning Bridge's current snapshot; this never repairs or changes Editor mode.</summary>
        public static void RequireMutationAllowed()
        {
            if (UPilotProjectConfig.Current.safety?.writeAccessApproved != true)
                throw new InvalidOperationException("WRITE_ACCESS_NOT_APPROVED");
            var context = UPilotBridge.Instance.GetEditorExecutionContext("automation.editor.action");
            if (context == null || !context.connected || !context.authoritative || context.isStale
                || !Flow.FlowRuntimeState.CanContinueFlow())
                throw new InvalidOperationException("STEP_EDITOR_NOT_READY");
        }

        public static GenericOkPayload Click(EditorAutomationTarget target) => ClickCore(target, null);
        private static GenericOkPayload ClickCore(EditorAutomationTarget target, Action requireOriginalTarget)
        {
            requireOriginalTarget?.Invoke();
            RequireMutationAllowed();
            var observed = Query(target);
            if (!string.IsNullOrEmpty(observed.errorCode)) return Rejected(observed.errorCode);
            if (!observed.interactable) return Rejected("ELEMENT_NOT_INTERACTABLE");
            var window = ResolveWindow(target);
            return new UPilotPlayInputService().HandleMouseEvent(new MouseEventPayload
            {
                action = "click", button = "left", windowInstanceId = UPilotEntityIds.ToWireId(window).ToString(),
                 elementName = target.elementName, elementIndex = -1,
            }, exactElementName: true, requireOriginalTarget: requireOriginalTarget);
        }

        public static GenericOkPayload Input(EditorAutomationTarget target, string text, string mode) => InputCore(target, text, mode, null);
        private static GenericOkPayload InputCore(EditorAutomationTarget target, string text, string mode, Action requireOriginalTarget)
        {
            foreach (var receipt in InputRoutine(target, text, mode, requireOriginalTarget))
                if (receipt != null) return receipt;
            throw new InvalidOperationException("ELEMENT_INPUT_OUTCOME_UNKNOWN");
        }

        // Null yields are native-event boundaries. Flow advances one boundary per committed
        // phase; synchronous public callers consume the same routine without changing semantics.
        private static System.Collections.Generic.IEnumerable<GenericOkPayload> InputRoutine(
            EditorAutomationTarget target, string text, string mode, Action requireOriginalTarget)
        {
            requireOriginalTarget?.Invoke();
            if (mode != "replace" && mode != "append") throw new ArgumentException("mode must be replace or append.");
            if (text == null) throw new ArgumentNullException(nameof(text));
            var window = ResolveWindow(target);
            if (window == null) { yield return Rejected("WINDOW_NOT_FOUND"); yield break; }
            var matches = window.rootVisualElement?.Query<VisualElement>(name: target.elementName).ToList();
            if (matches?.Count > 1) { yield return Rejected("ELEMENT_AMBIGUOUS"); yield break; }
            var element = matches?.SingleOrDefault();
            if (element is TextField textField && textField.isReadOnly) { yield return Rejected("ELEMENT_READ_ONLY"); yield break; }
            var input = element?.Q<VisualElement>(name: "unity-text-input")
                ?? element?.Q<VisualElement>(className: "unity-text-input");
            Func<string> liveInputValue = null;
            if (element != null && input == null && !(element is TextField)) { yield return Rejected("ELEMENT_NOT_TEXT_INPUT"); yield break; }
            if (element == null)
            {
                if (!UPilotWindowInputRegistry.TryFind(window, target.elementName, -1, out var field, out var error))
                { yield return Rejected(error); yield break; }
                if (field.controlType != "TextField" && field.controlType != "TextArea")
                { yield return Rejected("ELEMENT_NOT_TEXT_INPUT"); yield break; }
                if (!UPilotWindowInputRegistry.TryBindInputValue(window, target.elementName, out liveInputValue))
                { yield return Rejected("ELEMENT_INPUT_LIVE_READBACK_REQUIRED"); yield break; }
            }
            var payload = new KeyboardEventPayload { windowInstanceId = UPilotEntityIds.ToWireId(window).ToString() };
            var focusBudget = new CodingRiver.UPilot.Flow.FlowFocusBudget(UPilotFocusController.TargetKey(window, element, target.elementName));
            var diagnostics = Flow.FlowStepDiagnostics.Capture();
            bool initialized = false, selectedAll = false;
            var nativeField = element as TextField;
            string expectedBuffer = nativeField != null ? nativeField.text : liveInputValue?.Invoke();
            if (expectedBuffer == null) { yield return Rejected("ELEMENT_INPUT_BUFFER_UNVERIFIED"); yield break; }
            int cursor = nativeField?.cursorIndex ?? expectedBuffer.Length, selection = nativeField?.selectIndex ?? expectedBuffer.Length;
            string Buffer() => nativeField != null ? nativeField.text : liveInputValue?.Invoke();
            void Guard() { requireOriginalTarget?.Invoke(); if (ResolveWindow(target) != window) throw new InvalidOperationException("WINDOW_IDENTITY_STALE"); }
            GenericOkPayload lastReceipt = null;
            GenericOkPayload RejectInput(string code) => Rejected(code, lastReceipt);
            System.Collections.Generic.IEnumerable<GenericOkPayload> EnsureFocus()
            {
                Guard();
                if (HasInputFocus(window, element, target.elementName)) { initialized = true; focusBudget.ObserveFocused(); yield break; }
                bool restoring = initialized;
                while (!HasInputFocus(window, element, target.elementName))
                {
                    Guard();
                    bool exhausted = false;
                    try { focusBudget.BeforeAcquire("ELEMENT_FOCUS_RETRY_LIMIT_EXCEEDED"); }
                    catch (InvalidOperationException error) when (error.Message == "ELEMENT_FOCUS_RETRY_LIMIT_EXCEEDED") { exhausted = true; }
                    if (exhausted) { yield return RejectInput("ELEMENT_FOCUS_RETRY_LIMIT_EXCEEDED"); yield break; }
                    if (focusBudget.RecoveryAttempts > 0)
                        diagnostics.Warning($"[UPilot Flow] Editor input focus recovery {focusBudget.RecoveryAttempts}/3; input contents omitted.");
                    initialized = true;
                    if (Buffer() != expectedBuffer) { yield return RejectInput("ELEMENT_INPUT_REPLAY_UNSAFE"); yield break; }
                    UPilotDesktopFocus.Ensure(window, Guard);
                    yield return null;
                    if (element != null) { Guard(); (input ?? element).Focus(); Guard(); }
                    else { var clicked = ClickCore(target, requireOriginalTarget); if (!clicked.ok) { yield return clicked; yield break; } }
                    yield return null;
                }
                if (Buffer() != expectedBuffer) { yield return RejectInput("ELEMENT_INPUT_REPLAY_UNSAFE"); yield break; }
                if (restoring)
                {
                    if (nativeField != null) { Guard(); nativeField.SelectRange(cursor, selection); Guard(); }
                    else
                    {
                        var restore = new KeyboardEventPayload { windowInstanceId = payload.windowInstanceId,
                            modifiers = selectedAll ? new[] { Application.platform == RuntimePlatform.OSXEditor ? "command" : "control" } : null };
                        var key = selectedAll ? KeyCode.A : KeyCode.End;
                        foreach (var edge in new[] { "keydown", "keyup" })
                        {
                            lastReceipt = UPilotKeyboardService.HandleKeyboardEvent(restore, edge, key, Guard);
                            if (!lastReceipt.ok || Buffer() != expectedBuffer) { yield return RejectInput("ELEMENT_INPUT_REPLAY_UNSAFE"); yield break; }
                            yield return null;
                        }
                    }
                }
                // Focus may change in a callback. The same bounded counter owns recovery.
                if (!HasInputFocus(window, element, target.elementName))
                    foreach (var receipt in EnsureFocus()) { yield return receipt; if (receipt != null) yield break; }
            }
            System.Collections.Generic.IEnumerable<GenericOkPayload> Send(KeyCode key, string after, char character = '\0', bool selectAll = false)
            {
                foreach (var receipt in EnsureFocus()) { yield return receipt; if (receipt != null) yield break; }
                if (Buffer() != expectedBuffer) { yield return RejectInput("ELEMENT_INPUT_REPLAY_UNSAFE"); yield break; }
                payload.character = character;
                while (true)
                {
                    lastReceipt = UPilotKeyboardService.HandleKeyboardEvent(payload, "keydown", key, Guard);
                    if (!lastReceipt.ok) { yield return lastReceipt; yield break; }
                    if (Buffer() == after) break;
                    if (after == expectedBuffer || Buffer() != expectedBuffer || HasInputFocus(window, element, target.elementName))
                    { yield return RejectInput("ELEMENT_INPUT_VALUE_MISMATCH"); yield break; }
                    yield return null;
                    foreach (var receipt in EnsureFocus()) { yield return receipt; if (receipt != null) yield break; }
                }
                expectedBuffer = after;
                cursor = after.Length; selection = selectAll ? 0 : cursor; selectedAll = selectAll;
                yield return null;
                foreach (var receipt in EnsureFocus()) { yield return receipt; if (receipt != null) yield break; }
                if (Buffer() != expectedBuffer) { yield return RejectInput("ELEMENT_INPUT_REPLAY_UNSAFE"); yield break; }
                lastReceipt = UPilotKeyboardService.HandleKeyboardEvent(payload, "keyup", key, Guard);
                if (!lastReceipt.ok) { yield return lastReceipt; yield break; }
                if (Buffer() != expectedBuffer) { yield return RejectInput("ELEMENT_INPUT_REPLAY_UNSAFE"); yield break; }
                yield return null;
            }
            if (mode == "replace")
            {
                payload.modifiers = new[] { Application.platform == RuntimePlatform.OSXEditor ? "command" : "control" };
                foreach (var receipt in Send(KeyCode.A, expectedBuffer, selectAll: true)) { yield return receipt; if (receipt != null) yield break; }
                payload.modifiers = null;
                foreach (var receipt in Send(KeyCode.Backspace, "", '\b')) { yield return receipt; if (receipt != null) yield break; }
            }
            else
            {
                bool mac = Application.platform == RuntimePlatform.OSXEditor;
                payload.modifiers = new[] { mac ? "command" : "control" };
                foreach (var receipt in Send(mac ? KeyCode.DownArrow : KeyCode.End, expectedBuffer)) { yield return receipt; if (receipt != null) yield break; }
                payload.modifiers = null;
            }
            foreach (char character in text)
                foreach (var receipt in Send(KeyCode.None, expectedBuffer + character, character)) { yield return receipt; if (receipt != null) yield break; }
            foreach (var receipt in EnsureFocus()) { yield return receipt; if (receipt != null) yield break; }
            if (Buffer() != expectedBuffer) { yield return RejectInput("ELEMENT_INPUT_REPLAY_UNSAFE"); yield break; }
            yield return lastReceipt;
        }

        private static bool HasInputFocus(EditorWindow window, VisualElement element, string elementName)
        {
            if (!UPilotDesktopFocus.HasFocus(window)) return false;
            if (element == null) return UPilotWindowInputRegistry.VerifyInputFocus(window, elementName);
            var root = window.rootVisualElement;
            var focused = root.focusController?.focusedElement as VisualElement;
            return root.Contains(element) && focused != null && (focused == element || element.Contains(focused));
        }

        private static GenericOkPayload Rejected(string code, GenericOkPayload receipt = null)
        {
            var result = receipt ?? new GenericOkPayload();
            result.ok = false;
            result.state = code;
            return result;
        }
    }
}
