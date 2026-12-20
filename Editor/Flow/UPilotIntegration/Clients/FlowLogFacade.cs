using System;
using CoreLogger = CodingRiver.UPilot.Logger;

namespace Codingriver
{
    /// <summary>
    /// UPilot Flow 的兼容日志门面。诊断文件遵循本轮冻结的日志等级，
    /// Console 仍由核心 Logger 保持错误和警告的最低可见性。
    /// </summary>
    public static class Logger
    {
        public static string LogFilePath
        {
            get => CodingRiver.UPilot.Flow.FlowJournal.CurrentPath;
            set
            {
                if (!string.Equals(value, LogFilePath, StringComparison.OrdinalIgnoreCase))
                    LogWarning("旧版自定义日志路径已忽略；UPilot Flow 统一写入 " + LogFilePath);
            }
        }

        public static LogLevel MinLevel
        {
            get => (LogLevel)(int)CodingRiver.UPilot.Flow.FlowJournal.EffectiveLevel;
            [Obsolete("Set the project log level in UPilot maintenance settings.")] set { }
        }

        public static bool LogToUnityConsole
        {
            get => CoreLogger.LogToUnityConsole;
            set => CoreLogger.SetLogToUnityConsole(value);
        }

        public enum LogLevel
        {
            Debug = 0,
            Info = 1,
            Warning = 2,
            Error = 3,
            Exception = 4
        }

        public static void Debug(string message, params string[] tags)
        {
            if (MinLevel > LogLevel.Debug) return;
            CodingRiver.UPilot.Flow.FlowJournal.Record("", "client.debug", AppendTags(message, tags), "DEBUG");
            Write(LogLevel.Debug, message, tags);
        }

        public static void Log(string message, params string[] tags)
        {
            if (MinLevel > LogLevel.Info) return;
            CodingRiver.UPilot.Flow.FlowJournal.Record("", "client.info", AppendTags(message, tags));
            Write(LogLevel.Info, message, tags);
        }

        public static void LogUI(string message, params string[] tags)
        {
            if (MinLevel > LogLevel.Info) return;
            CodingRiver.UPilot.Flow.FlowJournal.Record("", "client.ui", AppendTags(message, tags));
            Write(LogLevel.Info, "[UI] " + message, tags);
        }

        public static void LogWarning(string message, params string[] tags)
        {
            CodingRiver.UPilot.Flow.FlowJournal.Record("", "client.warning", AppendTags(message, tags), "WARNING");
            Write(LogLevel.Warning, message, tags);
        }

        public static void LogError(string message, params string[] tags)
        {
            Write(LogLevel.Error, message, tags);
        }

        public static void LogException(Exception ex, params string[] tags)
        {
            Write(LogLevel.Exception, ex?.Message, tags, ex);
        }

        public static void LogNetSend(string message, params string[] tags)
        {
            if (!CoreLogger.WireLogsEnabled || MinLevel > LogLevel.Debug) return;
            CodingRiver.UPilot.Flow.FlowJournal.Record("", "client.net_send", AppendTags(message, tags), "DEBUG");
            Write(LogLevel.Debug, "[SEND] " + message, tags);
        }

        public static void LogNetRecv(string message, params string[] tags)
        {
            if (!CoreLogger.WireLogsEnabled || MinLevel > LogLevel.Debug) return;
            CodingRiver.UPilot.Flow.FlowJournal.Record("", "client.net_recv", AppendTags(message, tags), "DEBUG");
            Write(LogLevel.Debug, "[RECV] " + message, tags);
        }

        public static string TruncatePayload(string json, int maxLen = 800)
        {
            return CoreLogger.TruncatePayload(json, maxLen);
        }

        private static void Write(LogLevel level, string message, string[] tags, Exception error = null) =>
            CoreLogger.WriteDiagnostic((CoreLogger.LogLevel)level, "UPilot.Flow", AppendTags(message, tags),
                (CoreLogger.LogLevel)MinLevel, error);

        private static string AppendTags(string message, string[] tags)
        {
            return tags == null || tags.Length == 0
                ? message
                : message + " [" + string.Join(",", tags) + "]";
        }
    }
}
