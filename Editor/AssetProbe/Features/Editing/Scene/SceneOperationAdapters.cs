using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    [InitializeOnLoad]
    internal sealed class SceneFieldsAdapter : IAssetOperationAdapter
    {
        private sealed class Edit { internal string Id, Property, Before; internal object Value; }
        private sealed class Plan
        {
            internal List<Edit> Edits = new List<Edit>();
            internal Dictionary<string, string> Baseline = new Dictionary<string, string>(StringComparer.Ordinal);
        }
        static SceneFieldsAdapter() { AssetOperationService.Register(new SceneFieldsAdapter()); AssetOperationService.Register(new SceneSaveAdapter()); }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = "scene_fields", kind = "write", available = true, previewRequired = true,
            label = "所选场景对象字段", schema = AssetExecutionJson.Schema<SceneFieldsParameters>(), parameterType = typeof(SceneFieldsParameters).AssemblyQualifiedName,
            targets = "Explicit objects in loaded saved scenes", effects = "Undo-grouped in-memory edits; existing dirty state retained; no scene save." };
        public IEnumerator Preview(AssetOperationContext context, string json)
        {
            var request = AssetExecutionJson.Read<SceneFieldsParameters>(json);
            ObjectFieldSelection.Validate(request.changes, request.componentType);
            if (request.objectIds == null || request.objectIds.Length == 0 || request.objectIds.Length > 20000 || request.objectIds.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("Explicit saved-scene object IDs required.");
            var targets = new Dictionary<string, Object>(StringComparer.Ordinal);
            foreach (string id in request.objectIds.Distinct(StringComparer.Ordinal))
            {
                Object value = AssetOperationAssets.ResolveSavedSceneObject(id);
                var go = value as GameObject ?? ((Component)value).gameObject;
                string documentFailure = SpriteReplaceService.DocumentAdmissionFailure?.Invoke(go.scene.path);
                if (!string.IsNullOrEmpty(documentFailure)) throw new InvalidOperationException(documentFailure);
                targets[GlobalObjectId.GetGlobalObjectIdSlow(go).ToString()] = go;
                if (request.changes.setBehaviourEnabled)
                {
                    if (value is Behaviour behaviour) targets[GlobalObjectId.GetGlobalObjectIdSlow(behaviour).ToString()] = behaviour;
                    else if (value is GameObject) foreach (var component in go.GetComponents<Behaviour>()) if (component != null) targets[GlobalObjectId.GetGlobalObjectIdSlow(component).ToString()] = component;
                }
            }
            var plan = new Plan();
            foreach (var pair in targets)
            {
                context.Boundary();
                plan.Baseline[pair.Key] = EditorJsonUtility.ToJson(pair.Value);
                foreach (var change in ObjectFieldSelection.Select(pair.Value, request.changes, request.componentType))
                {
                    var property = new SerializedObject(pair.Value).FindProperty(change.Property);
                    string before = PrefabPropertyOperations.Encode(property), after = PrefabPropertyOperations.EncodeValue(change.Value);
                    if (before == after) continue;
                    plan.Edits.Add(new Edit { Id = pair.Key, Property = change.Property, Before = before, Value = change.Value });
                    var go = pair.Value as GameObject ?? ((Component)pair.Value).gameObject;
                    context.AddItem(new AssetOperationItem { itemId = pair.Key + "|" + change.Property, objectId = pair.Key, assetPath = go.scene.path,
                        propertyPath = change.Property, componentType = pair.Value.GetType().FullName, beforeJson = before, afterJson = after });
                }
                yield return null;
            }
            foreach (var edit in plan.Edits.Where(value => value.Property == "m_Name"))
            {
                var go = (GameObject)targets[edit.Id];
                var siblings = go.transform.parent == null ? go.scene.GetRootGameObjects() : go.transform.parent.Cast<Transform>().Select(child => child.gameObject).ToArray();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var sibling in siblings)
                {
                    string id = GlobalObjectId.GetGlobalObjectIdSlow(sibling).ToString();
                    var rename = plan.Edits.FirstOrDefault(value => value.Id == id && value.Property == "m_Name");
                    string name = rename == null ? sibling.name : (string)rename.Value;
                    if (!names.Add(name)) throw new InvalidOperationException("duplicate_name: " + name);
                }
            }
            context.SetProgress(targets.Count, targets.Count); context.CompletePreview(plan);
        }
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan;
            var objects = plan.Baseline.Keys.ToDictionary(id => id, AssetOperationAssets.ResolveSavedSceneObject, StringComparer.Ordinal);
            foreach (var pair in plan.Baseline) if (EditorJsonUtility.ToJson(objects[pair.Key]) != pair.Value) throw new InvalidOperationException("baseline_changed: " + pair.Key);
            Undo.IncrementCurrentGroup(); int group = Undo.GetCurrentGroup(); Undo.SetCurrentGroupName("AssetProbe 场景字段");
            try
            {
                foreach (var edit in plan.Edits)
                {
                    context.Boundary(); var value = AssetOperationAssets.ResolveSavedSceneObject(edit.Id);
                    var go = value as GameObject ?? ((Component)value).gameObject;
                    context.CurrentPath = go.scene.path;
                    string failure = SpriteReplaceService.DocumentAdmissionFailure?.Invoke(go.scene.path);
                    if (!string.IsNullOrEmpty(failure)) throw new InvalidOperationException(failure);
                    var serialized = new SerializedObject(value); var property = serialized.FindProperty(edit.Property);
                    if (PrefabPropertyOperations.Encode(property) != edit.Before) throw new InvalidOperationException("baseline_changed: " + edit.Id);
                    Undo.RecordObject(value, "AssetProbe 场景字段"); context.MarkEffectDispatched();
                    PrefabPropertyOperations.Assign(property, edit.Value); serialized.ApplyModifiedPropertiesWithoutUndo();
                    if (PrefabUtility.IsPartOfPrefabInstance(value)) PrefabUtility.RecordPrefabInstancePropertyModifications(value);
                    EditorSceneManager.MarkSceneDirty(go.scene);
                    context.Boundary();
                    if (PrefabPropertyOperations.Encode(new SerializedObject(value).FindProperty(edit.Property)) != PrefabPropertyOperations.EncodeValue(edit.Value)) throw new InvalidOperationException("verification_failed: " + edit.Id);
                    context.Items.Single(item => item.itemId == edit.Id + "|" + edit.Property).status = "verified"; context.MarkVerified();
                    yield return null;
                }
            }
            finally { if (Undo.GetCurrentGroup() == group) Undo.CollapseUndoOperations(group); }
            context.MarkEffectsVerified();
        }
    }

    internal sealed class SceneSaveAdapter : IAssetOperationAdapter
    {
        private sealed class Plan { internal Scene[] Scenes; internal Dictionary<string, string> Contents; internal Dictionary<string, string> Files; }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = "scene_save", kind = "write", available = true, previewRequired = true,
            label = "保存指定场景", schema = AssetExecutionJson.Schema<SceneSaveParameters>(), parameterType = typeof(SceneSaveParameters).AssemblyQualifiedName,
            targets = "Explicit already-loaded saved scenes", effects = "Save only listed dirty scenes; no save-all, opening, closing or restoration." };
        public IEnumerator Preview(AssetOperationContext context, string json)
        {
            var request = AssetExecutionJson.Read<SceneSaveParameters>(json);
            if (request.scenePaths == null || request.scenePaths.Length == 0 || request.scenePaths.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("Explicit scenePaths required.");
            var scenes = request.scenePaths.Distinct(StringComparer.Ordinal).Select(Resolve).ToArray();
            var task = AssetOperationAssets.HashAsync(scenes.Select(scene => scene.path)); context.WaitFor(task); yield return null;
            var plan = new Plan { Scenes = scenes, Files = task.GetAwaiter().GetResult(), Contents = new Dictionary<string, string>(StringComparer.Ordinal) };
            foreach (var scene in scenes)
            {
                context.Boundary(); plan.Contents.Add(scene.path, Content(scene));
                if (scene.isDirty) context.AddItem(new AssetOperationItem { itemId = scene.path, assetPath = scene.path, beforeJson = "dirty", afterJson = "saved", kind = "effect" });
                yield return null;
            }
            context.CompletePreview(plan);
        }
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan; string[] changed = context.Items.Select(item => item.assetPath).ToArray();
            var check = AssetOperationAssets.HashAsync(plan.Files.Keys, false, changed); context.WaitFor(check); yield return null;
            AssetOperationAssets.RequireSame(plan.Files, check.GetAwaiter().GetResult());
            foreach (var accepted in plan.Scenes)
            {
                var scene = Resolve(accepted.path);
                if (scene != accepted || Content(scene) != plan.Contents[scene.path]) throw new InvalidOperationException("baseline_changed: " + scene.path);
            }
            foreach (var item in context.Items)
            {
                context.Boundary(); var scene = Resolve(item.assetPath); context.CurrentPath = scene.path; AssetOperationAssets.RequireWritable(scene.path);
                if (Content(scene) != plan.Contents[scene.path]) throw new InvalidOperationException("baseline_changed: " + scene.path);
                context.MarkEffectDispatched();
                if (!EditorSceneManager.SaveScene(scene)) throw new InvalidOperationException("scene_save_failed: " + scene.path);
                context.MarkSaved(); context.Boundary();
                if (scene.isDirty || Content(scene) != plan.Contents[scene.path]) throw new InvalidOperationException("scene_save_verification_failed: " + scene.path);
                item.status = "verified"; context.MarkVerified(); yield return null;
            }
            context.MarkEffectsVerified();
        }
        private static Scene Resolve(string path)
        {
            AssetOperationAssets.RequireAssetPath(path);
            var scene = SceneManager.GetSceneByPath(path);
            if (!scene.IsValid() || !scene.isLoaded || string.IsNullOrEmpty(scene.path)) throw new InvalidOperationException("loaded_saved_scene_required: " + path);
            string failure = SpriteReplaceService.DocumentAdmissionFailure?.Invoke(path);
            if (!string.IsNullOrEmpty(failure)) throw new InvalidOperationException(failure);
            return scene;
        }
        private static string Content(Scene scene)
        {
            var values = new List<string>();
            foreach (var root in scene.GetRootGameObjects())
                foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                {
                    values.Add(GlobalObjectId.GetGlobalObjectIdSlow(transform.gameObject) + "=" + EditorJsonUtility.ToJson(transform.gameObject));
                    foreach (var component in transform.GetComponents<Component>()) values.Add(component == null ? "missing" : GlobalObjectId.GetGlobalObjectIdSlow(component) + "=" + EditorJsonUtility.ToJson(component));
                }
            return string.Join("\n", values);
        }
    }
}
