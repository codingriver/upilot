using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CodingRiver.UPilot.Flow
{
    // Lengths are UTF-8 bytes: messages, stacks and mixed newlines round-trip without JSON escaping.
    public static class FlowUnityLogFormat
    {
        public const string FileName = "unity.log", Kind = "consoleCapture.range";
        public const string EmptyHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        // The Editor binds the existing diagnostic-only Warning sink once per domain. Core/Contracts
        // stay engine-free. Call once per actual body pass, after admission; never from a page loop.
        internal static Action<string> FullReadWarning;
        internal static void WarnFullRead(long fileBytes, long offset, long bytes, string session, string owner,
            string stage, string reason, string logicalScope = "capture", string caseId = null)
        {
            var warn = FullReadWarning;
            if (warn == null || bytes <= 0 || offset < 0 || offset > fileBytes - bytes) return;
            bool wholeFile = offset == 0 && bytes == fileBytes;
            string target = wholeFile ? "整份 unity.log" : logicalScope == "case" ? "本 Case 的完整日志区间（非整份 unity.log）" : "本 Capture 的完整日志段（非整份 unity.log）";
            string hint = stage == "query" ? "若只验证一次动作，请用 rangeOccurrenceId 指定产生事件的那次 Step；已限定或确需全部记录时无需调整。"
                : stage == "casePolicy" && reason == "textRulesCoverCase" ? "若规则只针对某个动作，请限定 nodeIds、phaseIds 或 levels；整场约束无需调整。"
                : stage == "sealHash" || stage == "recoverPrefix" || stage == "reconcile" ? "这是写入恢复或封口校验，不是用例查询过宽。"
                : reason == "strictCasePolicy" ? "本次没有可复用的分段证据，必须读取 Case 范围；不要为消除提示放宽规则。"
                : reason == "noOwnedReceipt" || reason == "manualStop" || reason == "fileChanged" ? "缺少可用的原始写入凭据或文件状态变化，须严格核验，不要放宽用例断言。"
                : "这是独立证据核验或导出；需要原文时无需调整用例。";
            warn(FormattableString.Invariant($"正在读取{target}。stage={stage} scope={(wholeFile ? "file" : logicalScope)} reason={reason} case={caseId ?? "-"} run={owner} session={session} offset={offset} plannedBytes={bytes} fileBytes={fileBytes}。{hint}"));
        }
        private static readonly UTF8Encoding Utf8 = new(false, true);
        public static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        private static string Escape(string text) => Convert.ToBase64String(Utf8.GetBytes(text ?? ""));
        private static void Header(Stream s, string text) { var bytes = Utf8.GetBytes(text + "\n"); s.Write(bytes, 0, bytes.Length); }
        public static void Start(Stream s, string session, string owner) => Header(s, "@capture/1 " + session + " " + Escape(owner));
        private static long BodyLines(string text)
        {
            long lines = 1; // Each body is followed by a framing LF (may form CRLF with its last byte).
            for (int i = 0; i < text.Length; i++) if (text[i] == '\n' || text[i] == '\r' && i + 1 < text.Length && text[i + 1] != '\n') lines++;
            return lines;
        }
        public static long Write(Stream s, FlowConsoleRecord row)
        {
            string msg = row.message ?? "", stack = row.stackTrace ?? "";
            byte[] a = Utf8.GetBytes(msg), b = Utf8.GetBytes(stack);
            Header(s, FormattableString.Invariant($"@{row.logType} {row.sequence} {row.timestampUtcMs} {row.threadId} {(row.isPlaying ? 1 : 0)} {a.Length} {b.Length} {Escape(row.diagnosticSource)}"));
            s.Write(a, 0, a.Length); s.WriteByte(10); s.Write(b, 0, b.Length); s.WriteByte(10);
            return 1 + BodyLines(msg) + BodyLines(stack);
        }
        private static readonly byte[] Lf = {10};
        // Hash the exact encoded bytes (not re-encoded strings). The optional second digest is only
        // needed when the logical Case starts after an already written Capture prefix.
        private static void HashPart(byte[] bytes, IncrementalHash digest, IncrementalHash suffix)
        {
            digest?.AppendData(bytes); digest?.AppendData(Lf);
            suffix?.AppendData(bytes); suffix?.AppendData(Lf);
        }
        private static string ReadHeader(Stream s, long end, IncrementalHash digest, IncrementalHash suffix = null)
        {
            using var header = new MemoryStream();
            while (s.Position < end && header.Length < 4096) { int b = s.ReadByte(); if (b == 10) { byte[] data=header.ToArray(); HashPart(data, digest, suffix); return Utf8.GetString(data); } if (b < 0) break; header.WriteByte((byte)b); }
            throw new InvalidDataException("FLOW_UNITY_LOG_HEADER");
        }
        private static string Body(Stream s, long end, string length, IncrementalHash digest, IncrementalHash suffix)
        {
            if (!int.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out int size) || size < 0 || size >= end - s.Position) throw new InvalidDataException("FLOW_UNITY_LOG_LENGTH");
            byte[] data = new byte[size]; int p = 0;
            while (p < size) { int n = s.Read(data, p, size - p); if (n == 0) throw new EndOfStreamException(); p += n; }
            if (s.ReadByte() != 10) throw new InvalidDataException("FLOW_UNITY_LOG_FRAME");
            HashPart(data, digest, suffix); return Utf8.GetString(data);
        }
        // Retain the original public signature for already compiled consumers.
        public static void Scan(Stream stream, long offset, long bytes, long firstLine, string session, string owner, Action<FlowConsoleRecord> visit, Action guard, IncrementalHash digest = null, Func<FlowConsoleRecord> create = null, long stopAfterSequence = long.MaxValue) =>
            ScanLocated(stream, offset, bytes, firstLine, session, owner, visit, guard, digest, create, stopAfterSequence, null, long.MaxValue, null);
        internal static void ScanLocated(Stream stream, long offset, long bytes, long firstLine, string session, string owner, Action<FlowConsoleRecord> visit, Action guard, IncrementalHash digest, Func<FlowConsoleRecord> create, long stopAfterSequence, Action<FlowConsoleRecord,long> located, long suffixOffset, IncrementalHash suffix, Action beforeFrames = null)
        {
            long end = checked(offset + bytes); stream.Position = offset;
            if (bytes <= 0 || offset < 0 || firstLine <= 0 || end > stream.Length || ReadHeader(stream, end, digest) != "@capture/1 " + session + " " + Escape(owner)) throw new InvalidDataException("FLOW_UNITY_LOG_IDENTITY");
            if (stream.Position < end) beforeFrames?.Invoke();
            ReadFrames(stream, end, checked(firstLine + 1), -1, visit, guard, digest, create, stopAfterSequence, located, suffixOffset, suffix);
        }
        // Validate the small capture header separately; a record bookmark never points at @capture/1.
        public static void CheckHeader(Stream stream, long offset, long bytes, string session, string owner, IncrementalHash digest = null)
        {
            if (offset < 0 || bytes <= 0 || checked(offset + bytes) > stream.Length) throw new InvalidDataException("FLOW_UNITY_LOG_IDENTITY");
            stream.Position = offset;
            if (ReadHeader(stream, checked(offset + bytes), digest) != "@capture/1 " + session + " " + Escape(owner)) throw new InvalidDataException("FLOW_UNITY_LOG_IDENTITY");
        }
        /// <summary>Read only frames between two already resolved record boundaries [startInclusive, endExclusive).</summary>
        public static void ScanRange(Stream stream, CapturePosition startInclusive, CapturePosition endExclusive, Action<FlowConsoleRecord> visit, Action guard, Func<FlowConsoleRecord> create = null, long stopAfterSequence = long.MaxValue, IncrementalHash digest = null)
        {
            startInclusive.ByteLengthTo(endExclusive);
            if (endExclusive.FileByteOffset > stream.Length) throw new EndOfStreamException("FLOW_CAPTURE_RANGE_INCOMPLETE");
            stream.Seek(startInclusive.FileByteOffset, SeekOrigin.Begin);
            var read = ReadFrames(stream, endExclusive.FileByteOffset, startInclusive.FileLineAtCursor, startInclusive.SequenceAtCursor, visit, guard, digest, create, stopAfterSequence);
            if (stopAfterSequence >= endExclusive.SequenceAtCursor - 1 && (read.line != endExclusive.FileLineAtCursor || read.next != endExclusive.SequenceAtCursor || stream.Position != endExclusive.FileByteOffset))
                throw new InvalidDataException("FLOW_CAPTURE_RANGE_INCOMPLETE");
        }
        private static (long line, long next) ReadFrames(Stream stream, long end, long line, long expected, Action<FlowConsoleRecord> visit, Action guard, IncrementalHash digest, Func<FlowConsoleRecord> create, long stopAfterSequence, Action<FlowConsoleRecord,long> located = null, long suffixOffset = long.MaxValue, IncrementalHash suffix = null)
        {
            long prior = -1;
            while (stream.Position < end)
            {
                guard?.Invoke(); long frameOffset = stream.Position; var frameHash = frameOffset >= suffixOffset ? suffix : null;
                string[] h = ReadHeader(stream, end, digest, frameHash).Split(' ');
                if (h.Length != 8 || !h[0].StartsWith("@", StringComparison.Ordinal) || h[4] != "0" && h[4] != "1") throw new InvalidDataException("FLOW_UNITY_LOG_RECORD");
                var row = create?.Invoke() ?? new FlowConsoleRecord();
                row.logType = h[0].Substring(1); row.sequence = long.Parse(h[1], NumberStyles.None, CultureInfo.InvariantCulture);
                row.timestampUtcMs = long.Parse(h[2], CultureInfo.InvariantCulture); row.threadId = int.Parse(h[3],CultureInfo.InvariantCulture);
                row.isPlaying = h[4] == "1"; row.diagnosticSource = Utf8.GetString(Convert.FromBase64String(h[7])); row.firstLine = line;
                if (expected >= 0 && row.sequence != expected++ || row.sequence <= prior) throw new InvalidDataException("FLOW_UNITY_LOG_SEQUENCE"); prior = row.sequence;
                row.message = Body(stream, end, h[5], digest, frameHash); row.stackTrace = Body(stream, end, h[6], digest, frameHash);
                line = checked(line + 1 + BodyLines(row.message) + BodyLines(row.stackTrace)); row.lastLine = line - 1; located?.Invoke(row, frameOffset); visit?.Invoke(row);
                if (row.sequence >= stopAfterSequence) break;
            }
            return (line, expected);
        }
        public static void Verify(FlowReportArtifact a, Action guard, Action<FlowConsoleRecord> visit = null) => VerifyLocated(a, guard, visit, null);
        public static void VerifyLocated(FlowReportArtifact a, Action guard, Action<FlowConsoleRecord> visit, Action<FlowConsoleRecord,long> located, long suffixOffset = long.MaxValue, IncrementalHash suffix = null) =>
            VerifyMeasured(a, guard, visit, located, suffixOffset, suffix, "stopVerify", null);
        // Attach I/O context to the original exception; don't change its type, stack or the deadline.
        public static void ReadFailed(Exception e, string stage, string session, long offset, long planned, long read, long started)
        {
            e.Data["UPilot.CaptureRead"] = FormattableString.Invariant($"captureRead stage={stage} session={session} offset={offset} plannedBytes={planned} readBytes={read} elapsedMs={(System.Diagnostics.Stopwatch.GetTimestamp()-started)*1000d/System.Diagnostics.Stopwatch.Frequency:F1}");
        }
        public static string FailureContext(Exception e)
        {
            for (; e != null; e = e.InnerException) if (e.Data["UPilot.CaptureRead"] is string info) return "\n" + info;
            return "";
        }
        public static void VerifyMeasured(FlowReportArtifact a, Action guard, Action<FlowConsoleRecord> visit, Action<FlowConsoleRecord,long> located, long suffixOffset, IncrementalHash suffix, string stage, Action<long,long> observed) =>
            VerifyFull(a, guard, visit, located, suffixOffset, suffix, stage, "independentAudit", observed);
        internal static void VerifyFull(FlowReportArtifact a, Action guard, Action<FlowConsoleRecord> visit = null, Action<FlowConsoleRecord,long> located = null,
            long suffixOffset = long.MaxValue, IncrementalHash suffix = null, string stage = "stopVerify", string reason = "independentAudit", Action<long,long> observed = null)
        {
            if (a.referenceVersion != 2 || a.kind != Kind || a.offset < 0 || a.bytes < 0 || string.IsNullOrEmpty(a.recordId) || string.IsNullOrEmpty(a.runId) || Path.GetFileName(a.path) != FileName) throw new InvalidDataException("FLOW_UNITY_LOG_REFERENCE");
            guard?.Invoke();
            if (a.bytes == 0) { if (a.firstLine != 0 || a.lastLine != 0 || a.sha256 != EmptyHash) throw new InvalidDataException("FLOW_UNITY_LOG_EMPTY"); return; }
            using var stream = new FileStream(a.path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long start = System.Diagnostics.Stopwatch.GetTimestamp(), last = 0;
            long ReadBytes() => Math.Max(0, stream.Position - a.offset);
            try
            {
                ScanLocated(stream, a.offset, a.bytes, a.firstLine, a.recordId, a.runId, row => { last = row.lastLine; visit?.Invoke(row); }, guard, sha, null, long.MaxValue, located, suffixOffset, suffix,
                    () => WarnFullRead(stream.Length, a.offset, a.bytes, a.recordId, a.runId, stage, reason));
                if (Hex(sha.GetHashAndReset()) != a.sha256) throw new InvalidDataException("FLOW_UNITY_LOG_HASH");
                if (last == 0 || last != a.lastLine) throw new InvalidDataException("FLOW_UNITY_LOG_LINES");
            }
            catch (Exception e) { ReadFailed(e, stage, a.recordId, a.offset, a.bytes, ReadBytes(), start); throw; }
            finally { observed?.Invoke(ReadBytes(), System.Diagnostics.Stopwatch.GetTimestamp() - start); }
        }
    }
}
