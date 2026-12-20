// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    internal sealed class UPilotAutomaticUpdateOperationRecord
    {
        public string operationId = "", project = "";
        public int processId;
        public long processCreatedAt, deadlineMonoMs, deadlineUtcMs;
        public bool installing, invalidated, released;
    }

    // These dependencies describe an update-owned resource, never another service lifecycle.
    internal sealed class UPilotAutomaticUpdateOperationDependencies
    {
        internal Func<long> MonotonicClock, UtcClock;
        internal Func<string> Project;
        internal Func<int> ProcessId;
        internal Func<long> ProcessCreatedAt;
        internal Func<UPilotAutomaticUpdateOperationRecord> Read;
        internal Action<UPilotAutomaticUpdateOperationRecord> Write;
        internal Func<string, bool> HasAutomaticIdentity;
        internal Action<string> RememberAutomaticIdentity;
        internal Func<UPilotUpdateOperationStatus> Owner;
        internal Func<bool> IsEditMode, IsPlaying;
        internal Action CancelPlayRequest;
        internal Action<string> Warning, Notice;
        internal Action<string, Exception> Error;
        internal Action<string, string> Interrupted;
    }

    internal sealed class UPilotAutomaticUpdateOperationCore
    {
        internal const string TimeoutReason = "自动更新总期限已到，已停止派发后续动作；已派发的 UPM 或进程操作最终结果仍需确认。";
        internal const string MissingOwnerReason = "自动更新原操作或 Unity 进程身份已失效，已停止派发后续动作并释放播放保护。";
        internal const string PlayBlockedMessage = "UPilot 正在自动更新，更新结束前暂不能进入 PlayMode。";
        private readonly UPilotAutomaticUpdateOperationDependencies _dependencies;
        private UPilotAutomaticUpdateOperationRecord _record;

        internal UPilotAutomaticUpdateOperationCore(UPilotAutomaticUpdateOperationDependencies dependencies)
        {
            _dependencies = dependencies ?? throw new ArgumentNullException(nameof(dependencies));
            try
            {
                _record = dependencies.Read();
                if (!string.IsNullOrEmpty(_record?.operationId))
                    dependencies.RememberAutomaticIdentity?.Invoke(_record.operationId);
            }
            catch (Exception error)
            {
                dependencies.Error("读取自动更新操作记录失败，未恢复播放保护。", error);
            }
        }

        internal bool HasOperation => _record != null && !_record.released && !_record.invalidated;
        internal bool IsInstalling => HasOperation && _record.installing;
        internal bool Owns(string operationId) => _record != null && !_record.released &&
            !string.IsNullOrEmpty(operationId) && _record.operationId == operationId;
        internal bool IsAutomatic(string operationId) => !string.IsNullOrEmpty(operationId) &&
            (_record?.operationId == operationId || (_dependencies.HasAutomaticIdentity?.Invoke(operationId) ?? false));

        internal void Begin(string operationId, int timeoutSeconds)
        {
            if (string.IsNullOrEmpty(operationId)) throw new ArgumentException("An update operation ID is required.", nameof(operationId));
            if (timeoutSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(timeoutSeconds));
            if (IsAutomatic(operationId) && !Owns(operationId))
                throw new OperationCanceledException("The original automatic update already released its resources; it cannot be replayed.");
            if (Owns(operationId)) return; // Duplicate admission never renews the deadline or revives a cancelled owner.
            if (_record != null && !_record.released)
                throw new InvalidOperationException("The original automatic update must finish cleanup before another update begins.");
            var duration = timeoutSeconds * 1000L;
            _record = new UPilotAutomaticUpdateOperationRecord
            {
                operationId = operationId, project = _dependencies.Project(), processId = _dependencies.ProcessId(),
                processCreatedAt = _dependencies.ProcessCreatedAt(),
                deadlineMonoMs = Add(_dependencies.MonotonicClock(), duration),
                deadlineUtcMs = Add(_dependencies.UtcClock(), duration),
            };
            _dependencies.RememberAutomaticIdentity?.Invoke(operationId);
            Save();
        }

        internal long DeadlineUtcMs(string operationId) => RequireRecord(operationId).deadlineUtcMs;
        internal MonotonicProbeBudget Budget(string operationId) =>
            MonotonicProbeBudget.FromDeadline(RequireRecord(operationId).deadlineMonoMs,
                _dependencies.MonotonicClock, RequireRecord(operationId).deadlineUtcMs);

        internal void BeforeSideEffect(string operationId)
        {
            if (!IsAutomatic(operationId)) return; // Only an ID never admitted as automatic may use the manual path.
            var record = RequireRecord(operationId);
            if (record.invalidated) throw new OperationCanceledException("The original automatic update was interrupted; no new side effect is allowed.");
            if (!IdentityMatches(record) || !OwnerMatches(record, requireRunning: true))
                Reject(record, MissingOwnerReason);
            if (_dependencies.MonotonicClock() >= record.deadlineMonoMs) Reject(record, TimeoutReason);
            if (!_dependencies.IsEditMode()) Reject(record, "Unity 已不处于稳定 EditMode，已取消本次自动更新，未派发后续动作。");
            if (!record.installing)
            {
                record.installing = true;
                Save(); // Persist the guard before its first owned installation side effect.
            }
        }

        internal void Release(string operationId)
        {
            if (!Owns(operationId)) return;
            _record.installing = false;
            _record.released = true;
            Save();
        }

        internal void Tick()
        {
            var record = _record;
            if (record == null || record.released || record.invalidated) return;
            if (!IdentityMatches(record) || !OwnerMatches(record, requireRunning: false))
                Interrupt(record, MissingOwnerReason);
            else if (_dependencies.MonotonicClock() >= record.deadlineMonoMs)
                Interrupt(record, TimeoutReason);
        }

        internal void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change != PlayModeStateChange.ExitingEditMode) return;
            Tick();
            if (!IsInstalling || _dependencies.IsPlaying()) return;
            _dependencies.CancelPlayRequest(); // Cancels entering Edit -> Play; never exits an existing PlayMode.
            _dependencies.Warning(PlayBlockedMessage);
            _dependencies.Notice(PlayBlockedMessage);
        }

        private void Reject(UPilotAutomaticUpdateOperationRecord record, string reason)
        {
            Interrupt(record, reason);
            throw new OperationCanceledException(reason);
        }

        private void Interrupt(UPilotAutomaticUpdateOperationRecord record, string reason)
        {
            if (record.invalidated || record.released || !ReferenceEquals(_record, record)) return;
            record.invalidated = true;
            Save(); // Fence callbacks before notifying the owner; retain the ID and original budget for cleanup.
            try { _dependencies.Interrupted(record.operationId, reason); }
            catch (Exception error) { _dependencies.Error("自动更新中断通知失败。", error); }
            finally
            {
                if (ReferenceEquals(_record, record))
                {
                    record.installing = false;
                    record.released = true;
                    Save();
                }
            }
        }

        private UPilotAutomaticUpdateOperationRecord RequireRecord(string operationId)
        {
            if (_record == null || _record.operationId != operationId || _record.released)
                throw new OperationCanceledException("The original automatic update operation is unavailable.");
            return _record;
        }

        private bool IdentityMatches(UPilotAutomaticUpdateOperationRecord record) =>
            !string.IsNullOrEmpty(record.project) && ServiceMaintenanceJournal.SamePath(record.project, _dependencies.Project()) &&
            record.processId == _dependencies.ProcessId() && record.processCreatedAt > 0 &&
            record.processCreatedAt == _dependencies.ProcessCreatedAt() && record.deadlineMonoMs > 0;

        private bool OwnerMatches(UPilotAutomaticUpdateOperationRecord record, bool requireRunning)
        {
            var owner = _dependencies.Owner();
            return owner.OperationId == record.operationId && (!requireRunning || owner.IsRunning);
        }

        private void Save() => _dependencies.Write(_record);
        private static long Add(long value, long duration) => value > long.MaxValue - duration ? long.MaxValue : value + duration;
    }

    [InitializeOnLoad]
    internal static class UPilotAutomaticUpdateOperation
    {
        private const string RecordKey = "CodingRiver.UPilot.AutomaticUpdate.Operation";
        private static readonly UPilotAutomaticUpdateOperationCore Core;
        internal static event Action<string, string> Interrupted;

        static UPilotAutomaticUpdateOperation()
        {
            var processId = Process.GetCurrentProcess().Id;
            var processCreatedAt = UPilotBridge.GetCurrentProcessCreatedAt();
            Core = new UPilotAutomaticUpdateOperationCore(new UPilotAutomaticUpdateOperationDependencies
            {
                MonotonicClock = () => MonotonicProbeBudget.NowMilliseconds,
                UtcClock = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Project = () => UPilotProjectConfig.ProjectRoot,
                ProcessId = () => processId, ProcessCreatedAt = () => processCreatedAt,
                Read = () =>
                {
                    var json = SessionState.GetString(UPilotPreferences.ProjectKey(RecordKey), "");
                    return string.IsNullOrEmpty(json) ? null : JsonUtility.FromJson<UPilotAutomaticUpdateOperationRecord>(json);
                },
                Write = record => SessionState.SetString(UPilotPreferences.ProjectKey(RecordKey), JsonUtility.ToJson(record)),
                HasAutomaticIdentity = id => SessionState.GetBool(UPilotPreferences.ProjectKey(RecordKey + ".Identity." + id), false),
                RememberAutomaticIdentity = id => SessionState.SetBool(UPilotPreferences.ProjectKey(RecordKey + ".Identity." + id), true),
                Owner = () => UPilotUpdateService.Instance.ReadOperationSnapshot(),
                IsEditMode = () => !EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode &&
                    !EditorApplication.isCompiling && !EditorApplication.isUpdating,
                IsPlaying = () => EditorApplication.isPlaying,
                CancelPlayRequest = () => EditorApplication.isPlaying = false,
                Warning = message => Logger.ReportWarning("UPDATE", "[UPilot] " + message),
                Notice = message => UPilotMainWindow.OpenWithNotice(message, MessageType.Warning, 5d),
                Error = (message, error) => Logger.ReportFailure("UPDATE", "[UPilot] " + message, error),
                Interrupted = NotifyInterrupted,
            });
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        internal static bool HasOperation => Core.HasOperation;
        internal static bool IsInstalling => Core.IsInstalling;
        // Terminal IDs remain automatic so a late callback cannot fall through to a manual side effect.
        internal static bool IsAutomatic(string operationId) => Core.IsAutomatic(operationId);
        internal static bool Owns(string operationId) => Core.Owns(operationId);
        internal static void Begin(string operationId) => Core.Begin(operationId, UPilotTimingSettings.PackageUpdateRecoveryTimeoutSeconds);
        internal static void BeforeSideEffect(string operationId) => Core.BeforeSideEffect(operationId);
        internal static void Release(string operationId) => Core.Release(operationId);
        internal static long DeadlineUtcMs(string operationId) => Core.DeadlineUtcMs(operationId);
        internal static MonotonicProbeBudget Budget(string operationId) => Core.Budget(operationId);

        private static void NotifyInterrupted(string operationId, string reason)
        {
            var handlers = Interrupted;
            if (handlers == null)
            {
                Logger.LogError("UPDATE", "[UPilot] " + reason + " operationId=" + operationId);
                return;
            }
            foreach (Action<string, string> handler in handlers.GetInvocationList())
                try { handler(operationId, reason); }
                catch (Exception error) { Logger.ReportFailure("UPDATE", "[UPilot] 自动更新中断订阅者失败。", error); }
        }

        private static void Tick()
        {
            try { Core.Tick(); }
            catch (Exception error) { Logger.ReportFailure("UPDATE", "[UPilot] 自动更新操作检查失败。", error); }
        }

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            try { Core.OnPlayModeChanged(change); }
            catch (Exception error) { Logger.ReportFailure("UPDATE", "[UPilot] 自动更新播放保护失败。", error); }
        }
    }
}
