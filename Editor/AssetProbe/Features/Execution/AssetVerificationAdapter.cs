// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    [Serializable] public sealed class AssetVerificationParameters
    {
        public string[] paths;
        public bool recursive = true;
        public string mode = "subassets";
        public SpriteAssetReference source, target;
    }
    internal sealed class AssetVerificationAdapter : IAssetOperationAdapter
    {
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = "asset_verify", version = "1", label = "显式资源验证", kind = "query", available = true,
            schema = AssetExecutionJson.Schema<AssetVerificationParameters>(),
            parameterType = typeof(AssetVerificationParameters).AssemblyQualifiedName,
            previewRequired = false, targets = "Explicit asset paths or Prefabs", effects = "Read current subasset identities or supported Sprite fields; no save",
            limitation = "Sprite validation covers SpriteRenderer.sprite and optional Image.m_Sprite; dynamic/custom references remain unknown." };
        public IEnumerator Preview(AssetOperationContext context, string parametersJson)
        {
            var request = AssetExecutionJson.Read<AssetVerificationParameters>(parametersJson);
            if (request.mode != "subassets" && request.mode != "sprite_replacement") throw new ArgumentException("Unknown asset verification mode.");
            var paths = AssetOperationAssets.Expand(request.paths, request.recursive, p => request.mode == "subassets" || p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
            string sourceKey = null, targetKey = null;
            if (request.mode == "sprite_replacement")
            {
                sourceKey = Key(request.source); targetKey = Key(request.target);
                if (sourceKey == targetKey) throw new ArgumentException("Sprite verification requires distinct source and target.");
            }
            GameObject loaded = null; context.ObserveResources(() => loaded != null);
            int targets = 0, inspected = 0;
            try
            {
                foreach (string path in paths)
                {
                    context.Boundary(); context.CurrentPath = path;
                    if (request.mode == "sprite_replacement")
                    {
                        loaded = PrefabUtility.LoadPrefabContents(path);
                        foreach (var component in loaded.GetComponentsInChildren<Component>(true))
                        {
                            if (component == null) continue;
                            Sprite sprite;
                            if (component is SpriteRenderer renderer) sprite = renderer.sprite;
                            else if (IsImage(component.GetType()))
                            {
                                using var serialized = new SerializedObject(component);
                                sprite = serialized.FindProperty("m_Sprite")?.objectReferenceValue as Sprite;
                            }
                            else continue;
                            if (sprite == null) continue;
                            string current = AssetOperationAssets.ReferenceKey(sprite);
                            if (current == sourceKey) throw new InvalidOperationException("Sprite source remains in supported field: " + path + " / " + component.name);
                            if (current == targetKey) targets++;
                        }
                        context.ReleaseOwned(() => { PrefabUtility.UnloadPrefabContents(loaded); loaded = null; });
                        if (loaded != null) throw new InvalidOperationException("Verification Prefab release is unverified.");
                    }
                    var assets = AssetDatabase.LoadAllAssetsAtPath(path).Where(a => a != null).ToArray();
                    if (assets.Length == 0) throw new InvalidOperationException("No asset/subasset is readable: " + path);
                    foreach (var asset in assets)
                    {
                        context.Boundary();
                        context.AddItem(new AssetOperationItem { itemId = AssetOperationAssets.ReferenceKey(asset), assetPath = path,
                            componentType = asset.GetType().FullName, status = "verified", kind = "effect", afterJson = JsonUtility.ToJson(AssetOperationAssets.Reference(asset)) });
                    }
                    context.MarkVerified(); context.SetProgress(++inspected, paths.Length); yield return null;
                }
                if (request.mode == "sprite_replacement" && targets == 0) throw new InvalidOperationException("No target Sprite was observed in supported fields.");
                context.CompletePreview(request);
            }
            finally { if (loaded != null) context.ReleaseOwned(() => { PrefabUtility.UnloadPrefabContents(loaded); loaded = null; }); }
        }
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan) => throw new InvalidOperationException("asset_verify is a read-only verification; use preview and observe that task.");
        private static string Key(SpriteAssetReference value)
        {
            if (value == null) throw new ArgumentException("Explicit Sprite GUID/localFileId required.");
            var reference = new AssetObjectReference { guid = value.guid, localFileId = value.localFileId };
            if (!(AssetOperationAssets.Resolve(reference) is Sprite sprite)) throw new ArgumentException("Reference is not a Sprite.");
            return AssetOperationAssets.ReferenceKey(sprite);
        }
        private static bool IsImage(Type type)
        {
            for (; type != null; type = type.BaseType) if (type.FullName == "UnityEngine.UI.Image") return true;
            return false;
        }
    }
}
