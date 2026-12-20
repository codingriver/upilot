using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Lossless, allowlisted serialized values, shared by assertions and explicit restoration.</summary>
    public static class FlowPropertyService
    {
        public static void ValidatePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path == "m_Script" || path.Contains(".Array.size")
                || path == "m_GameObject" || path.StartsWith("m_Prefab", StringComparison.Ordinal)
                || path == "m_CorrespondingSourceObject" || path == "m_ObjectHideFlags")
                throw new FormatException("A supported serialized propertyPath is required; structural/internal identity writes are not supported.");
        }

        public static FlowValue Read(Object target, string path)
        {
            ValidatePath(path);
            if (target == null) throw FlowTargetService.Error("STEP_TARGET_STALE", "The property owner no longer exists.");
            using var serialized = new SerializedObject(target);
            serialized.Update();
            var property = serialized.FindProperty(path);
            if (property == null) throw FlowTargetService.Error("STEP_PROPERTY_NOT_FOUND", "Serialized property not found: " + path);
            return Read(property);
        }

        private static FlowValue Read(SerializedProperty property)
        {
            switch (property.propertyType)
            {
                case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask:
                    return FlowValue.Integer(property.longValue);
                case SerializedPropertyType.Boolean: return FlowValue.Boolean(property.boolValue);
                case SerializedPropertyType.Float:
                    return FlowValue.FromJson("number", property.doubleValue.ToString("R", CultureInfo.InvariantCulture));
                case SerializedPropertyType.String: return FlowValue.String(property.stringValue);
                case SerializedPropertyType.Enum:
                    if (property.enumValueIndex < 0 || property.enumValueIndex >= property.enumNames.Length)
                        throw FlowTargetService.Error("STEP_PROPERTY_TYPE_UNSUPPORTED", "Enum flags or unnamed values are not supported.");
                    var result = FlowValue.String(property.enumNames[property.enumValueIndex]); result.type = "enum"; return result;
                case SerializedPropertyType.Vector2: var v2 = property.vector2Value; return Vector("vector2", v2.x, v2.y);
                case SerializedPropertyType.Vector3: var v3 = property.vector3Value; return Vector("vector3", v3.x, v3.y, v3.z);
                case SerializedPropertyType.Vector4: var v4 = property.vector4Value; return Vector("vector4", v4.x, v4.y, v4.z, v4.w);
                case SerializedPropertyType.Color: var c = property.colorValue; return Vector("color", c.r, c.g, c.b, c.a);
                case SerializedPropertyType.Quaternion: var q = property.quaternionValue; return Vector("quaternion", q.x, q.y, q.z, q.w);
                case SerializedPropertyType.ObjectReference:
                    if (property.objectReferenceValue == null)
                    {
#if UNITY_6000_4_OR_NEWER
                        if (EntityId.ToULong(property.objectReferenceEntityIdValue) != 0)
#else
                        if (property.objectReferenceInstanceIDValue != 0)
#endif
                            throw FlowTargetService.Error("STEP_REFERENCE_UNRESOLVED", "A missing reference is not a verified null reference.");
                        return FlowValue.FromJson("assetReference", "null");
                    }
                    if (!EditorUtility.IsPersistent(property.objectReferenceValue)
                        || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(property.objectReferenceValue, out string guid, out long fileId))
                        throw FlowTargetService.Error("STEP_REFERENCE_UNSUPPORTED", "Only null or persistent asset references are supported.");
                    return FlowValue.FromJson("assetReference", "{\"guid\":\"" + guid + "\",\"localFileId\":\""
                        + fileId.ToString(CultureInfo.InvariantCulture) + "\"}");
                default: throw FlowTargetService.Error("STEP_PROPERTY_TYPE_UNSUPPORTED", "Unsupported serialized type: " + property.propertyType);
            }
        }
        private static FlowValue Vector(string type, params float[] values) => FlowValue.FromJson(type,
            "[" + string.Join(",", values.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + "]");

        /// <summary>Checks the target and conversion without applying, dirtying or registering Undo.</summary>
        public static void CheckWrite(Object target, string path, FlowValue value) => PrepareValue(target, path, value);

        public static FlowValue PrepareValue(Object target, string path, FlowValue value)
        {
            ValidatePath(path); FlowValueComparer.Validate(value);
            var actual = Read(target, path);
            if (actual.type != value.type) throw new FormatException("valueType does not match the serialized property.");
            using var serialized = new SerializedObject(target);
            serialized.Update(); var property = serialized.FindProperty(path);
            if (!property.editable) throw FlowTargetService.Error("STEP_PROPERTY_READ_ONLY", "The serialized property is not editable.");
            if (value.type == "assetReference")
            {
                property.objectReferenceValue = ResolveReference(value);
                if (!FlowValueComparer.Matches(Read(property), value))
                    throw FlowTargetService.Error("STEP_REFERENCE_TYPE_MISMATCH", "The asset is not compatible with the property.");
                serialized.Update();
                return value;
            }
            var preview = UPilotSerializedPropertyUtility.Preview(serialized, new[] { ToWrite(path, value) });
            string normalized = preview.changes[0].newValue;
            if (value.type == "integer" && !FlowValueComparer.Matches(FlowValue.FromJson("integer", normalized), value))
                throw new FormatException("The requested integer is outside the property's storage range.");
            if (value.type == "string" || value.type == "enum")
            { var result = FlowValue.String(normalized); result.type = value.type; return result; }
            if (value.type == "boolean" || value.type == "integer" || value.type == "number")
                return FlowValue.FromJson(value.type, normalized);
            var components = FlowStepJsonCodec.ParseObject(normalized);
            string[] names = value.type == "color" ? new[] { "r", "g", "b", "a" }
                : value.type == "vector2" ? new[] { "x", "y" } : value.type == "vector3" ? new[] { "x", "y", "z" } : new[] { "x", "y", "z", "w" };
            // JsonUtility's vector preview can emit expanded binary32 decimals. Use the same
            // binary32 round-trip representation as Read, rather than comparing two encodings as binary64.
            return FlowValue.FromJson(value.type, "[" + string.Join(",", names.Select(name =>
                ((float)FlowValueComparer.ReadNumber(components.Element(name))).ToString("R", CultureInfo.InvariantCulture))) + "]");
        }

        public static FlowValue Write(Object target, string path, FlowValue value) => WriteCommitted(target, path, value, null);
        internal static FlowValue WriteCommitted(Object target, string path, FlowValue value, Action guard)
        {
            value = PrepareValue(target, path, value);
            if (FlowValueComparer.Matches(Read(target, path), value)) return Read(target, path);
            using (var serialized = new SerializedObject(target))
            {
                if (value.type == "assetReference")
                {
                    serialized.Update(); guard?.Invoke(); Undo.RecordObject(target, "UPilot Step Property");
                    serialized.FindProperty(path).objectReferenceValue = ResolveReference(value);
                    guard?.Invoke(); serialized.ApplyModifiedProperties();
                }
                else UPilotSerializedPropertyUtility.ApplyCommitted(serialized, target, new[] { ToWrite(path, value) }, "UPilot Step Property", guard);
            }
            if (!EditorApplication.isPlaying)
            {
                guard?.Invoke(); EditorUtility.SetDirty(target);
                if (PrefabUtility.IsPartOfPrefabInstance(target)) { guard?.Invoke(); PrefabUtility.RecordPrefabInstancePropertyModifications(target); }
                if (target is Component component && component.gameObject.scene.IsValid())
                { guard?.Invoke(); EditorSceneManager.MarkSceneDirty(component.gameObject.scene); }
            }
            return Read(target, path); // Fresh SerializedObject, including changes caused by OnValidate.
        }

        private static SerializedPropertyWrite ToWrite(string path, FlowValue value)
        {
            var node = FlowStepJsonCodec.ParseJson(value.valueJson);
            string text = node.Value;
            if ((string)node.Attribute("type") == "array")
            {
                string[] names = value.type == "color" ? new[] { "r", "g", "b", "a" } : new[] { "x", "y", "z", "w" };
                text = "{" + string.Join(",", node.Elements().Select((v, i) => "\"" + names[i] + "\":" + v.Value)) + "}";
            }
            return new SerializedPropertyWrite { propertyPath = path, value = text };
        }
        private static Object ResolveReference(FlowValue value)
        {
            var node = FlowStepJsonCodec.ParseJson(value.valueJson);
            return (string)node.Attribute("type") == "null" ? null : ResolveAsset(null,
                node.Element("guid").Value, node.Element("localFileId").Value, false);
        }

        public static void ValidateAssetSelector(string path, string guid, string localFileId)
        {
            if (string.IsNullOrEmpty(path) && string.IsNullOrEmpty(guid)) throw new FormatException("assetPath or assetGuid is required.");
            if (!string.IsNullOrEmpty(path) && ((!path.StartsWith("Assets/", StringComparison.Ordinal) && !path.StartsWith("Packages/", StringComparison.Ordinal))
                || path.Contains("\\") || path.Split('/').Any(s => s == "." || s == ".." || s == "")))
                throw new FormatException("assetPath must be an exact project asset path.");
            FlowTargetService.ValidateGuid(guid);
            if (!string.IsNullOrEmpty(localFileId) && !long.TryParse(localFileId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                throw new FormatException("localFileId must be a decimal string.");
        }
        public static Object ResolveAsset(string path, string guid = null, string localFileId = null, bool allowMissing = false)
        {
            ValidateAssetSelector(path, guid, localFileId);
            if (!string.IsNullOrEmpty(guid))
            {
                string resolved = AssetDatabase.GUIDToAssetPath(guid);
                if (!string.IsNullOrEmpty(path) && path != resolved)
                    throw FlowTargetService.Error("STEP_TARGET_IDENTITY_MISMATCH", "assetPath and assetGuid do not identify the same asset.");
                path = resolved;
            }
            Object result = null;
            if (!string.IsNullOrEmpty(path))
            {
                if (string.IsNullOrEmpty(localFileId)) result = AssetDatabase.LoadMainAssetAtPath(path);
                else
                {
                    long expected = long.Parse(localFileId, CultureInfo.InvariantCulture);
                    var matches = AssetDatabase.LoadAllAssetsAtPath(path).Where(asset => asset != null
                        && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string _, out long id) && id == expected).ToArray();
                    if (matches.Length > 1) throw FlowTargetService.Error("STEP_TARGET_AMBIGUOUS", "The asset local ID is ambiguous.");
                    result = matches.SingleOrDefault();
                }
            }
            if (result == null && !string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path))
                && (string.IsNullOrEmpty(localFileId) || AssetDatabase.LoadMainAssetAtPath(path) == null))
                throw FlowTargetService.Error("STEP_ASSET_OBSERVATION_UNAVAILABLE", "The asset is registered but cannot be loaded; absence is unverified.");
            if (result == null && !allowMissing) throw FlowTargetService.Error("STEP_ASSET_NOT_FOUND", "The exact asset is not available.");
            return result;
        }
    }
}
