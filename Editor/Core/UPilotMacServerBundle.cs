// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

namespace CodingRiver.UPilot
{
    // Synchronous filesystem/process work. Call only on an owning worker under
    // the caller's original budget; no Unity API, service state or recovery loop.
    internal static partial class UPilotMacServerBundle
    {
        internal sealed class Options
        {
            internal string HomeDirectory;
            internal string ExpectedArchitecture;
            internal string ExpectedArchiveSha256;
            internal Action<string, Metadata, MonotonicProbeBudget, CancellationToken> VerifyWorker;
        }

        internal static Metadata ReadMetadata(string archive, MonotonicProbeBudget budget,
            CancellationToken token = default)
        {
            Check(budget, token);
            using var stream = OpenArchive(archive);
            return Inspect(stream, budget, token);
        }

        internal static string Prepare(string archive, MonotonicProbeBudget budget,
            CancellationToken token = default, Options options = null)
        {
            RequireMac(); Check(budget, token);
            options ??= new Options();
            using var stream = OpenArchive(archive);
            var metadata = Inspect(stream, budget, token);
            if (options.ExpectedArchiveSha256 != null &&
                (!Digest(options.ExpectedArchiveSha256) || metadata.archiveSha256 != options.ExpectedArchiveSha256))
                throw Invalid("Distribution SHA256 differs from its accepted download identity.");
            ValidateHost(metadata, options, budget, token);
            var parent = CacheParent(metadata, options, true, budget, token);
            var destination = Path.Combine(parent, metadata.archiveSha256);
            if (Native.TryStat(destination, out _))
            {
                var existing = VerifyCache(destination, metadata, budget, token);
                (options.VerifyWorker ?? ProbeWorker)(existing, metadata, budget, token);
                VerifyCache(destination, metadata, budget, token);
                CheckArchive(stream, metadata, budget, token);
                return existing;
            }
            var staging = Path.Combine(parent, ".staging-" + Guid.NewGuid().ToString("N"));
            Native.MakeDirectory(staging, 448); // 0700, exclusively owned by this attempt.
            var owned = true;
            try
            {
                Extract(stream, staging, metadata, budget, token);
                var prepared = VerifyCache(staging, metadata, budget, token, staging: true);
                (options.VerifyWorker ?? ProbeWorker)(prepared, metadata, budget, token);
                VerifyCache(staging, metadata, budget, token, staging: true);
                CheckArchive(stream, metadata, budget, token);
                Native.SetMode(staging, 493, true);
                Check(budget, token);
                if (Native.Publish(staging, destination)) owned = false;
                else
                {
                    // Another operation won; its existence is never success.
                    var winner = VerifyCache(destination, metadata, budget, token);
                    (options.VerifyWorker ?? ProbeWorker)(winner, metadata, budget, token);
                    VerifyCache(destination, metadata, budget, token);
                    CheckArchive(stream, metadata, budget, token);
                    Native.RemoveOwnedTree(staging); owned = false;
                }
                Check(budget, token);
                return Path.Combine(destination, RootDirectory, metadata.workerPath);
            }
            catch (Exception original)
            {
                if (owned)
                {
                    if (HasUnverifiedProbeCleanup(original))
                    {
                        var failure = new AggregateException("Mac probe resource release is unverified; owned staging retained: " + staging, original);
                        failure.Data["UPilotMacRetainedStaging"] = staging;
                        throw failure;
                    }
                    try { Native.RemoveOwnedTree(staging); }
                    catch (Exception cleanup) { throw new AggregateException("Mac bundle preparation and owned staging cleanup failed.", original, cleanup); }
                }
                throw;
            }
        }

        // Queries perform no mkdir, chmod, subprocess, extraction or repair.
        internal static string ResolveExistingEntry(string archive, MonotonicProbeBudget budget, Options options = null)
        {
            RequireMac(); Check(budget, default);
            options ??= new Options();
            using var stream = OpenArchive(archive);
            var metadata = Inspect(stream, budget, default);
            ValidateArchitecture(metadata, options);
            var parent = CacheParent(metadata, options, false, budget, default);
            return VerifyCache(Path.Combine(parent, metadata.archiveSha256), metadata, budget, default);
        }

        private static FileStream OpenArchive(string archive) => RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? Native.OpenRead(Path.GetFullPath(archive))
            : new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read);

        private static Metadata Inspect(FileStream stream, MonotonicProbeBudget budget, CancellationToken token)
        {
            stream.Position = 0;
            var archiveDigest = Hash(stream, stream.Length, budget, token);
            var headers = ReadZipLayout(stream, budget, token);
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, true);
            if (zip.Entries.Count != headers.Count) throw Invalid("ZIP reader and directory entry counts disagree.");
            var metaName = RootDirectory + "/bundle.json";
            var metaEntry = zip.GetEntry(metaName) ?? throw Invalid("Missing bundle.json.");
            var raw = ReadMember(metaEntry, MaximumMetadataBytes, budget, token);
            var metadata = ParseMetadata(raw);
            metadata.archiveSha256 = archiveDigest;
            var expected = ValidateMetadata(metadata);
            var archiveEntries = new Dictionary<string, Entry>(StringComparer.Ordinal) {
                [RootDirectory + "/"] = new Entry { type = "directory", mode = 493, sizeBytes = 0 },
                [metaName] = new Entry { type = "file", mode = 420, sizeBytes = raw.Length },
            };
            foreach (var item in expected.Values)
                archiveEntries.Add(RootDirectory + "/" + item.path + (item.type == "directory" ? "/" : ""), item);
            if (archiveEntries.Count != headers.Count || archiveEntries.Keys.Any(name => !headers.ContainsKey(name)))
                throw Invalid("Archive entries differ from exact inventory plus metadata.");
            foreach (var item in zip.Entries)
            {
                Check(budget, token);
                if (!headers.TryGetValue(item.FullName, out var header) || !archiveEntries.TryGetValue(item.FullName, out var wanted))
                    throw Invalid("Unexpected ZIP member.");
                var kind = wanted.type == "file" ? Native.Regular : wanted.type == "directory" ? Native.Directory : Native.Link;
                if (((header.External >> 16) & 0xffff) != (kind | wanted.mode) ||
                    unchecked((uint)item.ExternalAttributes) != header.External || item.Length != wanted.sizeBytes ||
                    item.Length != header.Size || item.CompressedLength != header.Compressed)
                    throw Invalid("ZIP member type/mode/size differs from inventory.");
                using var source = item.Open();
                var digest = Transfer(source, null, wanted.sizeBytes, budget, token, header.Crc);
                if (wanted.type == "file" && wanted.sha256 != null && digest != wanted.sha256)
                    throw Invalid("Payload SHA256 differs from inventory: " + item.FullName);
                if (wanted.type == "symlink" && !ReadMember(item, MaximumPathBytes, budget, token).SequenceEqual(Utf8.GetBytes(wanted.target)))
                    throw Invalid("ZIP symlink target differs from inventory.");
            }
            CheckArchive(stream, metadata, budget, token);
            return metadata;
        }

        private static byte[] ReadMember(ZipArchiveEntry item, int maximum, MonotonicProbeBudget budget, CancellationToken token)
        {
            if (item.Length < 0 || item.Length > maximum) throw Invalid("Member exceeds its read limit.");
            using var source = item.Open();
            using var output = new MemoryStream();
            Transfer(source, output, item.Length, budget, token);
            return output.ToArray();
        }

        private static string CacheParent(Metadata metadata, Options options, bool create,
            MonotonicProbeBudget budget, CancellationToken token)
        {
            var path = Native.CanonicalHome(options.HomeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            foreach (var segment in new[] { "Library", "Caches", "UPilot", "RuntimeCache", "macos", metadata.architecture })
            {
                Check(budget, token);
                path = Path.Combine(path, segment);
                if (create) Native.MakeDirectory(path, 493, allowExisting: true);
                else if (Native.Type(Native.Stat(path)) != Native.Directory) throw Invalid("Cache ancestor is not a real directory.");
            }
            return path;
        }

        private static void Extract(FileStream stream, string staging, Metadata metadata,
            MonotonicProbeBudget budget, CancellationToken token)
        {
            var root = Path.Combine(staging, RootDirectory);
            Native.MakeDirectory(root, 493);
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, true);
            foreach (var entry in metadata.inventory.OrderBy(item => item.path.Count(c => c == '/')).ThenBy(item => item.path, StringComparer.Ordinal))
            {
                Check(budget, token);
                var target = Path.Combine(root, entry.path);
                if (entry.type == "directory") Native.MakeDirectory(target, 493);
                else if (entry.type == "file")
                {
                    using var source = zip.GetEntry(RootDirectory + "/" + entry.path).Open();
                    using var output = Native.CreateFile(target, (ushort)entry.mode);
                    if (Transfer(source, output, entry.sizeBytes, budget, token) != entry.sha256)
                        throw Invalid("Payload changed during extraction.");
                    output.Flush(true);
                }
            }
            Check(budget, token);
            using (var output = Native.CreateFile(Path.Combine(root, "bundle.json"), 420))
            { output.Write(metadata.rawJson, 0, metadata.rawJson.Length); output.Flush(true); }
            foreach (var entry in metadata.inventory.Where(item => item.type == "symlink"))
            {
                Check(budget, token);
                Native.MakeLink(Path.Combine(root, entry.path), entry.target);
            }
        }

        private static string VerifyCache(string cache, Metadata metadata, MonotonicProbeBudget budget,
            CancellationToken token, bool staging = false)
        {
            Check(budget, token);
            var info = Native.Stat(cache);
            if (Native.Type(info) != Native.Directory || Native.Mode(info) != (staging ? 448 : 493))
                throw Invalid("Cache root type or permissions are invalid; existing cache was retained.");
            var members = Directory.GetFileSystemEntries(cache);
            if (members.Length != 1 || Path.GetFileName(members[0]) != RootDirectory)
                throw Invalid("Cache has untracked root entries; existing cache was retained.");
            var root = Path.Combine(cache, RootDirectory);
            VerifyDirectory(root, metadata, budget, token);
            return Path.Combine(root, metadata.workerPath);
        }

        internal static void VerifyDirectory(string root, Metadata metadata, MonotonicProbeBudget budget,
            CancellationToken token = default)
        {
            RequireMac(); Check(budget, token);
            var expected = ValidateMetadata(metadata);
            var rootInfo = Native.Stat(root);
            if (Native.Type(rootInfo) != Native.Directory || Native.Mode(rootInfo) != 493) throw Invalid("Extracted root type or mode differs.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(); pending.Push("");
            while (pending.Count != 0)
            {
                var relative = pending.Pop();
                foreach (var path in Directory.EnumerateFileSystemEntries(Path.Combine(root, relative)))
                {
                    Check(budget, token);
                    var name = relative.Length == 0 ? Path.GetFileName(path) : relative + "/" + Path.GetFileName(path);
                    var info = Native.Stat(path);
                    if (!seen.Add(name) || seen.Count > MaximumEntries) throw Invalid("Duplicate or excessive cache entries.");
                    if (name == "bundle.json")
                    {
                        if (Native.Type(info) != Native.Regular || Native.Mode(info) != 420 || info.Size != metadata.rawJson.Length)
                            throw Invalid("Cached metadata type/mode/size differs.");
                        using var input = Native.OpenRead(path);
                        var bytes = new byte[metadata.rawJson.Length];
                        ReadExactly(input, bytes, 0, bytes.Length, budget, token);
                        if (!bytes.SequenceEqual(metadata.rawJson) || input.ReadByte() != -1) throw Invalid("Cached metadata bytes differ.");
                        continue;
                    }
                    if (!expected.TryGetValue(name, out var entry)) throw Invalid("Untracked cached member: " + name);
                    var kind = entry.type == "file" ? Native.Regular : entry.type == "directory" ? Native.Directory : Native.Link;
                    if (Native.Type(info) != kind || (entry.type != "symlink" && Native.Mode(info) != entry.mode))
                        throw Invalid("Cached member type or mode differs: " + name);
                    if (entry.type == "directory") pending.Push(name);
                    else if (entry.type == "symlink")
                    {
                        if (Native.LinkTarget(path) != entry.target) throw Invalid("Cached symlink target differs: " + name);
                    }
                    else
                    {
                        if (info.Size != entry.sizeBytes) throw Invalid("Cached member size differs: " + name);
                        using var input = Native.OpenRead(path);
                        if (Hash(input, entry.sizeBytes, budget, token) != entry.sha256) throw Invalid("Cached member SHA256 differs: " + name);
                    }
                }
            }
            if (seen.Count != expected.Count + 1 || !seen.Contains("bundle.json") || expected.Keys.Any(name => !seen.Contains(name)))
                throw Invalid("Cached member set differs from inventory.");
            Check(budget, token);
        }

        private static string Hash(Stream stream, long expected, MonotonicProbeBudget budget, CancellationToken token) =>
            Transfer(stream, null, expected, budget, token);

        private static string Transfer(Stream input, Stream output, long expected, MonotonicProbeBudget budget,
            CancellationToken token, uint? expectedCrc = null)
        {
            using var hash = SHA256.Create();
            var buffer = new byte[65536]; long total = 0; uint crc = uint.MaxValue;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                Check(budget, token);
                total = checked(total + read);
                if (total > expected) throw Invalid("Stream exceeds declared size.");
                hash.TransformBlock(buffer, 0, read, buffer, 0);
                if (expectedCrc.HasValue)
                    for (var index = 0; index < read; index++) crc = CrcTable[(crc ^ buffer[index]) & 255] ^ (crc >> 8);
                output?.Write(buffer, 0, read);
            }
            Check(budget, token);
            if (total != expected || expectedCrc.HasValue && ~crc != expectedCrc.Value) throw Invalid("Stream size/CRC verification failed.");
            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
        }

        private static readonly uint[] CrcTable = CreateCrcTable();
        private static uint[] CreateCrcTable()
        {
            var values = new uint[256];
            for (uint index = 0; index < values.Length; index++)
            {
                var value = index;
                for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xedb88320 ^ (value >> 1) : value >> 1;
                values[index] = value;
            }
            return values;
        }

        private static void CheckArchive(FileStream stream, Metadata metadata, MonotonicProbeBudget budget, CancellationToken token)
        {
            stream.Position = 0;
            if (Hash(stream, stream.Length, budget, token) != metadata.archiveSha256) throw Invalid("Archive changed during preparation.");
        }

        private static bool HasUnverifiedProbeCleanup(Exception error)
        {
            if (Equals(error.Data["UPilotMacProbeCleanupUnverified"], true)) return true;
            if (error is AggregateException aggregate) return aggregate.InnerExceptions.Any(HasUnverifiedProbeCleanup);
            return error.InnerException != null && HasUnverifiedProbeCleanup(error.InnerException);
        }

        private static void RequireMac()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ||
                (RuntimeInformation.ProcessArchitecture != Architecture.X64 && RuntimeInformation.ProcessArchitecture != Architecture.Arm64))
                throw new PlatformNotSupportedException("Mac Server preparation requires native macOS x64 or arm64.");
        }

        private static void Check(MonotonicProbeBudget budget, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            budget.ThrowIfExpired("Mac Server preparation exceeded the original operation budget.");
        }
    }
}
