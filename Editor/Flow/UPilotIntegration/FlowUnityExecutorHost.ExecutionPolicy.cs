using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    internal sealed partial class FlowUnityExecutorHost : IFlowVerboseLogHost, IFlowJournalHost, IFlowScopedDiagnosticHost
    {
        public FlowDiagnosticLevel ProjectLogLevel => FlowJournal.ProjectLevel;
        public void WriteFlowDiagnostic(FlowDiagnosticLevel level, FlowDiagnosticLevel minimum, string category,
            string message, System.Exception exception, string scope, bool terminal) =>
            Logger.WriteDiagnostic((Logger.LogLevel)level, category, message + FlowUnityLogFormat.FailureContext(exception),
                (Logger.LogLevel)minimum, exception, scope, terminal);
        // The executor admitted this Debug event against its frozen run level.
        public void WriteFlowVerbose(string message) => WriteFlowDiagnostic(FlowDiagnosticLevel.Debug,
            FlowDiagnosticLevel.Debug, "Flow", message, null, "", false);
        public void WriteFlowJournal(FlowJournalEvent item) => FlowJournal.Write(item);
    }
}
