using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>One strict, side-effect-free grammar shared by validation and execution.</summary>
    internal sealed class EditorStepArguments
    {
        internal EditorAutomationTarget target;
        internal string menuPath, text, mode, strategy, condition, expectedText;
        internal bool expectedBoolean = true;
        internal KeyCode keyCode;
        internal string[] modifiers = Array.Empty<string>();
        internal float scrollDeltaX, scrollDeltaY;

        internal static EditorStepArguments Parse(string json, string kind)
        {
            FlowStepJsonCodec.ValidateArtifactJson(json);
            XElement root = FlowStepJsonCodec.ParseObject(json);
            var fields = new HashSet<string>(StringComparer.Ordinal);
            if (kind == "menu") fields.Add("menuPath");
            else
            {
                fields.UnionWith(new[] { "windowType", "windowTitle", "windowHandle", "elementName" });
                if (kind == "keypress")
                {
                    fields.UnionWith(new[] { "keyCode", "modifiers" });
                }
                else if (kind == "scroll") fields.UnionWith(new[] { "scrollDeltaX", "scrollDeltaY", "modifiers" });
                else if (kind == "input") fields.UnionWith(new[] { "text", "mode", "strategy" });
                else if (kind == "wait" || kind == "assert") fields.UnionWith(new[] { "condition", "expected" });
                else if (kind != "click") throw new ArgumentException("Unknown Editor Step kind.");
            }
            foreach (var property in root.Elements())
            {
                string name = (string)property.Attribute("item") ?? property.Name.LocalName;
                if (!fields.Contains(name)) throw new FormatException("Unknown argument: " + name + ".");
            }
            var result = new EditorStepArguments();
            if (kind == "menu")
            {
                result.menuPath = String(root, "menuPath", required: true);
                return result;
            }
            result.target = new EditorAutomationTarget
            {
                windowType = String(root, "windowType", required: true),
                windowTitle = String(root, "windowTitle"),
                windowHandle = String(root, "windowHandle"),
                elementName = String(root, "elementName", required: kind == "click" || kind == "input" || kind == "scroll"),
            };
            if (root.Element("windowHandle") != null && string.IsNullOrWhiteSpace(result.target.windowHandle))
                throw new FormatException("windowHandle must be nonempty when supplied.");
            if (kind == "keypress")
            {
                if (root.Element("elementName") != null && string.IsNullOrWhiteSpace(result.target.elementName))
                    throw new FormatException("elementName must identify a receiver when supplied.");
                string key = String(root, "keyCode", required: true);
                if (!Enum.GetNames(typeof(KeyCode)).Contains(key, StringComparer.OrdinalIgnoreCase)
                    || !Enum.TryParse(key, true, out result.keyCode) || result.keyCode == KeyCode.None)
                    throw new FormatException("keyCode must be a named, non-None Unity KeyCode.");
            }
            if (kind == "scroll")
            {
                double x = FlowCapabilityJson.Number(root, "scrollDeltaX");
                double y = FlowCapabilityJson.Number(root, "scrollDeltaY");
                if (Math.Abs(x) > float.MaxValue || Math.Abs(y) > float.MaxValue)
                    throw new FormatException("Scroll deltas must be finite float values.");
                result.scrollDeltaX = (float)x; result.scrollDeltaY = (float)y;
                if (result.scrollDeltaX == 0 && result.scrollDeltaY == 0)
                    throw new FormatException("At least one scroll delta must be nonzero.");
            }
            if (root.Element("modifiers") is XElement modifiers)
            {
                FlowStepJsonCodec.RequireType(modifiers, "array");
                result.modifiers = modifiers.Elements().Select(node =>
                {
                    FlowStepJsonCodec.RequireType(node, "string");
                    string value = node.Value.ToLowerInvariant();
                    if (!new[] { "shift", "control", "ctrl", "alt", "command", "cmd" }.Contains(value))
                        throw new FormatException("Unsupported keyboard modifier: " + node.Value);
                    return value;
                }).ToArray();
            }
            if (kind == "input")
            {
                result.text = String(root, "text", required: true, allowEmpty: true);
                result.strategy = FlowTextStrategy.Parse(root);
                result.mode = String(root, "mode", fallback: "replace");
                if (result.mode != "replace" && result.mode != "append")
                    throw new FormatException("mode must be replace or append.");
            }
            if (kind == "wait" || kind == "assert")
            {
                result.condition = String(root, "condition", fallback: "exists");
                if (result.condition != "windowExists" && result.condition != "exists" && result.condition != "enabled"
                    && result.condition != "visible" && result.condition != "interactable"
                    && result.condition != "text" && result.condition != "value")
                    throw new FormatException("Unknown Editor condition.");
                if (result.condition != "windowExists" && string.IsNullOrWhiteSpace(result.target.elementName))
                    throw new FormatException("elementName is required for element conditions.");
                if (result.condition == "text" || result.condition == "value")
                    result.expectedText = String(root, "expected", required: true, allowEmpty: true);
                else if (root.Element("expected") != null)
                {
                    FlowStepJsonCodec.RequireType(root.Element("expected"), "boolean");
                    result.expectedBoolean = root.Element("expected").Value == "true";
                }
            }
            return result;
        }

        private static string String(XElement root, string name, bool required = false, bool allowEmpty = false, string fallback = "")
        {
            XElement value = root.Element(name);
            if (value == null)
            {
                if (required) throw new FormatException(name + " is required.");
                return fallback;
            }
            FlowStepJsonCodec.RequireType(value, "string");
            if (required && !allowEmpty && string.IsNullOrWhiteSpace(value.Value))
                throw new FormatException(name + " must be nonempty.");
            return value.Value;
        }
    }
}
