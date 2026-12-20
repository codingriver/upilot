// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class ConsoleCaptureStartMessage
    {
        public ConsoleCaptureStartPayload payload;
    }

    [Serializable]
    public sealed class ConsoleCaptureStartPayload
    {
        public string title;
        public string path;
        // Internal Flow route: retain the native Capture identity as the directory name.
        internal bool appendSessionDirectory;
        internal bool compactFlowArtifacts, omitEmptySegment, runText, diagnosticWriterSeal, scopedFlowPolicy;
        public bool includeStackTrace = true;
        public bool excludeUPilot = true;
        public bool clearUnityConsole;
        public int flushIntervalMs = 1000;
        public long maxFileBytes = 50L * 1024L * 1024L;
        public bool allowOutsideProject;
        public string ownerId;
        public string ownerToken;
        public string requestKey;
    }

    [Serializable]
    public sealed class ConsoleCaptureSessionMessage
    {
        public ConsoleCaptureSessionPayload payload;
    }

    [Serializable]
    public sealed class ConsoleCaptureSessionPayload
    {
        public string sessionId;
        public string ownerToken;
        public bool forceStop;
    }

    [Serializable]
    public sealed class ConsoleCaptureReadMessage
    {
        public ConsoleCaptureReadPayload payload;
    }

    [Serializable]
    public sealed class ConsoleCaptureReadPayload
    {
        public string sessionId;
        public long afterSequence = -1;
        public long fromSequence = -1;
        public long toSequence = -1;
        public int count = 200;
        public string logType;
        public bool includeStackTrace = true;
        public string[] contains;
        public bool containsAll;
        public string regex;
        public bool newestFirst;
        public string continuationToken;
    }

    [Serializable]
    public sealed class ConsoleCaptureListMessage
    {
        public ConsoleCaptureListPayload payload;
    }

    [Serializable]
    public sealed class ConsoleCaptureListPayload
    {
        public int count = 20;
        public bool includeActive = true;
        public bool activeOnly;
    }

    [Serializable]
    public sealed class ConsoleCaptureCleanupMessage
    {
        public ConsoleCaptureCleanupPayload payload;
    }

    [Serializable]
    public sealed class ConsoleCaptureCleanupPayload
    {
        public int olderThanDays = 0; // Zero selects the project-wide output policy.
        public int keepLatest = 0;
        public bool dryRun = true;
        public string confirmToken;
        public string[] protectedDirectories = Array.Empty<string>();
    }

    [Serializable]
    public sealed class ConsoleCaptureRecord : Flow.FlowConsoleRecord { }

    // Preserve the wire shape of historical and standalone JSONL segments. New Flow records never use JSONL.
    [Serializable] internal struct LegacyConsoleLine
    {
        public string diagnosticSource; public long sequence, timestampUtcMs; public string logType, message, stackTrace; public bool isPlaying; public int threadId;
        internal LegacyConsoleLine(ConsoleCaptureRecord r)
        { diagnosticSource=r.diagnosticSource; sequence=r.sequence; timestampUtcMs=r.timestampUtcMs; logType=r.logType; message=r.message; stackTrace=r.stackTrace; isPlaying=r.isPlaying; threadId=r.threadId; }
    }

    [Serializable]
    public sealed class ConsoleCaptureManifest
    {
        public bool ok = true;
        public string sessionId;
        public string title;
        public string ownerId;
        public string ownerTokenSha256;
        // Written by the entry point, never inferred from a caller-supplied title or ownerId.
        public string captureSource;
        public string stopDisposition, stopInitiator, stopOperationId, stopSelection;
        public long stopRequestedAtUtcMs;
        internal bool ManuallyPreempted => stopDisposition == "manual_preemption";
        public string requestKey;
        public string directory;
        public string jsonlPath;
        public string manifestPath;
        public string summaryPath;
        public int artifactLayoutVersion;
        public long offset, firstLine, lastLine, committedNext;
        [System.Runtime.Serialization.OptionalField] public long captureRecoveryReadBytes, captureSealHashReadBytes;
        [System.Runtime.Serialization.OptionalField] public Flow.FlowCaptureIndex flowBookmarks;
        internal const int CompactArtifactLayout = 2;
        internal const int SparseArtifactLayout = 3;
        internal bool UsesCompactArtifacts => artifactLayoutVersion == CompactArtifactLayout || artifactLayoutVersion == SparseArtifactLayout;
        internal bool EmptyEvidence => artifactLayoutVersion == SparseArtifactLayout && segmentCount == 0 && fileBytes == 0
            && totalCount == 0 && nextSequence == 0 && droppedCount == 0 && string.IsNullOrEmpty(lastError)
            && !active && finishedAtUtcMs > 0 && sha256 == "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        public bool active;
        public bool includeStackTrace;
        public bool excludeUPilot;
        public int flushIntervalMs;
        public long maxFileBytes;
        public long startedAtUtcMs;
        public long finishedAtUtcMs;
        public double durationSec;
        public long nextSequence;
        public long totalCount;
        public long logCount;
        public long warningCount;
        public long errorCount;
        public long exceptionCount;
        public long assertCount;
        public long excludedUPilotCount;
        public long droppedCount;
        public long fileBytes;
        public int segmentCount = 1;
        public string sha256;
        public string lastError;
    }

    [Serializable]
    public sealed class ConsoleCaptureResult
    {
        internal const string Occupied = "CONSOLE_CAPTURE_ALREADY_ACTIVE";
        public string errorCode;
        public bool ok;
        public string action;
        public string error;
        public ConsoleCaptureManifest session;
    }

    [Serializable]
    public sealed class ConsoleCaptureReadResult
    {
        public bool ok;
        public string action;
        public string error;
        public string sessionId;
        public List<ConsoleCaptureRecord> logs = new();
        public long afterSequence;
        public long nextSequence;
        public int matchedCount;
        public int returnedCount;
        public long totalMatchCount;
        public bool truncated;
        public string continuationToken;
        public long effectiveFromSequence;
        public long effectiveToSequence;
        public long scannedFromSequence = -1;
        public long scannedToSequence = -1;
        public long scannedCount;
        public bool scanComplete;
        public double elapsedMs;
        public long managedMemoryBeforeBytes;
        public long managedMemoryAfterBytes;
        public long managedMemoryDeltaBytes;
        public long processWorkingSetBeforeBytes;
        public long processWorkingSetAfterBytes;
        public long processWorkingSetDeltaBytes;
        public string processWorkingSetSource;
        public string indexPath;
        public bool indexUsed;
        public bool indexCreated;
        public int bufferedRecordCount;
        public long diskSnapshotNextSequence;
        public ConsoleCaptureEffectiveQuery effectiveQuery;
        public string[] matchedFields = Array.Empty<string>();
        public string[] ignoredArguments = Array.Empty<string>();
        public string indexStatus;
    }

    [Serializable]
    public sealed class ConsoleCaptureEffectiveQuery
    {
        public long fromSequence;
        public long toSequence;
        public string logType;
        public bool includeStackTrace;
        public string[] contains = Array.Empty<string>();
        public bool containsAll;
        public string regex;
        public bool newestFirst;
        public int count;
        public bool stableSnapshot = true;
    }

    [Serializable]
    public sealed class ConsoleCaptureReadCursor
    {
        public int version = 1;
        public string sessionId;
        public string queryHash;
        public long rangeFromSequence;
        public long snapshotToSequence;
        public long nextBoundarySequence;
        public long totalMatchCount;
        public long consumedMatchCount;
        public bool newestFirst;
        public string logType;
        public bool includeStackTrace;
        public string[] contains;
        public bool containsAll;
        public string regex;
    }

    [Serializable]
    public sealed class ConsoleCaptureSparseIndexEntry
    {
        public long sequence;
        public long byteOffset;
        public string logType;
    }

    [Serializable]
    public sealed class ConsoleCaptureSparseIndexSegment
    {
        public string fileName;
        public long indexedBytes;
        public long indexedRecordCount;
        public long firstSequence = -1;
        public long lastSequence = -1;
        public List<ConsoleCaptureSparseIndexEntry> entries = new();
    }

    [Serializable]
    public sealed class ConsoleCaptureSparseIndex
    {
        public int version = 1;
        public int stride = 128;
        public long updatedAtUtcMs;
        public List<ConsoleCaptureSparseIndexSegment> segments = new();
    }

    [Serializable]
    public sealed class ConsoleCaptureListResult
    {
        public bool ok;
        public string action;
        public string error;
        public int activeCount;
        public int returnedCount;
        public List<ConsoleCaptureManifest> sessions = new();
    }

    [Serializable]
    public sealed class ConsoleCaptureCleanupResult
    {
        public bool ok;
        public string action;
        public string error;
        public bool dryRun;
        public string confirmToken;
        public List<string> directories = new();
        public long totalBytes;
        public int deletedCount;
    }

    [Serializable]
    public sealed class ConsoleCaptureSessionIndexEntry
    {
        public string sessionId;
        public string directory;
        public long startedAtUtcMs;
    }

    [Serializable]
    public sealed class ConsoleCaptureSessionIndex
    {
        public List<ConsoleCaptureSessionIndexEntry> sessions = new();
        public List<ConsoleCaptureManifest> flowReceipts = new();
    }

    /// <summary>
    /// Console 持久化采集服务。Unity 侧持续写 JSONL，MCP 只负责控制和读取会话。
    /// </summary>
    public sealed partial class UPilotConsoleCaptureService
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileCaptureFlush = new("UPilot.ConsoleCapture.Flush");
        private static readonly Unity.Profiling.ProfilerMarker ProfileCaptureSerialize = new("UPilot.ConsoleCapture.Serialize");
        private static readonly Unity.Profiling.ProfilerMarker ProfileCaptureAppend = new("UPilot.ConsoleCapture.File.Append");
        private static readonly Unity.Profiling.ProfilerMarker ProfileCaptureIndex = new("UPilot.ConsoleCapture.Index.Update");
        private static readonly Unity.Profiling.ProfilerMarker ProfileCaptureManifest = new("UPilot.ConsoleCapture.Manifest.Write");

#if UNITY_EDITOR_WIN
        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCounters
        {
            public uint cb;
            public uint pageFaultCount;
            public UIntPtr peakWorkingSetSize;
            public UIntPtr workingSetSize;
            public UIntPtr quotaPeakPagedPoolUsage;
            public UIntPtr quotaPagedPoolUsage;
            public UIntPtr quotaPeakNonPagedPoolUsage;
            public UIntPtr quotaNonPagedPoolUsage;
            public UIntPtr pagefileUsage;
            public UIntPtr peakPagefileUsage;
        }

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetProcessMemoryInfo(
            IntPtr process,
            out ProcessMemoryCounters counters,
            uint size);
#endif

        private const string CaptureRootRelative = UPilotOutputPaths.ConsoleCaptures;
        private const string ActiveDirectorySessionKey = "UPilot.ConsoleCapture.ActiveDirectory";
        private const string CleanupTokenSessionKey = "UPilot.ConsoleCapture.CleanupToken";
        private const string CleanupTargetsSessionKey = "UPilot.ConsoleCapture.CleanupTargets";
        private const string SessionIndexFileName = UPilotOutputPaths.Files.ConsoleSessionIndex;
        private const string SparseIndexFileName = UPilotOutputPaths.Files.ConsoleIndex;
        private const int SparseIndexStride = 128;
        private const long CompactSparseIndexMinimumBytes = 256 * 1024;
        private const int MaxPendingRecords = 10000;
        private const int MaxIndexedCustomSessions = 1000;

        private sealed class ActiveCapture
        {
            public ConsoleCaptureManifest Manifest;
            public FlowUnityLogWriter Writer; public Task<ConsoleCaptureResult> Stop; public bool Reported, ErrorQueued;
            public readonly Queue<ConsoleCaptureRecord> Pending = new();
            public double LastFlushTime;
        }

        internal sealed class ConsoleCaptureReadPreparation
        {
            public ConsoleCaptureManifest Manifest;
            public string Error;
            public int BufferedRecordCount;
        }

        private sealed class ConsoleCaptureLiteralScanResult
        {
            public readonly List<ConsoleCaptureRecord> Matches = new();
            public long TotalMatches;
            public long ScannedCount;
            public long ScannedFrom = -1;
            public long ScannedTo = -1;
        }

        private static readonly object CaptureLock = new();
        private static ActiveCapture s_active;
        private static bool s_logSubscribed;
        private static bool s_updateSubscribed;
        private static volatile bool s_isPlaying;
        private static readonly UTF8Encoding Utf8NoBom = new(false);

        private readonly UPilotBridge _bridge;

        // This is a point-in-time cursor, not proof that every prior record was flushed.
        // Consumers use it only to bound a related Console query.
        internal static bool TryGetActiveSequenceBoundary(out string sessionId, out long nextSequence)
        {
            lock (CaptureLock)
            {
                if (s_active == null || s_active.Manifest == null || !s_active.Manifest.active)
                {
                    sessionId = string.Empty;
                    nextSequence = -1;
                    return false;
                }

                sessionId = s_active.Manifest.sessionId ?? string.Empty;
                nextSequence = s_active.Manifest.nextSequence;
                return !string.IsNullOrEmpty(sessionId) && nextSequence >= 0;
            }
        }

        public UPilotConsoleCaptureService(UPilotBridge bridge)
        {
            _bridge = bridge;
            TryRecoverActiveSession();
            UPilotOutputMaintenance.AdditionalProtectedPaths -= ProtectedOutputPaths;
            UPilotOutputMaintenance.AdditionalProtectedPaths += ProtectedOutputPaths;
            Flow.UPilotConsoleCaptureApi.Bind(this);
        }

        private static string[] ProtectedOutputPaths()
        {
            string activeDirectory;
            lock (CaptureLock) activeDirectory = s_active?.Manifest?.directory;
            if (!string.IsNullOrEmpty(activeDirectory)) return new[] { activeDirectory };
            // A recovery pointer whose owner has not been established still retains evidence.
            string pendingDirectory = SessionState.GetString(ProjectSessionKey(ActiveDirectorySessionKey), string.Empty);
            return string.IsNullOrEmpty(pendingDirectory) ? Array.Empty<string>() : new[] { pendingDirectory };
        }

        public void RegisterCommands()
        {
            _bridge.Router.Register("console.capture.start", HandleStartAsync);
            _bridge.Router.Register("console.capture.status", HandleStatusAsync);
            _bridge.Router.Register("console.capture.read", HandleReadAsync);
            _bridge.Router.Register("console.capture.stop", HandleStopAsync);
            _bridge.Router.Register("console.capture.list", HandleListAsync);
            _bridge.Router.Register(new CommandDescriptor("console.capture.observe", category: "maintenance",
                idempotent: true, destructive: false), HandleObserveAsync);
            _bridge.Router.Register("console.capture.cleanup", HandleCleanupAsync);
        }

        private static void EnsureSubscriptions()
        {
            bool active;
            lock (CaptureLock) active = s_active?.Manifest.active == true || s_active?.Writer != null;
            if (!active)
            {
                RemoveSubscriptions();
                return;
            }
            if (s_logSubscribed && s_updateSubscribed) return;
            s_isPlaying = Application.isPlaying;
            if (!s_logSubscribed)
            {
                s_logSubscribed = true;
                if (JournalObserver == null) Application.logMessageReceivedThreaded += OnLogMessageReceived;
            }

            // Pending records live only in this managed domain. Persist them before
            // Unity unloads it; recovery keeps the same manifest, owner and sequence.
            AssemblyReloadEvents.beforeAssemblyReload -= FlushBeforeAssemblyReload;
            AssemblyReloadEvents.beforeAssemblyReload += FlushBeforeAssemblyReload;
            EditorApplication.quitting -= FlushBeforeAssemblyReload;
            EditorApplication.quitting += FlushBeforeAssemblyReload;

            if (!s_updateSubscribed)
            {
                s_updateSubscribed = true;
                EditorApplication.update -= FlushOnEditorUpdate;
                EditorApplication.update += FlushOnEditorUpdate;
            }
        }

        private static void RemoveSubscriptions()
        {
            if (JournalObserver == null) Application.logMessageReceivedThreaded -= OnLogMessageReceived;
            EditorApplication.update -= FlushOnEditorUpdate;
            AssemblyReloadEvents.beforeAssemblyReload -= FlushBeforeAssemblyReload;
            EditorApplication.quitting -= FlushBeforeAssemblyReload;
            s_logSubscribed = false;
            s_updateSubscribed = false;
        }

        private static void FlushBeforeAssemblyReload()
        {
            try { if (s_active?.Writer != null) ReloadFlow(s_active); else FlushActiveCapture(true); }
            catch (Exception ex)
            {
                // A failed manifest write must not prevent other Reload handlers.
                // Do not log into the Capture we are flushing, stop it, or retry.
                lock (CaptureLock)
                {
                    if (s_active != null)
                        s_active.Manifest.lastError = "Reload flush failed: " + ex.GetType().Name;
                }
            }
            finally { RemoveSubscriptions(); }
        }

        internal delegate void ConsoleJournalObserver(string message, string stack, LogType type, string owner, Task<(long,long)> location);
        private static ConsoleJournalObserver JournalObserver;
        internal static void BindJournal(ConsoleJournalObserver observer)
        {
            // One Unity event dispatch supplies both the raw record and its exact diagnostic reference.
            if (JournalObserver == null && !s_logSubscribed) Application.logMessageReceivedThreaded += OnLogMessageReceived;
            JournalObserver = observer;
        }
        private static void OnLogMessageReceived(string condition, string stackTrace, LogType logType)
        {
            bool error = logType == LogType.Error || logType == LogType.Exception || logType == LogType.Assert;
            CaptureEvent(condition,stackTrace,logType,error && JournalObserver != null,out var owner,out var location);
            if (error) JournalObserver?.Invoke(condition,stackTrace,logType,owner,location);
        }
        private static void CaptureEvent(string condition, string stackTrace, LogType logType, bool locate, out string owner, out Task<(long,long)> location)
        {
            owner=null; location=null;
            lock (CaptureLock)
            {
                if (s_active == null || !s_active.Manifest.active)
                    return;

                if (s_active.Manifest.excludeUPilot && UPilotConsoleService.IsUPilotOwnedLog(condition, stackTrace))
                {
                    s_active.Manifest.excludedUPilotCount++;
                    return;
                }

                var manifest = s_active.Manifest;
                string source = Logger.CaptureDiagnosticSource(condition, logType);
                // Don't let an observation of reading this stream become an event in the stream it
                // describes. Identical text from a business log has no trusted emission provenance.
                if (s_active.Writer != null && source == Logger.ServiceObservationSource &&
                    condition.StartsWith(Logger.CaptureReadPrefix, StringComparison.Ordinal))
                { manifest.excludedUPilotCount++; return; }
                var record = new ConsoleCaptureRecord
                {
                    sequence = manifest.nextSequence++,
                    timestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    logType = LogTypeToString(logType),
                    message = condition ?? string.Empty,
                    diagnosticSource = source,
                    stackTrace = manifest.includeStackTrace ? stackTrace ?? string.Empty : string.Empty,
                    isPlaying = s_isPlaying,
                    threadId = Thread.CurrentThread.ManagedThreadId,
                };

                manifest.totalCount++;
                IncrementTypeCount(manifest, record.logType);
                if (s_active.Writer != null) { owner=manifest.ownerId; if (!s_active.Writer.Offer(record, MaxPendingRecords,locate,out location)) manifest.droppedCount++; return; }
                if (s_active.Pending.Count >= MaxPendingRecords)
                {
                    manifest.droppedCount++;
                    return;
                }

                s_active.Pending.Enqueue(record);
            }
        }

        private static void FlushOnEditorUpdate()
        {
            s_isPlaying = Application.isPlaying;
            ActiveCapture active;
            lock (CaptureLock)
            {
                active = s_active;
                if (active?.Writer != null)
                {
                    if (active.Writer.Error != null) { active.Manifest.lastError = active.Writer.Error.GetType().Name; if (!active.ErrorQueued) { active.ErrorQueued=true; EditorApplication.delayCall += () => ReportFlowError(active, active.Writer.Error); } return; }
                    if (active.Manifest.active && active.Writer.Pending > 0 && (active.Writer.Pending >= 100 || EditorApplication.timeSinceStartup - active.LastFlushTime >= active.Manifest.flushIntervalMs / 1000d))
                    { active.LastFlushTime = EditorApplication.timeSinceStartup; _ = active.Writer.Flush(active.Manifest.nextSequence); }
                    return;
                }
                if (active == null || !active.Manifest.active || active.Pending.Count == 0)
                    return;

                double intervalSec = Math.Max(0.1d, active.Manifest.flushIntervalMs / 1000d);
                if (active.Pending.Count < 100 && EditorApplication.timeSinceStartup - active.LastFlushTime < intervalSec)
                    return;
            }

            FlushActiveCapture(false);
        }

        private async Task HandleStartAsync(string id, string json, CancellationToken token)
        {
            var message = JsonUtility.FromJson<ConsoleCaptureStartMessage>(json);
            var payload = message?.payload ?? new ConsoleCaptureStartPayload();
            var tcs = new TaskCompletionSource<ConsoleCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try { tcs.TrySetResult(StartCapture(payload, "MCP")); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            await SendResultOrError(id, "console.capture.start", tcs.Task, token);
        }

        private async Task HandleStatusAsync(string id, string json, CancellationToken token)
        {
            var message = JsonUtility.FromJson<ConsoleCaptureSessionMessage>(json);
            var payload = message?.payload ?? new ConsoleCaptureSessionPayload();
            var tcs = new TaskCompletionSource<ConsoleCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try { tcs.TrySetResult(GetStatus(payload.sessionId)); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            await SendResultOrError(id, "console.capture.status", tcs.Task, token);
        }

        private async Task HandleReadAsync(string id, string json, CancellationToken token)
        {
            var message = JsonUtility.FromJson<ConsoleCaptureReadMessage>(json);
            var payload = message?.payload ?? new ConsoleCaptureReadPayload();
            var preparationTcs = new TaskCompletionSource<ConsoleCaptureReadPreparation>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try { preparationTcs.TrySetResult(PrepareReadCapture(payload)); }
                catch (Exception ex) { preparationTcs.TrySetException(ex); }
            });

            try
            {
                var preparation = await preparationTcs.Task.ConfigureAwait(false);
                if (!string.IsNullOrEmpty(preparation.Error))
                {
                    await _bridge.SendResultAsync(
                        id,
                        "console.capture.read",
                        new ConsoleCaptureReadResult
                        {
                            ok = false,
                            action = "ReadCapture",
                            error = preparation.Error,
                            sessionId = payload.sessionId ?? string.Empty,
                        },
                        token);
                    return;
                }

                // File IO and JSON parsing must not run inside EditorApplication.update.
                var result = await Task.Run(
                    () => ReadCaptureFiles(preparation.Manifest, payload, token),
                    token).ConfigureAwait(false);
                result.bufferedRecordCount = preparation.BufferedRecordCount;
                result.diskSnapshotNextSequence = preparation.Manifest.artifactLayoutVersion == 4 ? preparation.Manifest.committedNext : preparation.Manifest.nextSequence;
                await _bridge.SendResultAsync(id, "console.capture.read", result, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(
                    id,
                    "INTERNAL_ERROR",
                    $"Console Capture 操作失败：{ex.Message}",
                    token,
                    "console.capture.read", errorDetail: null, exception: ex);
            }
        }

        private async Task HandleStopAsync(string id, string json, CancellationToken token)
        {
            var message = JsonUtility.FromJson<ConsoleCaptureSessionMessage>(json);
            var payload = message?.payload ?? new ConsoleCaptureSessionPayload();
            var tcs = new TaskCompletionSource<ConsoleCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try { var pending = AwaitFlowStop(StopCapture(payload.sessionId, payload.ownerToken, payload.forceStop));
                    _ = CompleteStop(pending, tcs); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            await SendResultOrError(id, "console.capture.stop", tcs.Task, token);
        }

        private static async Task CompleteStop(Task<ConsoleCaptureResult> pending, TaskCompletionSource<ConsoleCaptureResult> result)
        { try { result.TrySetResult(await pending); } catch (Exception e) { result.TrySetException(e); } }

        private async Task HandleListAsync(string id, string json, CancellationToken token)
        {
            var message = JsonUtility.FromJson<ConsoleCaptureListMessage>(json);
            var payload = message?.payload ?? new ConsoleCaptureListPayload();
            var tcs = new TaskCompletionSource<ConsoleCaptureListResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try { tcs.TrySetResult(ListCaptures(payload)); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            await SendResultOrError(id, "console.capture.list", tcs.Task, token);
        }

        private async Task HandleObserveAsync(string id, string json, CancellationToken token)
        {
            var payload = JsonUtility.FromJson<ConsoleCaptureListMessage>(json)?.payload ?? new ConsoleCaptureListPayload();
            var tcs = new TaskCompletionSource<ConsoleCaptureListResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try { tcs.TrySetResult(ListCaptures(payload, false)); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            await SendResultOrError(id, "console.capture.observe", tcs.Task, token);
        }

        private async Task HandleCleanupAsync(string id, string json, CancellationToken token)
        {
            var message = JsonUtility.FromJson<ConsoleCaptureCleanupMessage>(json);
            var payload = message?.payload ?? new ConsoleCaptureCleanupPayload();
            var tcs = new TaskCompletionSource<ConsoleCaptureCleanupResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try { tcs.TrySetResult(CleanupCaptures(payload)); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            await SendResultOrError(id, "console.capture.cleanup", tcs.Task, token);
        }

        private async Task SendResultOrError<T>(string id, string command, Task<T> task, CancellationToken token)
        {
            try { await _bridge.SendResultAsync(id, command, await task, token); }
            catch (Exception ex) { await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"Console Capture 操作失败：{ex.Message}", token, command, errorDetail: null, exception: ex); }
        }

        internal static ConsoleCaptureResult StartCapture(ConsoleCaptureStartPayload payload, string source = "")
        {
            TryRecoverActiveSession();
            lock (CaptureLock)
            {
                if (s_active != null && (s_active.Manifest.active || s_active.Writer != null))
                {
                    if (s_active.Manifest.active && !string.IsNullOrEmpty(payload.requestKey)
                        && string.Equals(s_active.Manifest.requestKey, payload.requestKey, StringComparison.Ordinal))
                    {
                        return CaptureStartRequestMatches(s_active.Manifest, payload)
                            ? Result(true, "StartCapture", string.Empty, CloneManifest(s_active.Manifest))
                            : Result(false, "StartCapture", "requestKey 已绑定到不同的采集请求", CloneManifest(s_active.Manifest));
                    }
                    var occupied = Result(false, "StartCapture", "已有日志采集会话正在运行", CloneManifest(s_active.Manifest));
                    occupied.errorCode = ConsoleCaptureResult.Occupied; // No effects on either session.
                    return occupied;
                }
            }

            string projectRoot = GetProjectRoot();
            string title = SanitizeName(string.IsNullOrWhiteSpace(payload.title) ? "UnityConsole" : payload.title.Trim());
            string sessionId = "console_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string directory = string.IsNullOrWhiteSpace(payload.path)
                ? Path.Combine(projectRoot, CaptureRootRelative, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff") + "_" + title)
                : ResolveDirectory(payload.path, projectRoot);
            if (payload.appendSessionDirectory) directory = Path.Combine(directory, sessionId);
            directory = Path.GetFullPath(directory);
            if (!payload.allowOutsideProject && !IsPathInside(directory, projectRoot))
                return Result(false, "StartCapture", "日志目录必须位于当前 Unity 工程内", null);

            if (!payload.runText) Directory.CreateDirectory(directory);
            var manifest = new ConsoleCaptureManifest
            {
                sessionId = sessionId,
                title = title,
                ownerId = payload.ownerId ?? string.Empty, captureSource = source,
                ownerTokenSha256 = string.IsNullOrEmpty(payload.ownerToken) ? string.Empty : ComputeTextSha256(payload.ownerToken),
                requestKey = payload.requestKey ?? string.Empty,
                directory = directory,
                jsonlPath = Path.Combine(directory, UPilotOutputPaths.Files.ConsoleLog),
                manifestPath = Path.Combine(directory, UPilotOutputPaths.Files.ConsoleSession),
                summaryPath = Path.Combine(directory, payload.compactFlowArtifacts ? UPilotOutputPaths.Files.ConsoleSession : UPilotOutputPaths.Files.Summary),
                artifactLayoutVersion = !payload.compactFlowArtifacts ? 0 : payload.omitEmptySegment ? ConsoleCaptureManifest.SparseArtifactLayout : ConsoleCaptureManifest.CompactArtifactLayout,
                segmentCount = payload.compactFlowArtifacts && payload.omitEmptySegment ? 0 : 1,
                active = true,
                includeStackTrace = payload.includeStackTrace,
                excludeUPilot = payload.excludeUPilot,
                flushIntervalMs = Math.Max(100, Math.Min(payload.flushIntervalMs, 60000)),
                maxFileBytes = Math.Max(1024L * 1024L, payload.maxFileBytes),
                startedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };

            if (payload.runText) return StartFlow(manifest, payload.diagnosticWriterSeal, payload.scopedFlowPolicy);
            if (File.Exists(manifest.manifestPath) || File.Exists(manifest.summaryPath))
                return Result(false, "StartCapture", "日志目录已包含采集会话产物", null);
            // Legacy contracts own a first segment even when empty. Layout 3 creates it on the first write.
            try
            {
                if (manifest.segmentCount != 0)
                    using (new FileStream(manifest.jsonlPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
                else if (GetSegmentFiles(directory).Any()) throw new IOException("CAPTURE_SEGMENT_ALREADY_EXISTS");
                try { WriteManifest(manifest); }
                catch
                {
                    if (manifest.segmentCount != 0) File.Delete(manifest.jsonlPath);
                    throw;
                }
            }
            catch (IOException ex) { return Result(false, "StartCapture", ex.Message, null); }
            catch (UnauthorizedAccessException ex) { return Result(false, "StartCapture", ex.Message, null); }
            lock (CaptureLock)
            {
                s_active = new ActiveCapture { Manifest = manifest, LastFlushTime = EditorApplication.timeSinceStartup };
            }
            EnsureSubscriptions();
            SessionState.SetString(ProjectSessionKey(ActiveDirectorySessionKey), directory);
            RegisterCustomSession(manifest);
            if (payload.clearUnityConsole)
                ClearUnityConsole();
            return Result(true, "StartCapture", string.Empty, CloneManifest(manifest));
        }

        internal static ConsoleCaptureResult GetStatus(string sessionId)
        {
            TryRecoverActiveSession();
            lock (CaptureLock)
            {
                if (s_active != null && (string.IsNullOrEmpty(sessionId) || s_active.Manifest.sessionId == sessionId))
                    {
                        var copy=CloneManifest(s_active.Manifest); if (s_active.Writer != null) ApplyPosition(copy,s_active.Writer.Committed);
                        return Result(true,"GetCaptureStatus",string.Empty,copy);
                    }
            }

            var manifest = LoadManifestBySessionId(sessionId);
            return manifest != null
                ? Result(true, "GetCaptureStatus", string.Empty, manifest)
                : Result(false, "GetCaptureStatus", "未找到日志采集会话: " + (sessionId ?? string.Empty), null);
        }

        internal static ConsoleCaptureReadPreparation PrepareReadCapture(ConsoleCaptureReadPayload payload)
        {
            TryRecoverActiveSession();
            var manifest = ResolveManifest(payload.sessionId);
            if (manifest == null)
                return new ConsoleCaptureReadPreparation { Error = "未找到日志采集会话" };

            int buffered = 0;
            lock (CaptureLock)
            {
                if (s_active != null && s_active.Manifest.sessionId == manifest.sessionId)
                {
                    if (s_active.Writer?.Error != null) manifest.lastError = s_active.Writer.Error.GetType().Name;
                    if (s_active.Writer != null)
                    { s_active.Writer.Snapshot(manifest); return new ConsoleCaptureReadPreparation { Manifest=manifest, BufferedRecordCount=s_active.Writer.Pending }; }
                    buffered = s_active.Pending.Count;
                    if (buffered > 0)
                        manifest.nextSequence = s_active.Pending.Peek().sequence;
                }
            }
            return new ConsoleCaptureReadPreparation
            {
                Manifest = manifest,
                BufferedRecordCount = buffered,
            };
        }

        internal static ConsoleCaptureReadResult ReadCaptureFiles(
            ConsoleCaptureManifest manifest,
            ConsoleCaptureReadPayload payload,
            CancellationToken token)
        {
            try
            {
                return ReadCaptureFilesCore(manifest, payload, token);
            }
            catch (IOException ex) when (manifest.artifactLayoutVersion != 4 && (ex is FileNotFoundException || ex is DirectoryNotFoundException))
            {
                // A required segment can disappear after the initial check, while
                // indexing or opening the next file. Do not leak a partial page.
                // If the gap is no longer observable, preserve the original error.
                var missing = CheckRequiredReadSegments(manifest, token);
                if (missing == null) throw;
                return missing;
            }
        }

        private static ConsoleCaptureReadResult ReadCaptureFilesCore(
            ConsoleCaptureManifest manifest,
            ConsoleCaptureReadPayload payload,
            CancellationToken token)
        {
            if (manifest.artifactLayoutVersion == 4) return ReadFlowDisk(manifest, payload, token);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            long managedMemoryBeforeBytes = GC.GetTotalMemory(false);
            long processWorkingSetBeforeBytes = ReadProcessWorkingSetBytes(out string processWorkingSetSourceBefore);
            int count = Math.Max(1, Math.Min(payload.count, 5000));
            var matches = new List<ConsoleCaptureRecord>(count);
            var newestMatches = payload.newestFirst
                ? new Queue<ConsoleCaptureRecord>(count)
                : null;
            var cursor = DecodeReadCursor(payload.continuationToken);
            if (cursor != null && cursor.version == 1)
            {
                payload.logType = cursor.logType;
                payload.includeStackTrace = cursor.includeStackTrace;
                payload.contains = cursor.contains;
                payload.containsAll = cursor.containsAll;
                payload.regex = cursor.regex;
                payload.newestFirst = cursor.newestFirst;
            }
            string queryHash = ComputeReadQueryHash(payload);
            long requestedFrom = payload.fromSequence >= 0
                ? payload.fromSequence
                : Math.Max(0, payload.afterSequence + 1);
            long requestedTo = payload.toSequence >= 0
                ? payload.toSequence
                : Math.Max(-1, manifest.nextSequence - 1);
            if (cursor != null && (cursor.sessionId != manifest.sessionId
                || cursor.queryHash != queryHash
                || cursor.newestFirst != payload.newestFirst))
            {
                return new ConsoleCaptureReadResult
                {
                    ok = false,
                    action = "ReadCapture",
                    error = "continuationToken 与当前会话、筛选条件或排序方式不匹配",
                    sessionId = manifest.sessionId,
                };
            }

            long rangeFrom = cursor?.rangeFromSequence ?? requestedFrom;
            long snapshotTo = cursor?.snapshotToSequence ?? requestedTo;
            if (snapshotTo < rangeFrom)
                snapshotTo = rangeFrom - 1;
            long pageBoundary = cursor?.nextBoundarySequence
                ?? (payload.newestFirst ? snapshotTo : rangeFrom);
            long scanFrom = payload.newestFirst ? rangeFrom : Math.Max(rangeFrom, pageBoundary);
            long scanTo = payload.newestFirst ? Math.Min(snapshotTo, pageBoundary) : snapshotTo;
            long totalMatches = cursor?.totalMatchCount ?? 0;
            long scannedCount = 0;
            long scannedFrom = -1;
            long scannedTo = -1;
            bool countAllMatches = cursor == null;

            var segmentFailure = CheckRequiredReadSegments(manifest, token);
            if (segmentFailure != null) return segmentFailure;

            string indexPath = Path.Combine(manifest.directory, SparseIndexFileName);
            bool indexCreated = false;
            ConsoleCaptureSparseIndex sparseIndex = !manifest.UsesCompactArtifacts || manifest.segmentCount > 1
                || manifest.fileBytes >= CompactSparseIndexMinimumBytes
                ? LoadOrBuildSparseIndex(manifest.directory, token, out indexCreated) : null;
            Regex compiledRegex = CompileReadRegex(payload.regex);
            string[] rawLineNeedles = GetRawLinePrefilterNeedles(payload);

            if (rawLineNeedles != null && !payload.newestFirst)
            {
                ConsoleCaptureLiteralScanResult fastScan = ScanLiteralRegexFiles(
                    manifest.directory,
                    sparseIndex,
                    scanFrom,
                    scanTo,
                    count,
                    countAllMatches,
                    cursor != null,
                    payload,
                    compiledRegex,
                    rawLineNeedles,
                    token);
                matches = fastScan.Matches;
                scannedCount = fastScan.ScannedCount;
                scannedFrom = fastScan.ScannedFrom;
                scannedTo = fastScan.ScannedTo;
                if (countAllMatches) totalMatches = fastScan.TotalMatches;
            }
            else foreach (string file in GetSegmentFiles(manifest.directory))
            {
                var segmentIndex = sparseIndex?.segments?.FirstOrDefault(item =>
                    string.Equals(item.fileName, Path.GetFileName(file), StringComparison.OrdinalIgnoreCase));
                if (segmentIndex != null && (segmentIndex.lastSequence < scanFrom || segmentIndex.firstSequence > scanTo))
                    continue;

                long offset = FindReadOffset(segmentIndex, scanFrom);
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.SequentialScan);
                if (offset > 0) stream.Seek(offset, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, Encoding.UTF8, true, 64 * 1024, false);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (!TryExtractSequence(line, out long sequence)) continue;
                    if (sequence < scanFrom) continue;
                    if (sequence > scanTo) break;
                    scannedCount++;
                    if (scannedFrom < 0) scannedFrom = sequence;
                    scannedTo = sequence;
                    if (rawLineNeedles != null && !RawLineContainsAny(line, rawLineNeedles)) continue;
                    ConsoleCaptureRecord record;
                    try { record = JsonUtility.FromJson<ConsoleCaptureRecord>(line); }
                    catch { continue; }
                    if (record == null) continue;
                    if (!Matches(record, payload, compiledRegex)) continue;
                    if (countAllMatches)
                        totalMatches = totalMatches == long.MaxValue ? long.MaxValue : totalMatches + 1;
                    if (!payload.includeStackTrace) record.stackTrace = string.Empty;
                    if (payload.newestFirst)
                    {
                        if (newestMatches.Count >= count) newestMatches.Dequeue();
                        newestMatches.Enqueue(record);
                    }
                    else if (matches.Count < count)
                    {
                        matches.Add(record);
                    }
                    if (cursor != null && !payload.newestFirst && matches.Count >= count)
                        break;
                }
                if (cursor != null && !payload.newestFirst && matches.Count >= count)
                    break;
            }

            if (payload.newestFirst)
            {
                matches = newestMatches.ToList();
                matches.Reverse();
            }

            // A segment may disappear while scanning. Never publish a complete page
            // (or a continuation token) when the recorded Capture is incomplete.
            segmentFailure = CheckRequiredReadSegments(manifest, token);
            if (segmentFailure != null) return segmentFailure;

            long consumedMatches = (cursor?.consumedMatchCount ?? 0) + matches.Count;
            bool hasMore = consumedMatches < totalMatches;
            long nextBoundary = payload.newestFirst
                ? (matches.Count > 0 ? matches.Min(item => item.sequence) - 1 : rangeFrom - 1)
                : (matches.Count > 0 ? matches.Max(item => item.sequence) + 1 : snapshotTo + 1);
            string continuationToken = hasMore
                ? EncodeReadCursor(new ConsoleCaptureReadCursor
                {
                    sessionId = manifest.sessionId,
                    queryHash = queryHash,
                    rangeFromSequence = rangeFrom,
                    snapshotToSequence = snapshotTo,
                    nextBoundarySequence = nextBoundary,
                    totalMatchCount = totalMatches,
                    consumedMatchCount = consumedMatches,
                    newestFirst = payload.newestFirst,
                    logType = payload.logType,
                    includeStackTrace = payload.includeStackTrace,
                    contains = payload.contains,
                    containsAll = payload.containsAll,
                    regex = payload.regex,
                })
                : string.Empty;
            long nextSequence = matches.Count > 0
                ? matches.Max(item => item.sequence)
                : (scannedCount > 0 ? scannedTo : payload.afterSequence);
            stopwatch.Stop();
            long managedMemoryAfterBytes = GC.GetTotalMemory(false);
            long processWorkingSetAfterBytes = ReadProcessWorkingSetBytes(out string processWorkingSetSourceAfter);
            return new ConsoleCaptureReadResult
            {
                ok = true,
                action = "ReadCapture",
                sessionId = manifest.sessionId,
                logs = matches,
                afterSequence = payload.afterSequence,
                nextSequence = nextSequence,
                matchedCount = totalMatches > int.MaxValue ? int.MaxValue : (int)totalMatches,
                returnedCount = matches.Count,
                totalMatchCount = totalMatches,
                truncated = hasMore,
                continuationToken = continuationToken,
                effectiveFromSequence = rangeFrom,
                effectiveToSequence = snapshotTo,
                scannedFromSequence = scannedFrom,
                scannedToSequence = scannedTo,
                scannedCount = scannedCount,
                scanComplete = true,
                elapsedMs = stopwatch.Elapsed.TotalMilliseconds,
                managedMemoryBeforeBytes = managedMemoryBeforeBytes,
                managedMemoryAfterBytes = managedMemoryAfterBytes,
                managedMemoryDeltaBytes = managedMemoryAfterBytes - managedMemoryBeforeBytes,
                processWorkingSetBeforeBytes = processWorkingSetBeforeBytes,
                processWorkingSetAfterBytes = processWorkingSetAfterBytes,
                processWorkingSetDeltaBytes = processWorkingSetAfterBytes - processWorkingSetBeforeBytes,
                processWorkingSetSource = processWorkingSetSourceBefore == processWorkingSetSourceAfter
                    ? processWorkingSetSourceBefore
                    : processWorkingSetSourceBefore + "->" + processWorkingSetSourceAfter,
                indexPath = indexPath,
                indexUsed = sparseIndex != null,
                indexCreated = indexCreated,
                indexStatus = indexCreated ? "created" : (sparseIndex != null ? "used" : "unavailable"),
                effectiveQuery = new ConsoleCaptureEffectiveQuery
                {
                    fromSequence = rangeFrom,
                    toSequence = snapshotTo,
                    logType = payload.logType ?? string.Empty,
                    includeStackTrace = payload.includeStackTrace,
                    contains = payload.contains ?? Array.Empty<string>(),
                    containsAll = payload.containsAll,
                    regex = payload.regex ?? string.Empty,
                    newestFirst = payload.newestFirst,
                    count = count,
                },
                matchedFields = BuildMatchedQueryFields(payload),
                ignoredArguments = Array.Empty<string>(),
            };
        }

        private static long ReadProcessWorkingSetBytes(out string source)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                process.Refresh();
                long bytes = process.WorkingSet64;
                if (bytes > 0)
                {
                    source = "System.Diagnostics.Process.WorkingSet64";
                    return bytes;
                }

#if UNITY_EDITOR_WIN
                var counters = new ProcessMemoryCounters
                {
                    cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>(),
                };
                if (GetProcessMemoryInfo(process.Handle, out counters, counters.cb))
                {
                    ulong nativeBytes = counters.workingSetSize.ToUInt64();
                    if (nativeBytes > 0 && nativeBytes <= long.MaxValue)
                    {
                        source = "Windows.GetProcessMemoryInfo.WorkingSetSize";
                        return (long)nativeBytes;
                    }
                }
#endif

                long privateBytes = process.PrivateMemorySize64;
                if (privateBytes > 0)
                {
                    source = "System.Diagnostics.Process.PrivateMemorySize64Fallback";
                    return privateBytes;
                }
            }
            catch
            {
                // Fall through to the thread-safe managed heap counter.
            }

            source = "GC.GetTotalMemory";
            return Math.Max(1, GC.GetTotalMemory(false));
        }

        private static string[] BuildMatchedQueryFields(ConsoleCaptureReadPayload payload)
        {
            var fields = new List<string>();
            if (!string.IsNullOrWhiteSpace(payload.logType)) fields.Add("logType");
            if (payload.contains != null && payload.contains.Length > 0) fields.Add("contains");
            if (!string.IsNullOrWhiteSpace(payload.regex)) fields.Add("regex");
            if (payload.fromSequence >= 0 || payload.afterSequence >= 0) fields.Add("fromSequence");
            if (payload.toSequence >= 0) fields.Add("toSequence");
            return fields.ToArray();
        }

        internal static ConsoleCaptureManifest ObserveRunnerCapture()
        {
            // Same strict live inventory as console.capture.observe; a failed recovery is not "free".
            return ListCaptures(new ConsoleCaptureListPayload { activeOnly = true }, recover: false).sessions.SingleOrDefault();
        }

        internal static ConsoleCaptureResult StopFromRunner(string project, string sessionId, string operation, string selection)
        {
            if (string.IsNullOrWhiteSpace(operation) || string.IsNullOrWhiteSpace(selection) || project != UPilotProjectConfig.ProjectRoot)
                throw new InvalidOperationException("FLOW_CAPTURE_PREEMPT_IDENTITY_INVALID");
            var settings = UPilotUserSettings.Load(out var error);
            RequireRunnerStopAuthorization(string.IsNullOrEmpty(error) && UPilotProjectConfig.Current.safety?.writeAccessApproved == true, settings.agentAuthorization);
            return StopCapture(sessionId, null, true, operation, selection);
        }

        internal static void RequireRunnerStopAuthorization(bool writeAllowed, UPilotAutomationAuthorizationConfig grants)
        {
            if (!writeAllowed || !UPilotAutomationAuthorizationCatalog.Has(grants, "captureForceStop"))
                throw new InvalidOperationException("FLOW_CAPTURE_PREEMPT_DENIED：请检查项目写权限及 captureForceStop 授权。未停止采集。");
        }

        internal static ConsoleCaptureResult StopCapture(string sessionId, string ownerToken, bool forceStop) =>
            StopCapture(sessionId, ownerToken, forceStop, null, null);

        private static ConsoleCaptureResult StopCapture(string sessionId, string ownerToken, bool forceStop, string operation, string selection)
        {
            TryRecoverActiveSession();
            if (forceStop && string.IsNullOrEmpty(sessionId))
                return Result(false, "StopCapture", "forceStop 必须指定精确 sessionId", null);
            ActiveCapture active;
            lock (CaptureLock)
            {
                active = s_active;
                if (active != null && !string.IsNullOrEmpty(sessionId) && active.Manifest.sessionId != sessionId)
                    return Result(false, "StopCapture", "活跃会话与 sessionId 不匹配", CloneManifest(active.Manifest));
                if (active != null && !forceStop && !OwnerTokenMatches(active.Manifest, ownerToken))
                    return Result(false, "StopCapture", "采集会话所有权凭据不匹配", CloneManifest(active.Manifest));
                if (operation != null)
                {
                    // Manual consent is live-only. Never adopt/rewrite a historical or replacement session.
                    if (active?.Manifest.active != true || active.Manifest.sessionId != sessionId)
                        return Result(false, "StopCapture", "FLOW_CAPTURE_PREEMPT_TARGET_CHANGED", null);
                    long requestedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (active.Writer != null) AppendRunnerStopRecord(active, operation, selection, requestedAt);
                    active.Manifest.stopDisposition = "manual_preemption";
                    active.Manifest.stopInitiator = "FlowRunner";
                    active.Manifest.stopOperationId = operation;
                    active.Manifest.stopSelection = selection;
                    active.Manifest.stopRequestedAtUtcMs = requestedAt;
                }
                if (active != null)
                {
                    // Intake and its last fence change under the same lock as accepting a record.
                    active.Writer?.CloseOpenMarks(active.Manifest.nextSequence);
                    active.Manifest.active = false;
                }
            }
            // Finalization may fail, but a stopped capture must no longer receive logs or ticks.
            RemoveSubscriptions();
            if (active == null)
            {
                var existing = LoadManifestBySessionId(sessionId);
                if (existing == null)
                    return Result(false, "StopCapture", "当前没有活跃日志采集会话", null);
                if (!forceStop && !OwnerTokenMatches(existing, ownerToken))
                    return Result(false, "StopCapture", "采集会话所有权凭据不匹配", CloneManifest(existing));

                // A service restart or domain reload can lose the SessionState
                // pointer while the persisted manifest still says active.  A
                // successful stop must finalize that historical session too.
                if (existing.active)
                {
                    existing.active = false;
                    existing.finishedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    existing.durationSec = Math.Max(
                        0d,
                        (existing.finishedAtUtcMs - existing.startedAtUtcMs) / 1000d);
                    existing.fileBytes = GetDirectoryLogBytes(existing.directory);
                    existing.sha256 = ComputeCombinedSha256(existing.directory);
                    WriteTerminalMetadata(existing);
                }

                if (existing.artifactLayoutVersion != 4 && string.IsNullOrEmpty(existing.lastError))
                    UPilotOutputMaintenance.Complete("console/" + existing.sessionId, existing.finishedAtUtcMs, new[] { existing.directory });
                return Result(true, "StopCapture", string.Empty, CloneManifest(existing));
            }

            if (active.Writer != null) return BeginFlowStop(active);
            FlushActiveCapture(true);
            lock (CaptureLock)
            {
                active.Manifest.finishedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                active.Manifest.durationSec = Math.Max(0d, (active.Manifest.finishedAtUtcMs - active.Manifest.startedAtUtcMs) / 1000d);
                active.Manifest.fileBytes = GetDirectoryLogBytes(active.Manifest.directory);
                active.Manifest.sha256 = ComputeCombinedSha256(active.Manifest.directory);
                WriteTerminalMetadata(active.Manifest);
                var result = CloneManifest(active.Manifest);
                s_active = null;
                SessionState.EraseString(ProjectSessionKey(ActiveDirectorySessionKey));
                if (string.IsNullOrEmpty(result.lastError))
                    UPilotOutputMaintenance.Complete("console/" + result.sessionId, result.finishedAtUtcMs, new[] { result.directory });
                return Result(true, "StopCapture", string.Empty, result);
            }
        }

        private static ConsoleCaptureListResult ListCaptures(ConsoleCaptureListPayload payload, bool recover = true)
        {
            if (recover) TryRecoverActiveSession();
            else if (!string.IsNullOrEmpty(SessionState.GetString(ProjectSessionKey(ActiveDirectorySessionKey), string.Empty))
                && s_active == null)
                throw new InvalidOperationException("Capture recovery record exists; observation cannot establish the active inventory.");
            // Active observation is a live inventory, not an audit of historical
            // manifests. Missing old/custom artifacts cannot occupy today's queue.
            // The unresolved SessionState guard above still prevents a false empty.
            if (!recover && payload.activeOnly)
            {
                lock (CaptureLock)
                {
                    var active = s_active == null ? new List<ConsoleCaptureManifest>()
                        : new List<ConsoleCaptureManifest> { CloneManifest(s_active.Manifest) };
                    return new ConsoleCaptureListResult
                    {
                        ok = true, action = "ListCaptures", activeCount = active.Count,
                        returnedCount = active.Count, sessions = active,
                    };
                }
            }
            int count = Math.Max(1, Math.Min(payload.count, 200));
            var manifests = recover ? LoadDefaultRootManifests() : LoadDefaultRootManifestsStrict();
            if (!payload.activeOnly) manifests.AddRange(LoadCustomSessionIndex().flowReceipts ?? new List<ConsoleCaptureManifest>());
            if (!recover)
            {
                var index = LoadCustomSessionIndex();
                foreach (var entry in index.sessions)
                {
                    if (entry == null || string.IsNullOrEmpty(entry.directory))
                        throw new InvalidDataException("Capture external index is incomplete.");
                    var manifest = LoadManifest(Path.Combine(entry.directory, UPilotOutputPaths.Files.ConsoleSession));
                    if (manifest == null || manifest.sessionId != entry.sessionId)
                        throw new InvalidDataException("Capture external manifest is missing or mismatched.");
                    if (manifests.All(item => item.sessionId != manifest.sessionId)) manifests.Add(manifest);
                }
            }
            lock (CaptureLock)
            {
                if (s_active != null && manifests.All(item => item.sessionId != s_active.Manifest.sessionId))
                    manifests.Add(CloneManifest(s_active.Manifest));
            }
            var sessions = manifests
                .Where(item => payload.activeOnly ? item.active : payload.includeActive || !item.active)
                .OrderByDescending(item => item.startedAtUtcMs)
                .Take(count)
                .ToList();
            return new ConsoleCaptureListResult
            {
                ok = true,
                action = "ListCaptures",
                activeCount = manifests.Count(item => item.active),
                returnedCount = sessions.Count,
                sessions = sessions,
            };
        }

        internal static ConsoleCaptureManifest ObservePersistedCapture(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return null;
            return LoadManifestBySessionId(sessionId);
        }

        private static List<ConsoleCaptureManifest> LoadDefaultRootManifestsStrict()
        {
            var manifests = new List<ConsoleCaptureManifest>();
            string root = GetDefaultCaptureRoot();
            if (!Directory.Exists(root)) return manifests;
            foreach (string file in Directory.GetFiles(root, UPilotOutputPaths.Files.ConsoleSession, SearchOption.AllDirectories))
            {
                var manifest = LoadManifest(file);
                if (manifest == null || string.IsNullOrEmpty(manifest.sessionId))
                    throw new InvalidDataException("Capture inventory contains an unreadable manifest.");
                manifests.Add(manifest);
            }
            return manifests;
        }

        private static ConsoleCaptureCleanupResult CleanupCaptures(ConsoleCaptureCleanupPayload payload)
        {
            int keepLatest = Math.Max(0, payload.keepLatest);
            int days = payload.olderThanDays == 0 ? UPilotProjectConfig.Current.outputs.retentionDays : payload.olderThanDays;
            long cutoff = new DateTimeOffset(DateTime.Today.AddDays(1 - UPilotOutputPaths.NormalizeRetention(days))).ToUnixTimeMilliseconds();
            string[] protectedPaths = UPilotOutputMaintenance.ProtectionSnapshot()
                .Concat(payload.protectedDirectories ?? Array.Empty<string>()).ToArray();
            string activeId;
            lock (CaptureLock) { activeId = s_active?.Manifest.sessionId; }
            var manifests = LoadDefaultRootManifests().OrderByDescending(item => item.startedAtUtcMs).ToList();
            var targets = manifests.Skip(keepLatest)
                .Where(item => item.sessionId != activeId && !item.active && string.IsNullOrEmpty(item.lastError)
                    && item.finishedAtUtcMs > 0 && item.finishedAtUtcMs < cutoff)
                .Where(item => !protectedPaths.Any(path => UPilotOutputRetention.IsInside(path, item.directory) || UPilotOutputRetention.IsInside(item.directory, path)))
                .Select(item => item.directory)
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            string token = ComputeTextSha256(string.Join("\n", targets.OrderBy(item => item, StringComparer.OrdinalIgnoreCase)));
            long totalBytes = targets.Sum(GetDirectoryBytes);

            if (payload.dryRun)
            {
                SessionState.SetString(ProjectSessionKey(CleanupTokenSessionKey), token);
                SessionState.SetString(ProjectSessionKey(CleanupTargetsSessionKey), string.Join("\n", targets));
                return new ConsoleCaptureCleanupResult
                {
                    ok = true, action = "CleanupCaptures", dryRun = true, confirmToken = token,
                    directories = targets, totalBytes = totalBytes,
                };
            }

            string expectedToken = SessionState.GetString(ProjectSessionKey(CleanupTokenSessionKey), string.Empty);
            string expectedTargets = SessionState.GetString(ProjectSessionKey(CleanupTargetsSessionKey), string.Empty);
            if (string.IsNullOrEmpty(payload.confirmToken) || payload.confirmToken != expectedToken || expectedTargets != string.Join("\n", targets))
            {
                return new ConsoleCaptureCleanupResult
                {
                    ok = false, action = "CleanupCaptures", error = "confirmToken 无效或清理目标已变化，请重新 dryRun",
                    dryRun = false, confirmToken = token, directories = targets, totalBytes = totalBytes,
                };
            }

            int deleted = 0;
            string root = GetDefaultCaptureRoot();
            foreach (string directory in targets)
            {
                string full = Path.GetFullPath(directory);
                if (!IsPathInside(full, root)) continue;
                Directory.Delete(full, true);
                deleted++;
            }
            SessionState.EraseString(ProjectSessionKey(CleanupTokenSessionKey));
            SessionState.EraseString(ProjectSessionKey(CleanupTargetsSessionKey));
            return new ConsoleCaptureCleanupResult
            {
                ok = true, action = "CleanupCaptures", dryRun = false, confirmToken = token,
                directories = targets, totalBytes = totalBytes, deletedCount = deleted,
            };
        }

        internal static void ResetActive()
        {
            var draining = s_active;
            if (draining?.Writer != null)
            {
                lock (CaptureLock) { if (draining.Manifest.active) draining.Manifest.lastError = "FLOW_CAPTURE_INTERRUPTED_BY_RESET"; draining.Manifest.active = false; }
                BeginFlowStop(draining); return; // Keep ownership until the original writer releases its handle.
            }
            ConsoleCaptureManifest manifest;
            lock (CaptureLock)
            {
                manifest = s_active?.Manifest;
                if (manifest != null) manifest.active = false;
                s_active = null;
                SessionState.EraseString(ProjectSessionKey(ActiveDirectorySessionKey));
            }
            RemoveSubscriptions();
            // Best-effort archive is not a prerequisite for releasing the active slot.
            if (manifest != null && manifest.artifactLayoutVersion != 4) WriteManifest(manifest);
        }

        private static void TryRecoverActiveSession()
        {
            try
            {
                lock (CaptureLock)
                {
                    if (s_active != null || RestoreFlow()) return;
                    string directory = SessionState.GetString(ProjectSessionKey(ActiveDirectorySessionKey), string.Empty);
                    if (string.IsNullOrEmpty(directory)) return;
                    string manifestPath = Path.Combine(directory, UPilotOutputPaths.Files.ConsoleSession);
                    var manifest = LoadManifest(manifestPath);
                    if (manifest == null || !manifest.active)
                    {
                        SessionState.EraseString(ProjectSessionKey(ActiveDirectorySessionKey));
                        return;
                    }
                    s_active = new ActiveCapture { Manifest = manifest, LastFlushTime = EditorApplication.timeSinceStartup };
                }
            }
            finally { EnsureSubscriptions(); }
        }

        private static void FlushActiveCapture(bool force)
        {
            ActiveCapture active;
            List<ConsoleCaptureRecord> records;
            lock (CaptureLock)
            {
                active = s_active;
                if (active == null || active.Pending.Count == 0) return;
                if (!force)
                {
                    double intervalSec = Math.Max(0.1d, active.Manifest.flushIntervalMs / 1000d);
                    if (active.Pending.Count < 100 && EditorApplication.timeSinceStartup - active.LastFlushTime < intervalSec) return;
                }
                records = active.Pending.ToList();
                active.Pending.Clear();
            }

            using var profile = ProfileCaptureFlush.Auto();
            try
            {
                StringBuilder builder;
                byte[] bytes;
                using (ProfileCaptureSerialize.Auto())
                {
                    builder = new StringBuilder(records.Count * 256);
                    foreach (ConsoleCaptureRecord record in records)
                        builder.AppendLine(JsonUtility.ToJson(new LegacyConsoleLine(record)));
                    bytes = Utf8NoBom.GetBytes(builder.ToString());
                }
                string path = GetCurrentSegmentPath(active.Manifest);
                long currentBytes = File.Exists(path) ? new FileInfo(path).Length : 0;
                if (currentBytes > 0 && currentBytes + bytes.Length > active.Manifest.maxFileBytes)
                {
                    active.Manifest.segmentCount++;
                    path = GetCurrentSegmentPath(active.Manifest);
                    currentBytes = File.Exists(path) ? new FileInfo(path).Length : 0;
                }
                using (ProfileCaptureAppend.Auto())
                {
                    if (active.Manifest.segmentCount == 0)
                    {
                        using var first = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                        first.Write(bytes, 0, bytes.Length); first.Flush(); active.Manifest.segmentCount = 1;
                    }
                    else File.AppendAllText(path, builder.ToString(), Utf8NoBom);
                }
                if (!active.Manifest.UsesCompactArtifacts)
                    using (ProfileCaptureIndex.Auto()) UpdateSparseIndexAfterAppend(path, records, currentBytes, bytes.Length);
                active.Manifest.jsonlPath = path;
                active.Manifest.fileBytes = GetDirectoryLogBytes(active.Manifest.directory);
                active.Manifest.lastError = string.Empty;
                active.LastFlushTime = EditorApplication.timeSinceStartup;
                WriteManifest(active.Manifest);
            }
            catch (Exception ex)
            {
                lock (CaptureLock)
                {
                    active.Manifest.lastError = ex.Message;
                    active.Manifest.droppedCount += records.Count;
                    WriteManifest(active.Manifest);
                }
            }
        }

        private static void UpdateSparseIndexAfterAppend(
            string file,
            List<ConsoleCaptureRecord> records,
            long startingOffset,
            long appendedBytes)
        {
            if (records == null || records.Count == 0) return;
            string directory = Path.GetDirectoryName(file);
            string indexPath = Path.Combine(directory, SparseIndexFileName);
            ConsoleCaptureSparseIndex index = null;
            try
            {
                if (File.Exists(indexPath))
                    index = JsonUtility.FromJson<ConsoleCaptureSparseIndex>(File.ReadAllText(indexPath, Encoding.UTF8));
            }
            catch { index = null; }
            index ??= new ConsoleCaptureSparseIndex { stride = SparseIndexStride };
            index.segments ??= new List<ConsoleCaptureSparseIndexSegment>();
            string fileName = Path.GetFileName(file);
            var segment = index.segments.FirstOrDefault(item =>
                string.Equals(item.fileName, fileName, StringComparison.OrdinalIgnoreCase));
            if (segment == null && startingOffset > 0 || segment != null && segment.indexedBytes != startingOffset)
            {
                LoadOrBuildSparseIndex(directory, CancellationToken.None, out _);
                return;
            }
            if (segment == null)
            {
                segment = new ConsoleCaptureSparseIndexSegment { fileName = fileName };
                index.segments.RemoveAll(item =>
                    string.Equals(item.fileName, fileName, StringComparison.OrdinalIgnoreCase));
                index.segments.Add(segment);
            }

            long offset = startingOffset;
            long recordIndex = segment.indexedRecordCount;
            int newlineBytes = Utf8NoBom.GetByteCount(Environment.NewLine);
            foreach (ConsoleCaptureRecord record in records)
            {
                if (segment.firstSequence < 0) segment.firstSequence = record.sequence;
                segment.lastSequence = record.sequence;
                if (recordIndex % SparseIndexStride == 0)
                {
                    segment.entries.Add(new ConsoleCaptureSparseIndexEntry
                    {
                        sequence = record.sequence,
                        byteOffset = offset,
                        logType = record.logType,
                    });
                }
                offset += Utf8NoBom.GetByteCount(JsonUtility.ToJson(record)) + newlineBytes;
                recordIndex++;
            }
            segment.indexedBytes = startingOffset + appendedBytes;
            segment.indexedRecordCount = recordIndex;
            index.updatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            File.WriteAllText(indexPath, JsonUtility.ToJson(index), Utf8NoBom);
        }

        private static Regex CompileReadRegex(string pattern)
        {
            return string.IsNullOrWhiteSpace(pattern)
                ? null
                : new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }

        private static bool Matches(ConsoleCaptureRecord record, ConsoleCaptureReadPayload payload, Regex regex)
        {
            if (!string.IsNullOrEmpty(payload.logType) && !string.Equals(record.logType, payload.logType, StringComparison.OrdinalIgnoreCase))
                return false;
            string text = (record.message ?? string.Empty) + "\n" + (record.stackTrace ?? string.Empty);
            if (regex != null && !regex.IsMatch(text)) return false;
            string[] contains = payload.contains ?? Array.Empty<string>();
            if (contains.Length == 0) return true;
            bool any = false;
            foreach (string value in contains)
            {
                if (string.IsNullOrEmpty(value)) continue;
                bool hit = text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
                if (payload.containsAll && !hit) return false;
                if (hit) any = true;
            }
            return payload.containsAll || any;
        }

        private static ConsoleCaptureReadResult CheckRequiredReadSegments(
            ConsoleCaptureManifest manifest,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var files = new HashSet<string>(GetSegmentFiles(manifest.directory), StringComparer.OrdinalIgnoreCase);
            // Stop at the first gap: even a corrupt huge count takes at most
            // files.Count + 1 checks, rather than trusting it as a loop budget.
            if (manifest.artifactLayoutVersion == ConsoleCaptureManifest.SparseArtifactLayout && manifest.segmentCount == 0)
            {
                if (files.Count == 0 && (manifest.active || manifest.EmptyEvidence)) return null;
                return new ConsoleCaptureReadResult { action = "ReadCapture", sessionId = manifest.sessionId, error = "CONSOLE_CAPTURE_EMPTY_UNVERIFIED" };
            }
            int expectedCount = Math.Max(1, manifest.segmentCount);
            for (int index = 0; index < expectedCount; index++)
            {
                token.ThrowIfCancellationRequested();
                string name = index == 0 ? UPilotOutputPaths.Files.ConsoleLog : $"console.{index:000}.jsonl";
                if (files.Contains(Path.Combine(manifest.directory, name))) continue;
                return new ConsoleCaptureReadResult
                {
                    ok = false,
                    action = "ReadCapture",
                    sessionId = manifest.sessionId,
                    error = "CONSOLE_CAPTURE_SEGMENT_MISSING: " + name,
                };
            }
            return null;
        }

        private static ConsoleCaptureSparseIndex LoadOrBuildSparseIndex(
            string directory,
            CancellationToken token,
            out bool changed)
        {
            changed = false;
            string path = Path.Combine(directory, SparseIndexFileName);
            ConsoleCaptureSparseIndex index = null;
            try
            {
                if (File.Exists(path))
                    index = JsonUtility.FromJson<ConsoleCaptureSparseIndex>(File.ReadAllText(path, Encoding.UTF8));
            }
            catch { index = null; }
            if (index == null || index.version != 1 || index.stride != SparseIndexStride)
            {
                index = new ConsoleCaptureSparseIndex { stride = SparseIndexStride };
                changed = true;
            }

            var files = GetSegmentFiles(directory).ToList();
            index.segments ??= new List<ConsoleCaptureSparseIndexSegment>();
            index.segments.RemoveAll(item => item == null || files.All(file =>
                !string.Equals(Path.GetFileName(file), item.fileName, StringComparison.OrdinalIgnoreCase)));
            foreach (string file in files)
            {
                token.ThrowIfCancellationRequested();
                string fileName = Path.GetFileName(file);
                long fileBytes = new FileInfo(file).Length;
                var segment = index.segments.FirstOrDefault(item =>
                    string.Equals(item.fileName, fileName, StringComparison.OrdinalIgnoreCase));
                if (segment == null || segment.indexedBytes > fileBytes)
                {
                    segment = new ConsoleCaptureSparseIndexSegment { fileName = fileName };
                    index.segments.RemoveAll(item => string.Equals(item.fileName, fileName, StringComparison.OrdinalIgnoreCase));
                    index.segments.Add(segment);
                    changed = true;
                }
                if (segment.indexedBytes == fileBytes) continue;

                long offset = segment.indexedBytes;
                long recordIndex = segment.indexedRecordCount;
                byte[] bytes = File.ReadAllBytes(file);
                int position = offset > int.MaxValue ? bytes.Length : Math.Max(0, (int)offset);
                while (position < bytes.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int lineStart = position;
                    while (position < bytes.Length && bytes[position] != (byte)'\n') position++;
                    int lineEnd = position;
                    if (lineEnd > lineStart && bytes[lineEnd - 1] == (byte)'\r') lineEnd--;
                    position++;
                    if (!TryExtractSequence(bytes, lineStart, lineEnd, out long sequence)) continue;
                    if (segment.firstSequence < 0) segment.firstSequence = sequence;
                    segment.lastSequence = sequence;
                    if (recordIndex % SparseIndexStride == 0)
                    {
                        segment.entries.Add(new ConsoleCaptureSparseIndexEntry
                        {
                            sequence = sequence,
                            byteOffset = lineStart,
                        });
                    }
                    recordIndex++;
                }
                segment.indexedBytes = fileBytes;
                segment.indexedRecordCount = recordIndex;
                changed = true;
            }

            if (changed)
            {
                index.updatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                File.WriteAllText(path, JsonUtility.ToJson(index), Utf8NoBom);
            }
            return index;
        }

        private static bool TryExtractSequence(string line, out long sequence)
        {
            sequence = 0;
            if (string.IsNullOrEmpty(line)) return false;
            int keyIndex = line.IndexOf("\"sequence\"", StringComparison.Ordinal);
            if (keyIndex < 0) return false;
            int colonIndex = line.IndexOf(':', keyIndex + 10);
            if (colonIndex < 0) return false;
            int index = colonIndex + 1;
            while (index < line.Length && char.IsWhiteSpace(line[index])) index++;
            bool negative = index < line.Length && line[index] == '-';
            if (negative) index++;
            long value = 0;
            int digitCount = 0;
            while (index < line.Length)
            {
                char current = line[index];
                if (current < '0' || current > '9') break;
                int digit = current - '0';
                if (value > (long.MaxValue - digit) / 10) return false;
                value = value * 10 + digit;
                digitCount++;
                index++;
            }
            if (digitCount == 0) return false;
            sequence = negative ? -value : value;
            return true;
        }

        private static bool TryExtractSequence(byte[] bytes, int start, int end, out long sequence)
        {
            sequence = 0;
            if (bytes == null || start < 0 || end <= start || end > bytes.Length) return false;
            byte[] key = { (byte)'"', (byte)'s', (byte)'e', (byte)'q', (byte)'u', (byte)'e', (byte)'n', (byte)'c', (byte)'e', (byte)'"' };
            int probe = start;
            if (end - probe >= 3 && bytes[probe] == 0xEF && bytes[probe + 1] == 0xBB && bytes[probe + 2] == 0xBF) probe += 3;
            while (probe < end && (bytes[probe] == (byte)' ' || bytes[probe] == (byte)'\t')) probe++;
            if (probe < end && bytes[probe] == (byte)'{') probe++;
            int keyIndex = BytesEqualAt(bytes, probe, end, key, false)
                ? probe
                : IndexOfBytes(bytes, start, end, key, false);
            if (keyIndex < 0) return false;
            int index = keyIndex + key.Length;
            while (index < end && bytes[index] != (byte)':') index++;
            if (index >= end) return false;
            index++;
            while (index < end && (bytes[index] == (byte)' ' || bytes[index] == (byte)'\t')) index++;
            bool negative = index < end && bytes[index] == (byte)'-';
            if (negative) index++;
            long value = 0;
            int digitCount = 0;
            while (index < end && bytes[index] >= (byte)'0' && bytes[index] <= (byte)'9')
            {
                int digit = bytes[index] - (byte)'0';
                if (value > (long.MaxValue - digit) / 10) return false;
                value = value * 10 + digit;
                digitCount++;
                index++;
            }
            if (digitCount == 0) return false;
            sequence = negative ? -value : value;
            return true;
        }

        private static ConsoleCaptureLiteralScanResult ScanLiteralRegexFiles(
            string directory,
            ConsoleCaptureSparseIndex sparseIndex,
            long scanFrom,
            long scanTo,
            int count,
            bool countAllMatches,
            bool stopWhenPageFull,
            ConsoleCaptureReadPayload payload,
            Regex regex,
            string[] needles,
            CancellationToken token)
        {
            var result = new ConsoleCaptureLiteralScanResult();
            byte[][] needleBytes = needles.Select(value => Encoding.ASCII.GetBytes(value)).ToArray();
            foreach (string file in GetSegmentFiles(directory))
            {
                var segment = sparseIndex?.segments?.FirstOrDefault(item =>
                    string.Equals(item.fileName, Path.GetFileName(file), StringComparison.OrdinalIgnoreCase));
                if (segment != null && (segment.lastSequence < scanFrom || segment.firstSequence > scanTo)) continue;
                long requestedOffset = FindReadOffset(segment, scanFrom);
                byte[] bytes = File.ReadAllBytes(file);
                int searchStart = requestedOffset > int.MaxValue ? bytes.Length : Math.Max(0, (int)requestedOffset);
                List<int> lineStarts = FindCandidateLineStarts(bytes, searchStart, needleBytes);

                bool pageFull = false;
                foreach (int lineStart in lineStarts)
                {
                    token.ThrowIfCancellationRequested();
                    int lineEnd = lineStart;
                    while (lineEnd < bytes.Length && bytes[lineEnd] != (byte)'\n') lineEnd++;
                    if (lineEnd > lineStart && bytes[lineEnd - 1] == (byte)'\r') lineEnd--;
                    if (!TryExtractSequence(bytes, lineStart, lineEnd, out long sequence) || sequence < scanFrom) continue;
                    if (sequence > scanTo) break;
                    string line = Utf8NoBom.GetString(bytes, lineStart, lineEnd - lineStart);
                    ConsoleCaptureRecord record;
                    try { record = JsonUtility.FromJson<ConsoleCaptureRecord>(line); }
                    catch { continue; }
                    if (record == null || !Matches(record, payload, regex)) continue;
                    if (countAllMatches) result.TotalMatches++;
                    if (!payload.includeStackTrace) record.stackTrace = string.Empty;
                    if (result.Matches.Count < count) result.Matches.Add(record);
                    if (stopWhenPageFull && result.Matches.Count >= count)
                    {
                        pageFull = true;
                        break;
                    }
                }
                long segmentFrom = segment == null ? scanFrom : Math.Max(scanFrom, segment.firstSequence);
                long segmentTo = segment == null ? scanTo : Math.Min(scanTo, segment.lastSequence);
                if (segmentTo >= segmentFrom)
                {
                    if (result.ScannedFrom < 0) result.ScannedFrom = segmentFrom;
                    result.ScannedTo = segmentTo;
                    result.ScannedCount += segmentTo - segmentFrom + 1;
                }
                if (pageFull) return result;
            }
            return result;
        }

        private static List<int> FindCandidateLineStarts(byte[] bytes, int searchStart, byte[][] needles)
        {
            var result = new List<int>();
            if (bytes == null || needles == null || needles.Length == 0) return result;
            var groups = new List<byte[]>[256];
            foreach (byte[] needle in needles)
            {
                if (needle == null || needle.Length == 0) continue;
                byte first = FoldAscii(needle[0], true);
                groups[first] ??= new List<byte[]>();
                groups[first].Add(needle);
            }

            int lineStart = Math.Max(0, searchStart);
            int lastAddedLine = -1;
            for (int index = lineStart; index < bytes.Length; index++)
            {
                if (bytes[index] == (byte)'\n')
                {
                    lineStart = index + 1;
                    continue;
                }
                List<byte[]> candidates = groups[FoldAscii(bytes[index], true)];
                if (candidates == null || lastAddedLine == lineStart) continue;
                foreach (byte[] needle in candidates)
                {
                    if (!BytesEqualAt(bytes, index, bytes.Length, needle, true)) continue;
                    result.Add(lineStart);
                    lastAddedLine = lineStart;
                    break;
                }
            }
            return result;
        }

        private static int IndexOfBytesBoyerMoore(
            byte[] haystack,
            int start,
            int end,
            byte[] needle,
            bool ignoreAsciiCase)
        {
            if (needle == null || needle.Length == 0) return start;
            var shifts = new int[256];
            for (int index = 0; index < shifts.Length; index++) shifts[index] = needle.Length;
            for (int index = 0; index < needle.Length - 1; index++)
                shifts[FoldAscii(needle[index], ignoreAsciiCase)] = needle.Length - 1 - index;
            int cursor = Math.Max(0, start) + needle.Length - 1;
            while (cursor < end)
            {
                int needleIndex = needle.Length - 1;
                int haystackIndex = cursor;
                while (needleIndex >= 0 && FoldAscii(haystack[haystackIndex], ignoreAsciiCase) == FoldAscii(needle[needleIndex], ignoreAsciiCase))
                {
                    haystackIndex--;
                    needleIndex--;
                }
                if (needleIndex < 0) return haystackIndex + 1;
                cursor += Math.Max(1, shifts[FoldAscii(haystack[cursor], ignoreAsciiCase)]);
            }
            return -1;
        }

        private static int IndexOfBytes(byte[] haystack, int start, int end, byte[] needle, bool ignoreAsciiCase)
        {
            if (needle == null || needle.Length == 0) return start;
            int last = end - needle.Length;
            for (int index = start; index <= last; index++)
            {
                if (BytesEqualAt(haystack, index, end, needle, ignoreAsciiCase)) return index;
            }
            return -1;
        }

        private static bool BytesEqualAt(byte[] haystack, int index, int end, byte[] needle, bool ignoreAsciiCase)
        {
            if (needle == null || index < 0 || index + needle.Length > end) return false;
            for (int offset = 0; offset < needle.Length; offset++)
            {
                if (FoldAscii(haystack[index + offset], ignoreAsciiCase) != FoldAscii(needle[offset], ignoreAsciiCase))
                    return false;
            }
            return true;
        }

        private static byte FoldAscii(byte value, bool ignoreAsciiCase)
        {
            return ignoreAsciiCase && value >= (byte)'A' && value <= (byte)'Z'
                ? (byte)(value + 32)
                : value;
        }

        private static string[] GetRawLinePrefilterNeedles(ConsoleCaptureReadPayload payload)
        {
            if (payload == null) return null;
            string[] contains = (payload.contains ?? Array.Empty<string>())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (contains.Length > 0)
            {
                if (contains.Any(value => !IsAsciiLiteral(value))) return null;
                return payload.containsAll
                    ? new[] { contains.OrderByDescending(value => value.Length).First() }
                    : contains;
            }
            if (string.IsNullOrWhiteSpace(payload.regex)) return null;
            string[] values = payload.regex.Split('|');
            if (values.Length == 0) return null;
            foreach (string value in values)
            {
                if (!IsAsciiLiteral(value)) return null;
            }
            return values;
        }

        private static bool IsAsciiLiteral(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            foreach (char current in value)
            {
                if (!(current >= 'a' && current <= 'z')
                    && !(current >= 'A' && current <= 'Z')
                    && !(current >= '0' && current <= '9')
                    && current != '_' && current != '-' && current != '.' && current != ':' && current != '/')
                    return false;
            }
            return true;
        }

        private static bool RawLineContainsAny(string line, string[] needles)
        {
            foreach (string needle in needles)
            {
                if (line.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static long FindReadOffset(ConsoleCaptureSparseIndexSegment segment, long fromSequence)
        {
            if (segment?.entries == null || segment.entries.Count == 0) return 0;
            return segment.entries
                .Where(item => item.sequence <= fromSequence)
                .OrderByDescending(item => item.sequence)
                .Select(item => item.byteOffset)
                .FirstOrDefault();
        }

        private static string ComputeReadQueryHash(ConsoleCaptureReadPayload payload)
        {
            string canonical = string.Join("\n", new[]
            {
                payload.logType ?? string.Empty,
                payload.containsAll.ToString(),
                payload.regex ?? string.Empty,
                payload.newestFirst.ToString(),
                string.Join("\u001f", payload.contains ?? Array.Empty<string>()),
            });
            return ComputeTextSha256(canonical);
        }

        private static string EncodeReadCursor(ConsoleCaptureReadCursor cursor)
        {
            return Convert.ToBase64String(Utf8NoBom.GetBytes(JsonUtility.ToJson(cursor)));
        }

        private static ConsoleCaptureReadCursor DecodeReadCursor(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return null;
            try
            {
                var cursor = JsonUtility.FromJson<ConsoleCaptureReadCursor>(
                    Utf8NoBom.GetString(Convert.FromBase64String(token)));
                return cursor != null && cursor.version == 1 ? cursor : null;
            }
            catch
            {
                return new ConsoleCaptureReadCursor { version = -1 };
            }
        }

        private static int DetectNewlineBytes(string file)
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int previous = -1;
            int current;
            while ((current = stream.ReadByte()) >= 0)
            {
                if (current == '\n') return previous == '\r' ? 2 : 1;
                previous = current;
            }
            return Utf8NoBom.GetByteCount(Environment.NewLine);
        }

        private static ConsoleCaptureManifest ResolveManifest(string sessionId)
        {
            lock (CaptureLock)
            {
                if (s_active != null && (string.IsNullOrEmpty(sessionId) || s_active.Manifest.sessionId == sessionId))
                    return CloneManifest(s_active.Manifest);
            }
            return LoadManifestBySessionId(sessionId);
        }

        private static ConsoleCaptureManifest LoadManifestBySessionId(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return null;
            var saved = SavedFlow(sessionId); if (saved != null) return saved;
            var manifest = LoadDefaultRootManifests().FirstOrDefault(item => item.sessionId == sessionId);
            if (manifest != null) return manifest;

            var index = LoadCustomSessionIndex();
            var receipt = index.flowReceipts?.FirstOrDefault(item => item?.sessionId == sessionId); if (receipt != null) return receipt;
            var entry = index.sessions.FirstOrDefault(item => item.sessionId == sessionId);
            if (entry == null || string.IsNullOrEmpty(entry.directory)) return null;
            manifest = LoadManifest(Path.Combine(entry.directory, UPilotOutputPaths.Files.ConsoleSession));
            return manifest != null && manifest.sessionId == sessionId ? manifest : null;
        }

        private static void RegisterCustomSession(ConsoleCaptureManifest manifest)
        {
            string defaultRoot = GetDefaultCaptureRoot();
            if (IsPathInside(manifest.directory, defaultRoot)) return;

            var index = LoadCustomSessionIndex();
            index.sessions.RemoveAll(item => item == null
                || item.sessionId == manifest.sessionId
                || string.IsNullOrEmpty(item.directory)
                || !File.Exists(Path.Combine(item.directory, UPilotOutputPaths.Files.ConsoleSession)));
            index.sessions.Add(new ConsoleCaptureSessionIndexEntry
            {
                sessionId = manifest.sessionId,
                directory = manifest.directory,
                startedAtUtcMs = manifest.startedAtUtcMs,
            });
            index.sessions = index.sessions
                .OrderByDescending(item => item.startedAtUtcMs)
                .Take(MaxIndexedCustomSessions)
                .ToList();

            Directory.CreateDirectory(defaultRoot);
            File.WriteAllText(GetCustomSessionIndexPath(), JsonUtility.ToJson(index, true), Utf8NoBom);
        }

        private static ConsoleCaptureSessionIndex LoadCustomSessionIndex()
        {
            try
            {
                string path = GetCustomSessionIndexPath();
                if (!File.Exists(path)) return new ConsoleCaptureSessionIndex();
                return JsonUtility.FromJson<ConsoleCaptureSessionIndex>(File.ReadAllText(path, Encoding.UTF8))
                    ?? new ConsoleCaptureSessionIndex();
            }
            catch
            {
                return new ConsoleCaptureSessionIndex();
            }
        }

        private static List<ConsoleCaptureManifest> LoadDefaultRootManifests()
        {
            var result = new List<ConsoleCaptureManifest>();
            string root = GetDefaultCaptureRoot();
            if (!Directory.Exists(root)) return result;
            foreach (string file in Directory.GetFiles(root, UPilotOutputPaths.Files.ConsoleSession, SearchOption.AllDirectories))
            {
                var manifest = LoadManifest(file);
                if (manifest != null) result.Add(manifest);
            }
            return result;
        }

        private static ConsoleCaptureManifest LoadManifest(string path)
        {
            try
            {
                return File.Exists(path) ? JsonUtility.FromJson<ConsoleCaptureManifest>(File.ReadAllText(path, Encoding.UTF8)) : null;
            }
            catch { return null; }
        }

        private static void WriteTerminalMetadata(ConsoleCaptureManifest manifest)
        {
            if (manifest.UsesCompactArtifacts)
            {
                if (!string.Equals(manifest.summaryPath, manifest.manifestPath, StringComparison.Ordinal))
                    throw new InvalidDataException("CAPTURE_METADATA_ALIAS_INVALID");
                UPilotPortRegistry.AtomicWrite(manifest.manifestPath, JsonUtility.ToJson(manifest, true));
                return;
            }
            WriteManifest(manifest);
            File.WriteAllText(manifest.summaryPath, JsonUtility.ToJson(manifest, true), Utf8NoBom);
        }

        private static void WriteManifest(ConsoleCaptureManifest manifest)
        {
            using var profile = ProfileCaptureManifest.Auto();
            Directory.CreateDirectory(manifest.directory);
            File.WriteAllText(manifest.manifestPath, JsonUtility.ToJson(manifest, true), Utf8NoBom);
        }

        private static ConsoleCaptureResult Result(bool ok, string action, string error, ConsoleCaptureManifest manifest)
        {
            return new ConsoleCaptureResult { ok = ok, action = action, error = error ?? string.Empty, session = manifest };
        }

        private static ConsoleCaptureManifest CloneManifest(ConsoleCaptureManifest manifest)
        {
            return manifest == null ? null : JsonUtility.FromJson<ConsoleCaptureManifest>(JsonUtility.ToJson(manifest));
        }

        private static bool OwnerTokenMatches(ConsoleCaptureManifest manifest, string ownerToken)
        {
            return manifest != null && !string.IsNullOrEmpty(manifest.ownerTokenSha256)
                && !string.IsNullOrEmpty(ownerToken)
                && TextHashesMatch(manifest.ownerTokenSha256, ComputeTextSha256(ownerToken));
        }

        // Ownership credentials authorize a destructive stop.  Compare their
        // SHA-256 text encodings in fixed time so an untrusted token cannot
        // learn a matching hash prefix from the comparison itself.
        private static bool TextHashesMatch(string expectedHash, string actualHash)
        {
            if (string.IsNullOrEmpty(expectedHash) || string.IsNullOrEmpty(actualHash))
            {
                return false;
            }

            byte[] expected = Encoding.UTF8.GetBytes(expectedHash);
            byte[] actual = Encoding.UTF8.GetBytes(actualHash);
            return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
        }

        private static bool CaptureStartRequestMatches(ConsoleCaptureManifest manifest, ConsoleCaptureStartPayload payload)
        {
            return manifest != null && (manifest.artifactLayoutVersion == 4) == payload.runText
                && string.Equals(manifest.ownerId, payload.ownerId ?? string.Empty, StringComparison.Ordinal)
                && TextHashesMatch(manifest.ownerTokenSha256,
                    string.IsNullOrEmpty(payload.ownerToken) ? string.Empty : ComputeTextSha256(payload.ownerToken))
                && manifest.includeStackTrace == payload.includeStackTrace
                && manifest.excludeUPilot == payload.excludeUPilot
                && manifest.flushIntervalMs == Math.Max(100, Math.Min(payload.flushIntervalMs, 60000))
                && manifest.maxFileBytes == Math.Max(1024L * 1024L, payload.maxFileBytes);
        }

        private static string GetCurrentSegmentPath(ConsoleCaptureManifest manifest)
        {
            return manifest.segmentCount <= 1
                ? Path.Combine(manifest.directory, UPilotOutputPaths.Files.ConsoleLog)
                : Path.Combine(manifest.directory, $"console.{manifest.segmentCount - 1:000}.jsonl");
        }

        private static IEnumerable<string> GetSegmentFiles(string directory)
        {
            return Directory.Exists(directory)
                ? Directory.GetFiles(directory, "console*.jsonl", SearchOption.TopDirectoryOnly)
                    .OrderBy(path => string.Equals(Path.GetFileName(path), UPilotOutputPaths.Files.ConsoleLog, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                : Array.Empty<string>();
        }

        private static long GetDirectoryLogBytes(string directory)
        {
            return GetSegmentFiles(directory).Sum(path => new FileInfo(path).Length);
        }

        private static long GetDirectoryBytes(string directory)
        {
            return Directory.Exists(directory)
                ? Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length)
                : 0;
        }

        private static string ComputeCombinedSha256(string directory)
        {
            using var sha = SHA256.Create();
            foreach (string file in GetSegmentFiles(directory))
            {
                byte[] bytes = File.ReadAllBytes(file);
                sha.TransformBlock(bytes, 0, bytes.Length, bytes, 0);
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return ToHex(sha.Hash);
        }

        private static string ComputeTextSha256(string value)
        {
            using var sha = SHA256.Create();
            return ToHex(sha.ComputeHash(Utf8NoBom.GetBytes(value ?? string.Empty)));
        }

        private static string ToHex(byte[] bytes)
        {
            if (bytes == null) return string.Empty;
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (byte value in bytes) builder.Append(value.ToString("x2"));
            return builder.ToString();
        }

        private static string GetProjectRoot() => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        private static string GetDefaultCaptureRoot() => Path.Combine(GetProjectRoot(), CaptureRootRelative);
        private static string GetCustomSessionIndexPath() => Path.Combine(GetDefaultCaptureRoot(), SessionIndexFileName);

        private static string ProjectSessionKey(string key)
        {
            return UPilotPreferences.ProjectKey(key);
        }

        private static string ResolveDirectory(string path, string projectRoot)
        {
            return Path.IsPathRooted(path) ? path : Path.Combine(projectRoot, path);
        }

        private static bool IsPathInside(string path, string root)
        {
            string fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
        }

        private static string SanitizeName(string value)
        {
            foreach (char invalid in Path.GetInvalidFileNameChars()) value = value.Replace(invalid, '_');
            return string.IsNullOrWhiteSpace(value) ? "UnityConsole" : value;
        }

        private static void IncrementTypeCount(ConsoleCaptureManifest manifest, string logType)
        {
            switch (logType)
            {
                case "Warning": manifest.warningCount++; break;
                case "Error": manifest.errorCount++; break;
                case "Exception": manifest.exceptionCount++; break;
                case "Assert": manifest.assertCount++; break;
                default: manifest.logCount++; break;
            }
        }

        private static string LogTypeToString(LogType type)
        {
            return type switch
            {
                LogType.Error => "Error",
                LogType.Assert => "Assert",
                LogType.Warning => "Warning",
                LogType.Exception => "Exception",
                _ => "Log",
            };
        }

        private static void ClearUnityConsole()
        {
            Type type = typeof(Editor).Assembly.GetType("UnityEditor.LogEntries")
                ?? typeof(Editor).Assembly.GetType("UnityEditorInternal.LogEntries");
            type?.GetMethod("Clear", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?.Invoke(null, null);
        }
    }
}
