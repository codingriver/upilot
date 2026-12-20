using System;
using System.Reflection;
using UnityEngine;
namespace CodingRiver.UPilot.Flow
{
    internal static class FlowJson
    {
        internal static T Copy<T>(T value)
        {
            if ((object)value == null) return default;
            // Selection nulls mean "not supplied"; JsonUtility materializes them as empty arrays/objects.
            // Keep the existing wire normalization for other DTOs, including legacy Step metadata.
            if (value is FlowStepSuiteRequest || value is FlowSelectionRequest)
                return FlowServiceBinding.PersistenceServices.Copy(value, FlowDtoPolicy.Instance);
            return JsonUtility.FromJson<T>(JsonUtility.ToJson(value));
        }
        internal static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        internal static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }

    // Shared DTO-only traversal policy for authoring requests and persistence projections.
    internal sealed class FlowDtoPolicy : IFlowDtoGraphPolicy
    {
        internal static readonly FlowDtoPolicy Instance = new();
        public bool IsDtoType(Type type) => !typeof(UnityEngine.Object).IsAssignableFrom(type)
            && type.Namespace == typeof(FlowStepSuiteRun).Namespace && type.IsSerializable;
        public bool IncludesField(FieldInfo field) => field.IsPublic || field.IsDefined(typeof(SerializeField), false);
    }
}
