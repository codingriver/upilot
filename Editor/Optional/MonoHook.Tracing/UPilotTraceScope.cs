// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal sealed class UPilotTraceScope
    {
        [ThreadStatic] private static UPilotTraceScope _current;
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _stopped;
        private readonly string _methodName;
        private readonly UPilotTraceScope _previous;
        private bool _completed;
        private Func<bool> _canObserve;
        public UPilotMonoHookEvent Event { get; }
        public UPilotTraceScope Parent { get; }
        public static UPilotTraceScope Current => _current;

        private UPilotTraceScope(string pointId, string method, string targetType, string source, string path,
            bool importRequest, string methodName)
        {
            _previous = _current;
            Parent = source == "event" ? null : _current;
            _methodName = methodName;
            Event = new UPilotMonoHookEvent
            {
                pointId = pointId, kind = pointId, methodSignature = method, targetType = targetType,
                componentType = targetType, observationSource = source, assetPath = path,
                spanId = Guid.NewGuid().ToString("N"), parentSpanId = Parent?.Event.spanId,
                batchId = Parent?.Event.batchId, causality = Parent == null ? "unknown" : "synchronous",
                timestampUtc = DateTime.UtcNow.ToString("O"), eventSource = UPilotTraceRuntime.IsPlaying ? "PlayMode" : "EditMode"
            };
            if (source == "batch") Event.batchId = Event.spanId;
            if (importRequest)
            {
                bool forwarded = Parent != null && Parent.Event.pointId == "assetImport.saveAndReimport" &&
                    pointId == "assetImport.importAsset" && Parent.Event.observationSource == "api" && source == "api" &&
                    !string.IsNullOrEmpty(Parent.Event.requestId) && Parent._methodName == "SaveAndReimport" && methodName == "ImportAsset" &&
                    !string.IsNullOrEmpty(path) && string.Equals(path, Parent.Event.assetPath, StringComparison.Ordinal);
                Event.requestId = forwarded ? Parent.Event.requestId : Guid.NewGuid().ToString("N");
                if (forwarded) Event.causality = "forwarded";
            }
            UPilotTraceRuntime.Stamp(Event);
            _current = this;
        }

        internal static UPilotTraceScope Begin(UPilotTraceInvocation invocation, string source = "api", string assetPath = null, bool isImportRequest = false)
        {
            var scope = new UPilotTraceScope(invocation.PointId,
                invocation.Method.DeclaringType?.FullName + "." + invocation.Method,
                invocation.Target?.GetType().FullName ?? invocation.Method.DeclaringType?.FullName,
                source, assetPath, isImportRequest, invocation.Method.Name);
            try
            {
                if (UPilotTraceRuntime.IsMainThread && invocation.Target is UnityEngine.Object target && target != null)
                {
                    scope.Event.target = target;
                    scope.Event.instanceId = UPilotMonoHookInstallationService.GetObjectId(target);
                    scope.Event.objectName = target.name;
                }
            }
            catch (Exception ex) { ReportFailure("capture receiver " + invocation.PointId, ex); }
            return scope;
        }

        internal static UPilotTraceScope Begin(string pointId, string methodSignature, string targetType, string source,
            string assetPath = null, bool isImportRequest = false)
        {
            string methodName = methodSignature != null && methodSignature.Contains("SaveAndReimport") ? "SaveAndReimport"
                : methodSignature != null && methodSignature.Contains("ImportAsset") ? "ImportAsset" : "";
            return new UPilotTraceScope(pointId, methodSignature, targetType, source, assetPath, isImportRequest, methodName);
        }

        internal void StopTiming()
        {
            if (_stopped != 0) return;
            _stopped = Stopwatch.GetTimestamp();
            Event.durationMilliseconds = (_stopped - _started) * 1000d / Stopwatch.Frequency;
        }

        internal void SetAdmission(Func<bool> canObserve) => _canObserve = canObserve;
        internal bool CanObserve() => _canObserve == null || _canObserve();

        internal void Complete(object result = null, Exception error = null)
        {
            if (_completed) return;
            _completed = true;
            if (ReferenceEquals(_current, this)) _current = _previous;
            StopTiming();
            if (!CanObserve()) return;
            Event.phase = error != null ? "exception" : Event.observationSource == "event" ? "observed" : "returned";
            if (error != null)
            {
                Event.result = "exception";
                Event.exceptionType = error.GetType().FullName;
                Event.exceptionMessage = error.Message;
                Event.exceptionStackTrace = error.ToString();
            }
            else if (string.IsNullOrEmpty(Event.result)) Event.result = "returned";
            UPilotTraceRuntime.Publish(Event);
        }

        internal void ObserveAsync(AsyncOperation operation)
        {
            if (operation != null) UPilotTraceAsyncObserver.Observe(this, operation, _started, CanObserve);
        }

        internal static double Elapsed(long start) => (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;
        internal static void Reset() { _current = null; }
        internal static void Restore(UPilotTraceScope previous)
        {
            while (_current != null && !ReferenceEquals(_current, previous))
            {
                var abandoned = _current;
                abandoned.Event.result = "observation_interrupted";
                abandoned.Complete();
            }
            _current = previous;
        }
        internal static void ReportFailure(string operation, Exception error) => UPilotTraceRuntime.ReportFailure(operation, error);
    }

    internal static class UPilotTraceAsyncObserver
    {
        private sealed class Pending
        {
            internal Action<Action<AsyncOperation>> Unsubscribe;
            internal Action<AsyncOperation> Handler;
            internal UPilotMonoHookEvent Event;
            internal long Started;
            internal bool Finished;
            internal Func<bool> CanObserve;
        }
        private static readonly List<Pending> PendingOperations = new List<Pending>();
        private static readonly object Gate = new object();
        private const int MaximumPending = 2048;

        internal static int Count { get { lock (Gate) return PendingOperations.Count; } }

        internal static void Observe(UPilotTraceScope scope, AsyncOperation operation, long started, Func<bool> canObserve = null)
        {
            if (operation == null) return;
            ObserveCompletion(scope, started, handler => operation.completed += handler, handler => operation.completed -= handler, canObserve);
        }

        internal static void ObserveCompletion(UPilotTraceScope scope, long started,
            Action<Action<AsyncOperation>> subscribe, Action<Action<AsyncOperation>> unsubscribe, Func<bool> canObserve = null)
        {
            var pending = new Pending { Unsubscribe = unsubscribe, Event = scope.Event.Copy(), Started = started, CanObserve = canObserve };
            pending.Handler = _ => Complete(pending);
            lock (Gate)
            {
                if (canObserve != null && !canObserve()) return;
                if (PendingOperations.Count >= MaximumPending) { UPilotTraceRuntime.MarkPendingDropped(); return; }
                PendingOperations.Add(pending);
                try { subscribe(pending.Handler); }
                catch (Exception ex)
                {
                    pending.Finished = true;
                    PendingOperations.Remove(pending);
                    UPilotTraceScope.ReportFailure("subscribe async " + pending.Event.pointId, ex);
                }
                finally
                {
                    // Unity may invoke completion immediately during subscription. A reentrant
                    // cancellation must also remove a handler added later by the event accessor.
                    if (pending.Finished) Unsubscribe(pending);
                }
            }
        }

        private static void Unsubscribe(Pending pending)
        {
            try { pending.Unsubscribe(pending.Handler); }
            catch (Exception ex) { UPilotTraceScope.ReportFailure("unsubscribe async", ex); }
        }

        private static void Complete(Pending pending)
        {
            lock (Gate)
            {
                if (pending.Finished) return;
                pending.Finished = true;
                PendingOperations.Remove(pending);
                Unsubscribe(pending);
                if (pending.CanObserve != null && !pending.CanObserve()) return;
                var value = pending.Event;
                value.sequence = 0;
                value.filterEvaluated = false;
                value.filterProfileId = null;
                value.filterProfileName = null;
                value.filterReason = null;
                value.phase = "completed";
                value.result = "completed_observed";
                value.observationSource = "asyncCompletion";
                value.asyncDurationMilliseconds = UPilotTraceScope.Elapsed(pending.Started);
                value.timestampUtc = DateTime.UtcNow.ToString("O");
                UPilotTraceRuntime.StampCompletion(value);
                // Cancellation waits for this callback's acceptance. Previously queued facts
                // may still be delivered; an old callback cannot accept another completion.
                UPilotTraceRuntime.Publish(value);
            }
        }

        internal static void Cancel(string pointId)
        {
            Pending[] removed;
            lock (Gate)
            {
                removed = PendingOperations.Where(value => pointId == null || value.Event.pointId == pointId).ToArray();
                foreach (var pending in removed) { pending.Finished = true; PendingOperations.Remove(pending); }
            }
            foreach (var pending in removed)
            {
                Unsubscribe(pending);
            }
        }
        internal static void CancelAll() => Cancel(null);
    }

    /// <summary>Unity APIs and the existing sink are used on the owning editor thread only.</summary>
    [InitializeOnLoad]
    internal static class UPilotTraceRuntime
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileTracerPump = new("UPilot.Tracer.Pump");
        private static readonly Unity.Profiling.ProfilerMarker ProfileTracerDrain = new("UPilot.Tracer.Events.Drain");
        private static readonly Unity.Profiling.ProfilerMarker ProfileTracerWorker = new("UPilot.Tracer.WorkerTransport.Pump");

        private const int MaximumQueued = 2048;
        private const int MaximumPaths = 256;
        private static readonly object Gate = new object();
        private static readonly Queue<UPilotMonoHookEvent> Queued = new Queue<UPilotMonoHookEvent>();
        private static readonly int MainThread = Thread.CurrentThread.ManagedThreadId;
        private static readonly int Process = System.Diagnostics.Process.GetCurrentProcess().Id;
        private static readonly string Domain = Guid.NewGuid().ToString("N");
        private static readonly Dictionary<string, Failure> Failures = new Dictionary<string, Failure>();
        private static HashSet<string> _stackPoints = new HashSet<string>(StringComparer.Ordinal);
        private static int _stackMaxFrames = 16;
        private static int _stackSampleEveryN = 1;
        private static readonly Dictionary<string, int> StackCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        private static int _frame;
        private static int _queuedDropped;
        private static int _pendingDropped;
        private static int _failures;
        private sealed class Failure { internal long Started; internal DateTime FirstUtc; internal DateTime LatestUtc; internal int Repeats; internal Exception Error; internal string Operation; }

        internal static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == MainThread;
        internal static bool IsPlaying { get; private set; }
        internal static string DomainId => Domain;
        internal static int QueuedDropped => _queuedDropped;
        internal static int PendingDropped => _pendingDropped;
        internal static int FailureCount => _failures;

        static UPilotTraceRuntime()
        {
            EditorApplication.update += Pump;
            EditorApplication.playModeStateChanged += _ => IsPlaying = EditorApplication.isPlaying;
            IsPlaying = EditorApplication.isPlaying;
        }

        internal static void RefreshSettingsSnapshot()
        {
            var settings = UPilotTracerSettings.instance;
            SetStackPoints(UPilotMonoHookCatalog.All.Where(point => settings.ShouldCaptureStackTrace(point.Id)).Select(point => point.Id),
                settings.stackTraceMaxFrames, settings.stackTraceSampleEveryN);
        }
        internal static void SetStackPoints(IEnumerable<string> points, int maxFrames = 16, int sampleEveryN = 1)
        {
            lock (Gate)
            {
                _stackPoints = new HashSet<string>(points ?? Array.Empty<string>(), StringComparer.Ordinal);
                _stackMaxFrames = Math.Max(1, maxFrames);
                _stackSampleEveryN = Math.Max(1, sampleEveryN);
                StackCounts.Clear();
            }
        }

        internal static void Stamp(UPilotMonoHookEvent value)
        {
            if (value == null) return;
            bool firstStamp = string.IsNullOrEmpty(value.domainId);
            if (value.processId == 0) value.processId = Process;
            if (string.IsNullOrEmpty(value.domainId)) value.domainId = Domain;
            if (value.threadId == 0) value.threadId = Thread.CurrentThread.ManagedThreadId;
            if (firstStamp && value.frame == 0) value.frame = _frame;
            if (string.IsNullOrEmpty(value.timestampUtc)) value.timestampUtc = DateTime.UtcNow.ToString("O");
            if (string.IsNullOrEmpty(value.eventSource)) value.eventSource = IsPlaying ? "PlayMode" : "EditMode";
        }

        internal static void StampCompletion(UPilotMonoHookEvent value)
        {
            value.threadId = Thread.CurrentThread.ManagedThreadId;
            value.frame = _frame;
            value.eventSource = IsPlaying ? "PlayMode" : "EditMode";
        }

        internal static long Publish(UPilotMonoHookEvent value)
        {
            if (value == null) return 0;
            try
            {
                Stamp(value);
                BoundPaths(value);
                if (UPilotTraceWorkerTransport.IsWorker)
                {
                    CaptureOriginStack(value);
                    UPilotTraceWorkerTransport.Publish(value);
                    return 0;
                }
                if (!IsMainThread)
                {
                    CaptureOriginStack(value);
                    lock (Gate)
                    {
                        if (Queued.Count >= MaximumQueued) { Queued.Dequeue(); _queuedDropped++; }
                        Queued.Enqueue(value);
                    }
                    return 0;
                }
                return UPilotMonoHookInstallationService.Publish(value);
            }
            catch (Exception ex) { ReportFailure("publish " + value.pointId, ex); return 0; }
        }

        private static void CaptureOriginStack(UPilotMonoHookEvent value)
        {
            if (value.observationSource == "sampled_delta" || !string.IsNullOrEmpty(value.diagnosticSessionId)) return;
            if (!string.IsNullOrEmpty(value.stackTrace) || value.phase == "completed") return;
            int maxFrames;
            lock (Gate)
            {
                if (!_stackPoints.Contains(value.pointId)) return;
                StackCounts.TryGetValue(value.pointId, out int count);
                StackCounts[value.pointId] = count == int.MaxValue ? 0 : count + 1;
                if (count % _stackSampleEveryN != 0) return;
                maxFrames = _stackMaxFrames;
            }
            value.stackTrace = UPilotMonoHookInstallationService.CaptureStackTrace(maxFrames, 3);
        }

        private static void BoundPaths(UPilotMonoHookEvent value)
        {
            value.pathCount = Math.Max(value.pathCount, (value.assetPaths?.Length ?? 0) + (value.deletedAssetPaths?.Length ?? 0) +
                (value.movedAssetPaths?.Length ?? 0) + (value.oldAssetPaths?.Length ?? 0));
            int budget = MaximumPaths;
            value.assetPaths = Trim(value.assetPaths, ref budget, value);
            value.deletedAssetPaths = Trim(value.deletedAssetPaths, ref budget, value);
            value.movedAssetPaths = Trim(value.movedAssetPaths, ref budget, value);
            value.oldAssetPaths = Trim(value.oldAssetPaths, ref budget, value);
        }
        private static string[] Trim(string[] paths, ref int budget, UPilotMonoHookEvent value)
        {
            if (paths == null) return null;
            int take = Math.Min(budget, paths.Length);
            budget -= take;
            if (take == paths.Length) return paths;
            value.pathsTruncated = true;
            return paths.Take(take).ToArray();
        }

        private static void Pump()
        {
            using var profile = ProfileTracerPump.Auto();
            _frame = Time.frameCount;
            DrainQueued();
            using (ProfileTracerWorker.Auto()) UPilotTraceWorkerTransport.Pump();
            FlushFailures(false);
        }

        internal static void DrainQueued()
        {
            using var profile = ProfileTracerDrain.Auto();
            for (int i = 0; i < 256; i++)
            {
                UPilotMonoHookEvent value;
                lock (Gate) { if (Queued.Count == 0) break; value = Queued.Dequeue(); }
                UPilotMonoHookInstallationService.Publish(value);
            }
        }

        internal static void ReportFailure(string operation, Exception error)
        {
            if (error == null) return;
            Interlocked.Increment(ref _failures);
            try
            {
                string key = operation + "|" + error.GetType().FullName + "|" + error.Message;
                lock (Gate)
                {
                    if (Failures.TryGetValue(key, out var existing)) { existing.Repeats++; existing.LatestUtc = DateTime.UtcNow; return; }
                    if (Failures.Count >= 32) { _queuedDropped++; return; }
                    Failures[key] = new Failure { Started = Stopwatch.GetTimestamp(), FirstUtc = DateTime.UtcNow, LatestUtc = DateTime.UtcNow, Error = error, Operation = operation };
                }
                // Unity's logging API is thread safe. Never use the trace Console sink here.
                PackageDiagnostics.LogException("Tracer", new InvalidOperationException("[UPilot Trace] " + operation, error));
            }
            catch { /* Diagnostics must never replace a business exception. */ }
        }

        private static void FlushFailures(bool force)
        {
            List<Failure> flush;
            lock (Gate)
            {
                var keys = Failures.Where(pair => force || UPilotTraceScope.Elapsed(pair.Value.Started) >= 10000).Select(pair => pair.Key).ToArray();
                flush = keys.Select(key => Failures[key]).ToList();
                foreach (var key in keys) Failures.Remove(key);
            }
            foreach (var failure in flush.Where(value => value.Repeats > 0))
                PackageDiagnostics.Log("Tracer", LogType.Error, "[UPilot Trace] " + failure.Operation + " 重复失败 " + failure.Repeats + " 次；首次=" + failure.FirstUtc.ToString("O") + " 最新=" + failure.LatestUtc.ToString("O") + "；根异常 ", failure.Error);
        }

        internal static void MarkPendingDropped() => Interlocked.Increment(ref _pendingDropped);
        internal static void ClearPending()
        {
            UPilotTraceAsyncObserver.CancelAll();
            UPilotTraceScope.Reset();
            lock (Gate) Queued.Clear();
            FlushFailures(true);
        }
    }
}
