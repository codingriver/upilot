using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotConsoleCaptureService
    {
        private const string FlowHandoffKey = "UPilot.Console.FlowHandoff", StopPending = "FLOW_CAPTURE_STOP_PENDING";
        internal static long MarkFlowBoundary(string session, string instanceId, bool endExclusive, bool observeOnly)
        {
            lock (CaptureLock)
            {
                if (s_active?.Manifest.sessionId != session || s_active.Writer == null || !s_active.Manifest.active) return -1;
                return observeOnly ? s_active.Writer.Marked(instanceId, endExclusive) : s_active.Writer.Mark(instanceId, endExclusive, s_active.Manifest.nextSequence);
            }
        }
        private static string FlowSessionKey(string session) => ProjectSessionKey("UPilot.Console.Flow/" + session);
        private static string CursorKey(string path) => ProjectSessionKey("UPilot.Console.FlowCursor/" + path);
        private static ConsoleCaptureManifest SavedFlow(string session)
        {
            if (string.IsNullOrEmpty(session)) return null;
            string json = SessionState.GetString(FlowSessionKey(session), "");
            return json.Length == 0 ? null : JsonUtility.FromJson<ConsoleCaptureManifest>(json);
        }
        // At most one in-process writer proof. Never promote a persisted manifest or another session into a proof.
        private static FlowUnityLogWriter.SealReceipt s_lastWriterSeal;
        internal static FlowUnityLogWriter.SealReceipt OriginalWriterSeal(string session)
        {
            lock (CaptureLock) return s_lastWriterSeal?.Session == session ? s_lastWriterSeal : null;
        }
        private static ConsoleCaptureResult StartFlow(ConsoleCaptureManifest m, bool diagnosticWriterSeal, bool scopedPolicy)
        {
            m.artifactLayoutVersion = 4; m.segmentCount = 0; m.jsonlPath = Path.Combine(m.directory, FlowUnityLogFormat.FileName);
            m.manifestPath = m.summaryPath = "";
            string cursor = SessionState.GetString(CursorKey(m.jsonlPath), "");
            var pos = cursor.Length == 0 ? new FlowUnityLogWriter.Position() : JsonUtility.FromJson<FlowUnityLogWriter.Position>(cursor);
            var active = new ActiveCapture { Manifest = m, Writer = new FlowUnityLogWriter(m, pos, collectWriterHeaders: diagnosticWriterSeal, scopedPolicy: scopedPolicy), LastFlushTime = EditorApplication.timeSinceStartup };
            lock (CaptureLock) { s_lastWriterSeal = null; s_active = active; }
            EnsureSubscriptions(); return Result(true, "StartCapture", "", CloneManifest(m));
        }
        internal static void ApplyPosition(ConsoleCaptureManifest m, FlowUnityLogWriter.Position pos)
        {
            m.offset = pos.offset; m.fileBytes = pos.bytes; m.firstLine = pos.bytes == 0 ? 0 : pos.firstLine; m.lastLine = pos.bytes == 0 ? 0 : pos.lastLine;
            m.segmentCount = pos.bytes == 0 ? 0 : 1; m.sha256 = pos.hash; m.committedNext = pos.next;
        }
        internal static string PendingFlowStop { get { lock (CaptureLock) return s_active?.Writer != null && !s_active.Manifest.active ? s_active.Manifest.sessionId : ""; } }
        private static ConsoleCaptureResult BeginFlowStop(ActiveCapture active)
        {
            active.Stop ??= FinishFlowStop(active);
            if (active.Stop.IsCompleted) return active.Stop.GetAwaiter().GetResult();
            return new ConsoleCaptureResult { action = "StopCapture", errorCode = StopPending, error = StopPending, session = CloneManifest(active.Manifest) };
        }
        internal static Task<ConsoleCaptureResult> AwaitFlowStop(ConsoleCaptureResult initial)
        {
            if (initial?.errorCode != StopPending) return Task.FromResult(initial);
            lock (CaptureLock) return s_active?.Manifest.sessionId == initial.session.sessionId && s_active.Stop != null ? s_active.Stop
                : Task.FromResult(Result(false, "StopCapture", "FLOW_CAPTURE_STOP_IDENTITY", null));
        }
        private static async Task<ConsoleCaptureResult> FinishFlowStop(ActiveCapture active)
        {
            var m = active.Manifest;
            try { await active.Writer.Flush(m.nextSequence, true); }
            catch (Exception ex) { m.lastError = "Flow Console write failed: " + ex.GetType().Name; ReportFlowError(active, ex); }
            if (!ReferenceEquals(s_active, active)) return Result(false, "StopCapture", "FLOW_CAPTURE_OWNER_CHANGED", null);
            var p = active.Writer.Committed; active.Writer.Snapshot(m);
            if (string.IsNullOrEmpty(m.lastError) && (string.IsNullOrEmpty(p.hash) || p.next != m.nextSequence && m.droppedCount == 0))
            { m.lastError="FLOW_CAPTURE_FINAL_BOUNDARY_UNCONFIRMED"; ReportFlowError(active,new InvalidDataException(m.lastError)); }
            if (m.finishedAtUtcMs == 0) m.finishedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); m.durationSec = (m.finishedAtUtcMs - m.startedAtUtcMs) / 1000d;
            string receipt=JsonUtility.ToJson(m), index=GetCustomSessionIndexPath();
            try { await Task.Run(() => StoreFlowReceipt(index,receipt,m.sessionId)); }
            catch (Exception ex) { m.lastError="FLOW_CAPTURE_RECEIPT_WRITE_FAILED"; ReportFlowError(active,ex); }
            if (!ReferenceEquals(s_active,active)) return Result(false,"StopCapture","FLOW_CAPTURE_OWNER_CHANGED",null);
            SessionState.SetString(FlowSessionKey(m.sessionId), JsonUtility.ToJson(m));
            SessionState.SetString(CursorKey(m.jsonlPath), JsonUtility.ToJson(new FlowUnityLogWriter.Position { offset = checked(p.offset + p.bytes), lastLine = p.lastLine }));
            lock (CaptureLock) { s_lastWriterSeal = active.Writer.TakeSealReceipt(m, receipt); s_active = null; }
            RemoveSubscriptions(); return Result(string.IsNullOrEmpty(m.lastError), "StopCapture", m.lastError ?? "", CloneManifest(m));
        }
        // Reuse the existing bounded lookup index. There are no per-Capture metadata files in the run;
        // a terminal receipt is never a retention unit and cannot authorize deleting the shared run.
        private static void StoreFlowReceipt(string path, string receipt, string session)
        {
            XElement Parse(byte[] bytes) { using var reader=JsonReaderWriterFactory.CreateJsonReader(bytes,XmlDictionaryReaderQuotas.Max); return XElement.Load(reader); }
            UPilotOutputRetention.RequireSafePath(path);
            var doc=File.Exists(path) ? Parse(File.ReadAllBytes(path)) : Parse(Encoding.UTF8.GetBytes("{\"sessions\":[]}"));
            if ((string)doc.Attribute("type") != "object") throw new InvalidDataException("CAPTURE_SESSION_INDEX_INVALID");
            var rows=doc.Element("flowReceipts"); if(rows==null) { rows=new XElement("flowReceipts",new XAttribute("type","array")); doc.Add(rows); }
            if ((string)rows.Attribute("type") != "array") throw new InvalidDataException("CAPTURE_SESSION_INDEX_INVALID");
            var m=Parse(Encoding.UTF8.GetBytes(receipt)); m.Name="item";
            rows.Elements().Where(e=>(string)e.Element("sessionId")==session).Remove(); rows.AddFirst(m);
            rows.Elements().Skip(MaxIndexedCustomSessions).Remove();
            using var data=new MemoryStream(); using(var w=JsonReaderWriterFactory.CreateJsonWriter(data,Encoding.UTF8,false)) doc.WriteTo(w);
            UPilotPortRegistry.AtomicWrite(path,Encoding.UTF8.GetString(data.ToArray()));
        }
        private static void ReportFlowError(ActiveCapture active, Exception error)
        {
            if (active.Reported) return; active.Reported = true;
            Debug.LogException(new IOException("[UPilot] Flow Console writer failed: " + active.Manifest.sessionId + FlowUnityLogFormat.FailureContext(error), error));
        }
        private static void ReloadFlow(ActiveCapture active)
        {
            FlowUnityLogWriter.Handoff state;
            lock (CaptureLock) { state = active.Writer.Freeze(CloneManifest(active.Manifest)); s_active = null; }
            SessionState.SetString(ProjectSessionKey(FlowHandoffKey), JsonUtility.ToJson(state));
        }
        private static bool RestoreFlow()
        {
            string key = ProjectSessionKey(FlowHandoffKey), json = SessionState.GetString(key, ""); if (json.Length == 0) return false;
            var h = JsonUtility.FromJson<FlowUnityLogWriter.Handoff>(json);
            if (h?.manifest?.artifactLayoutVersion != 4 || h.position == null || h.pending == null || string.IsNullOrEmpty(h.manifest.sessionId)) throw new InvalidDataException("FLOW_CAPTURE_HANDOFF_INVALID");
            var m = h.manifest; if (!string.IsNullOrEmpty(h.error)) m.lastError = h.error;
            var active = new ActiveCapture { Manifest = m, Writer = FlowUnityLogWriter.Restore(h), LastFlushTime = EditorApplication.timeSinceStartup };
            s_active = active; SessionState.EraseString(key);
            if (!m.active) BeginFlowStop(active); else if (h.pending.Length != 0 && string.IsNullOrEmpty(m.lastError)) _ = active.Writer.Flush(m.nextSequence);
            return true;
        }
        internal static FlowReportArtifact Range(ConsoleCaptureManifest m, string root) => new FlowReportArtifact {
            kind = FlowUnityLogFormat.Kind, referenceVersion = 2, path = m.jsonlPath, projectRelativePath = Path.GetRelativePath(root, m.jsonlPath).Replace('\\', '/'),
            offset = m.offset, bytes = m.fileBytes, firstLine = m.firstLine, lastLine = m.lastLine, recordId = m.sessionId, runId = m.ownerId, sha256 = m.sha256 };
        internal static async Task<ConsoleCaptureReadResult> ReadFlow(ConsoleCaptureManifest m, ConsoleCaptureReadPayload q, CancellationToken token, long through, bool all)
        {
            FlowUnityLogWriter writer; lock (CaptureLock) writer = s_active?.Manifest.sessionId == m.sessionId ? s_active.Writer : null;
            if (writer != null && through >= 0)
            {
                await writer.WaitThroughAsync(through,token).ConfigureAwait(false);
            }
            if (writer != null) { writer.Snapshot(m); if (writer.Error != null) throw new IOException("FLOW_CAPTURE_WRITE_FAILED", writer.Error); }
            return await Task.Run(() => ReadFlowDisk(m, q, token, through, all), token).ConfigureAwait(false);
        }
        private static ConsoleCaptureReadResult ReadFlowDisk(ConsoleCaptureManifest m, ConsoleCaptureReadPayload q, CancellationToken token, long through = -1, bool all = false)
        {
            var cursor = DecodeReadCursor(q.continuationToken); if (cursor != null && (cursor.version != 1 || cursor.sessionId != m.sessionId)) throw new InvalidDataException("FLOW_CAPTURE_CURSOR");
            if (cursor != null) { q.logType = cursor.logType; q.includeStackTrace = cursor.includeStackTrace; q.contains = cursor.contains; q.containsAll = cursor.containsAll; q.regex = cursor.regex; q.newestFirst = cursor.newestFirst; }
            string queryHash = ComputeReadQueryHash(q); if (cursor != null && cursor.queryHash != queryHash) throw new InvalidDataException("FLOW_CAPTURE_CURSOR");
            long from = cursor?.rangeFromSequence ?? (q.fromSequence >= 0 ? q.fromSequence : Math.Max(0,q.afterSequence + 1));
            long to = cursor?.snapshotToSequence ?? Math.Min(m.committedNext - 1, through >= 0 ? through - 1 : q.toSequence >= 0 ? q.toSequence : long.MaxValue);
            var result = new ConsoleCaptureReadResult { ok = true, action = "ReadCapture", sessionId = m.sessionId, effectiveFromSequence = from, effectiveToSequence = to,
                diskSnapshotNextSequence = m.committedNext, bufferedRecordCount = (int)Math.Min(int.MaxValue, Math.Max(0, m.nextSequence - m.committedNext)), indexStatus = "range", matchedFields = BuildMatchedQueryFields(q) };
            long seen = 0, expected = from; bool gap = false; var filter = CompileReadRegex(q.regex); int limit = all ? int.MaxValue : Math.Max(1, Math.Min(5000, q.count));
            var reverse = new Queue<ConsoleCaptureRecord>();
            if (m.fileBytes > 0 && from <= to)
            {
                UPilotOutputRetention.RequireSafePath(m.jsonlPath); using var stream = new FileStream(m.jsonlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                token.ThrowIfCancellationRequested();
                // stopAfterSequence is inclusive; a sparse seek can start earlier than the requested
                // sequence. Warn for the bytes actually scheduled, not the enclosing anchor range.
                void WarnQuery(FlowCaptureAnchor start)
                {
                    if ((start?.sequenceAtCursor ?? 0) == 0 && to == m.committedNext - 1)
                        FlowUnityLogFormat.WarnFullRead(stream.Length, m.offset, m.fileBytes, m.sessionId, m.ownerId, "query", "allCommittedRecords");
                    else if (start != null && !m.active && m.flowBookmarks.marks != null)
                    {
                        var marks = m.flowBookmarks.marks;
                        if (!marks.Any(a => a.instanceId == m.ownerId && !a.endExclusive && a.sequence == start.sequenceAtCursor) ||
                            !marks.Any(a => a.instanceId == m.ownerId && a.endExclusive && a.sequence == to + 1)) return;
                        var end = m.flowBookmarks.Exact(to + 1);
                        long offset = start.sequenceAtCursor == 0 ? m.offset : start.fileByteOffset;
                        if (end != null) FlowUnityLogFormat.WarnFullRead(stream.Length, offset, end.fileByteOffset-offset, m.sessionId, m.ownerId, "query", "allCaseRecords", "case");
                    }
                }
                void Visit(FlowConsoleRecord row)
                {
                    if (row.sequence < from || row.sequence > to) return; if (expected != row.sequence) gap = true; expected = row.sequence + 1;
                    result.scannedCount++; if (result.scannedFromSequence < 0) result.scannedFromSequence = row.sequence; result.scannedToSequence = row.sequence;
                    var r = (ConsoleCaptureRecord)row; if (!Matches(r,q,filter)) return; seen++;
                    if (cursor != null && (q.newestFirst ? r.sequence > cursor.nextBoundarySequence : r.sequence < cursor.nextBoundarySequence)) return;
                    if (!q.includeStackTrace) r.stackTrace = "";
                    if (q.newestFirst) { if (reverse.Count == limit) reverse.Dequeue(); reverse.Enqueue(r); } else if (result.logs.Count < limit) result.logs.Add(r);
                }
                var idx = m.flowBookmarks;
                if (string.IsNullOrEmpty(idx?.captureSessionId))
                {
                    // Legacy receipts have no byte bookmarks; never silently rescan their prefix for a partial read.
                    if (from != 0) throw new InvalidDataException("FLOW_CAPTURE_INDEX_UNAVAILABLE");
                    FlowUnityLogFormat.ScanLocated(stream, m.offset, m.fileBytes, m.firstLine, m.sessionId, m.ownerId, Visit, token.ThrowIfCancellationRequested,
                        null, () => new ConsoleCaptureRecord(), to, null, long.MaxValue, null, () => WarnQuery(null));
                }
                else
                {
                    if (idx.captureSessionId != m.sessionId || idx.segmentId != m.sessionId + ":0") throw new InvalidDataException("FLOW_CAPTURE_INDEX_IDENTITY");
                    var start = idx.AtOrBefore(from); var end = idx.AtOrAfter(checked(to + 1));
                    if (start == null || end == null || start.fileByteOffset < m.offset || end.fileByteOffset > checked(m.offset + m.fileBytes)) throw new InvalidDataException("FLOW_CAPTURE_INDEX_INCOMPLETE");
                    FlowUnityLogFormat.CheckHeader(stream, m.offset, m.fileBytes, m.sessionId, m.ownerId);
                    WarnQuery(start);
                    FlowUnityLogFormat.ScanRange(stream, start.In(m.sessionId,idx.segmentId), end.In(m.sessionId,idx.segmentId), Visit, token.ThrowIfCancellationRequested, () => new ConsoleCaptureRecord(), to);
                    result.indexUsed = true; result.indexStatus = "bookmarked";
                }
            }
            if (q.newestFirst) result.logs.AddRange(reverse.Reverse());
            result.scanComplete = !gap && (from > to || expected == to + 1) && (through < 0 || m.committedNext >= through) && m.droppedCount == 0 && string.IsNullOrEmpty(m.lastError);
            if (!result.scanComplete && through >= 0) { result.ok=false; result.error=string.IsNullOrEmpty(m.lastError) ? "FLOW_CAPTURE_INCOMPLETE_RANGE" : m.lastError; }
            result.totalMatchCount = seen; result.matchedCount = (int)Math.Min(int.MaxValue, seen); result.returnedCount = result.logs.Count;
            result.nextSequence = result.logs.Count > 0 ? result.logs.Max(x => x.sequence) : q.afterSequence;
            long consumed = (cursor?.consumedMatchCount ?? 0) + result.returnedCount; result.truncated = consumed < seen;
            if (result.truncated && result.logs.Count > 0) result.continuationToken = EncodeReadCursor(new ConsoleCaptureReadCursor { sessionId=m.sessionId, queryHash=queryHash, rangeFromSequence=from, snapshotToSequence=to, consumedMatchCount=consumed, totalMatchCount=seen, nextBoundarySequence=q.newestFirst ? result.logs.Last().sequence-1 : result.logs.Last().sequence+1, newestFirst=q.newestFirst, logType=q.logType, includeStackTrace=q.includeStackTrace, contains=q.contains, containsAll=q.containsAll, regex=q.regex });
            return result;
        }
    }
}
