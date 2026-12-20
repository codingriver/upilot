using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    [InitializeOnLoad]
    internal sealed class SceneReferenceReplaceAdapter : IAssetOperationAdapter
    {
        private sealed class Edit { internal string Id, Property, Before; internal AssetObjectReference Target; internal bool InitializesSpriteRenderer; }
        private sealed class Plan
        {
            internal string Provider;
            internal readonly Dictionary<string, Object> Objects = new Dictionary<string, Object>(StringComparer.Ordinal);
            internal readonly List<Edit> Edits = new List<Edit>();
            internal Dictionary<string, string> Fields, Overrides, Files;
        }
        static SceneReferenceReplaceAdapter() => AssetOperationService.Register(new SceneReferenceReplaceAdapter());
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = "scene_reference_replace", label = "所选场景对象精确引用替换", kind = "write", available = true,
            previewRequired = true, schema = AssetExecutionJson.Schema<SceneReferenceReplaceParameters>(), parameterType = typeof(SceneReferenceReplaceParameters).AssemblyQualifiedName,
            targets = "Explicit GameObjects/components in loaded saved scenes; GameObjects expand only their own components",
            effects = "Original-value mapping once, Undo-grouped memory edits. Built-in fields: sprite=SpriteRenderer/Image.m_Sprite; material=Renderer.m_Materials[] and Image/Text.m_Material; texture=RawImage.m_Texture; font=Text.m_FontData.m_Font; tmp_font=TMP_Text.m_fontAsset. Explicit registered providers may add fields.",
            limitation = "Preserves unrelated fields and Prefab overrides. Optional UI/TMP fields require their installed providers/types. No automatic scene save, descendant expansion, missing-reference guessing or retry. Unity built-in dependencies have reference-identity evidence only, not physical file hashes; real Assets/Packages files remain strictly checked. Use scene_save separately." };

        public IEnumerator Preview(AssetOperationContext context, string json)
        {
            var request = AssetExecutionJson.Read<SceneReferenceReplaceParameters>(json);
            if (request.objectIds == null || request.objectIds.Length == 0 || request.objectIds.Length > 20000 || request.objectIds.Any(string.IsNullOrWhiteSpace) || request.objectIds.Distinct(StringComparer.Ordinal).Count() != request.objectIds.Length)
                throw new ArgumentException("Explicit saved-scene object IDs required.");
            var provider = Provider(request.fieldAdapter);
            if (request.mappings == null || request.mappings.Length == 0 || request.mappings.Length > 1024) throw new ArgumentException("Provide 1..1024 explicit reference mappings.");
            var mappings = new Dictionary<string, AssetObjectReference>(StringComparer.Ordinal);
            var files = new HashSet<string>(StringComparer.Ordinal);
            var builtins = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mapping in request.mappings)
            {
                if (mapping == null) throw new ArgumentException("Mapping cannot be null.");
                var source = AssetOperationAssets.Resolve(mapping.source); var target = AssetOperationAssets.Resolve(mapping.target);
                if (!provider.Accepts(source) || !provider.Accepts(target)) throw new ArgumentException("reference_type_mismatch: " + request.fieldAdapter);
                string key = AssetOperationAssets.ReferenceKey(source);
                if (mappings.ContainsKey(key)) throw new ArgumentException("duplicate_source_mapping: " + key);
                mappings.Add(key, AssetOperationAssets.Reference(target)); AddDependency(AssetDatabase.GetAssetPath(source), files, builtins); AddDependency(AssetDatabase.GetAssetPath(target), files, builtins);
            }
            HashSet<string> selected = request.propertyPaths == null ? null : new HashSet<string>(request.propertyPaths, StringComparer.Ordinal);
            if (selected != null && (selected.Count != request.propertyPaths.Length || selected.Any(string.IsNullOrWhiteSpace))) throw new ArgumentException("Explicit unique property paths required.");
            var observed = new HashSet<string>(StringComparer.Ordinal);
            var components = new Dictionary<string, Component>(StringComparer.Ordinal);
            var plan = new Plan { Provider = request.fieldAdapter };
            foreach (string id in request.objectIds.Distinct(StringComparer.Ordinal))
            {
                context.Boundary(); var value = AssetOperationAssets.ResolveSavedSceneObject(id);
                var go = value as GameObject ?? ((Component)value).gameObject;
                RequireDocument(go.scene.path); files.Add(go.scene.path);
                foreach (string path in AssetDatabase.GetDependencies(go.scene.path, true))
                    if (!AssetDatabase.IsValidFolder(path)) AddDependency(path, files, builtins);
                var all = go.GetComponents<Component>();
                if (all.Any(component => component == null)) throw new InvalidOperationException("missing_script_requires_separate_operation");
                plan.Objects[Id(go)] = go;
                foreach (var component in all) plan.Objects[Id(component)] = component;
                foreach (var component in value is Component exact ? new[] { exact } : all) components[Id(component)] = component;
            }
            plan.Fields = Snapshot(plan); plan.Overrides = OverrideSnapshot(plan);
            var hash = AssetOperationAssets.HashAsync(files); context.WaitFor(hash); yield return null; plan.Files = hash.GetAwaiter().GetResult();
            foreach (var pair in components)
            {
                context.Boundary(); RequireDocument(pair.Value.gameObject.scene.path);
                foreach (string path in provider.Properties(pair.Value).Distinct(StringComparer.Ordinal))
                {
                    if (selected != null && !selected.Contains(path)) continue;
                    observed.Add(path);
                    var property = new SerializedObject(pair.Value).FindProperty(path);
                    if (property == null || property.propertyType != SerializedPropertyType.ObjectReference || path == "m_Script") throw new InvalidOperationException("unsupported_reference_field: " + path);
                    var original = property.objectReferenceValue;
                    if (original == null || !EditorUtility.IsPersistent(original) || !mappings.TryGetValue(AssetOperationAssets.ReferenceKey(original), out var target)) continue;
                    if (AssetOperationAssets.ReferenceKey(original) == target.guid + ":" + target.localFileId) continue;
                    string before = Reference(original), after = Reference(AssetOperationAssets.Resolve(target));
                    bool initializes = SpriteAssignmentFields.WillInitialize(pair.Value, path, AssetOperationAssets.Resolve(target));
                    plan.Edits.Add(new Edit { Id = pair.Key, Property = path, Before = before, Target = target, InitializesSpriteRenderer = initializes });
                    context.AddItem(new AssetOperationItem { itemId = pair.Key + "|" + path, assetPath = pair.Value.gameObject.scene.path, objectId = pair.Key,
                        componentType = pair.Value.GetType().FullName, propertyPath = path, beforeJson = before, afterJson = after,
                        reason = (initializes ? SpriteAssignmentFields.InitializationEffect + "; " : "") +
                            (builtins.Count == 0 ? "" : "builtin_dependencies_reference_identity_only: " + string.Join(",", builtins.OrderBy(value => value, StringComparer.Ordinal))) });
                }
                yield return null;
            }
            if (selected != null && selected.Except(observed).Any()) throw new InvalidOperationException("explicit_field_not_covered: " + selected.Except(observed).First());
            var final = AssetOperationAssets.HashAsync(plan.Files.Keys, false); context.WaitFor(final); yield return null;
            AssetOperationAssets.RequireSame(plan.Files, final.GetAwaiter().GetResult());
            RequireSnapshots(plan, plan.Fields, plan.Overrides);
            context.CompletePreview(plan);
        }

        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan; Provider(plan.Provider);
            var expected = plan.Fields; var expectedOverrides = plan.Overrides;
            Undo.IncrementCurrentGroup(); int undoGroup = Undo.GetCurrentGroup(); Undo.SetCurrentGroupName("AssetProbe 场景引用替换");
            try
            {
                foreach (var group in plan.Edits.GroupBy(edit => edit.Id))
                {
                    var hash = AssetOperationAssets.HashAsync(plan.Files.Keys, false); context.WaitFor(hash); yield return null;
                    AssetOperationAssets.RequireSame(plan.Files, hash.GetAwaiter().GetResult()); context.Boundary();
                    RequireSnapshots(plan, expected, expectedOverrides);
                    var value = (Component)Resolve(plan, group.Key); context.CurrentPath = value.gameObject.scene.path; RequireDocument(context.CurrentPath);
                    var fields = new HashSet<string>(group.Select(edit => edit.Property), StringComparer.Ordinal);
                    bool initializes = group.Any(edit => edit.InitializesSpriteRenderer);
                    var spriteFields = SpriteAssignmentFields.Capture(value, fields, initializes);
                    var untouched = Snapshot(plan, group.Key, fields);
                    if (initializes) SpriteAssignmentFields.IncludeInitialization(untouched, group.Key);
                    var untouchedOverrides = OverrideSnapshot(plan, value, fields);
                    var instance = PrefabUtility.GetNearestPrefabInstanceRoot(value);
                    var source = PrefabUtility.GetCorrespondingObjectFromSource(value);
                    var retained = (instance == null ? Array.Empty<PropertyModification>() : PrefabUtility.GetPropertyModifications(instance) ?? Array.Empty<PropertyModification>())
                        .Where(mod => mod.target == source && fields.Contains(mod.propertyPath))
                        .Select(mod => new PropertyModification { target = mod.target, propertyPath = mod.propertyPath, value = mod.value, objectReference = mod.objectReference }).ToArray();
                    var serialized = new SerializedObject(value);
                    var targets = group.ToDictionary(edit => edit.Property, edit => AssetOperationAssets.Resolve(edit.Target), StringComparer.Ordinal);
                    foreach (var edit in group)
                    {
                        var property = serialized.FindProperty(edit.Property);
                        if (SpriteAssignmentFields.WillInitialize(value, edit.Property, targets[edit.Property]) != edit.InitializesSpriteRenderer) throw new InvalidOperationException("baseline_changed: SpriteRenderer initialization state");
                        if (property == null || property.propertyType != SerializedPropertyType.ObjectReference || Reference(property.objectReferenceValue) != edit.Before)
                            throw new InvalidOperationException("baseline_changed: " + edit.Id + "|" + edit.Property);
                    }
                    context.Boundary(); RequireDocument(context.CurrentPath); Undo.RecordObject(value, "AssetProbe 场景引用替换"); context.MarkEffectDispatched();
                    foreach (var edit in group) serialized.FindProperty(edit.Property).objectReferenceValue = targets[edit.Property];
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                    if (instance != null)
                    {
                        PrefabUtility.RecordPrefabInstancePropertyModifications(value);
                        if (retained.Length != 0)
                        {
                            var mods = (PrefabUtility.GetPropertyModifications(instance) ?? Array.Empty<PropertyModification>()).ToList();
                            foreach (var mod in retained)
                            {
                                mod.value = null; mod.objectReference = targets[mod.propertyPath];
                                mods.RemoveAll(current => current.target == mod.target && current.propertyPath == mod.propertyPath); mods.Add(mod);
                            }
                            PrefabUtility.SetPropertyModifications(instance, mods.ToArray());
                        }
                    }
                    spriteFields?.CompleteAssignment();
                    EditorSceneManager.MarkSceneDirty(value.gameObject.scene); context.Boundary();
                    AssetSerializedValues.RequireEqualSnapshots(untouched, Snapshot(plan, group.Key, fields), "non_target_field_changed");
                    AssetSerializedValues.RequireEqualSnapshots(untouchedOverrides, OverrideSnapshot(plan, value, fields), "non_target_override_changed");
                    foreach (var edit in group)
                    {
                        var property = new SerializedObject(value).FindProperty(edit.Property);
                        if (Reference(property.objectReferenceValue) != Reference(targets[edit.Property])) throw new InvalidOperationException("verification_failed: " + edit.Id + "|" + edit.Property);
                        if (retained.Any(mod => mod.propertyPath == edit.Property) && !property.prefabOverride) throw new InvalidOperationException("verification_failed: existing_override_removed " + edit.Property);
                        context.Items.Single(item => item.itemId == edit.Id + "|" + edit.Property).status = "verified"; context.MarkVerified();
                    }
                    expected = Snapshot(plan); expectedOverrides = OverrideSnapshot(plan); yield return null;
                }
                var final = AssetOperationAssets.HashAsync(plan.Files.Keys, false); context.WaitFor(final); yield return null;
                AssetOperationAssets.RequireSame(plan.Files, final.GetAwaiter().GetResult()); context.Boundary(); RequireSnapshots(plan, expected, expectedOverrides);
                context.MarkEffectsVerified();
            }
            finally { if (Undo.GetCurrentGroup() == undoGroup) Undo.CollapseUndoOperations(undoGroup); }
        }
        private static IAssetReferenceFieldProvider Provider(string id)
        {
            var provider = AssetReferenceFieldProviders.Get(id);
            if (!provider.Available) throw new InvalidOperationException("reference_adapter_unavailable: " + provider.UnavailableReason);
            return provider;
        }
        private static void AddDependency(string path, HashSet<string> files, HashSet<string> builtins)
        {
            if (path != null && (path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal)))
            { files.Add(path); return; }
            if (string.Equals(path, "Resources/unity_builtin_extra", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "Library/unity default resources", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "Library/unity editor resources", StringComparison.OrdinalIgnoreCase))
            { builtins.Add(path); return; }
            throw new InvalidOperationException("dependency_file_scope_unknown: " + path);
        }
        private static string Id(Object value) => GlobalObjectId.GetGlobalObjectIdSlow(value).ToString();
        private static string Reference(Object value) => value == null ? "null" : Id(value) + (EditorUtility.IsPersistent(value) ? "" : "#" + value.GetInstanceID());
        private static Object Resolve(Plan plan, string id)
        {
            var current = AssetOperationAssets.ResolveSavedSceneObject(id);
            if (current != plan.Objects[id]) throw new InvalidOperationException("scene_object_replaced: " + id);
            var go = current as GameObject ?? ((Component)current).gameObject; RequireDocument(go.scene.path); return current;
        }
        private static void RequireDocument(string path)
        {
            string failure = SpriteReplaceService.DocumentAdmissionFailure?.Invoke(path);
            if (!string.IsNullOrEmpty(failure)) throw new InvalidOperationException(failure);
        }
        private static void RequireSnapshots(Plan plan, Dictionary<string, string> fields, Dictionary<string, string> overrides)
        {
            AssetSerializedValues.RequireEqualSnapshots(fields, Snapshot(plan), "baseline_changed: scene_fields");
            AssetSerializedValues.RequireEqualSnapshots(overrides, OverrideSnapshot(plan), "baseline_changed: scene_overrides");
        }
        private static Dictionary<string, string> Snapshot(Plan plan, string omittedObject = null, HashSet<string> omittedFields = null)
        {
            var snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in plan.Objects)
            {
                var value = Resolve(plan, pair.Key); var property = new SerializedObject(value).GetIterator();
                var fields = new List<string> { value.GetType().AssemblyQualifiedName }; bool enter = true;
                while (property.Next(enter))
                {
                    enter = property.propertyType == SerializedPropertyType.Generic || property.propertyType == SerializedPropertyType.ManagedReference;
                    if (pair.Key == omittedObject && omittedFields.Contains(property.propertyPath)) { enter = false; continue; }
                    if (property.propertyType == SerializedPropertyType.Generic) continue;
                    fields.Add(property.propertyPath + "=" + (property.propertyType == SerializedPropertyType.ObjectReference ?
                        property.objectReferenceValue == null && property.objectReferenceInstanceIDValue != 0 ? "missing:" + property.objectReferenceInstanceIDValue : Reference(property.objectReferenceValue) : AssetSerializedValues.ReadLeaf(property)));
                }
                snapshot.Add(pair.Key, string.Join("\n", fields));
            }
            return snapshot;
        }
        private static Dictionary<string, string> OverrideSnapshot(Plan plan, Component omitted = null, HashSet<string> fields = null)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var omittedSource = omitted == null ? null : PrefabUtility.GetCorrespondingObjectFromSource(omitted);
            var omittedRoot = omitted == null ? null : PrefabUtility.GetNearestPrefabInstanceRoot(omitted);
            foreach (var value in plan.Objects.Values)
            {
                var root = PrefabUtility.GetNearestPrefabInstanceRoot(value); if (root == null || result.ContainsKey(Id(root))) continue;
                var mods = (PrefabUtility.GetPropertyModifications(root) ?? Array.Empty<PropertyModification>())
                    .Where(mod => root != omittedRoot || mod.target != omittedSource || !fields.Contains(mod.propertyPath))
                    .Select(mod => Reference(mod.target) + "|" + mod.propertyPath + "=" + mod.value + "|" + Reference(mod.objectReference)).OrderBy(text => text, StringComparer.Ordinal);
                result.Add(Id(root), string.Join("\n", mods));
            }
            return result;
        }
    }
}
