using System;
using System.Threading;

namespace CodingRiver.UPilot.Flow
{
    public sealed class FlowSuiteReportWork
    {
        public string directory, summaryJson, text, timing, junit;
        public FlowReportArtifact[] children;
    }

    public interface IFlowSuiteReportServices
    {
        FlowSuiteReportWork PrepareSuiteReport(FlowStepSuiteRun run, IFlowPersistenceCodec codec);
        FlowReportArtifact[] CompleteSuiteReport(FlowSuiteReportWork work, string projectRoot, CancellationToken cancellation, Action checkDeadline = null);
        string ExportSuiteText(FlowStepSuiteRun run);
        string ExportSuiteTiming(FlowStepSuiteRun run);
        string ExportSuiteJUnit(FlowStepSuiteRun run);
    }

    public sealed class FlowSuiteOutcomeProjection
    {
        public string AcceptanceSnapshotOutcome { get; }
        public string BusinessOutcome { get; }
        public string CleanupOutcome { get; }
        public string EvidenceOutcome { get; }
        public FlowSuiteOutcomeProjection(string acceptanceSnapshotOutcome, string businessOutcome, string cleanupOutcome, string evidenceOutcome)
        {
            AcceptanceSnapshotOutcome = acceptanceSnapshotOutcome; BusinessOutcome = businessOutcome;
            CleanupOutcome = cleanupOutcome; EvidenceOutcome = evidenceOutcome;
        }
    }

    public interface IFlowOutcomeServices
    {
        string ProjectBusinessOutcome(FlowStepRun run);
        string ProjectCompletedBusinessOutcome(FlowStepRun run);
        string ProjectSuiteBusinessOutcome(FlowStepSuiteRun suite);
        FlowSuiteOutcomeProjection ProjectSuiteOutcomes(FlowStepSuiteRun suite);
    }
}
