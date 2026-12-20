// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // ── M07 Console DTOs ──────────────────────────────────────────────────────

    [Serializable]
    public class ConsoleLogsGetMessage
    {
        public string id;
        public string type;
        public string name;
        public ConsoleLogsGetPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class ConsoleLogsGetPayload
    {
        public string logType;
        public int count = 100;
    }

    [Serializable]
    public class ConsoleLogsMarkPayload
    {
    }

    [Serializable]
    public class ConsoleLogsTailMessage
    {
        public string id;
        public string type;
        public string name;
        public ConsoleLogsTailPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class ConsoleLogsTailPayload
    {
        public int cursor = -1;
        public int count = 200;
        public string logType;
        public bool includeStackTrace;
        public bool excludeUPilot = true;
        public string[] contains;
        public bool containsAll;
        public string regex;
        public bool newestFirst;
        public int maxMessageLength = 0;
    }

    [Serializable]
    public class ConsoleLogsSearchMessage
    {
        public string id;
        public string type;
        public string name;
        public ConsoleLogsSearchPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class ConsoleLogsSearchPayload
    {
        public int count = 200;
        public string logType;
        public bool includeStackTrace;
        public bool excludeUPilot = true;
        public string[] contains;
        public bool containsAll;
        public string regex;
        public bool newestFirst = true;
        public int maxMessageLength = 0;
    }

    [Serializable]
    public class ConsoleLogEntry
    {
        public int index;
        public string logType;
        public string message;
        public string stackTrace;
        public long timestamp;
        public int count;
    }

    [Serializable]
    public class ConsoleLogsResultPayload
    {
        public List<ConsoleLogEntry> logs = new();
        public int total;
    }

    [Serializable]
    public class ConsoleLogsMarkResultPayload
    {
        public int cursor;
        public int totalCount;
    }

    [Serializable]
    public class ConsoleLogsTailResultPayload
    {
        public List<ConsoleLogEntry> logs = new();
        public int cursor;
        public int nextCursor;
        public int totalCount;
        public int excludedUPilotCount;
        public bool truncated;
    }

    [Serializable]
    public class ConsoleLogsSearchResultPayload
    {
        public List<ConsoleLogEntry> logs = new();
        public int totalCount;
        public int matchedCount;
        public int scannedCount;
        public int excludedUPilotCount;
        public bool truncated;
        public string[] effectiveContains = Array.Empty<string>();
        public string effectiveRegex;
        public string[] matchedFields = { "message", "stackTrace" };
        public string[] ignoredArguments = Array.Empty<string>();
    }

    // ── M07 Console Service ───────────────────────────────────────────────────

    public sealed class UPilotConsoleService
    {
        private const int RingBufferCapacity = 500;

        private static readonly object _ringLock = new();
        private static readonly List<ConsoleLogEntry> _ringBuffer = new(RingBufferCapacity);
        private static bool _subscribed;

        private readonly UPilotBridge _bridge;

        public UPilotConsoleService(UPilotBridge bridge)
        {
            _bridge = bridge;
            EnsureLogSubscription();
        }

        private static void EnsureLogSubscription()
        {
            if (_subscribed) return;
            _subscribed = true;
            UnityEngine.Application.logMessageReceived += OnLogMessageReceived;
        }

        private static void OnLogMessageReceived(string condition, string stackTrace, UnityEngine.LogType logType)
        {
            var entry = new ConsoleLogEntry
            {
                logType = LogTypeToString(logType),
                message = condition ?? "",
                stackTrace = stackTrace ?? "",
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                count = 1,
            };
            lock (_ringLock)
            {
                if (_ringBuffer.Count >= RingBufferCapacity)
                    _ringBuffer.RemoveAt(0);
                _ringBuffer.Add(entry);
            }
        }

        private static string LogTypeToString(UnityEngine.LogType t) => t switch
        {
            UnityEngine.LogType.Error => "Error",
            UnityEngine.LogType.Assert => "Assert",
            UnityEngine.LogType.Warning => "Warning",
            UnityEngine.LogType.Log => "Log",
            UnityEngine.LogType.Exception => "Exception",
            _ => "Log",
        };

        public void RegisterCommands()
        {
            _bridge.Router.Register("console.logs.get", HandleConsoleLogsGetAsync);
            _bridge.Router.Register("console.logs.mark", HandleConsoleLogsMarkAsync);
            _bridge.Router.Register("console.logs.tail", HandleConsoleLogsTailAsync);
            _bridge.Router.Register("console.logs.search", HandleConsoleLogsSearchAsync);
            _bridge.Router.Register("console.clear", HandleConsoleClearAsync);
        }

        private async Task HandleConsoleLogsGetAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<ConsoleLogsGetMessage>(json);
            var logType = msg?.payload?.logType ?? "";
            var count = msg?.payload?.count ?? 100;
            if (count <= 0) count = 1;
            if (count > 1000) count = 1000;

            var tcs = new TaskCompletionSource<ConsoleLogsResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var result = GetConsoleLogs(logType, count);
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "console.logs.get", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"读取控制台日志失败：{ex.Message}", token, "console.logs.get", errorDetail: null, exception: ex);
            }
        }

        private async Task HandleConsoleClearAsync(string id, string json, CancellationToken token)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    ClearConsole();
                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                await tcs.Task;
                await _bridge.SendResultAsync(id, "console.clear", new GenericOkPayload { ok = true }, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"清空控制台失败：{ex.Message}", token, "console.clear", errorDetail: null, exception: ex);
            }
        }

        private async Task HandleConsoleLogsMarkAsync(string id, string json, CancellationToken token)
        {
            var tcs = new TaskCompletionSource<ConsoleLogsMarkResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var total = GetLogEntryCount();
                    tcs.TrySetResult(new ConsoleLogsMarkResultPayload { cursor = total, totalCount = total });
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "console.logs.mark", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"标记控制台日志游标失败：{ex.Message}", token, "console.logs.mark", errorDetail: null, exception: ex);
            }
        }

        private async Task HandleConsoleLogsTailAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<ConsoleLogsTailMessage>(json);
            var payload = msg?.payload ?? new ConsoleLogsTailPayload();
            NormalizeTailPayload(payload);

            var tcs = new TaskCompletionSource<ConsoleLogsTailResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.TrySetResult(TailConsoleLogs(payload));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "console.logs.tail", result, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"读取控制台增量日志失败：{ex.Message}", token, "console.logs.tail", errorDetail: null, exception: ex);
            }
        }

        private async Task HandleConsoleLogsSearchAsync(string id, string json, CancellationToken token)
        {
            var definitions = Flow.FlowEditorModules.Current.Definitions;
            var input = definitions.SchemaProperty(definitions.ParseObject(json), "payload");
            definitions.RequireType(input, "object");
            var allowed = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            foreach (var field in typeof(ConsoleLogsSearchPayload).GetFields()) allowed.Add(field.Name);
            foreach (var field in input.Elements())
                if (!allowed.Contains(definitions.SchemaName(field)))
                    throw new ArgumentException("Unknown Console search field: " + definitions.SchemaName(field));
            var msg = JsonUtility.FromJson<ConsoleLogsSearchMessage>(json);
            var payload = msg?.payload ?? new ConsoleLogsSearchPayload();
            NormalizeSearchPayload(payload);

            var tcs = new TaskCompletionSource<ConsoleLogsSearchResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.TrySetResult(SearchConsoleLogs(payload));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "console.logs.search", result, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"搜索控制台日志失败：{ex.Message}", token, "console.logs.search", errorDetail: null, exception: ex);
            }
        }

        // ── public API — ring buffer primary, reflection fallback ────────────

        private static ConsoleLogsResultPayload GetConsoleLogs(string logType, int count)
        {
            // Primary: read from Application.logMessageReceived ring buffer
            var result = GetLogsFromRingBuffer(logType, count);
            if (result.logs.Count > 0)
                return result;

            // Fallback: reflection on public LogEntries API
            return GetLogsViaReflection(logType, count);
        }

        private static ConsoleLogsResultPayload GetLogsFromRingBuffer(string logType, int count)
        {
            var result = new ConsoleLogsResultPayload();
            lock (_ringLock)
            {
                for (int i = _ringBuffer.Count - 1; i >= 0 && result.logs.Count < count; i--)
                {
                    var entry = _ringBuffer[i];
                    if (!string.IsNullOrEmpty(logType) &&
                        !string.Equals(entry.logType, logType, StringComparison.OrdinalIgnoreCase))
                        continue;
                    result.logs.Add(entry);
                }
            }
            result.total = result.logs.Count;
            return result;
        }

        private static ConsoleLogsResultPayload GetLogsViaReflection(string logType, int count)
        {
            var result = new ConsoleLogsResultPayload();
            var reader = UPilotConsoleLogReader.Default;
            int total = reader.GetCount();
            if (total == 0) return result;
            if (!reader.IsAvailable)
            {
                var type = GetLogEntriesType();
                if (type != null) reader.WithReadScope(() => result = FallbackGetLogs(type, logType, count, total));
                return result;
            }
            reader.WithEntries(entries =>
            {
                for (int i = total - 1; i >= 0 && result.logs.Count < count; i--)
                {
                    if (!entries.TryRead(i, out var message, out var stackTrace, out int mode)) continue;
                    var entryType = ModeToLogType(mode);
                    if (!string.IsNullOrEmpty(logType) && !string.Equals(entryType, logType, StringComparison.OrdinalIgnoreCase)) continue;
                    result.logs.Add(new ConsoleLogEntry
                    {
                        index = i, logType = entryType, message = message, stackTrace = stackTrace,
                        timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), count = 1
                    });
                }
            });
            result.total = result.logs.Count;
            return result;
        }

        private static ConsoleLogsResultPayload FallbackGetLogs(System.Type logEntriesType, string logType, int count, int totalCount)
        {
            var result = new ConsoleLogsResultPayload();

            var getEntryAtIndex = logEntriesType.GetMethod("GetEntryStringAtIndex",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (getEntryAtIndex == null) return result;

            for (int i = totalCount - 1; i >= 0 && result.logs.Count < count; i--)
            {
                string msg = getEntryAtIndex.Invoke(null, new object[] { i })?.ToString() ?? "";
                result.logs.Add(new ConsoleLogEntry
                {
                    index = i,
                    logType = "Log",
                    message = msg,
                    stackTrace = "",
                    timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    count = 1
                });
            }
            result.total = result.logs.Count;
            return result;
        }

        private static void NormalizeTailPayload(ConsoleLogsTailPayload payload)
        {
            if (payload.count <= 0) payload.count = 1;
            if (payload.count > 5000) payload.count = 5000;
            if (payload.contains == null) payload.contains = Array.Empty<string>();
            if (payload.maxMessageLength < 0) payload.maxMessageLength = 0;
        }

        private static void NormalizeSearchPayload(ConsoleLogsSearchPayload payload)
        {
            if (payload.count <= 0) payload.count = 1;
            if (payload.count > 5000) payload.count = 5000;
            if (payload.contains == null) payload.contains = Array.Empty<string>();
            if (payload.maxMessageLength < 0) payload.maxMessageLength = 0;
        }

        private static ConsoleLogsTailResultPayload TailConsoleLogs(ConsoleLogsTailPayload payload)
        {
            int total = GetLogEntryCount();
            int cursor = payload.cursor < 0 ? total : payload.cursor;
            if (cursor < 0) cursor = 0;
            if (cursor > total) cursor = total;

            var result = new ConsoleLogsTailResultPayload
            {
                cursor = cursor,
                nextCursor = total,
                totalCount = total,
            };

            WithLogEntries(reader =>
            {
                if (payload.newestFirst)
                {
                    for (int i = total - 1; i >= cursor && result.logs.Count < payload.count; i--)
                        TryAddLogEntry(result.logs, i, payload, reader,
                            ref result.excludedUPilotCount);
                }
                else
                {
                    for (int i = cursor; i < total && result.logs.Count < payload.count; i++)
                        TryAddLogEntry(result.logs, i, payload, reader,
                            ref result.excludedUPilotCount);
                }
            });

            result.truncated = CountPotentialRange(cursor, total) > result.logs.Count && result.logs.Count >= payload.count;
            return result;
        }

        private static ConsoleLogsSearchResultPayload SearchConsoleLogs(ConsoleLogsSearchPayload payload)
        {
            int total = GetLogEntryCount();
            var result = new ConsoleLogsSearchResultPayload
            {
                totalCount = total,
                effectiveContains = payload.contains ?? Array.Empty<string>(),
                effectiveRegex = payload.regex ?? "",
            };

            WithLogEntries(reader =>
            {
                if (payload.newestFirst)
                {
                    for (int i = total - 1; i >= 0; i--)
                    {
                        result.scannedCount++;
                        if (TryAddLogEntry(result.logs, i, payload, reader,
                                ref result.excludedUPilotCount))
                            result.matchedCount++;
                        if (result.logs.Count >= payload.count) break;
                    }
                }
                else
                {
                    for (int i = 0; i < total; i++)
                    {
                        result.scannedCount++;
                        if (TryAddLogEntry(result.logs, i, payload, reader,
                                ref result.excludedUPilotCount))
                            result.matchedCount++;
                        if (result.logs.Count >= payload.count) break;
                    }
                }
            });

            result.truncated = result.logs.Count >= payload.count;
            return result;
        }

        private static int CountPotentialRange(int cursor, int total)
        {
            return total > cursor ? total - cursor : 0;
        }

        private static bool TryAddLogEntry(
            List<ConsoleLogEntry> logs,
            int index,
            ConsoleLogsTailPayload payload,
            UPilotConsoleLogReader reader,
            ref int excludedUPilotCount)
        {
            return TryAddLogEntryCore(
                logs, index, payload.logType, payload.includeStackTrace, payload.excludeUPilot,
                payload.contains, payload.containsAll, payload.regex, payload.maxMessageLength,
                reader, ref excludedUPilotCount);
        }

        private static bool TryAddLogEntry(
            List<ConsoleLogEntry> logs,
            int index,
            ConsoleLogsSearchPayload payload,
            UPilotConsoleLogReader reader,
            ref int excludedUPilotCount)
        {
            return TryAddLogEntryCore(
                logs, index, payload.logType, payload.includeStackTrace, payload.excludeUPilot,
                payload.contains, payload.containsAll, payload.regex, payload.maxMessageLength,
                reader, ref excludedUPilotCount);
        }

        private static bool TryAddLogEntryCore(
            List<ConsoleLogEntry> logs,
            int index,
            string logType,
            bool includeStackTrace,
            bool excludeUPilot,
            string[] contains,
            bool containsAll,
            string regex,
            int maxMessageLength,
            UPilotConsoleLogReader reader,
            ref int excludedUPilotCount)
        {
            if (!reader.TryRead(index, out var msg, out var stackTrace, out int mode)) return false;
            string entryType = ModeToLogType(mode);
            if (!string.IsNullOrEmpty(logType) &&
                !string.Equals(entryType, logType, StringComparison.OrdinalIgnoreCase))
                return false;

            if (excludeUPilot && IsUPilotOwnedLog(msg, stackTrace))
            {
                excludedUPilotCount++;
                return false;
            }

            if (!MatchesText(msg, stackTrace, contains, containsAll, regex))
                return false;

            if (maxMessageLength > 0 && msg.Length > maxMessageLength)
                msg = msg.Substring(0, maxMessageLength);

            logs.Add(new ConsoleLogEntry
            {
                index = index,
                logType = entryType,
                message = msg,
                stackTrace = includeStackTrace ? stackTrace : "",
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                count = 1
            });
            return true;
        }

        private static bool MatchesText(string message, string stackTrace, string[] contains, bool containsAll, string regex)
        {
            string haystack = message + "\n" + stackTrace;
            bool hasContains = contains != null && contains.Length > 0;

            if (hasContains)
            {
                bool any = false;
                foreach (var raw in contains)
                {
                    if (string.IsNullOrEmpty(raw)) continue;
                    bool hit = haystack.IndexOf(raw, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (containsAll && !hit) return false;
                    if (hit) any = true;
                }
                if (!containsAll && !any) return false;
            }

            if (!string.IsNullOrEmpty(regex))
            {
                try
                {
                    if (!Regex.IsMatch(haystack, regex, RegexOptions.IgnoreCase))
                        return false;
                }
                catch
                {
                    return false;
                }
            }

            return true;
        }

        internal static bool IsUPilotOwnedLog(string message, string stackTrace)
        {
            string trimmedMessage = (message ?? string.Empty).TrimStart();
            if (trimmedMessage.StartsWith("[UPilot]", StringComparison.OrdinalIgnoreCase)
                || trimmedMessage.StartsWith("[UPilot Flow]", StringComparison.OrdinalIgnoreCase)
                || HasInfrastructureCategoryPrefix(trimmedMessage, "COMMAND ")
                || HasInfrastructureCategoryPrefix(trimmedMessage, "NETWORK "))
                return true;

            string stack = stackTrace ?? string.Empty;
            return stack.IndexOf("CodingRiver.UPilot.Logger:WriteToUnityConsole", StringComparison.OrdinalIgnoreCase) >= 0
                || stack.IndexOf("CodingRiver.UPilot.Logger.WriteToUnityConsole", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool HasInfrastructureCategoryPrefix(string message, string category)
        {
            return message.StartsWith("[INFO ] [" + category + "]", StringComparison.OrdinalIgnoreCase)
                || message.StartsWith("[WARN ] [" + category + "]", StringComparison.OrdinalIgnoreCase)
                || message.StartsWith("[ERROR] [" + category + "]", StringComparison.OrdinalIgnoreCase);
        }

        internal static ConsoleSummaryPayload CaptureSummary(int samplesPerType = 3)
        {
            samplesPerType = Math.Max(0, samplesPerType);
            var result = new ConsoleSummaryPayload
            {
                source = "UnityEditor.LogEntries",
                classification = "UPilotConsoleService.ModeToLogType/v1",
                startCount = GetLogEntryCount(),
            };

            WithLogEntries(reader =>
            {
                for (int i = 0; i < result.startCount; i++)
                {
                    if (!reader.TryRead(i, out var message, out _, out int mode)) continue;

                    AddToSummary(result, new ConsoleLogEntry
                    {
                        index = i,
                        logType = ModeToLogType(mode),
                        message = message.Length > 500 ? message.Substring(0, 500) : message,
                        stackTrace = string.Empty,
                        timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        count = 1,
                    }, samplesPerType);
                }
            });

            result.endCount = GetLogEntryCount();
            result.stable = result.startCount == result.endCount;
            return result;
        }

        internal static void AddToSummary(
            ConsoleSummaryPayload summary,
            ConsoleLogEntry entry,
            int samplesPerType)
        {
            if (summary == null || entry == null) return;
            summary.total++;
            switch (entry.logType)
            {
                case "Warning": summary.warningCount++; break;
                case "Error": summary.errorCount++; break;
                case "Assert": summary.assertCount++; break;
                case "Exception": summary.exceptionCount++; break;
                default: summary.logCount++; break;
            }

            if (samplesPerType <= 0) return;
            int existingSamples = 0;
            foreach (var sample in summary.samples)
            {
                if (string.Equals(sample.logType, entry.logType, StringComparison.OrdinalIgnoreCase))
                    existingSamples++;
            }
            if (existingSamples < samplesPerType)
                summary.samples.Add(entry);
        }

        internal static int MarkSequence()
        {
            var method = GetLogEntriesType()?.GetMethod("GetCount", BindingFlags.Public | BindingFlags.Static);
            if (method == null) throw new NotSupportedException("Console cursor unavailable");
            return (int)method.Invoke(null, null);
        }

        internal static List<ConsoleLogEntry> ReadPhaseRange(int start, int end)
        {
            var logs = new List<ConsoleLogEntry>();
            var payload = new ConsoleLogsTailPayload { includeStackTrace = true, excludeUPilot = true, maxMessageLength = 8192 };
            WithLogEntries(reader =>
            {
                int excluded = 0;
                for (int i = Math.Max(0, start); i <= end && i < start + 500; i++)
                    TryAddLogEntry(logs, i, payload, reader, ref excluded);
            });
            return logs;
        }

        private static int GetLogEntryCount() => UPilotConsoleLogReader.Default.GetCount();

        private static void WithLogEntries(Action<UPilotConsoleLogReader> action)
        {
            var reader = UPilotConsoleLogReader.Default;
            if (reader.IsAvailable) reader.WithEntries(action);
        }

        private static Type GetLogEntriesType()
        {
            return typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.LogEntries")
                ?? typeof(UnityEditor.Editor).Assembly.GetType("UnityEditorInternal.LogEntries");
        }

        internal static string ModeToLogType(int mode)
        {
            if ((mode & (1 << 0)) != 0) return "Error";
            if ((mode & (1 << 1)) != 0) return "Assert";
            if ((mode & (1 << 3)) != 0) return "Exception";
            if ((mode & (1 << 8)) != 0) return "Error";
            if ((mode & (1 << 11)) != 0) return "Error";
            if ((mode & (1 << 9)) != 0) return "Warning";
            if ((mode & (1 << 12)) != 0) return "Warning";
            return "Log";
        }

        private static void ClearConsole()
        {
            var logEntriesType = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.LogEntries");
            if (logEntriesType == null)
                logEntriesType = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditorInternal.LogEntries");
            if (logEntriesType == null) return;

            var clearMethod = logEntriesType.GetMethod("Clear",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            clearMethod?.Invoke(null, null);
        }
    }
}
