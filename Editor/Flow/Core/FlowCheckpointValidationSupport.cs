using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Structural evidence only. A valid graph never grants execution or Restore permission.
    /// The caller must log original failures through its diagnostics sink before converting them to status.</summary>
    public sealed class FlowCheckpointValidationResult
    {
        public bool StructurallyValid { get; }
        public IReadOnlyList<FlowCompileDiagnostic> Diagnostics { get; }
        public IReadOnlyList<string> UnsupportedReasons { get; }
        /// <summary>Original validation failure for the caller's diagnostics sink; never a storage DTO field.</summary>
        public Exception Exception { get; }
        internal FlowCheckpointValidationResult(bool valid, IEnumerable<FlowCompileDiagnostic> diagnostics,
            IEnumerable<string> unsupported, Exception exception = null)
        {
            StructurallyValid = valid;
            Diagnostics = Array.AsReadOnly(diagnostics.ToArray());
            UnsupportedReasons = Array.AsReadOnly(unsupported.Distinct(StringComparer.Ordinal).ToArray());
            Exception = exception;
        }
    }

    internal sealed class FlowCheckpointValidationException : Exception
    {
        internal string Code { get; }
        internal string Path { get; }
        internal FlowCheckpointValidationException(string code, string path, string message, Exception inner = null) : base(message, inner)
        { Code = code; Path = path; }
    }

    internal static class FlowCheckpointChecks
    {
        internal static void Require(bool condition, string code, string path, string message)
        { if (!condition) throw new FlowCheckpointValidationException(code, path, message); }
        internal static bool Same(string a, string b) => string.Equals(a, b, StringComparison.Ordinal);
    }

    internal sealed class FlowCheckpointHeaderBinding
    {
        internal FlowCaseSelection Selection { get; }
        internal FlowCase Case { get; }
        internal FlowCheckpointHeaderBinding(FlowCaseSelection selection, FlowCase definition)
        { Selection = selection; Case = definition; }
    }

    internal sealed class FlowCheckpointNodeBinding
    {
        internal FlowNode Node { get; }
        internal string Phase { get; }
        internal string ParentNodeId { get; }
        internal IReadOnlyList<string> LoopNodeIds { get; }
        internal FlowCheckpointNodeBinding(FlowNode node, string phase, string parentNodeId,
            IEnumerable<string> loopNodeIds)
        {
            Node = node; Phase = phase; ParentNodeId = parentNodeId;
            LoopNodeIds = Array.AsReadOnly(loopNodeIds.ToArray());
        }
    }

    // Detached, call-local indexes only; no copied action outcomes or mutable execution authority.
    internal sealed class FlowCheckpointBinding
    {
        internal FlowSuiteCheckpointV2 Envelope { get; }
        internal FlowPlan Plan { get; }
        internal FlowCaseSelection Selection { get; }
        internal FlowCase Case { get; }
        internal FlowControlState Control { get; }
        internal IReadOnlyDictionary<string, FlowCheckpointNodeBinding> Nodes { get; }
        internal IReadOnlyDictionary<string, FlowOccurrenceCheckpoint> Occurrences { get; }
        internal FlowCheckpointBinding(FlowSuiteCheckpointV2 envelope, FlowPlan plan, FlowCaseSelection selection,
            FlowCase definition, FlowControlState control, IReadOnlyDictionary<string, FlowCheckpointNodeBinding> nodes,
            IReadOnlyDictionary<string, FlowOccurrenceCheckpoint> occurrences)
        {
            Envelope = envelope; Plan = plan; Selection = selection; Case = definition; Control = control;
            Nodes = nodes; Occurrences = occurrences;
        }
    }
}
