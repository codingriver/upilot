using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    [InitializeOnLoad]
    internal sealed class MissingScriptAdapter : IAssetOperationAdapter
    {
        private sealed class Target { internal string Path, Id; internal int Count; internal string[] RetainedComponents; }
        private sealed class Plan { internal List<Target> Targets = new List<Target>(); internal Dictionary<string, string> Baseline; }
        static MissingScriptAdapter() { AssetOperationService.Register(new MissingScriptAdapter()); }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = "missing_script", label = "移除明确对象的 Missing Script 槽位", kind = "write", available = true, previewRequired = true,
            schema = AssetExecutionJson.Schema<MissingScriptParameters>(), parameterType = typeof(MissingScriptParameters).AssemblyQualifiedName,
            targets = "Explicit locally owned GameObjects in text-serialized Prefabs", effects = "Remove exactly the previewed missing slots and their displayed serialized records; existing valid components remain." };
        public IEnumerator Preview(AssetOperationContext context, string json)
        {
            var request = AssetExecutionJson.Read<MissingScriptParameters>(json);
            if (request.targets == null || request.targets.Length == 0) throw new ArgumentException("Explicit object targets required.");
            var scope = new HashSet<string>(AssetOperationAssets.Expand(request.paths, request.recursive, path => path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)), StringComparer.Ordinal);
            var plan = new Plan();
            var paths = request.targets.Select(target => target?.assetPath).Distinct().ToArray();
            if (paths.Any(path => path == null || !scope.Contains(path))) throw new ArgumentException("Target is outside scope.");
            var hashes = AssetOperationAssets.HashAsync(paths); context.WaitFor(hashes); yield return null; plan.Baseline = hashes.GetAwaiter().GetResult();
            string project = Path.GetDirectoryName(Application.dataPath);
            var selected = request.selectedItemIds == null ? null : new HashSet<string>(request.selectedItemIds, StringComparer.Ordinal);
            foreach (var target in request.targets)
            {
                context.Boundary(); AssetOperationAssets.RequireClean(target.assetPath);
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(target.assetPath);
                var go = AssetOperationAssets.FindPrefabObject(asset, target.assetPath, target.objectId) as GameObject;
                if (go == null) throw new ArgumentException("Missing Script target must be a GameObject.");
                var source = PrefabUtility.GetCorrespondingObjectFromSource(go);
                if (source != null && AssetDatabase.GetAssetPath(source) != target.assetPath) throw new InvalidOperationException("missing_script_source_target_required: select the true source GameObject explicitly.");
                var components = go.GetComponents<Component>(); int count = components.Count(component => component == null);
                if (count == 0) continue;
                string path = target.assetPath, objectId = target.objectId;
                string fileId = AssetOperationAssets.Reference(go).localFileId;
                var retainedIds = components.Where(component => component != null).Select(component => AssetOperationAssets.Reference(component).localFileId).ToArray();
                var read = Task.Run(() => File.ReadAllText(Path.Combine(project, path))); context.WaitFor(read); yield return null;
                string contents = read.GetAwaiter().GetResult();
                var loss = MissingRecords(contents, fileId, retainedIds, count);
                string itemId = path + "|" + objectId + "|missing_scripts";
                bool chosen = selected == null || selected.Contains(itemId);
                context.AddItem(new AssetOperationItem { itemId = itemId, assetPath = path, objectId = objectId, propertyPath = "m_Component", selected = chosen,
                    beforeJson = string.Join("\n", loss), afterJson = "remove " + count + " missing slots" });
                if (chosen) plan.Targets.Add(new Target { Path = path, Id = objectId, Count = count,
                    RetainedComponents = components.Where(component => component != null).Select(component => AssetOperationAssets.PrefabObjectId(component, path)).ToArray() });
            }
            if (selected != null && selected.Except(context.Items.Select(item => item.itemId)).Any()) throw new ArgumentException("selection_invalid");
            context.CompletePreview(plan);
        }
        // Unity can reorder Transform ahead of serialized missing slots. Match record identities,
        // never GetComponents indices, and refuse incomplete/ambiguous loss evidence.
        internal static string[] MissingRecords(string contents, string gameObjectId, string[] retainedIds, int missingCount)
        {
            var headers = Regex.Matches(contents, @"(?m)^--- !u!(\d+) &(-?\d+)(?: stripped)?\r?$").Cast<Match>().ToArray();
            var records = new Dictionary<string, string>(StringComparer.Ordinal);
            var classes = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int index = 0; index < headers.Length; index++)
            {
                var header = headers[index]; string id = header.Groups[2].Value;
                if (records.ContainsKey(id)) throw new InvalidOperationException("serialized_slot_identity_ambiguous: duplicate record " + id);
                records.Add(id, contents.Substring(header.Index, (index + 1 < headers.Length ? headers[index + 1].Index : contents.Length) - header.Index));
                classes.Add(id, header.Groups[1].Value);
            }
            if (!records.TryGetValue(gameObjectId, out string gameObjectRecord) || classes[gameObjectId] != "1")
                throw new InvalidOperationException("serialized_loss_evidence_unavailable: text GameObject record required.");
            var lists = Regex.Matches(gameObjectRecord, @"(?m)^  m_Component:\r?\n((?:  - component: \{fileID: -?\d+\}\r?\n)+)");
            if (lists.Count != 1) throw new InvalidOperationException("serialized_slot_identity_ambiguous: component list");
            var slots = Regex.Matches(lists[0].Groups[1].Value, @"fileID: (-?\d+)").Cast<Match>().Select(match => match.Groups[1].Value).ToArray();
            var retained = new HashSet<string>(retainedIds, StringComparer.Ordinal);
            if (retained.Count != retainedIds.Length || slots.Distinct(StringComparer.Ordinal).Count() != slots.Length ||
                slots.Length != retained.Count + missingCount || retained.Except(slots, StringComparer.Ordinal).Any())
                throw new InvalidOperationException("serialized_slot_identity_ambiguous: component identities");
            var loss = new List<string>();
            for (int index = 0; index < slots.Length; index++)
            {
                string id = slots[index]; if (retained.Contains(id)) continue;
                if (!records.TryGetValue(id, out string record) || classes[id] != "114")
                    throw new InvalidOperationException("serialized_loss_evidence_unavailable: MonoBehaviour record " + id);
                var owners = Regex.Matches(record, @"(?m)^  m_GameObject: \{fileID: (-?\d+)\}\r?$");
                if (owners.Count != 1 || owners[0].Groups[1].Value != gameObjectId)
                    throw new InvalidOperationException("serialized_loss_identity_mismatch: GameObject " + id);
                var scripts = Regex.Matches(record, @"(?m)^  m_Script: \{fileID: (-?\d+)(?:, guid: ([0-9a-fA-F]{32}), type: 3)?\}\r?$");
                if (scripts.Count != 1) throw new InvalidOperationException("serialized_loss_evidence_unavailable: script reference " + id);
                var script = scripts[0];
                if (!long.TryParse(script.Groups[1].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long scriptId))
                    throw new InvalidOperationException("serialized_loss_evidence_unavailable: script fileID " + id);
                string guid = script.Groups[2].Value;
                if (scriptId != 0)
                {
                    if (guid.Length == 0) throw new InvalidOperationException("serialized_loss_evidence_unavailable: script GUID " + id);
                    string scriptPath = AssetDatabase.GUIDToAssetPath(guid);
                    if (!string.IsNullOrEmpty(scriptPath))
                        foreach (var value in AssetDatabase.LoadAllAssetsAtPath(scriptPath))
                            if (value != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string actualGuid, out long actualId) &&
                                string.Equals(actualGuid, guid, StringComparison.OrdinalIgnoreCase) && actualId == scriptId &&
                                (!(value is MonoScript monoScript) || monoScript.GetClass() != null))
                                throw new InvalidOperationException("serialized_loss_identity_mismatch: script resolves " + id);
                }
                loss.Add("serializedSlot=" + index + " fileID=" + id + "\n" + record);
            }
            if (loss.Count != missingCount) throw new InvalidOperationException("serialized_slot_identity_ambiguous: missing count");
            return loss.ToArray();
        }
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan; var writePaths = plan.Targets.Select(target => target.Path).Distinct().ToArray();
            var preflight = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false, writePaths); context.WaitFor(preflight); yield return null;
            AssetOperationAssets.RequireSame(plan.Baseline, preflight.GetAwaiter().GetResult());
            GameObject root = null; context.ObserveResources(() => root != null);
            foreach (var group in plan.Targets.GroupBy(target => target.Path))
            {
                string path = group.Key; context.Boundary(); context.CurrentPath = path; AssetOperationAssets.RequireClean(path); AssetOperationAssets.RequireWritable(path);
                root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    foreach (var target in group)
                    {
                        var go = (GameObject)AssetOperationAssets.FindPrefabObject(root, path, target.Id);
                        if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(go) != target.Count) throw new InvalidOperationException("baseline_changed: missing slots " + target.Id);
                        int removed = GameObjectUtility.RemoveMonoBehavioursWithMissingScript(go);
                        if (removed != target.Count) throw new InvalidOperationException("missing_slot_removal_mismatch: " + target.Id);
                    }
                    var check = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false, writePaths); context.WaitFor(check); yield return null;
                    AssetOperationAssets.RequireSame(plan.Baseline, check.GetAwaiter().GetResult()); context.Boundary(); AssetOperationAssets.RequireClean(path);
                    context.MarkEffectDispatched(); PrefabUtility.SaveAsPrefabAsset(root, path, out bool saved);
                    if (!saved) throw new InvalidOperationException("save_failed: " + path); context.MarkSaved();
                }
                finally { context.ReleaseOwned(() => { PrefabUtility.UnloadPrefabContents(root); root = null; AssetOperationAssets.ClearPrefabIdentity(); }); }
                context.Boundary(); root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    foreach (var target in group)
                    {
                        var go = (GameObject)AssetOperationAssets.FindPrefabObject(root, path, target.Id);
                        if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(go) != 0 || !go.GetComponents<Component>().Select(component => AssetOperationAssets.PrefabObjectId(component, path)).SequenceEqual(target.RetainedComponents))
                            throw new InvalidOperationException("verification_failed: component slots " + target.Id);
                        context.Items.Single(item => item.assetPath == path && item.objectId == target.Id).status = "verified";
                    }
                    context.MarkVerified();
                }
                finally { context.ReleaseOwned(() => { PrefabUtility.UnloadPrefabContents(root); root = null; AssetOperationAssets.ClearPrefabIdentity(); }); }
                var savedHash = AssetOperationAssets.HashAsync(new[] { path }); context.WaitFor(savedHash); yield return null;
                foreach (var pair in savedHash.GetAwaiter().GetResult()) plan.Baseline[pair.Key] = pair.Value;
            }
            context.MarkEffectsVerified();
        }
    }
}
