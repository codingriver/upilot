using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    [Serializable] public sealed class AnimationSpriteCurveTarget
    {
        public string assetPath, path, typeName, propertyName;
    }
    [Serializable] public sealed class AnimationSpriteReplaceParameters
    {
        public AnimationSpriteCurveTarget[] curves;
        public AssetReferenceMapping[] mappings;
    }

    [InitializeOnLoad]
    public sealed class AnimationSpriteReplaceAdapter : IAssetOperationAdapter
    {
        private sealed class Curve
        {
            internal string AssetPath;
            internal EditorCurveBinding Binding;
            internal ObjectReferenceKeyframe[] Before, After;
            internal readonly List<string> RowIds = new List<string>();
        }
        private sealed class Plan
        {
            internal readonly List<Curve> Curves = new List<Curve>();
            internal Dictionary<string, string> Baseline;
            internal string[] ReferencePaths;
        }
        static AnimationSpriteReplaceAdapter() => AssetOperationService.Register(new AnimationSpriteReplaceAdapter());

        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor {
            id = "animation_sprite_replace", label = "动画 Sprite 曲线替换", kind = "write", available = true,
            previewRequired = true, schema = AssetExecutionJson.Schema<AnimationSpriteReplaceParameters>(), parameterType = typeof(AnimationSpriteReplaceParameters).AssemblyQualifiedName,
            targets = "Assets/*.anim 指定对象引用曲线",
            effects = "替换 Sprite 引用；保留关键帧时间与其他曲线；逐文件保存、导入并回读",
            limitation = "不处理 Model 内嵌动画；范围外和动态引用影响未知；失败停止并记录日志。" };

        public IEnumerator Preview(AssetOperationContext context, string parametersJson)
        {
            var request = AssetExecutionJson.Read<AnimationSpriteReplaceParameters>(parametersJson);
            if (request?.curves == null || request.curves.Length == 0) throw new ArgumentException("animation_curves_required");
            var mappings = SpecializedReferenceUtility.Mapping<Sprite>(request.mappings);
            var paths = request.curves.Select(x => x?.assetPath).Distinct(StringComparer.Ordinal).ToArray();
            foreach (string path in paths)
            {
                AssetOperationAssets.RequireAssetPath(path);
                if (!path.EndsWith(".anim", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("standalone_animation_required: " + path);
                AssetOperationAssets.RequireClean(path);
            }
            var plan = new Plan { ReferencePaths = SpecializedReferenceUtility.ReferencePaths(request.mappings) };
            var allPaths = paths.Concat(plan.ReferencePaths).Distinct(StringComparer.Ordinal).ToArray();
            var beforeHash = AssetOperationAssets.HashAsync(allPaths); context.WaitFor(beforeHash); yield return null;
            plan.Baseline = beforeHash.GetAwaiter().GetResult();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in request.curves)
            {
                context.Boundary(); context.CurrentPath = target.assetPath;
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(target.assetPath);
                if (!clip) throw new ArgumentException("animation_clip_required: " + target.assetPath);
                var bindings = AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(binding =>
                    binding.path == (target.path ?? "") && binding.type.FullName == target.typeName && binding.propertyName == target.propertyName).ToArray();
                if (bindings.Length != 1) throw new ArgumentException("animation_curve_not_unique: " + target.assetPath + "/" + target.propertyName);
                string key = target.assetPath + "|" + target.path + "|" + target.typeName + "|" + target.propertyName;
                if (!seen.Add(key)) throw new ArgumentException("duplicate_animation_curve: " + key);
                var before = AnimationUtility.GetObjectReferenceCurve(clip, bindings[0]);
                var curve = new Curve { AssetPath = target.assetPath, Binding = bindings[0], Before = before,
                    After = before.Select(frame => new ObjectReferenceKeyframe { time = frame.time, value = frame.value }).ToArray() };
                for (int i = 0; i < before.Length; i++)
                {
                    if (!(before[i].value is Sprite) || !mappings.TryGetValue(AssetOperationAssets.ReferenceKey(before[i].value), out var replacement)) continue;
                    var next = AssetOperationAssets.Resolve(replacement);
                    if (next == before[i].value) continue;
                    curve.After[i].value = next;
                    string id = key + "|" + i;
                    curve.RowIds.Add(id);
                    context.AddItem(new AssetOperationItem { itemId = id, assetPath = target.assetPath, propertyPath = target.propertyName + "[" + i + "]",
                        componentType = target.typeName, objectId = target.path, beforeJson = JsonUtility.ToJson(AssetOperationAssets.Reference(before[i].value)),
                        afterJson = JsonUtility.ToJson(replacement), reason = "保留关键帧时间：" + before[i].time.ToString("R", System.Globalization.CultureInfo.InvariantCulture) });
                }
                if (curve.RowIds.Count > 0) plan.Curves.Add(curve);
                context.SetProgress(seen.Count, request.curves.Length);
                yield return null;
            }
            var afterHash = AssetOperationAssets.HashAsync(allPaths); context.WaitFor(afterHash); yield return null;
            AssetOperationAssets.RequireSame(plan.Baseline, afterHash.GetAwaiter().GetResult());
            context.CompletePreview(plan);
        }

        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan;
            foreach (var group in plan.Curves.GroupBy(curve => curve.AssetPath))
            {
                context.Boundary(); context.CurrentPath = group.Key;
                string[] paths = plan.ReferencePaths.Concat(new[] { group.Key }).Distinct(StringComparer.Ordinal).ToArray();
                var currentHash = AssetOperationAssets.HashAsync(paths, writablePaths: new[] { group.Key });
                context.WaitFor(currentHash); yield return null;
                var observed = currentHash.GetAwaiter().GetResult();
                AssetOperationAssets.RequireSame(plan.Baseline.Where(pair => observed.ContainsKey(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value), observed);
                context.Boundary(); AssetOperationAssets.RequireClean(group.Key); AssetOperationAssets.RequireWritable(group.Key);
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(group.Key);
                foreach (var curve in group) RequireFrames(curve.Before, AnimationUtility.GetObjectReferenceCurve(clip, curve.Binding));
                context.MarkEffectDispatched();
                foreach (var curve in group) AnimationUtility.SetObjectReferenceCurve(clip, curve.Binding, curve.After);
                // One normal save/import/readback. A thrown save never reaches import or verification.
                context.BeginOwnedEditorTransition();
                AssetDatabase.SaveAssetIfDirty(clip); context.MarkSaved();
                AssetDatabase.ImportAsset(group.Key, ImportAssetOptions.ForceSynchronousImport);
                var waiting = context.WaitForOwnedEditorTransition();
                while (waiting.MoveNext()) yield return waiting.Current;
                context.EndOwnedEditorTransition();
                var verified = AssetDatabase.LoadAssetAtPath<AnimationClip>(group.Key);
                foreach (var curve in group) RequireFrames(curve.After, AnimationUtility.GetObjectReferenceCurve(verified, curve.Binding));
                foreach (var row in context.Items.Where(row => row.assetPath == group.Key)) row.status = "verified";
                context.MarkVerified(); context.MarkEffectsVerified();
                yield return null;
            }
        }

        private static void RequireFrames(ObjectReferenceKeyframe[] expected, ObjectReferenceKeyframe[] actual)
        {
            if (actual == null || actual.Length != expected.Length) throw new InvalidOperationException("animation_curve_changed");
            for (int i = 0; i < expected.Length; i++)
                if (expected[i].time != actual[i].time || AssetOperationAssets.ReferenceKey(expected[i].value) != AssetOperationAssets.ReferenceKey(actual[i].value))
                    throw new InvalidOperationException("animation_curve_changed: key " + i);
        }
    }

    public static class SpecializedReferenceUtility
    {
        public static Dictionary<string, AssetObjectReference> Mapping<T>(AssetReferenceMapping[] mappings) where T : UnityEngine.Object
        {
            if (mappings == null || mappings.Length == 0) throw new ArgumentException("reference_mappings_required");
            var result = new Dictionary<string, AssetObjectReference>(StringComparer.Ordinal);
            foreach (var mapping in mappings)
            {
                var source = AssetOperationAssets.Resolve(mapping?.source);
                var target = AssetOperationAssets.Resolve(mapping?.target);
                if (!(source is T) || !(target is T)) throw new ArgumentException("reference_type_mismatch: " + typeof(T).Name);
                if (!result.TryAdd(AssetOperationAssets.ReferenceKey(source), AssetOperationAssets.Reference(target))) throw new ArgumentException("duplicate_mapping_source");
            }
            return result;
        }
        public static string[] ReferencePaths(AssetReferenceMapping[] mappings) => mappings.SelectMany(mapping => new[] {
            AssetDatabase.GUIDToAssetPath(mapping.source.guid), AssetDatabase.GUIDToAssetPath(mapping.target.guid) }).Distinct(StringComparer.Ordinal).ToArray();
    }
}
