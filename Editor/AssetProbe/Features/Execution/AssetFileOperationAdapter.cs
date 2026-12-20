// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class AssetFileOperationAdapter : IAssetOperationAdapter
    {
        private readonly string _operation;
        internal AssetFileOperationAdapter(string operation) { _operation = operation; }
        private sealed class Entry { internal string Guid, Source, Target, Temporary, ItemId; }
        private sealed class Plan { internal Entry[] Entries; internal AssetExecutionStamp[] Stamps; internal bool StagedMove; internal Dictionary<string, string> CopyGuids; }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor
        {
            id = _operation, version = "1", label = _operation, kind = "write", available = true, previewRequired = true,
            previewTimeoutSeconds = _operation == "asset_delete" ? 300 : AssetOperationCatalog.DefaultPreviewTimeoutSeconds,
            schema = _operation == "asset_copy" ? AssetExecutionJson.Schema<AssetCopyParameters>() : _operation == "asset_move" ? AssetExecutionJson.Schema<AssetMoveParameters>() : AssetExecutionJson.Schema<AssetDeleteParameters>(),
            parameterType = (_operation == "asset_copy" ? typeof(AssetCopyParameters) : _operation == "asset_move" ? typeof(AssetMoveParameters) : typeof(AssetDeleteParameters)).AssemblyQualifiedName,
            targets = "Explicit Assets GUIDs and frozen folder members", effects = _operation,
            limitation = "Copy preserves source file content and serialized dependency identities; no batch reference remapping. First failure stops without rollback. Delete blocks known external references; dynamic/string/Addressables coverage is unknown."
        };

        public IEnumerator Preview(AssetOperationContext context, string parametersJson)
        {
            Entry[] entries;
            if (_operation == "asset_delete")
            {
                var request = AssetExecutionJson.Read<AssetDeleteParameters>(parametersJson);
                if (request.assetGuids == null || request.assetGuids.Length == 0) throw new ArgumentException("assetGuids is required.");
                entries = request.assetGuids.Select(g => new Entry { Guid = g, Source = AssetExecutionPaths.GuidPath(g), ItemId = Guid.NewGuid().ToString("N") }).ToArray();
            }
            else
            {
                var mappings = _operation == "asset_copy" ? AssetExecutionJson.Read<AssetCopyParameters>(parametersJson).mappings
                    : AssetExecutionJson.Read<AssetMoveParameters>(parametersJson).mappings;
                if (mappings == null || mappings.Length == 0 || mappings.Any(m => m == null)) throw new ArgumentException("mappings is required.");
                entries = mappings.Select(m => new Entry { Guid = m.sourceGuid, Source = AssetExecutionPaths.GuidPath(m.sourceGuid),
                    Target = AssetExecutionPaths.PathInAssets(m.targetPath), ItemId = Guid.NewGuid().ToString("N") }).ToArray();
                if (entries.Select(e => e.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length) throw new ArgumentException("Destination paths must be unique.");
            }
            AssetExecutionPaths.RejectOverlappingRoots(entries.Select(e => e.Source).ToArray());
            var plan = new Plan { Entries = entries, Stamps = AssetExecutionPaths.Capture(AssetExecutionPaths.Expand(entries.Select(e => e.Source))) };
            if (_operation == "asset_copy") plan.CopyGuids = plan.Stamps.ToDictionary(s => s.Path, _ => Guid.NewGuid().ToString("N"), StringComparer.Ordinal);
            foreach (var stamp in plan.Stamps.Where(s => !s.Folder)) { AssetOperationAssets.RequireClean(stamp.Path); if (_operation != "asset_copy") AssetOperationAssets.RequireWritable(stamp.Path); }
            var hash = AssetExecutionPaths.HashAsync(plan.Stamps); context.WaitFor(hash); yield return null;
            if (!hash.IsCompleted) throw new InvalidOperationException("Original source hashing has not completed.");
            hash.GetAwaiter().GetResult(); context.Boundary(); AssetExecutionPaths.VerifyIdentities(plan.Stamps);
            if (_operation != "asset_delete")
            {
                plan.StagedMove = _operation == "asset_move" && entries.Any(e => entries.Any(s => string.Equals(s.Source, e.Target, StringComparison.OrdinalIgnoreCase)));
                foreach (var entry in entries)
                {
                    if (entry.Source == entry.Target) throw new ArgumentException("Source and destination are identical: " + entry.Source);
                    if (entries.Any(s => entry.Target.StartsWith(s.Source + "/", StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("A destination cannot be inside a moving/copied source root.");
                    bool occupiedBySource = _operation == "asset_move" && entries.Any(s => string.Equals(s.Source, entry.Target, StringComparison.OrdinalIgnoreCase));
                    AssetExecutionPaths.RequireDestination(entry.Target, occupiedBySource);
                    if (plan.StagedMove)
                    {
                        entry.Temporary = Path.GetDirectoryName(entry.Source)?.Replace('\\', '/') + "/_UPilotMove_" + Guid.NewGuid().ToString("N") + Path.GetExtension(entry.Source);
                        AssetExecutionPaths.RequireDestination(entry.Temporary);
                    }
                }
            }
            var external = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (_operation == "asset_delete")
            {
                var inspect = FindExternalReferences(context, plan.Stamps.Select(s => s.Path).ToHashSet(StringComparer.Ordinal), external);
                while (inspect.MoveNext()) yield return inspect.Current;
            }
            foreach (var entry in entries)
            {
                var blocked = external.Where(p => p.Key == entry.Source || p.Key.StartsWith(entry.Source + "/", StringComparison.Ordinal)).SelectMany(p => p.Value).Distinct().ToArray();
                context.AddItem(new AssetOperationItem { itemId = entry.ItemId, assetPath = entry.Source, sourceAssetPath = entry.Source,
                    kind = blocked.Length == 0 ? "direct" : "blocked", status = "planned", beforeJson = JsonUtility.ToJson(new PathEvidence { guid = entry.Guid, path = entry.Source }),
                    afterJson = JsonUtility.ToJson(new PathEvidence { guid = _operation == "asset_copy" ? plan.CopyGuids[entry.Source] : entry.Guid, path = entry.Target, temporaryPath = entry.Temporary }),
                    reason = blocked.Length > 0 ? "known_external_references: " + string.Join(", ", blocked) : _operation == "asset_delete" ? "Dynamic/string/Addressables references are not covered." :
                        _operation == "asset_copy" ? "preserve_source_content_and_references: new GUID; no batch remapping. Any importer transformation fails verification; actual output is retained." : "" });
            }
            context.SetProgress(plan.Stamps.Length, plan.Stamps.Length);
            context.CompletePreview(plan);
        }

        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan;
            context.Boundary(); AssetExecutionPaths.VerifyIdentities(plan.Stamps);
            foreach (var stamp in plan.Stamps.Where(s => !s.Folder)) { AssetOperationAssets.RequireClean(stamp.Path); if (_operation != "asset_copy") AssetOperationAssets.RequireWritable(stamp.Path); }
            var verification = AssetExecutionPaths.VerifyBytesAsync(plan.Stamps); context.WaitFor(verification); yield return null;
            if (!verification.IsCompleted) throw new InvalidOperationException("Original source verification has not completed.");
            verification.GetAwaiter().GetResult(); context.Boundary(); AssetExecutionPaths.VerifyIdentities(plan.Stamps);
            if (_operation == "asset_delete")
            {
                var external = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                var inspect = FindExternalReferences(context, plan.Stamps.Select(s => s.Path).ToHashSet(StringComparer.Ordinal), external);
                while (inspect.MoveNext()) yield return inspect.Current;
                if (external.Count != 0) throw new InvalidOperationException("delete_blocked: known references exist outside the selected deletion set.");
            }
            if (plan.StagedMove)
            {
                foreach (var entry in plan.Entries)
                {
                    context.Boundary(); context.CurrentPath = entry.Source; AssetExecutionPaths.RequireDestination(entry.Temporary);
                    context.MarkEffectDispatched(); Move(entry.Source, entry.Temporary);
                    context.Items.First(i => i.itemId == entry.ItemId).status = "moved_to_declared_temporary_path";
                    context.Boundary(); if (AssetDatabase.GUIDToAssetPath(entry.Guid) != entry.Temporary) throw new InvalidOperationException("Temporary move identity verification failed.");
                    yield return null;
                }
            }
            foreach (var entry in plan.Entries)
            {
                context.Boundary(); context.CurrentPath = entry.Source;
                var row = context.Items.First(i => i.itemId == entry.ItemId);
                string source = plan.StagedMove ? entry.Temporary : entry.Source;
                if (_operation != "asset_delete") AssetExecutionPaths.RequireDestination(entry.Target);
                var copyMetaHashes = new Dictionary<string, string>(StringComparer.Ordinal);
                context.MarkEffectDispatched();
                if (_operation == "asset_copy")
                {
                    // CopyAsset rewrites serialized m_Name. The declared policy instead copies bytes once,
                    // preserving all metadata bytes except the predeclared new GUID. There is no repair pass.
                    bool reloadLocked = false, refreshSuppressed = false;
                    context.ObserveResources(() => reloadLocked || refreshSuppressed);
                    try
                    {
                        EditorApplication.LockReloadAssemblies(); reloadLocked = true;
                        AssetDatabase.DisallowAutoRefresh(); refreshSuppressed = true;
                        string assetsRoot = Path.GetFullPath(Application.dataPath);
                        string projectRoot = Path.GetDirectoryName(assetsRoot);
                        foreach (var stamp in plan.Stamps.Where(s => s.Path == entry.Source || s.Path.StartsWith(entry.Source + "/", StringComparison.Ordinal)))
                        {
                            context.Boundary(); string target = entry.Target + stamp.Path.Substring(entry.Source.Length);
                            string newGuid = plan.CopyGuids[stamp.Path];
                            if (!string.IsNullOrEmpty(AssetDatabase.GUIDToAssetPath(newGuid))) throw new InvalidOperationException("Frozen copy GUID is already occupied.");
                            var copy = CopyFileAndMetaAsync(Path.GetFullPath(Path.Combine(projectRoot, stamp.Path)),
                                Path.GetFullPath(Path.Combine(projectRoot, target)), assetsRoot, stamp, newGuid);
                            context.WaitFor(copy); yield return null;
                            if (!copy.IsCompleted) throw new InvalidOperationException("Original raw copy has not completed.");
                            copyMetaHashes.Add(target + ".meta", copy.GetAwaiter().GetResult()); context.Boundary();
                        }
                    }
                    finally
                    {
                        if (refreshSuppressed) context.ReleaseOwned(() => { AssetDatabase.AllowAutoRefresh(); refreshSuppressed = false; });
                        if (reloadLocked) context.ReleaseOwned(() => { EditorApplication.UnlockReloadAssemblies(); reloadLocked = false; });
                    }
                    if (refreshSuppressed || reloadLocked) throw new InvalidOperationException("Raw copy resource release is unverified; import was not dispatched.");
                    context.Boundary();
                    foreach (var stamp in plan.Stamps.Where(s => s.Path == entry.Source || s.Path.StartsWith(entry.Source + "/", StringComparison.Ordinal)))
                    {
                        context.BeginOwnedEditorTransition();
                        AssetDatabase.ImportAsset(entry.Target + stamp.Path.Substring(entry.Source.Length), ImportAssetOptions.ForceSynchronousImport);
                        var waiting = context.WaitForOwnedEditorTransition(); while (waiting.MoveNext()) yield return waiting.Current;
                        context.EndOwnedEditorTransition();
                    }
                }
                else if (_operation == "asset_move") Move(source, entry.Target);
                else if (!AssetDatabase.DeleteAsset(source)) throw new InvalidOperationException("AssetDatabase.DeleteAsset failed: " + source);
                context.MarkSaved(); row.status = "changed";
                context.Boundary();
                foreach (var stamp in plan.Stamps.Where(s => s.Path == entry.Source || s.Path.StartsWith(entry.Source + "/", StringComparison.Ordinal)))
                {
                    if (_operation == "asset_delete")
                    {
                        // Unity may retain GUIDToAssetPath mappings for assets deleted in this Editor session.
                        // Resolve that mapping only as a candidate; OnlyExistingAssets determines live identity.
                        string mapped = AssetDatabase.GUIDToAssetPath(stamp.Guid);
                        bool guidStillExists = !string.IsNullOrEmpty(mapped) && AssetDatabase.AssetPathToGUID(mapped, AssetPathToGUIDOptions.OnlyExistingAssets) == stamp.Guid;
                        if (guidStillExists || !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(stamp.Path, AssetPathToGUIDOptions.OnlyExistingAssets)) ||
                            File.Exists(stamp.Path) || Directory.Exists(stamp.Path) || File.Exists(stamp.Path + ".meta") || Directory.Exists(stamp.Path + ".meta"))
                            throw new InvalidOperationException("Delete verification failed: " + stamp.Path + "; liveGuid=" + guidStillExists + "; mapped=" + mapped);
                    }
                    else
                    {
                        string target = entry.Target + stamp.Path.Substring(entry.Source.Length);
                        string actual = AssetDatabase.AssetPathToGUID(target);
                        if (string.IsNullOrEmpty(actual) || (_operation == "asset_move" ? actual != stamp.Guid : actual != plan.CopyGuids[stamp.Path])) throw new InvalidOperationException("Result GUID verification failed: " + target);
                        if (_operation == "asset_copy")
                        {
                            if (AssetDatabase.GetMainAssetTypeAtPath(target)?.AssemblyQualifiedName != stamp.AssetType)
                                throw new InvalidOperationException("Copy asset type verification failed: " + target);
                            var dependencies = AssetDatabase.GetDependencies(target, false).Where(p => p != target)
                                .Select(AssetDatabase.AssetPathToGUID).OrderBy(g => g, StringComparer.Ordinal).ToArray();
                            if (!dependencies.SequenceEqual(stamp.DependencyGuids)) throw new InvalidOperationException("Copy reference-preservation verification failed: " + target);
                        }
                    }
                }
                if (_operation == "asset_copy")
                {
                    var files = plan.Stamps.Where(s => !s.Folder && (s.Path == entry.Source || s.Path.StartsWith(entry.Source + "/", StringComparison.Ordinal))).ToArray();
                    var copiedHashes = AssetOperationAssets.HashAsync(files.Select(s => entry.Target + s.Path.Substring(entry.Source.Length)).Concat(copyMetaHashes.Keys), includeMeta: false);
                    context.WaitFor(copiedHashes); yield return null;
                    if (!copiedHashes.IsCompleted) throw new InvalidOperationException("Original copy verification has not completed.");
                    var actualHashes = copiedHashes.GetAwaiter().GetResult(); context.Boundary();
                    foreach (var stamp in files)
                        if (actualHashes[entry.Target + stamp.Path.Substring(entry.Source.Length)] != stamp.Hash)
                            throw new InvalidOperationException("Copy content verification failed: " + stamp.Path);
                    foreach (var pair in copyMetaHashes)
                        if (actualHashes[pair.Key] != pair.Value) throw new InvalidOperationException("Copy metadata verification failed: " + pair.Key);
                }
                context.MarkVerified(); row.status = "verified";
                row.afterJson = JsonUtility.ToJson(new PathEvidence { guid = _operation == "asset_delete" ? "" : AssetDatabase.AssetPathToGUID(entry.Target), path = entry.Target });
                yield return null;
            }
            context.MarkEffectsVerified();
        }

        private static IEnumerator FindExternalReferences(AssetOperationContext context, HashSet<string> selected, Dictionary<string, List<string>> results)
        {
            // The union query has the same direct-dependency semantics as each individual query.
            // A negative batch therefore cannot contain an external reference to the selected set.
            var paths = AssetDatabase.GetAllAssetPaths().Where(path => !selected.Contains(path) && !AssetDatabase.IsValidFolder(path)).ToArray();
            const int batchSize = 64;
            for (int offset = 0; offset < paths.Length; offset += batchSize)
            {
                context.Boundary();
                string[] batch = paths.Skip(offset).Take(batchSize).ToArray();
                bool matches = AssetDatabase.GetDependencies(batch, false).Any(selected.Contains);
                if (!matches) { context.SetProgress(offset + batch.Length, paths.Length); yield return null; continue; }
                for (int i = 0; i < batch.Length; i++)
                {
                    context.Boundary(); string candidate = batch[i];
                    foreach (string dependency in AssetDatabase.GetDependencies(candidate, false))
                        if (selected.Contains(dependency))
                        {
                            if (!results.TryGetValue(dependency, out var refs)) results.Add(dependency, refs = new List<string>());
                            refs.Add(candidate);
                        }
                    context.SetProgress(offset + i + 1, paths.Length); yield return null;
                }
            }
        }
        private static void Move(string source, string target)
        {
            string error = AssetDatabase.MoveAsset(source, target);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException("AssetDatabase.MoveAsset failed: " + error);
        }
        private static Task<string> CopyFileAndMetaAsync(string source, string target, string assetsRoot, AssetExecutionStamp stamp, string newGuid) => Task.Run(() =>
        {
            RequirePhysicalAssetPath(source, assetsRoot); RequirePhysicalAssetPath(source + ".meta", assetsRoot);
            RequirePhysicalAssetPath(target, assetsRoot); RequirePhysicalAssetPath(target + ".meta", assetsRoot);
            if (File.Exists(target) || Directory.Exists(target) || File.Exists(target + ".meta")) throw new IOException("destination_exists: " + target);
            byte[] metadata = File.ReadAllBytes(source + ".meta");
            using var sha = SHA256.Create();
            if (BitConverter.ToString(sha.ComputeHash(metadata)) != stamp.MetaHash) throw new IOException("source_changed: " + stamp.Path + ".meta");
            // ASCII decoding keeps one character per byte; replacement preserves BOM, line endings and every unrelated byte.
            var matches = Regex.Matches(Encoding.ASCII.GetString(metadata), @"^guid: ([0-9a-fA-F]{32})[ \t]*\r?$", RegexOptions.Multiline);
            if (matches.Count != 1 || !string.Equals(matches[0].Groups[1].Value, stamp.Guid, StringComparison.OrdinalIgnoreCase)) throw new IOException("Source meta GUID is not the frozen identity: " + stamp.Path);
            Encoding.ASCII.GetBytes(newGuid).CopyTo(metadata, matches[0].Groups[1].Index);
            if (stamp.Folder) Directory.CreateDirectory(target);
            else File.Copy(source, target, false);
            using (var output = new FileStream(target + ".meta", FileMode.CreateNew, FileAccess.Write, FileShare.None)) output.Write(metadata, 0, metadata.Length);
            return BitConverter.ToString(sha.ComputeHash(metadata));
        });
        private static void RequirePhysicalAssetPath(string path, string assetsRoot)
        {
            if (!path.StartsWith(assetsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new IOException("Copy path escapes Assets.");
            for (string current = path; current != null && current.Length >= assetsRoot.Length; current = Path.GetDirectoryName(current))
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Copy does not follow links: " + current);
        }
        [Serializable] private sealed class PathEvidence { public string guid, path, temporaryPath; }
    }
}
