using System;
using System.IO;

namespace CodingRiver.UPilot.Flow.Core
{
    internal static class FlowRunStoreSerialization
    {
        internal static string Serialize<T>(T value, IFlowPersistenceCodec codec, bool pretty)
        {
            if (value is FlowStepRun step) return codec.SerializeStepRun(step, pretty);
            if (value is FlowStepSuiteRun suite) return codec.SerializeSuiteRun(suite, pretty);
            if (value is FlowSuiteRunEnvelope envelope) return codec.SerializeSuiteEnvelope(envelope, pretty);
            throw new InvalidDataException("SUITE_STORE_NON_DTO_VALUE");
        }
        internal static T Deserialize<T>(string json, IFlowPersistenceCodec codec)
        {
            if (typeof(T) == typeof(FlowStepRun)) return (T)(object)codec.DeserializeStepRun(json);
            if (typeof(T) == typeof(FlowStepSuiteRun)) return (T)(object)codec.DeserializeSuiteRun(json);
            if (typeof(T) == typeof(FlowSuiteRunEnvelope)) return (T)(object)codec.DeserializeSuiteEnvelope(json);
            throw new InvalidDataException("SUITE_STORE_NON_DTO_VALUE");
        }
    }
}
