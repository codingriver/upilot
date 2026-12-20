using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot
{
    // One Capture at a time owns the shared run file. A batch releases the handle before publishing
    // its cursor, so another reader or the next Capture never has to borrow the writer's stream.
    internal sealed class FlowUnityLogWriter
    {
        [Serializable] internal sealed class Position
        {
            public long offset, bytes, firstLine, lastLine, next;
            public string hash;
            public Position Copy() => (Position)MemberwiseClone();
        }
        [Serializable] internal sealed class Handoff
        {
            public ConsoleCaptureManifest manifest; public Position position;
            public FlowConsoleRecord[] pending; public bool reconcile; public string error;
            // Only the single-use, project-local Editor SessionState handoff may carry this checkpoint.
            // Old/in-flight/failed handoffs deliberately have no checkpoint and keep their strict recovery.
            public string checkpointSession, checkpointOwner, checkpointRequest, checkpointPath, knownWholeHash;
            public long checkpointOffset, writeTicks; public bool scoped, hasHeaders;
            public FlowCaptureHashSlice[] pieces; public FlowCaptureWriterHeaders headers;
        }
        private readonly object _gate = new();
        private readonly Queue<FlowConsoleRecord> _queue = new();
        private FlowConsoleRecord[] _writing = Array.Empty<FlowConsoleRecord>();
        private readonly string _path, _session, _owner;
        private readonly bool _bookmarksEnabled;
        private readonly SortedDictionary<long, FlowCaptureAnchor> _anchors = new();
        private readonly Dictionary<(string, bool), FlowCaptureMark> _marks = new();
        private readonly HashSet<long> _wanted = new();
        private static FlowCaptureAnchor Cursor(long seq, long line, long offset) => new FlowCaptureAnchor { sequenceAtCursor = seq, fileLineAtCursor = line, fileByteOffset = offset };
        private FlowCaptureAnchor Tail => Cursor(_position.next, checked(_position.lastLine + 1), checked(_position.offset + _position.bytes));
        // One small index per Capture. Exact executor fences and sparse seek anchors, never one allocation per logged line in the index.
        internal long Mark(string instanceId, bool endExclusive, long sequence)
        {
            lock (_gate)
            {
                if (!_bookmarksEnabled) return -1;
                var key = (instanceId, endExclusive);
                if (_marks.TryGetValue(key, out var old)) return old.sequence;
                if (endExclusive && !_marks.ContainsKey((instanceId,false))) return sequence; // never executed under this capture
                _marks.Add(key, new FlowCaptureMark { instanceId=instanceId, endExclusive=endExclusive, sequence=sequence });
                _wanted.Add(sequence);
                if (sequence == _position.next && _position.bytes != 0) _anchors[sequence] = Tail;
                return sequence;
            }
        }
        internal long Marked(string instanceId, bool endExclusive)
        {
            lock (_gate) return _marks.TryGetValue((instanceId, endExclusive), out var mark) ? mark.sequence : -1;
        }
        internal void CloseOpenMarks(long sequence)
        {
            lock (_gate)
                foreach (var mark in _marks.Values.Where(m => !m.endExclusive && !_marks.ContainsKey((m.instanceId,true))).ToArray())
                    Mark(mark.instanceId, true, sequence);
        }
        internal FlowCaptureIndex SnapshotIndex()
        {
            lock (_gate)
            {
                if (!_bookmarksEnabled) return null;
                var anchors = _anchors.Values.ToList();
                // In a live empty capture the first frame will follow a not-yet-written session header.
                // Publishing the current file tail as its frame offset would move an already published bookmark.
                if ((_position.bytes > 0 || !string.IsNullOrEmpty(_position.hash)) &&
                    (anchors.Count == 0 || anchors[anchors.Count - 1].sequenceAtCursor != _position.next)) anchors.Add(Tail);
                return new FlowCaptureIndex { captureSessionId=_session, segmentId=_session + ":0", anchors=anchors.ToArray(), marks=_marks.Values.ToArray() };
            }
        }
        internal void Snapshot(ConsoleCaptureManifest m)
        {
            lock (_gate) { UPilotConsoleCaptureService.ApplyPosition(m, _position); m.flowBookmarks = SnapshotIndex(); SnapshotReads(m); }
        }
        // A terminal proof is created only after this writer stops, never from a persisted manifest.
        internal sealed class SealReceipt
        {
            internal readonly string Session, ManifestJson;
            internal readonly long LastWriteUtcTicks;
            internal readonly FlowCaptureWriterHeaders Headers;
            internal readonly FlowCaptureHashSlice[] PolicySlices;
            internal readonly bool AfterHandoff;
            internal SealReceipt(string session, string json, long ticks, FlowCaptureWriterHeaders headers, FlowCaptureHashSlice[] slices, bool afterHandoff)
            { Session = session; ManifestJson = json; LastWriteUtcTicks = ticks; Headers = headers; PolicySlices = slices; AfterHandoff = afterHandoff; }
        }
        internal sealed class HeaderBuilder
        {
            private readonly List<byte> _codes = new();
            private readonly List<byte> _lines;
            internal HeaderBuilder(bool scoped = false) { if (scoped) _lines = new List<byte>(); }
            private readonly Dictionary<(string level, string source), byte> _kinds = new();
            internal bool Add(FlowConsoleRecord row)
            {
                if (row.sequence != _codes.Count || _codes.Count == FlowCaptureWriterHeaders.MaxRecords) return false;
                var key = (level: row.logType, source: row.diagnosticSource ?? "");
                if (!_kinds.TryGetValue(key, out byte id))
                {
                    if (string.IsNullOrEmpty(key.level) || key.level.Length > FlowCaptureWriterHeaders.MaxLabelChars ||
                        key.source.Length > FlowCaptureWriterHeaders.MaxLabelChars || _kinds.Count == FlowCaptureWriterHeaders.MaxKinds) return false;
                    id = (byte)_kinds.Count; _kinds.Add(key, id);
                }
                if (_lines != null)
                {
                    long n = row.lastLine - row.firstLine + 1;
                    if (n <= 0 || n > int.MaxValue) return false;
                    while (n >= 128) { _lines.Add((byte)((n & 127) | 128)); n >>= 7; } _lines.Add((byte)n);
                }
                _codes.Add(id); return true;
            }
            internal static HeaderBuilder Restore(FlowCaptureWriterHeaders headers, long count, bool scoped, long startLine, long endLine)
            {
                var builder = new HeaderBuilder(scoped); byte[] codes = headers.Decode(count);
                if (scoped) { headers.Lines(codes.Length, startLine, endLine); builder._lines.AddRange(Convert.FromBase64String(headers.lineCounts)); }
                for (int i = 0; i < headers.levels.Length; i++)
                {
                    string level = headers.levels[i], source = headers.sources[i];
                    if (string.IsNullOrEmpty(level) || level.Length > FlowCaptureWriterHeaders.MaxLabelChars || source == null || source.Length > FlowCaptureWriterHeaders.MaxLabelChars)
                        throw new InvalidDataException("FLOW_CAPTURE_HANDOFF_HEADERS");
                    builder._kinds.Add((level, source), (byte)i);
                }
                if (Array.Exists(codes, b => b >= builder._kinds.Count)) throw new InvalidDataException("FLOW_CAPTURE_HANDOFF_HEADERS");
                builder._codes.AddRange(codes); return builder;
            }
            internal FlowCaptureWriterHeaders Finish(long count)
            {
                if (_codes.Count != count) return null;
                var levels = new string[_kinds.Count]; var sources = new string[levels.Length];
                foreach (var key in _kinds) { levels[key.Value] = key.Key.level; sources[key.Value] = key.Key.source; }
                return new FlowCaptureWriterHeaders { levels = levels, sources = sources, codes = Convert.ToBase64String(_codes.ToArray()), lineCounts = _lines == null ? null : Convert.ToBase64String(_lines.ToArray()) };
            }
        }
        private HeaderBuilder _headers;
        private long _sealedWriteUtcTicks;
        internal SealReceipt TakeSealReceipt(ConsoleCaptureManifest m, string json)
        {
            lock (_gate)
            {
                if (_headers == null || !_seal || _scheduled || _frozen || _error != null || _queue.Count != 0 || _writing.Length != 0 ||
                    m.active || m.ManuallyPreempted || !string.IsNullOrEmpty(m.lastError) || m.finishedAtUtcMs <= 0 || m.droppedCount != 0 ||
                    m.nextSequence != _position.next || m.totalCount != _position.next || string.IsNullOrEmpty(_position.hash) || _position.hash != m.sha256) return null;
                var headers = _headers.Finish(_position.next); _headers = null;
                return headers == null ? null : new SealReceipt(_session, json, _sealedWriteUtcTicks, headers, _scoped ? _pieces.ToArray() : null, _afterHandoff);
            }
        }
        private readonly Action _beforeFlush;
        private IncrementalHash _digest, _pieceDigest;
        private readonly List<FlowCaptureHashSlice> _pieces = new();
        private const int MaxPieces = 4096;
        private bool _scoped, _afterHandoff, _deferWhole, _canHandoff;
        private string _knownWholeHash;
        private long _recoveryReadBytes, _sealHashReadBytes;
        private void SnapshotReads(ConsoleCaptureManifest m)
        {
            m.captureRecoveryReadBytes = Interlocked.Read(ref _recoveryReadBytes);
            m.captureSealHashReadBytes = Interlocked.Read(ref _sealHashReadBytes);
        }
        private readonly Dictionary<long,TaskCompletionSource<(long,long)>> _locations = new();
        internal sealed class Waiter { internal long target; internal TaskCompletionSource<bool> done = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        private readonly List<Waiter> _waiters = new();
        private Position _position;
        private bool _scheduled, _frozen, _reconcile, _seal;
        private Task _worker = Task.CompletedTask;
        private Exception _error;
        internal FlowUnityLogWriter(ConsoleCaptureManifest m, Position start, FlowConsoleRecord[] pending = null, bool reconcile = false, Action beforeFlush = null, string restoredError = null, bool collectWriterHeaders = false, bool scopedPolicy = false)
        {
            _path = m.jsonlPath; _session = m.sessionId; _owner = m.ownerId; _position = start.Copy(); _reconcile = reconcile; _beforeFlush = beforeFlush;
            _scoped = scopedPolicy; _canHandoff = pending == null;
            _recoveryReadBytes = m.captureRecoveryReadBytes; _sealHashReadBytes = m.captureSealHashReadBytes;
            _bookmarksEnabled = pending == null || !string.IsNullOrEmpty(m.flowBookmarks?.captureSessionId); // do not invent older handoff marks
            if (collectWriterHeaders && pending == null && !reconcile && start.bytes == 0 && start.next == 0) _headers = new HeaderBuilder(scopedPolicy);
            if (!string.IsNullOrEmpty(restoredError)) _error = new IOException("FLOW_CAPTURE_PREVIOUS_WRITE_FAILED: " + restoredError);
            if (!string.IsNullOrEmpty(m.flowBookmarks?.captureSessionId))
            {
                if (m.flowBookmarks.captureSessionId != _session || m.flowBookmarks.segmentId != _session + ":0") throw new InvalidDataException("FLOW_CAPTURE_HANDOFF_IDENTITY");
                foreach (var a in m.flowBookmarks.anchors) if (start.bytes != 0) _anchors[a.sequenceAtCursor] = a;
                foreach (var mark in m.flowBookmarks.marks) { _marks.Add((mark.instanceId,mark.endExclusive), mark); _wanted.Add(mark.sequence); }
            }
            if (pending != null) foreach (var row in pending) _queue.Enqueue(row);
        }
        internal Position Committed { get { lock (_gate) return _position.Copy(); } }
        internal Exception Error { get { lock (_gate) return _error; } }
        internal int Pending { get { lock (_gate) return _queue.Count + _writing.Length; } }
        internal bool Offer(FlowConsoleRecord row, int limit) => Offer(row,limit,false,out _);
        internal bool Offer(FlowConsoleRecord row, int limit, bool locate, out Task<(long,long)> location)
        {
            lock (_gate) {
                location=null; if (_seal || _frozen || _error != null || _queue.Count + _writing.Length >= limit) return false;
                if (locate) { var t=new TaskCompletionSource<(long,long)>(TaskCreationOptions.RunContinuationsAsynchronously); _locations.Add(row.sequence,t); location=t.Task; }
                _queue.Enqueue(row); return true;
            }
        }
        private void AbandonObservers(Exception ex)
        {
            foreach (var t in _locations.Values) t.TrySetResult((0,0)); _locations.Clear();
            foreach (var w in _waiters) w.done.TrySetException(ex); _waiters.Clear();
        }
        internal Handoff Freeze(ConsoleCaptureManifest m)
        {
            lock (_gate)
            {
                m.flowBookmarks = SnapshotIndex(); SnapshotReads(m); _frozen = true;
                AbandonObservers(new InvalidOperationException("FLOW_CAPTURE_DOMAIN_CHANGED"));
                var h = new Handoff { manifest = m, position = _position.Copy(), pending = _writing.Concat(_queue).ToArray(), reconcile = _writing.Length != 0 || _reconcile, error = _error?.GetType().Name };
                if (!_canHandoff || _seal || h.reconcile || _error != null || _pieces.Count >= MaxPieces || m.droppedCount != 0 ||
                    m.nextSequence != _position.next + h.pending.Length || m.totalCount != m.nextSequence) return h;
                // No writer is inside Append or Seal. Finishing its SHA state does not read the file.
                h.knownWholeHash = Finish(ref _digest) ?? _knownWholeHash;
                ClosePiece(Tail, h.knownWholeHash);
                h.checkpointSession = _session; h.checkpointOwner = _owner; h.checkpointRequest = m.requestKey;
                h.checkpointPath = _path; h.checkpointOffset = _position.offset; h.writeTicks = _sealedWriteUtcTicks;
                h.pieces = _pieces.ToArray(); h.scoped = _scoped; h.headers = _headers?.Finish(_position.next); h.hasHeaders = h.headers != null;
                return h;
            }
        }
        internal static FlowUnityLogWriter Restore(Handoff h)
        {
            var m = h.manifest; var p = h.position;
            var writer = new FlowUnityLogWriter(m, p, h.pending, h.reconcile, restoredError: h.error);
            if (string.IsNullOrEmpty(h.checkpointSession)) return writer; // historical or ambiguous handoff
            if (h.reconcile || !string.IsNullOrEmpty(h.error) || h.checkpointSession != m.sessionId || h.checkpointOwner != m.ownerId ||
                h.checkpointRequest != m.requestKey || h.checkpointPath != m.jsonlPath || h.checkpointOffset != p.offset ||
                h.pieces == null || h.pieces.Length > MaxPieces || m.flowBookmarks?.captureSessionId != m.sessionId)
                throw new InvalidDataException("FLOW_CAPTURE_HANDOFF_IDENTITY");
            if (m.droppedCount != 0 || m.totalCount != m.nextSequence || m.nextSequence != p.next + h.pending.Length ||
                h.pending.Where((row, i) => row == null || row.sequence != p.next + i).Any()) throw new InvalidDataException("FLOW_CAPTURE_HANDOFF_SEQUENCE");
            long seq = 0, at = p.offset, line = 0;
            foreach (var piece in h.pieces)
            {
                var end = piece?.endExclusive;
                if (end == null || end.sequenceAtCursor <= seq || end.fileByteOffset <= at || end.fileLineAtCursor <= line || piece.sha256?.Length != 64)
                    throw new InvalidDataException("FLOW_CAPTURE_HANDOFF_PIECES");
                seq = end.sequenceAtCursor; at = end.fileByteOffset; line = end.fileLineAtCursor;
            }
            if (seq != p.next || at != checked(p.offset + p.bytes) || seq != 0 && line != checked(p.lastLine + 1) ||
                !string.IsNullOrEmpty(h.knownWholeHash) && (h.knownWholeHash.Length != 64 || h.pieces.Length == 1 && h.knownWholeHash != h.pieces[0].sha256))
                throw new InvalidDataException("FLOW_CAPTURE_HANDOFF_BOUNDARY");
            writer._canHandoff = writer._afterHandoff = true; writer._deferWhole = p.bytes != 0;
            writer._scoped = h.scoped; writer._knownWholeHash = string.IsNullOrEmpty(h.knownWholeHash) ? null : h.knownWholeHash;
            writer._sealedWriteUtcTicks = h.writeTicks; writer._pieces.AddRange(h.pieces);
            if (h.hasHeaders) writer._headers = HeaderBuilder.Restore(h.headers ?? throw new InvalidDataException("FLOW_CAPTURE_HANDOFF_HEADERS"), p.next, h.scoped, p.next == 0 ? p.lastLine + 1 : p.firstLine + 1, p.lastLine + 1);
            return writer;
        }
        private long _target;
        internal Task Flush(long target, bool seal = false)
        {
            lock (_gate)
            {
                if (_error != null) return Task.FromException(_error);
                if (_frozen) return Task.FromException(new InvalidOperationException("FLOW_CAPTURE_DOMAIN_CHANGED"));
                _target = Math.Max(_target, target); _seal |= seal;
                if (!seal && _position.next >= target || _seal && !string.IsNullOrEmpty(_position.hash)) return Task.CompletedTask;
                if (!_scheduled) { _scheduled = true; _worker = Task.Run(Drain);
                    _ = _worker.ContinueWith(t => { _ = t.Exception; },TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously); }
                if (seal) return _worker;
                var w=_waiters.FirstOrDefault(x => x.target==target); if (w==null) { w=new Waiter {target=target}; _waiters.Add(w); } return w.done.Task;
            }
        }
        internal async Task WaitThroughAsync(long target, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); var wait=Flush(target);
            if (!wait.IsCompleted && token.CanBeCanceled)
            {
                var canceled=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() => canceled.TrySetResult(true))) { await Task.WhenAny(wait,canceled.Task).ConfigureAwait(false); token.ThrowIfCancellationRequested(); }
            }
            await wait.ConfigureAwait(false);
        }
        private void Drain()
        {
            try
            {
                while (true)
                {
                    Position start; bool restore; FlowConsoleRecord[] rows;
                    lock (_gate)
                    {
                        if (_frozen) { _scheduled = false; return; }
                        if (_queue.Count != 0 && (_position.next < _target || _seal))
                        {
                            // Bound each write and never chase events accepted after the requested boundary.
                            var batch = new List<FlowConsoleRecord>(Math.Min(256,_queue.Count));
                            while (batch.Count < 256 && _queue.Count != 0 && (_seal || _queue.Peek().sequence < _target)) batch.Add(_queue.Dequeue());
                            if (batch.Count == 0) { _scheduled=false; foreach (var w in _waiters) w.done.TrySetResult(false); _waiters.Clear(); return; }
                            rows = batch.ToArray(); _writing = rows;
                        }
                        else if (_seal && string.IsNullOrEmpty(_position.hash)) rows = Array.Empty<FlowConsoleRecord>();
                        else { _scheduled = false; foreach (var w in _waiters) w.done.TrySetResult(false); _waiters.Clear(); return; }
                        start = _position.Copy(); restore = _reconcile;
                    }
                    var bounds = new (long sequence, long line, long offset)[rows.Length];
                    if (rows.Length == 0) start.hash = Seal(start);
                    else Append(start, rows, restore, bounds);
                    lock (_gate) { if (!_frozen) { _position = start; _writing = Array.Empty<FlowConsoleRecord>(); _reconcile = false;
                        foreach (var a in bounds) if (a.sequence % 128 == 0 || _wanted.Contains(a.sequence))
                            _anchors[a.sequence] = Cursor(a.sequence, a.line, a.offset);
                        foreach (var row in rows)
                        {
                            if (_headers != null && !_headers.Add(row)) _headers = null; // overflow or discontinuity: strict fallback
                            if (_locations.TryGetValue(row.sequence,out var t)) { _locations.Remove(row.sequence); t.TrySetResult((row.firstLine,row.lastLine)); }
                        }
                        for (int i=_waiters.Count-1; i>=0; i--) if (_waiters[i].target<=start.next) { _waiters[i].done.TrySetResult(true); _waiters.RemoveAt(i); } } }
                }
            }
            catch (Exception ex) { lock (_gate) { _error = ex; _scheduled = false; AbandonObservers(ex); _digest?.Dispose(); _pieceDigest?.Dispose(); } throw; }
        }
        private void Append(Position pos, FlowConsoleRecord[] rows, bool reconcile, (long sequence, long line, long offset)[] bounds)
        {
            using var batch = new MemoryStream();
            long line = pos.lastLine;
            if (pos.bytes == 0) { FlowUnityLogFormat.Start(batch, _session, _owner); pos.firstLine = ++line; }
            for (int i=0; i<rows.Length; i++) { var row=rows[i]; bounds[i]=(row.sequence,checked(line+1),checked(pos.offset+pos.bytes+batch.Position)); row.firstLine=line+1; line=checked(line+FlowUnityLogFormat.Write(batch,row)); row.lastLine=line; }
            UPilotOutputRetention.RequireSafePath(_path);
            var data = batch.GetBuffer(); int length = checked((int)batch.Length); long expected = checked(pos.offset + pos.bytes);
            using (var stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
            {
                long existing = stream.Length - expected;
                if (existing < 0 || existing > batch.Length || existing != 0 && !reconcile) throw new IOException("FLOW_UNITY_LOG_TAIL_CHANGED");
                if (!_deferWhole) EnsureDigest(stream,pos);
                stream.Position = expected;
                var buf = new byte[8192]; int prefix = 0;
                if (existing > 0 && pos.bytes == 0 && (expected == 0 || existing == length))
                    FlowUnityLogFormat.WarnFullRead(stream.Length, expected, existing, _session, _owner, "reconcile", "pendingWrite");
                while (prefix < existing)
                { int n = stream.Read(buf, 0, (int)Math.Min(buf.Length, existing - prefix)); if (n == 0) throw new EndOfStreamException(); for (int i = 0; i < n; i++) if (buf[i] != data[prefix + i]) throw new InvalidDataException("FLOW_UNITY_LOG_RELOAD_CONFLICT"); prefix += n; }
                if (_beforeFlush != null && prefix < length) { int first=(length-prefix)/2; stream.Write(data,prefix,first); prefix+=first; _beforeFlush(); }
                stream.Write(data,prefix,length-prefix); stream.Flush();
            } // Windows publishes last-write time after closing the write handle.
            if (_headers != null) _sealedWriteUtcTicks = File.GetLastWriteTimeUtc(_path).Ticks;
            _knownWholeHash = null; _digest?.AppendData(data, 0, length);
            if (_deferWhole || _scoped)
            {
                int start = 0;
                if (_scoped)
                {
                    // Marks can advance while a batch writes, never into a *future* row before it was offered.
                    // Hash only at real occurrence fences, not once per record or per poll.
                    (long sequence, long line, long offset)[] cuts;
                    lock (_gate) cuts = bounds.Where(a => a.sequence > 0 && _wanted.Contains(a.sequence)).ToArray();
                    foreach (var cut in cuts)
                    {
                        if (_pieces.Count >= MaxPieces - 1) { _scoped = _canHandoff = false; _headers = null; break; } // bounded strict fallback
                        int stop = checked((int)(cut.offset - expected)); AppendPiece(data, start, stop - start);
                        ClosePiece(Cursor(cut.sequence, cut.line, cut.offset), null); start = stop;
                    }
                }
                AppendPiece(data, start, length - start);
            }
            pos.bytes = checked(pos.bytes + batch.Length); pos.lastLine = line; pos.next = checked(rows[rows.Length - 1].sequence + 1);
        }
        private void EnsureDigest(Stream s, Position p)
        {
            if (_digest != null) return; _digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256); s.Position=p.offset;
            var b=new byte[65536]; long remaining=p.bytes;
            // An uncommitted tail is not part of the frozen prefix; do not call a partial recovery a full read.
            if (remaining > 0 && s.Length == p.offset + remaining)
                FlowUnityLogFormat.WarnFullRead(s.Length, p.offset, remaining, _session, _owner, "recoverPrefix", "restoreDigest");
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try { while (remaining>0) { int n=s.Read(b,0,(int)Math.Min(b.Length,remaining)); if(n==0) throw new EndOfStreamException(); Interlocked.Add(ref _recoveryReadBytes,n); _digest.AppendData(b,0,n); remaining-=n; } }
            catch (Exception e) { FlowUnityLogFormat.ReadFailed(e,"recoverPrefix",_session,p.offset,p.bytes,s.Position-p.offset,started); throw; }
        }
        private string Seal(Position p)
        {
            if (p.bytes == 0) return FlowUnityLogFormat.EmptyHash;
            using var s = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read); s.Position = p.offset;
            if (s.Length != checked(p.offset + p.bytes)) throw new IOException("FLOW_UNITY_LOG_TAIL_CHANGED");
            if (!_deferWhole) EnsureDigest(s,p);
            string whole = Finish(ref _digest) ?? _knownWholeHash;
            ClosePiece(Cursor(p.next, checked(p.lastLine + 1), checked(p.offset + p.bytes)), whole);
            if (whole != null) return whole;
            if (_pieces.Count == 1) return _pieces[0].sha256; // clean reload, no appended bytes
            // The v2 artifact requires SHA256(original bytes). Combine no digests: read this range
            // ONCE on the worker, checking each independent writer digest against those same bytes.
            using var total = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var part = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                FlowUnityLogFormat.WarnFullRead(s.Length, p.offset, p.bytes, _session, _owner, "sealHash", "handoffAppend");
                foreach (var piece in _pieces)
                {
                    long left = piece.endExclusive.fileByteOffset - s.Position;
                    while (left > 0) { int n = s.Read(buffer, 0, (int)Math.Min(left, buffer.Length)); if (n == 0) throw new EndOfStreamException();
                        Interlocked.Add(ref _sealHashReadBytes, n); total.AppendData(buffer, 0, n); part.AppendData(buffer, 0, n); left -= n; }
                    if (FlowUnityLogFormat.Hex(part.GetHashAndReset()) != piece.sha256) throw new InvalidDataException("FLOW_CAPTURE_HANDOFF_HASH");
                }
                return FlowUnityLogFormat.Hex(total.GetHashAndReset());
            }
            catch (Exception e) { FlowUnityLogFormat.ReadFailed(e,"sealHash",_session,p.offset,p.bytes,s.Position-p.offset,started); throw; }
        }
        private void AppendPiece(byte[] data, int start, int length)
        {
            if (length > 0) (_pieceDigest ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256)).AppendData(data,start,length);
        }
        private static string Finish(ref IncrementalHash hash)
        {
            if (hash == null) return null;
            try { return FlowUnityLogFormat.Hex(hash.GetHashAndReset()); } finally { hash.Dispose(); hash = null; }
        }
        private void ClosePiece(FlowCaptureAnchor end, string whole)
        {
            if (end.sequenceAtCursor == (_pieces.Count == 0 ? 0 : _pieces[_pieces.Count-1].endExclusive.sequenceAtCursor)) return;
            string hash = Finish(ref _pieceDigest) ?? (_pieces.Count == 0 ? whole : null);
            _pieces.Add(new FlowCaptureHashSlice { endExclusive = end, sha256 = hash ?? throw new InvalidDataException("FLOW_CAPTURE_HANDOFF_DIGEST_MISSING") });
        }
    }
}
