// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot
{
    public sealed class UPilotKeyboardService
    {
        private static readonly string[] SupportedActions = { "keydown", "keyup", "keypress", "type" };

        private readonly UPilotBridge _bridge;

        public UPilotKeyboardService(UPilotBridge bridge)
        {
            _bridge = bridge;
        }

        public void RegisterCommands()
        {
            _bridge.Router.Register("keyboard.event", HandleKeyboardEventAsync);
        }

        private async Task HandleKeyboardEventAsync(string id, string json, CancellationToken token)
        {
            UPilotWindowInputRegistry.ValidatePayload<KeyboardEventPayload>(json);
            var command = JsonUtility.FromJson<KeyboardEventMessage>(json);
            var keyboardPayload = command?.payload ?? new KeyboardEventPayload();
            var action = keyboardPayload.action ?? string.Empty;

            if (Array.IndexOf(SupportedActions, action) < 0)
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", $"非法键盘动作：{action}", token,
                    "keyboard.event", new ErrorDetailPayload
                    {
                        stage = "preflight",
                        sideEffectsMayHaveOccurred = false,
                        candidates = SupportedActions,
                        nextAction = "Use one exact lowercase keyboard action from candidates.",
                    });
                return;
            }

            KeyCode parsedKeyCode = KeyCode.None;
            if (action != "type")
            {
                var keyCodeStr = keyboardPayload.keyCode ?? string.Empty;
                if (!Enum.TryParse<KeyCode>(keyCodeStr, true, out parsedKeyCode))
                {
                    await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", $"非法键盘键值：{keyCodeStr}", token, "keyboard.event");
                    return;
                }
            }

            try
            {
                var keyboardResult = await UPilotModalObserver.RunAsync(_bridge, id,
                    () => HandleKeyboardEvent(keyboardPayload, action, parsedKeyCode),
                    escapeGenericMenu: keyboardPayload.escapeGenericMenu,
                    target: () => UPilotWindowInputRegistry.Resolve(keyboardPayload.windowInstanceId));
                await _bridge.SendResultAsync(id, "keyboard.event", keyboardResult, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"键盘事件执行失败：{ex.Message}", token, "keyboard.event", errorDetail: null, exception: ex);
            }
        }

        /// <summary>Dispatches validated keyboard input on the main thread. Callers own modal observation and effect verification.</summary>
        public static GenericOkPayload HandleKeyboardEvent(KeyboardEventPayload payload, string action, KeyCode parsedKeyCode) =>
            HandleKeyboardEvent(payload, action, parsedKeyCode, null);
        internal static GenericOkPayload HandleKeyboardEvent(KeyboardEventPayload payload, string action, KeyCode parsedKeyCode, Action requireOriginalTarget)
        {
            requireOriginalTarget?.Invoke();
            var window = UPilotWindowInputRegistry.Resolve(payload.windowInstanceId);
            if (window == null)
            {
                return new GenericOkPayload
                {
                    ok = false,
                    state = $"WINDOW_NOT_AVAILABLE:{payload.windowInstanceId}",
                };
            }

            requireOriginalTarget?.Invoke(); if (EditorWindow.focusedWindow != window) window.Focus(); requireOriginalTarget?.Invoke();

            var mods = UPilotPlayInputService.ParseModifiers(payload.modifiers);
            // Unity's text editing key map matches Backspace with FunctionKey;
            // a character alone does not select the deletion operation.
            if (parsedKeyCode == KeyCode.Backspace) mods |= EventModifiers.FunctionKey;
            char character = payload.character == '\0' && parsedKeyCode == KeyCode.Backspace
                ? '\b' : payload.character;
            var evidence = new WindowInputEvidence
            {
                windowInstanceId = UPilotEntityIds.ToWireId(window).ToString(),
                windowHandle = UPilotWindowInputRegistry.Handle(window), enabled = true,
                controlType = "keyboard", dispatched = true, businessEffectVerified = false,
            };

            // Auto-route: if the window has UIToolkit content, prefer UIToolkit synthetic events
            var root = window.rootVisualElement;
            if (root != null && root.childCount > 0 && !(root.focusController?.focusedElement is IMGUIContainer))
            {
                var sent = SendUIToolkitKeyboardEvent(root, action, parsedKeyCode, character, payload.text, mods, requireOriginalTarget);
                if (sent)
                {
                    evidence.matchSource = "uitk-focused-element";
                    return new GenericOkPayload { ok = true, state = $"{action}:{payload.windowInstanceId}:uitoolkit", input = evidence };
                }
            }

            // Fallback: IMGUI SendEvent
            switch (action)
            {
                case "keydown":
                    requireOriginalTarget?.Invoke(); SendKeyDown(window, parsedKeyCode, character, mods);
                    break;
                case "keyup":
                    requireOriginalTarget?.Invoke(); SendKeyUp(window, parsedKeyCode, character, mods);
                    break;
                case "keypress":
                    requireOriginalTarget?.Invoke(); SendKeyDown(window, parsedKeyCode, character, mods);
                    requireOriginalTarget?.Invoke(); SendKeyUp(window, parsedKeyCode, character, mods);
                    break;
                case "type":
                    var text = payload.text ?? string.Empty;
                    foreach (var ch in text)
                    {
                        requireOriginalTarget?.Invoke(); window.SendEvent(new Event
                        {
                            type = EventType.KeyDown,
                            keyCode = KeyCode.None,
                            character = ch,
                            modifiers = mods,
                        });
                        requireOriginalTarget?.Invoke(); window.SendEvent(new Event
                        {
                            type = EventType.KeyUp,
                            keyCode = KeyCode.None,
                            character = ch,
                            modifiers = mods,
                        });
                    }
                    break;
            }

            evidence.matchSource = "imgui-window";
            return new GenericOkPayload { ok = true, state = $"{action}:{payload.windowInstanceId}", input = evidence };
        }

        private static bool SendUIToolkitKeyboardEvent(VisualElement root, string action, KeyCode keyCode, char character, string text, EventModifiers mods, Action requireOriginalTarget = null)
        {
            var target = root.panel?.visualTree;
            if (target == null) return false;

            // Try to use the currently focused element as the target
            var focused = root.focusController?.focusedElement as VisualElement;
            if (focused != null) target = focused;

            switch (action)
            {
                case "keydown":
                {
                    var imguiEvt = new Event { type = EventType.KeyDown, keyCode = keyCode, character = character, modifiers = mods };
                    using (var evt = KeyDownEvent.GetPooled(imguiEvt)) { requireOriginalTarget?.Invoke(); target.SendEvent(evt); }
                    return true;
                }
                case "keyup":
                {
                    var imguiEvt = new Event { type = EventType.KeyUp, keyCode = keyCode, character = character, modifiers = mods };
                    using (var evt = KeyUpEvent.GetPooled(imguiEvt)) { requireOriginalTarget?.Invoke(); target.SendEvent(evt); }
                    return true;
                }
                case "keypress":
                {
                    var downEvt = new Event { type = EventType.KeyDown, keyCode = keyCode, character = character, modifiers = mods };
                    using (var evt = KeyDownEvent.GetPooled(downEvt)) { requireOriginalTarget?.Invoke(); target.SendEvent(evt); }
                    var upEvt = new Event { type = EventType.KeyUp, keyCode = keyCode, character = character, modifiers = mods };
                    using (var evt = KeyUpEvent.GetPooled(upEvt)) { requireOriginalTarget?.Invoke(); target.SendEvent(evt); }
                    return true;
                }
                case "type":
                {
                    var t = text ?? string.Empty;
                    foreach (var ch in t)
                    {
                        var downEvt = new Event { type = EventType.KeyDown, keyCode = KeyCode.None, character = ch, modifiers = mods };
                        using (var evt = KeyDownEvent.GetPooled(downEvt)) { requireOriginalTarget?.Invoke(); target.SendEvent(evt); }
                        var upEvt = new Event { type = EventType.KeyUp, keyCode = KeyCode.None, character = ch, modifiers = mods };
                        using (var evt = KeyUpEvent.GetPooled(upEvt)) { requireOriginalTarget?.Invoke(); target.SendEvent(evt); }
                    }
                    return true;
                }
                default:
                    return false;
            }
        }

        private static void SendKeyDown(EditorWindow window, KeyCode keyCode, char character, EventModifiers modifiers)
        {
            window.SendEvent(new Event
            {
                type = EventType.KeyDown,
                keyCode = keyCode,
                character = character,
                modifiers = modifiers,
            });
        }

        private static void SendKeyUp(EditorWindow window, KeyCode keyCode, char character, EventModifiers modifiers)
        {
            window.SendEvent(new Event
            {
                type = EventType.KeyUp,
                keyCode = keyCode,
                character = character,
                modifiers = modifiers,
            });
        }
    }
}
