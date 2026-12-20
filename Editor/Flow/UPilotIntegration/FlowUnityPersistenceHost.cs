using System;
using System.IO;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Original JsonUtility field order/projections and SessionState facts; no persistence policy.</summary>
    internal sealed class FlowUnityPersistenceHost : IFlowRunStoreHost
    {
        internal static readonly FlowUnityPersistenceHost Instance = new();
        public string EditorIdentity
        {
            get
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                return process.Id + ":" + process.StartTime.ToUniversalTime().Ticks;
            }
        }
        public string GetSessionString(string key, string defaultValue) => SessionState.GetString(key, defaultValue);
        public void SetSessionString(string key, string value) => SessionState.SetString(key, value);
        public void EraseSessionString(string key) => SessionState.EraseString(key);
        public string SerializePlanHashProjection(FlowStepPlan value, int gizmosPolicyVersion)
        {
            var plan = FlowJson.Copy(value);
            string json = JsonUtility.ToJson(plan);
            if (gizmosPolicyVersion != 1) throw new InvalidDataException("STEP_GIZMOS_POLICY_UNSUPPORTED");
            return json;
        }
        public string SerializeStepRun(FlowStepRun value, bool pretty) => JsonUtility.ToJson(FlowJson.Copy(value), pretty);
        public FlowStepRun DeserializeStepRun(string json) => FlowJson.Copy(JsonUtility.FromJson<FlowStepRun>(json));
        public string SerializeSuiteRun(FlowStepSuiteRun value, bool pretty) => JsonUtility.ToJson(FlowJson.Copy(value), pretty);
        public FlowStepSuiteRun DeserializeSuiteRun(string json) => FlowJson.Copy(JsonUtility.FromJson<FlowStepSuiteRun>(json));
        public string SerializeSuiteEnvelope(FlowSuiteRunEnvelope value, bool pretty) => JsonUtility.ToJson(FlowJson.Copy(value), pretty);
        public FlowSuiteRunEnvelope DeserializeSuiteEnvelope(string json) => FlowJson.Copy(JsonUtility.FromJson<FlowSuiteRunEnvelope>(json));
        public string SerializeSuitePlan(FlowStepSuitePlan value, bool pretty) => JsonUtility.ToJson(FlowJson.Copy(value), pretty);
        public string SerializeSuiteRequest(FlowStepSuiteRequest value) => JsonUtility.ToJson(FlowJson.Copy(value));
        public string SerializeAcceptance(FlowStepSuiteAcceptanceSnapshot value) => JsonUtility.ToJson(FlowJson.Copy(value));
        public string SerializeMetadata(FlowStepMetadata value) => JsonUtility.ToJson(FlowJson.Copy(value));
        public FlowStepMetadata DeserializeMetadata(string json) => FlowJson.Copy(JsonUtility.FromJson<FlowStepMetadata>(json));
    }

}
