// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Codingriver.AssetProbe.Editor;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.AssetProbe
{
    /// <summary>Optional adapter. The core depends only on IUPilotEditorExtension, never this assembly.</summary>
    public sealed partial class AssetProbeIntegration : IUPilotEditorExtension
    {
        [Serializable] private sealed class Accepted
        {
            public string scanId, fingerprint, serverLifecycleId;
            public AuditRunStatus interrupted;
        }
        [Serializable] private sealed class SessionReceipts { public List<Accepted> items = new List<Accepted>(); }
        private const string ReceiptKey = "UPilot.AssetProbe.Accepted.v1";

        // Unity's MenuItem attribute can disable a command but cannot hide it.
        private const string WorkbenchMenuPath = "UPilot/资产工作台";
        private delegate void AddMenuItem(string path, string shortcut, bool isChecked, int priority,
            Action execute, Func<bool> validate);
        private static readonly AddMenuItem AddEditorMenuItem = BindMenuMethod<AddMenuItem>("AddMenuItem");
        private static readonly Action<string> RemoveEditorMenuItem = BindMenuMethod<Action<string>>("RemoveMenuItem");
        private static bool s_menuApiWarningLogged;
        private bool _workbenchMenuRegistered;

        private sealed class Retained
        {
            internal AssetProbeStoredReport Snapshot;
            internal AssetProbeReportReceipt Receipt = new AssetProbeReportReceipt();
            internal Task<AssetProbeReportReceipt> Writer;
            internal System.Diagnostics.Stopwatch ReportClock;
            internal double ReportBudget;
        }
        private readonly Dictionary<string, Accepted> _accepted = new Dictionary<string, Accepted>(StringComparer.Ordinal);
        private readonly Dictionary<string, Retained> _retained = new Dictionary<string, Retained>(StringComparer.Ordinal);
        private readonly Queue<string> _history = new Queue<string>();
        private readonly string _project;
        private UPilotBridge _bridge;
        private bool _disposed;

        public string Id => "assetprobe";

        public AssetProbeIntegration()
        {
            _project = Path.GetFullPath(Path.GetDirectoryName(Application.dataPath));
            string receipts = SessionState.GetString(ReceiptKey, "");
            if (!string.IsNullOrEmpty(receipts))
                foreach (var item in JsonUtility.FromJson<SessionReceipts>(receipts)?.items ?? new List<Accepted>())
                    _accepted.Add(item.scanId, item);
            AuditPluginRuntime.AdmissionFailure = AdmissionFailure;
            AuditPluginRuntime.Completed += Completed;
            BindOperationIntegration();
            EditorApplication.update += ObserveWriters;
        }

        public void RegisterCommands(UPilotBridge bridge)
        {
            if (_disposed) return;
            _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            bridge.Router.Register(new CommandDescriptor("assetprobe.scan", "assetprobe", false, false, "edit_mode", "assetprobe"), HandleScan);
            bridge.Router.Register(new CommandDescriptor("assetprobe.status", "assetprobe", feature: "assetprobe"), HandleStatus);
            bridge.Router.Register(new CommandDescriptor("assetprobe.results", "assetprobe", feature: "assetprobe"), HandleResults);
            bridge.Router.Register(new CommandDescriptor("assetprobe.cancel", "assetprobe", feature: "assetprobe"), HandleCancel);
            RegisterOperationCommands(bridge);
        }

        public EditorExtensionSnapshot Observe()
        {
            var value = AuditPluginRuntime.Observe();
            var operation = ObserveActiveOperation();
            bool writing = _retained.Values.Any(x => x.Writer != null && !x.Writer.IsCompleted);
            return new EditorExtensionSnapshot(Id, true, value.available, value.enabled,
                value.hasActiveWork || operation.hasActiveWork || writing,
                value.holdsUnityResources || operation.holdsUnityResources, value.cleanupPending || operation.cleanupPending,
                operation.hasActiveWork ? operation.operationTaskId : value.scanId, writing ? "reporting" : value.status);
        }
        public void SetEnabled(bool enabled)
        {
            if (!enabled) SetWorkbenchMenuVisible(false);
            AuditPluginRuntime.SetEnabled(enabled);
            if (enabled) SetWorkbenchMenuVisible(true);
        }

        public void Open() => AuditPluginRuntime.OpenWindow();

        public void Shutdown()
        {
            SetWorkbenchMenuVisible(false);
            AuditPluginRuntime.Interrupt("plugin_shutdown");
        }

        private static T BindMenuMethod<T>(string name) where T : Delegate =>
            Delegate.CreateDelegate(typeof(T), typeof(Menu), name, false, false) as T;

        private void SetWorkbenchMenuVisible(bool visible)
        {
            if (_workbenchMenuRegistered == visible) return;
            if (AddEditorMenuItem == null || RemoveEditorMenuItem == null)
            {
                if (!s_menuApiWarningLogged)
                {
                    s_menuApiWarningLogged = true;
                    CodingRiver.UPilot.Logger.LogWarning("AssetProbe", "[AssetProbe] 当前 Unity 版本无法注册资产工作台菜单，请从 UPilot 高级设置打开。");
                }
                return;
            }

            try
            {
                if (visible)
                {
                    AddEditorMenuItem(WorkbenchMenuPath, "", false, 104,
                        () => UPilotEditorExtensions.Open(Id), () => UPilotEditorExtensions.Observe(Id).Enabled);
                }
                else RemoveEditorMenuItem(WorkbenchMenuPath);
                _workbenchMenuRegistered = visible;
            }
            catch (Exception error)
            {
                CodingRiver.UPilot.Logger.LogException(new InvalidOperationException("[AssetProbe] 更新资产工作台菜单失败。", error));
            }
        }

        public static string AdmissionFailure()
        {
            var state = UStatusService.Current;
            if (state != UStatus.EditModeIdle && state != UStatus.EditModePausedIdle) return "StableEditModeRequired:" + state;
            var host = UPilotEditorWorkAdmission.ObserveHostWork();
            return !host.Known || host.Busy ? "HostWorkUnavailable:" + host.Reason : "";
        }

        public AssetProbeCatalog Catalog()
        {
            var value = Observe();
            var audit = AuditPluginRuntime.Observe();
            var operation = ObserveActiveOperation();
            string reason = !value.Enabled ? "PluginDisabled" : value.BlocksNewWork ? "PluginBusy" : AdmissionFailure();
            return new AssetProbeCatalog {
                enabled = value.Enabled, callableNow = string.IsNullOrEmpty(reason), reason = reason,
                uguiAvailable = AuditPluginRuntime.Observe().uguiAvailable,
                hasActiveWork = value.HasActiveWork, cleanupPending = value.CleanupPending, activeScanId = audit.scanId,
                activeWorkId = operation.hasActiveWork ? operation.operationTaskId : audit.scanId,
                activeWorkKind = operation.hasActiveWork ? CurrentOperationStatus(operation.operationTaskId).kind :
                    !string.IsNullOrEmpty(audit.scanId) ? "audit" : audit.status == "writing" ? "collider-edit" : "",
                operationCapabilities = OperationsCatalog(),
                supportedAudits = Enum.GetValues(typeof(AuditMode)).Cast<AuditMode>().Where(x => (int)x < 16 || (int)x > 18)
                    .Select(x => new AssetProbeAuditCapability { auditType = x.ToString(), scopes = AssetProbeWire.Scopes(x),
                        allowedOptions = AssetProbeCatalogOptions.Allowed(x.ToString()),
                        views = x == AuditMode.DependencyManifest || x == AuditMode.CleanupCandidates || (int)x >= 4 && (int)x <= 6 || x == AuditMode.PrefabVariant || x == AuditMode.SceneObjectReference || x == AuditMode.SceneObjectStatistics
                            ? new[] { "detail" } : new[] { "detail", "prefabSummary" } }).ToArray()
            };
        }

        public AssetProbeStatus Start(AssetProbeRequest payload)
        {
            var request = AssetProbeWire.ToAuditRequest(payload);
            string fingerprint = AssetProbeResultsStore.Hash(System.Text.Encoding.UTF8.GetBytes(JsonUtility.ToJson(request)));
            if (_accepted.TryGetValue(request.scanId, out var previous))
            {
                if (previous.fingerprint != fingerprint || previous.serverLifecycleId != payload.expectedServerLifecycleId)
                    throw new InvalidOperationException("SCAN_ID_CONFLICT: scanId was already accepted with different input.");
                return CurrentStatus(request.scanId);
            }
            string lifetime = _bridge?.AuthenticatedServerLifecycleId;
            if (string.IsNullOrEmpty(lifetime) || lifetime != payload.expectedServerLifecycleId || lifetime != payload.serverLifecycleId)
                throw new InvalidOperationException("SERVER_LIFECYCLE_MISMATCH: refresh unity_mcp_status before starting a scan.");
            if (_accepted.Count >= 128) throw new InvalidOperationException("SCAN_HISTORY_FULL: this Editor session has accepted 128 requests.");
            if (_retained.ContainsKey(request.scanId)) throw new InvalidOperationException("SCAN_ID_CONFLICT: a terminal snapshot already exists.");
            var accepted = new Accepted { scanId = request.scanId, fingerprint = fingerprint, serverLifecycleId = lifetime,
                interrupted = new AuditRunStatus { scanId = request.scanId, mode = request.mode, status = "interrupted", terminal = true,
                    reason = "Editor domain changed; original execution was not restored.", cleanupState = "unverified", coverage = "partial",
                    projectPath = _project, timeoutSeconds = request.timeoutSeconds } };
            // Save only an Editor-session tombstone, not a request queue or a resumable operation.
            _accepted.Add(request.scanId, accepted);
            try { SaveSessionReceipts(); return StatusValue(AuditPluginRuntime.Start(request)); }
            catch { _accepted.Remove(request.scanId); SaveSessionReceipts(); throw; }
        }

        public AssetProbeStatus CurrentStatus(string scanId)
        {
            scanId = AssetProbeWire.RequireScanId(scanId);
            if (_retained.TryGetValue(scanId, out var terminal)) return StatusValue(terminal.Snapshot.scan);
            try { return StatusValue(AuditPluginRuntime.Status(scanId)); }
            catch (ArgumentException) when (_accepted.TryGetValue(scanId, out var prior)) { return StatusValue(prior.interrupted); }
        }

        public AssetProbeStatus Cancel(string scanId)
        {
            var current = CurrentStatus(scanId);
            return current.terminal ? current : StatusValue(AuditPluginRuntime.Cancel(current.scanId));
        }

        private AssetProbeStatus StatusValue(AuditRunStatus scan)
        {
            _retained.TryGetValue(scan.scanId, out var terminal);
            return new AssetProbeStatus { scanId = scan.scanId, status = scan.status, terminal = scan.terminal,
                scan = scan, snapshotId = terminal?.Snapshot.snapshotId ?? "",
                report = terminal?.Receipt ?? new AssetProbeReportReceipt { state = "not_started" } };
        }

        private void Completed(AuditRunStatus status)
        {
            if (_retained.ContainsKey(status.scanId)) return;
            var reportClock = System.Diagnostics.Stopwatch.StartNew();
            double reportBudget = Math.Min(15, status.timeoutSeconds - status.elapsedSeconds);
            if (_accepted.TryGetValue(status.scanId, out var receipt))
            {
                // Keep the real compact terminal outcome if its larger report is later evicted/expired.
                receipt.interrupted = new AuditRunStatus { scanId = status.scanId, mode = status.mode,
                    status = status.status, terminal = status.terminal, reason = status.reason,
                    coverage = status.coverage, cleanupState = status.cleanupState, resultCount = status.resultCount,
                    failedCount = status.failedCount, incompleteCount = status.incompleteCount,
                    ignoredCount = status.ignoredCount, skippedCount = status.skippedCount,
                    timeoutSeconds = status.timeoutSeconds, elapsedSeconds = status.elapsedSeconds, projectPath = status.projectPath };
                SaveSessionReceipts();
            }
            var snapshot = new AssetProbeStoredReport { scanId = status.scanId, scan = status,
                snapshotId = Guid.NewGuid().ToString("D"), items = AuditPluginRuntime.Snapshot(status.scanId).items,
                serverLifecycleId = _accepted.TryGetValue(status.scanId, out var accepted) ? accepted.serverLifecycleId : "" };
            var item = new Retained { Snapshot = snapshot, ReportClock = reportClock, ReportBudget = reportBudget };
            _retained.Add(status.scanId, item);
            _history.Enqueue(status.scanId);
            item.Writer = AssetProbeResultsStore.WriteAsync(_project, snapshot, reportBudget - reportClock.Elapsed.TotalSeconds);
            item.Receipt.workerPending = true;
        }

        private void ObserveWriters()
        {
            foreach (var item in _retained.Values)
            {
                if (item.Writer == null) continue;
                if (!item.Writer.IsCompleted)
                {
                    if (item.ReportClock.Elapsed.TotalSeconds >= item.ReportBudget)
                    { item.Receipt.state = "timed_out"; item.Receipt.error = "Report budget expired; the in-flight filesystem operation has not terminated."; }
                    continue;
                }
                try { item.Receipt = item.Writer.GetAwaiter().GetResult(); } // proven complete; no synchronous wait
                catch (Exception ex)
                {
                    CodingRiver.UPilot.Logger.LogException(ex);
                    item.Receipt = new AssetProbeReportReceipt { state = "failed", error = ex.Message };
                }
                item.Writer = null;
            }
            while (_history.Count > 8)
            {
                string id = _history.Peek();
                if (_retained.TryGetValue(id, out var entry) && entry.Writer != null) break;
                _history.Dequeue();
                _retained.Remove(id);
            }
        }

        private async Task EnsureRetained(string id, string scanId, CancellationToken token)
        {
            bool known = await OnMain(id, () => _retained.ContainsKey(scanId), token);
            if (known) return;
            var archived = await AssetProbeResultsStore.ReadAsync(_project, scanId);
            if (archived == null) return;
            await OnMain(id, () => {
                if (!_retained.ContainsKey(scanId))
                {
                    _retained.Add(scanId, new Retained { Snapshot = archived,
                        Receipt = new AssetProbeReportReceipt { state = "retained", path = UPilotOutputPaths.Resolve(UPilotOutputPaths.AssetProbeReports + "/" + scanId + "/report.json", _project) } });
                    _history.Enqueue(scanId);
                }
                return true;
            }, token);
        }

        private Task HandleScan(string id, string json, CancellationToken token) => Respond(id, "assetprobe.scan", async () => {
            var payload = AssetProbeWire.ReadScanRequest(json);
            string scanId = AssetProbeWire.RequireScanId(payload?.scanId);
            // Read-only archive lookup rejects accidental UUID reuse after Domain Reload; no work is restored.
            await EnsureRetained(id, scanId, token);
            return await OnMain(id, () => Start(payload), token);
        }, token);

        private Task HandleStatus(string id, string json, CancellationToken token)
        {
            string scanId = JsonUtility.FromJson<AssetProbeIdMessage>(json)?.payload?.scanId;
            if (string.IsNullOrEmpty(scanId)) return Respond(id, "assetprobe.status", () => OnMain(id, () => Catalog(), token), token);
            return Respond(id, "assetprobe.status", async () => {
                scanId = AssetProbeWire.RequireScanId(scanId);
                await EnsureRetained(id, scanId, token);
                return await OnMain(id, () => CurrentStatus(scanId), token);
            }, token);
        }

        private Task HandleResults(string id, string json, CancellationToken token) => Respond(id, "assetprobe.results", async () => {
            // DataContract JSON preserves nullable filter booleans; JsonUtility cannot distinguish null/false.
            var query = AssetProbeWire.ReadStructured<AssetProbeResultsMessage>(json)?.payload;
            string scanId = AssetProbeWire.RequireScanId(query?.scanId);
            await EnsureRetained(id, scanId, token);
            var snapshot = await OnMain(id, () => {
                if (!_retained.TryGetValue(scanId, out var entry)) throw new InvalidOperationException("RESULTS_NOT_TERMINAL: observe status before requesting immutable pages.");
                return entry.Snapshot;
            }, token);
            return await Task.Run(() => AssetProbeResultsStore.Page(snapshot, query), token);
        }, token);

        private Task HandleCancel(string id, string json, CancellationToken token) => Respond(id, "assetprobe.cancel", async () => {
            string scanId = AssetProbeWire.RequireScanId(JsonUtility.FromJson<AssetProbeIdMessage>(json)?.payload?.scanId);
            await EnsureRetained(id, scanId, token);
            return await OnMain(id, () => Cancel(scanId), token);
        }, token);

        private async Task Respond<T>(string id, string command, Func<Task<T>> action, CancellationToken token)
        {
            try { await _bridge.SendResultAsync(id, command, await action(), token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "ASSETPROBE_FAILED", ex.Message, token, command, errorDetail: null, exception: ex);
            }
        }

        private Task<T> OnMain<T>(string id, Func<T> action, CancellationToken token)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = token.Register(() => completion.TrySetCanceled());
            try
            {
                _bridge.EnqueueTracked(id, () => {
                    if (completion.Task.IsCompleted) { registration.Dispose(); return; }
                    try { completion.TrySetResult(action()); }
                    catch (Exception ex) { completion.TrySetException(ex); }
                    finally { registration.Dispose(); }
                }, reason => {
                    completion.TrySetException(new InvalidOperationException("ASSETPROBE_ADMISSION_REVOKED:" + reason));
                    registration.Dispose();
                });
            }
            catch (Exception ex) { registration.Dispose(); completion.TrySetException(ex); }
            return completion.Task;
        }

        public void Dispose()
        {
            if (_disposed) return;
            Shutdown();
            ObserveWriters();
            _disposed = true;
            AuditPluginRuntime.Completed -= Completed;
            if (AuditPluginRuntime.AdmissionFailure == AdmissionFailure) AuditPluginRuntime.AdmissionFailure = null;
            UnbindOperationIntegration();
            EditorApplication.update -= ObserveWriters;
        }

        private void SaveSessionReceipts()
        {
            string json = JsonUtility.ToJson(new SessionReceipts { items = _accepted.Values.ToList() });
            if (System.Text.Encoding.UTF8.GetByteCount(json) > 256 * 1024) throw new InvalidOperationException("SCAN_HISTORY_FULL: Editor session receipt budget exceeded.");
            SessionState.SetString(ReceiptKey, json);
        }

        public void ServiceLifetimeChanged()
        {
            var active = AuditPluginRuntime.Observe();
            if (!string.IsNullOrEmpty(active.scanId) && _accepted.ContainsKey(active.scanId))
                AuditPluginRuntime.InterruptAuditOnly("service_lifetime_changed");
            InterruptBridgeOperation();
        }
    }

    [InitializeOnLoad]
    internal static class AssetProbeBootstrap
    {
        private static AssetProbeIntegration _module;
        private static IDisposable _registration, _lifecycle;
        private static string _serviceLifetime;
        static AssetProbeBootstrap()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            try
            {
                _module = new AssetProbeIntegration();
                _registration = UPilotEditorExtensions.Register(_module);
                _lifecycle = UPilotMcpServerManager.Instance.SubscribeLifecycle(Changed, out var initial);
                _serviceLifetime = initial.ServiceLifetime;
                EditorApplication.delayCall += Register;
                AssemblyReloadEvents.beforeAssemblyReload += Dispose;
                EditorApplication.quitting += Dispose;
            }
            catch (Exception ex)
            {
                CodingRiver.UPilot.Logger.LogException(ex);
                // No scan can be admitted during bootstrap; release only registrations acquired here.
                try { Dispose(); }
                catch (Exception cleanup) { CodingRiver.UPilot.Logger.LogException(cleanup); }
            }
        }
        private static void Register() => _module?.RegisterCommands(UPilotBridge.Instance);
        private static void Changed(LifecycleChanged change)
        {
            // Compare only owner-issued service lifetime. Reconnect/session changes never restart or replay a scan.
            if (!string.IsNullOrEmpty(_serviceLifetime) && change.Snapshot.ServiceLifetime != _serviceLifetime)
                _module?.ServiceLifetimeChanged();
            _serviceLifetime = change.Snapshot.ServiceLifetime;
            if (change.Snapshot.State == LifecycleState.Ready) Register();
        }
        private static void Dispose()
        {
            EditorApplication.delayCall -= Register;
            _lifecycle?.Dispose(); _lifecycle = null;
            _registration?.Dispose(); _registration = null;
            _module?.Dispose(); _module = null;
        }
    }
}
