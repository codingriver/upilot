// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace CodingRiver.UPilot
{
    internal static partial class UPilotMacServerBundle
    {
        private sealed class ZipHeader
        {
            internal string Name;
            internal uint Crc, External;
            internal long Size, Compressed, Offset, End;
            internal ushort Flags, Method;
            internal byte[] NameBytes;
        }

        // ZipArchive intentionally does not expose origin OS, compression method
        // or encryption flags. Validate the same seekable Unix ZIP subset that
        // the package writer emits before asking ZipArchive to decompress it.
        private static Dictionary<string, ZipHeader> ReadZipLayout(Stream stream,
            MonotonicProbeBudget budget, CancellationToken token)
        {
            Check(budget, token);
            if (stream.Length < 22) throw Invalid("ZIP is truncated.");
            var tailLength = (int)Math.Min(stream.Length, 65557);
            stream.Position = stream.Length - tailLength;
            var tail = new byte[tailLength];
            ReadExactly(stream, tail, 0, tail.Length, budget, token);
            var end = -1;
            for (var index = tail.Length - 22; index >= 0; index--)
                if (U32(tail, index) == 0x06054b50 && index + 22 + U16(tail, index + 20) == tail.Length)
                { end = index; break; }
            if (end < 0) throw Invalid("ZIP end directory record is absent.");
            var count = U16(tail, end + 10);
            var directorySize = U32(tail, end + 12);
            var directoryOffset = U32(tail, end + 16);
            var endOffset = stream.Length - tailLength + end;
            if (U16(tail, end + 4) != 0 || U16(tail, end + 6) != 0 ||
                U16(tail, end + 20) != 0 ||
                U16(tail, end + 8) != count || count == 0 || count > MaximumEntries ||
                directoryOffset == uint.MaxValue || directorySize == uint.MaxValue ||
                (long)directoryOffset + directorySize != endOffset)
                throw Invalid("Split/ZIP64 directory or inconsistent ZIP bounds.");
            stream.Position = directoryOffset;
            var result = new Dictionary<string, ZipHeader>(StringComparer.Ordinal);
            var collisions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var reader = new BinaryReader(stream, Encoding.UTF8, true);
            long expanded = 0;
            for (var index = 0; index < count; index++)
            {
                Check(budget, token);
                if (stream.Position + 46 > endOffset || reader.ReadUInt32() != 0x02014b50)
                    throw Invalid("Invalid central ZIP entry.");
                var madeBy = reader.ReadUInt16();
                var needed = reader.ReadUInt16();
                var flags = reader.ReadUInt16();
                var method = reader.ReadUInt16();
                reader.ReadUInt32(); // DOS time/date, diagnostic only.
                var header = new ZipHeader { Flags = flags, Method = method,
                    Crc = reader.ReadUInt32(), Compressed = reader.ReadUInt32(), Size = reader.ReadUInt32() };
                var nameLength = reader.ReadUInt16();
                var extraLength = reader.ReadUInt16();
                var commentLength = reader.ReadUInt16();
                var disk = reader.ReadUInt16();
                reader.ReadUInt16(); // Internal attributes do not grant filesystem rights.
                header.External = reader.ReadUInt32();
                header.Offset = reader.ReadUInt32();
                if (madeBy >> 8 != 3 || needed > 45 || (flags & ~0x800) != 0 ||
                    (method != 0 && method != 8) || disk != 0 || nameLength == 0 || extraLength != 0 || commentLength != 0 ||
                    nameLength > MaximumPathBytes + RootDirectory.Length + 2 ||
                    header.Compressed == uint.MaxValue || header.Size == uint.MaxValue || header.Offset == uint.MaxValue ||
                    stream.Position + nameLength + extraLength + commentLength > endOffset)
                    throw Invalid("Unsupported or malformed ZIP entry encoding.");
                header.NameBytes = reader.ReadBytes(nameLength);
                if ((flags & 0x800) == 0 && header.NameBytes.Any(value => value >= 128))
                    throw Invalid("Non-UTF8 ZIP member name.");
                header.Name = Utf8.GetString(header.NameBytes);
                var canonical = header.Name.EndsWith("/", StringComparison.Ordinal)
                    ? header.Name.Substring(0, header.Name.Length - 1) : header.Name;
                // The format limit is relative to the bundle root, while the ZIP
                // header has the additional fixed root prefix.
                if (canonical != RootDirectory && !canonical.StartsWith(RootDirectory + "/", StringComparison.Ordinal))
                    throw Invalid("ZIP member is outside its single root.");
                SafePath(canonical == RootDirectory ? canonical : canonical.Substring(RootDirectory.Length + 1));
                if (!collisions.Add(CollisionKey(canonical))) throw Invalid("Duplicate or normalized ZIP entry collision.");
                if (header.Size > (header.Name == RootDirectory + "/bundle.json" ? MaximumMetadataBytes : MaximumFileBytes))
                    throw Invalid("ZIP member exceeds the size limit.");
                expanded = checked(expanded + header.Size);
                if (expanded > MaximumExpandedBytes + MaximumMetadataBytes) throw Invalid("ZIP expanded total is excessive.");
                stream.Position += extraLength + commentLength;
                result.Add(header.Name, header);
            }
            if (stream.Position != endOffset) throw Invalid("ZIP directory length mismatch.");

            long previousEnd = 0;
            foreach (var header in result.Values.OrderBy(value => value.Offset))
            {
                Check(budget, token);
                if (header.Offset != previousEnd || header.Offset + 30 > directoryOffset)
                    throw Invalid("Overlapping, missing or prefixed ZIP local records.");
                stream.Position = header.Offset;
                if (reader.ReadUInt32() != 0x04034b50) throw Invalid("Missing ZIP local header.");
                var needed = reader.ReadUInt16();
                var flags = reader.ReadUInt16();
                var method = reader.ReadUInt16();
                reader.ReadUInt32();
                var crc = reader.ReadUInt32();
                long compressed = reader.ReadUInt32(), size = reader.ReadUInt32();
                var nameLength = reader.ReadUInt16();
                var extraLength = reader.ReadUInt16();
                if (needed > 45 || flags != header.Flags || method != header.Method || crc != header.Crc ||
                    nameLength != header.NameBytes.Length || stream.Position + nameLength + extraLength > directoryOffset)
                    throw Invalid("ZIP local header disagrees with central directory.");
                if (!reader.ReadBytes(nameLength).SequenceEqual(header.NameBytes)) throw Invalid("ZIP local name mismatch.");
                var extra = reader.ReadBytes(extraLength);
                var size64 = size == uint.MaxValue;
                var compressed64 = compressed == uint.MaxValue;
                var requiredFieldsLength = (size64 ? 8 : 0) + (compressed64 ? 8 : 0);
                // The controlled writer has no comments or arbitrary extras.
                // Its force_zip64=True local header needs exactly one size-only
                // field (normally 20 bytes including tag/length). Bounded names
                // plus this limit also bound ZipArchive's internal metadata work.
                if (extra.Length != (requiredFieldsLength == 0 ? 0 : requiredFieldsLength + 4))
                    throw Invalid("Unsupported or excessive local ZIP extra data.");
                if (requiredFieldsLength != 0)
                {
                    if (U16(extra, 0) != 1 || U16(extra, 2) != requiredFieldsLength)
                        throw Invalid("Only required ZIP64 local sizes are supported.");
                    var field = 4;
                    if (size64) { size = checked((long)U64(extra, field)); field += 8; }
                    if (compressed64) compressed = checked((long)U64(extra, field));
                }
                if (compressed != header.Compressed || size != header.Size) throw Invalid("ZIP local size mismatch.");
                header.End = checked(stream.Position + compressed);
                if (header.End > directoryOffset) throw Invalid("ZIP payload overlaps its directory.");
                previousEnd = header.End;
            }
            if (previousEnd != directoryOffset) throw Invalid("Untracked ZIP local content.");
            return result;
        }

        private static ushort U16(byte[] bytes, int offset) => (ushort)(bytes[offset] | bytes[offset + 1] << 8);
        private static uint U32(byte[] bytes, int offset) => (uint)(bytes[offset] | bytes[offset + 1] << 8 |
            bytes[offset + 2] << 16 | bytes[offset + 3] << 24);
        private static ulong U64(byte[] bytes, int offset) => U32(bytes, offset) | (ulong)U32(bytes, offset + 4) << 32;
        private static void ReadExactly(Stream stream, byte[] bytes, int offset, int count,
            MonotonicProbeBudget budget, CancellationToken token)
        {
            while (count > 0)
            {
                Check(budget, token);
                var read = stream.Read(bytes, offset, count);
                if (read == 0) throw Invalid("Truncated archive stream.");
                offset += read; count -= read;
            }
        }
    }
}
