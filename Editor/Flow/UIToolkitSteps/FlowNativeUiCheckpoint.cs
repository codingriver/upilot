using System;
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    internal static class FlowNativeUiCheckpoint
    {
        [Serializable] private sealed class Receipt
        {
            public string contract = "upilot.flow.native-ui-action/1", bindingToken, childRunId, instanceId,
                operationId, ticketId, driver, nativeReceiptJson;
            public int nativeCallsCompleted;
            public bool nativeEffectDispatched, readbackVerified, mutationUnverified;
        }
        internal static string Write(IFlowNativeActionBinding<VisualElement> binding, FlowCommittedPhase phase, string token) =>
            JsonUtility.ToJson(new Receipt { bindingToken = token, childRunId = phase.RunId, instanceId = phase.InstanceId,
                operationId = phase.OperationId, ticketId = phase.TicketId, driver = binding.DriverName,
                nativeReceiptJson = binding.ReceiptJson, nativeCallsCompleted = binding.CompletedCalls,
                nativeEffectDispatched = binding.Dispatched, readbackVerified = binding.ReadbackVerified,
                mutationUnverified = binding.MutationUnverified });
    }
}
