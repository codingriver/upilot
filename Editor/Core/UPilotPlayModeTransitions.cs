using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class PlayModeTransitionRecord
    {
        public string transitionId;
        public string fromState;
        public string toState;
        public long at;
        public string unitySessionId;
        public string projectPath;
        public int processId;
        public long processCreatedAt;
        public string origin;
        public string requestId;
        public string commandId;
        public string operationId;
        public string toolName;
        public string runGuid;
    }

    /// <summary>Known request provenance, never inferred from Console errors or window focus.</summary>
    public static class UPilotPlayModeTransitions
    {
        [Serializable] private sealed class Ledger
        {
            public List<PlayModeTransitionRecord> records = new List<PlayModeTransitionRecord>();
            public PlayModeTransitionRecord intent;
            public int processId;
            public long processCreatedAt;
        }
        private static readonly string PathName = UPilotStateLayout.PathFor(UPilotOutputPaths.PlayModeState);
        private static Ledger ledger;
        private static string recoveryCandidateKey;
        private static Ledger State
        {
            get
            {
                if (ledger != null) return ledger;
                try { ledger = JsonUtility.FromJson<Ledger>(File.ReadAllText(PathName)); } catch { }
                ledger = ledger ?? new Ledger();
                ledger.records = ledger.records ?? new List<PlayModeTransitionRecord>();
                if (ledger.processId != System.Diagnostics.Process.GetCurrentProcess().Id ||
                    ledger.processCreatedAt != UPilotBridge.GetCurrentProcessCreatedAt()) ledger.intent = null;
                ledger.processId = System.Diagnostics.Process.GetCurrentProcess().Id;
                ledger.processCreatedAt = UPilotBridge.GetCurrentProcessCreatedAt();
                return ledger;
            }
        }
        public static PlayModeTransitionRecord Latest => State.records.LastOrDefault();
        public static PlayModeTransitionRecord[] Recent => State.records.ToArray();
        // Historical records remain visible, but never authorize a current wait.
        internal static PlayModeTransitionRecord Current => IsCurrentProcessRecord(Latest) ? Latest : null;
        internal static bool IsCurrentProcessRecord(PlayModeTransitionRecord record) =>
            record != null && record.processId == System.Diagnostics.Process.GetCurrentProcess().Id &&
            record.processCreatedAt == UPilotBridge.GetCurrentProcessCreatedAt() &&
            UPilotDeploymentDiagnostics.SamePath(record.projectPath, UPilotProjectConfig.ProjectRoot);


        internal static bool HasEndedLifecycle(string lifecycleId, long startedAt)
        {
            var start = State.records.LastOrDefault(record => record.transitionId == lifecycleId);
            var end = Current;
            return IsCurrentProcessRecord(start) && end != null && end.at >= startedAt && end.at >= start.at &&
                (end.toState == "play" || end.toState == "edit");
        }

        // 仅由真实 Editor update 调用；连续两次稳定事实用于补齐 Reload 后遗漏的终态通知。
        internal static bool ReconcileEditorUpdate(bool isPlaying, bool willPlay, bool isBusy, string sessionId)
        {
            var recovered = RecoverOnEditorUpdate(Current, ref recoveryCandidateKey,
                isPlaying, willPlay, isBusy, sessionId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (recovered == null) return false;
            State.records.Add(recovered);
            if (State.records.Count > 256) State.records.RemoveRange(0, State.records.Count - 256);
            State.intent = null;
            Persist();
            UPilotTestService.Instance?.ObservePlayModeTransition(recovered);
            return true;
        }

        internal static PlayModeTransitionRecord RecoverOnEditorUpdate(PlayModeTransitionRecord pending,
            ref string candidateKey, bool isPlaying, bool willPlay, bool isBusy, string sessionId, long observedAt)
        {
            bool entering = pending?.toState == "enteringPlay";
            bool exiting = pending?.toState == "exitingPlay";
            if (!IsCurrentProcessRecord(pending) || (!entering && !exiting) ||
                string.IsNullOrEmpty(pending.transitionId) || string.IsNullOrEmpty(sessionId) ||
                isPlaying != entering || willPlay != entering || isBusy || pending.at <= 0 || observedAt <= pending.at)
            {
                candidateKey = null;
                return null;
            }
            var key = sessionId + ":" + pending.transitionId;
            if (candidateKey != key)
            {
                candidateKey = key;
                return null;
            }
            candidateKey = null;
            // 沿用已记录的请求归属，不从可能已过期的 intent 重新推断。
            return Build(pending.toState, entering ? "play" : "edit", sessionId, observedAt, pending);
        }

        public static void RequestProjectExit(string operationId = "")
        {
            RegisterIntent("project", "edit", "", "", operationId, "project.RequestProjectExit");
            EditorApplication.isPlaying = false;
        }

        internal static void RegisterIntent(string origin, string toState, string requestId = "", string commandId = "",
            string operationId = "", string toolName = "", string runGuid = "")
        {
            State.intent = new PlayModeTransitionRecord
            {
                origin = origin, toState = toState, at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                requestId = requestId, commandId = commandId, operationId = operationId, toolName = toolName, runGuid = runGuid,
            };
            Persist();
        }

        internal static void AttachRunIdentity(string commandId, string runGuid)
        {
            if (string.IsNullOrEmpty(commandId) || string.IsNullOrEmpty(runGuid)) return;
            if (State.intent?.commandId == commandId) State.intent.runGuid = runGuid;
            foreach (var record in State.records)
                if (record.commandId == commandId && string.IsNullOrEmpty(record.runGuid)) record.runGuid = runGuid;
            Persist();
        }

        internal static void Observe(PlayModeStateChange change, string sessionId)
        {
            string from = change == PlayModeStateChange.ExitingEditMode ? "edit" :
                change == PlayModeStateChange.EnteredPlayMode ? "enteringPlay" :
                change == PlayModeStateChange.ExitingPlayMode ? "play" : "exitingPlay";
            string to = change == PlayModeStateChange.ExitingEditMode ? "enteringPlay" :
                change == PlayModeStateChange.EnteredPlayMode ? "play" :
                change == PlayModeStateChange.ExitingPlayMode ? "exitingPlay" : "edit";
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var intent = State.intent;
            string destination = to == "play" || to == "enteringPlay" ? "play" : "edit";
            if (intent != null && (intent.toState != destination || now - intent.at > 15000)) intent = null;
            var record = Build(from, to, sessionId, now, intent);
            State.records.Add(record);
            if (State.records.Count > 256) State.records.RemoveRange(0, State.records.Count - 256);
            if (change == PlayModeStateChange.EnteredEditMode || change == PlayModeStateChange.EnteredPlayMode)
                State.intent = null;
            Persist();
            UPilotTestService.Instance?.ObservePlayModeTransition(record);
        }

        internal static PlayModeTransitionRecord Build(string from, string to, string session, long at, PlayModeTransitionRecord intent)
        {
            return new PlayModeTransitionRecord
            {
                transitionId = Guid.NewGuid().ToString("N"), fromState = from, toState = to, unitySessionId = session, at = at,
                projectPath = UPilotProjectConfig.ProjectRoot, processId = System.Diagnostics.Process.GetCurrentProcess().Id,
                processCreatedAt = UPilotBridge.GetCurrentProcessCreatedAt(),
                origin = intent?.origin ?? "unknown", requestId = intent?.requestId ?? "", commandId = intent?.commandId ?? "",
                operationId = intent?.operationId ?? "", toolName = intent?.toolName ?? "", runGuid = intent?.runGuid ?? "",
            };
        }

        private static void Persist()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PathName));
                File.WriteAllText(PathName + ".tmp", JsonUtility.ToJson(State));
#if UNITY_EDITOR_WIN
                if (File.Exists(PathName)) UStatusSnapshotFile.Publish(PathName + ".tmp", PathName);
#else
                if (File.Exists(PathName)) File.Replace(PathName + ".tmp", PathName, null);
#endif
                else File.Move(PathName + ".tmp", PathName);
            }
            catch (Exception ex) { Logger.ReportWarning("PLAYMODE", "[UPilot] PlayMode ledger persistence failed: " + ex.Message); }
        }
    }
}
