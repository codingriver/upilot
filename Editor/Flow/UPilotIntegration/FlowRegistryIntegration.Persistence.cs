using System;
using CodingRiver.UPilot.Flow.Core;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration : IFlowPersistenceServices, IFlowAcceptanceSessionServices
    {
        public string EncodeAcceptanceSession(string baseJson, FlowV2SessionFence fence) => FlowAcceptanceSessionCodec.Encode(baseJson, fence);
        public FlowV2SessionFence DecodeAcceptanceSession(string json, FlowV2SessionFence fence) => FlowAcceptanceSessionCodec.Decode(json, fence);
        public string HashText(string value) => FlowStepRunStore.HashText(value);
        public string HashStepPlan(FlowStepPlan plan, int gizmosPolicyVersion, IFlowPersistenceCodec codec) => FlowStepRunStore.Hash(plan, gizmosPolicyVersion, codec);
        public void SaveJson(string path, string json) => FlowStepRunStore.SaveJson(path, json);
        public T Copy<T>(T value, IFlowDtoGraphPolicy policy) => FlowDtoGraph.Copy(value, policy);
        public void CheckDtoGraph(object value, IFlowDtoGraphPolicy policy) => FlowDtoGraph.Check(value, policy);
    }
}
