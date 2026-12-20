using CodingRiver.UPilot.Flow;
namespace CodingRiver.UPilot.Flow
{
    internal static class FlowConsoleRecordAdapter
    {
        internal static FlowConsoleRecord FromCapture(ConsoleCaptureRecord value) => value == null ? null : new FlowConsoleRecord {
            diagnosticSource=value.diagnosticSource, sequence=value.sequence, timestampUtcMs=value.timestampUtcMs,
            logType=value.logType, message=value.message, stackTrace=value.stackTrace, isPlaying=value.isPlaying, threadId=value.threadId, firstLine=value.firstLine, lastLine=value.lastLine };
    }
}
