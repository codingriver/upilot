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
    internal sealed class PrefabFieldsAdapter : IAssetOperationAdapter
    {
        private readonly bool collider;
        static PrefabFieldsAdapter() { AssetOperationService.Register(new PrefabFieldsAdapter(false)); AssetOperationService.Register(new PrefabFieldsAdapter(true)); }
        private PrefabFieldsAdapter(bool isCollider) { collider = isCollider; }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = collider ? "collider_trigger_off" : "prefab_fields", label = collider ? "关闭 Collider Is Trigger" : "Prefab 对象字段", kind = "write", available = true,
            previewRequired = true, schema = collider ? AssetExecutionJson.Schema<ColliderTriggerOffParameters>() : AssetExecutionJson.Schema<PrefabFieldsParameters>(),
            parameterType = (collider ? typeof(ColliderTriggerOffParameters) : typeof(PrefabFieldsParameters)).AssemblyQualifiedName,
            targets = "Explicit Assets Prefabs", effects = "Selected fields only; inherited fields follow their scoped source; duplicate names rejected.",
            limitation = collider ? null : "Prefab root names must match the asset filename; use asset_move to rename that asset. Explicit child renames are supported." };
        public IEnumerator Preview(AssetOperationContext context, string json)
        {
            if (collider) return PreviewColliders(context, AssetExecutionJson.Read<ColliderTriggerOffParameters>(json));
            var request = AssetExecutionJson.Read<PrefabFieldsParameters>(json);
            ObjectFieldSelection.Validate(request.changes, request.componentType);
            return PrefabPropertyOperations.Preview(context, request, (value, path) => ObjectFieldSelection.Select(value, request.changes, request.componentType));
        }
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan) => PrefabPropertyOperations.Execute(context, frozenPlan);
        private static IEnumerable<PrefabPropertyValue> ColliderFields(Object value, string path)
        { if (value is Collider || value is Collider2D) yield return new PrefabPropertyValue { Property = "m_IsTrigger", Value = false }; }
        private static IEnumerator PreviewColliders(AssetOperationContext context, ColliderTriggerOffParameters request)
        {
            var fields = request.fields == null ? null : new HashSet<string>(request.fields.Select(field =>
                field == null || field.propertyPath != "m_IsTrigger" ? throw new ArgumentException("Collider field must be m_IsTrigger.") :
                    PrefabPropertyOperations.ItemId(field.assetPath, field.objectId, field.propertyPath)), StringComparer.Ordinal);
            var observed = new HashSet<string>(StringComparer.Ordinal);
            IEnumerable<PrefabPropertyValue> Select(Object value, string path)
            {
                if (!(value is Collider) && !(value is Collider2D)) yield break;
                string id = PrefabPropertyOperations.ItemId(path, AssetOperationAssets.PrefabObjectId(value, path), "m_IsTrigger");
                if (fields != null && !fields.Contains(id)) yield break;
                observed.Add(id);
                yield return new PrefabPropertyValue { Property = "m_IsTrigger", Value = false };
            }
            var iterator = PrefabPropertyOperations.Preview(context, request, Select);
            try { while (iterator.MoveNext()) yield return iterator.Current; }
            finally { (iterator as IDisposable)?.Dispose(); }
            if (fields != null && fields.Except(observed).Any()) throw new InvalidOperationException("explicit_collider_not_covered");
        }
    }
    internal static class ObjectFieldSelection
    {
        internal static void Validate(ObjectFieldChanges changes, string componentType)
        {
            if (changes == null || !changes.setName && !changes.setTag && !changes.setLayer && !changes.setActive && !changes.setBehaviourEnabled) throw new ArgumentException("Select explicit fields.");
            if (changes.setName && string.IsNullOrWhiteSpace(changes.name)) throw new ArgumentException("Name must not be empty.");
            if (changes.setTag && !UnityEditorInternal.InternalEditorUtility.tags.Contains(changes.tag)) throw new ArgumentException("Tag does not exist: " + changes.tag);
            if (changes.setLayer && (changes.layer < 0 || changes.layer > 31 || string.IsNullOrEmpty(LayerMask.LayerToName(changes.layer)))) throw new ArgumentException("Layer must be a defined layer.");
            if (!string.IsNullOrEmpty(componentType)) ResolveType(componentType, typeof(Behaviour));
        }
        internal static Type ResolveType(string name, Type required)
        {
            var matches = AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType(name, false)).Where(type => type != null).Distinct().ToArray();
            Type type = Type.GetType(name, false) ?? (matches.Length == 1 ? matches[0] : null);
            if (type == null || !required.IsAssignableFrom(type) || type.IsAbstract || type.ContainsGenericParameters) throw new ArgumentException("Unsupported explicit component type: " + name);
            return type;
        }
        internal static IEnumerable<PrefabPropertyValue> Select(Object value, ObjectFieldChanges changes, string componentType)
        {
            if (value is GameObject)
            {
                if (changes.setName) yield return new PrefabPropertyValue { Property = "m_Name", Value = changes.name };
                if (changes.setTag) yield return new PrefabPropertyValue { Property = "m_TagString", Value = changes.tag };
                if (changes.setLayer) yield return new PrefabPropertyValue { Property = "m_Layer", Value = changes.layer };
                if (changes.setActive) yield return new PrefabPropertyValue { Property = "m_IsActive", Value = changes.active };
            }
            if (changes.setBehaviourEnabled && value is Behaviour behaviour && (string.IsNullOrEmpty(componentType) || ResolveType(componentType, typeof(Behaviour)).IsInstanceOfType(behaviour)))
                yield return new PrefabPropertyValue { Property = "m_Enabled", Value = changes.behaviourEnabled };
        }
    }
}
