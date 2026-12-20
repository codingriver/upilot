// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.MemoryExplorer
{
    [Serializable] public sealed class MemoryCapabilities
    {
        public int protocolVersion = 1;
        public bool compiled = true, enabled, callableNow, hasActiveWork, cleanupPending;
        public string reason = "", captureReason = "", activeTaskId = "", captureProvider = "none", captureVerification = "unverified";
        public bool canCapture, canImportRaw;
        public string[] formats = { "legacy.heap.v1-v2", "upmem.chunked.v1" };
        public string[] views = { "overview", "native", "managed", "types", "nativeTypes", "delegates", "delegateTargets", "gcHandles", "staticFields", "heaps" };
    }
    public interface IMemoryCaptureBackend
    {
        string Name { get; }
        bool CanImport { get; }
        bool CapturePending { get; }
        Task<string> Capture(string taskId, string path, string target, MemoryWorkBudget budget, CancellationToken token);
        PackedMemorySnapshot Import(string path, MemoryWorkBudget budget, long allocationLimit);
    }
    /// <summary>Editor-thread-owned business tasks. No service lifecycle or recovery state lives here.</summary>
    [InitializeOnLoad]
    public static class MemoryPluginRuntime
    {
        private sealed class TaskRecord
        {
            internal MemoryRequest Request;
            internal string Fingerprint, Owner;
            internal MemoryTaskStatus Status;
            internal MemoryWorkBudget Budget;
            internal CancellationTokenSource Cancel;
            internal Task<WorkResult> Worker;
            internal Action OwnerCheck;
            internal PackageOperationFailures Failures;
        }
        private sealed class WorkResult
        {
            internal PackedMemorySnapshot Snapshot;
            internal List<MemoryRow> Rows;
            internal string Hash, Path, Artifact, ArtifactHash;
            internal bool ReportCommitted;
            internal MemoryPage SourcePage;
        }
        private sealed class SnapshotEntry
        {
            internal PackedMemorySnapshot Snapshot;
            internal string Id, Path, Hash;
            internal readonly Dictionary<string, string> Leases = new Dictionary<string, string>();
        }
        private sealed class QueryEntry
        {
            internal string Id, SnapshotId, Owner, TaskId;
            internal MemoryRow[] Rows;
            internal MemoryPage SourcePage;
            internal long EstimatedBytes;
        }
        private static readonly Dictionary<string, TaskRecord> Tasks = new Dictionary<string, TaskRecord>();
        private static readonly Dictionary<string, SnapshotEntry> Snapshots = new Dictionary<string, SnapshotEntry>();
        private static readonly Dictionary<string, QueryEntry> Queries = new Dictionary<string, QueryEntry>();
        private static readonly Queue<string> QueryOrder = new Queue<string>();
        private static readonly Dictionary<string, string[]> LeaseReceipts = new Dictionary<string, string[]>();
        private static readonly HashSet<string> ReleasedOwners = new HashSet<string>();
        private static bool _enabled;
        private static TaskRecord _active;
        private static int _viewWork;
        public static Func<bool, string> AdmissionFailure;
        public static IMemoryCaptureBackend Backend;
        public static string ReportRoot;
        public static Action<string, MemoryWorkBudget> CompleteOutput;
        public static event Action<MemoryTaskStatus> Completed;
        public static bool Enabled => _enabled;
        public static bool Busy => _active != null || Volatile.Read(ref _viewWork) != 0 || (Backend?.CapturePending ?? false);
        public static void BeginViewWork()
        {
            if (Volatile.Read(ref _viewWork) == 0)
            {
                var capability = Capabilities();
                if (!capability.callableNow) throw new InvalidOperationException(capability.reason);
            }
            else if (!_enabled || _active != null || Volatile.Read(ref _viewWork) >= 16)
                throw new InvalidOperationException("MemoryViewQueueUnavailable");
            Interlocked.Increment(ref _viewWork);
        }
        public static void EndViewWork() => Interlocked.Decrement(ref _viewWork);
        static MemoryPluginRuntime() { MemorySectionCache.EditorThreadId = Thread.CurrentThread.ManagedThreadId; EditorApplication.update += Pump; AssemblyReloadEvents.beforeAssemblyReload += Interrupt; }
        public static void SetEnabled(bool value)
        {
            _enabled = value;
            if (!value)
            {
                Interrupt();
                foreach (var window in Resources.FindObjectsOfTypeAll<HeapExplorerWindow>()) window.Close();
                foreach (var window in Resources.FindObjectsOfTypeAll<MemoryExplorerDashboard>()) window.Close();
                foreach (var window in Resources.FindObjectsOfTypeAll<MemoryWindow>()) window.Close();
            }
        }
        public static MemoryCapabilities Capabilities()
        {
            string reason = !_enabled ? "PluginDisabled" : Busy ? "MemoryTaskBusy" : AdmissionFailure?.Invoke(false) ?? "";
            return new MemoryCapabilities { enabled = _enabled, callableNow = string.IsNullOrEmpty(reason), reason = reason,
                hasActiveWork = Busy, cleanupPending = _active?.Status.terminal == true, activeTaskId = _active?.Status.taskId ?? "",
                captureProvider = Backend?.Name ?? "none", canCapture = Backend != null, captureReason = AdmissionFailure?.Invoke(true) ?? "", canImportRaw = Backend?.CanImport ?? false };
        }
        // The native callback can arrive after its Task was cancelled and its history compacted.
        public static Action<Exception, bool> CaptureFailureReporter(string taskId)
        {
            bool observedByWorker = _active?.Status.taskId == taskId && _active?.Request.kind == "capture";
            var failures = observedByWorker ? _active.Failures : null;
            return (error, deliveredToTask) =>
            {
                if (failures != null) failures.Record(error, "Memory native capture " + taskId);
                else if (!observedByWorker || !deliveredToTask) PackageDiagnostics.LogException("MemoryExplorer", error);
            };
        }

        public static MemoryTaskStatus Start(MemoryRequest request, string owner, Action ownerCheck = null) => Start(request, owner, ownerCheck, null);
        public static MemoryTaskStatus Start(MemoryRequest request, string owner, Action ownerCheck, PackageOperationFailures failures)
        {
            if (request == null || request.schemaVersion != 1 || !Guid.TryParse(request.requestId, out _)) throw new ArgumentException("MEMORY_REQUEST_INVALID");
            // Freeze caller-owned DTO before dispatch.
            request = JsonUtility.FromJson<MemoryRequest>(JsonUtility.ToJson(request));
            string fingerprint = JsonUtility.ToJson(request);
            if (Tasks.TryGetValue(request.requestId, out var old))
            { if (old.Fingerprint != fingerprint || old.Owner != owner) throw new InvalidOperationException("REQUEST_ID_CONFLICT"); return Copy(old.Status); }
            ownerCheck?.Invoke();
            if (ownerCheck == null) { var cap = Capabilities(); if (!cap.callableNow) throw new InvalidOperationException(cap.reason); }
            else if (!_enabled || Busy) throw new InvalidOperationException("MEMORY_UNAVAILABLE");
            if (request.kind == "capture" && ownerCheck == null) { string reason = AdmissionFailure?.Invoke(true); if (!string.IsNullOrEmpty(reason)) throw new InvalidOperationException(reason); }
            if (Tasks.Count >= 128) throw new InvalidOperationException("MEMORY_SESSION_HISTORY_FULL");
            bool lightweight = request.kind == "query" || request.kind == "object" || request.kind == "roots";
            if (request.timeoutSeconds < (lightweight ? 1 : 60) || request.timeoutSeconds > 7200 || request.maxInputBytes < 1 || request.maxInputBytes > 2147483648L || request.allocationLimitBytes < 1048576 || request.allocationLimitBytes > 536870912L) throw new ArgumentException("MEMORY_BUDGET_INVALID");
            if (!new[] { "import", "open", "capture", "compare", "roots", "duplicates", "export", "query", "object", "prepare" }.Contains(request.kind)) throw new ArgumentException("MEMORY_KIND_UNSUPPORTED");
            if (lightweight) request.timeoutSeconds = Math.Min(5, request.timeoutSeconds);
            SnapshotEntry a = null, b = null;
            if (request.kind != "import" && request.kind != "capture" && request.kind != "open") a = RequireLease(request.snapshotId, request.leaseId, owner);
            if (request.kind == "compare") b = RequireLease(request.snapshotBId, request.leaseBId, owner);
            if (request.kind == "prepare" && !string.IsNullOrEmpty(request.snapshotBId)) b = RequireLease(request.snapshotBId, request.leaseBId, owner);
            if (request.kind == "capture" && Backend == null) throw new NotSupportedException("No verified API-compatible capture backend loaded.");
            if (request.kind == "import" || request.kind == "open" || request.kind == "capture")
                if (Snapshots.Count >= 2) throw new InvalidOperationException("Close an unneeded snapshot before loading a third identity.");
            if (request.kind == "export" && (string.IsNullOrWhiteSpace(request.outputPath) || !new[] { "csv", "heap", "mem", "json", "upmem" }.Contains(request.format))) throw new ArgumentException("EXPORT_PATH_OR_FORMAT_INVALID");
            if (request.kind == "export" && request.format == "csv" && !new[] { ",", ";", "\t", "|" }.Contains(request.delimiter)) throw new ArgumentException("CSV_DELIMITER_UNSUPPORTED");
            if (request.kind == "export" && string.Equals(Path.GetFullPath(request.outputPath), Path.GetFullPath(a.Path), StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Exports must not overwrite the source snapshot.");
            var cts = new CancellationTokenSource();
            var record = new TaskRecord { Request = request, Fingerprint = fingerprint, Owner = owner, Cancel = cts, OwnerCheck = ownerCheck, Failures = failures,
                Budget = new MemoryWorkBudget(request.timeoutSeconds, cts.Token), Status = new MemoryTaskStatus { taskId = request.requestId, kind = request.kind, status = "running", phase = request.kind, timeoutSeconds = request.timeoutSeconds, workerPending = true } };
            Tasks.Add(request.requestId, record); _active = record;
            record.Worker = Execute(record, a, b);
            return Copy(record.Status);
        }
        private static async Task<WorkResult> Execute(TaskRecord record, SnapshotEntry a, SnapshotEntry b)
        {
            var r = record.Request; var budget = record.Budget; string path = r.path;
            if (r.kind == "capture")
            {
                // Capture is dispatched on the Editor thread, once. Conversion and hashing are worker work.
                string directory = Path.Combine(Path.GetTempPath(), "UPilot-Memory", r.requestId);
                await Task.Run(() => { budget.Check(); Directory.CreateDirectory(directory); }, record.Cancel.Token);
                budget.Check();
                record.Status.captureStatus = "dispatched"; record.Status.capturePath = Path.Combine(directory, "capture.snap"); record.Status.captureTarget = r.target;
                path = await Backend.Capture(r.requestId, Path.Combine(directory, "capture.snap"), r.target, budget, record.Cancel.Token);
                record.Status.captureStatus = "captured";
            }
            record.Status.analysisStatus = "running";
            return await Task.Run(() => {
                budget.Check(); var result = new WorkResult();
                if (a != null) a.Snapshot.WorkBudget = budget;
                if (b != null) b.Snapshot.WorkBudget = budget;
                if (r.kind == "import" || r.kind == "open" || r.kind == "capture")
                {
                    path = Path.GetFullPath(path ?? throw new ArgumentException("Snapshot path required."));
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Length > r.maxInputBytes) throw new InvalidDataException("Snapshot missing or above input limit.");
                    // Legacy decoder plus indexes/crawler coexist. Refuse a path whose estimate already exceeds the controlled allocation allowance.
                    result.Hash = MemoryFileIO.Hash(path, budget); result.Path = path;
                    PackedMemorySnapshot snapshot;
                    using (var input = File.OpenRead(path)) using (var reader = new BinaryReader(input))
                    {
                        bool canonical = input.Length >= 8 && reader.ReadUInt64() == CanonicalSnapshotFile.Magic;
                        input.Position = 0;
                        bool legacy = input.Length >= 4 && reader.ReadInt32() == ('p' << 24 | 'a' << 16 | 'e' << 8 | 'h');
                        if (!canonical && info.Length > (r.allocationLimitBytes - 32L * 1024 * 1024) / 4) throw new InvalidDataException("Legacy/raw reader peak estimate exceeds budget; use a bounded canonical artifact for larger inputs.");
                        if (canonical) snapshot = CanonicalSnapshotFile.Read(path, budget, r.allocationLimitBytes, true);
                        else if (legacy) { snapshot = new PackedMemorySnapshot { WorkBudget = budget, AllocationLimit = r.allocationLimitBytes }; snapshot.LoadFromFile(path); }
                        else if (Backend?.CanImport == true) snapshot = Backend.Import(path, budget, r.allocationLimitBytes);
                        else throw new NotSupportedException("Snapshot format requires an available raw-format provider; extension alone is not evidence.");
                    }
                    if (snapshot.SourceHash == "unknown") { snapshot.SourceHash = result.Hash; snapshot.SourceLength = info.Length; }
                    snapshot.WorkBudget = budget; snapshot.Initialize(); budget.Check();
                    if (MemoryFileIO.Hash(path, budget) != result.Hash) throw new IOException("Input changed during import.");
                    if (!string.IsNullOrEmpty(ReportRoot))
                    {
                        string cache = Path.Combine(ReportRoot, r.requestId, "snapshot.upmem");
                        CanonicalSnapshotFile.Write(cache, snapshot, result.Hash, info.Length, budget);
                        result.Artifact = cache; result.ArtifactHash = MemoryFileIO.Hash(cache, budget);
                        CanonicalSnapshotFile.AttachHeapBacking(snapshot, cache, budget);
                    }
                    result.Snapshot = snapshot;
                }
                else if (r.kind == "prepare")
                {
                    a.Snapshot.RequireFullHeapBudget(); b?.Snapshot.RequireFullHeapBudget();
                    for (int n = 0; n < a.Snapshot.managedHeapSections.Length; n++) { budget.Check(); a.Snapshot.managedHeapSections[n].Pin(); }
                    if (b != null) for (int n = 0; n < b.Snapshot.managedHeapSections.Length; n++) { budget.Check(); b.Snapshot.managedHeapSections[n].Pin(); }
                }
                else if (r.kind == "compare") result.Rows = MemoryQueries.Compare(a.Snapshot, b.Snapshot, budget);
                else if (r.kind == "roots") result.Rows = MemoryQueries.Roots(a.Snapshot, MemoryQueries.ParseKey(r.objectKey), r, budget);
                else if (r.kind == "duplicates") result.Rows = MemoryQueries.Duplicates(a.Snapshot, r.view, budget);
                else if (r.kind == "object") { result.SourcePage = MemoryObjectDetails.Read(a.Snapshot, r); result.Rows = result.SourcePage.items.ToList(); }
                else
                {
                    if (r.kind == "export" && r.format == "upmem")
                        CanonicalSnapshotFile.Write(r.outputPath, a.Snapshot, a.Hash, a.Snapshot.SourceLength, budget);
                    else if (r.kind == "export" && r.format == "mem")
                    {
                        r.mode = "bytes";
                        var page = MemoryObjectDetails.Read(a.Snapshot, r);
                        byte[] bytes = Convert.FromBase64String(page.items[0].evidence);
                        MemoryFileIO.Publish(r.outputPath, output => output.Write(bytes, 0, bytes.Length), budget);
                    }
                    else if (r.kind == "export" && r.format == "heap")
                    {
                        string temporary = Path.GetFullPath(r.outputPath) + "." + r.requestId + ".tmp";
                        try { a.Snapshot.SaveToFile(temporary); budget.Check(); MemoryFileIO.Publish(r.outputPath, output => { using (var input = File.OpenRead(temporary)) input.CopyTo(output); }, budget); }
                        finally { if (File.Exists(temporary)) File.Delete(temporary); }
                    }
                    else
                    {
                        result.Rows = Filter(MemoryQueries.Rows(a.Snapshot, r.view, budget), r.filter, r.sort, budget);
                        if (r.kind == "export" && r.format == "json") MemoryFileIO.Publish(r.outputPath, output => {
                            using (var writer = new StreamWriter(output, new UTF8Encoding(false), 65536, true))
                            { writer.Write("{\"schemaVersion\":1,\"coverage\":\"partial\",\"items\":["); bool first = true; foreach (var row in result.Rows) { budget.Check(); if (!first) writer.Write(','); writer.Write(JsonUtility.ToJson(row)); first = false; } writer.Write("]}"); }
                        }, budget);
                        else if (r.kind == "export") MemoryFileIO.Publish(r.outputPath, output => {
                            using (var writer = new StreamWriter(output, new UTF8Encoding(false), 65536, true))
                            { writer.WriteLine(string.Join(r.delimiter, new[] { "key", "name", "type", "assembly", "address", "bytes", "count", "evidence" })); foreach (var row in result.Rows) { budget.Check(); writer.WriteLine(string.Join(r.delimiter, new[] { row.key, row.name, row.type, row.assembly, row.address, row.size, row.count, row.evidence }.Select(MemoryFileIO.Csv))); } }
                        }, budget);
                    }
                    if (r.kind == "export") { result.Artifact = Path.GetFullPath(r.outputPath); result.ArtifactHash = MemoryFileIO.Hash(result.Artifact, budget); }
                }
                budget.Check();
                if (!string.IsNullOrEmpty(ReportRoot))
                {
                    var evidence = new MemoryTaskStatus { taskId = r.requestId, kind = r.kind, status = "completed", terminal = true,
                        sourceHash = result.Hash ?? a?.Hash ?? "", sourcePath = result.Path ?? a?.Path ?? "", coverage = "partial", cleanup = "verified",
                        timeoutSeconds = budget.TimeoutSeconds, elapsedSeconds = budget.ElapsedSeconds, resultCount = result.Rows?.Count ?? 0,
                        artifactPath = result.Artifact ?? "", artifactHash = result.ArtifactHash ?? "", report = "committed",
                        captureStatus = record.Status.captureStatus, capturePath = record.Status.capturePath, captureTarget = record.Status.captureTarget, analysisStatus = "completed" };
                    string json = JsonUtility.ToJson(evidence, true);
                    MemoryFileIO.Publish(Path.Combine(ReportRoot, r.requestId, "report.json"), output => {
                        var bytes = Encoding.UTF8.GetBytes(json); output.Write(bytes, 0, bytes.Length);
                    }, budget);
                    budget.Check(); CompleteOutput?.Invoke(Path.Combine(ReportRoot, r.requestId), budget);
                    result.ReportCommitted = true;
                }
                return result;
            }, record.Cancel.Token);
        }
        private static List<MemoryRow> Filter(List<MemoryRow> rows, string filter, string sort, MemoryWorkBudget budget)
        {
            var parsed = SearchTextParser.Parse(filter ?? "");
            rows = rows.Where(r => { budget.Check(); return parsed.IsTypeMatch(r.type) && parsed.IsNameMatch((r.name ?? "") + " " + (r.assembly ?? "")); }).ToList();
            return sort == "size" ? rows.OrderByDescending(r => decimal.TryParse(r.size, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ? size : 0).ThenBy(r => r.key, StringComparer.Ordinal).ToList()
                : rows.OrderBy(r => r.name, StringComparer.Ordinal).ThenBy(r => r.key, StringComparer.Ordinal).ToList();
        }
        private static void Pump()
        {
            var record = _active; if (record == null) return;
            if (!record.Status.terminal && record.OwnerCheck != null)
            {
                try { record.OwnerCheck(); }
                catch (Exception error) { PackageDiagnostics.OperationFailure("MemoryExplorer", error, record.Failures); record.Cancel.Cancel(); record.Status.error = error.Message; record.Status.status = "interrupted"; record.Status.terminal = true; record.Status.cleanup = "unverified"; }
            }
            record.Status.elapsedSeconds = record.Budget.ElapsedSeconds;
            if (!record.Worker.IsCompleted)
            {
                if (record.Budget.ElapsedSeconds >= record.Request.timeoutSeconds) { record.Cancel.Cancel(); record.Status.status = "timedOut"; record.Status.terminal = true; record.Status.cleanup = "unverified"; }
                return;
            }
            try
            {
                var result = record.Worker.GetAwaiter().GetResult(); // completion proven above
                if (record.Status.terminal || record.Cancel.IsCancellationRequested) throw new OperationCanceledException();
                if (result.Snapshot != null)
                {
                    var entry = new SnapshotEntry { Snapshot = result.Snapshot, Id = Guid.NewGuid().ToString("D"), Hash = result.Hash, Path = result.Path };
                    Snapshots.Add(entry.Id, entry);
                    record.Status.snapshotId = entry.Id; record.Status.leaseId = Acquire(entry.Id, record.Owner);
                    record.Status.sourceHash = entry.Hash; record.Status.sourcePath = entry.Path;
                    if (ReleasedOwners.Contains(record.Owner)) Close(entry.Id, record.Status.leaseId, record.Owner);
                }
                if (result.Rows != null)
                {
                    var query = new QueryEntry { Id = record.Status.taskId, TaskId = record.Status.taskId, SnapshotId = record.Request.snapshotId, Owner = record.Owner, Rows = result.Rows.ToArray(), SourcePage = result.SourcePage };
                    StoreQuery(query); record.Status.resultCount = query.Rows.Length;
                }
                record.Status.artifactPath = result.Artifact ?? ""; record.Status.artifactHash = result.ArtifactHash ?? "";
                record.Status.status = "completed"; record.Status.coverage = "partial"; record.Status.cleanup = "verified";
                record.Status.analysisStatus = "completed";
                record.Status.report = result.ReportCommitted ? "committed" : "notWritten";
            }
            catch (OperationCanceledException) { if (record.Status.status != "interrupted" && record.Status.status != "timedOut") record.Status.status = "cancelled"; record.Status.cleanup = Backend?.CapturePending == true ? "unverified" : "verified"; }
            catch (Exception error) { PackageDiagnostics.OperationFailure("MemoryExplorer", error, record.Failures); record.Status.status = error is TimeoutException ? "timedOut" : "failed"; record.Status.error = error.Message; record.Status.cleanup = Backend?.CapturePending == true ? "unverified" : "verified"; }
            record.Status.terminal = true; record.Status.workerPending = false; record.Cancel.Dispose(); _active = null;
            foreach (var snapshot in Snapshots.Values) if (snapshot.Snapshot.WorkBudget == record.Budget) snapshot.Snapshot.WorkBudget = null;
            // History retains receipts, never completed Task results with snapshot/row object graphs.
            record.Worker = null;
            record.Failures = null;
            if (record.Status.analysisStatus == "running") record.Status.analysisStatus = record.Status.status;
            try { Completed?.Invoke(Copy(record.Status)); } catch (Exception error) { PackageDiagnostics.LogException("MemoryExplorer", error); }
            if (!_enabled) { Snapshots.Clear(); Queries.Clear(); QueryOrder.Clear(); }
        }
        public static MemoryTaskStatus Status(string taskId) => Tasks.TryGetValue(taskId ?? "", out var r) ? Copy(r.Status) : throw new ArgumentException("MEMORY_TASK_UNKNOWN");
        public static void CaptureFinished(string taskId, bool success)
        {
            if (!Tasks.TryGetValue(taskId, out var record) || record.Request.kind != "capture") return;
            record.Status.captureStatus = success ? "captured" : "failed";
            if (record.Status.terminal && !record.Status.workerPending)
            {
                record.Status.cleanup = "verified";
                // Refresh the original receipt after a late native callback; never publish a new snapshot or replay capture.
                try { Completed?.Invoke(Copy(record.Status)); } catch (Exception error) { PackageDiagnostics.LogException("MemoryExplorer", error); }
            }
        }
        public static MemoryTaskStatus Cancel(string taskId, string owner)
        {
            if (!Tasks.TryGetValue(taskId ?? "", out var r) || r.Owner != owner) throw new ArgumentException("MEMORY_TASK_OWNER_MISMATCH");
            if (!r.Status.terminal) { r.Cancel.Cancel(); r.Status.phase = "cancelRequested"; } return Copy(r.Status);
        }
        public static void Interrupt()
        {
            if (_active != null) { _active.Status.status = "interrupted"; _active.Status.terminal = true; _active.Status.cleanup = "unverified"; _active.Cancel.Cancel(); }
            if (_active == null) { Snapshots.Clear(); Queries.Clear(); QueryOrder.Clear(); }
        }
        private static MemoryTaskStatus Copy(MemoryTaskStatus value) => JsonUtility.FromJson<MemoryTaskStatus>(JsonUtility.ToJson(value));
        public static string Acquire(string snapshotId, string owner, string requestId = null)
        {
            if (requestId != null)
            {
                if (!Guid.TryParse(requestId, out _)) throw new ArgumentException("REQUEST_ID_INVALID");
                if (LeaseReceipts.TryGetValue(requestId, out var receipt))
                {
                    if (receipt[0] != snapshotId || receipt[1] != owner) throw new InvalidOperationException("REQUEST_ID_CONFLICT");
                    RequireLease(snapshotId, receipt[2], owner); return receipt[2];
                }
                if (LeaseReceipts.Count >= 128) throw new InvalidOperationException("LEASE_RECEIPT_LIMIT");
            }
            if (!_enabled || !Snapshots.TryGetValue(snapshotId ?? "", out var e)) throw new ArgumentException("SNAPSHOT_UNKNOWN_OR_DISABLED");
            if (Snapshots.Values.Sum(s => s.Leases.Count) >= 32 || Snapshots.Values.Sum(s => s.Leases.Values.Count(v => v == owner)) >= 8) throw new InvalidOperationException("LEASE_LIMIT");
            string id = Guid.NewGuid().ToString("D"); e.Leases.Add(id, owner);
            if (requestId != null) LeaseReceipts.Add(requestId, new[] { snapshotId, owner, id });
            return id;
        }
        private static SnapshotEntry RequireLease(string snapshotId, string leaseId, string owner)
        {
            if (!Snapshots.TryGetValue(snapshotId ?? "", out var e) || !e.Leases.TryGetValue(leaseId ?? "", out var actual) || actual != owner) throw new ArgumentException("SNAPSHOT_LEASE_INVALID"); return e;
        }
        public static PackedMemorySnapshot Snapshot(string snapshotId, string leaseId, string owner) => RequireLease(snapshotId, leaseId, owner).Snapshot;
        public static void Close(string snapshotId, string leaseId, string owner)
        {
            if (!Snapshots.TryGetValue(snapshotId ?? "", out var e)) return;
            if (!e.Leases.ContainsKey(leaseId ?? "")) return;
            RequireLease(snapshotId, leaseId, owner);
            // The accepted worker holds its own immutable object reference until completion.
            // Releasing a caller lease must not cancel work or leak a closed window's lease.
            e.Leases.Remove(leaseId); if (e.Leases.Count == 0) { Snapshots.Remove(snapshotId); foreach (var q in Queries.Values.Where(x => x.SnapshotId == snapshotId).ToArray()) Queries.Remove(q.Id); }
        }
        public static void ReleaseOwner(string owner)
        {
            ReleasedOwners.Add(owner);
            foreach (var entry in Snapshots.Values.ToArray())
                foreach (var lease in entry.Leases.Where(item => item.Value == owner).ToArray()) Close(entry.Id, lease.Key, owner);
        }
        public static void InterruptOwner(string owner)
        {
            if (_active != null && _active.Owner == owner)
            {
                _active.Status.status = "interrupted"; _active.Status.terminal = true;
                _active.Status.cleanup = "unverified"; _active.Cancel.Cancel();
            }
            ReleaseOwner(owner);
        }
        public static MemoryPage Results(string id, string owner, string cursor, int pageSize)
        {
            if (!Queries.TryGetValue(id ?? "", out var query) || query.Owner != owner) throw new ArgumentException("QUERY_UNKNOWN_OR_NOT_OWNED");
            if (pageSize < 1 || pageSize > 500) throw new ArgumentException("PAGE_SIZE_LIMIT");
            int offset = 0;
            if (!string.IsNullOrEmpty(cursor))
            { var parts = cursor.Split(':'); if (parts.Length != 2 || parts[0] != query.Id || !int.TryParse(parts[1], out offset) || offset < 0 || offset > query.Rows.Length) throw new ArgumentException("CURSOR_INVALID"); }
            var items = new List<MemoryRow>(); int bytes = 0;
            while (offset < query.Rows.Length && items.Count < pageSize)
            { var row = query.Rows[offset]; int size = Encoding.UTF8.GetByteCount(JsonUtility.ToJson(row)); if (size > 256 * 1024) throw new InvalidOperationException("ROW_EXCEEDS_RESPONSE_LIMIT: export this result instead."); if (bytes + size > 256 * 1024) break; items.Add(row); bytes += size; offset++; }
            return new MemoryPage { queryId = query.Id, taskId = query.TaskId, snapshotId = query.SnapshotId, totalCount = query.SourcePage?.totalCount ?? query.Rows.Length, items = items.ToArray(), nextCursor = offset < query.Rows.Length ? query.Id + ":" + offset : "", truncated = offset < query.Rows.Length || query.SourcePage?.truncated == true, nextOffset = query.SourcePage?.nextOffset ?? -1,
                diagnostics = new[] { "Legacy parser/crawler coverage is partial. No retained-size or leak-certainty claim." } };
        }
        private static void StoreQuery(QueryEntry query)
        {
            foreach (var row in query.Rows) query.EstimatedBytes = checked(query.EstimatedBytes + 256L + 2L * ((row.name?.Length ?? 0) + (row.type?.Length ?? 0) + (row.assembly?.Length ?? 0) + (row.evidence?.Length ?? 0)));
            if (query.EstimatedBytes > 64L * 1024 * 1024) throw new InvalidOperationException("QUERY_CACHE_ALLOCATION_LIMIT");
            while (QueryOrder.Count > 0 && (Queries.Values.Sum(q => q.EstimatedBytes) + query.EstimatedBytes > 64L * 1024 * 1024 || QueryOrder.Count >= 16)) Queries.Remove(QueryOrder.Dequeue());
            Queries[query.Id] = query; QueryOrder.Enqueue(query.Id);
            while (QueryOrder.Count > 16) Queries.Remove(QueryOrder.Dequeue());
        }
        public static void OpenWindow() { if (_enabled) EditorWindow.GetWindow<MemoryExplorerDashboard>("Memory Explorer"); }
        public static MemoryTaskStatus ExportSegment(ArraySegment64<byte> segment, string path)
            => ExportSegments(new[] { segment }, path);
        public static void OpenTextPreview(string text)
        {
            string path = Path.Combine(Path.GetTempPath(), "UPilot-Memory", "preview-" + Guid.NewGuid().ToString("N") + ".txt");
            byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
            string id = ExportSegment(new ArraySegment64<byte>(bytes, 0, (ulong)bytes.Length), path).taskId;
            Action<MemoryTaskStatus> finished = null;
            finished = status => { if (status.taskId != id) return; Completed -= finished; if (status.status == "completed") EditorUtility.OpenWithDefaultApp(path); };
            Completed += finished;
        }
        public static MemoryTaskStatus ExportSegments(ArraySegment64<byte>[] segments, string path)
        {
            var cap = Capabilities(); if (!cap.callableNow) throw new InvalidOperationException(cap.reason);
            if (Tasks.Count >= 128) throw new InvalidOperationException("MEMORY_SESSION_HISTORY_FULL");
            var request = new MemoryRequest { requestId = Guid.NewGuid().ToString("D"), kind = "export", format = "mem", outputPath = path };
            var cts = new CancellationTokenSource();
            var record = new TaskRecord { Request = request, Owner = "gui:hex", Cancel = cts, Budget = new MemoryWorkBudget(600, cts.Token),
                Status = new MemoryTaskStatus { taskId = request.requestId, kind = "export", status = "running", phase = "export", timeoutSeconds = 600, workerPending = true } };
            Tasks.Add(request.requestId, record); _active = record;
            record.Worker = Task.Run(() => {
                MemoryFileIO.Publish(path, output => {
                    foreach (var segment in segments) {
                    ulong remaining = segment.count, offset = segment.offset;
                    while (remaining != 0) { record.Budget.Check(); int count = (int)Math.Min(65536UL, remaining); output.Write(segment.array, checked((int)offset), count); offset += (uint)count; remaining -= (uint)count; }
                    }
                }, record.Budget);
                return new WorkResult { Artifact = Path.GetFullPath(path), ArtifactHash = MemoryFileIO.Hash(path, record.Budget) };
            }, cts.Token);
            return Copy(record.Status);
        }
        public static void CaptureFromWindow(HeapExplorerWindow window, bool analyze) { OpenWindow(); }
    }
}
