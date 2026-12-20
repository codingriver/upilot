// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class AssetExecutionStamp
    {
        internal string Guid, Path, Hash, MetaHash;
        internal bool Folder;
        internal string AssetType;
        internal string[] DependencyGuids;
    }

    internal static class AssetExecutionPaths
    {
        internal static string PathInAssets(string path, bool allowRoot = false)
        {
            if (string.IsNullOrEmpty(path) || path.Contains('\\') || path.Contains(':') || path.Split('/').Any(p => p == "" || p == "." || p == "..") ||
                !(path.StartsWith("Assets/", StringComparison.Ordinal) || allowRoot && path == "Assets"))
                throw new ArgumentException("Supply an explicit normalized path inside Assets: " + path);
            if (path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Meta files are owned by AssetDatabase.");
            return path;
        }
        internal static string GuidPath(string guid)
        {
            if (guid == null || guid.Length != 32 || guid.Any(c => !Uri.IsHexDigit(c))) throw new ArgumentException("Expected a 32-character asset GUID.");
            string path = PathInAssets(AssetDatabase.GUIDToAssetPath(guid));
            if (!File.Exists(path) && !Directory.Exists(path)) throw new ArgumentException("Asset no longer exists: " + guid);
            return path;
        }
        internal static string[] Expand(IEnumerable<string> paths)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var all = AssetDatabase.GetAllAssetPaths();
            foreach (string path in paths)
            {
                result.Add(path);
                if (AssetDatabase.IsValidFolder(path)) foreach (string candidate in all)
                    if (candidate.StartsWith(path + "/", StringComparison.Ordinal)) result.Add(candidate);
            }
            if (result.Count > 20000) throw new ArgumentException("Expanded asset scope exceeds 20000 items.");
            return result.OrderBy(p => p, StringComparer.Ordinal).ToArray();
        }
        internal static AssetExecutionStamp[] Capture(string[] paths) => paths.Select(path => new AssetExecutionStamp
        { Guid = AssetDatabase.AssetPathToGUID(path), Path = path, Folder = AssetDatabase.IsValidFolder(path),
            AssetType = AssetDatabase.GetMainAssetTypeAtPath(path)?.AssemblyQualifiedName,
            DependencyGuids = AssetDatabase.GetDependencies(path, false).Where(p => p != path)
                .Select(AssetDatabase.AssetPathToGUID).OrderBy(g => g, StringComparer.Ordinal).ToArray() }).ToArray();

        internal static async Task HashAsync(AssetExecutionStamp[] stamps)
        {
            var paths = stamps.SelectMany(s => s.Folder ? new[] { s.Path + ".meta" } : new[] { s.Path, s.Path + ".meta" });
            var hashes = await AssetOperationAssets.HashAsync(paths, includeMeta: false);
            foreach (var stamp in stamps)
            {
                stamp.Hash = stamp.Folder ? "directory" : hashes[stamp.Path];
                stamp.MetaHash = hashes[stamp.Path + ".meta"];
            }
        }
        internal static async Task VerifyBytesAsync(AssetExecutionStamp[] stamps)
        {
            var paths = stamps.SelectMany(s => s.Folder ? new[] { s.Path + ".meta" } : new[] { s.Path, s.Path + ".meta" });
            var hashes = await AssetOperationAssets.HashAsync(paths, includeMeta: false);
            foreach (var stamp in stamps)
                if ((!stamp.Folder && hashes[stamp.Path] != stamp.Hash) || hashes[stamp.Path + ".meta"] != stamp.MetaHash)
                    throw new InvalidOperationException("source_changed: " + stamp.Path);
        }
        internal static void VerifyIdentities(AssetExecutionStamp[] stamps)
        {
            foreach (var stamp in stamps)
                if (AssetDatabase.GUIDToAssetPath(stamp.Guid) != stamp.Path || AssetDatabase.IsValidFolder(stamp.Path) != stamp.Folder)
                    throw new InvalidOperationException("asset_identity_changed: " + stamp.Path);
            var roots = stamps.Where(s => s.Folder).Select(s => s.Path).ToArray();
            if (roots.Length == 0) return;
            var actual = Expand(roots).Where(p => !roots.Contains(p)).ToHashSet(StringComparer.Ordinal);
            var expected = stamps.Where(s => roots.Any(r => s.Path.StartsWith(r + "/", StringComparison.Ordinal))).Select(s => s.Path).ToHashSet(StringComparer.Ordinal);
            if (!actual.SetEquals(expected)) throw new InvalidOperationException("directory_members_changed");
        }
        internal static void RequireDestination(string target, bool permitExistingSource = false)
        {
            PathInAssets(target);
            string parent = System.IO.Path.GetDirectoryName(target)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(parent) || !AssetDatabase.IsValidFolder(parent)) throw new ArgumentException("Destination parent must be an existing asset folder: " + target);
            if (!permitExistingSource && (File.Exists(target) || Directory.Exists(target) || !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(target))))
                throw new InvalidOperationException("destination_exists: " + target);
        }
        internal static void RejectOverlappingRoots(string[] paths)
        {
            if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length ||
                paths.Any(a => paths.Any(b => a != b && a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase))))
                throw new ArgumentException("Select distinct, non-overlapping asset roots.");
        }
    }
}
