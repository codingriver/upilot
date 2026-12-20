// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Codingriver.AssetProbe.Editor
{
    [Serializable] public sealed class AssetCreationTemplateInfo { public string id, version, label, parameterSchema, extension, assetType; }
    public interface IAssetCreationTemplate
    {
        AssetCreationTemplateInfo Describe();
        object Prepare(string parametersJson);
        UnityEngine.Object Create(object frozenParameters);
        void Verify(UnityEngine.Object created, object frozenParameters);
    }
    public abstract class AssetCreationTemplate<T> : IAssetCreationTemplate where T : new()
    {
        public abstract AssetCreationTemplateInfo Describe();
        protected abstract void Validate(T parameters);
        protected abstract UnityEngine.Object Create(T parameters);
        protected abstract void Verify(UnityEngine.Object created, T parameters);
        public object Prepare(string json) { var parameters = AssetExecutionJson.Read<T>(json); Validate(parameters); return parameters; }
        UnityEngine.Object IAssetCreationTemplate.Create(object parameters) => Create((T)parameters);
        void IAssetCreationTemplate.Verify(UnityEngine.Object asset, object parameters) => Verify(asset, (T)parameters);
    }

    public static class AssetCreationTemplates
    {
        private static readonly Dictionary<string, IAssetCreationTemplate> Templates = new Dictionary<string, IAssetCreationTemplate>(StringComparer.Ordinal);
        static AssetCreationTemplates() { Register(new MaterialTemplate()); Register(new EmptyPrefabTemplate()); }
        public static void Register(IAssetCreationTemplate template)
        {
            if (template == null) throw new ArgumentNullException(nameof(template));
            var info = template.Describe();
            if (info == null || string.IsNullOrWhiteSpace(info.id) || string.IsNullOrWhiteSpace(info.version) || string.IsNullOrWhiteSpace(info.parameterSchema) || string.IsNullOrWhiteSpace(info.extension) || string.IsNullOrWhiteSpace(info.assetType))
                throw new ArgumentException("A creation template requires an ID/version, parameter schema and file extension.");
            if (Templates.ContainsKey(info.id)) throw new InvalidOperationException("Creation template already registered: " + info.id);
            Templates.Add(info.id, template);
        }
        public static AssetCreationTemplateInfo[] Catalog() => Templates.Values.Select(t => t.Describe()).OrderBy(t => t.id, StringComparer.Ordinal).ToArray();
        internal static IAssetCreationTemplate Resolve(string id, string version) => id != null && Templates.TryGetValue(id, out var template) && template.Describe().version == version
            ? template : throw new ArgumentException("Unknown registered creation template/version: " + id);

        [Serializable] public sealed class MaterialParameters { public string shaderName; }
        private sealed class MaterialTemplate : AssetCreationTemplate<MaterialParameters>
        {
            public override AssetCreationTemplateInfo Describe() => new AssetCreationTemplateInfo { id = "material", version = "1", label = "Material", extension = ".mat", assetType = typeof(Material).FullName,
                parameterSchema = "{\"type\":\"object\",\"properties\":{\"shaderName\":{\"type\":\"string\"}},\"required\":[\"shaderName\"],\"additionalProperties\":false}" };
            protected override void Validate(MaterialParameters p) { if (string.IsNullOrWhiteSpace(p.shaderName) || Shader.Find(p.shaderName) == null) throw new ArgumentException("Select an existing explicit shaderName."); }
            protected override UnityEngine.Object Create(MaterialParameters p) { Validate(p); return new Material(Shader.Find(p.shaderName)); }
            protected override void Verify(UnityEngine.Object created, MaterialParameters p)
            { if (!(created is Material material) || material.shader == null || material.shader.name != p.shaderName) throw new InvalidOperationException("Created Material shader verification failed."); }
        }
        [Serializable] public sealed class EmptyPrefabParameters { public string name = "New Prefab"; }
        private sealed class EmptyPrefabTemplate : AssetCreationTemplate<EmptyPrefabParameters>
        {
            public override AssetCreationTemplateInfo Describe() => new AssetCreationTemplateInfo { id = "prefab.empty", version = "1", label = "空 Prefab", extension = ".prefab", assetType = typeof(GameObject).FullName,
                parameterSchema = "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"default\":\"New Prefab\"}},\"additionalProperties\":false}" };
            protected override void Validate(EmptyPrefabParameters p) { if (string.IsNullOrWhiteSpace(p.name) || p.name.Contains('/')) throw new ArgumentException("Provide a non-empty root name without '/'."); }
            protected override UnityEngine.Object Create(EmptyPrefabParameters p) => new GameObject(p.name);
            protected override void Verify(UnityEngine.Object created, EmptyPrefabParameters p)
            { if (!(created is GameObject root) || root.name != p.name || root.transform.childCount != 0) throw new InvalidOperationException("Created Prefab verification failed."); }
        }
    }

    internal sealed class AssetCreateAdapter : IAssetOperationAdapter
    {
        private sealed class Plan { internal AssetCreateParameters Request; internal IAssetCreationTemplate Template; internal object Parameters; }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = "asset_create", version = "1", label = "从注册模板创建资源", kind = "write", available = true, previewRequired = true,
            schema = AssetExecutionJson.Schema<AssetCreateParameters>(),
            parameterType = typeof(AssetCreateParameters).AssemblyQualifiedName,
            targets = "Explicit Assets path and registered Material/ScriptableObject/Prefab template", effects = "Creates one asset; never duplicates a meta file",
            limitation = "Empty Prefab name must equal the destination filename, as Unity saves that root name. Project ScriptableObject types require registration. A failed save may leave an asset; no automatic deletion." };
        public IEnumerator Preview(AssetOperationContext context, string parametersJson)
        {
            var request = AssetExecutionJson.Read<AssetCreateParameters>(parametersJson);
            AssetExecutionPaths.RequireDestination(request.assetPath);
            var template = AssetCreationTemplates.Resolve(request.templateId, request.templateVersion);
            if (!request.assetPath.EndsWith(template.Describe().extension, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Destination extension does not match the registered template.");
            context.Boundary(); var plan = new Plan { Request = request, Template = template, Parameters = template.Prepare(request.parametersJson) };
            if (plan.Parameters is AssetCreationTemplates.EmptyPrefabParameters prefab && prefab.name != System.IO.Path.GetFileNameWithoutExtension(request.assetPath))
                throw new ArgumentException("prefab_root_name_mismatch: Unity names the saved Prefab root after its destination filename; provide the same explicit name.");
            context.AddItem(new AssetOperationItem { itemId = Guid.NewGuid().ToString("N"), assetPath = request.assetPath, kind = "effect", afterJson = request.parametersJson,
                componentType = template.Describe().assetType, reason = "Creates from the explicit registered template " + request.templateId + "@" + request.templateVersion });
            context.CompletePreview(plan); yield break;
        }
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan;
            if (!ReferenceEquals(plan.Template, AssetCreationTemplates.Resolve(plan.Request.templateId, plan.Request.templateVersion))) throw new InvalidOperationException("Creation template changed since preview.");
            context.Boundary(); AssetExecutionPaths.RequireDestination(plan.Request.assetPath);
            UnityEngine.Object temporary = null;
            Scene previewScene = default;
            context.ObserveResources(() => temporary != null && !EditorUtility.IsPersistent(temporary) || previewScene.IsValid());
            try
            {
                context.MarkEffectDispatched(); temporary = plan.Template.Create(plan.Parameters);
                if (!(temporary is Material) && !(temporary is ScriptableObject) && !(temporary is GameObject)) throw new InvalidOperationException("Template must return Material, ScriptableObject or GameObject.");
                if (EditorUtility.IsPersistent(temporary)) throw new InvalidOperationException("Template returned an existing persistent asset.");
                if (temporary.GetType().FullName != plan.Template.Describe().assetType) throw new InvalidOperationException("Template produced a different declared asset type.");
                context.Boundary();
                if (temporary is GameObject go)
                {
                    previewScene = EditorSceneManager.NewPreviewScene(); SceneManager.MoveGameObjectToScene(go, previewScene);
                    PrefabUtility.SaveAsPrefabAsset(go, plan.Request.assetPath, out bool saved);
                    if (!saved) throw new InvalidOperationException("Prefab creation save failed.");
                }
                else AssetDatabase.CreateAsset(temporary, plan.Request.assetPath);
                context.MarkSaved(); context.Boundary();
                var asset = AssetDatabase.LoadMainAssetAtPath(plan.Request.assetPath);
                if (asset == null || string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(plan.Request.assetPath))) throw new InvalidOperationException("Created asset GUID/type readback failed.");
                plan.Template.Verify(asset, plan.Parameters);
                context.MarkVerified(); context.MarkEffectsVerified(); foreach (var row in context.Items) row.status = "verified";
            }
            finally
            {
                if (temporary != null && !EditorUtility.IsPersistent(temporary)) context.ReleaseOwned(() => { UnityEngine.Object.DestroyImmediate(temporary); temporary = null; });
                if (previewScene.IsValid()) context.ReleaseOwned(() => { EditorSceneManager.ClosePreviewScene(previewScene); previewScene = default; });
            }
            yield break;
        }
    }
}
