using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    [InitializeOnLoad]
    internal sealed class ComponentEditAdapter : IAssetOperationAdapter
    {
        private sealed class Target
        {
            internal string Path, ObjectId, GameObjectId, Snapshot;
            internal string[] ComponentIds;
            internal int ExactTypeCount;
        }
        private sealed class Plan
        {
            internal string Scope, Action;
            internal Type Type;
            internal List<Target> Targets = new List<Target>();
            internal Dictionary<string, string> Baseline;
        }
        static ComponentEditAdapter() { AssetOperationService.Register(new ComponentEditAdapter()); }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = "component_edit", kind = "write", available = true, previewRequired = true,
            label = "明确类型组件增删", schema = AssetExecutionJson.Schema<ComponentEditParameters>(), parameterType = typeof(ComponentEditParameters).AssemblyQualifiedName,
            targets = "Explicit locally owned Prefab GameObjects/components or saved-scene objects", effects = "Add/remove exactly one declared component; block implicit dependency changes and known serialized incoming references. Scene uses Undo without save.",
            limitation = "Inherited Prefab components require selecting their source; runtime/dynamic references are not inferred. Unreadable external reference evidence blocks removal." };
        public IEnumerator Preview(AssetOperationContext context, string json)
        {
            var request = AssetExecutionJson.Read<ComponentEditParameters>(json);
            if (request.scope != "prefab" && request.scope != "scene" || request.action != "add" && request.action != "remove") throw new ArgumentException("Explicit scope prefab|scene and action add|remove required.");
            if (request.targets == null || request.targets.Length == 0 || request.targets.Length > 20000) throw new ArgumentException("Explicit component targets required.");
            Type type = ObjectFieldSelection.ResolveType(request.componentType, typeof(Component));
            if (typeof(Transform).IsAssignableFrom(type)) throw new InvalidOperationException("Transform structural replacement is unsupported.");
            var plan = new Plan { Scope = request.scope, Action = request.action, Type = type };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var input in request.targets)
            {
                context.Boundary();
                if (input == null || string.IsNullOrEmpty(input.objectId)) throw new ArgumentException("Explicit objectId required.");
                Object value;
                if (request.scope == "prefab")
                {
                    AssetOperationAssets.RequireClean(input.assetPath);
                    var asset = AssetDatabase.LoadAssetAtPath<GameObject>(input.assetPath);
                    if (asset == null || !input.assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Prefab target required.");
                    value = AssetOperationAssets.FindPrefabObject(asset, input.assetPath, input.objectId);
                    var source = PrefabUtility.GetCorrespondingObjectFromSource(value);
                    if (source != null && AssetDatabase.GetAssetPath(source) != input.assetPath) throw new InvalidOperationException("component_source_target_required: " + input.objectId);
                }
                else value = AssetOperationAssets.ResolveSavedSceneObject(input.objectId);
                var go = value as GameObject ?? (value as Component)?.gameObject;
                if (go == null) throw new ArgumentException("Component target must identify a GameObject or Component.");
                string path = request.scope == "prefab" ? input.assetPath : go.scene.path;
                if (request.scope == "scene" && !string.IsNullOrEmpty(input.assetPath) && input.assetPath != path) throw new ArgumentException("Scene target path mismatch.");
                if (request.scope == "scene") RequireSceneDocumentAvailable(path);
                Component removing = request.action == "remove" ? RemovalTarget(value, type) : null;
                ValidateStructure(go, type, removing);
                string goId = Id(go, path, request.scope);
                string objectId = removing == null ? goId : Id(removing, path, request.scope);
                if (!seen.Add(path + "|" + objectId)) throw new ArgumentException("duplicate_component_target");
                if (removing != null)
                {
                    RequireNoLocalReferences(go.transform.root.gameObject, removing);
                    if (request.scope == "scene") RequireNoSceneReferences(removing);
                    else
                    {
                        var probe = ExternalReferences(path, removing); context.WaitFor(probe); yield return null;
                        string incoming = probe.GetAwaiter().GetResult();
                        if (incoming != null) throw new InvalidOperationException("component_is_referenced: " + incoming);
                    }
                }
                plan.Targets.Add(new Target { Path = path, ObjectId = objectId, GameObjectId = goId,
                    ComponentIds = go.GetComponents<Component>().Select(component => component == null ? "missing" : Id(component, path, request.scope)).ToArray(),
                    Snapshot = EditorJsonUtility.ToJson(go), ExactTypeCount = go.GetComponents<Component>().Count(component => component != null && component.GetType() == type) });
                context.AddItem(new AssetOperationItem { itemId = path + "|" + objectId + "|" + request.action, assetPath = path, objectId = objectId, componentType = type.FullName,
                    beforeJson = request.action == "remove" ? EditorJsonUtility.ToJson(removing) : "no component added", afterJson = request.action + " " + type.FullName });
                yield return null;
            }
            if (plan.Scope == "prefab")
            { var hash = AssetOperationAssets.HashAsync(plan.Targets.Select(target => target.Path)); context.WaitFor(hash); yield return null; plan.Baseline = hash.GetAwaiter().GetResult(); }
            context.CompletePreview(plan);
        }
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan;
            if (plan.Scope == "scene")
            {
                Undo.IncrementCurrentGroup(); int group = Undo.GetCurrentGroup(); Undo.SetCurrentGroupName("AssetProbe 组件增删");
                try
                {
                    foreach (var targetGroup in plan.Targets.GroupBy(target => target.GameObjectId))
                    {
                        var target = targetGroup.First();
                        context.Boundary(); var go = (GameObject)AssetOperationAssets.ResolveSavedSceneObject(target.GameObjectId);
                        RequireSceneDocumentAvailable(go.scene.path);
                        if (EditorJsonUtility.ToJson(go) != target.Snapshot) throw new InvalidOperationException("baseline_changed: " + target.ObjectId);
                        foreach (var selected in targetGroup)
                        {
                            var removing = plan.Action == "remove" ? (Component)AssetOperationAssets.ResolveSavedSceneObject(selected.ObjectId) : null;
                            ValidateStructure(go, plan.Type, removing); if (removing != null) RequireNoSceneReferences(removing);
                        }
                        foreach (var selected in targetGroup)
                        {
                            context.Boundary(); context.CurrentPath = target.Path;
                            RequireSceneDocumentAvailable(go.scene.path);
                            context.MarkEffectDispatched();
                            if (plan.Action == "add") Undo.AddComponent(go, plan.Type);
                            else Undo.DestroyObjectImmediate((Component)AssetOperationAssets.ResolveSavedSceneObject(selected.ObjectId));
                        }
                        EditorSceneManager.MarkSceneDirty(go.scene); context.Boundary();
                        VerifyComponents(go, target, plan); context.MarkVerified();
                        foreach (var selected in targetGroup) context.Items.Single(item => item.objectId == selected.ObjectId).status = "verified";
                        yield return null;
                    }
                }
                finally { if (Undo.GetCurrentGroup() == group) Undo.CollapseUndoOperations(group); }
                context.MarkEffectsVerified(); yield break;
            }
            string[] paths = plan.Targets.Select(target => target.Path).Distinct().ToArray();
            var hashes = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false, paths); context.WaitFor(hashes); yield return null;
            AssetOperationAssets.RequireSame(plan.Baseline, hashes.GetAwaiter().GetResult());
            GameObject root = null; context.ObserveResources(() => root != null);
            foreach (var group in plan.Targets.GroupBy(target => target.Path))
            {
                string path = group.Key; context.Boundary(); context.CurrentPath = path; AssetOperationAssets.RequireClean(path); AssetOperationAssets.RequireWritable(path);
                foreach (var target in group.Where(_ => plan.Action == "remove"))
                {
                    var persistent = (Component)AssetOperationAssets.FindPrefabObject(AssetDatabase.LoadAssetAtPath<GameObject>(path), path, target.ObjectId);
                    var probe = ExternalReferences(path, persistent); context.WaitFor(probe); yield return null;
                    string incoming = probe.GetAwaiter().GetResult(); if (incoming != null) throw new InvalidOperationException("component_is_referenced: " + incoming);
                }
                root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    foreach (var target in group)
                    {
                        var go = (GameObject)AssetOperationAssets.FindPrefabObject(root, path, target.GameObjectId);
                        var removing = plan.Action == "remove" ? (Component)AssetOperationAssets.FindPrefabObject(root, path, target.ObjectId) : null;
                        ValidateStructure(go, plan.Type, removing); if (removing != null) RequireNoLocalReferences(root, removing);
                        int previousCount = go.GetComponents<Component>().Length;
                        if (removing == null) go.AddComponent(plan.Type); else Object.DestroyImmediate(removing);
                        if (go.GetComponents<Component>().Length != previousCount + (plan.Action == "add" ? 1 : -1)) throw new InvalidOperationException("implicit_component_change_detected: " + target.GameObjectId);
                    }
                    var check = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false, paths); context.WaitFor(check); yield return null;
                    AssetOperationAssets.RequireSame(plan.Baseline, check.GetAwaiter().GetResult()); context.Boundary(); AssetOperationAssets.RequireClean(path);
                    context.MarkEffectDispatched(); PrefabUtility.SaveAsPrefabAsset(root, path, out bool success);
                    if (!success) throw new InvalidOperationException("save_failed: " + path); context.MarkSaved();
                }
                finally { context.ReleaseOwned(() => { PrefabUtility.UnloadPrefabContents(root); root = null; AssetOperationAssets.ClearPrefabIdentity(); }); }
                context.Boundary(); root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    foreach (var target in group)
                    {
                        var go = (GameObject)AssetOperationAssets.FindPrefabObject(root, path, target.GameObjectId); VerifyComponents(go, target, plan);
                        context.Items.Single(item => item.assetPath == path && item.objectId == target.ObjectId).status = "verified";
                    }
                    context.MarkVerified();
                }
                finally { context.ReleaseOwned(() => { PrefabUtility.UnloadPrefabContents(root); root = null; AssetOperationAssets.ClearPrefabIdentity(); }); }
                var saved = AssetOperationAssets.HashAsync(new[] { path }); context.WaitFor(saved); yield return null;
                foreach (var pair in saved.GetAwaiter().GetResult()) plan.Baseline[pair.Key] = pair.Value;
            }
            context.MarkEffectsVerified();
        }
        private static Component RemovalTarget(Object value, Type type)
        {
            if (value is Component component)
            { if (component.GetType() != type) throw new ArgumentException("Explicit removal type does not match component identity."); return component; }
            var matches = ((GameObject)value).GetComponents<Component>().Where(item => item != null && item.GetType() == type).ToArray();
            if (matches.Length != 1) throw new InvalidOperationException("component_identity_ambiguous: supply the exact component ID.");
            return matches[0];
        }
        private static void RequireSceneDocumentAvailable(string path)
        {
            string refusal = SpriteReplaceService.DocumentAdmissionFailure?.Invoke(path);
            if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
        }
        private static IEnumerable<Type> Requirements(Type type) => type.GetCustomAttributes(typeof(RequireComponent), true).Cast<RequireComponent>()
            .SelectMany(attribute => new[] { attribute.m_Type0, attribute.m_Type1, attribute.m_Type2 }).Where(value => value != null).Distinct();
        private static void ValidateStructure(GameObject go, Type type, Component removing)
        {
            var components = go.GetComponents<Component>();
            if (components.Any(component => component == null)) throw new InvalidOperationException("missing_script_requires_separate_operation");
            if (removing == null)
            {
                foreach (Type required in Requirements(type)) if (!components.Any(required.IsInstanceOfType)) throw new InvalidOperationException("implicit_required_component_addition: " + required.FullName);
                for (Type current = type; current != null && typeof(Component).IsAssignableFrom(current); current = current.BaseType)
                    if (current.GetCustomAttributes(typeof(DisallowMultipleComponent), false).Length != 0 && components.Any(current.IsInstanceOfType)) throw new InvalidOperationException("duplicate_component_disallowed: " + type.FullName);
            }
            else
                foreach (var other in components.Where(component => component != removing))
                    foreach (Type required in Requirements(other.GetType()))
                        if (required.IsInstanceOfType(removing) && !components.Any(component => component != removing && required.IsInstanceOfType(component)))
                            throw new InvalidOperationException("component_required_by: " + other.GetType().FullName);
        }
        private static void RequireNoLocalReferences(GameObject root, Component target)
        {
            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (component == null || component == target) continue;
                var property = new SerializedObject(component).GetIterator();
                while (property.Next(true))
                    if (property.propertyType == SerializedPropertyType.ObjectReference && property.objectReferenceValue == target)
                        throw new InvalidOperationException("component_is_referenced: " + component.GetType().FullName + "." + property.propertyPath);
            }
        }
        private static void RequireNoSceneReferences(Component target)
        {
            for (int index = 0; index < SceneManager.sceneCount; index++)
            {
                var scene = SceneManager.GetSceneAt(index); if (!scene.isLoaded) continue;
                foreach (var root in scene.GetRootGameObjects()) RequireNoLocalReferences(root, target);
            }
        }
        private static Task<string> ExternalReferences(string targetPath, Component component)
        {
            string guid = AssetDatabase.AssetPathToGUID(targetPath);
            ulong fileId = GlobalObjectId.GetGlobalObjectIdSlow(component).targetObjectId;
            string[] candidates = AssetDatabase.GetAllAssetPaths().Where(path => path.StartsWith("Assets/", StringComparison.Ordinal) && path != targetPath && !AssetDatabase.IsValidFolder(path) &&
                AssetDatabase.GetDependencies(path, false).Contains(targetPath)).ToArray();
            string project = Path.GetDirectoryName(Application.dataPath);
            return Task.Run(() =>
            {
                var reference = new Regex(@"\{fileID:\s*" + fileId.ToString(System.Globalization.CultureInfo.InvariantCulture) + @",\s*guid:\s*" + Regex.Escape(guid) + @"\b", RegexOptions.CultureInvariant);
                foreach (string path in candidates)
                {
                    string content = File.ReadAllText(Path.Combine(project, path));
                    if (!content.StartsWith("%YAML", StringComparison.Ordinal)) throw new InvalidOperationException("reference_coverage_unknown: " + path);
                    if (reference.IsMatch(content)) return path;
                }
                return null;
            });
        }
        private static string Id(Object value, string path, string scope) => scope == "prefab" ? AssetOperationAssets.PrefabObjectId(value, path) : GlobalObjectId.GetGlobalObjectIdSlow(value).ToString();
        private static void VerifyComponents(GameObject go, Target target, Plan plan)
        {
            var components = go.GetComponents<Component>();
            var ids = components.Select(component => component == null ? "missing" : Id(component, target.Path, plan.Scope)).ToArray();
            var changes = plan.Targets.Where(value => value.Path == target.Path && value.GameObjectId == target.GameObjectId).ToArray();
            string[] retained = plan.Action == "remove" ? target.ComponentIds.Except(changes.Select(value => value.ObjectId)).ToArray() : target.ComponentIds;
            int delta = changes.Length * (plan.Action == "add" ? 1 : -1);
            if (components.Length != target.ComponentIds.Length + delta || retained.Any(id => !ids.Contains(id)) ||
                components.Count(component => component != null && component.GetType() == plan.Type) != target.ExactTypeCount + delta)
                throw new InvalidOperationException("verification_failed: component structure " + target.GameObjectId);
        }
    }
}
