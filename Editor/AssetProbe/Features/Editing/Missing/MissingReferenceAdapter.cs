using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    [InitializeOnLoad]
    internal sealed class MissingReferenceAdapter : IAssetOperationAdapter
    {
        static MissingReferenceAdapter() { AssetOperationService.Register(new MissingReferenceAdapter()); }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = "missing_reference", label = "明确缺失字段赋值", kind = "write", available = true, previewRequired = true,
            schema = AssetExecutionJson.Schema<MissingReferenceParameters>(), parameterType = typeof(MissingReferenceParameters).AssemblyQualifiedName,
            targets = "Explicit Prefab object/field identities", effects = "Assign an explicit compatible asset to a null/missing object-reference field; never guess missing identity or edit m_Script." };
        public IEnumerator Preview(AssetOperationContext context, string json)
        {
            var request = AssetExecutionJson.Read<MissingReferenceParameters>(json);
            if (request.assignments == null || request.assignments.Length == 0 || request.assignments.Length > 20000) throw new ArgumentException("Explicit assignments required.");
            var assignments = new Dictionary<string, Object>(StringComparer.Ordinal);
            foreach (var assignment in request.assignments)
            {
                if (assignment == null || string.IsNullOrEmpty(assignment.objectId) || string.IsNullOrEmpty(assignment.propertyPath) || assignment.propertyPath == "m_Script") throw new ArgumentException("Explicit supported field identity required; m_Script is not a reference repair.");
                string id = PrefabPropertyOperations.ItemId(assignment.assetPath, assignment.objectId, assignment.propertyPath);
                if (assignments.ContainsKey(id)) throw new ArgumentException("duplicate_field_assignment: " + id);
                assignments.Add(id, AssetOperationAssets.Resolve(assignment.target));
            }
            var observed = new HashSet<string>(StringComparer.Ordinal);
            IEnumerable<PrefabPropertyValue> Select(Object value, string path)
            {
                string objectId = AssetOperationAssets.PrefabObjectId(value, path);
                foreach (var assignment in request.assignments.Where(item => item.assetPath == path && item.objectId == objectId))
                {
                    string id = PrefabPropertyOperations.ItemId(path, objectId, assignment.propertyPath);
                    var property = new SerializedObject(value).FindProperty(assignment.propertyPath);
                    if (property == null || property.propertyType != SerializedPropertyType.ObjectReference || property.objectReferenceValue != null)
                        throw new InvalidOperationException("missing_field_invalid: " + id);
                    Object replacement = assignments[id];
                    RequireCompatible(property, replacement); observed.Add(id);
                    yield return new PrefabPropertyValue { Property = assignment.propertyPath, Value = replacement };
                }
            }
            var iterator = PrefabPropertyOperations.Preview(context, request, Select, assignments.Values);
            try { while (iterator.MoveNext()) yield return iterator.Current; }
            finally { (iterator as IDisposable)?.Dispose(); }
            if (assignments.Keys.Except(observed).Any()) throw new InvalidOperationException("explicit_field_not_covered: " + assignments.Keys.Except(observed).First());
        }
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan) => PrefabPropertyOperations.Execute(context, frozenPlan);
        private static void RequireCompatible(SerializedProperty property, Object value)
        {
            string encoded = property.type;
            int start = encoded.IndexOf('<'), end = encoded.LastIndexOf('>');
            if (start < 0 || end <= start) throw new InvalidOperationException("field_type_unknown: " + property.propertyPath);
            string expected = encoded.Substring(start + 1, end - start - 1).TrimStart('$');
            for (Type type = value.GetType(); type != null; type = type.BaseType)
                if (type.Name == expected || type.FullName == expected) return;
            throw new InvalidOperationException("field_type_mismatch: " + property.propertyPath + " expects " + expected);
        }
    }
}
