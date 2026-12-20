// -----------------------------------------------------------------------
// upilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    /// <summary>Daily append-only diagnostics; retention follows the project logging setting.</summary>
    [InitializeOnLoad]
    public static partial class Logger
    {
        private static readonly object FileLock = new object();
        private static readonly int MainThreadId;
        private static readonly int CurrentProcessId;
        private static readonly DateTime CurrentProcessStartTime;
        private static readonly bool IsAssetImportWorker;

        private static readonly string SessionMarkerPath;
        private static bool _sessionPrepared;
        private static string _pendingSessionHeader;

        internal const string CaptureReadPrefix = "[WARN ] [Flow    ] [UPilot][Flow][CaptureRead] ";
        internal const int MaxLogEntryChars = 64 * 1024;

        public static string LastFileError { get; private set; } = string.Empty;

        public static string ProjectLogsDirectory
        {
            get
            {
                return UPilotOutputPaths.Resolve(UPilotOutputPaths.Root, UPilotProjectConfig.ProjectRoot);
            }
        }

        private static string BaseLogPath => UPilotOutputPaths.Resolve(UPilotOutputPaths.UnityLog, UPilotProjectConfig.ProjectRoot);
        private static readonly UPilotDailyLogFile DailyFile = new(BaseLogPath);
        public static string LogFilePath => UPilotDailyLogFile.ResolveExisting(BaseLogPath);

        /// <summary>
        /// 项目日志级别。真实失败始终在 Unity Console 报红。
        /// </summary>
        public static volatile LogLevel MinLevel = LogLevel.Info;

        public const string LogToUnityConsolePrefsKey = "CodingRiver.UPilot.Logger.LogToUnityConsole";

        /// <summary>
        /// 是否同时将普通信息日志输出到 Unity Editor Console。默认开启；警告、错误和异常不受此开关影响。
        /// </summary>
        public static bool LogToUnityConsole = true;
        private static bool _debugWireLogsEnabled = EditorPrefs.GetBool(UPilotPreferences.DebugWireLogsKey, false);
        internal static bool WireLogsEnabled => _debugWireLogsEnabled;

        /// <summary>
        /// 当前线程是否为主线程。
        /// </summary>
        private static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == MainThreadId;

        static Logger()
        {

            MainThreadId = Thread.CurrentThread.ManagedThreadId;

            var process = System.Diagnostics.Process.GetCurrentProcess();
            CurrentProcessId = process.Id;
            CurrentProcessStartTime = process.StartTime;
            IsAssetImportWorker = AssetDatabase.IsAssetImportWorkerProcess();

            SessionMarkerPath = Path.Combine(ProjectLogsDirectory, ".session");
            if (!IsAssetImportWorker)
            {
                BindPackageDiagnostics();
                // One notice per physical read, even when two independent passes cover the same range.
                // Use the same provenance-tagged sink as ReportServiceObservation, without burst merging.
                Flow.FlowUnityLogFormat.FullReadWarning = text => {
                    if (ShouldLog(LogLevel.Warning)) EmitServiceObservation(CaptureReadPrefix + text, LogType.Warning, true);
                };
                EditorApplication.update += PollDiagnostics;
                EditorApplication.quitting += FlushDiagnostics;
                AssemblyReloadEvents.beforeAssemblyReload += FlushDiagnostics;
            }

            if (IsAssetImportWorker)
            {
                _sessionPrepared = true;
            }
            else if (IsNewSession())
            {
                InitializeNewSession();
            }
            else
            {
                _sessionPrepared = true;
            }
        }

        public static void SetLogToUnityConsole(bool enabled)
        {
            var candidate = new UPilotUserSettingsData { logToUnityConsole = enabled };
            if (!UPilotUserSettings.TrySaveGeneralSettings(candidate, "", UPilotGeneralSettingsFields.LogToUnityConsole, out var error))
                throw new InvalidOperationException(error);
        }

        internal static void SetWireLogsEnabled(bool enabled)
        {
            _debugWireLogsEnabled = enabled;
        }

        // ── 会话检测与初始化 ──────────────────────────────────────────────────

        private static bool IsNewSession()
        {
            try
            {
                if (!File.Exists(SessionMarkerPath)) return true;
                var content = File.ReadAllText(SessionMarkerPath, Encoding.UTF8);
                var parts = content.Split('|');
                if (parts.Length >= 2 &&
                    int.TryParse(parts[0], out var pid) &&
                    DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                        out var processStartTime))
                {
                    return pid != CurrentProcessId || processStartTime.ToUniversalTime() != CurrentProcessStartTime.ToUniversalTime();
                }
            }
            catch (Exception ex)
            {
                ReportFileFailure("read session marker", ex);
            }
            return true;
        }

        private static void InitializeNewSession()
        {
            try
            {
                lock (FileLock)
                {
                    UPilotDailyLogFile.RequireSafePath(SessionMarkerPath);
                    Directory.CreateDirectory(ProjectLogsDirectory);
                    File.WriteAllText(SessionMarkerPath, $"{CurrentProcessId}|{CurrentProcessStartTime:O}", Encoding.UTF8);
                    _sessionPrepared = true;
                    var header = new StringBuilder();
                    header.AppendLine("════════════════════════════════════════════════════════════");
                    header.AppendLine("Session Start");
                    header.AppendLine($"Timestamp    : {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
                    header.AppendLine($"Unity Ver    : {Application.unityVersion}");
                    header.AppendLine($"Platform     : {Application.platform}");
                    header.AppendLine($"Product Name : {Application.productName}");
                    header.AppendLine($"Process Id   : {CurrentProcessId}");
                    header.AppendLine($"MainThreadId : {MainThreadId}");
                    header.AppendLine("════════════════════════════════════════════════════════════");

                    _pendingSessionHeader = header.ToString();
                    if (UPilotProjectConfig.IsLoaded) ApplyProjectLevel(MinLevel);
                }
            }
            catch (Exception ex)
            {
                ReportFileFailure("准备日志文件", ex);
            }
        }

        // ── 日志级别 ──────────────────────────────────────────────────────────

        internal static void ApplyProjectLevel(LogLevel minimum)
        {
            MinLevel = minimum;
            var header = Interlocked.Exchange(ref _pendingSessionHeader, null);
            if (header == null || minimum > LogLevel.Info) return;
            DailyFile.Append(header + Environment.NewLine, DateTime.Now.Date, ReportFileFailure);
            WriteToUnityConsole(header, LogType.Log);
        }

        public enum LogLevel
        {
            Debug = 0,
            Info = 1,
            Warning = 2,
            Error = 3,
            Exception = 4
        }

        private static bool ShouldLog(LogLevel level) => level >= MinLevel;

        // ── 文件故障 ──────────────────────────────────────────────────────────

        private static void ReportFileFailure(string operation, Exception ex) => ReportFileFailure(operation, BaseLogPath, ex);

        private static void ReportFileFailure(string operation, string path, Exception ex)
        {
            LastFileError = $"{operation} path={path}: {ex}";
            UPilotDailyLogFile.ReportError(operation, path, ex);
        }

        internal static string TruncateLogEntry(string value, int maxChars = MaxLogEntryChars)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxChars) return value;
            return value.Substring(0, maxChars) + $" ... [truncated, total={value.Length}]";
        }

        // ── 核心写入 ──────────────────────────────────────────────────────────

        /// <summary>
        /// 将一行文本追加到日志文件。自动在行首添加毫秒级本地时间戳、线程/帧号、标签，立即落盘。
        /// </summary>
        /// <param name="line">日志正文（通常已包含 [LEVEL] message）。</param>
        /// <param name="tags">可选标签列表，会追加在行尾。</param>
        public static void AppendLine(string line, params string[] tags)
        {
            if (IsAssetImportWorker || string.IsNullOrEmpty(line)) return;
            EnsureSessionLogFile();

            var sb = new StringBuilder();
            sb.Append($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}]");

            if (IsMainThread)
            {
                sb.Append($" [frame:{Time.frameCount}]");
            }
            else
            {
                sb.Append($" [thread:{Thread.CurrentThread.ManagedThreadId}]");
            }

            sb.Append($" {line}");

            if (tags != null && tags.Length > 0)
            {
                sb.Append($" [{string.Join(",", tags)}]");
            }

            DailyFile.Append(sb.ToString() + Environment.NewLine, DateTime.Now.Date, ReportFileFailure);
        }

        /// <summary>File-only on success; IO failures always enter the Unity Console as errors.</summary>
        internal static bool TryAppendFileOnly(string line, string path = null)
        {
            if (path == null)
                return DailyFile.Append($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {line}\n", DateTime.Now.Date, ReportFileFailure);
            try
            {
                lock (FileLock)
                {
                    UPilotDailyLogFile.RequireSafePath(path);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    UPilotDailyLogFile.RequireSafePath(path);
                    File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {line}\n", new UTF8Encoding(false));
                }
                return true;
            }
            catch (Exception ex) { ReportFileFailure("write", path, ex); return false; }
        }

        private static void EnsureSessionLogFile()
        {
            lock (FileLock)
            {
                if (_sessionPrepared)
                    return;

                try
                {
                    Directory.CreateDirectory(ProjectLogsDirectory);

                    if (IsNewSession())
                    {
                        InitializeNewSession();
                    }
                    else
                    {
                        _sessionPrepared = true;
                    }
                }
                catch (Exception ex)
                {
                    ReportFileFailure("prepare session", ex);
                    _sessionPrepared = true;
                }
            }
        }

        // ── Console 双写 ──────────────────────────────────────────────────────

        private static void WriteToUnityConsole(string line, LogType logType, params string[] tags)
        {
            if (IsAssetImportWorker) return;
            if (!LogToUnityConsole && logType != LogType.Warning && logType != LogType.Error && logType != LogType.Exception) return;
            if (string.IsNullOrEmpty(line)) return;

            var sb = new StringBuilder();
            sb.Append(line);
            if (tags != null && tags.Length > 0)
            {
                sb.Append($" [{string.Join(",", tags)}]");
            }

            var message = TruncateLogEntry(sb.ToString());
            switch (logType)
            {
                case LogType.Warning:
                    UnityEngine.Debug.LogWarning(message);
                    break;
                case LogType.Error:
                    UnityEngine.Debug.LogError(message);
                    break;
                case LogType.Exception:
                    // The message contains the original exception and its stack, plus operation context
                    // or a repeat count. Do not manufacture an exception at this sink.
                    UnityEngine.Debug.LogFormat(LogType.Exception, LogOption.NoStacktrace, null, "{0}", message);
                    break;
                default:
                    UnityEngine.Debug.Log(message);
                    break;
            }
        }

        // ── 带分类的写入接口 ──────────────────────────────────────────────────

        public static void LogDebug(string category, string message, params string[] tags)
        {
            if (ShouldLog(LogLevel.Debug)) WriteOrdinary(LogLevel.Debug, category, message, tags);
        }

        private static void WriteOrdinary(LogLevel level, string category, string message, string[] tags = null)
        {
            var label = level == LogLevel.Debug ? "DEBUG" : "INFO ";
            var line = $"[{label}] [{category,-8}] {message}";
            AppendLine(line, tags);
            if ((category == "COMMAND" || category == "NETWORK") && UPilotTestService.Instance?.IsRunning == true)
                return;
            WriteToUnityConsole(line, LogType.Log, tags);
        }

        /// <summary>普通信息日志（带分类）。格式：[timestamp] [frame] [INFO ] [CATEGORY] message</summary>
        public static void Log(string category, string message)
        {
            if (ShouldLog(LogLevel.Info)) WriteOrdinary(LogLevel.Info, category, message);
        }

        /// <summary>普通信息日志（带分类与标签）。</summary>
        public static void Log(string category, string message, params string[] tags)
        {
            if (ShouldLog(LogLevel.Info)) WriteOrdinary(LogLevel.Info, category, message, tags);
        }

        /// <summary>警告日志（带分类）。格式：[timestamp] [frame] [WARN ] [CATEGORY] message</summary>
        public static void LogWarning(string category, string message)
        {
            if (!ShouldLog(LogLevel.Warning)) return;
            AppendLine($"[WARN ] [{category,-8}] {message}");
            WriteToUnityConsole($"[WARN ] [{category,-8}] {message}", LogType.Warning);
        }

        /// <summary>警告日志（带分类与标签）。</summary>
        public static void LogWarning(string category, string message, params string[] tags)
        {
            if (!ShouldLog(LogLevel.Warning)) return;
            AppendLine($"[WARN ] [{category,-8}] {message}", tags);
            WriteToUnityConsole($"[WARN ] [{category,-8}] {message}", LogType.Warning, tags);
        }

        /// <summary>错误日志（带分类）。格式：[timestamp] [frame] [ERROR] [CATEGORY] message</summary>
        public static void LogError(string category, string message)
        {
            LogError(category, message, null);
        }

        /// <summary>错误日志（带分类与标签）。</summary>
        public static void LogError(string category, string message, params string[] tags)
        {
            var line = $"[ERROR] [{category,-8}] {message}";
            if (ShouldLog(LogLevel.Error)) AppendLine(line, tags);
            WriteToUnityConsole(line, LogType.Error, tags);
        }

        public static void LogException(Exception ex)
        {
            LogException(ex, null);
        }

        public static void LogException(Exception ex, params string[] tags)
        {
            if (ex == null || IsAssetImportWorker) return;
            var line = $"[EXCEPTION] {ex}";
            AppendLine(line, tags);
            if (tags == null || tags.Length == 0) UnityEngine.Debug.LogException(ex);
            else WriteToUnityConsole(line, LogType.Exception, tags);
        }

        // ── 网络通信日志 ───────────────────────────────────────────────────────

        public static void LogNetwork(string category, string message, bool isSend = true)
        {
            if (!_debugWireLogsEnabled) return;
            var sign = isSend ? "SEND" : "RECV";
            if (!ShouldLog(LogLevel.Debug)) return;
            AppendLine($"[DEBUG] [{category,-8}] [{sign}] {message}");
            if (UPilotTestService.Instance?.IsRunning != true)
                WriteToUnityConsole($"[DEBUG] [{category,-8}] [{sign}] {message}", LogType.Log);
        }


        // ── 工具方法 ─────────────────────────────────────────────────────────

        /// <summary>
        /// 截断超长 JSON payload，避免单条日志过大。
        /// </summary>
        public static string TruncatePayload(string json, int maxLen = 800)
        {
            if (string.IsNullOrEmpty(json) || json.Length <= maxLen) return json;
            return json.Substring(0, maxLen) + $" ... [truncated, total={json.Length}]";
        }

        public static void RevealLogFile()
        {
            try
            {
                var path = LogFilePath;
                if (!File.Exists(path))
                {
                    EditorUtility.DisplayDialog("UPilot", "日志尚未生成。", "确定");
                    return;
                }
                EditorUtility.RevealInFinder(path);
            }
            catch (Exception ex)
            {
                ReportFileFailure("reveal", ex);
                EditorUtility.DisplayDialog("UPilot", $"无法打开日志: {ex.Message}", "确定");
            }
        }
    }
}
