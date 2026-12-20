using System;
using System.IO;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>完整记录之间的书签。区间统一为 [StartInclusive, EndExclusive)，不是两条已写日志。</summary>
    public readonly struct CapturePosition
    {
        /// <summary>采集会话的原始 ID。序号只在此会话内有效；不同 Case/会话的坐标不得相减。</summary>
        public readonly string CaptureSessionId;
        /// <summary>清单中的逻辑文件段标识，不是磁盘路径。不同段必须拆段读取，不能跨文件相减偏移或行号。</summary>
        public readonly string SegmentId;
        /// <summary>游标右侧第一条记录的序号，从 0 开始。起点包含、终点不包含；连续无丢失时记录数 = end - start，堆栈换行不增加记录数。</summary>
        public readonly long SequenceAtCursor;
        /// <summary>游标右侧记录头的物理行号，从 1 开始，在 EOF 处表示下一条记录若写入将占用的行，并非文件中已存在一行。非空同段区间展示为 start 行至 end 行减 1；空区间没有最后一行。</summary>
        public readonly long FileLineAtCursor;
        /// <summary>从物理文件开头算起的 UTF-8 字节偏移，从 0 开始；允许等于 EOF。Seek(start)，只读取 end - start 字节，不加一。与 FileLineAtCursor 指向同一记录头（或 EOF）；不可由行号或字符数推算。</summary>
        public readonly long FileByteOffset;

        public CapturePosition(string captureSessionId, string segmentId, long sequenceAtCursor, long fileLineAtCursor, long fileByteOffset)
        {
            if (string.IsNullOrEmpty(captureSessionId) || string.IsNullOrEmpty(segmentId)) throw new ArgumentException("FLOW_CAPTURE_POSITION_IDENTITY");
            if (sequenceAtCursor < 0) throw new ArgumentOutOfRangeException(nameof(sequenceAtCursor));
            if (fileLineAtCursor < 1) throw new ArgumentOutOfRangeException(nameof(fileLineAtCursor));
            if (fileByteOffset < 0) throw new ArgumentOutOfRangeException(nameof(fileByteOffset));
            CaptureSessionId = captureSessionId; SegmentId = segmentId; SequenceAtCursor = sequenceAtCursor; FileLineAtCursor = fileLineAtCursor; FileByteOffset = fileByteOffset;
        }

        /// <summary>同段 [this, endExclusive) 的字节数。相邻步骤可以共用同一边界；零记录要求三个坐标均相同。</summary>
        public long ByteLengthTo(CapturePosition endExclusive)
        {
            if (string.IsNullOrEmpty(CaptureSessionId) || string.IsNullOrEmpty(SegmentId) || CaptureSessionId != endExclusive.CaptureSessionId || SegmentId != endExclusive.SegmentId ||
                endExclusive.SequenceAtCursor < SequenceAtCursor || endExclusive.FileLineAtCursor < FileLineAtCursor || endExclusive.FileByteOffset < FileByteOffset ||
                (endExclusive.SequenceAtCursor == SequenceAtCursor) != (endExclusive.FileLineAtCursor == FileLineAtCursor) ||
                (endExclusive.SequenceAtCursor == SequenceAtCursor) != (endExclusive.FileByteOffset == FileByteOffset)) throw new InvalidDataException("FLOW_CAPTURE_RANGE_MISMATCH");
            return endExclusive.FileByteOffset - FileByteOffset;
        }
    }

    // Unity JsonUtility does not persist readonly fields. The wire format keeps identity once per range/index;
    // a missing range is not a successful empty scan. All three coordinates have CapturePosition semantics.
    [Serializable] public sealed class FlowCaptureAnchor
    {
        /// <inheritdoc cref="CapturePosition.SequenceAtCursor"/>
        public long sequenceAtCursor;
        /// <inheritdoc cref="CapturePosition.FileLineAtCursor"/>
        public long fileLineAtCursor;
        /// <inheritdoc cref="CapturePosition.FileByteOffset"/>
        public long fileByteOffset;
        public CapturePosition In(string session, string segment) => new CapturePosition(session, segment, sequenceAtCursor, fileLineAtCursor, fileByteOffset);
    }
    [Serializable] public sealed class FlowCaptureMark
    {
        public string instanceId; public bool endExclusive; public long sequence;
    }
    [Serializable] public sealed class FlowCaptureRange
    {
        public string captureSessionId, segmentId;
        public FlowCaptureAnchor startInclusive, endExclusive;
    }
    // Run-length projection of *verified* headers for payload-independent diagnostic policies only.
    [Serializable] public sealed class FlowCaptureLevelSpan
    {
        public long from, to; // Session sequence numbers, [from,to).
        public string level, source;
    }
    // Writer-side projection for diagnostic rules. One byte per record indexes a bounded dictionary
    // of (level, source); contains no message/stack. Alternating levels do not create an object per log.
    [Serializable] public sealed class FlowCaptureWriterHeaders
    {
        public const int MaxRecords = 256 * 1024, MaxKinds = 64, MaxLabelChars = 128;
        public string[] levels, sources;
        public string codes; // Base64 rather than a JSON array of numbers in the checkpoint.
        // Only for policies that may block: unsigned 7-bit line counts retain original clickable line ranges.
        [System.Runtime.Serialization.OptionalField] public string lineCounts;
        public long[] Lines(int count, long first, long end)
        {
            if (lineCounts == null || lineCounts.Length > ((count * 5L + 2) / 3) * 4) throw new InvalidDataException("FLOW_CAPTURE_LINE_COVERAGE");
            byte[] data = Convert.FromBase64String(lineCounts); var lines = new long[count + 1]; lines[0] = first; int p = 0;
            for (int i = 0; i < count; i++)
            {
                long n = 0; int shift = 0, b;
                do { if (p >= data.Length || shift > 28) throw new InvalidDataException("FLOW_CAPTURE_LINE_SPAN");
                     b = data[p++]; n |= (long)(b & 127) << shift; shift += 7; } while (b >= 128);
                if (n == 0 || n > int.MaxValue) throw new InvalidDataException("FLOW_CAPTURE_LINE_SPAN");
                lines[i+1] = checked(lines[i] + n);
            }
            if (p != data.Length || lines[count] != end) throw new InvalidDataException("FLOW_CAPTURE_LINE_COVERAGE");
            return lines;
        }

        public void Visit(long from, long to, Action<FlowConsoleRecord> consume, Action guard)
        {
            VisitDecoded(Decode(to), from, to, consume, guard);
        }
        public byte[] Decode(long to)
        {
            if (to < 0 || to > MaxRecords || levels == null || sources == null || levels.Length != sources.Length ||
                levels.Length > MaxKinds || codes == null || codes.Length != ((to + 2) / 3) * 4) throw new InvalidDataException("FLOW_CAPTURE_WRITER_HEADER_COVERAGE");
            var rows = Convert.FromBase64String(codes);
            if (rows.LongLength != to) throw new InvalidDataException("FLOW_CAPTURE_WRITER_HEADER_COVERAGE");
            return rows;
        }
        public void VisitDecoded(byte[] rows, long from, long to, Action<FlowConsoleRecord> consume, Action guard, long[] lines = null)
        {
            if (from < 0 || to < from || to > rows.LongLength) throw new InvalidDataException("FLOW_CAPTURE_WRITER_HEADER_COVERAGE");
            var row = new FlowConsoleRecord();
            for (int n = checked((int)from); n < to; n++)
            {
                if ((n & 255) == 0) guard();
                int key = rows[n];
                if (key >= levels.Length) throw new InvalidDataException("FLOW_CAPTURE_WRITER_HEADER_KIND");
                if (lines != null) { row.firstLine = lines[n]; row.lastLine = lines[n+1] - 1; }
                row.sequence = n; row.logType = levels[key]; row.diagnosticSource = sources[key]; consume(row);
            }
        }
    }
    // SHA-256 of the original written bytes up to endExclusive, starting at the previous slice end.
    // Slice zero includes the session header. Internal evidence; the public artifact still hashes the entire raw range.
    [Serializable] public sealed class FlowCaptureHashSlice
    {
        public FlowCaptureAnchor endExclusive;
        public string sha256;
    }
    [Serializable] public sealed class FlowCaptureIndex
    {
        public string captureSessionId, segmentId;
        public FlowCaptureAnchor[] anchors; public FlowCaptureMark[] marks;
        public FlowCaptureRange Range(long from, long to)
        {
            var start = Exact(from); var end = Exact(to);
            if (start == null || end == null) throw new InvalidDataException("FLOW_CAPTURE_MARK_NOT_COMMITTED");
            start.In(captureSessionId, segmentId).ByteLengthTo(end.In(captureSessionId, segmentId));
            return new FlowCaptureRange { captureSessionId = captureSessionId, segmentId = segmentId, startInclusive = start, endExclusive = end };
        }
        public FlowCaptureAnchor AtOrBefore(long sequence)
        {
            int low = 0, high = anchors.Length;
            while (low < high) { int m = low + (high - low) / 2; if (anchors[m].sequenceAtCursor <= sequence) low = m + 1; else high = m; }
            return low == 0 ? null : anchors[low - 1];
        }
        public FlowCaptureAnchor AtOrAfter(long sequence)
        {
            int low = 0, high = anchors.Length;
            while (low < high) { int m = low + (high - low) / 2; if (anchors[m].sequenceAtCursor < sequence) low = m + 1; else high = m; }
            return low == anchors.Length ? null : anchors[low];
        }
        public FlowCaptureAnchor Exact(long sequence)
        {
            var a = AtOrBefore(sequence); return a?.sequenceAtCursor == sequence ? a : null;
        }
    }
}
