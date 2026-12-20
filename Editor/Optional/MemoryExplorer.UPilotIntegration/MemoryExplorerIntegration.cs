// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.MemoryExplorer
{
    public sealed class MemoryExplorerIntegration : IUPilotEditorExtension, IDisposable
    {
        [Serializable] private sealed class Message { public MemoryRequest payload; }
        [Serializable] private sealed class Receipt { public string requestId, fingerprint, serverLifecycleId; public MemoryTaskStatus status; }
        [Serializable] private sealed class Receipts { public List<Receipt> items = new List<Receipt>(); }
        private const string ReceiptKey = "UPilot.MemoryExplorer.Accepted.v1";
        private readonly Dictionary<string, Receipt> _accepted = new Dictionary<string, Receipt>();
        private readonly HashSet<string> _mcpOwners = new HashSet<string>();
        private UPilotBridge _bridge;
        private bool _disposed;
        public string Id => "memory-explorer";
        public MemoryExplorerIntegration()
        {
            string json = SessionState.GetString(ReceiptKey, "");
            if (json.Length > 0) foreach (var r in JsonUtility.FromJson<Receipts>(json)?.items ?? new List<Receipt>()) _accepted[r.requestId] = r;
            MemoryPluginRuntime.AdmissionFailure = Admission;
            MemoryPluginRuntime.ReportRoot = UPilotOutputPaths.Resolve(UPilotOutputPaths.MemoryExplorerReports, System.IO.Path.GetDirectoryName(Application.dataPath));
            string project = System.IO.Path.GetDirectoryName(Application.dataPath);
            MemoryPluginRuntime.CompleteOutput = (directory, budget) => {
                budget.Check();
                if (!UPilotOutputRetention.Complete(project, "memory:" + System.IO.Path.GetFileName(directory), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), directories: new[] { directory }))
                    throw new System.IO.IOException("Memory report retention registration failed.");
            };
            MemoryPluginRuntime.Completed += Completed;
        }
        public EditorExtensionSnapshot Observe()
        {
            var c = MemoryPluginRuntime.Capabilities();
            return new EditorExtensionSnapshot(Id, true, true, c.enabled, c.hasActiveWork, MemoryPluginRuntime.Backend?.CapturePending ?? false, c.cleanupPending, c.activeTaskId, c.reason);
        }
        public void SetEnabled(bool value) => MemoryPluginRuntime.SetEnabled(value);
        public void Open() => MemoryPluginRuntime.OpenWindow();
        public void Shutdown() => MemoryPluginRuntime.Interrupt();
        public static string Admission(bool capture)
        {
            var state = UStatusService.Current;
            if (state != UStatus.EditModeIdle && state != UStatus.EditModePausedIdle && (!(!capture && (state == UStatus.PlayModeIdle || state == UStatus.PlayModePausedIdle)))) return "StableEditorRequired:" + state;
            // Offline file analysis has no Unity/Flow effects and does not require a Bridge instance.
            if (!capture) return "";
            var work = UPilotEditorWorkAdmission.ObserveHostWork();
            return !work.Known || work.Busy ? "HostWorkUnavailable:" + work.Reason : "";
        }
        public static MemoryTaskStatus StartFlow(MemoryRequest request, string runId, string occurrenceId, string owner) =>
            StartFlow(request, runId, occurrenceId, owner, null);
        public static MemoryTaskStatus StartFlow(MemoryRequest request, string runId, string occurrenceId, string owner, PackageOperationFailures failures)
        {
            var state = UStatusService.Current;
            if (state != UStatus.EditModeIdle && state != UStatus.EditModePausedIdle) throw new InvalidOperationException("StableEditModeRequired:" + state);
            var work = UPilotEditorWorkAdmission.ObserveHostWorkForFlow(runId, occurrenceId);
            if (!work.Known || work.Busy) throw new InvalidOperationException("HostWorkUnavailable:" + work.Reason);
            var ownerCheck = UPilotEditorWorkAdmission.CaptureFlowOwner(runId, occurrenceId);
            return MemoryPluginRuntime.Start(request, owner, ownerCheck, failures);
        }
        public void RegisterCommands(UPilotBridge bridge)
        {
            _bridge = bridge;
            foreach (string name in new[] { "capabilities", "start", "status", "results", "cancel", "query", "object", "close", "acquire" })
            {
                string command = "memory." + name;
                bool starts = name == "start" || name == "query" || name == "object";
                bridge.Router.Register(new CommandDescriptor(command, "memory", !starts, false,
                    starts ? "edit_mode" : "any", "memory-explorer"),
                    (id, json, token) => Respond(id, command, json, token));
            }
        }
        private string Lifetime()
        {
            string id = _bridge?.AuthenticatedServerLifecycleId;
            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("SERVER_LIFECYCLE_UNKNOWN"); return id;
        }
        private object Dispatch(string command, MemoryRequest request)
        {
            if (command == "memory.capabilities" || command == "memory.status" && string.IsNullOrEmpty(request?.taskId)) return MemoryPluginRuntime.Capabilities();
            if (request == null) throw new ArgumentException("MEMORY_PAYLOAD_REQUIRED");
            string owner = "mcp:" + Lifetime();
            _mcpOwners.Add(owner);
            if (command == "memory.start" || command == "memory.query" || command == "memory.object")
            {
                if (request.expectedServerLifecycleId != Lifetime() || request.serverLifecycleId != Lifetime()) throw new InvalidOperationException("SERVER_LIFECYCLE_MISMATCH");
                if (command == "memory.query") request.kind = "query";
                if (command == "memory.object") request.kind = "object";
                string fingerprint = JsonUtility.ToJson(request);
                if (_accepted.TryGetValue(request.requestId ?? "", out var previous))
                {
                    if (previous.fingerprint != fingerprint || previous.serverLifecycleId != Lifetime()) throw new InvalidOperationException("REQUEST_ID_CONFLICT");
                    return Status(previous.requestId);
                }
                if (_accepted.Count >= 128) throw new InvalidOperationException("MEMORY_SESSION_HISTORY_FULL");
                if (!Guid.TryParse(request.requestId, out _)) throw new ArgumentException("REQUEST_ID_INVALID");
                var r = new Receipt { requestId = request.requestId, fingerprint = fingerprint, serverLifecycleId = Lifetime(),
                    status = new MemoryTaskStatus { taskId = request.requestId, kind = request.kind, status = "interrupted", terminal = true,
                        cleanup = "unverified", error = "Editor domain changed; no task was replayed.", timeoutSeconds = request.timeoutSeconds } };
                _accepted.Add(r.requestId, r); Save();
                try { return MemoryPluginRuntime.Start(request, owner); }
                catch { _accepted.Remove(r.requestId); Save(); throw; }
            }
            if (command == "memory.status") return Status(request.taskId);
            if (command == "memory.cancel") return MemoryPluginRuntime.Cancel(request.taskId, owner);
            if (command == "memory.results") return MemoryPluginRuntime.Results(request.queryId ?? request.taskId, owner, request.cursor, request.pageSize);
            if (command == "memory.close") { MemoryPluginRuntime.Close(request.snapshotId, request.leaseId, owner); return new MemoryTaskStatus { status = "closed", terminal = true, cleanup = "verified" }; }
            if (command == "memory.acquire")
            {
                if (request.expectedServerLifecycleId != Lifetime() || request.serverLifecycleId != Lifetime()) throw new InvalidOperationException("SERVER_LIFECYCLE_MISMATCH");
                return new MemoryTaskStatus { taskId = request.requestId, snapshotId = request.snapshotId, leaseId = MemoryPluginRuntime.Acquire(request.snapshotId, owner, request.requestId), status = "opened", terminal = true };
            }
            throw new ArgumentException("MEMORY_COMMAND_UNSUPPORTED");
        }
        private MemoryTaskStatus Status(string id)
        {
            if (!_accepted.TryGetValue(id ?? "", out var receipt) || receipt.serverLifecycleId != Lifetime()) throw new ArgumentException("MEMORY_TASK_OWNER_MISMATCH");
            try { return MemoryPluginRuntime.Status(id); }
            catch (ArgumentException) when (_accepted.TryGetValue(id ?? "", out _)) { return _accepted[id].status; }
        }
        private void Completed(MemoryTaskStatus status)
        {
            if (!_accepted.TryGetValue(status.taskId, out var receipt)) return;
            receipt.status = status; Save();
        }
        private void Save()
        {
            string json = JsonUtility.ToJson(new Receipts { items = _accepted.Values.ToList() });
            if (System.Text.Encoding.UTF8.GetByteCount(json) > 256 * 1024) throw new InvalidOperationException("MEMORY_RECEIPT_LIMIT");
            SessionState.SetString(ReceiptKey, json);
        }
        private async Task Respond(string id, string command, string json, CancellationToken token)
        {
            try
            {
                var request = JsonUtility.FromJson<Message>(json)?.payload;
                var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                var registration = token.Register(() => completion.TrySetCanceled());
                _bridge.EnqueueTracked(id, () => {
                    if (completion.Task.IsCompleted) { registration.Dispose(); return; }
                    try { completion.TrySetResult(Dispatch(command, request)); }
                    catch (Exception ex) { completion.TrySetException(ex); }
                    finally { registration.Dispose(); }
                }, reason => { registration.Dispose(); completion.TrySetException(new InvalidOperationException("MEMORY_ADMISSION_REVOKED:" + reason)); });
                await MemoryWireResponse.Send(await completion.Task,
                    value => _bridge.SendResultAsync(id, command, value, token),
                    value => _bridge.SendResultAsync(id, command, value, token),
                    value => _bridge.SendResultAsync(id, command, value, token));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { await _bridge.SendErrorAsync(id, "MEMORY_FAILED", error.Message, token, command, errorDetail: null, exception: error); }
        }
        public void ServiceLifetimeChanged()
        {
            foreach (string owner in _mcpOwners.Concat(_accepted.Values.Where(value => !string.IsNullOrEmpty(value.serverLifecycleId)).Select(value => "mcp:" + value.serverLifecycleId)).Distinct().ToArray())
                MemoryPluginRuntime.InterruptOwner(owner);
            _mcpOwners.Clear();
        }
        public void Dispose()
        {
            if (_disposed) return; _disposed = true; Shutdown();
            MemoryPluginRuntime.Completed -= Completed;
            if (MemoryPluginRuntime.AdmissionFailure == Admission) MemoryPluginRuntime.AdmissionFailure = null;
            MemoryPluginRuntime.CompleteOutput = null;
        }
    }
    /// <summary>Keep concrete generic payloads at the JsonUtility protocol boundary.</summary>
    public static class MemoryWireResponse
    {
        public static Task Send(object value, Func<MemoryCapabilities, Task> capabilities, Func<MemoryTaskStatus, Task> status, Func<MemoryPage, Task> page)
        {
            if (value is MemoryCapabilities c) return capabilities(c);
            if (value is MemoryTaskStatus s) return status(s);
            if (value is MemoryPage p) return page(p);
            throw new InvalidOperationException("MEMORY_WIRE_RESULT_TYPE_UNSUPPORTED");
        }
    }
    [InitializeOnLoad]
    internal static class MemoryExplorerBootstrap
    {
        private static MemoryExplorerIntegration _module;
        private static IDisposable _registration, _lifecycle;
        private static string _lifetime;
        static MemoryExplorerBootstrap()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            try
            {
                _module = new MemoryExplorerIntegration(); _registration = UPilotEditorExtensions.Register(_module);
                _lifecycle = UPilotMcpServerManager.Instance.SubscribeLifecycle(Changed, out var initial); _lifetime = initial.ServiceLifetime;
                EditorApplication.delayCall += Register; AssemblyReloadEvents.beforeAssemblyReload += Dispose; EditorApplication.quitting += Dispose;
            }
            catch (Exception ex) { CodingRiver.UPilot.Logger.LogException(ex); Dispose(); }
        }
        private static void Register() => _module?.RegisterCommands(UPilotBridge.Instance);
        private static void Changed(LifecycleChanged change)
        {
            if (!string.IsNullOrEmpty(_lifetime) && _lifetime != change.Snapshot.ServiceLifetime) _module?.ServiceLifetimeChanged();
            _lifetime = change.Snapshot.ServiceLifetime;
            if (change.Snapshot.State == LifecycleState.Ready) Register();
        }
        private static void Dispose() { EditorApplication.delayCall -= Register; _lifecycle?.Dispose(); _registration?.Dispose(); _module?.Dispose(); }
    }
}
