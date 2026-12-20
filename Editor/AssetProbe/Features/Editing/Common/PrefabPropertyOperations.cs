using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class PrefabPropertyValue
    {
        internal string Property;
        internal object Value;
    }
    internal static class PrefabPropertyOperations
    {
        private sealed class Edit
        {
            internal string Id, Path, ObjectId, Property, Before;
            internal object Value;
            internal bool IsOverride;
            internal bool InitializesSpriteRenderer;
        }
        private sealed class Plan
        {
            internal string[] Paths;
            internal Dictionary<string, string> Baseline;
            internal List<Edit> Edits = new List<Edit>();
        }
        internal static string ItemId(string path, string objectId, string property) => path + "|" + objectId + "|" + property;
        internal static Object Owner(Object value, string path, string propertyPath, out bool isOverride)
        {
            Object current = AssetOperationAssets.PersistentPrefabObject(value, path);
            var seen = new HashSet<int>();
            while (current != null && seen.Add(current.GetInstanceID()))
            {
                var property = new SerializedObject(current).FindProperty(propertyPath);
                if (property == null) throw new InvalidOperationException("source_field_missing: " + propertyPath);
                isOverride = property.prefabOverride;
                if (isOverride) return current;
                var source = PrefabUtility.GetCorrespondingObjectFromSource(current);
                if (source == null || source == current) return current;
                current = source;
            }
            throw new InvalidOperationException("identity_ambiguous: Prefab source cycle.");
        }
        internal static IEnumerable<Object> Objects(GameObject root, bool includeInactive)
        {
            foreach (var transform in root.GetComponentsInChildren<Transform>(includeInactive))
            {
                yield return transform.gameObject;
                foreach (var component in transform.GetComponents<Component>())
                {
                    if (component == null) throw new InvalidOperationException("scope_incomplete: Missing Script " + transform.name);
                    yield return component;
                }
            }
        }
        internal static IEnumerator Preview(AssetOperationContext context, AssetEditingScope scope,
            Func<Object, string, IEnumerable<PrefabPropertyValue>> select, IEnumerable<Object> extraAssets = null)
        {
            var plan = new Plan { Paths = AssetOperationAssets.Expand(scope.paths, scope.recursive, path => path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) };
            var paths = new HashSet<string>(plan.Paths, StringComparer.Ordinal);
            var selected = scope.selectedItemIds == null ? null : new HashSet<string>(scope.selectedItemIds, StringComparer.Ordinal);
            var dependencies = new HashSet<string>(plan.Paths, StringComparer.Ordinal);
            foreach (string path in plan.Paths)
            {
                foreach (string dependency in AssetDatabase.GetDependencies(path, true))
                    if ((dependency.StartsWith("Assets/", StringComparison.Ordinal) || dependency.StartsWith("Packages/", StringComparison.Ordinal)) && !AssetDatabase.IsValidFolder(dependency)) dependencies.Add(dependency);
                yield return null;
            }
            foreach (var value in extraAssets ?? Array.Empty<Object>()) if (value != null) dependencies.Add(AssetDatabase.GetAssetPath(value));
            var initial = AssetOperationAssets.HashAsync(dependencies); context.WaitFor(initial); yield return null;
            plan.Baseline = initial.GetAwaiter().GetResult();
            GameObject root = null;
            context.ObserveResources(() => root != null);
            var direct = new Dictionary<string, Edit>(StringComparer.Ordinal);
            var rowIds = new HashSet<string>(StringComparer.Ordinal);
            int inspected = 0;
            foreach (string path in plan.Paths)
            {
                context.Boundary(); context.CurrentPath = path; AssetOperationAssets.RequireClean(path);
                root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    foreach (var value in Objects(root, scope.includeInactive))
                    {
                        yield return null; context.Boundary();
                        foreach (var change in select(value, path) ?? Array.Empty<PrefabPropertyValue>())
                        {
                            var property = new SerializedObject(value).FindProperty(change.Property);
                            if (property == null) throw new InvalidOperationException("unsupported_field: " + change.Property);
                            string before = Encode(property);
                            string desired = EncodeValue(change.Value);
                            if (before == desired) continue;
                            string key = AssetOperationAssets.PrefabObjectId(value, path);
                            string id = ItemId(path, key, change.Property);
                            Object owner = Owner(value, path, change.Property, out bool isOverride);
                            string ownerPath = AssetDatabase.GetAssetPath(owner);
                            string ownerKey = AssetOperationAssets.PrefabObjectId(owner, ownerPath);
                            string ownerId = ItemId(ownerPath, ownerKey, change.Property);
                            bool local = id == ownerId;
                            bool permitted = paths.Contains(ownerPath);
                            bool chosen = selected == null || selected.Contains(ownerId);
                            bool initializes = SpriteAssignmentFields.WillInitialize(owner, change.Property, change.Value);
                            if (rowIds.Add(id)) context.AddItem(new AssetOperationItem { itemId = id, assetPath = path, objectId = key,
                                componentType = value.GetType().FullName, propertyPath = change.Property, sourceAssetPath = ownerPath,
                                kind = !permitted ? "blocked" : local ? "direct" : "inherited", selected = permitted ? chosen : selected == null,
                                beforeJson = before, afterJson = desired, reason = !permitted ? "blocked_by_scope" : initializes ? SpriteAssignmentFields.InitializationEffect : null });
                            if (!permitted) continue;
                            if (direct.TryGetValue(ownerId, out var prior))
                            { if (EncodeValue(prior.Value) != desired) throw new InvalidOperationException("mapping_conflict: " + ownerId); continue; }
                            var ownedProperty = new SerializedObject(owner).FindProperty(change.Property);
                            var edit = new Edit { Id = ownerId, Path = ownerPath, ObjectId = ownerKey, Property = change.Property,
                                Before = Encode(ownedProperty), Value = change.Value, IsOverride = isOverride, InitializesSpriteRenderer = initializes };
                            direct.Add(ownerId, edit);
                            if (rowIds.Add(ownerId)) context.AddItem(new AssetOperationItem { itemId = ownerId, assetPath = ownerPath, objectId = ownerKey,
                                componentType = owner.GetType().FullName, propertyPath = change.Property, sourceAssetPath = ownerPath,
                                beforeJson = edit.Before, afterJson = desired, selected = chosen, reason = initializes ? SpriteAssignmentFields.InitializationEffect : null });
                        }
                    }
                }
                finally { context.ReleaseOwned(() => { PrefabUtility.UnloadPrefabContents(root); root = null; AssetOperationAssets.ClearPrefabIdentity(); }); }
                context.SetProgress(++inspected, plan.Paths.Length);
            }
            if (selected != null && selected.Except(direct.Keys).Any()) throw new ArgumentException("selection_invalid: 当前预览不存在此直接写入项。");
            plan.Edits = direct.Values.Where(edit => selected == null || selected.Contains(edit.Id)).ToList();
            // Naming collisions are a preview error, including two selected siblings receiving one name.
            foreach (var group in plan.Edits.Where(edit => edit.Property == "m_Name").GroupBy(edit => edit.Path))
            {
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(group.Key);
                var renamed = group.ToDictionary(edit => edit.ObjectId, edit => (string)edit.Value, StringComparer.Ordinal);
                string rootId = AssetOperationAssets.PrefabObjectId(asset, group.Key);
                if (renamed.TryGetValue(rootId, out string rootName) && rootName != System.IO.Path.GetFileNameWithoutExtension(group.Key))
                    throw new InvalidOperationException("prefab_root_name_requires_asset_move: " + group.Key);
                foreach (var parent in asset.GetComponentsInChildren<Transform>(true))
                {
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    foreach (Transform child in parent)
                    {
                        string childId = AssetOperationAssets.PrefabObjectId(child.gameObject, group.Key);
                        string name = renamed.TryGetValue(childId, out string newName) ? newName : child.name;
                        if (!names.Add(name)) throw new InvalidOperationException("duplicate_name: " + group.Key + " / " + name);
                    }
                }
            }
            plan.Paths = SpriteReplaceService.Order(plan.Paths);
            var final = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false); context.WaitFor(final); yield return null;
            AssetOperationAssets.RequireSame(plan.Baseline, final.GetAwaiter().GetResult());
            context.CompletePreview(plan);
        }

        internal static IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan;
            var writes = new HashSet<string>(plan.Edits.Select(edit => edit.Path), StringComparer.Ordinal);
            var check = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false, writes); context.WaitFor(check); yield return null;
            AssetOperationAssets.RequireSame(plan.Baseline, check.GetAwaiter().GetResult());
            GameObject root = null; context.ObserveResources(() => root != null);
            foreach (string path in plan.Paths)
            {
                Edit[] edits = plan.Edits.Where(edit => edit.Path == path).ToArray();
                if (edits.Length == 0) continue;
                context.Boundary(); context.CurrentPath = path; AssetOperationAssets.RequireClean(path); AssetOperationAssets.RequireWritable(path);
                var beforeRead = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false, writes); context.WaitFor(beforeRead); yield return null;
                AssetOperationAssets.RequireSame(plan.Baseline, beforeRead.GetAwaiter().GetResult());
                root = PrefabUtility.LoadPrefabContents(path);
                Dictionary<string, string> expected;
                try
                {
                    var omissions = edits.GroupBy(edit => edit.ObjectId).ToDictionary(group => group.Key, group => new HashSet<string>(group.Select(edit => edit.Property), StringComparer.Ordinal), StringComparer.Ordinal);
                    var untouched = Snapshot(root, path, omissions);
                    foreach (var edit in edits.Where(edit => edit.InitializesSpriteRenderer)) SpriteAssignmentFields.IncludeInitialization(untouched, edit.ObjectId);
                    foreach (var edit in edits)
                    {
                        context.Boundary();
                        var value = AssetOperationAssets.FindPrefabObject(root, path, edit.ObjectId);
                        if (SpriteAssignmentFields.WillInitialize(value, edit.Property, edit.Value) != edit.InitializesSpriteRenderer) throw new InvalidOperationException("baseline_changed: SpriteRenderer initialization state");
                        var spriteFields = SpriteAssignmentFields.Capture(value, edit.Property, edit.InitializesSpriteRenderer);
                        var serialized = new SerializedObject(value); var property = serialized.FindProperty(edit.Property);
                        if (property == null || Encode(property) != edit.Before) throw new InvalidOperationException("baseline_changed: " + edit.Id);
                        Object owner = Owner(value, path, edit.Property, out bool isOverride);
                        if (AssetDatabase.GetAssetPath(owner) != path || isOverride != edit.IsOverride) throw new InvalidOperationException("baseline_changed: ownership " + edit.Id);
                        var instance = edit.IsOverride ? PrefabUtility.GetNearestPrefabInstanceRoot(value) : null;
                        PropertyModification[] mods = instance == null ? null : PrefabUtility.GetPropertyModifications(instance);
                        Object source = PrefabUtility.GetCorrespondingObjectFromSource(value);
                        PropertyModification preserved = null;
                        if (edit.IsOverride)
                        {
                            preserved = (mods ?? Array.Empty<PropertyModification>()).SingleOrDefault(mod => mod.target == source && mod.propertyPath == edit.Property);
                            if (preserved == null) throw new InvalidOperationException("override_preservation_unsupported: " + edit.Id);
                        }
                        Assign(property, edit.Value); serialized.ApplyModifiedPropertiesWithoutUndo();
                        if (preserved != null)
                        {
                            if (edit.Value is Object reference) { preserved.objectReference = reference; preserved.value = null; }
                            else { preserved.objectReference = null; preserved.value = ModificationValue(edit.Value); }
                            PrefabUtility.SetPropertyModifications(instance, mods);
                        }
                        spriteFields?.CompleteAssignment();
                        yield return null;
                    }
                    Equal(untouched, Snapshot(root, path, omissions), "non_target_field_changed: " + path);
                    expected = Snapshot(root, path, null);
                    var preSave = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false, writes); context.WaitFor(preSave); yield return null;
                    AssetOperationAssets.RequireSame(plan.Baseline, preSave.GetAwaiter().GetResult());
                    context.Boundary(); AssetOperationAssets.RequireClean(path); AssetOperationAssets.RequireWritable(path);
                    context.MarkEffectDispatched();
                    PrefabUtility.SaveAsPrefabAsset(root, path, out bool success);
                    if (!success) throw new InvalidOperationException("save_failed: " + path);
                    context.MarkSaved();
                }
                finally { context.ReleaseOwned(() => { PrefabUtility.UnloadPrefabContents(root); root = null; AssetOperationAssets.ClearPrefabIdentity(); }); }
                yield return null; context.Boundary();
                root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    Equal(expected, Snapshot(root, path, null), "verification_failed: " + path);
                    foreach (var edit in edits)
                    {
                        var value = AssetOperationAssets.FindPrefabObject(root, path, edit.ObjectId);
                        Owner(value, path, edit.Property, out bool isOverride);
                        if (isOverride != edit.IsOverride) throw new InvalidOperationException("verification_failed: override " + edit.Id);
                        context.Items.Single(row => row.itemId == edit.Id).status = "verified";
                    }
                    context.MarkVerified();
                }
                finally { context.ReleaseOwned(() => { PrefabUtility.UnloadPrefabContents(root); root = null; AssetOperationAssets.ClearPrefabIdentity(); }); }
                var saved = AssetOperationAssets.HashAsync(new[] { path }); context.WaitFor(saved); yield return null;
                foreach (var pair in saved.GetAwaiter().GetResult()) plan.Baseline[pair.Key] = pair.Value;
            }
            foreach (var group in context.Items.Where(item => item.kind == "inherited" && item.selected).GroupBy(item => item.assetPath))
            {
                context.Boundary(); root = PrefabUtility.LoadPrefabContents(group.Key);
                try
                {
                    foreach (var row in group)
                    {
                        var value = AssetOperationAssets.FindPrefabObject(root, group.Key, row.objectId);
                        if (Encode(new SerializedObject(value).FindProperty(row.propertyPath)) != row.afterJson) throw new InvalidOperationException("verification_failed: inheritance " + row.itemId);
                        row.status = "verified";
                    }
                }
                finally { context.ReleaseOwned(() => { PrefabUtility.UnloadPrefabContents(root); root = null; AssetOperationAssets.ClearPrefabIdentity(); }); }
                yield return null;
            }
            var final = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false); context.WaitFor(final); yield return null;
            AssetOperationAssets.RequireSame(plan.Baseline, final.GetAwaiter().GetResult()); context.MarkEffectsVerified();
        }
        internal static string Encode(SerializedProperty property)
        {
            if (property == null) throw new InvalidOperationException("property_missing");
            switch (property.propertyType)
            {
                case SerializedPropertyType.ObjectReference: return EncodeValue(property.objectReferenceValue);
                case SerializedPropertyType.Boolean: return EncodeValue(property.boolValue);
                case SerializedPropertyType.Integer: case SerializedPropertyType.Enum: return EncodeValue(property.intValue);
                case SerializedPropertyType.String: return EncodeValue(property.stringValue);
                default: throw new InvalidOperationException("unsupported_property_type: " + property.propertyType);
            }
        }
        internal static string EncodeValue(object value)
        {
            if (value is Object reference) return "ref:" + AssetOperationAssets.ReferenceKey(reference);
            if (value == null) return "ref:null";
            if (value is bool flag) return "bool:" + flag;
            if (value is int number) return "int:" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (value is string text) return "string:" + text;
            throw new ArgumentException("Unsupported typed field value.");
        }
        internal static void Assign(SerializedProperty property, object value)
        {
            if (value is Object reference && property.propertyType == SerializedPropertyType.ObjectReference) property.objectReferenceValue = reference;
            else if (value is bool flag && property.propertyType == SerializedPropertyType.Boolean) property.boolValue = flag;
            else if (value is int number && (property.propertyType == SerializedPropertyType.Integer || property.propertyType == SerializedPropertyType.Enum)) property.intValue = number;
            else if (value is string text && property.propertyType == SerializedPropertyType.String) property.stringValue = text;
            else throw new InvalidOperationException("field_type_mismatch: " + property.propertyPath);
        }
        private static string ModificationValue(object value) => value is bool flag ? flag ? "1" : "0" : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
        internal static Dictionary<string, string> Snapshot(GameObject root, string path, Dictionary<string, HashSet<string>> omissions)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var value in Objects(root, true))
            {
                string key = AssetOperationAssets.PrefabObjectId(value, path);
                var iterator = new SerializedObject(value).GetIterator();
                HashSet<string> omitted = null; omissions?.TryGetValue(key, out omitted);
                var fields = new List<string> { value.GetType().AssemblyQualifiedName };
                bool enterChildren = true;
                while (iterator.Next(enterChildren))
                {
                    enterChildren = iterator.propertyType == SerializedPropertyType.Generic || iterator.propertyType == SerializedPropertyType.ManagedReference;
                    if (iterator.propertyPath == "m_CorrespondingSourceObject" || iterator.propertyPath == "m_PrefabInstance" || iterator.propertyPath == "m_PrefabAsset" ||
                        (omitted?.Contains(iterator.propertyPath) ?? false)) { enterChildren = false; continue; }
                    if (iterator.propertyType == SerializedPropertyType.Generic) continue;
                    string text;
                    if (iterator.propertyType == SerializedPropertyType.ObjectReference)
                    {
                        var reference = iterator.objectReferenceValue;
                        text = reference == null ? iterator.objectReferenceInstanceIDValue == 0 ? "null" : "missing" :
                            EditorUtility.IsPersistent(reference) ? GlobalObjectId.GetGlobalObjectIdSlow(reference).ToString() : AssetOperationAssets.PrefabObjectId(reference, path);
                    }
                    else text = AssetSerializedValues.ReadLeaf(iterator);
                    fields.Add(iterator.propertyPath + "=" + text);
                }
                result.Add(key, string.Join("\n", fields));
            }
            return result;
        }
        private static void Equal(Dictionary<string, string> expected, Dictionary<string, string> actual, string error)
            => AssetSerializedValues.RequireEqualSnapshots(expected, actual, error);
    }
}
