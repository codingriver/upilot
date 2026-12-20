// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace CodingRiver.UPilot.MemoryExplorer
{
    /// <summary>Versioned independently checksummed chunks, published as one atomic artifact.
    /// Heap sections are separate chunks; directory lookup never scans object/heap payloads.
    /// The current legacy analyzer still requests all tables within its explicit resident budget.
    /// </summary>
    public static class CanonicalSnapshotFile
    {
        public const ulong Magic = 0x3130304d454d5055UL; // UPMEM001
        private sealed class Chunk { internal string Id, Hash; internal long Offset, Length; }
        public static void Write(string path, PackedMemorySnapshot snapshot, string sourceHash, long sourceLength, MemoryWorkBudget budget)
        {
            MemoryFileIO.Publish(path, stream => {
                var entries = new List<Chunk>();
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(Magic); writer.Write(1); writer.Write(0L);
                    void Add(string id, Action<BinaryWriter> write)
                    {
                        budget.Check(); var item = new Chunk { Id = id, Offset = stream.Position };
                        write(writer); writer.Flush(); item.Length = stream.Position - item.Offset; entries.Add(item);
                    }
                    Add("provenance", w => { w.Write(sourceHash ?? "unknown"); w.Write(sourceLength); w.Write(1); w.Write("partial; nested value-type reference coverage incomplete"); w.Write(snapshot.NativeSizesWereLegacy32Bit); });
                    Add("header", w => PackedMemorySnapshotHeader.Write(w, snapshot.header));
                    Add("nativeTypes", w => PackedNativeType.Write(w, snapshot.nativeTypes));
                    Add("nativeObjects", w => PackedNativeUnityEngineObject.Write(w, snapshot.nativeObjects, true));
                    Add("gcHandles", w => PackedGCHandle.Write(w, snapshot.gcHandles));
                    Add("connections", w => PackedConnection.Write(w, snapshot.connections));
                    Add("managedTypes", w => PackedManagedType.Write(w, snapshot.managedTypes));
                    Add("vm", w => PackedVirtualMachineInformation.Write(w, snapshot.virtualMachineInformation));
                    for (int n = 0; n < snapshot.managedHeapSections.Length; n++)
                    {
                        var section = snapshot.managedHeapSections[n];
                        Add("heap:" + n, w => { w.Write(section.startAddress); w.Write(section.bytes.Length); w.Write(section.bytes); });
                    }
                    long directory = stream.Position;
                    foreach (var item in entries) item.Hash = HashRange(stream, item.Offset, item.Length, budget);
                    stream.Position = directory; writer.Write(entries.Count);
                    foreach (var item in entries) { writer.Write(item.Id); writer.Write(item.Offset); writer.Write(item.Length); writer.Write(item.Hash); }
                    writer.Write(Magic); writer.Flush(); stream.Position = 12; writer.Write(directory); writer.Flush();
                }
            }, budget);
        }
        private static Dictionary<string, Chunk> Directory(Stream stream, BoundedSnapshotReader reader, MemoryWorkBudget budget)
        {
            if (reader.ReadUInt64() != Magic || reader.Version(1) != 1) throw new InvalidDataException("CANONICAL_HEADER_INVALID");
            long offset = reader.ReadInt64();
            if (offset < 20 || offset > stream.Length - 12) throw new InvalidDataException("CANONICAL_DIRECTORY_INVALID");
            stream.Position = offset; int count = reader.Count(256);
            if (count < 8 || count > 100000) throw new InvalidDataException("CANONICAL_CHUNK_COUNT");
            var entries = new Dictionary<string, Chunk>(StringComparer.Ordinal);
            long previousEnd = 20;
            for (int n = 0; n < count; n++)
            {
                var item = new Chunk { Id = reader.ReadString(), Offset = reader.ReadInt64(), Length = reader.ReadInt64(), Hash = reader.ReadString() };
                if (item.Offset != previousEnd || item.Length < 0 || item.Length > offset - item.Offset || item.Hash.Length != 64 || entries.ContainsKey(item.Id)) throw new InvalidDataException("CANONICAL_CHUNK_INVALID");
                previousEnd = checked(item.Offset + item.Length); entries.Add(item.Id, item);
            }
            if (previousEnd != offset || reader.ReadUInt64() != Magic || stream.Position != stream.Length) throw new InvalidDataException("CANONICAL_COMMIT_INVALID");
            return entries;
        }
        public static PackedMemorySnapshot Read(string path, MemoryWorkBudget budget, long allocationLimit, bool lazy = false)
        {
            using (var stream = File.OpenRead(path))
            using (var reader = new BoundedSnapshotReader(stream, budget, allocationLimit))
            {
                reader.AllowWideNativeSizes = true;
                var entries = Directory(stream, reader, budget); var result = new PackedMemorySnapshot { WorkBudget = budget, AllocationLimit = allocationLimit };
                var cache = new MemorySectionCache(result, Math.Min(128L * 1024 * 1024, allocationLimit / 3));
                void ReadChunk(string id, Action read)
                {
                    if (!entries.TryGetValue(id, out var item)) throw new InvalidDataException("CANONICAL_CHUNK_MISSING:" + id);
                    if (HashRange(stream, item.Offset, item.Length, budget) != item.Hash) throw new InvalidDataException("CANONICAL_CHECKSUM_MISMATCH:" + id);
                    stream.Position = item.Offset; read();
                    if (stream.Position != item.Offset + item.Length) throw new InvalidDataException("CANONICAL_CHUNK_LENGTH:" + id);
                }
                ReadChunk("provenance", () => { result.SourceHash = reader.ReadString(); result.SourceLength = reader.ReadInt64(); reader.Version(1); result.CoverageWarnings.Add(reader.ReadString()); result.NativeSizesWereLegacy32Bit = reader.ReadBoolean(); });
                ReadChunk("header", () => PackedMemorySnapshotHeader.Read(reader, out result.header, out _));
                ReadChunk("nativeTypes", () => PackedNativeType.Read(reader, out result.nativeTypes, out _));
                ReadChunk("nativeObjects", () => PackedNativeUnityEngineObject.Read(reader, out result.nativeObjects, out _));
                ReadChunk("gcHandles", () => PackedGCHandle.Read(reader, out result.gcHandles, out _));
                ReadChunk("connections", () => PackedConnection.Read(reader, out result.connections, out _));
                ReadChunk("managedTypes", () => PackedManagedType.Read(reader, out result.managedTypes, out _));
                ReadChunk("vm", () => PackedVirtualMachineInformation.Read(reader, out result.virtualMachineInformation, out _));
                int heaps = entries.Keys.Count(k => k.StartsWith("heap:", StringComparison.Ordinal)); reader.Reserve(checked(heaps * 192L));
                result.managedHeapSections = new PackedMemorySection[heaps];
                for (int n = 0; n < heaps; n++)
                {
                    int index = n;
                    ReadChunk("heap:" + n, () => {
                        result.managedHeapSections[index].startAddress = reader.ReadUInt64(); int length = reader.ReadInt32();
                        if (length < 0 || length > entries["heap:" + index].Length - 12) throw new InvalidDataException("HEAP_CHUNK_LENGTH");
                        if (!lazy) result.managedHeapSections[index].bytes = reader.ReadBytes(length);
                        else { var item = entries["heap:" + index]; result.managedHeapSections[index].source = new MemorySectionSource { Cache = cache, Path = path, Hash = item.Hash, ChunkOffset = item.Offset, ChunkLength = item.Length, PayloadOffset = stream.Position, Length = length }; stream.Position += length; }
                    });
                }
                if (entries.Count != 8 + heaps) throw new InvalidDataException("CANONICAL_UNKNOWN_CHUNK");
                result.ValidateTables(); return result;
            }
        }
        public static void AttachHeapBacking(PackedMemorySnapshot snapshot, string path, MemoryWorkBudget budget)
        {
            using (var stream = File.OpenRead(path)) using (var reader = new BoundedSnapshotReader(stream, budget, snapshot.AllocationLimit))
            {
                var entries = Directory(stream, reader, budget);
                var cache = new MemorySectionCache(snapshot, Math.Min(128L * 1024 * 1024, snapshot.AllocationLimit / 3));
                for (int n = 0; n < snapshot.managedHeapSections.Length; n++)
                {
                    var item = entries["heap:" + n]; stream.Position = item.Offset;
                    ulong address = reader.ReadUInt64(); int length = reader.ReadInt32();
                    if (address != snapshot.managedHeapSections[n].startAddress || (ulong)length != snapshot.managedHeapSections[n].size) throw new InvalidDataException("HEAP_BACKING_IDENTITY_MISMATCH");
                    snapshot.managedHeapSections[n].bytes = null;
                    snapshot.managedHeapSections[n].source = new MemorySectionSource { Cache = cache, Path = path, Hash = item.Hash, ChunkOffset = item.Offset, ChunkLength = item.Length, PayloadOffset = stream.Position, Length = length };
                }
            }
        }
        private static string HashRange(Stream stream, long offset, long length, MemoryWorkBudget budget)
        {
            stream.Position = offset;
            using (var hash = SHA256.Create())
            {
                var buffer = new byte[65536];
                while (length > 0) { budget.Check(); int n = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, length)); if (n == 0) throw new EndOfStreamException(); hash.TransformBlock(buffer, 0, n, null, 0); length -= n; }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0); return BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
            }
        }
    }
}
