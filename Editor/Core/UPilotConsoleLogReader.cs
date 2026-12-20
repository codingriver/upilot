// SPDX-License-Identifier: MIT
using System;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace CodingRiver.UPilot
{
    // One adapter for native Console UI and MCP reads. Call only on the Editor thread.
    internal sealed class UPilotConsoleLogReader
    {
        internal static readonly UPilotConsoleLogReader Default = new UPilotConsoleLogReader(
            FindEditorType("LogEntries"), FindEditorType("LogEntry"));
        private const BindingFlags StaticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstanceFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private readonly Type _entryType;
        private readonly MethodInfo _getCount, _getEntry, _start, _end;
        private readonly FieldInfo _message, _mode, _callstackStart;
        internal bool IsAvailable => _entryType != null && _getCount != null && _getEntry != null
            && _getEntry.ReturnType == typeof(bool) && _start != null && _end != null && _message != null;

        internal UPilotConsoleLogReader(Type entriesType, Type entryType)
        {
            _entryType = entryType;
            _getCount = entriesType?.GetMethod("GetCount", StaticFlags, null, Type.EmptyTypes, null);
            if (entryType != null)
                _getEntry = entriesType?.GetMethod("GetEntryInternal", StaticFlags, null, new[] { typeof(int), entryType }, null);
            _start = entriesType?.GetMethod("StartGettingEntries", StaticFlags, null, Type.EmptyTypes, null);
            _end = entriesType?.GetMethod("EndGettingEntries", StaticFlags, null, Type.EmptyTypes, null);
            _message = entryType?.GetField("message", InstanceFlags) ?? entryType?.GetField("condition", InstanceFlags);
            _mode = entryType?.GetField("mode", InstanceFlags);
            _callstackStart = entryType?.GetField("callstackTextStartUTF16", InstanceFlags);
        }

        internal int GetCount() => _getCount == null ? 0 : Convert.ToInt32(Invoke(_getCount, null));

        internal void WithEntries(Action<UPilotConsoleLogReader> read)
        {
            if (!IsAvailable) throw new NotSupportedException("Unity Console 日志读取接口不可用。");
            WithReadScope(() => read(this));
        }

        internal void WithReadScope(Action read)
        {
            if (_start == null || _end == null) throw new NotSupportedException("Unity Console 日志读取作用域不可用。");
            Invoke(_start, null);
            Exception readFailure = null;
            try { read(); }
            catch (Exception ex) { readFailure = ex; throw; }
            finally
            {
                try { Invoke(_end, null); }
                catch (Exception cleanupFailure) when (readFailure != null)
                {
                    // Retain the first exception; releasing the native read scope must not hide it.
                    Logger.LogException(new InvalidOperationException("[UPilot] 结束 Console 日志读取失败。", cleanupFailure));
                }
            }
        }

        internal bool TryRead(int index, out string message, out string stackTrace, out int mode)
        {
            message = stackTrace = string.Empty;
            mode = 0;
            if (!IsAvailable) throw new NotSupportedException("Unity Console 日志读取接口不可用。");
            var entry = Activator.CreateInstance(_entryType);
            if (!(bool)Invoke(_getEntry, new[] { (object)index, entry })) return false;
            mode = _mode == null ? 0 : Convert.ToInt32(_mode.GetValue(entry));
            var raw = Convert.ToString(_message.GetValue(entry)) ?? string.Empty;
            int? offset = _callstackStart == null ? (int?)null : Convert.ToInt32(_callstackStart.GetValue(entry));
            SplitMessage(raw, offset, out message, out stackTrace);
            return true;
        }

        internal static void SplitMessage(string raw, int? callstackOffset, out string message, out string stackTrace)
        {
            raw = raw ?? string.Empty;
            message = raw;
            stackTrace = string.Empty;
            if (callstackOffset.HasValue)
            {
                int offset = callstackOffset.Value;
                if (offset > 0 && offset <= raw.Length)
                {
                    message = raw.Substring(0, offset).TrimEnd('\r', '\n');
                    stackTrace = raw.Substring(offset).TrimStart('\r', '\n');
                }
                return; // Zero means no stack; preserve multiline bodies. Invalid offsets retain all text.
            }
            // Compatibility for Unity versions without the native UTF-16 boundary.
            int newline = raw.IndexOf('\n');
            if (newline < 0) return;
            message = raw.Substring(0, newline).TrimEnd('\r');
            stackTrace = raw.Substring(newline + 1);
        }

        private static Type FindEditorType(string name) => typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor." + name)
            ?? typeof(UnityEditor.Editor).Assembly.GetType("UnityEditorInternal." + name);

        private static object Invoke(MethodInfo method, object[] arguments)
        {
            try { return method.Invoke(null, arguments); }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
