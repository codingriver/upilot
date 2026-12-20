using UnityEngine;
using UnityEngine.InputSystem;

namespace CodingRiver.UPilot.Flow.Providers.InputSystem
{
    internal static class InputSystemKeyMapping
    {
        private static readonly Key[] DigitKeys =
        { Key.Digit0, Key.Digit1, Key.Digit2, Key.Digit3, Key.Digit4, Key.Digit5, Key.Digit6, Key.Digit7, Key.Digit8, Key.Digit9 };

        public static bool TryMap(KeyCode keyCode, out Key inputSystemKey)
        {
            inputSystemKey = default;

            if (keyCode >= KeyCode.A && keyCode <= KeyCode.Z)
            {
                inputSystemKey = (Key)((int)Key.A + (keyCode - KeyCode.A));
                return true;
            }

            if (keyCode >= KeyCode.Alpha0 && keyCode <= KeyCode.Alpha9)
            {
                inputSystemKey = DigitKeys[keyCode - KeyCode.Alpha0];
                return true;
            }

            if (keyCode >= KeyCode.F1 && keyCode <= KeyCode.F12)
            { inputSystemKey = (Key)((int)Key.F1 + (keyCode - KeyCode.F1)); return true; }
            if (keyCode >= KeyCode.Keypad0 && keyCode <= KeyCode.Keypad9)
            { inputSystemKey = (Key)((int)Key.Numpad0 + (keyCode - KeyCode.Keypad0)); return true; }
            switch (keyCode)
            {
                case KeyCode.Space:
                    inputSystemKey = Key.Space;
                    return true;
                case KeyCode.Tab:
                    inputSystemKey = Key.Tab;
                    return true;
                case KeyCode.Return:
                    inputSystemKey = Key.Enter;
                    return true;
                case KeyCode.KeypadEnter:
                    inputSystemKey = Key.NumpadEnter;
                    return true;
                case KeyCode.Backspace:
                    inputSystemKey = Key.Backspace;
                    return true;
                case KeyCode.Escape:
                    inputSystemKey = Key.Escape;
                    return true;
                case KeyCode.Delete:
                    inputSystemKey = Key.Delete;
                    return true;
                case KeyCode.Insert:
                    inputSystemKey = Key.Insert;
                    return true;
                case KeyCode.Home:
                    inputSystemKey = Key.Home;
                    return true;
                case KeyCode.End:
                    inputSystemKey = Key.End;
                    return true;
                case KeyCode.PageUp:
                    inputSystemKey = Key.PageUp;
                    return true;
                case KeyCode.PageDown:
                    inputSystemKey = Key.PageDown;
                    return true;
                case KeyCode.UpArrow:
                    inputSystemKey = Key.UpArrow;
                    return true;
                case KeyCode.DownArrow:
                    inputSystemKey = Key.DownArrow;
                    return true;
                case KeyCode.LeftArrow:
                    inputSystemKey = Key.LeftArrow;
                    return true;
                case KeyCode.RightArrow:
                    inputSystemKey = Key.RightArrow;
                    return true;
                case KeyCode.LeftShift:
                    inputSystemKey = Key.LeftShift;
                    return true;
                case KeyCode.RightShift:
                    inputSystemKey = Key.RightShift;
                    return true;
                case KeyCode.LeftControl:
                    inputSystemKey = Key.LeftCtrl;
                    return true;
                case KeyCode.RightControl:
                    inputSystemKey = Key.RightCtrl;
                    return true;
                case KeyCode.LeftAlt:
                    inputSystemKey = Key.LeftAlt;
                    return true;
                case KeyCode.RightAlt:
                    inputSystemKey = Key.RightAlt;
                    return true;
                case KeyCode.LeftCommand: inputSystemKey = Key.LeftMeta; return true;
                case KeyCode.RightCommand: inputSystemKey = Key.RightMeta; return true;
                case KeyCode.KeypadDivide: inputSystemKey = Key.NumpadDivide; return true;
                case KeyCode.KeypadMultiply: inputSystemKey = Key.NumpadMultiply; return true;
                case KeyCode.KeypadMinus: inputSystemKey = Key.NumpadMinus; return true;
                case KeyCode.KeypadPlus: inputSystemKey = Key.NumpadPlus; return true;
                case KeyCode.KeypadPeriod: inputSystemKey = Key.NumpadPeriod; return true;
                default:
                    return false;
            }
        }

    }
}
