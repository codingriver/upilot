using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using static CodingRiver.UPilot.Flow.Core.FlowEvidenceJson;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Stable references to committed records in a growing, append-only Suite report.</summary>
    public sealed class FlowReportStream
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private string _path, _owner;
        private long _length;
        private bool _sealed;
        private readonly Dictionary<string, (long offset, int bytes, string hash)> _records = new(StringComparer.Ordinal);

        // A lost in-memory key can only be restored from the original verified native receipt or the
        // exact published policy record of this Suite. Public audits never use this publication cache.
        private readonly HashSet<(string path, string relative, string session, string owner, long offset, long bytes, long first, long last, string hash)> _sealedCaptures = new();
        private static (string,string,string,string,long,long,long,long,string) SealKey(FlowReportArtifact a) =>
            (a.path, a.projectRelativePath, a.recordId, a.runId, a.offset, a.bytes, a.firstLine, a.lastLine, a.sha256);
        internal void RememberVerifiedCapture(FlowReportArtifact a) => _sealedCaptures.Add(SealKey(a));
        internal bool MissingReceipt(FlowReportArtifact a) => a.kind == FlowUnityLogFormat.Kind && a.referenceVersion == 2 && !_sealedCaptures.Contains(SealKey(a));
        internal void RestorePublishedCaptures(FlowStepSuiteRun suite, string root, Action guard)
        {
            foreach (var row in suite.caseRuns)
            {
                if (row.reportOutcome != "Written" || row.evidenceOutcome != "Verified" || !row.artifacts.Any(MissingReceipt)) continue;
                var policy = row.artifacts.SingleOrDefault(a => a.kind == "consolePolicy" && a.referenceVersion == 1 && a.recordType == "consolePolicy" && a.suiteRunId == suite.suiteRunId && a.runId == row.runId);
                if (policy == null) continue; // historical formats keep the independent verifier
                void CheckPath(FlowReportArtifact a) => Require(string.Equals(FlowCheckpointEvidenceStore.Resolve(FlowCheckpointEvidenceStore.ToReference(a), root),
                    Path.GetFullPath(a.path), Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), "CAPTURE_RANGE_PATH");
                CheckPath(policy); Read(policy, guard, out var record); var doc = Property(record, "value");
                if (Property(doc, "version")?.Value != "3" || !Bool(Property(doc,"policy"), "evidenceComplete")) continue;
                foreach (var a in row.artifacts.Where(MissingReceipt))
                {
                    CheckPath(a);
                    var item = Property(doc, "captureArtifacts").Elements().SingleOrDefault(x => String(x, "kind") == FlowUnityLogFormat.Kind);
                    if (item == null) continue;
                    var file = Property(item, "file");
                    Require(String(doc,"runId") == row.runId && a.runId == row.runId && String(doc,"sessionId") == a.recordId &&
                        String(file,"path") == a.projectRelativePath && String(file,"sha256") == a.sha256 && Integer(file,"bytes") == a.bytes &&
                        Integer(item,"offset") == a.offset && Integer(item,"firstLine") == a.firstLine && Integer(item,"lastLine") == a.lastLine, "PUBLISHED_CAPTURE_MISMATCH");
                    RememberVerifiedCapture(a);
                }
            }
        }
        internal bool CheckPublishedCapture(FlowReportArtifact a)
        {
            if (a.kind != FlowUnityLogFormat.Kind || a.referenceVersion != 2 || !_sealedCaptures.Contains(SealKey(a))) return false;
            UPilotOutputRetention.RequireSafePath(a.path);
            if (a.bytes != 0)
            {
                using var file = new FileStream(a.path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (file.Length < checked(a.offset + a.bytes)) throw new EndOfStreamException("FLOW_CAPTURE_RANGE_INCOMPLETE");
                FlowUnityLogFormat.CheckHeader(file, a.offset, a.bytes, a.recordId, a.runId);
            }
            return true;
        }

        internal FlowReportArtifact Append(FlowSuiteCheckpointV2 parent, string kind, string type,
            string runId, string valueJson, string projectRoot, Action guard)
        {
            string path = FlowRunOutput.ReportPath(parent, out var batchId);
            return Record(path, batchId, parent.suite.suiteRunId, parent.commitId, kind, type, runId, valueJson, projectRoot, guard, false);
        }

        internal FlowReportArtifact FinishBatch(string path, string batchId, string valueJson, string root, Action guard, bool observeOnly) =>
            Record(path, batchId, "", batchId, "sourceBatchSummary", "batchResult", "", valueJson, root, guard, observeOnly);

        private FlowReportArtifact Record(string path, string batchId, string suite, string commit, string kind, string type,
            string runId, string valueJson, string projectRoot, Action guard, bool observeOnly)
        {
            guard(); UPilotOutputRetention.RequireSafePath(path);
            string id = commit + ":" + type + ":" + runId;
            var row = Object(("recordVersion", Number(1)), ("recordId", Text(id)), ("recordType", Text(type)),
                ("suiteRunId", Text(suite)), ("runId", Text(runId)), ("executionCommit", Text(commit)), ("value", ParseValue(valueJson)));
            if (batchId != null) FlowJsonCodec.SetProperty(row, "batchId", Text(batchId));
            byte[] bytes = Utf8.GetBytes(FlowCanonicalJson.Write(row) + "\n");
            if (bytes.Length > FlowCheckpointJsonPreflight.MaximumUtf8Bytes) throw new InvalidDataException("FLOW_REPORT_RECORD_LIMIT");
            if (!observeOnly) Directory.CreateDirectory(Path.GetDirectoryName(path));
            string hash = Hash(bytes), owner = batchId ?? suite;
            using var stream = new FileStream(FlowFileStreamPath.ForIO(path), observeOnly ? FileMode.Open : FileMode.OpenOrCreate,
                observeOnly ? FileAccess.Read : FileAccess.ReadWrite, FileShare.Read);
            // Every Suite header and result uses this executor's same cursor. Reindex only on cold open / reload.
            if (_path != path)
            {
                _path = null; _records.Clear(); _length = 0; _sealed = false;
                if (stream.Length != 0)
                {
                    stream.Position = stream.Length - 1;
                    if (stream.ReadByte() != '\n') throw new InvalidDataException("FLOW_REPORT_STREAM_INCOMPLETE");
                    stream.Position = 0;
                    using var reader = new StreamReader(stream, Utf8, false, 65536, true);
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        guard(); var record = Parse(line);
                        if (_sealed || !string.Equals(Property(record, "batchId")?.Value, batchId, StringComparison.Ordinal)
                            || batchId == null && String(record, "suiteRunId") != suite)
                            throw new InvalidDataException("FLOW_REPORT_STREAM_OWNER_MISMATCH");
                        if (batchId != null)
                        {
                            string recordSuite = String(record, "suiteRunId"), recordCommit = String(record, "executionCommit"),
                                recordType = String(record, "recordType"), recordRun = String(record, "runId");
                            bool validOwner = recordType == "batchResult" ? recordSuite == "" && recordRun == "" && recordCommit == batchId
                                : recordSuite.Length != 0 && recordCommit.StartsWith(recordSuite + "/", StringComparison.Ordinal);
                            if (!validOwner || Integer(record, "recordVersion") != 1 || String(record, "recordId") != recordCommit + ":" + recordType + ":" + recordRun)
                                throw new InvalidDataException("FLOW_REPORT_RECORD_IDENTITY_MISMATCH");
                        }
                        byte[] original = Utf8.GetBytes(line + "\n");
                        if (!_records.TryAdd(String(record, "recordId"), (_length, original.Length, Hash(original))))
                            throw new InvalidDataException("FLOW_REPORT_RECORD_DUPLICATE");
                        _length = checked(_length + original.Length);
                        _sealed = batchId != null && String(record, "recordType") == "batchResult";
                    }
                }
                _path = path; _owner = owner;
            }
            if (_owner != owner) throw new InvalidDataException("FLOW_REPORT_STREAM_OWNER_MISMATCH");
            if (_length != stream.Length) throw new InvalidDataException("FLOW_REPORT_STREAM_CHANGED");
            long offset;
            if (_records.TryGetValue(id, out var existing))
            {
                if (existing.bytes != bytes.Length || existing.hash != hash) throw new InvalidDataException("FLOW_REPORT_RECORD_CONFLICT");
                offset = existing.offset;
            }
            else
            {
                if (observeOnly || _sealed) throw new InvalidDataException("FLOW_REPORT_RECORD_UNVERIFIED");
                guard(); offset = stream.Length; stream.Position = offset;
                stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
                _records.Add(id, (offset, bytes.Length, hash)); _length = stream.Length;
                if (batchId != null && type == "batchResult") _sealed = true;
            }
            guard();
            return new FlowReportArtifact { kind = kind, path = path, projectRelativePath = Path.GetRelativePath(projectRoot, path).Replace('\\', '/'),
                referenceVersion = 1, offset = offset, bytes = bytes.Length, sha256 = hash, recordId = id, recordType = type,
                suiteRunId = suite, runId = runId, executionCommit = commit };
        }

        // reportSha256 remains the digest of the complete sealed file, not the last record's hash.
        internal static string SealedHash(FlowReportArtifact footer, Action guard)
        {
            UPilotOutputRetention.RequireSafePath(footer.path);
            using var stream = new FileStream(FlowFileStreamPath.ForIO(footer.path), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != checked(footer.offset + footer.bytes)) throw new InvalidDataException("FLOW_SOURCE_BATCH_REPORT_UNVERIFIED");
            using var digest = SHA256.Create(); using var tail = SHA256.Create();
            byte[] buffer = new byte[65536]; int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) != 0)
            {
                guard(); digest.TransformBlock(buffer, 0, read, null, 0);
                int suffix = (int)Math.Min(read, Math.Max(0L, stream.Position - footer.offset));
                if (suffix > 0) tail.TransformBlock(buffer, read - suffix, suffix, null, 0);
            }
            tail.TransformFinalBlock(System.Array.Empty<byte>(), 0, 0); digest.TransformFinalBlock(System.Array.Empty<byte>(), 0, 0); guard();
            if (string.Concat(tail.Hash.Select(value => value.ToString("x2"))) != footer.sha256)
                throw new InvalidDataException("FLOW_SOURCE_BATCH_REPORT_UNVERIFIED");
            return string.Concat(digest.Hash.Select(value => value.ToString("x2")));
        }
        public static string ResolvePath(FlowReportArtifact reference) => FlowRunOutput.ResolveRecordPath(reference);
        private static FileStream OpenRecord(FlowReportArtifact reference)
        {
            FileStream Open(string path) => new FileStream(FlowFileStreamPath.ForIO(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try { return Open(reference.path); }
            catch (FileNotFoundException) when (Path.GetFileName(reference.path) == FlowRunOutput.PendingStream) { return Open(ResolvePath(reference)); }
        }
        public static byte[] Read(FlowReportArtifact reference, Action guard) => Read(reference, guard, out _);
        private static byte[] Read(FlowReportArtifact reference, Action guard, out System.Xml.Linq.XElement record)
        {
            guard(); UPilotOutputRetention.RequireSafePath(reference.path);
            if (reference.referenceVersion != 1 || reference.offset < 0 || reference.bytes <= 0
                || reference.bytes > FlowCheckpointJsonPreflight.MaximumUtf8Bytes)
                throw new InvalidDataException("FLOW_REPORT_RECORD_REFERENCE_INVALID");
            using var stream = OpenRecord(reference);
            if (stream.Length < checked(reference.offset + reference.bytes)) throw new EndOfStreamException("FLOW_REPORT_RECORD_MISSING");
            stream.Position = reference.offset;
            byte[] bytes = new byte[checked((int)reference.bytes)];
            int cursor = 0;
            while (cursor < bytes.Length)
            { guard(); int count = stream.Read(bytes, cursor, Math.Min(65536, bytes.Length - cursor));
                if (count == 0) throw new EndOfStreamException(); cursor += count; }
            if (Hash(bytes) != reference.sha256) throw new InvalidDataException("FLOW_REPORT_RECORD_HASH_MISMATCH");
            record = Parse(Utf8.GetString(bytes));
            if (Integer(record, "recordVersion") != 1 || String(record, "recordId") != reference.recordId
                || String(record, "recordType") != reference.recordType || String(record, "suiteRunId") != reference.suiteRunId
                || String(record, "runId") != reference.runId || String(record, "executionCommit") != reference.executionCommit)
                throw new InvalidDataException("FLOW_REPORT_RECORD_IDENTITY_MISMATCH");
            guard(); return bytes;
        }
        public static string ReadValue(FlowReportArtifact reference, Action guard)
        {
            Read(reference, guard, out var record);
            return FlowCanonicalJson.Write(Property(record, "value"));
        }
        private static string Hash(byte[] bytes)
        { using var hash = SHA256.Create(); return string.Concat(hash.ComputeHash(bytes).Select(value => value.ToString("x2"))); }
    }
}
