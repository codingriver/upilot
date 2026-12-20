namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        public static string ResolveFlowReportPath(FlowReportArtifact reference) => Core.FlowReportStream.ResolvePath(reference);
        public static string ReadFlowReportRecordValue(FlowReportArtifact reference, System.Action guard) =>
            Core.FlowReportStream.ReadValue(reference, guard);
        public static string ExportFlowTimingDiagnostics(FlowReportSummary summary) => Core.FlowReportExport.TimingDiagnostics(summary);
        public static string ExportFlowPerformanceTiming(FlowPerformanceSnapshot snapshot) =>
            Core.FlowReportExport.PerformanceTiming(snapshot);

        /// <summary>Read the current owner's service lifetime; this does not admit, initialize or start Flow work.</summary>
        public static string CurrentFlowServiceLifetime
        {
            get { RequireMainThread(); return UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime; }
        }

        /// <summary>Report a presentation failure through the existing bounded diagnostic aggregator.</summary>
        public static void ReportFlowPresentationFailure(string scope, string operation, System.Exception error) =>
            CodingRiver.UPilot.Logger.ReportFailure("Flow.Presentation", operation, error, scope: scope, fingerprint: operation);

        /// <summary>Flush only the caller's presentation diagnostic scope after recovery or closure.</summary>
        public static void CloseFlowPresentationDiagnostics(string scope) => CodingRiver.UPilot.Logger.CloseDiagnostics(scope);

        /// <summary>Fresh v2 admission on the Unity main thread. This never reserves or starts work.</summary>
        public static string AdmissionFlowJson(string planJson, string expectedPlanHash, string hashFormat) =>
            RouteFlowRequestJson("admission", planJson, "", "", expectedPlanHash, hashFormat);

        /// <summary>
        /// Submit once on the Unity main thread using an authored operation ID and reviewed plan identity.
        /// A pending or unverified receipt must be observed under its original IDs, never resubmitted.
        /// </summary>
        public static string StartFlowJson(string operationId, string planJson, string expectedPlanHash, string hashFormat) =>
            RouteFlowRequestJson("start", planJson, operationId, "", expectedPlanHash, hashFormat);

        /// <summary>Observe the original run and operation on the Unity main thread.</summary>
        public static string FlowStateJson(string runId, string operationId) =>
            RouteFlowRequestJson("state", "", operationId, runId);

        /// <summary>Request cancellation of the original run on the Unity main thread.</summary>
        public static string CancelFlowJson(string runId, string operationId) =>
            RouteFlowRequestJson("cancel", "", operationId, runId);

        /// <summary>Read committed artifact projections on the Unity main thread.</summary>
        public static string FlowArtifactsJson(string runId, string operationId) =>
            RouteFlowRequestJson("artifacts", "", operationId, runId);
    }
}
