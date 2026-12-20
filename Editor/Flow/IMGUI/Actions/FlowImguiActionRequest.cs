using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Pure legacy-envelope parsing. No native resource is touched by validation.</summary>
    public sealed class FlowImguiActionRequest
    {
        public readonly string Action, SelectorType, SelectorText, Text, Expected, FieldName, BagKey, OptionText;
        public readonly int SelectorIndex, OptionIndex, Delta;
        public readonly bool Replace;
        public readonly KeyCode[] Keys;
        public readonly EventModifiers Modifiers;
        private FlowImguiActionRequest(string action, Dictionary<string, string> p)
        {
            Action = action; string Value(string name, string fallback = "") => p.TryGetValue(name, out var value) ? value : fallback;
            string Required(string name) => p.TryGetValue(name, out var value) ? value : throw new FormatException("FLOW_IMGUI_PARAMETER_REQUIRED:" + name);
            if (Value("driver", "imgui-native") != "imgui-native") throw new FormatException("FLOW_IMGUI_NATIVE_DRIVER_REQUIRED");
            string selector = Required("selector");
            if (selector.Length > 4096) throw new FormatException("FLOW_IMGUI_SELECTOR_TOO_LARGE");
            // Old name/group/focused matching guessed provenance. Do not turn these filters into a wildcard.
            var match = Regex.Match(selector, "^\\s*gui\\s*\\(\\s*(?<type>[A-Za-z]+)(?<filters>.*)\\)\\s*$", RegexOptions.CultureInvariant);
            if (!match.Success) throw new FormatException("FLOW_IMGUI_SELECTOR_INVALID");
            SelectorType = match.Groups["type"].Value.ToLowerInvariant();
            if (!new[] { "button", "label", "toggle", "textfield", "textarea", "dropdown", "slider", "focused" }.Contains(SelectorType, StringComparer.Ordinal))
                throw new NotSupportedException("FLOW_IMGUI_SELECTOR_TYPE_NOT_AUDITED");
            SelectorIndex = -1; var seen = new HashSet<string>(StringComparer.Ordinal);
            string filters = match.Groups["filters"].Value.TrimEnd(); int cursor = 0;
            while (cursor < filters.Length)
            {
                var filter = Regex.Match(filters.Substring(cursor), "^\\s*,\\s*(?<key>text|index)\\s*=\\s*(?:\"(?<quoted>[^\"]*)\"|(?<bare>[^,]+))", RegexOptions.CultureInvariant);
                if (!filter.Success) throw new NotSupportedException("FLOW_IMGUI_SELECTOR_FILTER_NOT_AUDITED");
                string key = filter.Groups["key"].Value;
                if (!seen.Add(key)) throw new FormatException("FLOW_IMGUI_SELECTOR_FILTER_DUPLICATE");
                string value = filter.Groups["quoted"].Success ? filter.Groups["quoted"].Value : filter.Groups["bare"].Value.Trim();
                if (key == "text") SelectorText = value;
                else if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out SelectorIndex) || SelectorIndex < 0)
                    throw new FormatException("FLOW_IMGUI_SELECTOR_INDEX_INVALID");
                cursor += filter.Length;
            }
            Text = Value("text"); Expected = Value("expected"); FieldName = Value("field_name"); BagKey = Value("bag_key", "imgui_value");
            if (FieldName.Length > 256) throw new FormatException("FLOW_IMGUI_FIELD_NAME_TOO_LARGE");
            if (action is "imgui_type" or "imgui_assert_text") Text = Required("text");
            if (action == "imgui_assert_value") Expected = Required("expected");
            if (action == "imgui_read_value" && (string.IsNullOrWhiteSpace(BagKey) || BagKey.Length > 128)) throw new FormatException("FLOW_IMGUI_BAG_KEY_INVALID");
            string replace = Value("replace", "false");
            if (replace != "true" && replace != "false") throw new FormatException("FLOW_IMGUI_REPLACE_BOOL_REQUIRED");
            Replace = replace == "true";
            if (Text.Length > 4096) throw new FormatException("FLOW_IMGUI_TEXT_TOO_LARGE");
            Delta = 120;
            if (p.ContainsKey("delta") && (!int.TryParse(Value("delta"), NumberStyles.Integer, CultureInfo.InvariantCulture, out Delta) || Delta < -120000 || Delta > 120000))
                throw new FormatException("FLOW_IMGUI_DELTA_INVALID");
            OptionIndex = -1;
            if (action == "imgui_select_option")
            {
                if (p.ContainsKey("option") && p.ContainsKey("index")) throw new FormatException("FLOW_IMGUI_OPTION_EXCLUSIVE");
                string option = p.ContainsKey("option") ? Value("option") : Required("index");
                if (int.TryParse(option, NumberStyles.None, CultureInfo.InvariantCulture, out int index)) OptionIndex = index;
                else if (p.ContainsKey("index") || string.IsNullOrEmpty(option)) throw new FormatException("FLOW_IMGUI_OPTION_INVALID");
                else OptionText = option;
                if (OptionIndex > 4095) throw new FormatException("FLOW_IMGUI_OPTION_TOO_LARGE");
            }
            var keys = new List<KeyCode>(); EventModifiers modifiers = EventModifiers.None;
            if (action == "imgui_press_key") keys.Add(ParseKey(Required("key")));
            if (action == "imgui_press_key_combination")
            {
                var parts = Required("keys").Split('+');
                if (parts.Length < 2 || parts.Length > 16) throw new FormatException("FLOW_IMGUI_KEY_CHORD_INVALID");
                foreach (string raw in parts)
                {
                    string part = raw.Trim();
                    switch (part.ToLowerInvariant())
                    {
                        case "ctrl": case "control": modifiers |= EventModifiers.Control; break;
                        case "shift": modifiers |= EventModifiers.Shift; break;
                        case "alt": modifiers |= EventModifiers.Alt; break;
                        case "cmd": case "command": modifiers |= EventModifiers.Command; break;
                        default: keys.Add(ParseKey(part)); break;
                    }
                }
                if (keys.Count == 0 || keys.Distinct().Count() != keys.Count) throw new FormatException("FLOW_IMGUI_KEY_CHORD_INVALID");
            }
            Keys = keys.ToArray(); Modifiers = modifiers;
        }
        private static KeyCode ParseKey(string value)
        {
            if (!Enum.TryParse(value, true, out KeyCode key) || !Enum.IsDefined(typeof(KeyCode), key) || key == KeyCode.None)
                throw new FormatException("FLOW_IMGUI_KEY_INVALID");
            return key;
        }
        public static FlowImguiActionRequest Parse(string action, string arguments)
        {
            if (arguments == null || arguments.Length > 262144) throw new FormatException("FLOW_IMGUI_ARGUMENT_SIZE");
            if (!Actions.Contains(action, StringComparer.Ordinal)) throw new FormatException("FLOW_IMGUI_ACTION_UNKNOWN");
            var envelope = FlowJsonCodec.ParseObject(arguments);
            Fields(envelope, "contract", "actionKey", "displayName", "parameters");
            if (String(envelope, "contract", true) != "upilot.flow.ui-action/1" || String(envelope, "actionKey", true) != "flow.ui.action/" + action)
                throw new FormatException("FLOW_IMGUI_ACTION_CONTRACT_MISMATCH");
            String(envelope, "displayName", true);
            var parameters = FlowJsonSchema.Property(envelope, "parameters");
            var allowed = new List<string> { "selector", "timeout", "driver" };
            if (action == "imgui_type") allowed.AddRange(new[] { "text", "replace" });
            if (action == "imgui_assert_text") allowed.Add("text");
            if (action == "imgui_assert_value") allowed.Add("expected");
            if (action == "imgui_read_value") allowed.Add("bag_key");
            if (action == "imgui_scroll") allowed.Add("delta");
            if (action == "imgui_select_option") allowed.AddRange(new[] { "option", "index", "field_name" });
            if (action == "imgui_press_key") allowed.Add("key");
            if (action == "imgui_press_key_combination") allowed.Add("keys");
            Fields(parameters, allowed.ToArray());
            var p = parameters.Elements().ToDictionary(FlowJsonSchema.Name, v => String(parameters, FlowJsonSchema.Name(v), true), StringComparer.Ordinal);
            return new FlowImguiActionRequest(action, p);
        }
        private static void Fields(XElement value, params string[] allowed)
        {
            if ((string)value?.Attribute("type") != "object" || value.Elements().Any(v => !allowed.Contains(FlowJsonSchema.Name(v), StringComparer.Ordinal)))
                throw new FormatException("FLOW_IMGUI_ARGUMENT_FIELDS");
        }
        private static string String(XElement value, string name, bool required)
        {
            var field = FlowJsonSchema.Property(value, name);
            if (field == null && !required) return "";
            if ((string)field?.Attribute("type") != "string") throw new FormatException("FLOW_IMGUI_ARGUMENT_STRING:" + name);
            return field.Value;
        }
        public FlowImguiNativeEntry Find(FlowImguiNativeSnapshot snapshot)
        {
            var found = snapshot.Entries.Where(v => (SelectorType == "focused" ? v.ControlId != 0 && v.ControlId == snapshot.KeyboardControl : v.Type == SelectorType)
                && (SelectorText == null || v.Text == SelectorText)).ToArray();
            if (SelectorIndex >= 0) return SelectorIndex < found.Length ? found[SelectorIndex] : null;
            if (found.Length > 1) throw new InvalidOperationException("FLOW_IMGUI_SELECTOR_AMBIGUOUS");
            return found.SingleOrDefault();
        }
        public static readonly IReadOnlyList<string> Actions = Array.AsReadOnly(new[] { "imgui_click", "imgui_double_click", "imgui_right_click", "imgui_hover", "imgui_type",
            "imgui_focus", "imgui_scroll", "imgui_select_option", "imgui_press_key", "imgui_press_key_combination", "imgui_read_value",
            "imgui_assert_text", "imgui_assert_visible", "imgui_assert_value", "imgui_wait" });
    }
}
