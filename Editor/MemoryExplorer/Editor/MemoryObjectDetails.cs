// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.MemoryExplorer
{
    public static class MemoryObjectDetails
    {
        public static MemoryPage Read(PackedMemorySnapshot snapshot, MemoryRequest request)
        {
            var key = MemoryQueries.ParseKey(request.objectKey);
            if (request.offset < 0 || request.pageSize < 1 || request.pageSize > 500) throw new ArgumentException("DETAIL_PAGE_INVALID");
            if (request.mode == "connections") return snapshot.ConnectionPage(key, request.direction == "incoming", request.offset, request.pageSize);
            if (key.Kind == 3)
            {
                if (key.Index >= snapshot.managedObjects.Length) throw new ArgumentException("OBJECT_UNKNOWN");
                var obj = snapshot.managedObjects[key.Index]; var type = snapshot.managedTypes[obj.managedTypesArrayIndex];
                if (request.mode == "bytes") return Bytes(snapshot, obj.address, (ulong)Math.Max(0, obj.size), request);
                var fields = new List<PackedManagedField>(); var visited = new HashSet<int>(); int index = obj.managedTypesArrayIndex;
                while (index >= 0 && visited.Add(index) && visited.Count <= 64)
                {
                    snapshot.CheckWork(); var current = snapshot.managedTypes[index];
                    fields.AddRange(current.fields ?? Array.Empty<PackedManagedField>());
                    if (fields.Count > 100000) throw new ArgumentException("FIELD_LAYOUT_LIMIT");
                    index = current.isArray ? -1 : current.baseOrElementTypeIndex;
                }
                var rows = fields.Skip(request.offset).Take(request.pageSize).Select(f => new MemoryRow {
                    key = request.objectKey + "/" + f.name, name = f.name, type = snapshot.managedTypes[f.managedTypesArrayIndex].name,
                    address = f.isStatic ? "" : "0x" + checked(obj.address + (uint)f.offset).ToString("X16"), evidence = "Snapshot field offset=" + f.offset + ";static=" + f.isStatic
                }).ToArray();
                return new MemoryPage { snapshotId = request.snapshotId, totalCount = fields.Count, items = rows, truncated = request.offset + rows.Length < fields.Count, nextOffset = request.offset + rows.Length < fields.Count ? request.offset + rows.Length : -1 };
            }
            if (key.Kind == 2)
            {
                if (key.Index >= snapshot.nativeObjects.Length) throw new ArgumentException("OBJECT_UNKNOWN");
                var obj = snapshot.nativeObjects[key.Index];
                return new MemoryPage { snapshotId = request.snapshotId, totalCount = 1, items = new[] { new MemoryRow { key = key.ToString(), name = obj.name,
                    type = snapshot.nativeTypes[obj.nativeTypesArrayIndex].name, address = "0x" + unchecked((ulong)obj.nativeObjectAddress).ToString("X16"), size = obj.size.ToString(),
                    evidence = "Native object bytes are not present in legacy managed heap sections; preview matching is not identity evidence." } } };
            }
            throw new ArgumentException("Use connections view for GC handle/static-field keys.");
        }
        private static MemoryPage Bytes(PackedMemorySnapshot snapshot, ulong address, ulong objectSize, MemoryRequest request)
        {
            if (request.count < 1 || request.count > 65536 || (ulong)request.offset > objectSize || (ulong)request.count > objectSize - (ulong)request.offset) throw new ArgumentException("BYTE_RANGE_INVALID");
            address = checked(address + (uint)request.offset);
            int index = snapshot.FindHeapOfAddress(address);
            if (index < 0) throw new ArgumentException("BYTE_RANGE_UNAVAILABLE");
            var section = snapshot.managedHeapSections[index]; ulong offset = address - section.startAddress;
            if ((ulong)request.count > section.size - offset) throw new ArgumentException("BYTE_RANGE_CROSSES_SECTION");
            var bytes = new byte[request.count]; Array.Copy(section.bytes, checked((long)offset), bytes, 0, bytes.Length);
            return new MemoryPage { snapshotId = request.snapshotId, totalCount = 1, items = new[] { new MemoryRow { key = request.objectKey, address = "0x" + address.ToString("X16"), size = bytes.Length.ToString(), evidence = Convert.ToBase64String(bytes) } } };
        }
    }
    public partial class PackedMemorySnapshot
    {
        internal MemoryPage ConnectionPage(MemoryObjectKey key, bool incoming, int offset, int count)
        {
            var table = incoming ? m_ConnectionsTo : m_ConnectionsFrom;
            if (!table.TryGetValue(key, out var edges)) return new MemoryPage();
            return new MemoryPage { totalCount = edges.Count, items = edges.Skip(offset).Take(count).Select(e => new MemoryRow {
                from = new MemoryObjectKey((byte)e.fromKind, e.from).ToString(), to = new MemoryObjectKey((byte)e.toKind, e.to).ToString(), relation = incoming ? "incoming" : "outgoing"
            }).ToArray(), truncated = offset + count < edges.Count, nextOffset = offset + count < edges.Count ? offset + count : -1 };
        }
    }
}
