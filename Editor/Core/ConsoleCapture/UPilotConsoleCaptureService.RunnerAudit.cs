using System;
using System.IO;
using System.Threading;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotConsoleCaptureService
    {
        [Serializable] private sealed class RunnerStopMarker
        {
            public string disposition = "manual_preemption", initiator = "FlowRunner";
            public string session, operation, selection;
            public long timeUtcMs;
        }
        private const string RunnerAuditSource = "UPilot.FlowRunner.ManualStop";
        private static string Marker(string session, string operation, string selection, long at) =>
            JsonUtility.ToJson(new RunnerStopMarker { session = session, operation = operation, selection = selection, timeUtcMs = at });

        // Text captures share one ranged file, without a per-session manifest on disk. Put the
        // disposition INSIDE the original authenticated range, not in Unity's global Console.
        // Caller holds CaptureLock; no subsequent record can slip in before intake is disabled.
        private static void AppendRunnerStopRecord(ActiveCapture active, string op, string selection, long at)
        {
            var m = active.Manifest;
            var record = new FlowConsoleRecord { sequence = m.nextSequence, timestampUtcMs = at, logType = "Log",
                diagnosticSource = RunnerAuditSource, message = Marker(m.sessionId, op, selection, at), stackTrace = "",
                threadId = Thread.CurrentThread.ManagedThreadId, isPlaying = s_isPlaying };
            if (!active.Writer.Offer(record, MaxPendingRecords + 1)) throw new IOException("FLOW_CAPTURE_PREEMPT_AUDIT_NOT_ACCEPTED");
            m.nextSequence++; m.totalCount++; m.logCount++;
        }

        internal static void VerifyRunnerStopRecord(ConsoleCaptureManifest expected, FlowConsoleRecord last)
        {
            if (expected?.ManuallyPreempted != true || expected.stopInitiator != "FlowRunner" || last == null
                || last.sequence != expected.nextSequence - 1 || last.diagnosticSource != RunnerAuditSource
                || last.message != Marker(expected.sessionId, expected.stopOperationId, expected.stopSelection, expected.stopRequestedAtUtcMs))
                throw new InvalidDataException("FLOW_CAPTURE_PREEMPT_AUDIT_MISSING");
        }
    }
}
