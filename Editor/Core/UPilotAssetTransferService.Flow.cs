using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;

namespace CodingRiver.UPilot
{
    internal static partial class UPilotAssetTransferService
    {
        [Serializable] internal sealed class FrozenFlowTransfer
        {
            public string projectRoot, sourcePath, destinationPath, sourceAbsolute, destinationAbsolute, parentPath, parentGuid;
            public string sourceGuid, destinationGuid, assetType, sourceSha256, sourceMetaSha256, destinationMetaSha256, stageKey, stagedAsset, stagedMeta;
            public long sourceBytes, sourceWriteTicks, metaBytes, metaWriteTicks, stagedWriteTicks, stagedMetaWriteTicks;
            public bool move, prepared, staged, assetPublished, metaPublished, importDispatched, imported, verified;
        }
        internal static FrozenFlowTransfer FreezeFlowTransfer(string projectRoot, string source, string destination, bool move, string expectedGuid, string resourceKey)
        {
            UPilotAssetService.ValidateStepAssetPath(source); UPilotAssetService.ValidateStepAssetPath(destination);
            if (Overlaps(source, destination)) throw new InvalidDataException("FLOW_ASSET_TRANSFER_PATH_OVERLAP");
            string sourceGuid = AssetDatabase.AssetPathToGUID(source, AssetPathToGUIDOptions.OnlyExistingAssets);
            if (string.IsNullOrEmpty(sourceGuid) || AssetDatabase.IsValidFolder(source)
                || !string.IsNullOrEmpty(expectedGuid) && sourceGuid != expectedGuid || AssetDatabase.GUIDToAssetPath(sourceGuid) != source)
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_SOURCE_IDENTITY");
            if (!string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(destination, AssetPathToGUIDOptions.OnlyExistingAssets)))
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_DESTINATION_EXISTS");
            string parent = destination.Substring(0, destination.LastIndexOf('/'));
            if (!AssetDatabase.IsValidFolder(parent)) throw new InvalidDataException("FLOW_ASSET_TRANSFER_PARENT_MISSING");
            RequireFlowSourceDatabase(source, destination, parent, sourceGuid);
            using var sha = SHA256.Create();
            string key = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(resourceKey)).Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
            string stage = Path.Combine(UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowAssetTransfers, projectRoot), key);
            return new FrozenFlowTransfer { projectRoot = projectRoot, sourcePath = source, destinationPath = destination,
                sourceAbsolute = Absolute(projectRoot, source), destinationAbsolute = Absolute(projectRoot, destination),
                parentPath = parent, parentGuid = AssetDatabase.AssetPathToGUID(parent, AssetPathToGUIDOptions.OnlyExistingAssets),
                sourceGuid = sourceGuid, destinationGuid = move ? sourceGuid : Guid.NewGuid().ToString("N"), stageKey = key, move = move, assetType = AssetDatabase.GetMainAssetTypeAtPath(source)?.FullName ?? "Unknown",
                stagedAsset = Path.Combine(stage, "asset"), stagedMeta = Path.Combine(stage, "asset.meta") };
        }
        internal static void PrepareFlowTransferDisk(FrozenFlowTransfer frozen, Action guard)
        {
            guard(); RequireFrozenFlowPaths(frozen);
            RequireAbsent(frozen.destinationAbsolute); RequireAbsent(frozen.destinationAbsolute + ".meta");
            if (Directory.Exists(frozen.sourceAbsolute)) throw new InvalidDataException("FLOW_ASSET_TRANSFER_FILE_REQUIRED");
            var source = new FileInfo(frozen.sourceAbsolute); var meta = new FileInfo(frozen.sourceAbsolute + ".meta");
            guard(); frozen.sourceBytes = source.Length; frozen.sourceWriteTicks = source.LastWriteTimeUtc.Ticks;
            frozen.metaBytes = meta.Length; frozen.metaWriteTicks = meta.LastWriteTimeUtc.Ticks;
            if (ReadFlowGuid(frozen.sourceAbsolute + ".meta", guard) != frozen.sourceGuid)
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_SOURCE_GUID_CHANGED");
            frozen.sourceSha256 = HashFlowFile(frozen.sourceAbsolute, guard); frozen.sourceMetaSha256 = HashFlowFile(frozen.sourceAbsolute + ".meta", guard);
            guard(); frozen.prepared = true;
        }
        internal static void StageFlowTransfer(FrozenFlowTransfer frozen, Action guard)
        {
            guard(); if (!frozen.prepared || frozen.staged || frozen.assetPublished || frozen.importDispatched)
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_NOT_REPLAYABLE");
            RequireFrozenFlowPaths(frozen);
            RequireAbsent(frozen.destinationAbsolute); RequireAbsent(frozen.destinationAbsolute + ".meta");
            if (HashFlowFile(frozen.sourceAbsolute, guard) != frozen.sourceSha256
                || HashFlowFile(frozen.sourceAbsolute + ".meta", guard) != frozen.sourceMetaSha256)
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_FROZEN_SOURCE_CHANGED");
            if (!frozen.move)
            {
                guard(); UPilotPlayModeCompilePolicy.RejectLinks(frozen.stagedAsset); UPilotPlayModeCompilePolicy.RejectLinks(frozen.stagedMeta);
                string stageDirectory = Path.GetDirectoryName(frozen.stagedAsset);
                guard(); RequireAbsent(stageDirectory);
                Directory.CreateDirectory(stageDirectory);
                CopyFlowFile(frozen.sourceAbsolute, frozen.stagedAsset, guard);
                WriteFlowCopyMeta(frozen, guard);
                if (HashFlowFile(frozen.stagedAsset, guard) != frozen.sourceSha256 || HashFlowFile(frozen.stagedMeta, guard) != frozen.destinationMetaSha256)
                    throw new InvalidDataException("FLOW_ASSET_TRANSFER_STAGING_CHANGED");
                frozen.stagedWriteTicks = File.GetLastWriteTimeUtc(frozen.stagedAsset).Ticks;
                frozen.stagedMetaWriteTicks = File.GetLastWriteTimeUtc(frozen.stagedMeta).Ticks;
            }
            guard(); frozen.staged = true;
        }
        internal static void ImportFlowTransfer(FrozenFlowTransfer frozen, Action guard)
        {
            guard(); if (!frozen.staged || frozen.assetPublished || frozen.metaPublished || frozen.importDispatched)
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_IMPORT_NOT_REPLAYABLE");
            RequireReady();
            RequireFrozenFlowPaths(frozen);
            if (AssetDatabase.AssetPathToGUID(frozen.sourcePath, AssetPathToGUIDOptions.OnlyExistingAssets) != frozen.sourceGuid
                || AssetDatabase.GUIDToAssetPath(frozen.sourceGuid) != frozen.sourcePath
                || AssetDatabase.AssetPathToGUID(frozen.parentPath, AssetPathToGUIDOptions.OnlyExistingAssets) != frozen.parentGuid)
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_ORIGINAL_IDENTITY_CHANGED");
            RequireAbsent(frozen.destinationAbsolute); RequireAbsent(frozen.destinationAbsolute + ".meta");
            RequireFlowSourceDatabase(frozen.sourcePath, frozen.destinationPath, frozen.parentPath, frozen.sourceGuid);
            if (!string.IsNullOrEmpty(AssetDatabase.GUIDToAssetPath(frozen.destinationGuid)) && !frozen.move)
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_DESTINATION_GUID_OCCUPIED");
            RequireFlowStat(frozen.sourceAbsolute, frozen.sourceBytes, frozen.sourceWriteTicks);
            RequireFlowStat(frozen.sourceAbsolute + ".meta", frozen.metaBytes, frozen.metaWriteTicks);
            if (!frozen.move)
            {
                RequireFlowStat(frozen.stagedAsset, frozen.sourceBytes, frozen.stagedWriteTicks);
                RequireFlowStat(frozen.stagedMeta, frozen.metaBytes, frozen.stagedMetaWriteTicks);
            }
            // Only same-project rename operations run here. No file copying/hashing, Task, private receipt or refresh loop.
            guard(); File.Move(frozen.move ? frozen.sourceAbsolute : frozen.stagedAsset, frozen.destinationAbsolute); frozen.assetPublished = true;
            guard(); File.Move(frozen.move ? frozen.sourceAbsolute + ".meta" : frozen.stagedMeta, frozen.destinationAbsolute + ".meta"); frozen.metaPublished = true;
            guard(); frozen.importDispatched = true; RefreshAssets(); frozen.imported = true;
            RequireFlowDatabase(frozen); // The accepted GUID is never replaced with a post-refresh observation.
        }
        internal static void RequireFlowDatabase(FrozenFlowTransfer frozen)
        {
            if (!frozen.imported || string.IsNullOrEmpty(frozen.destinationGuid)
                || AssetDatabase.AssetPathToGUID(frozen.destinationPath, AssetPathToGUIDOptions.OnlyExistingAssets) != frozen.destinationGuid
                || AssetDatabase.GUIDToAssetPath(frozen.destinationGuid) != frozen.destinationPath
                || frozen.move && (frozen.destinationGuid != frozen.sourceGuid || !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(frozen.sourcePath, AssetPathToGUIDOptions.OnlyExistingAssets)))
                || !frozen.move && (frozen.destinationGuid == frozen.sourceGuid
                    || AssetDatabase.AssetPathToGUID(frozen.sourcePath, AssetPathToGUIDOptions.OnlyExistingAssets) != frozen.sourceGuid
                    || AssetDatabase.GUIDToAssetPath(frozen.sourceGuid) != frozen.sourcePath))
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_DATABASE_UNVERIFIED");
        }
        internal static void VerifyFlowTransferDisk(FrozenFlowTransfer frozen, Action guard)
        {
            guard(); RequireFrozenFlowPaths(frozen); if (!frozen.imported || HashFlowFile(frozen.destinationAbsolute, guard) != frozen.sourceSha256
                || ReadFlowGuid(frozen.destinationAbsolute + ".meta", guard) != frozen.destinationGuid)
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_DESTINATION_UNVERIFIED");
            if (frozen.move)
            {
                if (File.Exists(frozen.sourceAbsolute) || File.Exists(frozen.sourceAbsolute + ".meta") || frozen.destinationGuid != frozen.sourceGuid)
                    throw new InvalidDataException("FLOW_ASSET_TRANSFER_MOVE_UNVERIFIED");
            }
            else if (HashFlowFile(frozen.sourceAbsolute, guard) != frozen.sourceSha256
                || HashFlowFile(frozen.sourceAbsolute + ".meta", guard) != frozen.sourceMetaSha256
                || ReadFlowGuid(frozen.sourceAbsolute + ".meta", guard) != frozen.sourceGuid || frozen.sourceGuid == frozen.destinationGuid)
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_COPY_UNVERIFIED");
            if (!frozen.move)
            {
                string directory = Path.GetDirectoryName(frozen.stagedAsset);
                guard();
                if (Directory.Exists(directory)) Directory.Delete(directory, false);
            }
            guard(); frozen.verified = true;
        }
        private static void RequireFlowSourceDatabase(string source, string destination, string parent, string guid)
        {
            // Reuse the original read-only unsaved importer/object/Scene/Prefab checks; never save or repair them.
            ValidateDatabase(new List<Item> { new Item { source = source, destination = destination, parent = parent,
                entries = { new Entry { source = source, guid = guid, folder = false } } } });
        }
        private static void RequireFrozenFlowPaths(FrozenFlowTransfer frozen)
        {
            if (frozen == null || frozen.stageKey == null || frozen.stageKey.Length != 64 || frozen.stageKey.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')))
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_STAGE_IDENTITY_INVALID");
            string root = Path.GetFullPath(frozen.projectRoot);
            string stage = Path.Combine(UPilotOutputPaths.Resolve(UPilotOutputPaths.FlowAssetTransfers, root), frozen.stageKey);
            string legacy = Path.Combine(UPilotOutputPaths.Resolve(UPilotOutputPaths.LegacyState + "/FlowAssetTransfers", root), frozen.stageKey);
            if (Path.Combine(legacy, "asset") == frozen.stagedAsset) stage = legacy;
            if (root != frozen.projectRoot || Absolute(root, frozen.sourcePath) != frozen.sourceAbsolute
                || Absolute(root, frozen.destinationPath) != frozen.destinationAbsolute || Path.Combine(stage, "asset") != frozen.stagedAsset
                || Path.Combine(stage, "asset.meta") != frozen.stagedMeta || frozen.sourceGuid?.Length != 32 || frozen.destinationGuid?.Length != 32
                || frozen.move && frozen.destinationGuid != frozen.sourceGuid || !frozen.move && frozen.destinationGuid == frozen.sourceGuid)
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_FROZEN_PATH_IDENTITY_INVALID");
            UPilotPlayModeCompilePolicy.RejectLinks(frozen.sourceAbsolute); UPilotPlayModeCompilePolicy.RejectLinks(frozen.sourceAbsolute + ".meta");
            UPilotPlayModeCompilePolicy.RejectLinks(frozen.destinationAbsolute); UPilotPlayModeCompilePolicy.RejectLinks(frozen.destinationAbsolute + ".meta");
            UPilotPlayModeCompilePolicy.RejectLinks(frozen.stagedAsset); UPilotPlayModeCompilePolicy.RejectLinks(frozen.stagedMeta);
        }
        private static void WriteFlowCopyMeta(FrozenFlowTransfer frozen, Action guard)
        {
            guard(); using var input = new FileStream(frozen.sourceAbsolute + ".meta", FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > 1024 * 1024) throw new InvalidDataException("FLOW_ASSET_TRANSFER_META_TOO_LARGE");
            using var content = new MemoryStream(); byte[] buffer = new byte[4096];
            while (true) { guard(); int count = input.Read(buffer, 0, buffer.Length); if (count == 0) break; content.Write(buffer, 0, count); }
            byte[] original = content.ToArray();
            using (var sha = SHA256.Create())
                if (string.Concat(sha.ComputeHash(original).Select(value => value.ToString("x2", CultureInfo.InvariantCulture))) != frozen.sourceMetaSha256)
                    throw new InvalidDataException("FLOW_ASSET_TRANSFER_SOURCE_META_CHANGED");
            var encoding = new UTF8Encoding(false, true); string text = encoding.GetString(original); var matches = MetaGuid.Matches(text);
            if (matches.Count != 1 || matches[0].Groups[1].Value.ToLowerInvariant() != frozen.sourceGuid)
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_SOURCE_GUID_CHANGED");
            var group = matches[0].Groups[1];
            byte[] rewritten = encoding.GetBytes(text.Substring(0, group.Index) + frozen.destinationGuid + text.Substring(group.Index + group.Length));
            guard(); using (var output = new FileStream(frozen.stagedMeta, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { guard(); output.Write(rewritten, 0, rewritten.Length); guard(); output.Flush(true); }
            frozen.destinationMetaSha256 = HashFlowFile(frozen.stagedMeta, guard);
            using (var sha = SHA256.Create())
                if (frozen.destinationMetaSha256 != string.Concat(sha.ComputeHash(rewritten).Select(value => value.ToString("x2", CultureInfo.InvariantCulture))))
                    throw new InvalidDataException("FLOW_ASSET_TRANSFER_COPY_META_READBACK_FAILED");
            if (ReadFlowGuid(frozen.stagedMeta, guard) != frozen.destinationGuid)
                throw new InvalidDataException("FLOW_ASSET_TRANSFER_COPY_META_GUID_CHANGED");
        }
        private static void RequireFlowStat(string path, long length, long ticks)
        {
            var current = new FileInfo(path);
            if (current.Length != length || current.LastWriteTimeUtc.Ticks != ticks) throw new InvalidDataException("FLOW_ASSET_TRANSFER_FILE_CHANGED");
        }
        private static string HashFlowFile(string path, Action guard)
        {
            guard(); UPilotPlayModeCompilePolicy.RejectLinks(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sha = SHA256.Create(); byte[] buffer = new byte[65536];
            while (true) { guard(); int count = stream.Read(buffer, 0, buffer.Length); if (count == 0) break; sha.TransformBlock(buffer, 0, count, null, 0); }
            guard(); sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return string.Concat(sha.Hash.Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
        }
        private static string ReadFlowGuid(string path, Action guard)
        {
            guard(); using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > 1024 * 1024) throw new InvalidDataException("FLOW_ASSET_TRANSFER_META_TOO_LARGE");
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true)); var text = new StringBuilder(); char[] buffer = new char[4096];
            while (true) { guard(); int count = reader.Read(buffer, 0, buffer.Length); if (count == 0) break; text.Append(buffer, 0, count); if (text.Length > 1024 * 1024) throw new InvalidDataException("FLOW_ASSET_TRANSFER_META_TOO_LARGE"); }
            var matches = MetaGuid.Matches(text.ToString());
            if (matches.Count != 1) throw new InvalidDataException("FLOW_ASSET_TRANSFER_META_GUID_INVALID");
            return matches[0].Groups[1].Value.ToLowerInvariant();
        }
        private static void CopyFlowFile(string source, string destination, Action guard)
        {
            guard(); using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            guard(); using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None); byte[] buffer = new byte[65536];
            while (true) { guard(); int count = input.Read(buffer, 0, buffer.Length); if (count == 0) break; guard(); output.Write(buffer, 0, count); }
            guard(); output.Flush(true); guard();
        }
    }
}
