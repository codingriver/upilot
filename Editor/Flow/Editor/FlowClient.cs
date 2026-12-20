using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine.UIElements;
namespace CodingRiver.UPilot.Flow
{
    public interface IFlowPublicClientServices
    {
        string CatalogJson();
        string ValidateFlowJson(string planJson);
        string AdmissionFlowJson(string planJson, string expectedPlanHash, string hashFormat);
        string StartFlowJson(string operationId, string planJson, string expectedPlanHash, string hashFormat);
        string FlowStateJson(string runId, string operationId);
        string CancelFlowJson(string runId, string operationId);
        string FlowArtifactsJson(string runId, string operationId);
        Task<string> ImportFlowYamlPlanJsonAsync(string requestJson, CancellationToken cancellationToken = default);
        Task<string> RunFlowPlanJsonAsync(string planJson, CancellationToken cancellationToken = default, Action<string> stateObserved = null, string initialControl = "", Action beforeStart = null);
        Task<string> RunFlowYamlPlanJsonAsync(string importRequestJson, CancellationToken cancellationToken = default, Action<string> stateObserved = null, string initialControl = "", Action<string> importObserved = null, Action beforeStart = null);
        IFlowContinuationClient CreateFlowContinuationClient(string operationId, string planJson, string expectedPlanHash, string hashFormat);
        string StartControlledFlowJson(string operationId, string planJson, string expectedPlanHash, string hashFormat, string initialCommandId, string initialControl);
        string ControlFlowJson(string runId, string operationId, string commandId, string command);
        string FlowControlStateJson(string runId, string operationId);
    }
    /// <summary>Ordinary complete-plan client. Import never starts, Start is never replayed.</summary>
    public static class FlowClient
    {
        private static IFlowPublicClientServices Service => FlowServiceBinding.RequireService<IFlowPublicClientServices>();
        public static string CatalogJson() => Service.CatalogJson();
        public static string ValidateFlowJson(string planJson) => Service.ValidateFlowJson(planJson);
        public static string AdmissionFlowJson(string planJson, string expectedPlanHash, string hashFormat) => Service.AdmissionFlowJson(planJson, expectedPlanHash, hashFormat);
        public static string StartFlowJson(string operationId, string planJson, string expectedPlanHash, string hashFormat) => Service.StartFlowJson(operationId, planJson, expectedPlanHash, hashFormat);
        public static string FlowStateJson(string runId, string operationId) => Service.FlowStateJson(runId, operationId);
        public static string CancelFlowJson(string runId, string operationId) => Service.CancelFlowJson(runId, operationId);
        public static string FlowArtifactsJson(string runId, string operationId) => Service.FlowArtifactsJson(runId, operationId);
        public static Task<string> ImportFlowYamlPlanJsonAsync(string requestJson, CancellationToken cancellationToken = default) => Service.ImportFlowYamlPlanJsonAsync(requestJson, cancellationToken);
        public static Task<string> RunFlowPlanJsonAsync(string planJson, CancellationToken cancellationToken = default, Action<string> stateObserved = null, string initialControl = "", Action beforeStart = null) => Service.RunFlowPlanJsonAsync(planJson, cancellationToken, stateObserved, initialControl, beforeStart);
        public static Task<string> RunFlowYamlPlanJsonAsync(string importRequestJson, CancellationToken cancellationToken = default, Action<string> stateObserved = null, string initialControl = "", Action<string> importObserved = null, Action beforeStart = null) => Service.RunFlowYamlPlanJsonAsync(importRequestJson, cancellationToken, stateObserved, initialControl, importObserved, beforeStart);
        public static IFlowContinuationClient CreateFlowContinuationClient(string operationId, string planJson, string expectedPlanHash, string hashFormat) => Service.CreateFlowContinuationClient(operationId, planJson, expectedPlanHash, hashFormat);
        public static string StartControlledFlowJson(string operationId, string planJson, string expectedPlanHash, string hashFormat, string initialCommandId, string initialControl) => Service.StartControlledFlowJson(operationId, planJson, expectedPlanHash, hashFormat, initialCommandId, initialControl);
        public static string ControlFlowJson(string runId, string operationId, string commandId, string command) => Service.ControlFlowJson(runId, operationId, commandId, command);
        public static string FlowControlStateJson(string runId, string operationId) => Service.FlowControlStateJson(runId, operationId);
    }
}
