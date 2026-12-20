using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal static class AssetSerializedValues
    {
        internal static void RequireEqualSnapshots(IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> actual, string reason)
        {
            foreach (var pair in expected)
            {
                if (!actual.TryGetValue(pair.Key, out string observed)) throw new InvalidOperationException(reason + " object_removed=" + pair.Key);
                if (observed == pair.Value) continue;
                string[] before = pair.Value.Split('\n'), after = observed.Split('\n');
                int index = 0;
                while (index < before.Length && index < after.Length && before[index] == after[index]) index++;
                throw new InvalidOperationException(reason + " object=" + pair.Key + " expectedField=" + (index < before.Length ? before[index] : "<absent>") +
                    " actualField=" + (index < after.Length ? after[index] : "<absent>"));
            }
            if (expected.Count != actual.Count) throw new InvalidOperationException(reason + " object_added=" + actual.Keys.First(key => !expected.ContainsKey(key)));
        }
        private static string N(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        private static string V(params float[] values) => string.Join(",", values.Select(value => N(value)));
        internal static string ReadLeaf(SerializedProperty property)
        {
            switch (property.propertyType)
            {
                case SerializedPropertyType.Integer: return property.longValue.ToString(CultureInfo.InvariantCulture);
                case SerializedPropertyType.ArraySize: case SerializedPropertyType.Character: case SerializedPropertyType.LayerMask: case SerializedPropertyType.Enum:
                    return property.intValue.ToString(CultureInfo.InvariantCulture);
                case SerializedPropertyType.FixedBufferSize: return property.fixedBufferSize.ToString(CultureInfo.InvariantCulture);
                case SerializedPropertyType.Boolean: return property.boolValue ? "true" : "false";
                case SerializedPropertyType.Float: return N(property.doubleValue);
                case SerializedPropertyType.String: return property.stringValue ?? "";
                case SerializedPropertyType.Color: var c = property.colorValue; return V(c.r, c.g, c.b, c.a);
                case SerializedPropertyType.Vector2: var v2 = property.vector2Value; return V(v2.x, v2.y);
                case SerializedPropertyType.Vector3: var v3 = property.vector3Value; return V(v3.x, v3.y, v3.z);
                case SerializedPropertyType.Vector4: var v4 = property.vector4Value; return V(v4.x, v4.y, v4.z, v4.w);
                case SerializedPropertyType.Quaternion: var q = property.quaternionValue; return V(q.x, q.y, q.z, q.w);
                case SerializedPropertyType.Rect: var rect = property.rectValue; return V(rect.x, rect.y, rect.width, rect.height);
                case SerializedPropertyType.Bounds: var b = property.boundsValue; return V(b.center.x, b.center.y, b.center.z, b.extents.x, b.extents.y, b.extents.z);
                case SerializedPropertyType.Vector2Int: var i2 = property.vector2IntValue; return i2.x + "," + i2.y;
                case SerializedPropertyType.Vector3Int: var i3 = property.vector3IntValue; return i3.x + "," + i3.y + "," + i3.z;
                case SerializedPropertyType.RectInt: var ri = property.rectIntValue; return ri.x + "," + ri.y + "," + ri.width + "," + ri.height;
                case SerializedPropertyType.BoundsInt: var bi = property.boundsIntValue; return bi.position.x + "," + bi.position.y + "," + bi.position.z + "," + bi.size.x + "," + bi.size.y + "," + bi.size.z;
                case SerializedPropertyType.ManagedReference: return property.managedReferenceFullTypename ?? "null";
                case SerializedPropertyType.Hash128: return property.hash128Value.ToString();
                case SerializedPropertyType.AnimationCurve:
                    var curve = property.animationCurveValue;
                    return curve.preWrapMode + ":" + curve.postWrapMode + ":" + string.Join(";", curve.keys.Select(key => V(key.time, key.value, key.inTangent, key.outTangent, key.inWeight, key.outWeight) + "," + key.weightedMode));
                case SerializedPropertyType.Gradient:
                    var gradient = property.gradientValue;
                    return gradient.mode + ":" + string.Join(";", gradient.colorKeys.Select(key => V(key.time, key.color.r, key.color.g, key.color.b, key.color.a))) + ":" + string.Join(";", gradient.alphaKeys.Select(key => V(key.time, key.alpha)));
                default: throw new InvalidOperationException("verification_property_type_unsupported: " + property.propertyPath + " / " + property.propertyType);
            }
        }
    }
}
