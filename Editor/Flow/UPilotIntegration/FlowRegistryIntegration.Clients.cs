using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine.UIElements;
namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration : IFlowStepServices, IFlowPublicClientServices
    {
        public void RequireMainThread() => FlowExecutionService.RequireMainThread();
        public void SaveCheckpoint(string runId, string instanceId, string checkpointJson) => FlowExecutionService.SaveCheckpoint(runId, instanceId, checkpointJson);
        public void SaveSharedValue(string runId, string instanceId, string key, string valueJson) => FlowExecutionService.SaveSharedValue(runId, instanceId, key, valueJson);
        public void PublishOutput(string runId, string instanceId, string key, string valueJson) => FlowExecutionService.PublishOutput(runId, instanceId, key, valueJson);
        public void RegisterArtifact(string runId, string instanceId, string kind, string path) => FlowExecutionService.RegisterArtifact(runId, instanceId, kind, path);
        public string WriteTextArtifact(string runId, string instanceId, string kind, string fileName, string content) => FlowExecutionService.WriteTextArtifact(runId, instanceId, kind, fileName, content);
        public string WriteJsonArtifact(string runId, string instanceId, string kind, string fileName, string rawJson) => FlowExecutionService.WriteJsonArtifact(runId, instanceId, kind, fileName, rawJson);
        public string BeginSnapshotJson(string runId, string instanceId, string evidenceKey, string arguments) => FlowExecutionService.BeginSnapshotJson(runId, instanceId, evidenceKey, arguments);
        public string PollSnapshotJson(string runId, string instanceId, string evidenceKey) => FlowExecutionService.PollSnapshotJson(runId, instanceId, evidenceKey);
        public string CancelSnapshotJson(string runId, string instanceId, string evidenceKey) => FlowExecutionService.CancelSnapshotJson(runId, instanceId, evidenceKey);
        public string SnapshotErrorJson(string runId, string instanceId, string evidenceKey) => FlowExecutionService.SnapshotErrorJson(runId, instanceId, evidenceKey);
        public CodingRiver.UPilot.Flow.FlowPhaseRequestReceipt RequestPhase(string runId, string instanceId, CodingRiver.UPilot.Flow.FlowPhaseRequest request) => FlowExecutionService.RequestPhase(runId, instanceId, request);
        public CodingRiver.UPilot.Flow.FlowResourceRequestReceipt RequestResource(string runId, string instanceId, CodingRiver.UPilot.Flow.FlowNativeResourceKind kind, string key, string payloadJson) => FlowExecutionService.RequestResource(runId, instanceId, kind, key, payloadJson);
        public CodingRiver.UPilot.Flow.FlowResourceRequestReceipt RequestResourceOperation(string runId, string instanceId, string resourceId, CodingRiver.UPilot.Flow.FlowNativeResourceOperation operation) => FlowExecutionService.RequestResourceOperation(runId, instanceId, resourceId, operation);
        public CodingRiver.UPilot.Flow.FlowNativeResourceObservation ObserveResource(string runId, string instanceId, string resourceId) => FlowExecutionService.ObserveResource(runId, instanceId, resourceId);
        public void StartRunCapture(string runId, string instanceId) => FlowExecutionService.StartRunCapture(runId, instanceId);
        public void ObserveRunCapture(string runId, string instanceId) => FlowExecutionService.ObserveRunCapture(runId, instanceId);
        public void RequireOriginalFlowCleanup(string runId, string instanceId, string serviceLifetime) => FlowExecutionService.RequireOriginalFlowCleanup(runId, instanceId, serviceLifetime);
        public UnityEditor.EditorWindow ResolveReadyFlowUiHost(string runId, string instanceId, string contextJson) => FlowExecutionService.ResolveReadyFlowUiHost(runId, instanceId, contextJson);
        public VisualElement ResolveReadyFlowUiRoot(string runId, string instanceId, string contextJson) => FlowExecutionService.ResolveReadyFlowUiRoot(runId, instanceId, contextJson);
        public IFlowNativeActionBinding<VisualElement> BindReadyFlowUiAction(string runId, string instanceId, string contextJson, string action, string argumentsJson, Action checkOriginalOwner) => FlowExecutionService.BindReadyFlowUiAction(runId, instanceId, contextJson, action, argumentsJson, checkOriginalOwner);
        public string CheckCurrentStepAdmission(FlowStepMetadata metadata) => FlowExecutionService.CheckCurrentStepAdmission(metadata);
        public bool IsAcceptedCallback => FlowExecutionService.IsAcceptedCallback;
        public long CallbackExecutionDeadlineUtcMs => FlowExecutionService.CallbackExecutionDeadlineUtcMs;
        public string CallbackOperationId => FlowExecutionService.CallbackOperationId;
        public string CurrentFlowServiceLifetime => FlowExecutionService.CurrentFlowServiceLifetime;
        public string CatalogJson() => FlowExecutionService.CatalogJson();
        public string ValidateFlowJson(string planJson) => FlowExecutionService.ValidateFlowJson(planJson);
        public string AdmissionFlowJson(string planJson, string expectedPlanHash, string hashFormat) => FlowExecutionService.AdmissionFlowJson(planJson, expectedPlanHash, hashFormat);
        public string StartFlowJson(string operationId, string planJson, string expectedPlanHash, string hashFormat) => FlowExecutionService.StartFlowJson(operationId, planJson, expectedPlanHash, hashFormat);
        public string FlowStateJson(string runId, string operationId) => FlowExecutionService.FlowStateJson(runId, operationId);
        public string CancelFlowJson(string runId, string operationId) => FlowExecutionService.CancelFlowJson(runId, operationId);
        public string FlowArtifactsJson(string runId, string operationId) => FlowExecutionService.FlowArtifactsJson(runId, operationId);
        public Task<string> ImportFlowYamlPlanJsonAsync(string requestJson, CancellationToken cancellationToken = default) => FlowExecutionService.ImportFlowYamlPlanJsonAsync(requestJson, cancellationToken);
        public Task<string> RunFlowPlanJsonAsync(string planJson, CancellationToken cancellationToken = default, Action<string> stateObserved = null, string initialControl = "", Action beforeStart = null) => FlowExecutionService.RunFlowPlanJsonAsync(planJson, cancellationToken, stateObserved, initialControl, beforeStart);
        public Task<string> RunFlowYamlPlanJsonAsync(string importRequestJson, CancellationToken cancellationToken = default, Action<string> stateObserved = null, string initialControl = "", Action<string> importObserved = null, Action beforeStart = null) => FlowExecutionService.RunFlowYamlPlanJsonAsync(importRequestJson, cancellationToken, stateObserved, initialControl, importObserved, beforeStart);
        public IFlowContinuationClient CreateFlowContinuationClient(string operationId, string planJson, string expectedPlanHash, string hashFormat) => FlowExecutionService.CreateFlowContinuationClient(operationId, planJson, expectedPlanHash, hashFormat);
        public string StartControlledFlowJson(string operationId, string planJson, string expectedPlanHash, string hashFormat, string initialCommandId, string initialControl) => FlowExecutionService.StartControlledFlowJson(operationId, planJson, expectedPlanHash, hashFormat, initialCommandId, initialControl);
        public string ControlFlowJson(string runId, string operationId, string commandId, string command) => FlowExecutionService.ControlFlowJson(runId, operationId, commandId, command);
        public string FlowControlStateJson(string runId, string operationId) => FlowExecutionService.FlowControlStateJson(runId, operationId);
        public void RequireOriginalNativeContinuation(FlowCommittedPhase phase, string serviceLifetime)
        {
            FlowExecutionService.RequireMainThread();
            if (phase == null || !FlowExecutionService.IsAcceptedCallback)
                throw new InvalidOperationException("FLOW_COMMITTED_PHASE_MISMATCH");
            var lifecycle = UPilotMcpServerManager.Instance.LifecycleSnapshot;
            if (!lifecycle.IsReady || lifecycle.ServiceLifetime != serviceLifetime)
                throw new InvalidOperationException("FLOW_SERVICE_LIFETIME_CHANGED");
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= phase.DeadlineUtcMs)
                throw new InvalidOperationException("FLOW_ORIGINAL_PHASE_DEADLINE_EXPIRED");
            UPilotEditorAutomationService.RequireMutationAllowed();
        }
        public void ValidateSnapshotRequest(string arguments) => FlowSnapshotEvidence.Parse(arguments);
        public void ValidateUnityTestRequest(string arguments) => FlowUnityNativeResources.ParseUnityTestRequest(arguments);
    }
}
