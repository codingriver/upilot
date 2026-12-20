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
    internal sealed class PrefabOverrideAdapter : IAssetOperationAdapter
    {
        private sealed class Change
        {
            internal string TargetPath, TargetId, SourcePath, SourceId, Property;
            internal object Value;
            internal string Before;
            internal bool SourceInitialization, TargetInitialization;
        }
        private sealed class Plan { internal string Action; internal string[] Order; internal List<Change> Changes = new List<Change>(); internal Dictionary<string, string> Baseline; }
        static PrefabOverrideAdapter() { AssetOperationService.Register(new PrefabOverrideAdapter()); }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = "prefab_override", label = "指定 Prefab 属性 Apply / Revert", kind = "write", available = true, previewRequired = true,
            schema = AssetExecutionJson.Schema<PrefabOverrideParameters>(), parameterType = typeof(PrefabOverrideParameters).AssemblyQualifiedName,
            targets = "Explicit scalar/object-reference override properties", effects = "Apply writes the immediate source and removes only selected overrides; Revert removes only selected overrides. No Apply All/Revert All." };
        public IEnumerator Preview(AssetOperationContext context, string json)
        {
            var request = AssetExecutionJson.Read<PrefabOverrideParameters>(json);
            if (request.action != "apply" && request.action != "revert") throw new ArgumentException("action must be apply or revert.");
            if (request.fields == null || request.fields.Length == 0) throw new ArgumentException("Explicit override fields required.");
            string[] paths = AssetOperationAssets.Expand(request.paths, request.recursive, path => path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
            var scope = new HashSet<string>(paths, StringComparer.Ordinal);
            var plan = new Plan { Action = request.action, Order = SpriteReplaceService.Order(paths) };
            var selected = request.selectedItemIds == null ? null : new HashSet<string>(request.selectedItemIds, StringComparer.Ordinal);
            foreach (var field in request.fields)
            {
                context.Boundary();
                if (field == null || !scope.Contains(field.assetPath) || field.propertyPath == "m_Script") throw new ArgumentException("Override field must be an explicit supported scoped target.");
                AssetOperationAssets.RequireClean(field.assetPath);
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(field.assetPath);
                var value = AssetOperationAssets.FindPrefabObject(asset, field.assetPath, field.objectId);
                var property = new SerializedObject(value).FindProperty(field.propertyPath);
                if (property == null || !property.prefabOverride) throw new InvalidOperationException("not_an_explicit_override: " + field.propertyPath);
                Object source = PrefabUtility.GetCorrespondingObjectFromSource(value);
                if (source == null) throw new InvalidOperationException("override_source_unknown: " + field.propertyPath);
                string sourcePath = AssetDatabase.GetAssetPath(source);
                string id = PrefabPropertyOperations.ItemId(field.assetPath, field.objectId, field.propertyPath);
                bool blocked = request.action == "apply" && !scope.Contains(sourcePath);
                bool chosen = selected == null || selected.Contains(id);
                var change = new Change { TargetPath = field.assetPath, TargetId = field.objectId, SourcePath = sourcePath,
                    SourceId = AssetOperationAssets.PrefabObjectId(source, sourcePath), Property = field.propertyPath,
                    Value = Read(property), Before = Fingerprint(property) };
                change.SourceInitialization = request.action == "apply" && SpriteAssignmentFields.WillInitialize(source, field.propertyPath, change.Value);
                change.TargetInitialization = SpriteAssignmentFields.WillInitialize(value, field.propertyPath,
                    request.action == "apply" ? change.Value : Read(new SerializedObject(source).FindProperty(field.propertyPath)));
                context.AddItem(new AssetOperationItem { itemId = id, assetPath = field.assetPath, objectId = field.objectId, propertyPath = field.propertyPath,
                    sourceAssetPath = sourcePath, beforeJson = change.Before, afterJson = request.action == "apply" ? "apply_to_source_and_remove_override" : Fingerprint(new SerializedObject(source).FindProperty(field.propertyPath)),
                    kind = blocked ? "blocked" : "direct", selected = chosen, reason = blocked ? "blocked_by_scope" :
                        change.SourceInitialization || change.TargetInitialization ? SpriteAssignmentFields.InitializationEffect + "; source=" + change.SourceInitialization + "; target=" + change.TargetInitialization : null });
                if (chosen && !blocked) plan.Changes.Add(change);
                yield return null;
            }
            if (context.Items.Select(item => item.itemId).Distinct().Count() != context.Items.Count) throw new ArgumentException("duplicate_override_field");
            if (selected != null && selected.Except(context.Items.Select(item => item.itemId)).Any()) throw new ArgumentException("selection_invalid");
            var baselinePaths = paths.Concat(plan.Changes.Select(change => change.SourcePath)).Distinct().ToArray();
            var hash = AssetOperationAssets.HashAsync(baselinePaths); context.WaitFor(hash); yield return null;
            plan.Baseline = hash.GetAwaiter().GetResult(); context.CompletePreview(plan);
        }
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan;
            var writePaths = new HashSet<string>(plan.Changes.Select(change => change.TargetPath).Concat(plan.Action == "apply" ? plan.Changes.Select(change => change.SourcePath) : Array.Empty<string>()), StringComparer.Ordinal);
            var hash = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false, writePaths); context.WaitFor(hash); yield return null;
            AssetOperationAssets.RequireSame(plan.Baseline, hash.GetAwaiter().GetResult());
            GameObject root = null; context.ObserveResources(() => root != null);
            foreach (string path in plan.Order.Where(writePaths.Contains))
            {
                context.Boundary(); context.CurrentPath = path; AssetOperationAssets.RequireClean(path); AssetOperationAssets.RequireWritable(path);
                var current = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false, writePaths); context.WaitFor(current); yield return null;
                AssetOperationAssets.RequireSame(plan.Baseline, current.GetAwaiter().GetResult());
                root = PrefabUtility.LoadPrefabContents(path);
                Dictionary<string, string> expected;
                try
                {
                    if (plan.Action == "apply")
                        foreach (var change in plan.Changes.Where(change => change.SourcePath == path))
                        {
                            var value = AssetOperationAssets.FindPrefabObject(root, path, change.SourceId);
                            if (SpriteAssignmentFields.WillInitialize(value, change.Property, change.Value) != change.SourceInitialization) throw new InvalidOperationException("baseline_changed: source SpriteRenderer initialization state");
                            var spriteFields = SpriteAssignmentFields.Capture(value, change.Property, change.SourceInitialization);
                            var serialized = new SerializedObject(value); Write(serialized.FindProperty(change.Property), change.Value); serialized.ApplyModifiedPropertiesWithoutUndo();
                            spriteFields?.CompleteAssignment();
                        }
                    foreach (var change in plan.Changes.Where(change => change.TargetPath == path))
                    {
                        var value = AssetOperationAssets.FindPrefabObject(root, path, change.TargetId);
                        var property = new SerializedObject(value).FindProperty(change.Property);
                        if (property == null || !property.prefabOverride || Fingerprint(property) != change.Before) throw new InvalidOperationException("baseline_changed: override " + change.Property);
                        var inherited = PrefabUtility.GetCorrespondingObjectFromSource(value);
                        if (SpriteAssignmentFields.WillInitialize(value, change.Property, Read(new SerializedObject(inherited).FindProperty(change.Property))) != change.TargetInitialization)
                            throw new InvalidOperationException("baseline_changed: target SpriteRenderer initialization state");
                        var spriteFields = SpriteAssignmentFields.Capture(value, change.Property, change.TargetInitialization);
                        PrefabUtility.RevertPropertyOverride(property, InteractionMode.AutomatedAction);
                        spriteFields?.CompleteAssignment();
                    }
                    expected = PrefabPropertyOperations.Snapshot(root, path, null);
                    var preSave = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false, writePaths); context.WaitFor(preSave); yield return null;
                    AssetOperationAssets.RequireSame(plan.Baseline, preSave.GetAwaiter().GetResult());
                    context.Boundary(); AssetOperationAssets.RequireClean(path); context.MarkEffectDispatched();
                    PrefabUtility.SaveAsPrefabAsset(root, path, out bool success);
                    if (!success) throw new InvalidOperationException("save_failed: " + path);
                    context.MarkSaved();
                }
                finally { context.ReleaseOwned(() => { PrefabUtility.UnloadPrefabContents(root); root = null; AssetOperationAssets.ClearPrefabIdentity(); }); }
                context.Boundary(); root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    var actual = PrefabPropertyOperations.Snapshot(root, path, null);
                    AssetSerializedValues.RequireEqualSnapshots(expected, actual, "verification_failed: " + path);
                    foreach (var change in plan.Changes.Where(change => change.TargetPath == path))
                    {
                        var value = AssetOperationAssets.FindPrefabObject(root, path, change.TargetId);
                        if (new SerializedObject(value).FindProperty(change.Property).prefabOverride) throw new InvalidOperationException("verification_failed: override retained " + change.Property);
                        context.Items.Single(item => item.itemId == PrefabPropertyOperations.ItemId(path, change.TargetId, change.Property)).status = "verified";
                    }
                    context.MarkVerified();
                }
                finally { context.ReleaseOwned(() => { PrefabUtility.UnloadPrefabContents(root); root = null; AssetOperationAssets.ClearPrefabIdentity(); }); }
                var saved = AssetOperationAssets.HashAsync(new[] { path }); context.WaitFor(saved); yield return null;
                foreach (var pair in saved.GetAwaiter().GetResult()) plan.Baseline[pair.Key] = pair.Value;
            }
            context.MarkEffectsVerified();
        }
        private static string Fingerprint(SerializedProperty property) => property.propertyType == SerializedPropertyType.ObjectReference ? PrefabPropertyOperations.Encode(property) : property.contentHash.ToString();
        private static object Read(SerializedProperty property)
        {
            switch (property.propertyType)
            {
                case SerializedPropertyType.Boolean: return property.boolValue;
                case SerializedPropertyType.Integer: case SerializedPropertyType.Enum: return property.intValue;
                case SerializedPropertyType.Float: return property.doubleValue;
                case SerializedPropertyType.String: return property.stringValue;
                case SerializedPropertyType.Color: return property.colorValue;
                case SerializedPropertyType.Vector2: return property.vector2Value;
                case SerializedPropertyType.Vector3: return property.vector3Value;
                case SerializedPropertyType.Vector4: return property.vector4Value;
                case SerializedPropertyType.Quaternion: return property.quaternionValue;
                case SerializedPropertyType.ObjectReference: return property.objectReferenceValue;
                default: throw new InvalidOperationException("unsupported_override_property: " + property.propertyType);
            }
        }
        private static void Write(SerializedProperty property, object value)
        {
            if (property == null) throw new InvalidOperationException("source_property_missing");
            if (property.propertyType == SerializedPropertyType.ObjectReference) { property.objectReferenceValue = value as Object; return; }
            if (value is double number) property.doubleValue = number;
            else if (value is Color color) property.colorValue = color;
            else if (value is Vector2 v2) property.vector2Value = v2;
            else if (value is Vector3 v3) property.vector3Value = v3;
            else if (value is Vector4 v4) property.vector4Value = v4;
            else if (value is Quaternion rotation) property.quaternionValue = rotation;
            else PrefabPropertyOperations.Assign(property, value);
        }
    }
}
