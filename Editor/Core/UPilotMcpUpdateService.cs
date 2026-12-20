// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    internal sealed class UPilotMcpUpdateRequest
    {
        public string updateId = "", version = "", expectedProjectPath = "", expectedBridgeSessionId = "";
        public int expectedServerProcessId;
        // Internal Server reservation budget; never a public MCP tool argument.
        public long reservationDeadlineAtUtcMs;
        public string reservationGeneration = "";
    }

    [Serializable] internal sealed class UPilotMcpUpdateMessage { public UPilotMcpUpdateRequest payload; }

    [Serializable]
    internal sealed class UPilotMcpUpdateRecord
    {
        public int schemaVersion = 1, upilotUpdateProtocolVersion = UPilotMcpUpdateService.ProtocolVersion;
        public string updateId = "", operationId = "", projectPath = "", requestedVersion = "";
        public string targetUpmVersion = "", targetServerVersion = "", targetGitCommit = "", targetPythonLockSha256 = "";
        public string sourcePackageContext = "", sourceDomainId = "", expectedRuntimeJson = "";
        public int unityProcessId, oldServerProcessId;
        public long unityProcessCreatedAt, acceptedAtUtcMs, deadlineAtUtcMs, monotonicDeadlineMs;

        internal MonotonicProbeBudget Budget(int maximumMs, Func<long> utcClock = null, Func<long> monotonicClock = null)
        {
            if (monotonicDeadlineMs <= 0) throw new UPilotMcpUpdateException("UPILOT_UPDATE_UNKNOWN", "The original monotonic deadline is unavailable; no action was replayed.");
            var utcBound = MonotonicProbeBudget.FromUtcDeadline(deadlineAtUtcMs, maximumMs, utcClock, monotonicClock);
            return MonotonicProbeBudget.FromDeadline(Math.Min(monotonicDeadlineMs, utcBound.DeadlineMs), monotonicClock, deadlineAtUtcMs);
        }
        public string oldBridgeSessionId = "", phase = "Accepted", outcome = "None", status = "accepted";
        public string reservationGeneration = "";
        public long reservationDeadlineAtUtcMs;
        public string errorCode = "", error = "", failurePhase = "", nextAction = "Query this updateId after reconnect; do not replay the update.";
        public string stopOperationId = "", startOperationId = "";
        public string upmObservationId = "", startRequestId = "";
        public bool upmDispatchAttempted, stopAttempted, startAttempted;
        internal bool Active => status == "accepted" || status == "running";
        internal UPilotMcpUpdateRecord Copy() => JsonUtility.FromJson<UPilotMcpUpdateRecord>(JsonUtility.ToJson(this));

        // Identity-bound receipts are historical facts even when the parent task has ended.
        // Appending a receipt cannot reopen the task or rewrite its fixed terminal result.
        internal UPilotMcpUpdateRecord WithServiceReceipts(string stopId = null, string startId = null,
            string requestId = null, string observationId = null)
        {
            RequireMatchingReceipt(stopOperationId, stopId);
            RequireMatchingReceipt(startOperationId, startId);
            RequireMatchingReceipt(startRequestId, requestId);
            RequireMatchingReceipt(upmObservationId, observationId);
            var updated = Copy();
            if (stopId != null) updated.stopOperationId = stopId;
            if (startId != null) updated.startOperationId = startId;
            if (requestId != null) updated.startRequestId = requestId;
            if (observationId != null) updated.upmObservationId = observationId;
            return updated;
        }

        private static void RequireMatchingReceipt(string original, string receipt)
        {
            if (receipt != null && string.IsNullOrEmpty(receipt))
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_IDENTITY_CHANGED", "An empty receipt cannot replace an original update identity.");
            if (!string.IsNullOrEmpty(original) && receipt != null && original != receipt)
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_IDENTITY_CHANGED", "The original update receipt identity changed; it was not replaced.");
        }

        internal bool TryApplyCommitted(UPilotUpdateOperationStatus snapshot, string code = "", string message = "")
        {
            if (operationId != snapshot.OperationId || !Active) return false;
            var previousPhase = phase;
            phase = snapshot.Phase.ToString(); outcome = snapshot.Outcome.ToString();
            status = snapshot.IsRunning ? "running" : snapshot.Outcome == UPilotUpdateOutcome.Succeeded ? "succeeded" :
                snapshot.Outcome == UPilotUpdateOutcome.Cancelled ? "cancelled" : "failed";
            if (status == "failed" || status == "cancelled")
            {
                failurePhase = previousPhase; errorCode = code;
                error = string.IsNullOrEmpty(message) ? snapshot.Message : message;
                nextAction = "Inspect the original update and Manager operation; use the existing repair/cancel entry explicitly.";
            }
            else if (status == "succeeded") nextAction = "Reconnect, refresh tools and inspect the original update result.";
            return true;
        }
    }

    internal sealed class UPilotMcpUpdateException : Exception
    {
        internal readonly string Code;
        internal UPilotMcpUpdateException(string code, string message, Exception inner = null) : base(message, inner) { Code = code; }
    }

    // The disk files are ordered read-only projections for MCP clients, never recovery authority.
    // SessionState and the existing package handoff retain execution facts across Domain Reload.
    internal sealed class UPilotMcpUpdateJournal
    {
        private readonly string _directory, _project;
        private readonly Func<string, string> _readSession;
        private readonly Action<string, string> _writeSession;
        private readonly Func<string, string, Task> _write;
        private Task _writeTail = Task.CompletedTask;
        private string _writeTailPath = "";

        internal UPilotMcpUpdateJournal(string directory, string project, Func<string, string> readSession,
            Action<string, string> writeSession, Func<string, string, Task> write = null)
        {
            _directory = directory; _project = project; _readSession = readSession; _writeSession = writeSession;
            _write = write ?? WriteAtomicAsync;
        }

        internal static string NormalizeId(string value)
        {
            if (!Guid.TryParseExact(value, "D", out var id))
                throw new UPilotMcpUpdateException("INVALID_PARAMS", "updateId must be a UUID in hyphen notation.");
            return id.ToString("D");
        }

        internal static string NormalizeVersion(string version)
        {
            var result = (version ?? "").Trim();
            if (result.StartsWith("v", StringComparison.Ordinal)) result = result.Substring(1);
            if (result.Length > 0 && !Regex.IsMatch(result, @"\A(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)\z"))
                throw new UPilotMcpUpdateException("INVALID_PARAMS", "version must be a stable MAJOR.MINOR.PATCH version or empty.");
            return result;
        }

        internal UPilotMcpUpdateRecord ReadSession(string id)
        {
            var json = _readSession(NormalizeId(id));
            return string.IsNullOrEmpty(json) ? null : Parse(json, id);
        }

        internal async Task<UPilotMcpUpdateRecord> ReadAsync(string id)
        {
            id = NormalizeId(id);
            var current = ReadSession(id);
            if (current != null) return current;
            var path = Path.Combine(_directory, id + ".json");
            string json;
            try { json = await Task.Run(() => File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null); }
            catch (Exception ex) { throw new UPilotMcpUpdateException("UPILOT_UPDATE_JOURNAL_INVALID", "Cannot read the original update projection.", ex); }
            return json == null ? null : Parse(json, id);
        }

        private UPilotMcpUpdateRecord Parse(string json, string expectedId)
        {
            try
            {
                var record = JsonUtility.FromJson<UPilotMcpUpdateRecord>(json);
                if (record == null || record.schemaVersion != 1 || (record.upilotUpdateProtocolVersion != UPilotMcpUpdateService.ProtocolVersion &&
                    (record.upilotUpdateProtocolVersion != 1 || record.Active)) ||
                    record.updateId != NormalizeId(expectedId) || string.IsNullOrEmpty(record.operationId) ||
                    !ServiceMaintenanceJournal.SamePath(record.projectPath, _project) || record.unityProcessId <= 0 ||
                    record.unityProcessCreatedAt <= 0 || record.deadlineAtUtcMs <= record.acceptedAtUtcMs ||
                    !new[] { "accepted", "running", "succeeded", "failed", "cancelled" }.Contains(record.status))
                    throw new InvalidDataException("Invalid update identity, contract, deadline or status.");
                return record;
            }
            catch (Exception ex) when (!(ex is UPilotMcpUpdateException))
            { throw new UPilotMcpUpdateException("UPILOT_UPDATE_JOURNAL_INVALID", "Invalid original update projection; it was not reconstructed or replaced.", ex); }
        }

        internal static void RequireSameRequest(UPilotMcpUpdateRecord existing, UPilotMcpUpdateRequest request)
        {
            if (existing.updateId != NormalizeId(request.updateId) || existing.requestedVersion != NormalizeVersion(request.version) ||
                !ServiceMaintenanceJournal.SamePath(existing.projectPath, request.expectedProjectPath) ||
                existing.oldServerProcessId != request.expectedServerProcessId || existing.oldBridgeSessionId != request.expectedBridgeSessionId)
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_REQUEST_CONFLICT", "updateId was reused with different arguments; inspect the original update.");
        }

        // Capture the immutable JSON before yielding; later mutation cannot reorder persisted evidence.
        internal Task SaveAsync(UPilotMcpUpdateRecord record)
        {
            var id = NormalizeId(record.updateId);
            var json = JsonUtility.ToJson(record, true);
            _writeSession(id, json);
            var path = Path.Combine(_directory, id + ".json");
            _writeTail = WriteAfterAsync(_writeTail, path == _writeTailPath, path, json);
            _writeTailPath = path;
            return _writeTail;
        }

        private async Task WriteAfterAsync(Task previous, bool sameRecord, string path, string json)
        {
            // A failed projection write cannot be silently healed by a later side effect.
            if (sameRecord) await previous;
            else { try { await previous; } catch { /* An explicit new update owns a new journal transaction. */ } }
            try { await _write(path, json); }
            catch (Exception ex) { throw new UPilotMcpUpdateException("UPILOT_UPDATE_JOURNAL_WRITE_FAILED", "Cannot persist the update projection; no next update action is authorized.", ex); }
        }

        internal Task FlushAsync() => _writeTail;

        private static Task WriteAtomicAsync(string path, string json) => Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, json, new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        });
    }

    internal static class UPilotMcpUpdateService
    {
        internal const int ProtocolVersion = 2;
        private const string RecordPrefix = "CodingRiver.UPilot.McpUpdate.Record.";
        private const string OperationPrefix = "CodingRiver.UPilot.McpUpdate.Operation.";
        private const string CurrentKey = "CodingRiver.UPilot.McpUpdate.Current";
        private static UPilotMcpUpdateJournal _journal;
        private static bool _accepting;
        internal static bool HasActiveWork => _accepting || Current?.Active == true;
        private static UPilotBridge _bridge;
        internal static Action<UPilotMcpUpdateRecord, bool> AdditionalAdmission;
        private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private static string SessionKey(string key) => UPilotPreferences.ProjectKey(key);
        private static UPilotMcpUpdateJournal Journal => _journal ??= new UPilotMcpUpdateJournal(
            UPilotStateLayout.PathFor(UPilotOutputPaths.UpdateState), UPilotProjectConfig.ProjectRoot,
            id => SessionState.GetString(SessionKey(RecordPrefix + id), ""),
            (id, json) => SessionState.SetString(SessionKey(RecordPrefix + id), json));

        internal static void Register(UPilotBridge bridge)
        {
            _bridge = bridge;
            bridge.Router.Register(new CommandDescriptor("upilot.update", "package", false, true, "blocked"),
                (id, json, token) => Handle(bridge, id, json, token, false));
            bridge.Router.Register(new CommandDescriptor("upilot.update.status", "package", true, false),
                (id, json, token) => Handle(bridge, id, json, token, true));
        }

        private static Task Handle(UPilotBridge bridge, string id, string json, CancellationToken token, bool readOnly)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.EnqueueInfrastructureControl(() => _ = ExecuteOnMainAsync());
            return completion.Task;
            async Task ExecuteOnMainAsync()
            {
                var name = readOnly ? "upilot.update.status" : "upilot.update";
                var originalUpdateId = "";
                bool executionScheduled = false;
                try
                {
                    token.ThrowIfCancellationRequested();
                    var request = JsonUtility.FromJson<UPilotMcpUpdateMessage>(json)?.payload;
                    if (request == null) throw new UPilotMcpUpdateException("INVALID_PARAMS", "An update payload is required.");
                    request.updateId = UPilotMcpUpdateJournal.NormalizeId(request.updateId);
                    originalUpdateId = request.updateId;
                    request.version = UPilotMcpUpdateJournal.NormalizeVersion(request.version);
                    if (!ServiceMaintenanceJournal.SamePath(request.expectedProjectPath, UPilotProjectConfig.ProjectRoot))
                        throw new UPilotMcpUpdateException("UPILOT_UPDATE_IDENTITY_CHANGED", "The exact bound Unity project is required.");
                    if (readOnly)
                    {
                        var found = await Journal.ReadAsync(request.updateId);
                        if (found == null) throw new UPilotMcpUpdateException("UPILOT_UPDATE_NOT_FOUND", "The original update was not found; do not replay it automatically.");
                        await bridge.SendResultAsync(id, name, found, token);
                    }
                    else
                    {
                        var result = await AcceptAsync(request, id);
                        executionScheduled = result.record.Active;
                        if (result.accepted) ScheduleAcceptedUpdate(result.record);
                        await bridge.SendResultAsync(id, name, result.record, token);
                    }
                    completion.TrySetResult(true);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { completion.TrySetCanceled(); }
                catch (Exception ex)
                {
                    try { await bridge.SendErrorAsync(id, (ex as UPilotMcpUpdateException)?.Code ?? (ex as ServiceMaintenanceException)?.Code ?? "UPILOT_UPDATE_REQUEST_FAILED", ex.Message,
                        token, name, errorDetail: new ErrorDetailPayload {
                            commandId = id, commandName = name,
                            outcome = executionScheduled ? "unknown" : "not_sent",
                            sideEffectsMayHaveOccurred = executionScheduled,
                            nextAction = "Query the original updateId " + originalUpdateId + "; do not replay the update."
                        },
                        exception: ex); completion.TrySetResult(true); }
                    catch (Exception sendError) { completion.TrySetException(sendError); }
                }
            }
        }

        private static async Task<(UPilotMcpUpdateRecord record, bool accepted)> AcceptAsync(UPilotMcpUpdateRequest request, string commandId)
        {
            if (_accepting) throw new UPilotMcpUpdateException("UPILOT_UPDATE_BUSY", "Another update request is being accepted.");
            _accepting = true;
            string operationId = "";
            try
            {
                var existing = await Journal.ReadAsync(request.updateId);
                if (existing != null) { UPilotMcpUpdateJournal.RequireSameRequest(existing, request); return (existing, false); }
                var current = Current;
                if (current?.Active == true) throw new UPilotMcpUpdateException("UPILOT_UPDATE_BUSY", "Observe the active updateId " + current.updateId + ".");
                var context = _bridge.GetEditorExecutionContext("upilot.update.admission");
                var acceptedAt = Now;
                var deadlineAt = acceptedAt + UPilotTimingSettings.PackageUpdateRecoveryTimeoutSeconds * 1000L;
                if (request.reservationDeadlineAtUtcMs > 0)
                    deadlineAt = Math.Min(deadlineAt, request.reservationDeadlineAtUtcMs);
                var record = new UPilotMcpUpdateRecord { updateId = request.updateId, projectPath = request.expectedProjectPath,
                    requestedVersion = request.version, oldServerProcessId = request.expectedServerProcessId,
                    oldBridgeSessionId = request.expectedBridgeSessionId, unityProcessId = context.processId,
                    unityProcessCreatedAt = context.processCreatedAt, acceptedAtUtcMs = acceptedAt,
                    deadlineAtUtcMs = deadlineAt,
                    monotonicDeadlineMs = MonotonicProbeBudget.FromUtcDeadline(deadlineAt, 600000).DeadlineMs,
                    reservationGeneration = request.reservationGeneration,
                    reservationDeadlineAtUtcMs = request.reservationDeadlineAtUtcMs,
                    sourcePackageContext = UPilotServerRuntimeService.ReadBridgePackageContext(),
                    sourceDomainId = UPilotUpdateService.McpDomainId,
                    expectedRuntimeJson = JsonUtility.ToJson(UPilotProjectConfig.Current.runtime) };
                await RequireAuthorizationAsync(record);
                if (!await UPilotServerRuntimeService.Instance.IsManagedReleaseRuntimeAsync())
                    throw new UPilotMcpUpdateException("UPILOT_UPDATE_UNSUPPORTED_RUNTIME", "MCP updates require a configured managed release Server.");
                await RequireAuthorizationAsync(record);
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UPilotBridge).Assembly);
                UPilotUpdateService.ValidateMcpCurrentPackage(package?.source ?? UnityEditor.PackageManager.PackageSource.Unknown,
                    package?.version, package?.packageId);
                if (record.sourcePackageContext != UPilotServerRuntimeService.ReadBridgePackageContext())
                    throw new UPilotMcpUpdateException("UPILOT_UPDATE_IDENTITY_CHANGED", "The source package changed during update admission.");
                RequireAdmission(record, commandId: commandId);
                operationId = UPilotUpdateService.BeginMcpUpdateOperation();
                record.operationId = operationId;
                SessionState.SetString(SessionKey(CurrentKey), record.updateId);
                SessionState.SetString(SessionKey(OperationPrefix + operationId), record.updateId);
                await Journal.SaveAsync(record);
                return (record.Copy(), true);
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrEmpty(operationId))
                {
                    // Even if disk persistence is unavailable, preserve a terminal SessionState
                    // result so a failed acceptance cannot retain an in-memory busy latch.
                    var failed = CurrentForOperation(operationId);
                    if (failed != null)
                    {
                        failed.status = "failed"; failed.outcome = "Failed"; failed.failurePhase = "Accepted";
                        failed.errorCode = "UPILOT_UPDATE_JOURNAL_WRITE_FAILED"; failed.error = ex.Message;
                        failed.nextAction = "Acceptance persistence failed; no update was dispatched. Inspect the original record explicitly.";
                        SessionState.SetString(SessionKey(RecordPrefix + failed.updateId), JsonUtility.ToJson(failed));
                    }
                    UPilotUpdateService.FailUpdateOperation(operationId,
                        "MCP 更新接纳失败：" + ex.Message, ex, "持久化更新接纳");
                }
                throw;
            }
            finally { _accepting = false; }
        }

        // The only scheduled action is continuation of an already accepted package task, never a retry.
        private static void ScheduleAcceptedUpdate(UPilotMcpUpdateRecord record)
        {
            void Continue()
            {
                EditorApplication.update -= Continue;
                _ = RunAcceptedAsync(record);
            }
            EditorApplication.update += Continue;
        }

        private static async Task RunAcceptedAsync(UPilotMcpUpdateRecord record)
        {
            try { await UPilotUpdateService.Instance.BeginMcpUpdateAsync(record); }
            catch (Exception ex) { UPilotUpdateService.FailUpdateOperation(record.operationId,
                "MCP 更新失败：" + ex.Message, ex, CurrentForOperation(record.operationId)?.phase ?? "Accepted"); }
        }

        internal static UPilotMcpUpdateRecord Current
        {
            get
            {
                var id = SessionState.GetString(SessionKey(CurrentKey), "");
                return string.IsNullOrEmpty(id) ? null : Journal.ReadSession(id);
            }
        }
        internal static UPilotMcpUpdateRecord CurrentForOperation(string operationId)
        {
            var current = Current;
            return current?.operationId == operationId ? current : null;
        }
        private static UPilotMcpUpdateRecord OriginalForOperation(string operationId)
        {
            if (string.IsNullOrEmpty(operationId)) return null;
            var current = CurrentForOperation(operationId);
            if (current != null) return current;
            var id = SessionState.GetString(SessionKey(OperationPrefix + operationId), "");
            var original = string.IsNullOrEmpty(id) ? null : Journal.ReadSession(id);
            return original?.operationId == operationId ? original : null;
        }
        internal static bool IsMcpOperation(string operationId) => CurrentForOperation(operationId) != null;
        internal static long DeadlineForOperation(string operationId)
        {
            var record = CurrentForOperation(operationId);
            if (record == null) return 0;
            RequireProcessIdentity(record);
            return Math.Min(record.deadlineAtUtcMs, Now + record.Budget(600000).RemainingMilliseconds());
        }
        internal static bool IsDeadlineExpired(string operationId)
        {
            var record = CurrentForOperation(operationId);
            if (record == null) return false;
            RequireProcessIdentity(record);
            return record.Budget(600000).RemainingMilliseconds() == 0;
        }
        private static void RequireProcessIdentity(UPilotMcpUpdateRecord record)
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            RequireProcessIdentity(record, process.Id, UPilotBridge.GetCurrentProcessCreatedAt());
        }
        internal static void RequireProcessIdentity(UPilotMcpUpdateRecord record, int processId, long createdAt)
        {
            if (createdAt <= 0 || record.unityProcessId != processId || record.unityProcessCreatedAt != createdAt)
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_IDENTITY_CHANGED", "The original Unity process identity changed; no action was replayed.");
        }

        internal static void BindOperation(string updateId, string operationId)
        {
            var record = Journal.ReadSession(updateId) ?? throw new UPilotMcpUpdateException("UPILOT_UPDATE_UNKNOWN", "Original SessionState update record is unavailable.");
            if (!string.IsNullOrEmpty(record.operationId) && record.operationId != operationId)
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_REQUEST_CONFLICT", "The update operation identity changed.");
            record.operationId = operationId;
            SessionState.SetString(SessionKey(OperationPrefix + operationId), record.updateId);
            ObserveProjectionWrite(Journal.SaveAsync(record));
        }

        internal static void RequireAdmission(UPilotMcpUpdateRecord record, bool beforeStop = false, string commandId = "")
        {
            RequireCurrentProject(record);
            if (!UPilotSetupState.IsCompleted || !UPilotBootstrap.IsEnabled || UPilotQuickStart.IsExplicitlyStopped)
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_NOT_CONFIGURED", "First-time setup and UPilot must be enabled before MCP update.");
            var manager = UPilotMcpServerManager.Instance;
            var update = UPilotUpdateService.Instance.ReadOperationSnapshot();
            if ((update.IsRunning && (string.IsNullOrEmpty(record.operationId) || update.OperationId != record.operationId)) ||
                (string.IsNullOrEmpty(record.operationId) && UPilotUpdateService.GetReloadGuardStatus().IsActive))
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_BUSY", "Another package update or its reload protection is still active.");
            var context = _bridge.GetEditorExecutionContext("upilot.update.preflight");
            if (!manager.LifecycleSnapshot.IsReady || manager.IsServiceTransitionActive || !context.authoritative || context.isStale ||
                context.isCompiling || context.isUpdating || context.verificationPending || context.playModeState != "edit" ||
                EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode || context.mainThreadQueueDepth != 0)
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_BUSY", "A fresh, stable and idle EditMode with Manager Ready is required.");
            var status = manager.GetStatus();
            if (status.ProcessId != record.oldServerProcessId || _bridge.GetStatus().SessionId != record.oldBridgeSessionId)
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_IDENTITY_CHANGED", "The original Server or Bridge identity changed before update stop.");
            var blocking = UPilotOperationTracker.Instance.GetEntriesCopy().FirstOrDefault(x => !x.CompletedAt.HasValue &&
                x.CommandId != commandId && x.CommandName != "upilot.update" && x.CommandName != "upilot.update.status");
            if (blocking != null) throw new UPilotMcpUpdateException("UPILOT_UPDATE_BUSY", "Active command blocks package update: " + blocking.CommandName + " (" + blocking.CommandId + ").");
            AdditionalAdmission?.Invoke(record, beforeStop);
        }

        private static void RequireCurrentProject(UPilotMcpUpdateRecord record)
        {
            if (!ServiceMaintenanceJournal.SamePath(record.projectPath, UPilotProjectConfig.ProjectRoot) || !UPilotBridge.IsMainEditorProcess())
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_IDENTITY_CHANGED", "The exact main Unity project is required.");
            RequireProcessIdentity(record);
            if (record.Budget(600000).RemainingMilliseconds() == 0)
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_TIMEOUT", "The original package update deadline expired; it was not extended.");
        }

        private static async Task RequireAuthorizationAsync(UPilotMcpUpdateRecord record)
        {
            RequireCurrentProject(record);
            var path = UPilotProjectConfig.ConfigPath;
            var json = await Task.Run(() => File.ReadAllText(path, Encoding.UTF8));
            var observed = UPilotProjectConfig.Parse(json);
            if (observed?.safety?.writeAccessApproved != true)
                throw new UPilotMcpUpdateException("WRITE_ACCESS_NOT_APPROVED", "Project write authorization is required; never self-authorize.");
            var effective = UPilotPythonRuntimeSettings.ApplyBinding(observed.runtime, UPilotPythonRuntimeSettings.ReadBinding());
            if (record.expectedRuntimeJson != JsonUtility.ToJson(effective))
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_IDENTITY_CHANGED", "The persisted Server runtime changed during package update.");
        }

        private static UPilotMcpUpdateRecord RequireCurrent(string operationId)
        {
            var record = CurrentForOperation(operationId);
            if (record?.Active != true || !UPilotUpdateService.IsCurrentRunningOperation(operationId))
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_UNKNOWN", "The original SessionState update is terminal or unavailable; no action was replayed.");
            RequireCurrentProject(record);
            if (!UPilotSetupState.IsCompleted || !UPilotBootstrap.IsEnabled || UPilotQuickStart.IsExplicitlyStopped)
                throw new OperationCanceledException("UPilot was stopped or disabled; the original package update cannot continue.");
            return record;
        }

        internal static async Task BeforeSideEffectAsync(string operationId, string phase, bool markUpmDispatch = false)
        {
            if (!IsMcpOperation(operationId)) return;
            var record = RequireCurrent(operationId);
            await RequireAuthorizationAsync(record);
            record = RequireCurrent(operationId);
            var validateSourceAfterWrite = !record.upmDispatchAttempted;
            RequireExpectedRuntime(record);
            if (!record.upmDispatchAttempted && record.sourcePackageContext != UPilotServerRuntimeService.ReadBridgePackageContext())
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_IDENTITY_CHANGED", "The source UPilot package changed before UPM dispatch.");
            if (markUpmDispatch && record.upmDispatchAttempted)
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_UNKNOWN", "The original UPM request was already attempted; observe it without replay.");
            record.phase = phase;
            record.status = "running";
            if (markUpmDispatch)
            {
                record.upmDispatchAttempted = true;
                if (string.IsNullOrEmpty(record.upmObservationId)) record.upmObservationId = "mcp-upm-" + record.updateId;
            }
            if (phase == "StoppingService") record.stopAttempted = true;
            if (phase == "RestartingService") record.startAttempted = true;
            await Journal.SaveAsync(record);
            await RequireAuthorizationAsync(RequireCurrent(operationId));
            record = RequireCurrent(operationId); // Cancellation or replacement while IO was suspended cannot authorize a side effect.
            RequireExpectedRuntime(record);
            if (validateSourceAfterWrite && record.sourcePackageContext != UPilotServerRuntimeService.ReadBridgePackageContext())
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_IDENTITY_CHANGED", "The source package changed while update evidence was being persisted.");
        }

        internal static async Task ValidateBeforeStopAsync(string operationId)
        {
            if (!IsMcpOperation(operationId)) return;
            var record = RequireCurrent(operationId);
            await RequireAuthorizationAsync(record);
            RequireExpectedRuntime(RequireCurrent(operationId));
            RequireAdmission(RequireCurrent(operationId), true);
            await Journal.FlushAsync();
            RequireCurrent(operationId);
        }

        internal static async Task SetResolvedTargetAsync(string operationId, string upmVersion, string serverVersion, string gitCommit, string pythonLockSha256 = "")
        {
            if (!IsMcpOperation(operationId)) return;
            var record = RequireCurrent(operationId);
            if (!string.IsNullOrEmpty(record.targetUpmVersion) && (record.targetUpmVersion != upmVersion ||
                record.targetServerVersion != serverVersion || record.targetGitCommit != gitCommit ||
                record.targetPythonLockSha256 != pythonLockSha256))
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_IDENTITY_CHANGED", "The frozen update target changed.");
            record.targetUpmVersion = upmVersion; record.targetServerVersion = serverVersion; record.targetGitCommit = gitCommit;
            record.targetPythonLockSha256 = pythonLockSha256;
            await Journal.SaveAsync(record);
            RequireCurrent(operationId);
        }

        internal static async Task RecordServiceOperationsAsync(string operationId, string stopId = null, string startId = null,
            string startRequestId = null, string upmObservationId = null)
        {
            var record = OriginalForOperation(operationId);
            if (record == null) return;
            // A Manager command may have been accepted immediately before cancellation,
            // expiry or replacement of this parent task. Persist its exact receipt without
            // applying a preparation deadline or granting another service side effect.
            await Journal.SaveAsync(record.WithServiceReceipts(stopId, startId, startRequestId, upmObservationId));
        }

        private static void RequireExpectedRuntime(UPilotMcpUpdateRecord record)
        {
            if (record.expectedRuntimeJson != JsonUtility.ToJson(UPilotProjectConfig.Current.runtime))
                throw new UPilotMcpUpdateException("UPILOT_UPDATE_IDENTITY_CHANGED", "The configured Server runtime changed during package update.");
        }

        internal static async Task UpdateExpectedRuntimeAsync(string operationId)
        {
            if (!IsMcpOperation(operationId)) return;
            var record = RequireCurrent(operationId);
            record.expectedRuntimeJson = JsonUtility.ToJson(UPilotProjectConfig.Current.runtime);
            await Journal.SaveAsync(record);
            RequireCurrent(operationId);
        }

        internal static Task OnOperationCommitted(UPilotUpdateOperationStatus status, string errorCode = "", string error = "")
        {
            var record = OriginalForOperation(status.OperationId);
            if (record == null || !record.TryApplyCommitted(status, errorCode, error)) return Task.CompletedTask;
            var persisted = Journal.SaveAsync(record); // SessionState commits before any asynchronous IO.
            if (!record.Active) ObserveProjectionWrite(NotifyMaintenanceCompletedAsync(record.Copy()));
            return persisted;
        }

        private static async Task NotifyMaintenanceCompletedAsync(UPilotMcpUpdateRecord record)
        {
            if (_bridge == null || string.IsNullOrEmpty(record.reservationGeneration)) return;
            await _bridge.SendEventAsync("mcp-update-terminal-" + record.updateId, "maintenance.completed", new {
                ownerId = record.updateId, kind = "package_update", record.reservationGeneration,
                originalBridgeSessionId = record.oldBridgeSessionId, record.status,
                deadlineAtUtcMs = record.reservationDeadlineAtUtcMs,
                taskDeadlineAtUtcMs = record.deadlineAtUtcMs,
                record.unityProcessId, record.unityProcessCreatedAt
            }, CancellationToken.None);
        }

        internal static void ObserveProjectionWrite(Task write)
        {
            _ = ObserveAsync();
            async Task ObserveAsync()
            {
                try { await write; }
                catch (Exception ex) { Logger.ReportFailure("UPDATE", "保存 MCP 更新投影失败", ex, scope: "mcp-update-journal", terminal: true); }
            }
        }
    }
}
