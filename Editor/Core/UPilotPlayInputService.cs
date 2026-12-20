// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot
{
    public sealed class UPilotPlayInputService
    {
        /// <summary>Must be called from the main thread.</summary>
        public GenericOkPayload SetPlayMode(string action)
        {
            if (action == "pause" || action == "resume")
            {
                if (!EditorApplication.isPlaying)
                {
                    return new GenericOkPayload
                    {
                        ok = false,
                        state = "edit",
                        status = "rejected",
                        blocked = true,
                        blockedReason = "PLAYMODE_REQUIRED",
                        nextAction = "Enter PlayMode explicitly before pausing or resuming.",
                    };
                }

                var shouldPause = action == "pause";
                var changed = EditorApplication.isPaused != shouldPause;
                if (EditorApplication.isPaused != shouldPause)
                    EditorApplication.isPaused = shouldPause;
                var observedState = CurrentPlayModeChangedPayload().state;
                return new GenericOkPayload
                {
                    ok = true,
                    state = observedState,
                    status = "completed",
                    changed = changed,
                    writeCount = changed ? 1 : 0,
                    requestedState = shouldPause ? "pause" : "play",
                    observedState = observedState,
                };
            }

            if (action == "play")
            {
                var changed = !EditorApplication.isPlaying;
                if (!EditorApplication.isPlaying)
                    EditorApplication.isPlaying = true;
                var observedState = CurrentPlayModeChangedPayload().state;
                return new GenericOkPayload
                {
                    ok = true,
                    state = observedState,
                    status = "completed",
                    changed = changed,
                    writeCount = changed ? 1 : 0,
                    requestedState = "play",
                    observedState = observedState,
                };
            }

            var stopped = EditorApplication.isPlaying;
            if (EditorApplication.isPlaying)
                EditorApplication.isPlaying = false;
            var state = CurrentPlayModeChangedPayload().state;
            return new GenericOkPayload
            {
                ok = true,
                state = state,
                status = "completed",
                changed = stopped,
                writeCount = stopped ? 1 : 0,
                requestedState = "edit",
                observedState = state,
            };
        }

        public PlayModeChangedPayload CurrentPlayModeChangedPayload() =>
            new PlayModeChangedPayload { state = UStatusService.Snapshot.playModeState };

        /// <summary>
        /// Injects a mouse event into the specified editor window.
        /// Chooses one route from the actual panel hit; dispatch is not business-effect verification.
        /// Must be called from the main thread.
        /// </summary>
        public GenericOkPayload HandleMouseEvent(MouseEventPayload payload) => HandleMouseEvent(payload, false);

        public GenericOkPayload HandleMouseEvent(MouseEventPayload payload, bool exactElementName) => HandleMouseEvent(payload, exactElementName, null);
        internal GenericOkPayload HandleMouseEvent(MouseEventPayload payload, bool exactElementName, Action requireOriginalTarget)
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

            // Pointer routing uses the exact window/panel and hit coordinates. Keyboard
            // focus is acquired by the input operation only when it is required.
            requireOriginalTarget?.Invoke();

            int button = payload.button switch
            {
                "middle" => 2,
                "right" => 1,
                _ => 0,
            };

            var pos = new Vector2(payload.x, payload.y);
            var uiRoot = window.rootVisualElement;
            VisualElement matchedElement = null;
            bool imguiMatched = false;
            var evidence = new WindowInputEvidence
            {
                windowInstanceId = UPilotEntityIds.ToWireId(window).ToString(),
                windowHandle = UPilotWindowInputRegistry.Handle(window), matchSource = "coordinates",
            };

            // S4: auto-coordinate from elementName
            if (!string.IsNullOrEmpty(payload.elementName) || payload.elementIndex >= 0)
            {
                var candidates = new System.Collections.Generic.List<VisualElement>();
                if (uiRoot != null)
                {
                    CollectAllElements(uiRoot, candidates);
                    candidates = candidates.Where(e => !(e is IMGUIContainer) &&
                        (string.IsNullOrEmpty(payload.elementName) || e.name == payload.elementName ||
                         (!exactElementName && e is TextElement text && text.text == payload.elementName))).ToList();
                }
                if (candidates.Count > 0)
                {
                    if (payload.elementIndex < 0 && candidates.Count != 1)
                        return new GenericOkPayload { ok = false, state = "ELEMENT_AMBIGUOUS", input = evidence };
                    int index = payload.elementIndex < 0 ? 0 : payload.elementIndex;
                    if (index >= candidates.Count)
                        return new GenericOkPayload { ok = false, state = "ELEMENT_INDEX_OUT_OF_RANGE", input = evidence };
                    matchedElement = candidates[index];
                    if (!matchedElement.enabledInHierarchy || !matchedElement.visible || matchedElement.resolvedStyle.display == DisplayStyle.None
                        || matchedElement.worldBound.width <= 0 || matchedElement.worldBound.height <= 0)
                        return new GenericOkPayload { ok = false, state = "ELEMENT_NOT_INTERACTABLE", input = evidence };
                    pos = matchedElement.worldBound.center;
                    var picked = uiRoot.panel?.Pick(pos);
                    if (picked == null || (picked != matchedElement && !matchedElement.Contains(picked)))
                        return new GenericOkPayload { ok = false, state = "ELEMENT_CLIPPED_OR_OCCLUDED", input = evidence };
                    evidence.text = (matchedElement as TextElement)?.text ?? matchedElement.name;
                    evidence.controlType = matchedElement.GetType().Name;
                    evidence.localRect = matchedElement.worldBound;
                    evidence.clipRect = uiRoot.worldBound;
                    evidence.matchSource = "uitoolkit";
                    evidence.enabled = true;
                }
                else
                {
                    if (!UPilotWindowInputRegistry.TryFind(window, payload.elementName, payload.elementIndex, out var hit, out var error))
                        return new GenericOkPayload { ok = false, state = error, input = hit ?? evidence };
                    evidence = hit;
                    pos = evidence.localRect.center;
                    imguiMatched = true;
                }
            }

            var mods = ParseModifiers(payload.modifiers);

            // Resolve before dispatch. Merely having a visual tree does not identify the hit.
            var pickedElement = uiRoot?.panel?.Pick(pos);
            bool pickedIMGUI = false;
            for (var ancestor = pickedElement; ancestor != null; ancestor = ancestor.parent)
                if (ancestor is IMGUIContainer) { pickedIMGUI = true; break; }
            evidence.position = pos;
            evidence.hitVerified = matchedElement != null || imguiMatched || pickedElement != null;
            evidence.hitType = pickedElement?.GetType().FullName ?? (imguiMatched ? "registered-imgui-control" : "unknown");
            evidence.hitName = pickedElement?.name ?? evidence.text ?? "";
            evidence.eventConsumption = "unobserved";
            if (pickedElement != null && !imguiMatched) evidence.enabled = pickedElement.enabledInHierarchy;
            if (!imguiMatched && !pickedIMGUI && pickedElement != null)
            {
                evidence.dispatchRoute = "uitoolkit";
                if (!pickedElement.enabledInHierarchy)
                    return new GenericOkPayload { ok = false, state = "ELEMENT_NOT_INTERACTABLE", input = evidence };
                var sent = SendUIToolkitMouseEvent(matchedElement ?? pickedElement, payload.action, pos, button, mods, payload.scrollDeltaX, payload.scrollDeltaY, requireOriginalTarget);
                evidence.dispatched = sent;
                return new GenericOkPayload { ok = sent, state = sent ? $"{payload.action}:{payload.windowInstanceId}:uitoolkit" : $"unknown_action:{payload.action}", input = evidence };
            }
            evidence.dispatchRoute = "imgui";

            // Fallback: IMGUI SendEvent
            switch (payload.action)
            {
                case "down":
                    requireOriginalTarget?.Invoke(); window.SendEvent(new Event { type = EventType.MouseDown, mousePosition = pos, button = button, modifiers = mods });
                    break;
                case "up":
                    requireOriginalTarget?.Invoke(); window.SendEvent(new Event { type = EventType.MouseUp, mousePosition = pos, button = button, modifiers = mods });
                    break;
                case "drag":
                    requireOriginalTarget?.Invoke(); window.SendEvent(new Event { type = EventType.MouseDrag, mousePosition = pos, button = button, modifiers = mods });
                    break;
                case "move":
                    requireOriginalTarget?.Invoke(); window.SendEvent(new Event { type = EventType.MouseMove, mousePosition = pos, modifiers = mods });
                    break;
                case "click":
                    requireOriginalTarget?.Invoke(); window.SendEvent(new Event { type = EventType.MouseDown, mousePosition = pos, button = button, clickCount = 1, modifiers = mods });
                    requireOriginalTarget?.Invoke(); window.SendEvent(new Event { type = EventType.MouseUp, mousePosition = pos, button = button, clickCount = 1, modifiers = mods });
                    break;
                case "doubleclick":
                    requireOriginalTarget?.Invoke(); window.SendEvent(new Event { type = EventType.MouseDown, mousePosition = pos, button = button, clickCount = 2, modifiers = mods });
                    requireOriginalTarget?.Invoke(); window.SendEvent(new Event { type = EventType.MouseUp, mousePosition = pos, button = button, clickCount = 2, modifiers = mods });
                    break;
                case "scroll":
                    var delta = new Vector2(payload.scrollDeltaX, payload.scrollDeltaY);
                    requireOriginalTarget?.Invoke(); window.SendEvent(new Event { type = EventType.ScrollWheel, mousePosition = pos, delta = delta, modifiers = mods });
                    break;
                default:
                    return new GenericOkPayload { ok = false, state = $"unknown_action:{payload.action}" };
            }

            evidence.dispatched = true;
            return new GenericOkPayload { ok = true, state = $"{payload.action}:{payload.windowInstanceId}", input = evidence };
        }

        private static bool SendUIToolkitMouseEvent(VisualElement root, string action, Vector2 pos, int button, EventModifiers mods, float scrollDx, float scrollDy, Action requireOriginalTarget = null)
        {
            var imguiBase = new Event { mousePosition = pos, button = button, modifiers = mods };

            switch (action)
            {
                case "down":
                    imguiBase.type = EventType.MouseDown;
                    using (var evt = PointerDownEvent.GetPooled(imguiBase)) { requireOriginalTarget?.Invoke(); root.SendEvent(evt); }
                    return true;
                case "up":
                    imguiBase.type = EventType.MouseUp;
                    using (var evt = PointerUpEvent.GetPooled(imguiBase)) { requireOriginalTarget?.Invoke(); root.SendEvent(evt); }
                    return true;
                case "drag":
                case "move":
                    imguiBase.type = EventType.MouseMove;
                    using (var evt = PointerMoveEvent.GetPooled(imguiBase)) { requireOriginalTarget?.Invoke(); root.SendEvent(evt); }
                    return true;
                case "click":
                    imguiBase.type = EventType.MouseDown;
                    using (var down = PointerDownEvent.GetPooled(imguiBase)) { requireOriginalTarget?.Invoke(); root.SendEvent(down); }
                    imguiBase.type = EventType.MouseUp;
                    using (var up = PointerUpEvent.GetPooled(imguiBase)) { requireOriginalTarget?.Invoke(); root.SendEvent(up); }
                    return true;
                case "doubleclick":
                    imguiBase.type = EventType.MouseDown;
                    imguiBase.clickCount = 2;
                    using (var down = PointerDownEvent.GetPooled(imguiBase)) { requireOriginalTarget?.Invoke(); root.SendEvent(down); }
                    imguiBase.type = EventType.MouseUp;
                    using (var up = PointerUpEvent.GetPooled(imguiBase)) { requireOriginalTarget?.Invoke(); root.SendEvent(up); }
                    return true;
                case "scroll":
                    imguiBase.type = EventType.ScrollWheel;
                    imguiBase.delta = new Vector2(scrollDx, scrollDy);
                    using (var evt = WheelEvent.GetPooled(imguiBase)) { requireOriginalTarget?.Invoke(); root.SendEvent(evt); }
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Parses string modifier names into Unity EventModifiers flags.
        /// Accepted values: shift, control/ctrl, alt, command/cmd
        /// </summary>
        public static EventModifiers ParseModifiers(string[] modifiers)
        {
            if (modifiers == null || modifiers.Length == 0) return EventModifiers.None;

            var result = EventModifiers.None;
            foreach (var m in modifiers)
            {
                switch (m?.ToLowerInvariant())
                {
                    case "shift":
                        result |= EventModifiers.Shift;
                        break;
                    case "control":
                    case "ctrl":
                        result |= EventModifiers.Control;
                        break;
                    case "alt":
                        result |= EventModifiers.Alt;
                        break;
                    case "command":
                    case "cmd":
                        result |= EventModifiers.Command;
                        break;
                }
            }
            return result;
        }

        private static void CollectAllElements(VisualElement element, System.Collections.Generic.List<VisualElement> all)
        {
            if (element == null) return;
            all.Add(element);
            foreach (var child in element.hierarchy.Children())
                CollectAllElements(child, all);
        }
    }
}
