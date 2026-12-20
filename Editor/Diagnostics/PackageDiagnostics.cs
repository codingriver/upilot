using System;
using System.Threading;
using UnityEngine;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UPilot.Editor.Tests")]

namespace CodingRiver.UPilot
{
    /// <summary>Editor-thread callbacks report faults through the caller captured at dispatch, even after its Step ends.</summary>
    public sealed class PackageOperationFailures
    {
        private readonly Action<Exception, string> _report;
        private readonly Action<string> _reportError;
        private readonly System.Collections.Generic.List<Exception> _reported = new System.Collections.Generic.List<Exception>();
        public Exception Original { get; private set; }
        public Exception Cleanup { get; private set; }
        public Exception Failure => Original ?? Cleanup;

        public bool TerminalErrorReported { get; private set; }

        public PackageOperationFailures(Action<Exception, string> report) : this(report, null) { }

        public PackageOperationFailures(Action<Exception, string> report, Action<string> reportError)
        {
            _report = report ?? throw new ArgumentNullException(nameof(report));
            _reportError = reportError;
        }

        // A producer can finish after Flow stops polling. Preserve its original Error
        // when the terminal summary is the only diagnostic of that failure.
        public void RecordTerminalError(string message, bool independentFailure = false)
        {
            if (TerminalErrorReported || (!independentFailure && Failure != null) || _reportError == null) return;
            _reportError(message);
            TerminalErrorReported = true;
        }

        public void Record(Exception error, string operation)
        {
            if (Original == null) Original = error;
            Additional(error, operation);
        }

        public void RecordCleanup(Exception error, string operation)
        {
            if (Cleanup == null) Cleanup = error;
            Additional(error, operation);
        }

        public bool WasReported(Exception error)
        {
            if (error == null) return false;
            // Reading Task.Exception wraps an already caught single worker fault in AggregateException.
            while (error is AggregateException aggregate && aggregate.InnerExceptions.Count == 1)
                error = aggregate.InnerExceptions[0];
            return _reported.Exists(item => ReferenceEquals(item, error));
        }

        public void Additional(Exception error, string operation)
        {
            if (WasReported(error)) return;
            _report(error, operation);
            while (error is AggregateException aggregate && aggregate.InnerExceptions.Count == 1)
                error = aggregate.InnerExceptions[0];
            _reported.Add(error);
        }
    }

    /// <summary>Optional Editor plugins can report diagnostics with or without the UPilot host.</summary>
    public static class PackageDiagnostics
    {
        private static Action<string, LogType, string, Exception> _sink;

        public static void Bind(Action<string, LogType, string, Exception> sink) =>
            Volatile.Write(ref _sink, sink);

        public static void Log(string source, LogType type, string message, Exception exception = null)
        {
            var sink = Volatile.Read(ref _sink);
            if (sink != null)
                sink(source, type, message, exception);
            else
                WriteToUnity(type, message, exception);
        }

        internal static void WriteToUnity(LogType type, string message, Exception exception)
        {
            if (type == LogType.Exception && exception != null)
                Debug.unityLogger.LogException(exception);
            else
                Debug.unityLogger.Log(type, exception == null ? message : message + "\n" + exception);
        }

        public static void LogException(string source, Exception error) =>
            Log(source, LogType.Exception, "", error);

        public static void OperationFailure(string source, Exception error, PackageOperationFailures owner)
        {
            if (owner == null) LogException(source, error);
            else owner.Record(error, source);
        }

        public static void LogFormat(string source, LogType type, string format, params object[] args) =>
            Log(source, type, string.Format(format, args));
    }
}
