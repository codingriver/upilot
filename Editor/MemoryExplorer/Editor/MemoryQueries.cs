// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;

namespace CodingRiver.UPilot.MemoryExplorer
{
    public static class MemoryQueries
    {
        private static string N(long value) => value.ToString(CultureInfo.InvariantCulture);
        public static MemoryObjectKey ParseKey(string text)
        {
            var parts = (text ?? "").Split(':');
            if (parts.Length != 2 || !byte.TryParse(parts[0], out var kind) || kind < 1 || kind > 4 || !int.TryParse(parts[1], out var index) || index < 0)
                throw new ArgumentException("OBJECT_KEY_INVALID");
            return new MemoryObjectKey(kind, index);
        }
        public static List<MemoryRow> Rows(PackedMemorySnapshot s, string view, MemoryWorkBudget budget)
        {
            var rows = new List<MemoryRow>();
            switch (view ?? "native")
            {
                case "all": return Rows(s, "native", budget).Concat(Rows(s, "managed", budget)).ToList();
                case "native":
                    for (int i = 0; i < s.nativeObjects.Length; i++)
                    {
                        budget.Check(); var o = s.nativeObjects[i];
                        rows.Add(new MemoryRow { key = "2:" + i, name = o.name, type = s.nativeTypes[o.nativeTypesArrayIndex].name,
                            address = "0x" + unchecked((ulong)o.nativeObjectAddress).ToString("X16"), size = N(o.size),
                            evidence = "Persistent=" + o.isPersistent + ";DontDestroyOnLoad=" + o.isDontDestroyOnLoad + ";Manager=" + o.isManager + ";HideFlags=" + o.hideFlags });
                    }
                    break;
                case "managed": case "delegates": case "delegateTargets":
                    var targets = new HashSet<int>();
                    if (view == "delegateTargets" && s.coreTypes.systemDelegate >= 0)
                    {
                        var type = s.managedTypes[s.coreTypes.systemDelegate];
                        if (type.TryGetField("m_target", out var field))
                        {
                            var reader = new MemoryReader(s);
                            foreach (var o in s.managedObjects)
                            { budget.Check(); if (s.IsSubclassOf(s.managedTypes[o.managedTypesArrayIndex], s.coreTypes.systemDelegate)) targets.Add(s.FindManagedObjectOfAddress(reader.ReadPointer(o.address + (uint)field.offset))); }
                        }
                    }
                    for (int i = 0; i < s.managedObjects.Length; i++)
                    {
                        budget.Check(); var o = s.managedObjects[i]; var t = s.managedTypes[o.managedTypesArrayIndex];
                        if (view == "delegates" && (s.coreTypes.systemDelegate < 0 || !s.IsSubclassOf(t, s.coreTypes.systemDelegate))) continue;
                        if (view == "delegateTargets" && !targets.Contains(i)) continue;
                        rows.Add(new MemoryRow { key = "3:" + i, name = t.name, type = t.name, assembly = t.assembly, address = "0x" + o.address.ToString("X16"), size = N(o.size) });
                    }
                    break;
                case "types":
                    for (int i = 0; i < s.managedTypes.Length; i++) { budget.Check(); var t = s.managedTypes[i]; rows.Add(new MemoryRow { key = "type:" + i, type = t.name, name = t.name, assembly = t.assembly, size = N(t.totalObjectSize), count = N(t.totalObjectCount) }); }
                    break;
                case "nativeTypes":
                    for (int i = 0; i < s.nativeTypes.Length; i++) { budget.Check(); var t = s.nativeTypes[i]; rows.Add(new MemoryRow { key = "nativeType:" + i, type = t.name, name = t.name, size = N(t.totalObjectSize), count = N(t.totalObjectCount) }); }
                    break;
                case "gcHandles":
                    for (int i = 0; i < s.gcHandles.Length; i++) { budget.Check(); rows.Add(new MemoryRow { key = "1:" + i, address = "0x" + s.gcHandles[i].target.ToString("X16"), size = N(s.virtualMachineInformation.pointerSize) }); }
                    break;
                case "staticFields":
                    for (int i = 0; i < s.managedStaticFields.Length; i++)
                    { budget.Check(); var f = s.managedStaticFields[i]; var t = s.managedTypes[f.managedTypesArrayIndex]; var field = t.fields[f.fieldIndex]; rows.Add(new MemoryRow { key = "4:" + i, name = field.name, type = t.name, assembly = t.assembly, evidence = s.managedTypes[field.managedTypesArrayIndex].name }); }
                    break;
                case "heaps":
                    for (int i = 0; i < s.managedHeapSections.Length; i++) { budget.Check(); var h = s.managedHeapSections[i]; rows.Add(new MemoryRow { key = "heap:" + i, address = "0x" + h.startAddress.ToString("X16"), size = h.size.ToString(CultureInfo.InvariantCulture) }); }
                    break;
                case "overview":
                    rows.Add(new MemoryRow { key = "native", count = N(s.nativeObjects.Length), name = "Native objects" });
                    rows.Add(new MemoryRow { key = "managed", count = N(s.managedObjects.Length), name = "Managed objects" });
                    rows.Add(new MemoryRow { key = "gcHandles", count = N(s.gcHandles.Length), name = "GC handles" });
                    rows.Add(new MemoryRow { key = "staticFields", count = N(s.managedStaticFields.Length), name = "Static fields" });
                    rows.Add(new MemoryRow { key = "heaps", count = N(s.managedHeapSections.Length), name = "Managed heap sections" });
                    break;
                default: throw new ArgumentException("VIEW_UNSUPPORTED:" + view);
            }
            return rows;
        }
        public static List<MemoryRow> Compare(PackedMemorySnapshot a, PackedMemorySnapshot b, MemoryWorkBudget budget)
        {
            var result = new List<MemoryRow>();
            foreach (var view in new[] { "types", "nativeTypes" })
            {
                Func<MemoryRow, string> key = r => view + "|" + r.assembly + "|" + r.type;
                var aa = Rows(a, view, budget).GroupBy(key).ToDictionary(g => g.Key, g => g.ToArray());
                var bb = Rows(b, view, budget).GroupBy(key).ToDictionary(g => g.Key, g => g.ToArray());
                foreach (var k in aa.Keys.Union(bb.Keys).OrderBy(x => x, StringComparer.Ordinal))
                {
                    budget.Check(); aa.TryGetValue(k, out var av); bb.TryGetValue(k, out var bv);
                    if ((av?.Length ?? 0) > 1 || (bv?.Length ?? 0) > 1) { result.Add(new MemoryRow { key = k, evidence = "Ambiguous duplicate type identity; not aggregated." }); continue; }
                    var x = av?.FirstOrDefault(); var y = bv?.FirstOrDefault();
                    long sa = long.Parse(x?.size ?? "0", CultureInfo.InvariantCulture), sb = long.Parse(y?.size ?? "0", CultureInfo.InvariantCulture);
                    long ca = long.Parse(x?.count ?? "0", CultureInfo.InvariantCulture), cb = long.Parse(y?.count ?? "0", CultureInfo.InvariantCulture);
                    if (sa == sb && ca == cb) continue;
                    result.Add(new MemoryRow { key = k, name = (y ?? x).name, type = (y ?? x).type, assembly = (y ?? x).assembly,
                        sizeA = N(sa), sizeB = N(sb), size = N(checked(sb - sa)), countA = N(ca), countB = N(cb), count = N(checked(cb - ca)), evidence = "Shallow size delta; legacy coverage limitations apply." });
                }
            }
            void Metric(string name, long av, long bv)
            { if (av != bv) result.Add(new MemoryRow { key = "summary:" + name, name = name, sizeA = N(av), sizeB = N(bv), size = N(checked(bv - av)), evidence = "Whole-snapshot metric; independent of changed-type filtering." }); }
            long HeapBytes(PackedMemorySnapshot value) { long total = 0; foreach (var section in value.managedHeapSections) { budget.Check(); total = checked(total + (long)section.size); } return total; }
            Metric("heapBytes", HeapBytes(a), HeapBytes(b)); Metric("heapSections", a.managedHeapSections.Length, b.managedHeapSections.Length);
            Metric("gcHandles", a.gcHandles.Length, b.gcHandles.Length); Metric("staticFields", a.managedStaticFields.Length, b.managedStaticFields.Length);
            return result;
        }
        public static List<MemoryRow> Connections(PackedMemorySnapshot s, MemoryObjectKey key, bool incoming)
        {
            var edges = new List<PackedConnection>(); s.QueryConnections(key, incoming ? null : edges, incoming ? edges : null);
            return edges.Select(e => new MemoryRow { from = new MemoryObjectKey((byte)e.fromKind, e.from).ToString(), to = new MemoryObjectKey((byte)e.toKind, e.to).ToString(), relation = incoming ? "incoming" : "outgoing", evidence = "Snapshot/crawler edge; partial managed-reference coverage." }).ToList();
        }
        public static List<MemoryRow> Roots(PackedMemorySnapshot s, MemoryObjectKey start, MemoryRequest request, MemoryWorkBudget budget)
        {
            if (request.maxDepth < 1 || request.maxDepth > 64 || request.maxNodes < 1 || request.maxNodes > 100000 || request.maxPaths < 1 || request.maxPaths > 20) throw new ArgumentException("ROOT_BUDGET_INVALID");
            var queue = new Queue<Tuple<MemoryObjectKey, string, int>>(); var seen = new HashSet<MemoryObjectKey>(); var result = new List<MemoryRow>();
            queue.Enqueue(Tuple.Create(start, start.ToString(), 0));
            while (queue.Count > 0 && seen.Count < request.maxNodes && result.Count < request.maxPaths)
            {
                if (budget.ElapsedSeconds >= Math.Min(4.5, budget.TimeoutSeconds * 0.9)) break;
                budget.Check(); var item = queue.Dequeue(); if (!seen.Add(item.Item1)) continue;
                bool root = item.Item1.Kind == 1 || item.Item1.Kind == 4;
                if (item.Item1.Kind == 2 && item.Item1.Index < s.nativeObjects.Length)
                { var o = s.nativeObjects[item.Item1.Index]; root |= o.isManager || o.isDontDestroyOnLoad || o.isPersistent; }
                if (root) { result.Add(new MemoryRow { key = item.Item1.ToString(), name = item.Item2, evidence = "Bounded root path; graph coverage partial." }); continue; }
                if (item.Item3 >= request.maxDepth) continue;
                var edges = new List<PackedConnection>(); s.QueryConnections(item.Item1, null, edges);
                foreach (var e in edges) { if (queue.Count >= request.maxNodes) break; var k = new MemoryObjectKey((byte)e.fromKind, e.from); queue.Enqueue(Tuple.Create(k, k + " -> " + item.Item2, item.Item3 + 1)); }
            }
            result.Add(new MemoryRow { key = "coverage", evidence = (result.Count > 0 ? "found" : "notFoundWithinBudget") + ";coverageIncomplete; visited=" + seen.Count + ";pending=" + queue.Count + ";elapsedSeconds=" + budget.ElapsedSeconds.ToString("F3", CultureInfo.InvariantCulture) + "; bounded shortest-path subset, not every root path" });
            return result;
        }
        public static List<MemoryRow> Duplicates(PackedMemorySnapshot s, string view, MemoryWorkBudget budget)
        {
            var rows = Rows(s, view == "native" ? "native" : "managed", budget);
            var groups = new Dictionary<string, List<MemoryRow>>(StringComparer.Ordinal);
            var reader = new MemoryReader(s);
            int unsupportedReferences = 0, unsupportedValues = 0;
            bool PureValue(int typeIndex, HashSet<int> visiting)
            {
                budget.Check(); if (visiting.Count > 32 || !visiting.Add(typeIndex)) return false;
                var type = s.managedTypes[typeIndex];
                if (!type.isValueType) return false;
                if (type.isPrimitive) return true;
                foreach (var field in type.fields ?? Array.Empty<PackedManagedField>())
                    if (!field.isStatic && !PureValue(field.managedTypesArrayIndex, new HashSet<int>(visiting))) return false;
                return true;
            }
            byte[] ValueBytes(MemoryRow row)
            {
                var obj = s.managedObjects[ParseKey(row.key).Index]; var type = s.managedTypes[obj.managedTypesArrayIndex];
                int header = type.isArray ? s.virtualMachineInformation.arrayHeaderSize : s.virtualMachineInformation.objectHeaderSize;
                long length = obj.size - header;
                if (length < 0 || length > 65536) return null;
                ulong address = checked(obj.address + (uint)header); int heap = s.FindHeapOfAddress(address);
                if (heap < 0) return null; var section = s.managedHeapSections[heap]; ulong offset = address - section.startAddress;
                if ((ulong)length > section.size - offset) return null;
                var bytes = new byte[(int)length]; Array.Copy(section.bytes, checked((long)offset), bytes, 0, bytes.Length); return bytes;
            }
            foreach (var row in rows)
            {
                budget.Check(); string signature;
                if (view == "native") signature = row.type + "|" + row.name + "|" + row.size;
                else
                {
                    var o = s.managedObjects[ParseKey(row.key).Index]; var t = s.managedTypes[o.managedTypesArrayIndex];
                    if (t.name == "System.String") signature = "string|" + reader.ReadString(o.address + (uint)s.virtualMachineInformation.objectHeaderSize);
                    else
                    {
                        int valueType = t.isArray ? t.baseOrElementTypeIndex : o.managedTypesArrayIndex;
                        if (valueType < 0 || !PureValue(valueType, new HashSet<int>())) { unsupportedReferences++; continue; }
                        var bytes = ValueBytes(row); if (bytes == null) { unsupportedValues++; continue; }
                        using (var sha = SHA256.Create()) signature = "value|" + t.assembly + "|" + t.name + "|" + bytes.Length + "|" + BitConverter.ToString(sha.ComputeHash(bytes));
                        // Hash only selects a candidate bucket. Recheck full bounded bytes before grouping.
                        if (groups.TryGetValue(signature, out var candidates) && !ValueBytes(candidates[0]).SequenceEqual(bytes)) { unsupportedValues++; continue; }
                        row.relation = "valueBytes";
                    }
                }
                if (!groups.TryGetValue(signature, out var group)) groups[signature] = group = new List<MemoryRow>();
                group.Add(row);
            }
            var result = new List<MemoryRow>();
            foreach (var group in groups.Values.Where(g => g.Count > 1))
            {
                budget.Check(); var row = group[0];
                result.Add(new MemoryRow { key = row.key, type = row.type, name = view == "native" ? row.name : row.relation == "valueBytes" ? "Repeated value bytes" : "Repeated string content (value omitted)", count = N(group.Count), size = N(checked((group.Count - 1L) * long.Parse(row.size, CultureInfo.InvariantCulture))), evidence = view == "native" ? "Heuristic type/name/size candidate; not confirmed content equality or reclaimable bytes." : row.relation == "valueBytes" ? "Pure value layout, matching type/length/SHA256 plus full byte recheck. Byte equality is not semantic equality or reclaimable bytes." : "Equal decoded string content; estimated redundant shallow bytes, not reclaimable bytes." });
            }
            if (view != "native") result.Add(new MemoryRow { key = "coverage", name = "Excluded duplicate classifications", count = N(unsupportedReferences + unsupportedValues), evidence = "reference-containing/unknown layout=" + unsupportedReferences + ";value bytes unavailable or above64KiB=" + unsupportedValues + ";not compared semantically" });
            return result;
        }
    }
    public partial class PackedMemorySnapshot
    {
        public void QueryConnections(MemoryObjectKey key, List<PackedConnection> outgoing, List<PackedConnection> incoming) => GetConnectionsInternal((PackedConnection.Kind)key.Kind, key.Index, outgoing, incoming);
    }
}
