// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class UPilotTraceWorkerStatus
    {
        public string processScope = "MainEditor";
        public string coverage = "not_observed";
        public string reason = "Worker 尚无安装确认";
        public int confirmedWorkers;
        public int sourceDropped;
        public int readFailures;
        public bool writerLimitReached;
        public bool earliestEventsCovered;
        public string[] processes = Array.Empty<string>();
    }

    /// <summary>Optional bounded worker artifacts, never a service/connection authority.</summary>
    [InitializeOnLoad]
    internal static class UPilotTraceWorkerTransport
    {
        [Serializable]
        private sealed class Applied
        {
            public string captureId;
            public string projectPath;
            public int editorProcessId;
            public long editorStarted;
            public bool active;
            public bool autoAllowed;
            public string[] pointIds;
            public string[] stackPointIds;
            public int stackMaxFrames;
            public int stackSampleEveryN;
        }
        [Serializable]
        private sealed class Marker
        {
            public string captureId;
            public int processId;
            public long processStarted;
            public long installedAt;
            public string domainId;
            public string[] installed;
            public string[] unsupported;
            public int dropped;
            public bool stopped;
        }
        internal sealed class ReadCursor
        {
            internal long Offset;
            internal readonly List<byte> Pending = new List<byte>();
            internal bool Discard;
        }
        private const long MaximumWorkerBytes = 4 * 1024 * 1024;
        private const int MaximumWorkerFiles = 32;
        private static readonly object Gate = new object();
        private static readonly string Project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        private static readonly string ReceiptPath = UPilotStateLayout.PathFor(UPilotOutputPaths.TracerState + "/" + UPilotOutputPaths.Files.TraceReceipt);
        private static readonly Dictionary<string, ReadCursor> Cursors = new Dictionary<string, ReadCursor>(StringComparer.Ordinal);
        private static readonly List<Marker> Markers = new List<Marker>();
        private static readonly List<IUPilotMonoHookPointProvider> WorkerProviders = new List<IUPilotMonoHookPointProvider>();
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private static Applied _applied;
        private static Marker _workerMarker;
        private static string _workerFile;
        private static string _markerFile;
        private static long _nextRead;
        private static int _readFailures;
        private static bool _writeFailed;
        private static bool _writerLimitReached;
        private static long _nextReceiptRead;
        private static bool _receiptActive;
        private static bool _workerStopRequested;
        internal static bool IsWorker { get; }

        static UPilotTraceWorkerTransport()
        {
            IsWorker = AssetDatabase.IsAssetImportWorkerProcess();
            if (IsWorker)
            {
                EditorApplication.quitting += StopWorker;
                AssemblyReloadEvents.beforeAssemblyReload += StopWorker;
                Bootstrap();
            }
            else
            {
                // A receipt belongs to one explicit application in this managed domain.
                // Do not revive a prior domain's manual hooks when automatic injection is off.
                var old = ReadReceipt();
                if (old != null && old.editorProcessId == Process.GetCurrentProcess().Id && old.active)
                {
                    old.active = false;
                    WriteReceipt(old);
                }
            }
        }

        internal static void AppliedConfiguration()
        {
            if (IsWorker) return;
            var settings = UPilotTracerSettings.instance;
            var ids = UPilotMonoHookRegistry.Instance.Points
                .Where(point => point.Definition.Id.StartsWith("assetImport.", StringComparison.Ordinal) && point.Provider?.IsInstalled == true)
                .Select(point => point.Definition.Id).ToArray();
            var stackIds = ids.Where(settings.ShouldCaptureStackTrace).ToArray();
            // Default-off tracing creates no worker files or receipts.
            if (ids.Length == 0 && _applied == null && !File.Exists(ReceiptPath)) return;
            if (_applied != null && _applied.active == (ids.Length > 0) &&
                _applied.autoAllowed == (settings.autoInjectEnabled && settings.autoApplyOnEditorLoad) &&
                (_applied.pointIds ?? Array.Empty<string>()).SequenceEqual(ids) &&
                (_applied.stackPointIds ?? Array.Empty<string>()).SequenceEqual(stackIds) &&
                _applied.stackMaxFrames == settings.stackTraceMaxFrames && _applied.stackSampleEveryN == settings.stackTraceSampleEveryN) return;
            using (var process = Process.GetCurrentProcess())
                _applied = new Applied
                {
                    captureId = Guid.NewGuid().ToString("N"), projectPath = Project,
                    editorProcessId = process.Id, editorStarted = process.StartTime.ToUniversalTime().Ticks,
                    active = ids.Length > 0,
                    autoAllowed = settings.autoInjectEnabled && settings.autoApplyOnEditorLoad,
                    pointIds = ids, stackPointIds = stackIds,
                    stackMaxFrames = settings.stackTraceMaxFrames, stackSampleEveryN = settings.stackTraceSampleEveryN
                };
            Cursors.Clear();
            Markers.Clear();
            WriteReceipt(_applied);
        }

        internal static void StopAppliedConfiguration()
        {
            if (IsWorker) { StopWorker(); return; }
            if (_applied == null) return;
            _applied.active = false;
            WriteReceipt(_applied);
        }

        private static void Bootstrap()
        {
            _applied = ReadReceipt();
            if (!ValidReceipt(_applied) || !_applied.autoAllowed) return;
            var directory = Path.Combine(UPilotOutputPaths.Resolve(UPilotOutputPaths.Tracer, Project), _applied.captureId);
            int slot = ClaimWriterSlot(directory);
            if (slot < 0) return;
            var registry = UPilotMonoHookRegistry.Instance;
            var installed = new List<string>();
            var unsupported = new List<string>();
            foreach (var id in _applied.pointIds ?? Array.Empty<string>())
            {
                if (!id.StartsWith("assetImport.", StringComparison.Ordinal)) continue;
                var provider = registry.Find(id)?.Provider;
                if (!(provider is IUPilotMonoHookExecutionPolicyProvider policy) || !policy.GuaranteesPassThrough)
                { unsupported.Add(id + ": 缺少透传Provider"); continue; }
                policy.ExecutionMode = UPilotMonoHookExecutionMode.PassThrough;
                bool alreadyInstalled = provider.IsInstalled;
                try
                {
                    var result = provider.Install(registry.Context);
                    if (result.Success && provider.IsInstalled)
                    {
                        installed.Add(id);
                        if (provider is IUPilotMonoHookCoverageProvider coverage && coverage.Coverage?.IsPartial == true)
                            unsupported.Add(id + ": partial " + coverage.Coverage.BuildSummary());
                    }
                    else unsupported.Add(id + ": " + result.Message);
                }
                catch (Exception ex) { unsupported.Add(id + ": " + ex.GetType().Name); UPilotTraceScope.ReportFailure("worker install " + id, ex); }
                finally { if (!alreadyInstalled && provider.IsInstalled) WorkerProviders.Add(provider); }
            }
            var stamp = new UPilotMonoHookEvent();
            UPilotTraceRuntime.Stamp(stamp);
            _workerMarker = new Marker { captureId = _applied.captureId, processId = stamp.processId, domainId = stamp.domainId,
                processStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks, installedAt = DateTime.UtcNow.Ticks,
                installed = installed.ToArray(), unsupported = unsupported.ToArray() };
            _workerFile = Path.Combine(directory, "slot-" + slot + ".jsonl");
            _markerFile = Path.ChangeExtension(_workerFile, ".installed.json");
            WriteMarker();
            _receiptActive = true;
            UPilotTraceRuntime.SetStackPoints(_applied.stackPointIds, _applied.stackMaxFrames, _applied.stackSampleEveryN);
        }

        internal static int ClaimWriterSlot(string directory)
        {
            try
            {
                Directory.CreateDirectory(directory);
                for (int slot = 0; slot < MaximumWorkerFiles; slot++)
                {
                    string claim = Path.Combine(directory, "slot-" + slot + ".claim");
                    try
                    {
                        using (var stream = new FileStream(claim, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                        {
                            var identity = Utf8.GetBytes(Process.GetCurrentProcess().Id + ":" + UPilotTraceRuntime.DomainId);
                            stream.Write(identity, 0, identity.Length);
                        }
                        return slot;
                    }
                    catch (IOException) when (File.Exists(claim)) { }
                }
                string overflow = Path.Combine(directory, "writer-limit-reached");
                try { using (File.Open(overflow, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { } }
                catch (IOException) when (File.Exists(overflow)) { }
            }
            catch (Exception ex) { UPilotTraceScope.ReportFailure("worker writer slot", ex); }
            return -1;
        }

        internal static void Publish(UPilotMonoHookEvent value)
        {
            if (!IsWorker || _workerMarker == null || _writeFailed) return;
            lock (Gate)
            {
                CheckWorkerReceipt();
                if (!_receiptActive || !(_applied.pointIds ?? Array.Empty<string>()).Contains(value.pointId)) return;
                try
                {
                    string json = JsonUtility.ToJson(value) + "\n";
                    long size = File.Exists(_workerFile) ? new FileInfo(_workerFile).Length : 0;
                    if (size + Utf8.GetByteCount(json) > MaximumWorkerBytes)
                    {
                        _workerMarker.dropped++;
                        if (_workerMarker.dropped == 1 || _workerMarker.dropped % 256 == 0) WriteMarker();
                        return;
                    }
                    File.AppendAllText(_workerFile, json, Utf8);
                }
                catch (Exception ex) { _writeFailed = true; UPilotTraceScope.ReportFailure("worker artifact write", ex); }
            }
        }

        internal static void Pump()
        {
            if (IsWorker)
            {
                lock (Gate) CheckWorkerReceipt();
                if (_workerStopRequested && _workerMarker?.stopped != true && UPilotTraceScope.Current == null) StopWorker();
                return;
            }
            if (_applied == null || !_applied.active || Stopwatch.GetTimestamp() < _nextRead) return;
            _nextRead = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            var directory = Path.Combine(UPilotOutputPaths.Resolve(UPilotOutputPaths.Tracer, Project), _applied.captureId);
            if (!Directory.Exists(directory)) return;
            try
            {
                Markers.Clear();
                _writerLimitReached = File.Exists(Path.Combine(directory, "writer-limit-reached"));
                foreach (var path in Directory.EnumerateFiles(directory, "*.installed.json").Take(MaximumWorkerFiles))
                {
                    if (new FileInfo(path).Length > 64 * 1024) throw new InvalidDataException("Worker installation marker exceeded 64 KiB");
                    var marker = JsonUtility.FromJson<Marker>(File.ReadAllText(path));
                    if (marker != null && marker.captureId == _applied.captureId) Markers.Add(marker);
                }
                int budget = 256;
                int byteBudget = 256 * 1024;
                foreach (var path in Directory.EnumerateFiles(directory, "*.jsonl").Take(MaximumWorkerFiles))
                {
                    if (!Cursors.TryGetValue(path, out var cursor)) { cursor = new ReadCursor(); Cursors.Add(path, cursor); }
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        var lines = ReadCompleteLines(stream, cursor, budget, ref byteBudget, out var oversized);
                        _readFailures += oversized;
                        if (oversized > 0) UPilotTraceScope.ReportFailure("worker oversized record", new InvalidDataException("Worker record exceeded 256 KiB; skipped=" + oversized));
                        foreach (var line in lines)
                        {
                            budget--;
                            try
                            {
                                var value = JsonUtility.FromJson<UPilotMonoHookEvent>(line);
                                if (value != null)
                                {
                                    value.sequence = 0;
                                    value.filterEvaluated = false;
                                    UPilotMonoHookInstallationService.Publish(value);
                                }
                            }
                            catch (Exception ex) { _readFailures++; UPilotTraceScope.ReportFailure("worker event read", ex); }
                        }
                    }
                    if (budget <= 0 || byteBudget <= 0) break;
                }
            }
            catch (Exception ex) { _readFailures++; UPilotTraceScope.ReportFailure("worker artifact read", ex); }
        }

        internal static List<string> ReadCompleteLines(Stream stream, ReadCursor cursor, int maximumLines,
            ref int byteBudget, out int oversized)
        {
            var lines = new List<string>();
            oversized = 0;
            stream.Position = Math.Min(cursor.Offset, stream.Length);
            int records = 0;
            while (records < maximumLines && byteBudget > 0)
            {
                int next = stream.ReadByte();
                if (next < 0) break;
                byteBudget--;
                cursor.Offset = stream.Position;
                if (next != '\n')
                {
                    if (!cursor.Discard && cursor.Pending.Count < 256 * 1024) cursor.Pending.Add((byte)next);
                    else { cursor.Discard = true; cursor.Pending.Clear(); }
                    continue;
                }
                records++;
                if (cursor.Discard) oversized++;
                else lines.Add(Utf8.GetString(cursor.Pending.ToArray()));
                cursor.Pending.Clear();
                cursor.Discard = false;
            }
            return lines;
        }

        internal static UPilotTraceWorkerStatus Status()
        {
            if (_applied == null || !_applied.active) return new UPilotTraceWorkerStatus { reason = "尚未应用导入追踪；Worker 未覆盖" };
            var latestMarkers = Markers.GroupBy(marker => marker.processId).Select(group => group.OrderByDescending(marker => marker.installedAt).First()).ToArray();
            var status = new UPilotTraceWorkerStatus
            {
                processScope = "MainEditor+ConfirmedWorkers", coverage = "partial", confirmedWorkers = latestMarkers.Count(marker => !marker.stopped && marker.installed?.Length > 0 && IsAlive(marker.processId, marker.processStarted)),
                sourceDropped = Markers.Sum(marker => marker.dropped), readFailures = _readFailures, writerLimitReached = _writerLimitReached,
                processes = latestMarkers.Select(marker => marker.processId + ":" + marker.domainId + " installed=" + string.Join(",", marker.installed ?? Array.Empty<string>()) +
                    " unsupported=" + string.Join(",", marker.unsupported ?? Array.Empty<string>()) + (marker.stopped || !IsAlive(marker.processId, marker.processStarted) ? " stopped/unavailable" : "")).ToArray(),
                reason = _writerLimitReached ? "本次采集已达到 32 个 Worker 域上限；后续 Worker 未安装，事件缺失" : !_applied.autoAllowed ? "Worker 待正常初始化；现有 Domain Reload 自动注入未开启" : "只覆盖有安装确认的 Worker；安装前事件和未知 Worker 未覆盖"
            };
            if (status.confirmedWorkers == 0)
            {
                status.processScope = "MainEditor";
                status.coverage = "not_observed";
            }
            return status;
        }

        private static bool ValidReceipt(Applied value)
        {
            if (value == null || !value.active || !Guid.TryParseExact(value.captureId, "N", out _) ||
                !string.Equals(value.projectPath, Project, StringComparison.OrdinalIgnoreCase)) return false;
            return IsAlive(value.editorProcessId, value.editorStarted);
        }

        private static bool IsAlive(int id, long started)
        {
            try
            {
                using (var process = Process.GetProcessById(id))
                    return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == started;
            }
            catch { return false; }
        }
        private static Applied ReadReceipt()
        {
            try { return File.Exists(ReceiptPath) ? JsonUtility.FromJson<Applied>(File.ReadAllText(ReceiptPath)) : null; }
            catch (Exception ex) { UPilotTraceScope.ReportFailure("read applied tracing receipt", ex); return null; }
        }
        private static void WriteReceipt(Applied value)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ReceiptPath));
                var temporary = ReceiptPath + ".tmp";
                File.WriteAllText(temporary, JsonUtility.ToJson(value), Utf8);
                if (File.Exists(ReceiptPath)) File.Replace(temporary, ReceiptPath, null); else File.Move(temporary, ReceiptPath);
            }
            catch (Exception ex) { UPilotTraceScope.ReportFailure("write applied tracing receipt", ex); }
        }
        private static void WriteMarker()
        {
            if (_workerMarker == null || _markerFile == null) return;
            try { Directory.CreateDirectory(Path.GetDirectoryName(_markerFile)); File.WriteAllText(_markerFile, JsonUtility.ToJson(_workerMarker), Utf8); }
            catch (Exception ex) { _writeFailed = true; UPilotTraceScope.ReportFailure("worker install marker", ex); }
        }
        private static void StopWorker()
        {
            lock (Gate)
            {
                _receiptActive = false;
                _workerStopRequested = true;
            }
            // Physical replacement code is removed on its owning editor thread, between calls.
            if (UPilotTraceRuntime.IsMainThread && UPilotTraceScope.Current == null)
                CleanupWorkerProviders(WorkerProviders, UPilotMonoHookRegistry.Instance.Context);
            if (_workerMarker == null) return;
            _workerMarker.stopped = true;
            WriteMarker();
            if (WorkerProviders.Count == 0 && !_writeFailed && _workerFile != null)
            {
                string project = Project, owner = "tracer/" + _applied.captureId + "/" + Path.GetFileNameWithoutExtension(_workerFile);
                string[] files = new[] { _workerFile, _markerFile, Path.ChangeExtension(_workerFile, ".claim") }
                    .Where(File.Exists).ToArray();
                long completed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _ = System.Threading.Tasks.Task.Run(() => UPilotOutputRetention.Complete(project, owner, completed, files: files));
            }
        }

        private static void CheckWorkerReceipt()
        {
            if (_workerMarker == null || _workerStopRequested || Stopwatch.GetTimestamp() < _nextReceiptRead) return;
            _nextReceiptRead = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            var current = ReadReceipt();
            _receiptActive = ValidReceipt(current) && current.captureId == _applied.captureId;
            if (!_receiptActive) _workerStopRequested = true;
        }

        internal static void CleanupWorkerProviders(List<IUPilotMonoHookPointProvider> providers, UPilotMonoHookContext context)
        {
            for (int i = providers.Count - 1; i >= 0; i--)
            {
                try
                {
                    var result = providers[i].Uninstall(context);
                    if (!result.Success) UPilotTraceScope.ReportFailure("worker uninstall", new InvalidOperationException(result.Message));
                }
                catch (Exception ex) { UPilotTraceScope.ReportFailure("worker uninstall", ex); }
                if (!providers[i].IsInstalled) providers.RemoveAt(i);
            }
        }
    }
}
