using CodingRiver.UPilot.Flow;
namespace CodingRiver.UPilot.Flow
{
    internal static class FlowReportExportApi
    {
        internal static string Text(FlowReportSummary summary) => FlowServiceBinding.ReportServices.ExportReportText(FlowJson.Copy(summary));
        internal static string Timing(FlowReportSummary summary) => FlowServiceBinding.ReportServices.ExportReportTiming(FlowJson.Copy(summary));
    }
}
