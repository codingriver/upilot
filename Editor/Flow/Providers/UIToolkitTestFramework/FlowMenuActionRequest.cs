using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Pure menu grammar; no fixture setup, menu callback, selector execution or status refresh.</summary>
    public sealed class FlowMenuActionRequest
    {
        public readonly string Action, Kind, Mode, Item;
        public readonly FlowUiSelector Selector;
        public readonly EventModifiers Modifiers;
        public bool Opens => Action == "open_context_menu" || Action == "open_popup_menu" || Action == "menu_item" && Selector != null;
        public bool OpenOnly => Action == "open_context_menu" || Action == "open_popup_menu";
        public bool Selects => !OpenOnly && Mode == "select";
        public bool ExpectsDisabled => Mode == "assert_disabled";
        public static bool IsAction(string action) => action == "open_context_menu" || action == "select_context_menu_item"
            || action == "open_popup_menu" || action == "select_popup_menu_item" || action == "assert_menu_item"
            || action == "assert_menu_item_disabled" || action == "menu_item";
        public static FlowMenuActionRequest Parse(string action, string json)
        {
            if (!IsAction(action)) throw new FormatException("FLOW_UI_MENU_ACTION_UNSUPPORTED");
            var envelope = FlowJsonCodec.ParseObject(json); Fields(envelope, "contract", "actionKey", "displayName", "parameters");
            if (Text(envelope, "contract") != "upilot.flow.ui-action/1" || Text(envelope, "actionKey") != "flow.ui.action/" + action)
                throw new FormatException("FLOW_UI_MENU_ACTION_CONTRACT_INVALID");
            Text(envelope, "displayName"); var fields = Field(envelope, "parameters");
            Fields(fields, "selector", "item", "value", "kind", "mode", "menu", "modifiers", "driver", "timeout");
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in fields.Elements())
            {
                if ((string)field.Attribute("type") != "string") throw new FormatException("FLOW_UI_MENU_STRING_ARGUMENT_REQUIRED");
                values.Add(FlowJsonSchema.Name(field), field.Value);
            }
            return new FlowMenuActionRequest(action, values);
        }
        private static XElement Field(XElement root, string name) => FlowJsonSchema.Property(root, name);
        private static string Text(XElement root, string name)
        {
            var field = Field(root, name);
            if ((string)field?.Attribute("type") != "string") throw new FormatException("FLOW_UI_MENU_STRING_FIELD_REQUIRED:" + name);
            return field.Value;
        }
        private static void Fields(XElement root, params string[] allowed)
        {
            if ((string)root?.Attribute("type") != "object" || root.Elements().Any(e => !allowed.Contains(FlowJsonSchema.Name(e), StringComparer.Ordinal)))
                throw new FormatException("FLOW_UI_MENU_UNKNOWN_ARGUMENT");
        }
        private FlowMenuActionRequest(string action, Dictionary<string, string> values)
        {
            Action = action;
            string Get(string name, string fallback = "") => values.TryGetValue(name, out var value) ? value : fallback;
            if (values.ContainsKey("selector"))
            { if (string.IsNullOrWhiteSpace(Get("selector"))) throw new FormatException("FLOW_UI_MENU_SELECTOR_EMPTY"); Selector = new FlowUiSelector(Get("selector")); }
            if ((action == "open_context_menu" || action == "open_popup_menu") && Selector == null)
                throw new FormatException("FLOW_UI_MENU_OPENER_SELECTOR_REQUIRED");
            string forcedKind = action == "open_context_menu" || action == "select_context_menu_item" ? "context"
                : action == "open_popup_menu" || action == "select_popup_menu_item" ? "popup" : "";
            Kind = Get("kind", forcedKind == "" ? "auto" : forcedKind).Trim().ToLowerInvariant();
            if (Kind != "context" && Kind != "popup" && Kind != "auto" || forcedKind != "" && Kind != forcedKind)
                throw new FormatException("FLOW_UI_MENU_KIND_INVALID_OR_CONFLICTING");
            string CanonicalMode(string mode) => mode.Trim().ToLowerInvariant() switch {
                "select" or "click" => "select", "assert" or "assert_enabled" or "enabled" => "assert_enabled",
                "assert_disabled" or "disabled" => "assert_disabled", _ => throw new FormatException("FLOW_UI_MENU_MODE_INVALID") };
            string defaultMode = action == "assert_menu_item_disabled" ? "assert_disabled" : action == "assert_menu_item" ? "assert_enabled" : "select";
            Mode = CanonicalMode(Get("mode", Get("menu", defaultMode)));
            if (values.ContainsKey("mode") && values.ContainsKey("menu") && CanonicalMode(Get("mode")) != CanonicalMode(Get("menu")))
                throw new FormatException("FLOW_UI_MENU_MODE_ALIAS_CONFLICT");
            if (action != "menu_item" && Mode != defaultMode) throw new FormatException("FLOW_UI_MENU_ACTION_MODE_CONFLICT");
            Item = Get("item", Get("value"));
            if (!OpenOnly && string.IsNullOrWhiteSpace(Item)) throw new FormatException("FLOW_UI_MENU_ITEM_REQUIRED");
            if (values.ContainsKey("item") && values.ContainsKey("value") && Get("item") != Get("value"))
                throw new FormatException("FLOW_UI_MENU_ITEM_ALIAS_CONFLICT");
            if (OpenOnly && (values.ContainsKey("item") || values.ContainsKey("value"))) throw new FormatException("FLOW_UI_MENU_OPEN_ONLY_HAS_NO_SELECTION");
            if (Get("driver", FlowOfficialUiToolkit.EditorDriver) != FlowOfficialUiToolkit.EditorDriver)
                throw new NotSupportedException("FLOW_UI_MENU_OFFICIAL_DRIVER_REQUIRED");
            foreach (string part in Get("modifiers").Split(new[] { '+', ',', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                Modifiers |= part.Trim().ToLowerInvariant() switch { "none" => EventModifiers.None,
                    "ctrl" or "control" => EventModifiers.Control, "shift" => EventModifiers.Shift, "alt" => EventModifiers.Alt,
                    "cmd" or "command" or "meta" => EventModifiers.Command, _ => throw new FormatException("FLOW_UI_MENU_MODIFIER_INVALID") };
            if (!Opens && values.ContainsKey("modifiers")) throw new FormatException("FLOW_UI_MENU_READ_SELECTION_HAS_NO_POINTER_MODIFIERS");
        }
        public string[] NameCandidates()
        {
            string normalized(char[] separators) => string.Join("/", Item.Trim().Split(separators, StringSplitOptions.RemoveEmptyEntries).Select(v => v.Trim()));
            return new[] { Item.Trim(), normalized(new[] { '/', '\\' }), normalized(new[] { '>' }) }.Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        }
    }
}
