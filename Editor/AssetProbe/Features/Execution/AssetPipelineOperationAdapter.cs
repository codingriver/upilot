// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Linq;
using UnityEditor;
using UnityEditor.U2D;
using UnityEngine;
using UnityEngine.U2D;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class AssetPipelineOperationAdapter : IAssetOperationAdapter
    {
        private readonly bool _atlas;
        internal AssetPipelineOperationAdapter(bool atlas) { _atlas = atlas; }
        private sealed class Plan { internal AssetExecutionStamp[] Stamps; internal BuildTarget Target; }
        [Serializable] private sealed class Subasset { public string guid, localFileId, type, name; }
        [Serializable] private sealed class Evidence { public Subasset[] subassets; public string buildTarget; public int spriteCount; }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = _atlas ? "atlas_pack" : "asset_reimport", version = "1", label = _atlas ? "打包明确 SpriteAtlas" : "重新导入明确资源",
            schema = _atlas ? AssetExecutionJson.Schema<AssetAtlasPackParameters>() : AssetExecutionJson.Schema<AssetReimportParameters>(),
            parameterType = (_atlas ? typeof(AssetAtlasPackParameters) : typeof(AssetReimportParameters)).AssemblyQualifiedName,
            kind = "execute", available = true, previewRequired = true, targets = _atlas ? "Explicit SpriteAtlas GUIDs and BuildTarget" : "Explicit non-script asset GUIDs",
            effects = _atlas ? "Calls SpriteAtlasUtility.PackAtlases once for the selected atlases" : "Calls ImportAsset once per selected file",
            limitation = "No forced project-wide refresh, mode switch, retry or resume after Reload. Import callbacks may produce additional files; full external effects are unknown." };
        public IEnumerator Preview(AssetOperationContext context, string parametersJson)
        {
            var plan = new Plan(); string[] guids;
            if (_atlas)
            {
                var request = AssetExecutionJson.Read<AssetAtlasPackParameters>(parametersJson);
                guids = request.atlasGuids;
                if (string.IsNullOrEmpty(request.buildTarget) || !Enum.TryParse(request.buildTarget, false, out plan.Target) || !Enum.IsDefined(typeof(BuildTarget), plan.Target) || plan.Target == BuildTarget.NoTarget)
                    throw new ArgumentException("Supply an explicit valid BuildTarget name.");
                if (!BuildPipeline.IsBuildTargetSupported(BuildPipeline.GetBuildTargetGroup(plan.Target), plan.Target)) throw new ArgumentException("BuildTarget support is not installed: " + plan.Target);
            }
            else guids = AssetExecutionJson.Read<AssetReimportParameters>(parametersJson).assetGuids;
            if (guids == null || guids.Length == 0 || guids.Distinct(StringComparer.Ordinal).Count() != guids.Length) throw new ArgumentException("Supply non-empty, unique asset GUIDs.");
            var paths = guids.Select(AssetExecutionPaths.GuidPath).ToArray();
            foreach (var path in paths)
            {
                AssetOperationAssets.RequireClean(path); AssetOperationAssets.RequireWritable(path);
                if (AssetDatabase.IsValidFolder(path)) throw new ArgumentException("Pipeline operations require explicit asset files, not folders.");
                string extension = System.IO.Path.GetExtension(path).ToLowerInvariant();
                if (new[] { ".cs", ".dll", ".asmdef", ".asmref", ".rsp" }.Contains(extension)) throw new ArgumentException("Script/assembly changes use the existing compile workflow.");
                if (_atlas && AssetDatabase.LoadAssetAtPath<SpriteAtlas>(path) == null) throw new ArgumentException("Selected asset is not a SpriteAtlas: " + path);
            }
            plan.Stamps = AssetExecutionPaths.Capture(paths);
            var hashes = AssetExecutionPaths.HashAsync(plan.Stamps); context.WaitFor(hashes); yield return null;
            if (!hashes.IsCompleted) throw new InvalidOperationException("Source hashing has not completed.");
            hashes.GetAwaiter().GetResult(); context.Boundary(); AssetExecutionPaths.VerifyIdentities(plan.Stamps);
            foreach (var stamp in plan.Stamps)
            {
                context.Boundary();
                context.AddItem(new AssetOperationItem { itemId = stamp.Guid, assetPath = stamp.Path, kind = "effect",
                    beforeJson = ReadEvidence(stamp.Path, _atlas, plan.Target), reason = "Explicit import/pack; callback outputs beyond the selected assets remain unknown." });
                yield return null;
            }
            context.CompletePreview(plan);
        }
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan;
            context.Boundary(); AssetExecutionPaths.VerifyIdentities(plan.Stamps);
            foreach (var stamp in plan.Stamps) { AssetOperationAssets.RequireClean(stamp.Path); AssetOperationAssets.RequireWritable(stamp.Path); }
            var verify = AssetExecutionPaths.VerifyBytesAsync(plan.Stamps); context.WaitFor(verify); yield return null;
            if (!verify.IsCompleted) throw new InvalidOperationException("Source verification has not completed.");
            verify.GetAwaiter().GetResult(); context.Boundary(); AssetExecutionPaths.VerifyIdentities(plan.Stamps);
            if (_atlas)
            {
                var atlases = plan.Stamps.Select(s => AssetDatabase.LoadAssetAtPath<SpriteAtlas>(s.Path)).ToArray();
                if (atlases.Any(a => a == null)) throw new InvalidOperationException("SpriteAtlas identity changed.");
                context.BeginOwnedEditorTransition(); context.MarkEffectDispatched();
                SpriteAtlasUtility.PackAtlases(atlases, plan.Target, false);
                context.MarkSaved();
                var waiting = context.WaitForOwnedEditorTransition(); while (waiting.MoveNext()) yield return waiting.Current;
                context.EndOwnedEditorTransition();
            }
            foreach (var stamp in plan.Stamps)
            {
                context.Boundary(); context.CurrentPath = stamp.Path;
                if (!_atlas)
                {
                    context.BeginOwnedEditorTransition(); context.MarkEffectDispatched();
                    AssetDatabase.ImportAsset(stamp.Path, ImportAssetOptions.ForceUpdate);
                    context.MarkSaved();
                    var waiting = context.WaitForOwnedEditorTransition(); while (waiting.MoveNext()) yield return waiting.Current;
                    context.EndOwnedEditorTransition();
                }
                context.Boundary();
                if (AssetDatabase.AssetPathToGUID(stamp.Path) != stamp.Guid) throw new InvalidOperationException("Import changed the selected asset GUID: " + stamp.Path);
                var row = context.Items.First(i => i.itemId == stamp.Guid);
                row.afterJson = ReadEvidence(stamp.Path, _atlas, plan.Target); row.status = "verified";
                row.reason = row.beforeJson == row.afterJson ? "Verified current subasset identities; no identity change observed." : "Verified current subassets; identities changed. External reference safety is not established.";
                context.MarkVerified(); yield return null;
            }
            context.MarkEffectsVerified();
        }
        private static string ReadEvidence(string path, bool atlas, BuildTarget target)
        {
            var evidence = new Evidence { subassets = AssetDatabase.LoadAllAssetsAtPath(path).Where(o => o != null).Select(o =>
            {
                if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out string guid, out long localId)) throw new InvalidOperationException("Cannot verify subasset identity: " + path);
                return new Subasset { guid = guid, localFileId = localId.ToString(System.Globalization.CultureInfo.InvariantCulture), type = o.GetType().FullName, name = o.name };
            }).OrderBy(o => o.localFileId, StringComparer.Ordinal).ToArray() };
            if (evidence.subassets.Length == 0) throw new InvalidOperationException("No imported asset/subasset could be read: " + path);
            if (atlas) { evidence.buildTarget = target.ToString(); evidence.spriteCount = AssetDatabase.LoadAssetAtPath<SpriteAtlas>(path).spriteCount; }
            return JsonUtility.ToJson(evidence);
        }
    }
}
