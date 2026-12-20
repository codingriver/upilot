using System;
using System.Threading;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration : IFlowSuiteReportServices, IFlowOutcomeServices
    {
        public FlowSuiteReportWork PrepareSuiteReport(FlowStepSuiteRun run, IFlowPersistenceCodec codec) => FlowSuiteReport.Prepare(run, codec);
        public FlowReportArtifact[] CompleteSuiteReport(FlowSuiteReportWork work, string projectRoot, CancellationToken cancellation, Action checkDeadline = null) =>
            FlowSuiteReport.Complete(work, projectRoot, cancellation, checkDeadline);
        public string ExportSuiteText(FlowStepSuiteRun run) => FlowSuiteReport.Text(run);
        public string ExportSuiteTiming(FlowStepSuiteRun run) => FlowSuiteReport.Timing(run);
        public string ExportSuiteJUnit(FlowStepSuiteRun run) => FlowSuiteReport.JUnit(run);
        public string ProjectBusinessOutcome(FlowStepRun run) => FlowOutcomes.ProjectBusinessOutcome(run);
        public string ProjectCompletedBusinessOutcome(FlowStepRun run) => FlowOutcomes.ProjectCompletedBusinessOutcome(run);
        public string ProjectSuiteBusinessOutcome(FlowStepSuiteRun suite) => FlowOutcomes.ProjectSuiteBusinessOutcome(suite);
        public FlowSuiteOutcomeProjection ProjectSuiteOutcomes(FlowStepSuiteRun suite)
        {
            FlowOutcomes.StampSuiteOutcomes(suite);
            return new FlowSuiteOutcomeProjection(suite.acceptanceSnapshotOutcome, suite.businessOutcome, suite.cleanupOutcome, suite.evidenceOutcome);
        }
    }
}
