// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace CodingRiver.UPilot.MemoryExplorer
{
    /// <summary>Snapshot-local identity. Addresses and names are never cross-snapshot identities.</summary>
    public readonly struct MemoryObjectKey : IEquatable<MemoryObjectKey>
    {
        public readonly byte Kind;
        public readonly int Index;
        public MemoryObjectKey(byte kind, int index) { Kind = kind; Index = index; }
        public bool Equals(MemoryObjectKey other) => Kind == other.Kind && Index == other.Index;
        public override bool Equals(object other) => other is MemoryObjectKey key && Equals(key);
        public override int GetHashCode() => unchecked(Index * 397 ^ Kind);
        public override string ToString() => Kind.ToString(CultureInfo.InvariantCulture) + ":" + Index.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>One immutable accepted budget. Observations cannot renew it.</summary>
    public sealed class MemoryWorkBudget
    {
        private readonly long _startedTimestamp = Stopwatch.GetTimestamp();
        private readonly CancellationToken _token;
        public readonly double TimeoutSeconds;
        public readonly long DeadlineTimestamp;
        public MemoryWorkBudget(double timeoutSeconds, CancellationToken token)
        {
            if (timeoutSeconds <= 0 || timeoutSeconds > 7200 || double.IsNaN(timeoutSeconds)) throw new ArgumentOutOfRangeException(nameof(timeoutSeconds));
            TimeoutSeconds = timeoutSeconds; _token = token; DeadlineTimestamp = checked(_startedTimestamp + (long)(timeoutSeconds * Stopwatch.Frequency));
        }
        public double ElapsedSeconds => (Stopwatch.GetTimestamp() - _startedTimestamp) / (double)Stopwatch.Frequency;
        public void Check() { _token.ThrowIfCancellationRequested(); if (ElapsedSeconds >= TimeoutSeconds) throw new TimeoutException("Memory task's original budget expired."); }
    }

    /// <summary>Allocation checks run before allocating any legacy array or string.</summary>
    public sealed class BoundedSnapshotReader : BinaryReader
    {
        private readonly MemoryWorkBudget _budget;
        private long _reserved;
        public readonly long AllocationLimit;
        public bool AllowWideNativeSizes;
        public BoundedSnapshotReader(Stream stream, MemoryWorkBudget budget, long allocationLimit = 512L * 1024 * 1024)
            : base(stream, new UTF8Encoding(false, true), false) { _budget = budget; AllocationLimit = allocationLimit; }
        public void Check() => _budget.Check();
        public void Reserve(long bytes)
        {
            Check();
            if (bytes < 0 || bytes > AllocationLimit - _reserved) throw new InvalidDataException("SNAPSHOT_ALLOCATION_LIMIT");
            _reserved += bytes;
        }
        public int Count(int estimatedBytesPerItem)
        {
            int count = ReadInt32();
            if (count < 0 || count > 4000000 || count > BaseStream.Length - BaseStream.Position) throw new InvalidDataException("SNAPSHOT_INVALID_COUNT");
            Reserve(checked((long)count * estimatedBytesPerItem)); return count;
        }
        public int Version(int maximum)
        {
            int value = ReadInt32();
            if (value < 1 || value > maximum) throw new InvalidDataException("SNAPSHOT_UNSUPPORTED_TABLE_VERSION:" + value);
            return value;
        }
        public override int ReadInt32() { Check(); return base.ReadInt32(); }
        public override byte[] ReadBytes(int count)
        {
            if (count < 0 || count > BaseStream.Length - BaseStream.Position) throw new InvalidDataException("SNAPSHOT_TRUNCATED_BYTES");
            Reserve(count); byte[] result = base.ReadBytes(count);
            if (result.Length != count) throw new EndOfStreamException(); return result;
        }
        public override string ReadString()
        {
            int length = 0, shift = 0;
            for (int n = 0; n < 5; n++)
            {
                byte b = ReadByte();
                if (n == 4 && b > 7) throw new InvalidDataException("SNAPSHOT_STRING_LENGTH");
                length |= (b & 127) << shift;
                if ((b & 128) == 0)
                {
                    if (length > 1024 * 1024) throw new InvalidDataException("SNAPSHOT_STRING_LIMIT");
                    Reserve(checked((long)length * 2)); return new UTF8Encoding(false, true).GetString(ReadBytes(length));
                }
                shift += 7;
            }
            throw new InvalidDataException("SNAPSHOT_STRING_LENGTH");
        }
    }

    public static class MemoryFileIO
    {
        public static string Hash(string path, MemoryWorkBudget budget)
        {
            using (var input = File.OpenRead(path)) using (var hash = SHA256.Create())
            {
                var block = new byte[65536]; int length;
                while ((length = input.Read(block, 0, block.Length)) > 0) { budget.Check(); hash.TransformBlock(block, 0, length, null, 0); }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
            }
        }
        public static void Publish(string path, Action<Stream> write, MemoryWorkBudget budget)
        {
            path = Path.GetFullPath(path);
            string directory = Path.GetDirectoryName(path);
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, ".memory-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) { write(stream); budget.Check(); stream.Flush(true); }
                budget.Check();
                if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        public static string Csv(string value)
        {
            value = value ?? "";
            if (value.Length > 0 && "=+-@\t\r".IndexOf(value[0]) >= 0) value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }

    [Serializable] public sealed class MemoryRequest
    {
        public int schemaVersion = 1;
        public string requestId, expectedServerLifecycleId, serverLifecycleId;
        public string kind = "import", path, snapshotId, snapshotBId, leaseId, leaseBId, view = "native", filter = "", sort = "size";
        public string objectKey, direction = "incoming", outputPath, format = "csv", target = "Editor";
        public string taskId, queryId, cursor = "", mode = "fields";
        public string delimiter = ",";
        public int pageSize = 100, offset, count = 4096;
        public double timeoutSeconds = 600;
        public int maxDepth = 64, maxNodes = 100000, maxPaths = 20;
        public long maxInputBytes = 2147483648L, allocationLimitBytes = 536870912L;
    }
    [Serializable] public sealed class MemoryTaskStatus
    {
        public int schemaVersion = 1;
        public string taskId, kind, status, phase, error = "", snapshotId = "", leaseId = "", sourceHash = "", sourcePath = "", artifactPath = "", artifactHash = "";
        public bool terminal, workerPending;
        public string coverage = "unknown", cleanup = "pending", report = "notWritten";
        public string captureStatus = "notRequested", capturePath = "", captureTarget = "", analysisStatus = "notStarted";
        public double elapsedSeconds, timeoutSeconds;
        public int resultCount;
    }
    [Serializable] public sealed class MemoryRow
    {
        public string key, name, type, assembly, address, size, count, sizeA, sizeB, countA, countB, relation, from, to, evidence;
    }
    [Serializable] public sealed class MemoryPage
    {
        public int schemaVersion = 1;
        public string snapshotId, taskId, queryId, nextCursor = "", coverage = "partial";
        public bool totalCountExact = true, truncated;
        public int totalCount;
        public int nextOffset = -1;
        public string[] diagnostics = Array.Empty<string>();
        public MemoryRow[] items = Array.Empty<MemoryRow>();
    }
}
