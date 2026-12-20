using System;

namespace CodingRiver.UPilot.Flow
{
    // Immutable pair: worker-side authoring never touches a Unity ScriptableSingleton.
    internal sealed class FlowFieldLimits
    {
        internal const int Inherit = int.MinValue, DefaultString = 1024, DefaultItems = 32;
        internal static readonly FlowFieldLimits Legacy = new(128, DefaultItems);
        private static volatile FlowFieldLimits _project = new(DefaultString, DefaultItems);
        [ThreadStatic] private static FlowFieldLimits _scope;
        internal static FlowFieldLimits Current => _scope ?? _project;
        internal readonly int StringLength, ArrayItems;
        internal FlowFieldLimits(int length, int items)
        {
            if (length < 1 || items < 1) throw new ArgumentOutOfRangeException();
            StringLength = length; ArrayItems = items;
        }
        internal bool Matches(int length, int items) => StringLength == length && ArrayItems == items;
        internal static void SetProject(int length, int items)
        { if (!_project.Matches(length, items)) _project = new FlowFieldLimits(length, items); }
        internal static FlowFieldLimits From(FlowStepMetadata metadata) => metadata?.defaultStringLength > 0
            ? new FlowFieldLimits(metadata.defaultStringLength, metadata.defaultArrayItems) : Legacy;
        internal Scope Enter() => new Scope(this);
        internal readonly struct Scope : IDisposable
        {
            private readonly FlowFieldLimits _previous;
            internal Scope(FlowFieldLimits limits) { _previous = _scope; _scope = limits; }
            public void Dispose() => _scope = _previous;
        }
    }

    // Reader budgets are live project preferences, independent of the scoped field schema above.
    internal sealed class FlowInputJsonLimits
    {
        internal const int DefaultLength = 16384, DefaultDepth = 16;
        private static volatile FlowInputJsonLimits _current = new(DefaultLength, DefaultDepth);
        internal static FlowInputJsonLimits Current => _current;
        internal readonly int Length, Depth;
        private FlowInputJsonLimits(int length, int depth) { Length = length; Depth = depth; }

        internal static void SetProject(int length, int depth)
        {
            if (length < 2 || depth < 1) throw new ArgumentOutOfRangeException();
            var current = _current;
            if (current.Length != length || current.Depth != depth) _current = new FlowInputJsonLimits(length, depth);
        }

        internal static void Resolve(ref int length, ref int depth)
        {
            var current = _current;
            if (length == FlowFieldLimits.Inherit) length = current.Length;
            if (depth == FlowFieldLimits.Inherit) depth = current.Depth;
            if (length < 2 || depth < 1) throw new ArgumentOutOfRangeException();
        }
    }

    // Unity host can rediscover the same implementations using the accepted project's limits after Reload.
    internal interface IFlowFieldLimitRegistryHost
    {
        IFlowStepRegistry RegistryFor(FlowFieldLimits limits);
    }
}
