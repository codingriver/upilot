using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine.UIElements;
namespace CodingRiver.UPilot.Flow
{
    public interface IFlowStepServices
    {
        void RequireMainThread();
        void SaveCheckpoint(string runId, string instanceId, string checkpointJson);
        void SaveSharedValue(string runId, string instanceId, string key, string valueJson);
        void PublishOutput(string runId, string instanceId, string key, string valueJson);
        void RegisterArtifact(string runId, string instanceId, string kind, string path);
        string WriteTextArtifact(string runId, string instanceId, string kind, string fileName, string content);
        string WriteJsonArtifact(string runId, string instanceId, string kind, string fileName, string rawJson);
        string BeginSnapshotJson(string runId, string instanceId, string evidenceKey, string arguments);
        string PollSnapshotJson(string runId, string instanceId, string evidenceKey);
        string CancelSnapshotJson(string runId, string instanceId, string evidenceKey);
        string SnapshotErrorJson(string runId, string instanceId, string evidenceKey);
        CodingRiver.UPilot.Flow.FlowPhaseRequestReceipt RequestPhase(string runId, string instanceId, CodingRiver.UPilot.Flow.FlowPhaseRequest request);
        CodingRiver.UPilot.Flow.FlowResourceRequestReceipt RequestResource(string runId, string instanceId, CodingRiver.UPilot.Flow.FlowNativeResourceKind kind, string key, string payloadJson);
        CodingRiver.UPilot.Flow.FlowResourceRequestReceipt RequestResourceOperation(string runId, string instanceId, string resourceId, CodingRiver.UPilot.Flow.FlowNativeResourceOperation operation);
        CodingRiver.UPilot.Flow.FlowNativeResourceObservation ObserveResource(string runId, string instanceId, string resourceId);
        void StartRunCapture(string runId, string instanceId);
        void ObserveRunCapture(string runId, string instanceId);
        void RequireOriginalFlowCleanup(string runId, string instanceId, string serviceLifetime);
        UnityEditor.EditorWindow ResolveReadyFlowUiHost(string runId, string instanceId, string contextJson);
        VisualElement ResolveReadyFlowUiRoot(string runId, string instanceId, string contextJson);
        IFlowNativeActionBinding<VisualElement> BindReadyFlowUiAction(string runId, string instanceId, string contextJson, string action, string argumentsJson, Action checkOriginalOwner);
        string CheckCurrentStepAdmission(FlowStepMetadata metadata);
        bool IsAcceptedCallback { get; }
        long CallbackExecutionDeadlineUtcMs { get; }
        string CallbackOperationId { get; }
        string CurrentFlowServiceLifetime { get; }
        void RequireOriginalNativeContinuation(FlowCommittedPhase phase, string serviceLifetime);
        void ValidateSnapshotRequest(string arguments);
        void ValidateUnityTestRequest(string arguments);
    }
    /// <summary>Ports bound to the original owner callback; never a second executor.</summary>
    public static class FlowStepServices
    {
        public static IFlowStepServices Current => FlowServiceBinding.RequireService<IFlowStepServices>();
    }
}
