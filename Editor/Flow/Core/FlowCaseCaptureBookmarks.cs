using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using static CodingRiver.UPilot.Flow.Core.FlowEvidenceJson;

namespace CodingRiver.UPilot.Flow.Core
{
    // Worker-only view of a terminal, owned Capture receipt. Historical/fake hosts without an index
    // follow the original full verifier. No cache of message strings or mutable live Capture state.
    internal sealed class FlowCaseCaptureBookmarks
    {
        private string _caseId;
        private readonly FlowCaptureIndex _index;
        private readonly Dictionary<(string, bool), long> _marks;
        private readonly FlowCaptureLevelSpan[] _levels;
        private readonly string _suffixHash;
        private readonly FlowCaptureWriterHeaders _diagnosticHeaders;
        private readonly FlowCaptureHashSlice[] _slices;
        internal readonly string VerificationMode, VerificationReason;
        internal readonly long RecoveryReadBytes, SealHashReadBytes;
        internal long PolicyReadBytes { get; private set; }
        internal readonly long FullReadbackBytes;
        internal readonly FlowCaptureRange CaseRange;
        internal static bool HeaderPolicy(IEnumerable<FlowLogRule> rules, bool legacy) => !legacy && rules.All(r => r != null && r.action == "allow" && r.maximumCount < 0 &&
            string.IsNullOrEmpty(r.messageContains) && string.IsNullOrEmpty(r.stackContains) && string.IsNullOrEmpty(r.messageRegex) && string.IsNullOrEmpty(r.stackRegex));
        private FlowCaseCaptureBookmarks(FlowCaptureIndex index, string levels, string suffixHash, FlowStepRun run, string mode, string headerJson, long bytes, string slices, string reason, long recoveryBytes, long sealBytes)
        {
            _index = index; _suffixHash = suffixHash;
            _slices = string.IsNullOrEmpty(slices) ? null : Decode<FlowCaptureHashSlice[]>(slices);
            VerificationReason = reason; RecoveryReadBytes = recoveryBytes; SealHashReadBytes = sealBytes;
            VerificationMode = mode; FullReadbackBytes = mode == "fullReadback" ? bytes : 0;
            if (mode == "writerReceipt" || mode == "fullReadback" && !string.IsNullOrEmpty(headerJson))
            {
                Require(!string.IsNullOrEmpty(headerJson), "CAPTURE_WRITER_PROJECTION_MISSING");
                _diagnosticHeaders = Decode<FlowCaptureWriterHeaders>(headerJson);
                Require(_diagnosticHeaders != null, "CAPTURE_WRITER_PROJECTION_MISSING");
            }
            _marks = index.marks.ToDictionary(m => (m.instanceId, m.endExclusive), m => m.sequence);
            CaseRange = Occurrence(run.runId);
            Require(CaseRange != null && CaseRange.startInclusive.sequenceAtCursor == run.captureStartSequence &&
                CaseRange.endExclusive.sequenceAtCursor == run.captureEndSequence, "CAPTURE_CASE_BOOKMARK");
            _levels = string.IsNullOrEmpty(levels) ? null : Decode<FlowCaptureLevelSpan[]>(levels);
        }
        private static T Decode<T>(string json)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream);
        }
        internal static FlowCaseCaptureBookmarks From(FlowRunCheckpointV2 child, FlowReportArtifact artifact)
        {
            var run = child.header;
            if (artifact == null || !run.captureStopVerified) return null;
            var receipt = child.resourceReceipts.SingleOrDefault(r => r.kind == "Capture" && r.operation == "Verify" && r.terminal && r.verified && string.IsNullOrEmpty(r.errorCode));
            if (receipt == null) return null;
            var facts = Parse(receipt.ownedFactsJson); var manifest = Parse(String(facts, "manifestJson"));
            var raw = Property(manifest, "flowBookmarks");
            if (Kind(raw) != "object" || string.IsNullOrEmpty(Property(raw,"captureSessionId")?.Value)) return null;
            Require(artifact.kind == FlowUnityLogFormat.Kind && artifact.referenceVersion == 2 && run.runId == artifact.runId && run.captureSessionId == artifact.recordId &&
                String(manifest,"sessionId") == artifact.recordId && String(manifest,"ownerId") == artifact.runId && String(manifest,"sha256") == artifact.sha256 &&
                Integer(manifest,"offset") == artifact.offset && Integer(manifest,"fileBytes") == artifact.bytes && Integer(manifest,"firstLine") == artifact.firstLine &&
                Integer(manifest,"lastLine") == artifact.lastLine && String(manifest,"jsonlPath") == artifact.path, "CAPTURE_RECEIPT_MISMATCH");
            var index = Decode<FlowCaptureIndex>(FlowCanonicalJson.Write(raw));
            Require(index.captureSessionId == artifact.recordId && index.segmentId == artifact.recordId + ":0", "CAPTURE_BOOKMARK_IDENTITY");
            long Bytes(string field) => Property(manifest, field) == null ? 0 : Integer(manifest, field);
            return new FlowCaseCaptureBookmarks(index, Property(facts,"verifiedLevelSpansJson")?.Value, Property(facts,"verifiedCaseSuffixSha256")?.Value, run,
                Property(facts,"captureVerificationMode")?.Value, Property(facts,"diagnosticHeaderJson")?.Value, artifact.bytes,
                Property(facts,"policySlicesJson")?.Value, Property(facts,"captureVerificationReason")?.Value, Bytes("captureRecoveryReadBytes"), Bytes("captureSealHashReadBytes")) { _caseId = child.control?.caseId };
        }
        internal FlowCaptureRange Occurrence(string id)
        {
            if (!_marks.TryGetValue((id,false), out long from)) return null; // e.g. a pre-Capture preparation or a skipped Step
            if (!_marks.TryGetValue((id,true), out long to)) throw new InvalidDataException("FLOW_CAPTURE_MARK_END_MISSING");
            return _index.Range(from,to);
        }
        private void WarnCaseRead(FlowReportArtifact file, FileStream stream, string reason)
        {
            // Only when starting at record zero does the session header join the body without a gap.
            long start = CaseRange.startInclusive.sequenceAtCursor == 0 ? file.offset : CaseRange.startInclusive.fileByteOffset;
            FlowUnityLogFormat.WarnFullRead(stream.Length, start, CaseRange.endExclusive.fileByteOffset - start,
                file.recordId, file.runId, "casePolicy", reason, "case", _caseId);
        }
        // Classify every sequence once, preserving Case-wide budgets. Only original text predicates
        // whose declared scopes overlap the slice need payloads; other rows already have level/source/lines.
        private void VisitScoped(FlowReportArtifact file, string root, FlowLogRule[] rules, FlowLogInterval[] intervals,
            long from, long to, Action<FlowConsoleRecord> visit, Action guard)
        {
            var origin = _index.Exact(0); var cursor = origin;
            byte[] codes = _diagnosticHeaders.Decode(to); var lines = _diagnosticHeaders.Lines(codes.Length, origin.fileLineAtCursor, CaseRange.endExclusive.fileLineAtCursor);
            var bodyRules = rules.Where(r => !string.IsNullOrEmpty(r.messageContains) || !string.IsNullOrEmpty(r.messageRegex) ||
                !string.IsNullOrEmpty(r.stackContains) || !string.IsNullOrEmpty(r.stackRegex)).ToArray();
            bool Match(string[] choices, string value) => choices == null || choices.Length == 0 || choices.Contains(value, FlowCatalog.IdComparer);
            // Plan from the already decoded headers once, not by inspecting the file or rescanning
            // payloads. Several selected slices can together make one full Case read.
            var needsBody = new bool[_slices.Length];
            bool fullCase = from < to;
            for (int n = 0; n < _slices.Length; n++)
            {
                guard(); var start = cursor; var end = cursor = _slices[n].endExclusive; long lo = start.sequenceAtCursor, hi = end.sequenceAtCursor;
                Require(hi > lo && hi <= to && end.fileByteOffset > start.fileByteOffset && lines[hi] == end.fileLineAtCursor, "CAPTURE_SLICE_BOUNDARY");
                if (hi <= from) continue;
                Require(lo >= from, "CAPTURE_SLICE_CASE_START");
                bool NeedsBytes(FlowLogRule r)
                {
                    if ((r.phaseIds?.Length > 0 || r.caseIds?.Length > 0) && !intervals.Any(i => i.fromSequenceInclusive < hi && i.toSequenceExclusive > lo &&
                        Match(r.phaseIds, i.phaseId) && Match(r.caseIds, i.caseId))) return false;
                    if (r.levels == null || r.levels.Length == 0) return true;
                    for (long i = lo; i < hi; i++) { if ((i & 255) == 0) guard(); if (Match(r.levels, _diagnosticHeaders.levels[codes[i]])) return true; }
                    return false;
                }
                needsBody[n] = bodyRules.Any(NeedsBytes);
                fullCase &= needsBody[n];
            }
            Require(cursor.sequenceAtCursor == to && cursor.fileByteOffset == CaseRange.endExclusive.fileByteOffset, "CAPTURE_SLICE_COVERAGE");
            FileStream stream = null;
            try
            {
                cursor = origin;
                for (int n = 0; n < _slices.Length; n++)
                {
                    guard(); var piece = _slices[n]; var start = cursor; var end = cursor = piece.endExclusive;
                    long lo = start.sequenceAtCursor, hi = end.sequenceAtCursor;
                    if (hi <= from) continue;
                    if (!needsBody[n]) { _diagnosticHeaders.VisitDecoded(codes, lo, hi, visit, guard, lines); continue; }
                    using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    if (stream == null)
                    {
                        string path = FlowCheckpointEvidenceStore.Resolve(FlowCheckpointEvidenceStore.ToReference(file), root);
                        Require(string.Equals(path, Path.GetFullPath(file.path), Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), "CAPTURE_RANGE_PATH");
                        stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        FlowUnityLogFormat.CheckHeader(stream, file.offset, file.bytes, file.recordId, file.runId, lo == 0 ? digest : null);
                        if (fullCase) WarnCaseRead(file, stream, "textRulesCoverCase");
                    }
                    long started = System.Diagnostics.Stopwatch.GetTimestamp();
                    try {
                        FlowUnityLogFormat.ScanRange(stream, start.In(file.recordId,_index.segmentId), end.In(file.recordId,_index.segmentId), visit, guard, digest: digest);
                        Require(FlowUnityLogFormat.Hex(digest.GetHashAndReset()) == piece.sha256, "CAPTURE_POLICY_HASH");
                    }
                    catch (Exception e) { FlowUnityLogFormat.ReadFailed(e, "casePolicy", file.recordId, start.fileByteOffset, end.fileByteOffset-start.fileByteOffset, Math.Max(0,stream.Position-start.fileByteOffset), started); throw; }
                    finally { PolicyReadBytes += Math.Max(0, stream.Position - start.fileByteOffset); }
                }
            }
            finally { stream?.Dispose(); }
        }
        internal void VisitPolicy(FlowReportArtifact file, string root, FlowLogRule[] rules, bool legacy, FlowLogInterval[] intervals, Action<FlowConsoleRecord> visit, Action guard)
        {
            long from = CaseRange.startInclusive.sequenceAtCursor, to = CaseRange.endExclusive.sequenceAtCursor;
            if (_slices != null)
            {
                VisitScoped(file, root, rules, intervals, from, to, visit, guard); return;
            }
            if (_diagnosticHeaders != null)
            {
                Require(HeaderPolicy(rules, legacy), "CAPTURE_STRICT_POLICY_REQUIRES_DISK");
                _diagnosticHeaders.Visit(from, to, visit, guard); return;
            }
            if (_levels != null && HeaderPolicy(rules, legacy))
            {
                // The regular evaluator still owns scopes, source exemptions and exact counts. Only the
                // projected fields it actually reads are supplied, never a fabricated classification.
                long cursor = 0; var header = new FlowConsoleRecord();
                foreach (var span in _levels)
                {
                    guard(); Require(span.from == cursor && span.to > cursor && span.to <= to, "CAPTURE_LEVEL_COVERAGE"); cursor = span.to;
                    header.logType = span.level; header.diagnosticSource = span.source;
                    for (long n = Math.Max(from, span.from); n < span.to; n++) { header.sequence = n; visit(header); }
                }
                Require(cursor == to, "CAPTURE_LEVEL_COVERAGE"); return;
            }
            // Payload-dependent rules are strict, but do not verify unrelated sessions or reread a prefix.
            string path = FlowCheckpointEvidenceStore.Resolve(FlowCheckpointEvidenceStore.ToReference(file), root);
            Require(string.Equals(path, Path.GetFullPath(file.path), Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), "CAPTURE_RANGE_PATH");
            if (from == to) return;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            // If the Case starts at sequence 0 its original digest includes the session header.
            // Otherwise the seal worker attested just this suffix during that same strict pass.
            FlowUnityLogFormat.CheckHeader(stream, file.offset, file.bytes, file.recordId, file.runId, from == 0 ? digest : null);
            // This pass lacks trusted per-slice evidence, even if the authored rule was already narrow.
            WarnCaseRead(file, stream, "strictCasePolicy");
            long start = CaseRange.startInclusive.fileByteOffset, started = System.Diagnostics.Stopwatch.GetTimestamp();
            try {
                FlowUnityLogFormat.ScanRange(stream, CaseRange.startInclusive.In(_index.captureSessionId,_index.segmentId), CaseRange.endExclusive.In(_index.captureSessionId,_index.segmentId), visit, guard, digest: digest);
                Require(FlowUnityLogFormat.Hex(digest.GetHashAndReset()) == (from == 0 ? file.sha256 : _suffixHash), "CAPTURE_POLICY_HASH");
            }
            catch (Exception e) { FlowUnityLogFormat.ReadFailed(e, "casePolicy", file.recordId, start, CaseRange.endExclusive.fileByteOffset-start, Math.Max(0,stream.Position-start), started); throw; }
            finally { PolicyReadBytes += Math.Max(0, stream.Position - start); }
        }
    }
}
