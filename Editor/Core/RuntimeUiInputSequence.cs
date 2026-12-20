using System.Collections.Generic;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // Execution-local input progress, retained only with the original native binding.
    // No timer, scheduler, global state, retry budget or Domain Reload rebinding.
    internal sealed class RuntimeUiInputSequence
    {
        internal sealed class Edge
        {
            internal KeyCode Key;
            internal char Character;
            internal EventModifiers Modifiers;
            internal EventType Type;
            internal string Before, After;
            internal int Cursor, Anchor;
        }
        internal readonly List<Edge> Edges = new();
        internal readonly RuntimeUiBinding Binding;
        internal int Next, Cursor, Anchor;
        internal string Buffer;
        internal RuntimeUiInputSequence(RuntimeUiBinding binding, string before, string text, string mode, bool keyUp)
        {
            Binding = binding; Buffer = before; Cursor = Anchor = before.Length;
            string buffer = before;
            void Key(KeyCode key, char character, EventModifiers modifiers, string after, bool selectAll = false)
            {
                int cursor = after.Length, anchor = selectAll ? 0 : cursor;
                Edges.Add(new Edge { Key = key, Character = character, Modifiers = modifiers, Type = EventType.KeyDown,
                    Before = buffer, After = after, Cursor = cursor, Anchor = anchor });
                if (keyUp) Edges.Add(new Edge { Key = key, Character = character, Modifiers = modifiers, Type = EventType.KeyUp,
                    Before = after, After = after, Cursor = cursor, Anchor = anchor });
                buffer = after;
            }
            bool mac = Application.platform == RuntimePlatform.OSXEditor;
            var control = mac ? EventModifiers.Command : EventModifiers.Control;
            if (mode == "replace")
            {
                Key(KeyCode.A, '\0', control, buffer, true);
                Key(KeyCode.Backspace, '\b', keyUp ? EventModifiers.FunctionKey : EventModifiers.None, "");
            }
            // Append starts at the verified string end. Selection is restored by the
            // exact adapter; End may use stale rendered character/line geometry (TMP).
            foreach (char character in text) Key(KeyCode.None, character, EventModifiers.None, buffer + character);
        }
    }
}
