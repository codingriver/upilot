// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace CodingRiver.UPilot.MemoryExplorer
{
    /// <summary>Snapshot-owned bounded section cache. All misses must be read by an accepted worker.</summary>
    public sealed class MemorySectionCache
    {
        public static int EditorThreadId;
        private readonly long _limit;
        private readonly PackedMemorySnapshot _snapshot;
        private readonly Dictionary<long, byte[]> _items = new Dictionary<long, byte[]>();
        private readonly LinkedList<long> _order = new LinkedList<long>();
        private readonly Dictionary<long, LinkedListNode<long>> _nodes = new Dictionary<long, LinkedListNode<long>>();
        private long _bytes;
        public MemorySectionCache(PackedMemorySnapshot snapshot, long limit) { _snapshot = snapshot; _limit = limit; }
        public byte[] Read(MemorySectionSource source)
        {
            if (_items.TryGetValue(source.PayloadOffset, out var bytes)) { var node = _nodes[source.PayloadOffset]; _order.Remove(node); _order.AddLast(node); return bytes; }
            if (EditorThreadId != 0 && Thread.CurrentThread.ManagedThreadId == EditorThreadId) throw new InvalidOperationException("Prepare full analysis views before reading nonresident snapshot bytes on the Editor thread.");
            var budget = _snapshot.WorkBudget ?? throw new InvalidOperationException("Section read requires the original active task budget.");
            budget.Check(); if (source.Length > _limit) throw new InvalidDataException("HEAP_SECTION_EXCEEDS_CACHE_BUDGET");
            while (_bytes + source.Length > _limit && _order.Count > 0) { long key = _order.First.Value; _order.RemoveFirst(); _nodes.Remove(key); _bytes -= _items[key].LongLength; _items.Remove(key); }
            using (var stream = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var hash = SHA256.Create())
            {
                stream.Position = source.ChunkOffset; long left = source.ChunkLength; var buffer = new byte[65536];
                while (left > 0) { budget.Check(); int n = stream.Read(buffer, 0, (int)Math.Min(left, buffer.Length)); if (n == 0) throw new EndOfStreamException(); hash.TransformBlock(buffer, 0, n, null, 0); left -= n; }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                if (BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant() != source.Hash) throw new InvalidDataException("HEAP_CHUNK_CHANGED");
                bytes = new byte[source.Length]; stream.Position = source.PayloadOffset; int offset = 0;
                while (offset < bytes.Length) { budget.Check(); int n = stream.Read(bytes, offset, Math.Min(65536, bytes.Length - offset)); if (n == 0) throw new EndOfStreamException(); offset += n; }
            }
            _items.Add(source.PayloadOffset, bytes); _nodes.Add(source.PayloadOffset, _order.AddLast(source.PayloadOffset)); _bytes += bytes.LongLength;
            return bytes;
        }
        public void Clear() { _items.Clear(); _order.Clear(); _nodes.Clear(); _bytes = 0; }
    }
    public sealed class MemorySectionSource
    {
        public MemorySectionCache Cache;
        public string Path, Hash;
        public long ChunkOffset, ChunkLength, PayloadOffset;
        public int Length;
        public byte[] Read() => Cache.Read(this);
    }
}
