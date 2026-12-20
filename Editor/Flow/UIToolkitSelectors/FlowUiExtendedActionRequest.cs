using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Pure legacy grammar. Native objects and callbacks are never inspected here.</summary>
    public sealed class FlowUiExtendedActionRequest
    {
        private readonly Dictionary<string, string> _fields;
        public string Action { get; }
        public FlowUiSelector Selector { get; }
        public FlowUiDragAddress FromAddress { get; }
        public FlowUiDragAddress ToAddress { get; }
        public static string[] Fields(string action) => action switch {
            "click" or "double_click" => new[] { "selector", "button", "modifiers", "driver", "timeout" },
            "execute_command" or "validate_command" => new[] { "selector", "command", "driver", "timeout" },
            "press_key" => new[] { "selector", "key", "driver", "timeout" },
            "type_text" => new[] { "selector", "value", "driver", "mode", "timeout" },
            "press_key_combination" => new[] { "selector", "keys", "driver", "timeout" },
            "hover" => new[] { "selector", "modifiers", "driver", "duration", "timeout" },
            "scroll" => new[] { "selector", "delta", "x", "y", "delta_x", "delta_y", "mode", "driver", "timeout" },
            "drag" => new[] { "from", "to", "button", "modifiers", "duration", "frames", "driver", "timeout" },
            "drag_scroller" => new[] { "selector", "ratio", "value", "direction", "duration", "frames", "button", "modifiers", "driver", "timeout" },
            "select_list_item" => new[] { "selector", "index", "indices", "timeout" },
            "drag_reorder" => new[] { "selector", "from_index", "to_index", "timeout" },
            "select_tree_item" => new[] { "selector", "id", "index", "label", "timeout" },
            "select_tab" or "close_tab" => new[] { "selector", "index", "label", "timeout" },
            "navigate_breadcrumb" => new[] { "selector", "index", "label", "driver", "timeout" },
            "sort_column" => new[] { "selector", "column", "index", "column_index", "direction", "mode", "timeout" },
            "click_popup_item" => new[] { "selector", "value", "index", "timeout" },
            _ => throw new ArgumentException("FLOW_UI_EXTENDED_ACTION_UNKNOWN")
        };
        public FlowUiExtendedActionRequest(string action, IDictionary<string, string> fields)
        {
            Action = action; var allowed = Fields(action);
            _fields = new Dictionary<string, string>(fields ?? throw new ArgumentNullException(nameof(fields)), StringComparer.Ordinal);
            if (_fields.Keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal))) throw new FormatException("FLOW_UI_EXTENDED_UNKNOWN_ARGUMENT");
            if (action == "drag")
            {
                FromAddress = new FlowUiDragAddress(Required("from")); ToAddress = new FlowUiDragAddress(Required("to"));
                Selector = FromAddress.Selector; PositiveFrames();
            }
            else Selector = (action == "execute_command" || action == "validate_command") && !Has("selector") ? null : new FlowUiSelector(Required("selector"));
            if (action == "execute_command" || action == "validate_command") Required("command");
            if (action == "drag_scroller") {
                if (Has("value") && (Has("ratio") || Has("direction"))) throw new FormatException("FLOW_UI_SCROLLER_VALUE_RATIO_DIRECTION_CONFLICT");
                if (Has("value")) Number("value"); else ScrollerRatio(); PositiveFrames();
            }
            if (action == "type_text") {
                Required("value", true);
                if (Get("mode", "selection") != "selection") throw new FormatException("FLOW_UI_TEXT_EXPLICIT_CURRENT_SELECTION_REQUIRED");
            }
            if (action == "press_key_combination") Keys();
            if (action == "press_key") Key();
            if (action == "select_list_item") Indices();
            if (action == "drag_reorder") { Integer("from_index"); Integer("to_index"); }
            if (action == "select_tree_item" && new[] { "id", "index", "label" }.Count(Has) != 1) throw new FormatException("FLOW_UI_TREE_ONE_ADDRESS_REQUIRED");
            if ((action == "select_tab" || action == "close_tab" || action == "navigate_breadcrumb" || action == "click_popup_item")
                && Has("index") == Has(action == "click_popup_item" ? "value" : "label")) throw new FormatException("FLOW_UI_EXACTLY_ONE_INDEX_OR_LABEL_REQUIRED");
            if (Has("index")) Integer("index");
            if (Has("id")) Integer("id", int.MinValue);
            if (Has("column_index")) Integer("column_index");
            if (action == "sort_column") {
                if (new[] { "column", "index", "column_index" }.Count(Has) != 1) throw new FormatException("FLOW_UI_COLUMN_ONE_ADDRESS_REQUIRED");
                if (!new[] { "ascending", "asc", "descending", "desc" }.Contains(Get("direction", "ascending"))) throw new FormatException("FLOW_UI_SORT_DIRECTION_INVALID");
                if (!new[] { "default", "none", "custom" }.Contains(Get("mode", "default"))) throw new FormatException("FLOW_UI_SORT_MODE_INVALID");
            }
            if (action == "scroll") {
                if (!new[] { "wheel", "offset" }.Contains(Get("mode", "wheel"))) throw new FormatException("FLOW_UI_SCROLL_MODE_INVALID");
                if (Has("x") && Has("delta_x") || Has("y") && Has("delta_y")) throw new FormatException("FLOW_UI_SCROLL_COORDINATE_ALIAS_CONFLICT");
                ScrollDelta();
            }
            bool input = action == "execute_command" || action == "validate_command" || action == "click" || action == "double_click" || action == "press_key" || action == "type_text" || action == "press_key_combination" || action == "hover"
                || action == "drag" || action == "drag_scroller" || action == "navigate_breadcrumb"
                || action == "scroll" && Get("mode", "wheel") == "wheel";
            if ((input || Has("driver")) && Get("driver") != "uitoolkit-synthetic" && FlowOfficialUiToolkit.DriverSdk(Get("driver")) == null && Get("driver") != "input-system")
                throw new NotSupportedException("FLOW_UI_EXPLICIT_INPUT_DRIVER_REQUIRED");
            DurationMs();
            Modifiers(); Button();
        }
        public IReadOnlyList<VisualElement> FindStart(FlowUiRootBinding root)
        {
            if (Action == "drag") return FromAddress.Find(root);
            if (Selector != null) return Selector.Find(root);
            // Preserve the explicit command action's original panel focus/root semantics.
            root.RequireCurrent(root.Root);
            var target = root.Root.panel.focusController?.focusedElement as VisualElement ?? root.Root;
            root.RequireTarget(target); return new[] { target };
        }
        public bool Has(string key) => _fields.ContainsKey(key);
        public string Get(string key, string fallback = null) => _fields.TryGetValue(key, out var value) ? value : fallback;
        public string Required(string key, bool allowEmpty = false)
        {
            string value = Get(key);
            if (value == null || !allowEmpty && string.IsNullOrWhiteSpace(value)) throw new FormatException("FLOW_UI_REQUIRED_ARGUMENT:" + key);
            return value;
        }
        public int Integer(string key, int min = 0)
        {
            if (!int.TryParse(Required(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < min)
                throw new FormatException("FLOW_UI_INTEGER_ARGUMENT:" + key);
            return value;
        }
        public float Number(string key, float min = float.MinValue, float max = float.MaxValue, float? fallback = null)
        {
            if (!Has(key) && fallback.HasValue) return fallback.Value;
            if (!float.TryParse(Required(key), NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                || float.IsNaN(value) || float.IsInfinity(value) || value < min || value > max) throw new FormatException("FLOW_UI_NUMBER_ARGUMENT:" + key);
            return value;
        }
        public int[] Indices()
        {
            if (Has("index") == Has("indices")) throw new FormatException("FLOW_UI_ONE_SELECTION_ADDRESS_REQUIRED");
            var pieces = Required(Has("index") ? "index" : "indices").Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var result = pieces.Select(s => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : -1).ToArray();
            if (result.Length == 0 || result.Any(n => n < 0) || result.Distinct().Count() != result.Length) throw new FormatException("FLOW_UI_SELECTION_INDICES_INVALID");
            return result;
        }
        public int PositiveFrames()
        {
            int frames = Has("frames") ? Integer("frames", 1) : Math.Max(1, (int)(DurationMs() / 16));
            if (frames > 256) throw new FormatException("FLOW_UI_DRAG_FRAME_LIMIT");
            return frames;
        }
        public float ScrollerRatio()
        {
            if (Has("ratio")) return Number("ratio", 0, 1); // Legacy precedence is explicit.
            return Get("direction", "center").Trim().ToLowerInvariant() switch {
                "up" or "left" or "decrease" or "previous" => 0,
                "down" or "right" or "increase" or "next" => 1,
                "center" when !Has("direction") => 0.5f,
                _ => throw new FormatException("FLOW_UI_SCROLLER_DIRECTION_INVALID")
            };
        }
        public Vector2 ScrollDelta()
        {
            if (!Has("delta")) return new Vector2(Number("x", fallback: Number("delta_x", fallback: 0)), Number("y", fallback: Number("delta_y", fallback: 0)));
            if (new[] { "x", "y", "delta_x", "delta_y" }.Any(Has)) throw new FormatException("FLOW_UI_SCROLL_DELTA_ALIAS_CONFLICT");
            var pieces = Required("delta").Split(',');
            if (pieces.Length != 2 || !float.TryParse(pieces[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
                || !float.TryParse(pieces[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
                || float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y)) throw new FormatException("FLOW_UI_SCROLL_DELTA_INVALID");
            return new Vector2(x, y);
        }
        public double DurationMs()
        {
            string text = Get("duration", Action == "drag" || Action == "drag_scroller" ? "100ms" : "0ms").Trim();
            double factor = text.EndsWith("ms", StringComparison.Ordinal) ? 1 : text.EndsWith("s", StringComparison.Ordinal) ? 1000 : 1;
            string number = text.EndsWith("ms", StringComparison.Ordinal) ? text.Substring(0, text.Length - 2)
                : text.EndsWith("s", StringComparison.Ordinal) ? text.Substring(0, text.Length - 1) : text;
            if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                || double.IsNaN(value) || double.IsInfinity(value) || value < 0 || value * factor > 600000)
                throw new FormatException("FLOW_UI_DURATION_INVALID");
            return value * factor;
        }
        public int Button() => Get("button", "left").Trim().ToLowerInvariant() switch {
            "left" or "leftmouse" or "0" => 0, "right" or "rightmouse" or "1" => 1,
            "middle" or "middlemouse" or "2" => 2, _ => throw new FormatException("FLOW_UI_BUTTON_INVALID") };
        public EventModifiers Modifiers()
        {
            var modifiers = EventModifiers.None;
            foreach (var part in Get("modifiers", "").Split(new[] { ',', '+', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                modifiers |= part.ToLowerInvariant() switch { "none" => EventModifiers.None, "ctrl" or "control" => EventModifiers.Control,
                    "shift" => EventModifiers.Shift, "alt" => EventModifiers.Alt, "cmd" or "command" or "meta" => EventModifiers.Command,
                    _ => throw new FormatException("FLOW_UI_MODIFIER_INVALID") };
            return modifiers;
        }
        public KeyCode Key()
        {
            if (!Enum.TryParse(Required("key"), true, out KeyCode key) || !Enum.IsDefined(typeof(KeyCode), key) || key == KeyCode.None)
                throw new FormatException("FLOW_UI_KEY_INVALID");
            return key;
        }
        public (KeyCode Key, EventModifiers Modifiers) Keys()
        {
            var parts = Required("keys").Split('+'); var keys = new List<KeyCode>(); var modifiers = EventModifiers.None;
            foreach (var part in parts.Select(s => s.Trim()))
            {
                if (part.Equals("ctrl", StringComparison.OrdinalIgnoreCase) || part.Equals("control", StringComparison.OrdinalIgnoreCase)) modifiers |= EventModifiers.Control;
                else if (part.Equals("shift", StringComparison.OrdinalIgnoreCase)) modifiers |= EventModifiers.Shift;
                else if (part.Equals("alt", StringComparison.OrdinalIgnoreCase)) modifiers |= EventModifiers.Alt;
                else if (part.Equals("cmd", StringComparison.OrdinalIgnoreCase) || part.Equals("command", StringComparison.OrdinalIgnoreCase)) modifiers |= EventModifiers.Command;
                else if (Enum.TryParse(part, true, out KeyCode key) && Enum.IsDefined(typeof(KeyCode), key) && key != KeyCode.None) keys.Add(key);
                else throw new FormatException("FLOW_UI_KEY_INVALID");
            }
            if (keys.Count != 1 || modifiers == EventModifiers.None) throw new FormatException("FLOW_UI_CHORD_ONE_MAIN_KEY_AND_MODIFIER_REQUIRED");
            return (keys[0], modifiers);
        }
    }
}
