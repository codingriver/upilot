// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEngine;
using UnityEditor;

namespace CodingRiver.UPilot
{
    [Serializable] internal sealed class UPilotRestartGate
    {
        public string key, state, evidenceCode, evidence;
        public long startedAtUtcMs, endedAtUtcMs;
    }
    [Serializable] internal sealed class UPilotRestartHistory
    {
        public int schemaVersion = 6;
        public UPilotServerRestartRecord[] records = Array.Empty<UPilotServerRestartRecord>();
    }
    [Serializable] internal sealed class UPilotServerRestartRecord
    {
        public int schemaVersion = 6;
        public string operationId, projectPath, status, phase, errorCode, error, nextAction;
        public int newProcessId;
        public long newProcessCreatedAtTicks;
        public string newBridgeSessionId;
        public long requestedAtUtcMs, deadlineAtUtcMs, endedAtUtcMs, updatedAtUtcMs;
        public bool bootstrapVerified;
        public ServerLaunchSpec launchSpec;
        public UPilotRestartGate[] gateDiagnostics = Array.Empty<UPilotRestartGate>();
    }
    internal static class UPilotServerRestartDiagnostics
    {
        internal const int ManagerProjectionSchemaVersion = 6;
        internal const string HealthTimeoutMessage = "服务验证已超过原始操作期限。请检查 Manager 回执，不要重放。";
        private static readonly object Sync = new();
        private static readonly UTF8Encoding Utf8NoBom = new(false);
        private static UPilotServerRestartRecord s_record;
        internal static string RecordPath => UPilotStateLayout.PathFor(UPilotOutputPaths.RestartState);
        internal static string HistoryPath => UPilotStateLayout.PathFor(UPilotOutputPaths.RestartHistoryState);
        internal static UPilotServerRestartRecord Current
        {
            get
            {
                var manager = UPilotMcpServerManager.Instance;
                var operation = manager.CurrentServiceOperation;
                return operation?.kind == "restart" ? ProjectOperation(operation, manager.LifecycleSnapshot?.Operation?.Process) : s_record;
            }
        }
        internal static UPilotServerRestartRecord ProjectOperation(ServiceOperationSnapshot operation, LifecycleProcessReceipt identity)
        {
            if (operation == null) return null;
            bool ready = operation.status == "succeeded";
            return new UPilotServerRestartRecord {
                operationId = operation.id, projectPath = operation.projectPath, status = operation.status,
                phase = operation.phase, requestedAtUtcMs = operation.startedAt, deadlineAtUtcMs = operation.deadline,
                endedAtUtcMs = operation.endedAt, updatedAtUtcMs = operation.endedAt > 0 ? operation.endedAt : operation.startedAt,
                newProcessId = identity?.ProcessId > 0 ? identity.ProcessId : operation.serverProcessId,
                newProcessCreatedAtTicks = identity?.ProcessCreatedAtTicks ?? 0,
                newBridgeSessionId = identity?.ConnectionId ?? operation.bridgeSessionId ?? "",
                bootstrapVerified = identity?.BootstrapVerified ?? operation.bootstrapVerified,
                launchSpec = operation.spec?.Snapshot(), error = operation.error ?? "",
                errorCode = operation.Active || ready ? "" : operation.status == "timed_out" ? "SERVICE_RESTART_TIMEOUT" : "SERVICE_RESTART_FAILED",
                nextAction = operation.Active ? "Observe the original Manager operation." : ready ? "" : "Inspect the original Manager outcome before an explicit restart.",
                gateDiagnostics = new[] { new UPilotRestartGate { key = "manager", state = ready ? "passed" : operation.Active ? "pending" : "failed",
                    evidenceCode = operation.status, evidence = operation.error ?? "", startedAtUtcMs = operation.startedAt, endedAtUtcMs = operation.endedAt } }
            };
        }
        internal static void ObserveLifecycle(LifecycleChanged change)
        {
            if (change.Snapshot.Operation?.Kind != LifecycleOperationKind.Restart || change.Snapshot.Operation.Active) return;
            var record = ProjectOperation(UPilotMcpServerManager.Instance.FindServiceOperation(change.Snapshot.Operation.Id), change.Snapshot.Operation.Process);
            if (record == null) return;
            s_record = record;
            string recordPath = RecordPath, historyPath = HistoryPath;
            _ = Task.Run(() => {
                lock (Sync)
                {
                    if (!TryWriteJson(JsonUtility.ToJson(record, true), recordPath, out _)) return;
                    var history = ReadHistoryAt(historyPath, out var warning);
                    if (warning.Length != 0) return;
                    TryWriteJson(JsonUtility.ToJson(new UPilotRestartHistory {
                        records = history.Where(r => r.operationId != record.operationId).Append(record)
                            .OrderByDescending(r => r.requestedAtUtcMs).Take(10).ToArray()
                    }, true), historyPath, out _);
                }
            });
        }
        internal static UPilotServerRestartRecord[] ReadHistory(out string warning) => ReadHistoryAt(HistoryPath, out warning);
        internal static UPilotServerRestartRecord[] ReadHistoryAt(string path, out string warning)
        {
            warning = "";
            if (!File.Exists(path)) return Array.Empty<UPilotServerRestartRecord>();
            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var history = JsonUtility.FromJson<UPilotRestartHistory>(json);
                if (!json.Contains("\"schemaVersion\"" ) || history?.schemaVersion != 6 || history.records == null
                    || history.records.Any(r => r == null || r.schemaVersion != 6 || string.IsNullOrEmpty(r.operationId)
                        || r.deadlineAtUtcMs <= r.requestedAtUtcMs))
                    throw new InvalidDataException("Unsupported or incomplete restart history; original file retained.");
                return history.records;
            }
            catch (Exception ex)
            {
                warning = "重启历史读取失败，原文件已保留：" + path;
                Logger.ReportFailure("SERVER", warning, ex, scope: "restart-diagnostics|" + path, fingerprint: "history-read");
                return Array.Empty<UPilotServerRestartRecord>();
            }
        }
        private static bool TryWriteJson(string json, string path, out string error)
        {
            var temporary = "";
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temporary, json, Utf8NoBom);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                error = "";
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger.ReportFailure("SERVER", "Restart diagnostic write failed path=" + path, ex,
                    scope: "restart-diagnostics|" + path, fingerprint: "write");
                return false;
            }
            finally
            {
                try
                {
                    if (!string.IsNullOrEmpty(temporary) && File.Exists(temporary)) File.Delete(temporary);
                }
                catch (Exception ex)
                {
                    Logger.ReportFailure("SERVER", "Restart temporary file cleanup failed path=" + temporary, ex,
                        scope: "restart-diagnostics|" + path, fingerprint: "temporary-cleanup");
                }
            }
        }


    }
    internal static class UPilotRestartDiagnosticView
    {
        internal static string Time(long utcMs, bool copied = false, TimeZoneInfo zone = null)
        {
            if (utcMs <= 0) return "未知";
            zone ??= TimeZoneInfo.Local;
            var time = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(utcMs), zone);
            return time.ToString(copied ? "yyyy-MM-dd HH:mm:ss zzz" : "yyyy-MM-dd HH:mm:ss",
                System.Globalization.CultureInfo.InvariantCulture);
        }

        internal static string Duration(long start, long end)
        {
            if (start <= 0 || end < start) return "未知";
            var seconds = (end - start) / 1000d;
            if (seconds < 1) return "<1 秒";
            return seconds.ToString(seconds == Math.Floor(seconds) ? "0" : "0.0",
                System.Globalization.CultureInfo.InvariantCulture) + " 秒";
        }

        internal static string ZoneLabel(TimeZoneInfo zone = null)
        {
            var offset = (zone ?? TimeZoneInfo.Local).GetUtcOffset(DateTime.Now);
            return "时间：本机时区 UTC" + (offset < TimeSpan.Zero ? "-" : "+") +
                offset.Duration().ToString(@"hh\:mm");
        }


        internal static string Result(UPilotServerRestartRecord r) => r == null ? "无重启记录" : r.status switch {
            "succeeded" => "成功", "failed" => "失败", "timed_out" => "超时", "stopped" => "已停止", "running" => "进行中", _ => "未知"
        };
        internal static string Summary(UPilotServerRestartRecord r, bool copied = false) => r == null ? "无服务重启记录" :
            ZoneLabel() + "\n结果：" + Result(r) + "  阶段：" + r.phase + "\n操作：" + r.operationId +
            "\n请求：" + Time(r.requestedAtUtcMs, copied) + "  结束：" + Time(r.endedAtUtcMs, copied) +
            "  耗时：" + Duration(r.requestedAtUtcMs, r.endedAtUtcMs);
        internal static string Identity(UPilotServerRestartRecord r) => r == null ? "" :
            "项目：" + r.projectPath + "\nServer PID：" + r.newProcessId + "  创建 ticks：" + r.newProcessCreatedAtTicks +
            "\nBridge session：" + r.newBridgeSessionId + "  Bootstrap 已核验：" + r.bootstrapVerified;
        internal static string Details(UPilotServerRestartRecord r, bool copied = false) => r == null ? "" :
            "\n期限：" + Time(r.deadlineAtUtcMs, copied) + "\n错误：" + r.errorCode + " " + r.error + "\n后续：" + r.nextAction;
        internal static string Full(UPilotServerRestartRecord r, bool copied = false) => Summary(r, copied) + "\n" + Identity(r) + Details(r, copied);
        internal static void DrawGateTable(UPilotServerRestartRecord r, bool detailed = false)
        {
            if (r == null) return;
            foreach (var gate in r.gateDiagnostics ?? Array.Empty<UPilotRestartGate>())
                EditorGUILayout.LabelField("服务生命周期", gate.state + (detailed ? " · " + gate.evidenceCode + " " + gate.evidence : ""));
        }
    }
}
