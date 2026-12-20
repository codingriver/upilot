// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    internal sealed class ServiceRestartRequest
    {
        public string maintenanceId, target, reason, expectedProjectPath, expectedBridgeSessionId;
        public string expectedMaintenanceId = "";
        public string restartMode = "hard", reservationGeneration = "";
        public long deadlineAtUtcMs;
        public int expectedServerProcessId;
    }

    [Serializable]
    internal sealed class ServiceRestartMessage { public ServiceRestartRequest payload; }

    [Serializable]
    internal sealed class ServiceMaintenanceRecord
    {
        public int schemaVersion = 1;
        public int serviceOperationContract = 2;
        public string maintenanceId, projectPath, target, reason, expectedMaintenanceId;
        public string restartMode = "hard", reservationGeneration = "";
        public string status = "accepted", phase = "accepted", errorCode = "", error = "", failurePhase = "";
        public string nextAction = "Reconnect and inspect aiServiceMaintenance; do not replay this request.";
        public string oldBridgeSessionId, newBridgeSessionId = "", serverRestartId = "";
        public int unityProcessId, oldServerProcessId, newServerProcessId, restartTimeoutSeconds;
        public long acceptedAtUtcMs, deadlineAtUtcMs, endedAtUtcMs;
        public bool stopAttempted, startAttempted, readOnlyVerified;
        public bool healthVerified;
        public int healthProbeCount;
        public long healthProbeStartedAtUtcMs, healthProbeElapsedMs;
        public string healthProbeError = "";
        public bool affectedWorkComplete;
        public bool humanConfirmed, queueReset;
        public string queueResetError = "";
        public bool underlyingExecutionStopped; // Not asserted by resetting UPilot.
        public string[] affectedCommandIds = Array.Empty<string>();
        public string[] affectedComponents;
        public bool Active => status == "accepted" || status == "running";

        internal bool Expire(long now)
        {
            if (!Active || now < deadlineAtUtcMs) return false;
            Finish("timed_out", "SERVICE_RESTART_TIMEOUT",
                phase == "health_query" && !healthVerified && deadlineAtUtcMs - acceptedAtUtcMs == 600000
                    ? UPilotServerRestartDiagnostics.HealthTimeoutMessage + " 最近错误：" + healthProbeError
                    : "重启验证期限已到；未通过：" + phase + "。最近错误：" + healthProbeError, now);
            return true;
        }

        internal void Finish(string terminal, string code, string message, long now)
        {
            if (!Active) return;
            // A late success cannot turn an expired operation into a successful one.
            failurePhase = terminal == "succeeded" ? "" : phase;
            status = terminal;
            errorCode = code;
            error = message;
            endedAtUtcMs = now;
            nextAction = terminal == "succeeded" ? "Refresh the client tool list if needed; do not replay business."
                : "Inspect current service identity and the original task results before any new maintenance.";
        }
    }

    internal sealed class ServiceMaintenanceException : Exception
    {
        internal readonly string Code;
        internal ServiceMaintenanceException(string code, string message, Exception innerException = null) : base(message, innerException) { Code = code; }
    }

    // The journal and deadline rules are independent of Unity so tests never stop real services.
    internal sealed class ServiceMaintenanceJournal
    {
        private readonly string _path;
        private readonly Func<long> _now;
        internal ServiceMaintenanceRecord Current { get; private set; }
        internal string LoadError { get; private set; }
        private string DiagnosticScope => "maintenance-journal|" + _path;

        internal ServiceMaintenanceJournal(string path, Func<long> now)
        {
            _path = path;
            _now = now;
            try
            {
                if (!File.Exists(path)) return;
                var json = File.ReadAllText(path);
                Current = JsonUtility.FromJson<ServiceMaintenanceRecord>(json);
                if (Current == null || Current.schemaVersion != 1 || Current.serviceOperationContract != 2 || !json.Contains("\"serviceOperationContract\"") || string.IsNullOrEmpty(Current.maintenanceId) ||
                    Current.deadlineAtUtcMs <= Current.acceptedAtUtcMs ||
                    !new[] { "accepted", "running", "succeeded", "failed", "timed_out" }.Contains(Current.status))
                    throw new InvalidDataException("Invalid maintenance record.");
                Current.restartMode = NormalizeMode(Current.restartMode);
                if (Current.restartMode != "hard" && Current.restartMode != "soft")
                    throw new InvalidDataException("Invalid maintenance restart mode.");
            }
            catch (Exception ex)
            {
                Current = null;
                LoadError = ex.Message;
                ReportStorageFailure("read", ex);
            }
        }

        internal ServiceMaintenanceRecord FindDuplicate(ServiceRestartRequest request)
        {
            if (LoadError != null)
                throw new ServiceMaintenanceException("SERVICE_RESTART_RECOVERY_REQUIRED", LoadError);
            if (Current?.maintenanceId != request.maintenanceId) return null;
            if (Current.target != request.target || Current.reason != request.reason ||
                Current.restartMode != NormalizeMode(request.restartMode) ||
                Current.expectedMaintenanceId != request.expectedMaintenanceId ||
                !SamePath(Current.projectPath, request.expectedProjectPath) ||
                Current.oldServerProcessId != request.expectedServerProcessId ||
                Current.oldBridgeSessionId != request.expectedBridgeSessionId)
                throw new ServiceMaintenanceException("SERVICE_RESTART_REQUEST_CONFLICT", "Maintenance ID was reused with different arguments.");
            return Current;
        }

        internal ServiceMaintenanceRecord Accept(ServiceRestartRequest request, int timeout, int unityPid, string[] affected, bool humanConfirmed = false)
        {
            // A human-confirmed emergency reset must not depend on a readable old archive.
            // MCP requests still require the exact previously observed identity.
            var archiveError = LoadError;
            if (humanConfirmed && LoadError != null) { LoadError = null; Current = null; }
            var duplicate = FindDuplicate(request);
            if (duplicate != null) return duplicate;
            var mode = NormalizeMode(request.restartMode);
            if (Current?.Active == true)
            {
                if (Current.restartMode != mode)
                    throw new ServiceMaintenanceException("SERVICE_RESTART_BUSY", "A restart with another mode is already active.");
                return Current;
            }
            // Compare-and-set prevents an old request from becoming a new restart after journal replacement.
            if ((request.expectedMaintenanceId ?? "") != (Current?.maintenanceId ?? ""))
                throw new ServiceMaintenanceException("SERVICE_RESTART_IDENTITY_CHANGED", "Latest maintenance identity changed; inspect status.");
            var now = _now();
            timeout = Math.Max(30, Math.Min(600, timeout));
            long deadline = checked(now + timeout * 1000L);
            if (mode == "soft")
            {
                if (string.IsNullOrEmpty(request.reservationGeneration) ||
                    request.deadlineAtUtcMs <= now || request.deadlineAtUtcMs > now + 600000)
                    throw new ServiceMaintenanceException("SERVICE_RESTART_TIMEOUT", "The original soft restart deadline or reservation is invalid.");
                deadline = request.deadlineAtUtcMs;
            }
            var record = new ServiceMaintenanceRecord
            {
                serviceOperationContract = 2,
                maintenanceId = request.maintenanceId, projectPath = Path.GetFullPath(request.expectedProjectPath),
                target = request.target, reason = request.reason, expectedMaintenanceId = request.expectedMaintenanceId ?? "",
                restartMode = mode, reservationGeneration = request.reservationGeneration ?? "",
                oldServerProcessId = request.expectedServerProcessId, oldBridgeSessionId = request.expectedBridgeSessionId,
                unityProcessId = unityPid, restartTimeoutSeconds = timeout, acceptedAtUtcMs = now,
                deadlineAtUtcMs = deadline, affectedCommandIds = affected ?? Array.Empty<string>(),
                affectedWorkComplete = false, humanConfirmed = humanConfirmed,
                queueResetError = archiveError == null ? "" : "Previous journal: " + archiveError,
                affectedComponents = new[] { "server", "bridge" },
            };
            Current = record;
            Save();
            return record;
        }

        internal static string NormalizeMode(string mode) => string.IsNullOrEmpty(mode) ? "hard" : mode;

        internal bool Expire(bool reportFailure = true)
        {
            if (Current?.Expire(_now()) != true) return false;
            if (reportFailure) ReportTerminal(Current);
            Save();
            return true;
        }

        internal void Save()
        {
            if (Current == null) return;
            try
            {
                Write(Current);
                Logger.CloseDiagnostics(DiagnosticScope);
            }
            catch (Exception ex)
            {
                Current.queueResetError = "Journal: " + ex.Message;
                ReportStorageFailure("write", ex);
            }
        }

        private void ReportStorageFailure(string operation, Exception exception) =>
            Logger.ReportFailure("SERVICE", $"维护记录{operation}失败 path={_path} maintenanceId={Current?.maintenanceId ?? "unknown"}",
                exception, DiagnosticScope, fingerprint: operation + "|" + Current?.maintenanceId);

        internal static string MaintenanceScope(ServiceMaintenanceRecord record) => "maintenance|" + record.maintenanceId;

        internal static void ReportTerminal(ServiceMaintenanceRecord record, Exception exception = null)
        {
            if (record.Active) return;
            var scope = MaintenanceScope(record);
            if (record.status == "succeeded") Logger.CloseDiagnostics(scope);
            else Logger.ReportFailure("SERVICE", $"维护失败 maintenanceId={record.maintenanceId} target={record.target} " +
                $"status={record.status} phase={record.failurePhase} code={record.errorCode} error={record.error}",
                exception, scope, terminal: true, fingerprint: record.errorCode);
        }

        internal bool Dispatch(Action validate, Action<ServiceMaintenanceRecord> execute)
        {
            var record = Current;
            if (record?.status != "accepted" || Expire()) return false;
            validate();
            if (Expire()) return false;
            record.status = "running";
            record.phase = "stop_start";
            // Admission is not a process effect. ApplyOperation projects the
            // Manager's actual stop/launch receipts after execution is accepted.
            Save();
            execute(record);
            return true;
        }

        private void Write(ServiceMaintenanceRecord record)
        {
            var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                File.WriteAllText(temp, JsonUtility.ToJson(record, true));
                if (File.Exists(_path)) File.Replace(temp, _path, null);
                else File.Move(temp, _path);
            }
            catch (Exception ex)
            {
                throw new ServiceMaintenanceException("SERVICE_RESTART_PERSIST_FAILED", ex.Message, ex);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception ex)
                {
                    Logger.ReportWarning("SERVICE", $"维护记录临时文件清理失败 path={temp} maintenanceId={record.maintenanceId}\n{ex}",
                        DiagnosticScope, fingerprint: "temporary-cleanup|" + record.maintenanceId + "|" + ex.GetType().FullName + "|" + ex.HResult);
                }
            }
        }

        internal static bool SamePath(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            try { return string.Equals(Path.GetFullPath(left).TrimEnd('\\', '/'),
                Path.GetFullPath(right).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

    }

    [InitializeOnLoad]
    internal static class UPilotServiceMaintenance
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileMaintenanceUpdate = new("UPilot.Maintenance.Update");

        private static ServiceMaintenanceJournal _journal;
        private static bool _executing, _recoveryChecked;
        private static bool _updateSubscribed, _shuttingDown;
        private static long _dispatchAfter, _recoveryCheckedAt;
        private static string _storageError = "";
        internal static string RecordPath => UPilotStateLayout.PathFor(UPilotOutputPaths.MaintenanceState);
        private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private static ServiceMaintenanceJournal Journal => _journal ??= new ServiceMaintenanceJournal(RecordPath, () => Now);
        internal static ServiceMaintenanceRecord Current
        {
            get
            {
                var stored = Journal.Current;
                // A terminal record is frozen evidence of its original operation, not today's live service.
                if (stored?.Active != true || string.IsNullOrEmpty(stored.serverRestartId)) return stored;
                var operation = UPilotMcpServerManager.Instance.FindServiceOperation(stored.serverRestartId);
                if (operation == null) return stored;
                var projected = JsonUtility.FromJson<ServiceMaintenanceRecord>(JsonUtility.ToJson(stored));
                ApplyOperation(projected, operation);
                return projected;
            }
        }
        internal static bool IsActive => Current?.Active == true;
        internal static bool IsExecuting => _executing;
        internal static string StorageError => _storageError.Length > 0 ? _storageError : Journal.LoadError ?? "";

        // Pure projection: never touch the lazy Journal getter or invoke Recover here.
        internal static MaintenanceInitializationPayload Initialization => new MaintenanceInitializationPayload
        {
            recoveryChecked = _recoveryChecked,
            checkedAt = _recoveryCheckedAt,
            storageError = ((_storageError.Length > 0 ? _storageError : _journal?.LoadError) ?? "").Substring(0,
                Math.Min(512, ((_storageError.Length > 0 ? _storageError : _journal?.LoadError) ?? "").Length)),
            source = "unity-maintenance-initialization",
        };

        static UPilotServiceMaintenance()
        {
            if (!UPilotBridge.IsMainEditorProcess()) return;
            RefreshUpdateSubscription();
            AssemblyReloadEvents.beforeAssemblyReload += StopObservation;
            EditorApplication.quitting += StopObservation;
            EditorApplication.delayCall += Recover;
        }

        private static void RefreshUpdateSubscription()
        {
            // Before recovery, one Update is the unattended-Editor fallback for delayCall.
            // Use the already loaded journal: observing subscriptions must not load history.
            bool required = !_shuttingDown && (!_recoveryChecked || _journal?.Current?.Active == true);
            if (required == _updateSubscribed) return;
            if (required) EditorApplication.update += Update;
            else EditorApplication.update -= Update;
            _updateSubscribed = required;
            if (!required && !_shuttingDown) UPilotQuickStart.NotifyDeploymentChanged();
        }

        private static void StopObservation()
        {
            _shuttingDown = true;
            EditorApplication.delayCall -= Recover;
            RefreshUpdateSubscription();
        }

        internal static void RequireValidProjectConfiguration()
        {
            try { UPilotProjectConfig.RequireValid(); }
            catch (Exception ex) { throw new ServiceMaintenanceException("SERVICE_MAINTENANCE_CONFIG_INVALID", ex.Message, ex); }
        }

        internal static void Register(UPilotBridge bridge)
        {
            bridge.Router.Register(new CommandDescriptor("service.restart", "service", false, true, "blocked"),
                (id, json, token) => Handle(bridge, id, json, token));
        }

        private static async Task Handle(UPilotBridge bridge, string id, string json, CancellationToken token)
        {
            var completion = new TaskCompletionSource<ServiceMaintenanceRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.EnqueueControl(() =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (!_recoveryChecked)
                        throw new ServiceMaintenanceException("SERVICE_RESTART_RECOVERY_REQUIRED", "Maintenance journal is recovering or could not be persisted.");
                    var request = JsonUtility.FromJson<ServiceRestartMessage>(json)?.payload;
                    if (request == null || !Guid.TryParseExact(request.maintenanceId, "D", out _) ||
                        (request.target != "bridge" && request.target != "server") ||
                        (ServiceMaintenanceJournal.NormalizeMode(request.restartMode) != "hard" && request.restartMode != "soft") ||
                        string.IsNullOrWhiteSpace(request.reason) || request.reason.Length > 512 ||
                        request.expectedServerProcessId <= 0 || string.IsNullOrWhiteSpace(request.expectedBridgeSessionId))
                        throw new ServiceMaintenanceException("INVALID_PAYLOAD", "Supply a UUID maintenanceId, target, bounded reason and exact service identities.");
                    var duplicate = Journal.FindDuplicate(request);
                    if (duplicate != null) { completion.SetResult(duplicate); return; }
                    RequireGate(request);
                    if (IsActive)
                    {
                        if (Current.restartMode != ServiceMaintenanceJournal.NormalizeMode(request.restartMode))
                            throw new ServiceMaintenanceException("SERVICE_RESTART_BUSY", "A restart with another mode is already active.");
                        completion.SetResult(Current);
                        return;
                    }
                    if (UPilotMcpServerManager.Instance.IsServiceTransitionActive)
                        throw new ServiceMaintenanceException("SERVICE_RESTART_BUSY", "A manual restart or automatic repair is active.");
                    var affected = UPilotOperationTracker.Instance.GetEntriesCopy()
                        .Where(x => !x.CompletedAt.HasValue && x.CommandId != id).Select(x => x.CommandId).Take(64).ToArray();
                    var result = Journal.Accept(request, UPilotUserPreferences.Current.ServiceOperationTimeoutSeconds,
                        System.Diagnostics.Process.GetCurrentProcess().Id, affected);
                    _dispatchAfter = Now + 500;
                    completion.SetResult(result);
                }
                catch (Exception ex) { completion.TrySetException(ex); }
                finally { RefreshUpdateSubscription(); }
            });
            try { await bridge.SendResultAsync(id, "service.restart", await completion.Task, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (ServiceMaintenanceException ex)
            {
                await bridge.SendErrorAsync(id, ex.Code, ex.Message, token, "service.restart",
                    new ErrorDetailPayload
                    {
                        stage = Current?.phase ?? "preflight",
                        sideEffectsMayHaveOccurred = false,
                        nextAction = "Inspect aiServiceMaintenance in unity_mcp_status; do not replay the request.",
                    }, exception: ex);
            }
            catch (Exception ex)
            {
                await bridge.SendErrorAsync(id, "SERVICE_RESTART_REQUEST_FAILED", ex.Message, token, "service.restart", errorDetail: null, exception: ex);
            }
        }

        // Human confirmation is supplied only by the local settings button, never by MCP payload.
        internal static ServiceMaintenanceRecord HardStopFromSettings()
        {
            if (IsActive)
            {
                RefreshUpdateSubscription();
                return Current;
            }
            var bridge = UPilotBridge.Instance;
            var manager = UPilotMcpServerManager.Instance;
            var maintenanceId = Guid.NewGuid().ToString("D");
            int timeout = UPilotUserPreferences.Current.ServiceOperationTimeoutSeconds;
            var record = Journal.Accept(new ServiceRestartRequest
            {
                maintenanceId = maintenanceId, target = "server",
                reason = "Human-confirmed project hard stop", expectedProjectPath = UPilotProjectConfig.ProjectRoot,
                expectedBridgeSessionId = bridge.GetStatus().SessionId ?? "",
                expectedServerProcessId = manager.GetStatus().ProcessId ?? 0,
                expectedMaintenanceId = Current?.maintenanceId ?? "",
            }, timeout, System.Diagnostics.Process.GetCurrentProcess().Id, Array.Empty<string>(), humanConfirmed: true);
            record.humanConfirmed = true;
            Journal.Save();
            _recoveryChecked = true;
            _dispatchAfter = Now;
            RefreshUpdateSubscription();
            return record;
        }

        private static void RequireGate(ServiceRestartRequest request, long deadlineUtcMs = 0)
        {
            RequireValidProjectConfiguration();
            if (!ServiceMaintenanceJournal.SamePath(request.expectedProjectPath, UPilotProjectConfig.ProjectRoot))
                throw new ServiceMaintenanceException("SERVICE_RESTART_IDENTITY_CHANGED", "Project identity changed.");
            var bridge = UPilotBridge.Instance;
            if (!UPilotBridge.IsMainEditorProcess() || bridge.GetStatus().SessionId != request.expectedBridgeSessionId ||
                !UPilotMcpServerManager.Instance.VerifyMaintenanceEndpointIdentity(request.expectedServerProcessId, deadlineUtcMs))
                throw new ServiceMaintenanceException("SERVICE_RESTART_IDENTITY_CHANGED", "Server/Bridge endpoint identity or configured Server entry and ports changed.");
        }

        private static ServiceRestartRequest OriginalRequest(ServiceMaintenanceRecord r) => new()
        {
            maintenanceId = r.maintenanceId, target = r.target, reason = r.reason, expectedProjectPath = r.projectPath,
            expectedServerProcessId = r.oldServerProcessId, expectedBridgeSessionId = r.oldBridgeSessionId,
            expectedMaintenanceId = r.expectedMaintenanceId, restartMode = r.restartMode,
            deadlineAtUtcMs = r.deadlineAtUtcMs, reservationGeneration = r.reservationGeneration,
        };

        private static void Recover()
        {
            // Update may recover before the delayed callback; never recover a newly accepted request twice.
            if (_recoveryChecked) return;
            try
            {
                var r = Journal.Current;
                if (r?.Active != true) return;
                if (!ServiceMaintenanceJournal.SamePath(r.projectPath, UPilotProjectConfig.ProjectRoot) ||
                    r.unityProcessId != System.Diagnostics.Process.GetCurrentProcess().Id || r.status == "accepted")
                {
                    Fail("SERVICE_RESTART_RECOVERY_REQUIRED", "Maintenance was interrupted before a recoverable execution identity; start was not replayed.");
                    return;
                }
                // Observation can resume, never dispatch a second stop/start after reload.
                if ((r.target == "server" || r.target == "bridge") && string.IsNullOrEmpty(r.serverRestartId))
                    Fail("SERVICE_RESTART_RECOVERY_REQUIRED", "Replacement restart identity is missing; inspect original evidence.");
            }
            catch (Exception ex)
            {
                _storageError = ex.Message;
                Logger.ReportFailure("SERVICE", $"维护恢复异常 path={RecordPath} maintenanceId={_journal?.Current?.maintenanceId ?? "unknown"}",
                    ex, "maintenance-recovery|" + RecordPath, terminal: true);
            }
            finally
            {
                _recoveryCheckedAt = Now;
                _recoveryChecked = true;
                EditorApplication.delayCall -= Recover;
                RefreshUpdateSubscription();
            }
        }

        // This check must also work while the Bridge is intentionally disconnected.
        internal static void RequireContinuation(string expectedMaintenanceId = "")
        {
            var r = Current;
            if (!string.IsNullOrEmpty(expectedMaintenanceId) && r?.maintenanceId != expectedMaintenanceId)
                throw new ServiceMaintenanceException("SERVICE_RESTART_IDENTITY_CHANGED", "The original maintenance request is no longer current.");
            var operation = string.IsNullOrEmpty(r?.serverRestartId) ? null :
                UPilotMcpServerManager.Instance.FindServiceOperation(r.serverRestartId);
            if (r?.Active != true || (string.IsNullOrEmpty(r.serverRestartId) ? Now >= r.deadlineAtUtcMs : operation?.Active != true))
                throw new ServiceMaintenanceException("SERVICE_RESTART_TIMEOUT", "The original Manager operation is no longer active.");
            if (!r.humanConfirmed) RequireValidProjectConfiguration();
            if (!UPilotBridge.IsMainEditorProcess() ||
                !ServiceMaintenanceJournal.SamePath(r.projectPath, UPilotProjectConfig.ProjectRoot))
                throw new ServiceMaintenanceException("SERVICE_RESTART_IDENTITY_CHANGED", "The original main Editor project is required.");
        }

        private static void Execute(ServiceMaintenanceRecord r)
        {
            UPilotQuickStart.SuppressAutomaticRepairForMaintenance();
            _executing = true;
            try
            {
                RequireContinuation();
                var manager = UPilotMcpServerManager.Instance;
                manager.RestartPreparedServer(maintenanceDeadlineUtcMs: r.deadlineAtUtcMs,
                    expectedProcessId: r.oldServerProcessId, acceptedAtUtcMs: r.acceptedAtUtcMs,
                    resetOwnerId: r.maintenanceId, hardRestart: r.restartMode != "soft");
                var operation = manager.CurrentServiceOperation;
                if (operation == null || operation.kind != "restart" || operation.startedAt < r.acceptedAtUtcMs)
                    throw new ServiceMaintenanceException("SERVICE_RESTART_FAILED", "Manager did not accept the original restart request.");
                r.serverRestartId = operation.id;
                ApplyOperation(r, operation);
                Journal.Save();
            }
            finally { _executing = false; }
        }

        private static void ApplyOperation(ServiceMaintenanceRecord record, ServiceOperationSnapshot operation)
        {
            if (record?.Active != true || operation == null || string.IsNullOrEmpty(record.serverRestartId) ||
                operation.id != record.serverRestartId || operation.kind != "restart" ||
                !ServiceMaintenanceJournal.SamePath(record.projectPath, operation.projectPath)) return;
            // A compact historical receipt proves the original outcome, not absent process/dispatch facts.
            // Compatibility fields describe admission/dispatch; they do not prove engine or resource cleanup.
            if (operation.hasExecutionFacts)
            {
                record.phase = operation.phase;
                record.newServerProcessId = operation.serverProcessId;
                record.stopAttempted = operation.stopDispatched;
                record.startAttempted = operation.launchDispatched;
                record.queueReset = operation.activityInvalidated;
                record.readOnlyVerified = false;
                if (operation.bootstrapVerified && operation.serverProcessId > 0 &&
                    !string.IsNullOrEmpty(operation.serverInstanceId) && !string.IsNullOrEmpty(operation.bridgeSessionId))
                    record.newBridgeSessionId = operation.bridgeSessionId;
            }
            if (operation.Active) { record.status = "running"; return; }
            var terminal = operation.status == "succeeded" ? "succeeded" : operation.status == "timed_out" ? "timed_out" : "failed";
            record.Finish(terminal, terminal == "succeeded" ? "" : terminal == "timed_out" ? "SERVICE_RESTART_TIMEOUT" : "SERVICE_RESTART_FAILED",
                operation.error ?? "", operation.endedAt);
        }

        private static void Update()
        {
            using var profile = ProfileMaintenanceUpdate.Auto();
            if (!_recoveryChecked) { Recover(); return; }
            var record = Journal.Current;
            if (record?.Active != true) { RefreshUpdateSubscription(); return; }
            try
            {
                if (record.status == "accepted")
                {
                    if (Now < _dispatchAfter) return;
                    if (record.restartMode == "soft" && Now < record.deadlineAtUtcMs &&
                        !UPilotBridge.Instance.CanStopForSoftRestart())
                    {
                        _dispatchAfter = Now + 250;
                        if (record.phase != "waiting_for_idle")
                        {
                            record.phase = "waiting_for_idle";
                            Journal.Save();
                        }
                        return;
                    }
                    // This is pre-admission expiry only. Once Manager accepts, its original deadline is authoritative.
                    if (!Journal.Dispatch(() =>
                    {
                        if (!record.humanConfirmed) RequireGate(OriginalRequest(record), record.deadlineAtUtcMs);
                        if (UPilotMcpServerManager.Instance.IsServiceTransitionActive)
                            throw new ServiceMaintenanceException("SERVICE_RESTART_BUSY", "Another transition began before admission.");
                    }, Execute))
                    {
                        if (!record.Active) NotifySoftRestartTerminal(record);
                        return;
                    }
                }
                var operation = UPilotMcpServerManager.Instance.FindServiceOperation(record.serverRestartId);
                if (operation == null)
                    throw new ServiceMaintenanceException("SERVICE_RESTART_RECOVERY_REQUIRED", "The original Manager operation is unavailable; start was not replayed.");
                var before = JsonUtility.ToJson(record);
                var wasActive = record.Active;
                ApplyOperation(record, operation);
                if (wasActive && !record.Active)
                {
                    ServiceMaintenanceJournal.ReportTerminal(record);
                }
                if (before != JsonUtility.ToJson(record)) Journal.Save();
                if (wasActive && !record.Active) NotifySoftRestartTerminal(record);
            }
            catch (Exception error)
            {
                var operation = string.IsNullOrEmpty(record.serverRestartId) ? null :
                    UPilotMcpServerManager.Instance.FindServiceOperation(record.serverRestartId);
                if (operation != null)
                {
                    // Observation/storage failure cannot cancel or replace Manager's accepted execution.
                    _storageError = error.Message;
                    Logger.ReportFailure("SERVICE", "维护观察失败 maintenanceId=" + record.maintenanceId,
                        error, ServiceMaintenanceJournal.MaintenanceScope(record));
                }
                else Fail((error as ServiceMaintenanceException)?.Code ?? "SERVICE_RESTART_FAILED", error.Message, error);
            }
            finally { RefreshUpdateSubscription(); }
        }

        private static async void NotifySoftRestartTerminal(ServiceMaintenanceRecord record)
        {
            if (record.restartMode != "soft" || string.IsNullOrEmpty(record.reservationGeneration)) return;
            try
            {
                await UPilotBridge.Instance.SendEventAsync("soft-restart-terminal-" + record.maintenanceId, "maintenance.completed", new
                {
                    ownerId = record.maintenanceId, kind = "soft_restart", record.reservationGeneration,
                    originalBridgeSessionId = record.oldBridgeSessionId,
                    status = record.status == "succeeded" ? "succeeded" : "failed",
                    record.deadlineAtUtcMs, record.unityProcessId,
                    unityProcessCreatedAt = UPilotBridge.GetCurrentProcessCreatedAt(),
                }, CancellationToken.None);
            }
            catch (Exception error)
            {
                Logger.ReportFailure("SERVICE", "软重启终态通知失败 maintenanceId=" + record.maintenanceId,
                    error, ServiceMaintenanceJournal.MaintenanceScope(record));
            }
        }

        // Missing identity is retryable; only positive, conflicting evidence is a mismatch.
        internal static bool BridgeIdentityChanged(McpServerStatus status, int expectedPid, string project) =>
            (status.IdentityAvailable && ((status.IdentityServerProcessId > 0 && status.IdentityServerProcessId != expectedPid) ||
                (!string.IsNullOrWhiteSpace(status.IdentityProjectPath) && !ServiceMaintenanceJournal.SamePath(status.IdentityProjectPath, project)))) ||
            (status.ProcessOwnership == McpProcessOwnership.Foreign) ||
            (status.ProcessId > 0 && status.ProcessId != expectedPid);



        private static void Fail(string code, string message, Exception exception = null, bool reportedByRestart = false)
        {
            var r = Journal.Current;
            if (r?.Active != true) return;
            r.Finish(code == "SERVICE_RESTART_TIMEOUT" ? "timed_out" : "failed", code, message, Now);
            if (reportedByRestart) Logger.CloseDiagnostics(ServiceMaintenanceJournal.MaintenanceScope(r));
            else ServiceMaintenanceJournal.ReportTerminal(r, exception);
            try { Journal.Save(); }
            catch (Exception ex)
            {
                _storageError = ex.Message;
                Logger.ReportFailure("SERVICE", $"维护终态记录保存失败 maintenanceId={r.maintenanceId}", ex,
                    ServiceMaintenanceJournal.MaintenanceScope(r));
            }
            NotifySoftRestartTerminal(r);
            RefreshUpdateSubscription();
        }
    }
}
