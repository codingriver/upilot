using System;
using CodingRiver.UPilot.Flow;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        /// <summary>Only accepted original callbacks can read a Ready parent's current exact fixture credentials.</summary>
        public static VisualElement ResolveReadyFlowUiRoot(string runId, string instanceId, string contextJson)
        {
            var credential = ReadyFlowUiCredentials(runId, instanceId, contextJson);
            return s_executor.ResolveReadyUiRoot(credential.ParentRunId, credential.ActivationId, credential.HostFactsJson, credential.UiFactsJson);
        }
        /// <summary>Reads the same original retained Host lease; it never discovers or focuses an EditorWindow.</summary>
        public static UnityEditor.EditorWindow ResolveReadyFlowUiHost(string runId, string instanceId, string contextJson)
        {
            var credential = ReadyFlowUiCredentials(runId, instanceId, contextJson);
            return s_executor.ResolveReadyUiHost(credential.ParentRunId, credential.ActivationId, credential.HostFactsJson, credential.UiFactsJson);
        }
        internal static IFlowNativeActionBinding<VisualElement> BindReadyFlowUiAction(string runId, string instanceId,
            string contextJson, string action, string argumentsJson, Action checkOriginalOwner)
        {
            var credential = ReadyFlowUiCredentials(runId, instanceId, contextJson);
            return s_executor.BindReadyUiAction(credential.ParentRunId, credential.ActivationId,
                credential.HostFactsJson, credential.UiFactsJson, action, argumentsJson, checkOriginalOwner);
        }
        private static (string ParentRunId, string ActivationId, string HostFactsJson, string UiFactsJson) ReadyFlowUiCredentials(
            string runId, string instanceId, string contextJson)
        {
            RequireMainThread();
            if (!IsAcceptedCallback || s_executor == null || !ReferenceEquals(s_callback.Executor, s_executor.CoreExecutor))
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_EXECUTOR_CALLBACK_REQUIRED");
            var context = FlowStepJsonCodec.ParseObject(contextJson);
            var fixture = context.Element("fixture"); FlowStepJsonCodec.RequireType(fixture, "object");
            string activation = FlowStepJsonCodec.RequiredString(fixture, "activationId");
            string hostId = FlowStepJsonCodec.RequiredString(fixture, "hostResourceId");
            string uiId = FlowStepJsonCodec.RequiredString(fixture, "uiSessionResourceId");
            var host = ObserveResource(runId, instanceId, hostId); var session = ObserveResource(runId, instanceId, uiId);
            if (host == null || session == null || host.ResourceId != hostId || session.ResourceId != uiId
                || !host.Terminal || !session.Terminal || !host.Verified || !session.Verified || !string.IsNullOrEmpty(host.ErrorCode) || !string.IsNullOrEmpty(session.ErrorCode))
                throw new InvalidOperationException("FLOW_UI_READY_FIXTURE_EVIDENCE_UNVERIFIED");
            // ObserveResource authorizes the current child callback. Native fixture leases
            // belong to its already adopted parent; an arbitrary context cannot choose that owner.
            string parentRunId = s_callback.Executor.SuiteState?.suiteRunId;
            if (string.IsNullOrWhiteSpace(parentRunId) || string.IsNullOrWhiteSpace(activation))
                throw new InvalidOperationException("FLOW_UI_ACCEPTED_PARENT_IDENTITY_REQUIRED");
            string prefix = parentRunId + "/fixture/" + activation + "/resource/";
            if (hostId != prefix + "Host/main" || uiId != prefix + "UiSession/main")
                throw new InvalidOperationException("FLOW_UI_PARENT_FIXTURE_RESOURCE_MISMATCH");
            foreach (var credential in new[] { (Json: host.FactsJson, Id: hostId), (Json: session.FactsJson, Id: uiId) })
            {
                var facts = FlowStepJsonCodec.ParseObject(credential.Json);
                if (FlowStepJsonCodec.RequiredString(facts, "runId") != parentRunId
                    || FlowStepJsonCodec.RequiredString(facts, "activationId") != activation
                    || FlowStepJsonCodec.RequiredString(facts, "resourceId") != credential.Id)
                    throw new InvalidOperationException("FLOW_UI_ACCEPTED_PARENT_CREDENTIAL_MISMATCH");
            }
            return (parentRunId, activation, host.FactsJson, session.FactsJson);
        }
    }
    internal sealed partial class FlowUnityExecutorHost
    {
        internal UnityEditor.EditorWindow ResolveReadyUiHost(string runId, string activationId, string hostFactsJson, string uiFactsJson)
        {
            RequireMainThread();
            if (!(_nativeResources is FlowUnityNativeResources native))
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_NATIVE_HOST_REQUIRED");
            return native.ResolveReadyUiHost(runId, activationId, hostFactsJson, uiFactsJson);
        }
        internal IFlowNativeActionBinding<VisualElement> BindReadyUiAction(string runId, string activationId,
            string hostFactsJson, string uiFactsJson, string action, string argumentsJson, Action checkOriginalOwner)
        {
            RequireMainThread();
            if (!(_nativeResources is FlowUnityNativeResources native))
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_NATIVE_HOST_REQUIRED");
            return native.BindReadyUiAction(runId, activationId, hostFactsJson, uiFactsJson, action, argumentsJson, checkOriginalOwner);
        }
        internal VisualElement ResolveReadyUiRoot(string runId, string activationId, string hostFactsJson, string uiFactsJson)
        {
            RequireMainThread();
            if (!(_nativeResources is FlowUnityNativeResources native))
                throw new InvalidOperationException("FLOW_UI_ORIGINAL_NATIVE_HOST_REQUIRED");
            return native.ResolveReadyUiRoot(runId, activationId, hostFactsJson, uiFactsJson);
        }
    }
}
