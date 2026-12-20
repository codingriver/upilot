using System;
using System.Reflection;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Current DTO codecs cross this boundary; all persistence policy is implemented in Core.</summary>
    public interface IFlowPersistenceCodec
    {
        string SerializePlanHashProjection(FlowStepPlan value, int gizmosPolicyVersion);
        string SerializeStepRun(FlowStepRun value, bool pretty);
        FlowStepRun DeserializeStepRun(string json);
        string SerializeSuiteRun(FlowStepSuiteRun value, bool pretty);
        FlowStepSuiteRun DeserializeSuiteRun(string json);
        string SerializeSuiteEnvelope(FlowSuiteRunEnvelope value, bool pretty);
        FlowSuiteRunEnvelope DeserializeSuiteEnvelope(string json);
        string SerializeSuitePlan(FlowStepSuitePlan value, bool pretty);
        string SerializeSuiteRequest(FlowStepSuiteRequest value);
        string SerializeAcceptance(FlowStepSuiteAcceptanceSnapshot value);
        string SerializeMetadata(FlowStepMetadata value);
        FlowStepMetadata DeserializeMetadata(string json);
    }

    /// <summary>Session facts/storage only; Core constructs keys and validates original identities.</summary>
    public interface IFlowRunStoreHost : IFlowPersistenceCodec
    {
        string EditorIdentity { get; }
        string GetSessionString(string key, string defaultValue);
        void SetSessionString(string key, string value);
        void EraseSessionString(string key);
    }

    /// <summary>Enforces the plain DTO copy policy without a Unity reference in Core.</summary>
    public interface IFlowDtoGraphPolicy
    {
        bool IsDtoType(Type type);
        bool IncludesField(FieldInfo field);
    }

    public interface IFlowPersistenceServices
    {
        string HashText(string value);
        string HashStepPlan(FlowStepPlan plan, int gizmosPolicyVersion, IFlowPersistenceCodec codec);
        void SaveJson(string path, string json);
        T Copy<T>(T value, IFlowDtoGraphPolicy policy);
        void CheckDtoGraph(object value, IFlowDtoGraphPolicy policy);
    }
}
