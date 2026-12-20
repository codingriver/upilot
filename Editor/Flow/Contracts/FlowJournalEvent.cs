using System;

namespace CodingRiver.UPilot.Flow
{
    public enum FlowDiagnosticLevel { Debug, Info, Warning, Error, Exception }

    /// <summary>Detached diagnostic evidence. Never an execution or lifecycle authority.</summary>
    [Serializable]
    public sealed class FlowJournalEvent
    {
        public string eventId, eventType, level = "INFO", source = "Unity";
        public string outputDirectory, minimumLevel;
        public string operationId, suiteRunId, runId, caseId, selectionId, instanceId, stepId, nodeId, phase;
        public string outcome, detail, argumentsJson, inputsJson, outputsJson, errorCode, diagnostic, reportDirectory;
        public string fsm, uStatus, stateEvidence, commitId, loop;
        public long timestampUtcMs, durationMs, timeoutMs;
        public FlowPerformanceSnapshot performance;
    }

    /// <summary>Optional scoped output for hosts that can honor an accepted run's frozen threshold.</summary>
    public interface IFlowScopedDiagnosticHost
    {
        FlowDiagnosticLevel ProjectLogLevel { get; }
        void WriteFlowDiagnostic(FlowDiagnosticLevel level, FlowDiagnosticLevel minimum, string category,
            string message, Exception exception, string scope, bool terminal);
    }

    public interface IFlowJournalHost
    {
        void WriteFlowJournal(FlowJournalEvent item);
    }
}
