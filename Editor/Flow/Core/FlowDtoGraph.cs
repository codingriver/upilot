using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace CodingRiver.UPilot.Flow.Core
{
    public static class FlowDtoGraph
    {
        private const int MaximumBytes = 64 * 1024 * 1024;
        private const int MaximumDepth = 64, MaximumNodes = 262144, MaximumCollection = 65536;
        // Cache immutable reflection metadata only; each traversal still evaluates its own policy and limits.
        private static readonly ConcurrentDictionary<Type, FieldInfo[]> Fields = new();
        private static FieldInfo[] GetFields(Type type) => Fields.GetOrAdd(type, value =>
            value.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance));
        // Bounded field traversal only: no JSON, IO, hashing or Unity object access.
        public static T Copy<T>(T value, IFlowDtoGraphPolicy policy) => (T)Visit(value, true, new GraphBudget(policy), 0);
        public static void Check(object value, IFlowDtoGraphPolicy policy) => Visit(value, false, new GraphBudget(policy), 0);
        private sealed class GraphBudget
        {
            internal readonly IFlowDtoGraphPolicy policy;
            internal GraphBudget(IFlowDtoGraphPolicy policy) { this.policy = policy ?? throw new ArgumentNullException(nameof(policy)); }
            internal int nodes;
            internal long characters;
            internal readonly HashSet<object> active = new(ReferenceComparer.Instance);
        }
        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            internal static readonly ReferenceComparer Instance = new();
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);
            public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
        }
        private static object Visit(object value, bool copy, GraphBudget budget, int depth)
        {
            if (++budget.nodes > MaximumNodes || depth > MaximumDepth) throw new InvalidDataException("SUITE_STORE_GRAPH_LIMIT");
            if (value == null) return null;
            var type = value.GetType();
            if (value is string text)
            {
                budget.characters += text.Length;
                if (budget.characters > MaximumBytes) throw new InvalidDataException("SUITE_STORE_SIZE_LIMIT");
                return text;
            }
            if (type.IsPrimitive || type.IsEnum || type == typeof(decimal)) return value;
            if (!budget.active.Add(value))
                throw new InvalidDataException("SUITE_STORE_NON_DTO_VALUE");
            try
            {
                if (value is Array array)
                {
                    if (array.Rank != 1 || array.Length > MaximumCollection) throw new InvalidDataException("SUITE_STORE_COLLECTION_LIMIT");
                    var result = copy ? Array.CreateInstance(type.GetElementType(), array.Length) : null;
                    for (int i = 0; i < array.Length; i++)
                    {
                        var item = Visit(array.GetValue(i), copy, budget, depth + 1);
                        if (copy) result.SetValue(item, i);
                    }
                    return copy ? result : value;
                }
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                {
                    var list = (IList)value;
                    if (list.Count > MaximumCollection) throw new InvalidDataException("SUITE_STORE_COLLECTION_LIMIT");
                    var result = copy ? (IList)Activator.CreateInstance(type) : null;
                    foreach (var item in list)
                    {
                        var cloned = Visit(item, copy, budget, depth + 1);
                        if (copy) result.Add(cloned);
                    }
                    return copy ? result : value;
                }
                if (!budget.policy.IsDtoType(type))
                    throw new InvalidDataException("SUITE_STORE_NON_DTO_VALUE");
                var clone = copy ? Activator.CreateInstance(type, true) : null;
                foreach (var field in GetFields(type))
                {
                    if (field.IsNotSerialized || !budget.policy.IncludesField(field)) continue;
                    var fieldValue = Visit(field.GetValue(value), copy, budget, depth + 1);
                    if (copy) field.SetValue(clone, fieldValue);
                }
                return copy ? clone : value;
            }
            finally { budget.active.Remove(value); }
        }
    }

    // Closed package assembly and namespace, public fields only; no project-defined or Unity objects.
    internal sealed class FlowPersistenceDtoPolicy : IFlowDtoGraphPolicy
    {
        internal static readonly FlowPersistenceDtoPolicy Instance = new();
        public bool IsDtoType(Type type) => type.Assembly == typeof(FlowStepRun).Assembly
            && type.Namespace == typeof(FlowStepRun).Namespace && type.IsSerializable;
        public bool IncludesField(FieldInfo field) => field.IsPublic;
    }
}
