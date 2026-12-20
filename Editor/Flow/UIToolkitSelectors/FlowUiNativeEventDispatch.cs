using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Frozen event facts; inspecting these descriptors has no native effects.</summary>
    public readonly struct FlowUiTextKeyEvent
    {
        public readonly KeyCode Key;
        public readonly char Character;
        public readonly EventModifiers Modifiers;
        public readonly bool Down, ChangesBuffer;
        public FlowUiTextKeyEvent(KeyCode key, char character, EventModifiers modifiers, bool down, bool changesBuffer)
        { Key = key; Character = character; Modifiers = modifiers; Down = down; ChangesBuffer = changesBuffer; }
    }

    /// <summary>
    /// Native event creation/dispatch on already-owned credentials. No fixture acquisition, runner,
    /// update subscription, timer, implicit driver selection or deadline is permitted here.
    /// Each method sends exactly one event under the current original committed phase.
    /// </summary>
    public readonly struct FlowUiKeyPreparation
    {
        public readonly string Kind;
        public readonly Action<Action> Dispatch;
        public FlowUiKeyPreparation(string kind, Action<Action> dispatch)
        { Kind = kind; Dispatch = dispatch; }
    }

    public abstract class FlowUiNativeEventDispatch
    {
        // Pure descriptors only. The existing executor commits every returned phase separately.
        public virtual IReadOnlyList<FlowUiKeyPreparation> PrepareKey(VisualElement target, KeyCode key, char character,
            EventModifiers modifiers, bool down) => Array.Empty<FlowUiKeyPreparation>();
        public abstract IReadOnlyList<FlowUiTextKeyEvent> TextEvents(char character);
        public abstract IReadOnlyList<FlowUiTextKeyEvent> KeyEvents(KeyCode key);
        public abstract void SendKey(VisualElement target, KeyCode key, char character,
            EventModifiers modifiers, bool down, Action guard, Action received);
        // The caller must prove the text edge unapplied. A device-backed provider must
        // retain its device receipt and repeat only the missing UI text delivery.
        public virtual void ReplayUnappliedText(VisualElement target, char character,
            EventModifiers modifiers, Action guard, Action received) =>
            throw new NotSupportedException("FLOW_UI_TEXT_REPLAY_PROVIDER_UNSUPPORTED");
        public abstract void SendPointer(string kind, VisualElement target, Vector2 point,
            int button, int pressed, EventModifiers modifiers, Action guard, Action received, int clickCount = 1);
        public abstract void SendCommand(VisualElement target, string command, bool validate, Action guard, Action received);
        public abstract void SendWheel(VisualElement target, Vector2 delta, Action guard, Action received);
    }
}
