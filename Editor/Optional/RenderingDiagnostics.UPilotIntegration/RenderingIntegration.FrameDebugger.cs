// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Rendering
{
    [Serializable] public sealed class FrameStart
    {
        public int schemaVersion = 1, timeoutSeconds = 120;
        public string requestId, expectedServerLifecycleId, serverLifecycleId;
    }
    [Serializable] public sealed class FrameQuery
    {
        public int schemaVersion = 1, offset, limit = 100, eventIndex = -1;
        public string requestId, expectedSnapshotId, queryKey, eventType, eventPath, serverLifecycleId;
    }
    [Serializable] public sealed class FrameSession
    {
        public string requestId, snapshotId, status, reason, cleanup, instanceId, domainGeneration, fullTypeName;
        public bool terminal, wasPlaying, wasPaused, openedWindow;
        public int totalEvents, selectedEventIndex = -1, requestedEventIndex = -1;
        public RenderingOwnershipReceipt ownership;
    }
    [Serializable] public sealed class FrameEventRow
    {
        public int eventIndex;
        public string eventType, eventPath;
    }
    [Serializable] public sealed class FramePage
    {
        public string snapshotId, queryKey;
        public int totalEvents, matchedEvents, offset, limit, nextOffset = -1;
        public List<FrameEventRow> events = new();
    }
    [Serializable] public sealed class FrameEventDetails
    {
        public int eventIndex, vertexCount = -1, indexCount = -1, drawCallCount = -1;
        public bool detailsAvailable;
        public string shaderName, reason;
    }

    public sealed partial class RenderingIntegration
    {
        FrameDebuggerAdapter _adapter;
        string _bindingError;
        FrameSession _frame;
        EditorWindow _window;
        bool _enabledHere, _pausedHere;
        int _eventHash, _cursor;
        Array _source;
        FrameEventRow[] _events;
        bool FrameBusy => _frame != null && !_frame.terminal;

        FrameDebuggerSupport ProbeFrame()
        {
            var info = new FrameDebuggerSupport { version = Application.unityVersion, enabled = FrameDebugger.enabled };
            try
            {
                if (_bindingError == null) _adapter ??= new FrameDebuggerAdapter();
                info.supported = _adapter != null;
                info.locallySupported = _adapter?.Local == true;
                info.reason = _bindingError ?? (!info.locallySupported ? "LOCAL_FRAME_DEBUGGER_UNSUPPORTED" : "");
            }
            catch (Exception error)
            {
                _bindingError = info.reason = error.GetType().Name + ": " + error.Message;
                _adapter = null;
                info.supported = false;
            }
            return info;
        }

        void RegisterFrameCommands()
        {
            Register("frameDebugger.start", false, json => RenderingDiagnosticService.Clone(StartFrame(Read<FrameStart>(json))));
            Register("frameDebugger.status", true, json => RenderingDiagnosticService.Clone(FrameStatus(Read<RenderingIdRequest>(json).requestId)));
            Register("frameDebugger.events", true, json => Events(Read<FrameQuery>(json)));
            Register("frameDebugger.select", false, json => RenderingDiagnosticService.Clone(Select(Read<FrameQuery>(json))));
            Register("frameDebugger.details", true, json => Details(Read<FrameQuery>(json)));
            Register("frameDebugger.stop", false, json => {
                var request = Read<FrameQuery>(json);
                var session = FrameStatus(request.requestId);
                if (request.schemaVersion != 1) throw new ArgumentException("Unsupported schemaVersion.");
                if (!session.terminal) {
                    RequireLifetime(session.ownership.serverLifecycleId, request.serverLifecycleId);
                    EndFrame("stopped");
                }
                return RenderingDiagnosticService.Clone(session);
            });
        }

        FrameSession FrameStatus(string id)
        {
            if (_frame?.requestId == RenderingDiagnosticService.RequireId(id)) return _frame;
            if (_receipts.TryGetValue(id, out var receipt) && receipt.kind == "frame" && receipt.frame != null)
                return receipt.frame;
            throw new ArgumentException("FRAME_SESSION_NOT_FOUND");
        }

        FrameSession StartFrame(FrameStart request)
        {
            RequireLifetime(request.expectedServerLifecycleId, request.serverLifecycleId);
            if (request.schemaVersion != 1 || request.timeoutSeconds < 5 || request.timeoutSeconds > 600)
                throw new ArgumentException("Invalid Frame Debugger schema or timeout.");
            if (_receipts.ContainsKey(RenderingDiagnosticService.RequireId(request.requestId)))
            {
                Accept(request.requestId, "frame", request);
                return FrameStatus(request.requestId);
            }
            RenderingDiagnosticService.RequireAvailable();
            var support = ProbeFrame();
            if (!support.locallySupported) throw new NotSupportedException(support.reason);
            if (support.enabled) throw new InvalidOperationException("FRAME_DEBUGGER_ALREADY_ENABLED");
            var windows = _adapter.Windows();
            if (windows.Length > 1 || windows.Length == 1 && !_adapter.IsEditor(windows[0]))
                throw new InvalidOperationException("FRAME_DEBUGGER_REQUIRES_SINGLE_LOCAL_WINDOW");

            Accept(request.requestId, "frame", request);
            var receipt = _receipts[request.requestId];
            _frame = new FrameSession {
                requestId = request.requestId, status = "capturing", cleanup = "pending",
                ownership = receipt.ownership, wasPlaying = EditorApplication.isPlaying,
                wasPaused = EditorApplication.isPaused, openedWindow = windows.Length == 0 };
            _enabledHere = _pausedHere = false;
            _cursor = 0;
            try
            {
                _window = windows.Length == 1 ? windows[0] : _adapter.Open();
                _frame.instanceId = UPilotEntityIds.ToWireId(_window).ToString(CultureInfo.InvariantCulture);
                _frame.domainGeneration = UPilotWindowDiagnostics.DomainReloadEpoch.ToString(CultureInfo.InvariantCulture);
                _frame.fullTypeName = _window.GetType().FullName;
                if (!_adapter.IsEditor(_window) || FrameDebugger.enabled)
                    throw new InvalidOperationException("FRAME_DEBUGGER_TARGET_CHANGED");
                try { _adapter.Toggle(_window); }
                finally
                {
                    _enabledHere = FrameDebugger.enabled;
                    _pausedHere = _frame.wasPlaying && !_frame.wasPaused && EditorApplication.isPaused;
                }
                if (!_enabledHere) throw new InvalidOperationException("FRAME_DEBUGGER_ENABLE_FAILED");
                _window.Repaint();
                EditorApplication.update += AdvanceFrame;
                return _frame;
            }
            catch
            {
                EndFrame("start_failed");
                throw;
            }
        }

        bool Expired => _receipts[_frame.requestId].clock.Elapsed.TotalSeconds >= _frame.ownership.timeoutSeconds;

        bool TargetIntact() => _window != null && _adapter.IsEditor(_window) && FrameDebugger.enabled
            && _frame.wasPlaying == EditorApplication.isPlaying && (!_frame.wasPlaying || EditorApplication.isPaused);

        void AdvanceFrame()
        {
            if (!FrameBusy) return;
            try
            {
                if (Expired) { EndFrame("timeout"); return; }
                if (_frame.ownership.serverLifecycleId != _bridge?.AuthenticatedServerLifecycleId)
                { EndFrame("server_lifetime_changed"); return; }
                if (!TargetIntact()) { EndFrame("target_changed"); return; }
                if (_frame.status == "capturing")
                {
                    if (_adapter.Count <= 0) return;
                    if (_source == null)
                    {
                        _eventHash = _adapter.Hash;
                        _source = _adapter.Events();
                        if (_source == null || _source.Length == 0) { _source = null; return; }
                        if (_source.Length > 100000) throw new InvalidOperationException("FRAME_EVENT_LIMIT_EXCEEDED");
                        _events = new FrameEventRow[_source.Length];
                    }
                    var slice = System.Diagnostics.Stopwatch.StartNew();
                    do { _events[_cursor] = _adapter.Row(_source, _cursor); _cursor++; }
                    while (_cursor < _source.Length && slice.ElapsedMilliseconds < 4);
                    if (_adapter.Hash != _eventHash) { EndFrame("frame_changed"); return; }
                    if (_cursor != _source.Length) return;
                    _source = null;
                    _frame.snapshotId = Guid.NewGuid().ToString("N");
                    _frame.totalEvents = _events.Length;
                    _frame.status = "ready";
                    _frame.selectedEventIndex = _adapter.Selected;
                }
                else if (_adapter.Hash != _eventHash) EndFrame("frame_changed");
                else if (_frame.status == "selecting" && _adapter.Selected == _frame.requestedEventIndex)
                {
                    _frame.selectedEventIndex = _adapter.Selected;
                    _frame.status = "ready";
                }
                else if (_frame.status == "ready") _frame.selectedEventIndex = _adapter.Selected;
            }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); EndFrame("capture_failed: " + error.Message); }
        }

        void RequireFrame(FrameQuery query, bool requireSnapshot)
        {
            var session = FrameStatus(query.requestId);
            if (query.schemaVersion != 1 || session.terminal || session != _frame || session.status != "ready"
                || Expired || !TargetIntact() || _adapter.Hash != _eventHash)
                throw new InvalidOperationException("FRAME_NOT_READY_OR_STALE");
            if ((requireSnapshot || !string.IsNullOrEmpty(query.expectedSnapshotId))
                && query.expectedSnapshotId != session.snapshotId)
                throw new InvalidOperationException("FRAME_SNAPSHOT_MISMATCH");
        }

        FramePage Events(FrameQuery query)
        {
            RequireFrame(query, query.offset != 0);
            return Page(_events, _frame.snapshotId, query);
        }

        public static FramePage Page(FrameEventRow[] rows, string snapshotId, FrameQuery query)
        {
            if (query.offset < 0 || query.limit < 1 || query.limit > 500)
                throw new ArgumentException("Invalid event page.");
            var key = RenderingDiagnosticService.Fingerprint(new FrameQuery {
                expectedSnapshotId = snapshotId, eventType = query.eventType ?? "", eventPath = query.eventPath ?? "" });
            if (query.offset > 0 && (query.queryKey != key || query.expectedSnapshotId != snapshotId))
                throw new ArgumentException("FRAME_QUERY_MISMATCH");
            var result = new FramePage { snapshotId = snapshotId, queryKey = key, totalEvents = rows.Length,
                offset = query.offset, limit = query.limit };
            int bytes = 0;
            foreach (var row in rows)
            {
                if (!string.IsNullOrEmpty(query.eventType) && !string.Equals(row.eventType, query.eventType, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(query.eventPath) && row.eventPath.IndexOf(query.eventPath, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (result.matchedEvents++ < query.offset || result.events.Count == query.limit || result.nextOffset >= 0) continue;
                bytes += System.Text.Encoding.UTF8.GetByteCount(JsonUtility.ToJson(row)) + 1;
                if (bytes > 250 * 1024)
                {
                    if (result.events.Count == 0) throw new InvalidOperationException("FRAME_EVENT_TOO_LARGE");
                    result.nextOffset = query.offset + result.events.Count;
                    continue;
                }
                result.events.Add(row);
            }
            if (result.matchedEvents > query.offset + result.events.Count) result.nextOffset = query.offset + result.events.Count;
            return result;
        }

        FrameSession Select(FrameQuery query)
        {
            RequireFrame(query, true);
            RequireLifetime(_frame.ownership.serverLifecycleId, query.serverLifecycleId);
            if (query.eventIndex < 0 || query.eventIndex >= _events.Length)
                throw new ArgumentOutOfRangeException(nameof(query.eventIndex));
            _frame.status = "selecting";
            _frame.requestedEventIndex = query.eventIndex;
            try { _adapter.Select(_window, query.eventIndex); _window.Repaint(); }
            catch { EndFrame("selection_failed"); throw; }
            return _frame;
        }

        FrameEventDetails Details(FrameQuery query)
        {
            RequireFrame(query, true);
            if (query.eventIndex < 0 || query.eventIndex >= _events.Length || _adapter.Selected != query.eventIndex)
                throw new InvalidOperationException("FRAME_SELECTION_MISMATCH");
            return _adapter.Details(query.eventIndex);
        }

        void EndFrame(string reason)
        {
            if (!FrameBusy) return;
            EditorApplication.update -= AdvanceFrame;
            bool verified = false;
            try
            {
                bool sameTarget = _window != null && _adapter.IsEditor(_window)
                    && _frame.wasPlaying == EditorApplication.isPlaying;
                if (sameTarget && _enabledHere && FrameDebugger.enabled) _adapter.Toggle(_window);
                if (sameTarget && !FrameDebugger.enabled && (reason != "target_changed" || !_enabledHere))
                {
                    if (_frame.openedWindow) _window.Close();
                    if (_pausedHere && EditorApplication.isPaused) EditorApplication.isPaused = false;
                    verified = (!_frame.openedWindow || _window == null)
                        && EditorApplication.isPaused == _frame.wasPaused;
                }
            }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); reason += ": " + error.Message; }
            finally
            {
                _frame.terminal = true;
                _frame.cleanup = verified ? "verified" : "unverified";
                _frame.status = verified && reason == "stopped" ? "stopped" : "interrupted";
                _frame.reason = reason;
                _receipts[_frame.requestId].frame = _frame;
                if (!verified) _recoveredUnverified.Add(_frame.requestId);
                _events = null;
                _source = null;
                _window = null;
                Save();
            }
        }
    }
}
