using System;
using System.Globalization;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Explicit audited builtin getters and typed equality. Never resolves a property by reflection or formats an object.</summary>
    public sealed class FlowUiPropertyAssertion
    {
        private readonly string _property, _text;
        private readonly bool _boolean;
        private readonly int _integer;
        public FlowUiPropertyAssertion(string property, string expected)
        {
            if (expected == null) throw new ArgumentNullException(nameof(expected));
            _property = property; _text = expected;
            switch (property)
            {
                case "name": case "tooltip": case "text": return;
                case "enabledSelf": case "enabledInHierarchy": case "focusable": case "visible":
                    if (!bool.TryParse(expected, out _boolean)) throw new FormatException("FLOW_UI_PROPERTY_BOOLEAN_EXPECTED");
                    return;
                case "tabIndex": case "childCount":
                    if (!int.TryParse(expected, NumberStyles.Integer, CultureInfo.InvariantCulture, out _integer))
                        throw new FormatException("FLOW_UI_PROPERTY_INTEGER_EXPECTED");
                    return;
                default: throw new NotSupportedException("FLOW_UI_PROPERTY_UNSUPPORTED");
            }
        }
        public void RequireTargetType(VisualElement target)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            var type = target.GetType();
            if (type != typeof(VisualElement) && type != typeof(Label) && type != typeof(Button)
                && type != typeof(TextElement) && type != typeof(TextField))
                throw new NotSupportedException("FLOW_UI_PROPERTY_TARGET_UNSUPPORTED");
            if (_property == "text" && type == typeof(VisualElement))
                throw new NotSupportedException("FLOW_UI_PROPERTY_TEXT_TARGET_UNSUPPORTED");
        }
        public bool Matches(VisualElement target)
        {
            RequireTargetType(target); // Exact type is checked before any potentially virtual builtin getter.
            switch (_property)
            {
                case "name": return string.Equals(target.name, _text, StringComparison.Ordinal);
                case "tooltip": return string.Equals(target.tooltip, _text, StringComparison.Ordinal);
                case "text": return string.Equals(FlowUiSelector.ReadText(target), _text, StringComparison.Ordinal);
                case "enabledSelf": return target.enabledSelf == _boolean;
                case "enabledInHierarchy": return target.enabledInHierarchy == _boolean;
                case "focusable": return target.focusable == _boolean;
                case "visible": return target.visible == _boolean;
                case "tabIndex": return target.tabIndex == _integer;
                case "childCount": return target.childCount == _integer;
                default: throw new NotSupportedException("FLOW_UI_PROPERTY_UNSUPPORTED");
            }
        }
    }
}
