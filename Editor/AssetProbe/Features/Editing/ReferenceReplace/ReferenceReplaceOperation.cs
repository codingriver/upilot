using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    public static class ReferenceReplaceOperation
    {
        public static IEnumerator Preview(AssetOperationContext context, ReferenceReplaceParameters request)
        {
            var provider = AssetReferenceFieldProviders.Get(request.fieldAdapter);
            if (!provider.Available) throw new InvalidOperationException("reference_adapter_unavailable: " + provider.UnavailableReason);
            if (request.mappings == null || request.mappings.Length == 0 || request.mappings.Length > 1024) throw new ArgumentException("Provide 1..1024 explicit reference mappings.");
            var map = new Dictionary<string, Object>(StringComparer.Ordinal);
            var assets = new List<Object>();
            foreach (var mapping in request.mappings)
            {
                if (mapping == null) throw new ArgumentException("Mapping cannot be null.");
                var source = AssetOperationAssets.Resolve(mapping.source); var target = AssetOperationAssets.Resolve(mapping.target);
                if (!provider.Accepts(source) || !provider.Accepts(target)) throw new ArgumentException("reference_type_mismatch: " + request.fieldAdapter);
                string key = AssetOperationAssets.ReferenceKey(source);
                if (map.ContainsKey(key)) throw new ArgumentException("duplicate_source_mapping: " + key);
                map.Add(key, target); assets.Add(source); assets.Add(target);
            }
            HashSet<string> fields = request.fields == null ? null : new HashSet<string>(request.fields.Select(field =>
                field == null || string.IsNullOrEmpty(field.objectId) || string.IsNullOrEmpty(field.propertyPath) ? throw new ArgumentException("Explicit field identity required.") :
                    PrefabPropertyOperations.ItemId(field.assetPath, field.objectId, field.propertyPath)), StringComparer.Ordinal);
            var observed = new HashSet<string>(StringComparer.Ordinal);
            IEnumerable<PrefabPropertyValue> Select(Object value, string path)
            {
                if (!(value is Component component)) yield break;
                string objectId = AssetOperationAssets.PrefabObjectId(value, path);
                foreach (string propertyPath in provider.Properties(component))
                {
                    string fieldId = PrefabPropertyOperations.ItemId(path, objectId, propertyPath);
                    if (fields != null && !fields.Contains(fieldId)) continue;
                    observed.Add(fieldId);
                    var property = new SerializedObject(value).FindProperty(propertyPath);
                    if (property == null || property.propertyType != SerializedPropertyType.ObjectReference) throw new InvalidOperationException("unsupported_reference_field: " + fieldId);
                    var current = property.objectReferenceValue;
                    if (current != null && map.TryGetValue(AssetOperationAssets.ReferenceKey(current), out var replacement))
                        yield return new PrefabPropertyValue { Property = propertyPath, Value = replacement };
                }
            }
            var iterator = PrefabPropertyOperations.Preview(context, request, Select, assets);
            try { while (iterator.MoveNext()) yield return iterator.Current; }
            finally { (iterator as IDisposable)?.Dispose(); }
            if (fields != null && fields.Except(observed).Any()) throw new InvalidOperationException("explicit_field_not_covered: " + fields.Except(observed).First());
        }
        public static IEnumerator Execute(AssetOperationContext context, object frozenPlan) => PrefabPropertyOperations.Execute(context, frozenPlan);
    }

    [InitializeOnLoad]
    internal sealed class ReferenceReplaceAdapter : IAssetOperationAdapter
    {
        static ReferenceReplaceAdapter()
        {
            foreach (string id in new[] { "sprite", "material", "texture", "font", "tmp_font" }) AssetReferenceFieldProviders.Register(new BuiltinReferenceFields(id));
            AssetOperationService.Register(new ReferenceReplaceAdapter());
        }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = "reference_replace", label = "精确引用与多映射替换", kind = "write", available = true,
            previewRequired = true, schema = AssetExecutionJson.Schema<ReferenceReplaceParameters>(), parameterType = typeof(ReferenceReplaceParameters).AssemblyQualifiedName,
            targets = "Explicit Prefab supported reference fields", effects = "Map original field values exactly once; preserve source ownership and existing overrides." };
        public IEnumerator Preview(AssetOperationContext context, string json) => ReferenceReplaceOperation.Preview(context, AssetExecutionJson.Read<ReferenceReplaceParameters>(json));
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan) => ReferenceReplaceOperation.Execute(context, frozenPlan);
    }

    internal sealed class BuiltinReferenceFields : IAssetReferenceFieldProvider
    {
        public string Id { get; }
        internal BuiltinReferenceFields(string id) { Id = id; }
        public bool Available => Id != "tmp_font" || AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetType("TMPro.TMP_Text", false) != null);
        public string UnavailableReason => Available ? "" : "TMP package is unavailable.";
        internal static bool IsA(Type type, string fullName)
        { for (var current = type; current != null; current = current.BaseType) if (current.FullName == fullName) return true; return false; }
        public bool Accepts(Object asset)
        {
            switch (Id)
            {
                case "sprite": return asset is Sprite;
                case "material": return asset is Material;
                case "texture": return asset is Texture;
                case "font": return asset is Font;
                case "tmp_font": return asset != null && IsA(asset.GetType(), "TMPro.TMP_FontAsset");
                default: return false;
            }
        }
        public IEnumerable<string> Properties(Component component)
        {
            switch (Id)
            {
                case "sprite":
                    if (component is SpriteRenderer || AuditUiAccess.IsImage(component)) yield return "m_Sprite";
                    break;
                case "material":
                    if (component is Renderer)
                    {
                        var array = new SerializedObject(component).FindProperty("m_Materials");
                        if (array != null) for (int index = 0; index < array.arraySize; index++) yield return array.GetArrayElementAtIndex(index).propertyPath;
                    }
                    if (AuditUiAccess.IsImage(component) || AuditUiAccess.IsText(component)) yield return "m_Material";
                    break;
                case "texture": if (IsA(component.GetType(), "UnityEngine.UI.RawImage")) yield return "m_Texture"; break;
                case "font": if (AuditUiAccess.IsText(component)) yield return "m_FontData.m_Font"; break;
                case "tmp_font": if (IsA(component.GetType(), "TMPro.TMP_Text")) yield return "m_fontAsset"; break;
            }
        }
    }
}
