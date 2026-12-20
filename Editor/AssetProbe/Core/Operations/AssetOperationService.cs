using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>Shared domain-local owner for explicitly registered resource operations.</summary>
    [InitializeOnLoad]
    public static class AssetOperationService
    {
        private sealed class Plan
        {
            internal string Id, Token, OperationId, Version;
            internal object Value;
            internal List<AssetOperationItem> Items;
            internal double Expires;
        }
        private sealed class Run
        {
            internal AssetOperationStatus Status;
            internal CodingRiver.UPilot.PackageOperationFailures Failures;
            internal AssetOperationContext Context;
            internal AssetOperationAuthorization Authorization;
            internal readonly List<AssetOperationItem> Items = new List<AssetOperationItem>();
            internal readonly Stopwatch Clock = Stopwatch.StartNew();
            internal IEnumerator Iterator;
            internal string StopState, StopReason;
            internal bool ExitPendingLogged;
            internal string PreviewParentScope, PreviewParameters;
        }
        private static readonly Dictionary<string, IAssetOperationAdapter> Adapters = new Dictionary<string, IAssetOperationAdapter>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Run> Runs = new Dictionary<string, Run>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Plan> Plans = new Dictionary<string, Plan>(StringComparer.Ordinal);
        private static readonly Queue<string> History = new Queue<string>();
        private static readonly int MainThread = Thread.CurrentThread.ManagedThreadId;
        private static Run active;
        static AssetOperationService() { EditorApplication.update += Tick; }

        public static void Register(IAssetOperationAdapter adapter)
        {
            RequireMainThread();
            if (adapter == null) throw new ArgumentNullException(nameof(adapter));
            var descriptor = adapter.Describe();
            if (descriptor == null || string.IsNullOrWhiteSpace(descriptor.id) || string.IsNullOrWhiteSpace(descriptor.version)) throw new ArgumentException("Operation requires a stable id and version.");
            if (Adapters.ContainsKey(descriptor.id)) throw new InvalidOperationException("operation_already_registered: " + descriptor.id);
            Adapters.Add(descriptor.id, adapter);
        }

        public static AssetOperationCatalog Catalog()
        {
            RequireMainThread();
            return new AssetOperationCatalog { enabled = AuditPluginRuntime.Observe().enabled, uguiAvailable = AuditUiAccess.Provider != null,
                creationTemplates = AssetCreationTemplates.Catalog(), projectActions = AssetProjectActions.Catalog(),
                operations = Adapters.Values.Select(value => Copy(value.Describe())).OrderBy(value => value.id, StringComparer.Ordinal).ToList() };
        }

        public static AssetOperationStatus Preview(AssetOperationRequest request, AssetOperationAuthorization authorization = null)
        {
            RequireMainThread();
            if (request == null) throw new ArgumentNullException(nameof(request));
            var adapter = Adapter(request.operationId);
            var descriptor = adapter.Describe();
            if (!descriptor.available) throw new InvalidOperationException("operation_unavailable: " + descriptor.unavailableReason);
            Admit(request.requestId, authorization);
            var run = Start(request.requestId, descriptor, "operation_preview", descriptor.previewTimeoutSeconds, authorization);
            run.PreviewParentScope = authorization?.parentScope; run.PreviewParameters = request.parametersJson ?? "{}";
            try { run.Iterator = adapter.Preview(run.Context, request.parametersJson ?? "{}"); }
            catch (Exception error) { Fail(run, error); }
            return Snapshot(run);
        }

        public static AssetOperationStatus Apply(AssetOperationApplyRequest request, AssetOperationAuthorization authorization = null)
        {
            RequireMainThread();
            if (request == null) throw new ArgumentNullException(nameof(request));
            Admit(request.requestId, authorization);
            if (string.IsNullOrEmpty(request.planId) || !Plans.TryGetValue(request.planId, out var plan) || string.IsNullOrEmpty(request.token) || request.token != plan.Token)
                throw new InvalidOperationException("plan_invalid: 重新预览当前资源。");
            if (EditorApplication.timeSinceStartup >= plan.Expires) { Plans.Remove(plan.Id); throw new InvalidOperationException("plan_expired: 重新预览当前资源。"); }
            var adapter = Adapter(plan.OperationId);
            var descriptor = adapter.Describe();
            if (descriptor.kind == "query") throw new InvalidOperationException("query_has_no_apply");
            if (!descriptor.available || descriptor.version != plan.Version) throw new InvalidOperationException("operation_changed: 重新预览。");
            var run = Start(request.requestId, descriptor, "operation_apply", 600, authorization);
            Plans.Remove(plan.Id);
            run.Status.planId = plan.Id;
            run.Status.coverage = "complete_within_declared_scope";
            run.Items.AddRange(plan.Items.Select(Copy));
            try { run.Iterator = adapter.Execute(run.Context, plan.Value); }
            catch (Exception error) { Fail(run, error); }
            return Snapshot(run);
        }

        public static bool TryStatus(string id, out AssetOperationStatus status)
        {
            RequireMainThread();
            var run = Find(id);
            status = run == null ? null : Snapshot(run);
            return run != null;
        }
        public static AssetOperationStatus Status(string id) { RequireMainThread(); return Snapshot(Get(id)); }
        public static AssetOperationStatus RequireNoOpPreview(string id, string parentScope, string operationId, string parametersJson)
        {
            RequireMainThread(); var run = Get(id);
            if (run.Status.kind != "operation_preview" || !run.Status.terminal || run.Status.status != "no_op" || run.Context.CleanupFailed ||
                string.IsNullOrEmpty(parentScope) || run.PreviewParentScope != parentScope || run.Status.operationId != operationId ||
                string.IsNullOrEmpty(parametersJson) || run.PreviewParameters != parametersJson || !string.IsNullOrEmpty(run.Status.planId) || !string.IsNullOrEmpty(run.Status.token))
                throw new InvalidOperationException("no_op_operation_preview_binding_mismatch");
            return Snapshot(run);
        }
        public static AssetOperationResultPage Results(string id, int offset = 0, int limit = 100)
        {
            RequireMainThread();
            if (offset < 0 || limit < 1 || limit > 500) throw new ArgumentOutOfRangeException(nameof(limit));
            var run = Get(id);
            return new AssetOperationResultPage { operationTaskId = run.Status.operationTaskId, requestId = run.Status.requestId,
                status = run.Status.status, coverage = run.Status.coverage, offset = offset, total = run.Items.Count,
                hasMore = offset + limit < run.Items.Count, items = run.Items.Skip(offset).Take(limit).Select(Copy).ToList() };
        }
        public static AssetOperationStatus Cancel(string id)
        {
            RequireMainThread();
            var run = Get(id);
            if (!run.Status.terminal) Stop(run, "cancelled", "user_cancelled");
            return Snapshot(run);
        }
        public static void Interrupt(string id, string reason)
        {
            RequireMainThread();
            var run = Find(id);
            if (run == null) return;
            if (!string.IsNullOrEmpty(run.Status.planId)) Plans.Remove(run.Status.planId);
            if (!run.Status.terminal) Stop(run, "interrupted", reason);
        }
        public static void Interrupt(string reason)
        {
            RequireMainThread();
            if ((reason == "compilation_started" || reason == "editor_mode_changed") && active?.Context.OwnedEditorTransition == true) return;
            Plans.Clear();
            if (active == null || active.Status.terminal) return;
            var run = active;
            Stop(run, "interrupted", reason);
            if (reason == "domain_reload" || reason == "editor_quit")
            {
                if (run.Context.PendingTask != null && !run.Context.PendingTask.IsCompleted && !run.ExitPendingLogged)
                {
                    run.ExitPendingLogged = true;
                    Log(run, "exit_pending_work_unverified", new InvalidOperationException("pending_work_unfinished; resource_release_unknown; exit=" + reason +
                        ". The original worker is still running. No synchronous wait, replay or restoration was dispatched."));
                }
                Finish(run, run.StopState, run.StopReason);
            }
        }
        public static AssetOperationObservation Observe()
        {
            RequireMainThread();
            return new AssetOperationObservation { hasActiveWork = active != null, operationTaskId = active?.Status.operationTaskId,
                status = active?.Status.status ?? "idle", holdsUnityResources = Held(active),
                cleanupPending = active != null && (active.Context.CleanupFailed || active.StopState != null || active.Status.terminal) };
        }

        private static Run Start(string requestId, AssetOperationDescriptor descriptor, string kind, double budget, AssetOperationAuthorization authorization)
        {
            if (authorization != null) budget = Math.Min(budget, authorization.remainingSeconds?.Invoke() ?? budget);
            if (budget <= 0) throw new TimeoutException("parent_deadline_exceeded");
            var run = new Run { Status = new AssetOperationStatus { operationTaskId = "op-" + Guid.NewGuid().ToString("N"),
                requestId = string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("N") : requestId,
                operationId = descriptor.id, operationVersion = descriptor.version, kind = kind,
                status = "running", coverage = "pending", timeoutSeconds = budget }, Authorization = authorization, Failures = authorization?.failures };
            run.Context = new AssetOperationContext(run.Status, run.Items, () => Boundary(run), error => Log(run, "cleanup_failed", error), authorization?.releaseGuard);
            run.Context.RestrictBudget = seconds => { run.Status.timeoutSeconds = Math.Min(run.Status.timeoutSeconds, seconds); Boundary(run); };
            run.Context.TransitionOwnerBoundary = () => {
                RequireMainThread();
                if (!run.Context.OwnedEditorTransition || run.StopState != null || run.Status.terminal) throw new OperationCanceledException(run.StopReason ?? "operation_ended");
                if (run.Clock.Elapsed.TotalSeconds >= run.Status.timeoutSeconds) throw new TimeoutException("operation_deadline_exceeded");
                if (!AuditPluginRuntime.Observe().enabled) throw new OperationCanceledException("plugin_disabled");
                run.Authorization?.businessGuard?.Invoke();
            };
            active = run;
            Runs.Add(run.Status.operationTaskId, run);
            History.Enqueue(run.Status.operationTaskId);
            while (History.Count > 16)
            {
                var old = Get(History.Dequeue());
                if (!string.IsNullOrEmpty(old.Status.planId)) Plans.Remove(old.Status.planId);
                Runs.Remove(old.Status.operationTaskId);
            }
            return run;
        }
        private static void Admit(string requestId, AssetOperationAuthorization authorization)
        {
            if (requestId?.Length > 128) throw new ArgumentException("requestId 超过 128 字符。");
            if (!string.IsNullOrEmpty(requestId) && (Find(requestId) != null || SpriteReplaceService.TryStatus(requestId, out _)))
                throw new InvalidOperationException("request_already_used: 观察原任务。");
            AuditPluginRuntime.RequireOperationAvailable(authorization?.admissionGuard);
            authorization?.businessGuard?.Invoke();
        }
        private static void Boundary(Run run)
        {
            RequireMainThread();
            if (run.StopState != null || run.Status.terminal) throw new OperationCanceledException(run.StopReason ?? "operation_ended");
            if (run.Clock.Elapsed.TotalSeconds >= run.Status.timeoutSeconds) throw new TimeoutException("operation_deadline_exceeded");
            run.Authorization?.businessGuard?.Invoke();
            AuditPluginRuntime.RequireOperationContinuation(run.Authorization?.admissionGuard);
        }
        private static void Tick()
        {
            var run = active;
            if (run == null) return;
            if (run.Status.terminal)
            {
                if (run.Context.PendingTask != null && run.Context.PendingTask.IsCompleted)
                {
                    if (run.Context.PendingTask.IsFaulted) Log(run, "pending_work_failed", run.Context.PendingTask.Exception);
                    run.Context.PendingTask = null;
                }
                if (!Held(run) && !run.Context.CleanupFailed && run.Context.PendingTask == null) active = null;
                return;
            }
            var slice = Stopwatch.StartNew();
            try
            {
                if (run.StopState == null)
                {
                    if (run.Clock.Elapsed.TotalSeconds >= run.Status.timeoutSeconds) throw new TimeoutException("operation_deadline_exceeded");
                    run.Authorization?.businessGuard?.Invoke();
                }
                if (run.Context.PendingTask != null && !run.Context.PendingTask.IsCompleted) return;
                if (run.Context.PendingTask != null)
                {
                    var completedWorker = run.Context.PendingTask;
                    run.Context.PendingTask = null;
                    if (run.StopState != null && completedWorker.IsFaulted) Log(run, "pending_work_failed", completedWorker.Exception);
                }
                if (run.StopState != null) { Finish(run, run.StopState, run.StopReason); return; }
                int steps = 0;
                do
                {
                    run.Authorization?.businessGuard?.Invoke();
                    bool more = run.Iterator != null && run.Iterator.MoveNext();
                    if (run.Context.CleanupFailed) { Finish(run, "failed", "cleanup_unverified"); break; }
                    if (!more)
                    {
                        if (run.Status.kind == "operation_preview")
                        {
                            if (run.Context.FrozenPlan == null) throw new InvalidOperationException("preview_incomplete: Adapter 未提供完整预览。");
                            var descriptor = Adapter(run.Status.operationId).Describe();
                            if (descriptor.kind != "query" && !run.Items.Any(item => item.kind == "blocked" && item.selected) && run.Items.Any(item => item.selected))
                            {
                                var plan = new Plan { Id = Guid.NewGuid().ToString("N"), Token = Guid.NewGuid().ToString("N"), OperationId = run.Status.operationId,
                                    Version = run.Status.operationVersion, Value = run.Context.FrozenPlan, Items = run.Items.Select(Copy).ToList(), Expires = EditorApplication.timeSinceStartup + 300 };
                                Plans.Add(plan.Id, plan); run.Status.planId = plan.Id; run.Status.token = plan.Token;
                            }
                        }
                        bool noOp = run.Status.kind == "operation_preview" && Adapter(run.Status.operationId).Describe().kind != "query" &&
                            !run.Items.Any(item => item.selected);
                        Finish(run, noOp ? "no_op" : "completed", null); break;
                    }
                    if (run.Context.PendingTask != null || run.StopState != null) break;
                } while (++steps < 200 && slice.Elapsed.TotalMilliseconds < 4);
            }
            catch (OperationCanceledException error) { Stop(run, "cancelled", error.Message); if (run.Context.PendingTask == null || run.Context.PendingTask.IsCompleted) Finish(run, run.StopState, run.StopReason); }
            catch (Exception error) { Fail(run, error); }
            finally { run.Status.maxSliceMilliseconds = Math.Max(run.Status.maxSliceMilliseconds, slice.Elapsed.TotalMilliseconds); }
        }
        private static void Stop(Run run, string state, string reason)
        {
            if (run.StopState != null) return;
            run.StopState = state; run.StopReason = reason; run.Status.status = "stopping"; run.Status.error = reason;
        }
        private static void Fail(Run run, Exception error)
        {
            Log(run, "operation_failed", error);
            Stop(run, "failed", error.GetType().Name + ": " + error.Message);
            if (run.Context.PendingTask == null || run.Context.PendingTask.IsCompleted) Finish(run, run.StopState, run.StopReason);
        }
        private static void Finish(Run run, string state, string error)
        {
            if (run.Status.terminal) return;
            // All entrances, including Editor exit, retain the original iterator/resources until its
            // dispatched worker actually completes. If updates cease, the exit log remains unverified.
            if (run.Context.PendingTask != null && !run.Context.PendingTask.IsCompleted)
            { Stop(run, state, error); return; }
            try { (run.Iterator as IDisposable)?.Dispose(); }
            catch (Exception cleanup) { run.Context.CleanupFailed = true; Log(run, "cleanup_failed", cleanup); error = (error ?? "") + " | cleanup: " + cleanup.Message; }
            finally { run.Iterator = null; run.Context.FrozenPlan = null; run.Authorization = null; run.Context.ReleaseGuard = null; }
            if (run.Context.CleanupFailed) state = "failed";
            run.Status.status = state; run.Status.error = error; run.Status.terminal = true;
            if (state != "completed" && state != "no_op")
            {
                if (run.Status.kind == "operation_preview") run.Status.coverage = "incomplete";
                foreach (var row in run.Items.Where(row => row.selected && row.status != "verified")) { row.status = "not_completed"; row.reason = error; }
            }
            run.Clock.Stop();
            if (run.Context.PendingTask?.IsCompleted == true)
            {
                if (run.Context.PendingTask.IsFaulted) Log(run, "pending_work_failed", run.Context.PendingTask.Exception);
                run.Context.PendingTask = null;
            }
            if (!Held(run) && !run.Context.CleanupFailed && run.Context.PendingTask == null)
            { run.Context.ResourcesHeld = null; active = null; }
        }
        private static void Log(Run run, string phase, Exception error)
        {
            var current = run.Items.FirstOrDefault(item => item.assetPath == run.Status.currentPath && item.status != "verified");
            string message = "[AssetProbe " + run.Status.operationId + "] " + phase + " task=" + run.Status.operationTaskId + " request=" + run.Status.requestId + " path=" + run.Status.currentPath +
                " object=" + current?.objectId + " field=" + current?.propertyPath + " saved=" + run.Status.savedCount + " verified=" + run.Status.verifiedCount +
                " unfinishedItems=" + run.Items.Count(item => item.selected && item.status != "verified");
            if (run.Failures != null)
            {
                if (phase == "operation_failed") run.Failures.Record(error, message);
                else if (phase == "cleanup_failed") run.Failures.RecordCleanup(error, message);
                else run.Failures.Additional(error, message);
                return;
            }
            try { if (SpriteReplaceService.FailureLogger != null) { SpriteReplaceService.FailureLogger(message, error); return; } }
            catch (Exception logging) { PackageDiagnostics.LogException("AssetProbe", logging); }
            PackageDiagnostics.LogException("AssetProbe", new InvalidOperationException(message, error));
        }
        private static bool Held(Run run) => run != null && (run.Context.ResourcesHeld?.Invoke() ?? false);
        private static AssetOperationStatus Snapshot(Run run)
        {
            var value = Copy(run.Status);
            value.elapsedSeconds = run.Clock.Elapsed.TotalSeconds; value.resultCount = run.Items.Count;
            value.directCount = run.Items.Count(item => item.kind == "direct" || item.kind == "effect");
            value.inheritedCount = run.Items.Count(item => item.kind == "inherited");
            value.blockedCount = run.Items.Count(item => item.kind == "blocked" && item.selected);
            value.selectedCount = run.Items.Count(item => item.selected && item.kind != "blocked" && item.kind != "inherited");
            value.cleanupPending = run.Context.CleanupFailed || run.StopState != null && (run.Context.PendingTask != null || Held(run));
            return value;
        }
        private static IAssetOperationAdapter Adapter(string id) => !string.IsNullOrEmpty(id) && Adapters.TryGetValue(id, out var adapter) ? adapter : throw new ArgumentException("operation_not_registered: " + id);
        private static Run Find(string id) => string.IsNullOrEmpty(id) ? null : Runs.TryGetValue(id, out var run) ? run : Runs.Values.FirstOrDefault(value => value.Status.requestId == id);
        private static Run Get(string id) => Find(id) ?? throw new ArgumentException("operation_not_found: 当前 domain 无此任务。");
        private static T Copy<T>(T value) => JsonUtility.FromJson<T>(JsonUtility.ToJson(value));
        private static void RequireMainThread() { if (Thread.CurrentThread.ManagedThreadId != MainThread) throw new InvalidOperationException("AssetOperationService 必须在 Unity 主线程调用。"); }
    }
}
