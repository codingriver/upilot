using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using static UnityEditor.TypeCache;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    public static class ActionHelpers
    {
        public static string Require(Dictionary<string, string> parameters, string actionName, string key)
        {
            if (!parameters.TryGetValue(key, out string value))
            {
                throw new UPilotFlowException(ErrorCodes.ActionParameterMissing, $"Action {actionName} is missing parameter {key}.");
            }

            return value;
        }

        public static MouseButton ParseMouseButton(Dictionary<string, string> parameters, string actionName, string key = "button", MouseButton defaultValue = MouseButton.LeftMouse)
        {
            if (parameters == null || !parameters.TryGetValue(key, out string literal) || string.IsNullOrWhiteSpace(literal))
            {
                return defaultValue;
            }

            switch (literal.Trim().ToLowerInvariant())
            {
                case "left":
                case "leftmouse":
                case "0":
                    return MouseButton.LeftMouse;
                case "right":
                case "rightmouse":
                case "1":
                    return MouseButton.RightMouse;
                case "middle":
                case "middlemouse":
                case "2":
                    return MouseButton.MiddleMouse;
                default:
                    throw new UPilotFlowException(ErrorCodes.ActionParameterInvalid, $"Action {actionName} parameter '{key}' is invalid: {literal}");
            }
        }

        public static EventModifiers ParseEventModifiers(Dictionary<string, string> parameters, string actionName, string key = "modifiers")
        {
            if (parameters == null || !parameters.TryGetValue(key, out string literal) || string.IsNullOrWhiteSpace(literal))
            {
                return EventModifiers.None;
            }

            EventModifiers modifiers = EventModifiers.None;
            string[] parts = literal.Split(new[] { ',', '+', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in parts)
            {
                switch (part.Trim().ToLowerInvariant())
                {
                    case "none":
                        modifiers = EventModifiers.None;
                        break;
                    case "shift":
                        modifiers |= EventModifiers.Shift;
                        break;
                    case "ctrl":
                    case "control":
                        modifiers |= EventModifiers.Control;
                        break;
                    case "alt":
                        modifiers |= EventModifiers.Alt;
                        break;
                    case "cmd":
                    case "command":
                    case "meta":
                        modifiers |= EventModifiers.Command;
                        break;
                    default:
                        throw new UPilotFlowException(ErrorCodes.ActionParameterInvalid, $"Action {actionName} parameter '{key}' is invalid: {part}");
                }
            }

            return modifiers;
        }

        public static string RequireMenuItem(Dictionary<string, string> parameters, string actionName)
        {
            if (parameters.TryGetValue("item", out string itemName) && !string.IsNullOrWhiteSpace(itemName))
            {
                return itemName;
            }

            if (parameters.TryGetValue("value", out string value) && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }

            throw new UPilotFlowException(ErrorCodes.ActionParameterMissing, $"Action {actionName} is missing parameter item.");
        }

        public static bool TryMapCharacterToKeyCode(char character, out KeyCode keyCode)
        {
            keyCode = KeyCode.None;

            if (character >= 'a' && character <= 'z')
            {
                keyCode = (KeyCode)((int)KeyCode.A + (character - 'a'));
                return true;
            }

            if (character >= 'A' && character <= 'Z')
            {
                keyCode = (KeyCode)((int)KeyCode.A + (character - 'A'));
                return true;
            }

            if (character >= '0' && character <= '9')
            {
                keyCode = (KeyCode)((int)KeyCode.Alpha0 + (character - '0'));
                return true;
            }

            switch (character)
            {
                case ' ':
                    keyCode = KeyCode.Space;
                    return true;
                case '\t':
                    keyCode = KeyCode.Tab;
                    return true;
                case '\n':
                case '\r':
                    keyCode = KeyCode.Return;
                    return true;
                default:
                    return false;
            }
        }

        public static DropdownMenu TryGetDropdownMenu(VisualElement element)
        {
            if (element is UnityEditor.UIElements.ToolbarMenu toolbarMenu)
                return toolbarMenu.menu;
            return null;
        }

        public static IEnumerable<string> MenuItemNameCandidates(string itemName)
        {
            if (string.IsNullOrWhiteSpace(itemName))
                yield break;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var candidate in BuildMenuItemNameCandidates(itemName))
            {
                if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
                    yield return candidate;
            }
        }

        private static IEnumerable<string> BuildMenuItemNameCandidates(string itemName)
        {
            string trimmed = itemName.Trim();
            yield return trimmed;

            string slashNormalized = NormalizeMenuPath(trimmed, '/');
            yield return slashNormalized;

            string arrowNormalized = NormalizeMenuPath(trimmed, '>');
            if (!string.Equals(arrowNormalized, slashNormalized, StringComparison.Ordinal))
                yield return arrowNormalized;
        }

        private static string NormalizeMenuPath(string itemName, char separator)
        {
            if (string.IsNullOrWhiteSpace(itemName))
                return itemName;

            char[] separators = separator == '>'
                ? new[] { '>' }
                : new[] { '/', '\\' };
            return string.Join("/", itemName.Split(separators, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()));
        }

        public static string GetText(VisualElement element)
        {
            // Do not invoke an arbitrary reflected value getter or user ToString override.
            if (element is TextElement text) return text.text;
            if (element is HelpBox help) return help.text;
            return string.Empty;
        }

        public static string GetValueText(VisualElement element)
        {
            return AdvancedActionHelpers.TryReadValueAsString(element, out string value) ? value : GetText(element);
        }
    }
}
