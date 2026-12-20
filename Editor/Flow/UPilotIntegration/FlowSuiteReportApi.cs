using System;
using System.Linq;
using System.Threading;
using CodingRiver.UPilot.Flow;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Compatibility projection to the one Core Suite report implementation.</summary>
    internal static class FlowSuiteReportApi
    {
        internal sealed class Work
        {
            internal readonly FlowSuiteReportWork core;
            internal Work(FlowSuiteReportWork value) { core = value; }
        }
        private static IFlowSuiteReportServices Services => FlowServiceBinding.RequireService<IFlowSuiteReportServices>();
        internal static Work Prepare(FlowStepSuiteRun run) => new(Services.PrepareSuiteReport(
            FlowJson.Copy(run), FlowUnityPersistenceHost.Instance));
        internal static FlowReportArtifact[] Complete(Work work, string projectRoot, CancellationToken cancellation, Action checkDeadline = null) =>
            Services.CompleteSuiteReport(work.core, projectRoot, cancellation, checkDeadline).Select(FlowJson.Copy).ToArray();
        internal static string Text(FlowStepSuiteRun run) => Services.ExportSuiteText(FlowJson.Copy(run));
        internal static string Timing(FlowStepSuiteRun run) => Services.ExportSuiteTiming(FlowJson.Copy(run));
        internal static string JUnit(FlowStepSuiteRun run) => Services.ExportSuiteJUnit(FlowJson.Copy(run));
    }
}
