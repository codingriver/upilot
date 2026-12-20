using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Exact built-in typed value binding. No reflection, user conversion, template rendering or private timer.</summary>
    public sealed class FlowUiValueBinding
    {
        private readonly VisualElement _target;
        private readonly Type _type;
        private readonly Func<object> _read;
        private readonly Action<object> _write;
        private readonly Func<bool> _sameRange;
        private readonly object _before, _expected;
        public bool Dispatched { get; private set; }
        private FlowUiValueBinding(VisualElement target, Func<object> read, Action<object> write, object expected, Func<bool> sameRange = null)
        {
            _target = target; _type = target.GetType(); _read = read; _write = write; _sameRange = sameRange;
            _before = read(); _expected = expected;
        }
        private static string Field(IReadOnlyDictionary<string, string> parameters, string name, bool required = true)
        {
            if (parameters.TryGetValue(name, out string value) && value != null) return value;
            if (required) throw new FormatException("FLOW_UI_VALUE_FIELD_REQUIRED:" + name);
            return null;
        }
        private static int Int(string value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed : throw new FormatException("FLOW_UI_INT_LITERAL_INVALID");
        private static long Long(string value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed)
            ? parsed : throw new FormatException("FLOW_UI_LONG_LITERAL_INVALID");
        private static float Float(string value) => float.TryParse(value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out float parsed)
            && !float.IsNaN(parsed) && !float.IsInfinity(parsed) ? parsed : throw new FormatException("FLOW_UI_FINITE_FLOAT_LITERAL_REQUIRED");
        private static double Double(string value) => double.TryParse(value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double parsed)
            && !double.IsNaN(parsed) && !double.IsInfinity(parsed) ? parsed : throw new FormatException("FLOW_UI_FINITE_DOUBLE_LITERAL_REQUIRED");
        private static bool Bool(string value) => bool.TryParse(value, out bool parsed) ? parsed : throw new FormatException("FLOW_UI_BOOL_LITERAL_INVALID");
        private static Vector2 Pair(string value)
        {
            var parts = value?.Split(',');
            if (parts == null || parts.Length != 2) throw new FormatException("FLOW_UI_FLOAT_PAIR_REQUIRED");
            return new Vector2(Float(parts[0].Trim()), Float(parts[1].Trim()));
        }
        public static FlowUiValueBinding Freeze(VisualElement target, string action, IReadOnlyDictionary<string, string> parameters)
        {
            if (target == null || parameters == null) throw new ArgumentNullException(target == null ? nameof(target) : nameof(parameters));
            var type = target.GetType();
            bool assertion = action == "assert_value", toggle = action == "toggle_foldout", sliderOnly = action == "set_slider";
            if (!assertion && !toggle && !sliderOnly && action != "set_value" && action != "type_text_fast")
                throw new NotSupportedException("FLOW_UI_VALUE_ACTION_UNSUPPORTED");
            if (toggle && type != typeof(Foldout)) throw new NotSupportedException("FLOW_UI_FOLDOUT_EXACT_TYPE_REQUIRED");
            if (sliderOnly && type != typeof(Slider) && type != typeof(SliderInt) && type != typeof(MinMaxSlider))
                throw new NotSupportedException("FLOW_UI_SLIDER_EXACT_TYPE_REQUIRED");
            string literal = toggle ? Field(parameters, "expand", false) : Field(parameters, assertion ? "expected" : "value", !sliderOnly);
            FlowUiValueBinding Bind(Func<object> read, Action<object> write, object expected, Func<bool> sameRange = null)
                => new(target, read, assertion ? null : write, expected, sameRange);
            if (assertion && (type == typeof(Label) || type == typeof(Button) || type == typeof(TextElement)))
                return Bind(() => ((TextElement)target).text, null, literal);
            if (type == typeof(TextField))
            {
                var field = (TextField)target;
                return Bind(() => field.value, value => field.value = (string)value, literal);
            }
            if (type == typeof(IntegerField))
            {
                var field = (IntegerField)target;
                return Bind(() => field.value, value => field.value = (int)value, Int(literal));
            }
            if (type == typeof(LongField))
            {
                var field = (LongField)target;
                return Bind(() => field.value, value => field.value = (long)value, Long(literal));
            }
            if (type == typeof(FloatField))
            {
                var field = (FloatField)target;
                return Bind(() => field.value, value => field.value = (float)value, Float(literal));
            }
            if (type == typeof(DoubleField))
            {
                var field = (DoubleField)target;
                return Bind(() => field.value, value => field.value = (double)value, Double(literal));
            }
            if (type == typeof(Toggle))
            {
                var field = (Toggle)target;
                return Bind(() => field.value, value => field.value = (bool)value, Bool(literal));
            }
            if (type == typeof(Foldout))
            {
                var field = (Foldout)target;
                bool expected = toggle && string.IsNullOrWhiteSpace(literal) ? !field.value : Bool(literal);
                return Bind(() => field.value, value => field.value = (bool)value, expected);
            }
            if (type == typeof(Slider))
            {
                var field = (Slider)target; float low = field.lowValue, high = field.highValue, expected = Float(literal);
                RequireFiniteRange(low, high); if (!assertion) expected = Mathf.Clamp(expected, low, high);
                return Bind(() => field.value, value => field.value = (float)value, expected,
                    () => field.lowValue.Equals(low) && field.highValue.Equals(high));
            }
            if (type == typeof(SliderInt))
            {
                var field = (SliderInt)target; int low = field.lowValue, high = field.highValue, expected = Int(literal);
                if (low > high) throw new NotSupportedException("FLOW_UI_SLIDER_RANGE_INVALID");
                if (!assertion) expected = Mathf.Clamp(expected, low, high);
                return Bind(() => field.value, value => field.value = (int)value, expected,
                    () => field.lowValue == low && field.highValue == high);
            }
            if (type == typeof(MinMaxSlider))
            {
                var field = (MinMaxSlider)target; float low = field.lowLimit, high = field.highLimit;
                RequireFiniteRange(low, high);
                Vector2 expected = sliderOnly && string.IsNullOrWhiteSpace(literal)
                    ? new Vector2(Float(Field(parameters, "min_value")), Float(Field(parameters, "max_value"))) : Pair(literal);
                if (!assertion)
                {
                    expected.x = Mathf.Clamp(expected.x, low, high); expected.y = Mathf.Clamp(expected.y, low, high);
                    if (expected.y < expected.x) expected.y = expected.x;
                }
                return Bind(() => field.value, value => field.value = (Vector2)value, expected,
                    () => field.lowLimit.Equals(low) && field.highLimit.Equals(high));
            }
            throw new NotSupportedException("FLOW_UI_TYPED_VALUE_TARGET_UNSUPPORTED:" + type.FullName);
        }
        private static void RequireFiniteRange(float low, float high)
        {
            if (float.IsNaN(low) || float.IsInfinity(low) || float.IsNaN(high) || float.IsInfinity(high) || low > high)
                throw new NotSupportedException("FLOW_UI_SLIDER_RANGE_INVALID");
        }
        private void RequireOriginal()
        {
            if (_target == null || _target.GetType() != _type || _sameRange != null && !_sameRange())
                throw new InvalidOperationException("FLOW_UI_TYPED_VALUE_BINDING_CHANGED");
        }
        public void ApplyOnce(Action checkOriginalOwner)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            if (_write == null) throw new InvalidOperationException("FLOW_UI_VALUE_ASSERTION_HAS_NO_SETTER");
            checkOriginalOwner(); RequireOriginal();
            if (Dispatched) throw new InvalidOperationException("FLOW_UI_TYPED_VALUE_REPLAY_FORBIDDEN");
            if (!Equals(_read(), _before)) throw new InvalidOperationException("FLOW_UI_TYPED_VALUE_BASELINE_CHANGED");
            FlowUiDispatcherGuard.RequireOpen(_target);
            Dispatched = true; // Set before the builtin setter can dispatch user ChangeEvent callbacks.
            _write(_expected);
            checkOriginalOwner(); RequireOriginal(); FlowUiDispatcherGuard.RequireOpen(_target);
        }
        public bool MatchesExpected()
        {
            RequireOriginal(); var actual = _read();
            if (actual is float f && _expected is float ef) return Mathf.Approximately(f, ef);
            if (actual is double d && _expected is double ed) return Math.Abs(d - ed) <= .000001d;
            if (actual is Vector2 pair && _expected is Vector2 ep) return Vector2.Distance(pair, ep) <= .0001f;
            return Equals(actual, _expected);
        }
    }
}
