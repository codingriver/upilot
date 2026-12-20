using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;


namespace CodingRiver.UPilot
{
    public static partial class Logger
    {
        private static readonly Unity.Profiling.ProfilerMarker ProfileDiagnosticPoll = new("UPilot.Logging.Diagnostics.Poll");

        private static readonly DiagnosticBuffer Diagnostics = new(EmitDiagnostic);
        private static readonly DiagnosticBuffer ServiceObservations = new(EmitServiceObservation);
        internal const string ServiceObservationSource = "upilot.service.observation";
        [ThreadStatic] private static ConsoleDiagnosticEmission _consoleDiagnostic;
        private sealed class ConsoleDiagnosticEmission
        {
            internal string Message, Source;
            internal LogType Type;
            internal bool Captured;
            internal int CallbackDepth;
        }
        private static long _nextDiagnosticPoll;

        // Infrastructure failures use this boundary; normal event/report streams remain complete.
        internal static void ReportFailure(string category, string message, Exception exception = null,
            string scope = "", bool terminal = false, string fingerprint = null)
        {
            // Legacy failure reporters also attach unthrown exceptions as explanatory details.
            // Keep their established red Error Console entries; explicit exception emitters retain LogType.Exception.
            var level = exception?.GetBaseException().StackTrace == null ? LogLevel.Error : LogLevel.Exception;
            ReportDiagnostic(level, LogType.Error, category, message, MinLevel, exception, scope, terminal, fingerprint);
        }

        internal static void ReportWarning(string category, string message, string scope = "", string fingerprint = null)
        {
            WriteDiagnostic(LogLevel.Warning, category, message, MinLevel, scope: scope, fingerprint: fingerprint);
        }

        // The owner supplies the effective level. In particular, a running Flow keeps its
        // accepted level even if the project's current level changes before a callback.
        internal static void WriteDiagnostic(LogLevel level, string category, string message, LogLevel minimum,
            Exception exception = null, string scope = "", bool terminal = false, string fingerprint = null)
        {
            if (IsAssetImportWorker) return;
            if (level < LogLevel.Warning)
            {
                if (level >= minimum) WriteOrdinary(level, category, message);
                return;
            }
            var type = level == LogLevel.Exception ? LogType.Exception :
                level == LogLevel.Error ? LogType.Error : LogType.Warning;
            ReportDiagnostic(level, type, category, message, minimum, exception, scope, terminal, fingerprint);
        }

        private static void ReportDiagnostic(LogLevel level, LogType type, string category, string message,
            LogLevel minimum, Exception exception, string scope, bool terminal, string fingerprint)
        {
            bool file = level >= minimum;
            if (IsAssetImportWorker || (!file && level < LogLevel.Error)) return;
            string label = level == LogLevel.Exception ? "EXCEPTION" : level == LogLevel.Warning ? "WARN " : "ERROR";
            string body = message + (exception == null ? "" : "\n" + exception);
            string key = category + "|" + (fingerprint ?? message) + "|" + exception?.GetType().FullName + "|" + exception?.Message;
            Diagnostics.Report(key, $"[{label}] [{category,-8}] {body}", type, scope, terminal, file);
        }

        internal static void ReportServiceObservation(string category, string message, Exception exception = null,
            string scope = "", string fingerprint = null)
        {
            if (IsAssetImportWorker || !ShouldLog(LogLevel.Warning)) return;
            var body = message + (exception == null ? "" : "\n" + exception);
            ServiceObservations.Report(category + "|" + (fingerprint ?? message) + "|" + exception?.GetType().FullName,
                $"[WARN ] [{category,-8}] {body}", LogType.Warning, scope);
        }

        internal static string CaptureDiagnosticSource(string message, LogType type)
        {
            var current = _consoleDiagnostic;
            if (current == null || current.Captured || current.Type != type || current.Message != message ||
                ConsoleCallbackDepth() != current.CallbackDepth + 1) return "";
            current.Captured = true;
            return current.Source;
        }

        // A callback may emit the exact same text before Capture sees the original event.
        // Bind provenance to the synchronous Unity callback depth as well as the thread/scope;
        // nested ordinary logs cannot consume the outer emission, even with stack logging disabled.
        private static int ConsoleCallbackDepth()
        {
            var depth = 0;
            foreach (var frame in new System.Diagnostics.StackTrace(false).GetFrames() ?? Array.Empty<System.Diagnostics.StackFrame>())
            {
                var method = frame.GetMethod();
                if (method?.DeclaringType == typeof(Application) && method.Name == "CallLogCallback") ++depth;
            }
            return depth;
        }

        internal static void CloseDiagnostics(string scope) { Diagnostics.Flush(scope); ServiceObservations.Flush(scope); }
        private static void FlushDiagnostics() { Diagnostics.Flush(); ServiceObservations.Flush(); }
        private static void PollDiagnostics()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now < _nextDiagnosticPoll) return;
            _nextDiagnosticPoll = now + 1000;
            using var profile = ProfileDiagnosticPoll.Auto();
            Diagnostics.Poll();
            ServiceObservations.Poll();
        }

        private static void EmitDiagnostic(string message, LogType type, bool file)
        {
            try { if (file) AppendLine(message); }
            catch (Exception ex) { UnityEngine.Debug.LogError("[UPilot] 日志写入失败\n" + ex); }
            finally { WriteToUnityConsole(message, type); }
        }

        private static void EmitServiceObservation(string message, LogType type, bool file)
        {
            try { if (file) AppendLine(message); }
            catch (Exception ex) { UnityEngine.Debug.LogError("[UPilot] 日志写入失败\n" + ex); }
            finally
            {
                // Capture provenance exists only during this exact Console emission, including aggregate flushes.
                var previous = _consoleDiagnostic;
                var text = message; // Preserve the complete observation and original exception in Capture.
                _consoleDiagnostic = new ConsoleDiagnosticEmission { Message = text, Type = LogType.Warning,
                    Source = ServiceObservationSource, CallbackDepth = ConsoleCallbackDepth() };
                try { UnityEngine.Debug.LogWarning(text); }
                finally { _consoleDiagnostic = previous; }
            }
        }

        internal static void ReportFileDiagnostic(string operation, string path, Exception exception)
        {
            // A broken file destination must never call its own writer again.
            Diagnostics.Report("file|" + operation + "|" + path + "|" + exception.GetType().FullName + "|" + exception.Message,
                $"[UPilot] 日志文件异常 operation={operation} path={path}\n{exception}", LogType.Error, scope: "file|" + path, file: false);
        }

        internal static void FileDiagnosticRecovered(string path) => Diagnostics.Flush("file|" + path);

        internal sealed class DiagnosticBuffer
        {
            internal const long WindowMs = 10000;
            internal const int Capacity = 256;
            private readonly object _gate = new();
            private readonly Dictionary<string, Entry> _entries = new();
            private readonly Action<string, LogType, bool> _emit;
            private readonly Func<long> _clock;
            private sealed class Entry
            {
                internal string Message, Scope;
                internal LogType Type;
                internal long First, Last, Emitted, Pending;
                internal bool File, Terminal;
            }

            internal DiagnosticBuffer(Action<string, LogType, bool> emit, Func<long> clock = null)
            { _emit = emit; _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); }
            internal int Count { get { lock (_gate) return _entries.Count; } }

            internal void Report(string key, string message, LogType type, string scope = "", bool terminal = false, bool file = true)
            {
                var output = new List<(string, LogType, bool)>();
                try
                {
                    lock (_gate)
                    {
                        long now = _clock();
                        key = (scope ?? "") + "\n" + key;
                        if (_entries.TryGetValue(key, out var entry))
                        {
                            entry.Last = now;
                            if (entry.Terminal && terminal) return;
                            if (!terminal && entry.Type == type && entry.File == file)
                            {
                                entry.Pending++;
                                if (now - entry.Emitted >= WindowMs) Summary(entry, now, output);
                                return;
                            }
                            Summary(entry, now, output); // Escalation/terminal must remain immediately visible.
                        }
                        else
                        {
                            if (_entries.Count >= Capacity)
                            {
                                var oldest = _entries.OrderBy(x => x.Value.Last).First();
                                Summary(oldest.Value, now, output);
                                _entries.Remove(oldest.Key);
                            }
                            entry = new Entry { First = now, Scope = scope ?? "" };
                            _entries[key] = entry;
                        }
                        entry.Message = message; entry.Type = type; entry.Last = entry.Emitted = now;
                        entry.File = file; entry.Terminal = terminal;
                        output.Add((entry.Message, entry.Type, entry.File));
                        if (terminal) FlushEntries(scope, true, output);
                    }
                }
                finally { EmitAll(output); }
            }

            internal void Poll()
            {
                var output = new List<(string, LogType, bool)>();
                lock (_gate)
                {
                    long now = _clock();
                    foreach (var item in _entries.ToArray())
                    {
                        if (now - item.Value.Emitted >= WindowMs) Summary(item.Value, now, output);
                        if (now - item.Value.Last >= 60000) _entries.Remove(item.Key);
                    }
                }
                EmitAll(output);
            }

            internal void Flush(string scope = null, bool preserveTerminal = false)
            {
                var output = new List<(string, LogType, bool)>();
                lock (_gate) FlushEntries(scope, preserveTerminal, output);
                EmitAll(output);
            }

            private void FlushEntries(string scope, bool preserveTerminal, List<(string, LogType, bool)> output)
            {
                long now = _clock();
                foreach (var item in _entries.ToArray())
                {
                    if (scope != null && item.Value.Scope != scope) continue;
                    Summary(item.Value, now, output);
                    if (!preserveTerminal || !item.Value.Terminal) _entries.Remove(item.Key);
                }
            }

            private void Summary(Entry entry, long now, List<(string, LogType, bool)> output)
            {
                if (entry.Pending == 0) return;
                long count = entry.Pending; entry.Pending = 0; entry.Emitted = now;
                output.Add((entry.Message + $"\n[UPilot] 合并重复日志 count={count} firstAt={entry.First} lastAt={entry.Last}", entry.Type, entry.File));
            }
            private void EmitAll(List<(string, LogType, bool)> output)
            {
                // Never call a file/Console sink while holding the aggregation lock.
                // File-fault callbacks can reenter this buffer from a different writer lock.
                foreach (var item in output) Emit(item.Item1, item.Item2, item.Item3);
            }
            private void Emit(string message, LogType type, bool file)
            {
                try { _emit(message, type, file); }
                catch (Exception ex) { UnityEngine.Debug.LogError("[UPilot] 诊断输出失败\n" + ex); }
            }
        }
    }
}
