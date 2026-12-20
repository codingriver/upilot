using System;
using System.Linq;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("UPilot.Flow.Steps.Editor")]
[assembly: InternalsVisibleTo("UPilot.MonoHook.Tracing.Mcp.Editor")]

namespace CodingRiver.UPilot.Flow
{
    // Optional Tracer supplies this port. Flow owns resource dispatch, not the patch implementation.
    internal static class FlowMethodTimingBackend
    {
        internal static IFlowMethodTimingBackend Current { get; private set; }
        internal static void Register(IFlowMethodTimingBackend backend)
        {
            if (Current != null) throw new InvalidOperationException("FLOW_METHOD_TIMING_BACKEND_DUPLICATE");
            Current = backend ?? throw new ArgumentNullException(nameof(backend));
        }
        internal static IFlowMethodTimingBackend Require() => Current ?? throw new FlowStepException(
            "FLOW_METHOD_TIMING_BACKEND_UNAVAILABLE", "当前 Editor 未加载 UPilot Tracer 方法计时后端。");
    }

    internal interface IFlowMethodTimingBackend
    {
        IFlowMethodTimingBinding Prepare(FlowMethodTimingSpec spec);
        IFlowMethodTimingBinding PrepareTrace(string target);
        TraceTargetCheck CheckTrace(string target);
    }

    internal interface IFlowMethodTimingBinding
    {
        string Identity { get; }
        int RequiredCount { get; }
        IFlowMethodTimingLease Reserve(string runId, string resourceId);
    }

    internal interface IFlowMethodTimingLease
    {
        int InstalledMethodCount { get; }
        long TraceCount(out string coverage);
        void Install(Action checkOriginalOwner);
        void Disarm();
        void Release();
        string FreezeReport(out int sampleCount, out string samplingStatus);
    }

    internal sealed class FlowMethodTimingSpec
    {
        internal sealed class Method
        {
            internal string Id, TypeName, MethodName;
            internal string[] ParameterTypeNames;
        }

        internal bool CountOnly;
        internal Method[] Methods;
        internal int RootIndex, MaxSamples;
        internal string WindowHandle;
        internal static FlowArgumentSchema Schema() => new FlowArgumentSchema()
            .ObjectArray("methods", new FlowArgumentSchema()
                .String("id", required: true, minLength: 1, maxLength: 64)
                .String("typeName", required: true, minLength: 1, maxLength: 384)
                .String("methodName", required: true, minLength: 1, maxLength: 128)
                .StringArray("parameterTypeNames", maxItems: 16, required: true), 1, 8, required: true)
            .String("rootId", minLength: 1, maxLength: 64)
            .String("windowHandle", minLength: 1, maxLength: 256)
            .Integer("maxSamples", defaultValue: 2048, min: 1, max: 8192);

        internal static FlowMethodTimingSpec Read(FlowJsonValue args)
        {
            var methods = args.Property("methods").Items.Select(item => new Method {
                Id = item.String("id"), TypeName = item.String("typeName"), MethodName = item.String("methodName"),
                ParameterTypeNames = item.Property("parameterTypeNames").Items.Select(value => value.String()).ToArray()
            }).ToArray();
            if (methods.Any(item => string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.MethodName)
                || !item.TypeName.Contains(",") || item.ParameterTypeNames.Any(string.IsNullOrWhiteSpace))
                || methods.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != methods.Length)
                throw new FormatException("methods 要求唯一 ID、程序集限定类型名和精确方法签名。");
            string root = args.String("rootId"), window = args.String("windowHandle");
            int index = root.Length == 0 ? -1 : Array.FindIndex(methods, item => item.Id == root);
            if (root.Length > 0 && index < 0 || window.Length > 0 && index < 0)
                throw new FormatException("rootId 必须指向 methods 中的项；windowHandle 必须搭配根方法。");
            return new FlowMethodTimingSpec { Methods = methods, RootIndex = index, WindowHandle = window,
                MaxSamples = (int)args.Integer("maxSamples", 2048) };
        }
    }
}
