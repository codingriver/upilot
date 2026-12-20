using System;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    public static partial class AdvancedActionHelpers
    {
        public static bool TryReadValueAsString(VisualElement element, out string value)
        {
            value = null;
            if (!TryReadValue(element, out object rawValue, out Type valueType))
            {
                return false;
            }

            value = FormatValue(rawValue, valueType);
            return true;
        }

        public static bool ValuesEqual(object actual, object expected, Type valueType)
        {
            Type underlyingType = Nullable.GetUnderlyingType(valueType) ?? valueType;
            if (actual == null || expected == null)
            {
                return actual == null && expected == null;
            }

            if (actual.GetType() != underlyingType || expected.GetType() != underlyingType) return false;

            if (underlyingType == typeof(float))
            {
                return Mathf.Approximately((float)actual, (float)expected);
            }

            if (underlyingType == typeof(double))
            {
                return Math.Abs((double)actual - (double)expected) <= 0.000001d;
            }

            if (underlyingType == typeof(Vector2))
            {
                return Vector2.Distance((Vector2)actual, (Vector2)expected) <= 0.0001f;
            }

            if (underlyingType == typeof(Vector3))
            {
                return Vector3.Distance((Vector3)actual, (Vector3)expected) <= 0.0001f;
            }

            if (underlyingType == typeof(Vector4))
            {
                Vector4 left = (Vector4)actual;
                Vector4 right = (Vector4)expected;
                return Mathf.Abs(left.x - right.x) <= 0.0001f
                    && Mathf.Abs(left.y - right.y) <= 0.0001f
                    && Mathf.Abs(left.z - right.z) <= 0.0001f
                    && Mathf.Abs(left.w - right.w) <= 0.0001f;
            }

            if (underlyingType == typeof(Color))
            {
                Color left = (Color)actual;
                Color right = (Color)expected;
                return Mathf.Abs(left.r - right.r) <= 0.0001f
                    && Mathf.Abs(left.g - right.g) <= 0.0001f
                    && Mathf.Abs(left.b - right.b) <= 0.0001f
                    && Mathf.Abs(left.a - right.a) <= 0.0001f;
            }

            if (underlyingType == typeof(AnimationCurve))
            {
                return CurvesEqual((AnimationCurve)actual, (AnimationCurve)expected);
            }

            if (underlyingType == typeof(Gradient))
            {
                return GradientsEqual((Gradient)actual, (Gradient)expected);
            }

            if (underlyingType.IsPrimitive || underlyingType.IsEnum || underlyingType == typeof(string)
                || underlyingType == typeof(decimal) || underlyingType == typeof(Vector2Int)
                || underlyingType == typeof(Vector3Int) || underlyingType == typeof(Rect)
                || underlyingType == typeof(RectInt) || underlyingType == typeof(Bounds)
                || underlyingType == typeof(BoundsInt)) return actual.Equals(expected);
            return false;
        }

        public static bool TryReadValue(VisualElement element, out object value, out Type valueType)
        {
            value = null;
            valueType = null;
            if (element == null) return false;
            Type actualType = element.GetType();
            if (actualType == typeof(TextField)) { value = ((TextField)element).value; valueType = typeof(string); return true; }
            if (actualType == typeof(IntegerField)) { value = ((IntegerField)element).value; valueType = typeof(int); return true; }
            if (actualType == typeof(FloatField)) { value = ((FloatField)element).value; valueType = typeof(float); return true; }
            if (actualType == typeof(LongField)) { value = ((LongField)element).value; valueType = typeof(long); return true; }
            if (actualType == typeof(DoubleField)) { value = ((DoubleField)element).value; valueType = typeof(double); return true; }
            if (actualType == typeof(Toggle)) { value = ((Toggle)element).value; valueType = typeof(bool); return true; }
            if (actualType == typeof(Foldout)) { value = ((Foldout)element).value; valueType = typeof(bool); return true; }
            if (actualType == typeof(Slider)) { value = ((Slider)element).value; valueType = typeof(float); return true; }
            if (actualType == typeof(SliderInt)) { value = ((SliderInt)element).value; valueType = typeof(int); return true; }
            if (actualType == typeof(MinMaxSlider)) { value = ((MinMaxSlider)element).value; valueType = typeof(Vector2); return true; }
            if (actualType == typeof(DropdownField)) { value = ((DropdownField)element).value; valueType = typeof(string); return true; }
            if (actualType == typeof(MaskField)) { value = ((MaskField)element).value; valueType = typeof(int); return true; }
            if (actualType == typeof(LayerMaskField)) { value = ((LayerMaskField)element).value; valueType = typeof(int); return true; }
            if (actualType == typeof(RadioButtonGroup)) { value = ((RadioButtonGroup)element).value; valueType = typeof(int); return true; }
            if (actualType == typeof(Vector2Field)) { value = ((Vector2Field)element).value; valueType = typeof(Vector2); return true; }
            if (actualType == typeof(Vector3Field)) { value = ((Vector3Field)element).value; valueType = typeof(Vector3); return true; }
            if (actualType == typeof(Vector4Field)) { value = ((Vector4Field)element).value; valueType = typeof(Vector4); return true; }
            if (actualType == typeof(Vector2IntField)) { value = ((Vector2IntField)element).value; valueType = typeof(Vector2Int); return true; }
            if (actualType == typeof(Vector3IntField)) { value = ((Vector3IntField)element).value; valueType = typeof(Vector3Int); return true; }
            if (actualType == typeof(RectField)) { value = ((RectField)element).value; valueType = typeof(Rect); return true; }
            if (actualType == typeof(RectIntField)) { value = ((RectIntField)element).value; valueType = typeof(RectInt); return true; }
            if (actualType == typeof(BoundsField)) { value = ((BoundsField)element).value; valueType = typeof(Bounds); return true; }
            if (actualType == typeof(BoundsIntField)) { value = ((BoundsIntField)element).value; valueType = typeof(BoundsInt); return true; }
            if (actualType == typeof(ColorField)) { value = ((ColorField)element).value; valueType = typeof(Color); return true; }
            if (actualType == typeof(CurveField)) { value = ((CurveField)element).value; valueType = typeof(AnimationCurve); return true; }
            if (actualType == typeof(GradientField)) { value = ((GradientField)element).value; valueType = typeof(Gradient); return true; }
            if (actualType == typeof(EnumField)) { value = ((EnumField)element).value; valueType = value?.GetType(); return valueType != null; }
            if (actualType == typeof(EnumFlagsField)) { value = ((EnumFlagsField)element).value; valueType = value?.GetType(); return valueType != null; }
            return false;
        }
    }
}
