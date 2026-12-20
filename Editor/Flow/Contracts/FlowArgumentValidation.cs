using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Pure validation input. Unresolved bindings override lower-priority static/default values.</summary>
    [Serializable]
    public sealed class FlowArgumentValidationRequest
    {
        public string argumentsJson = "{}";
        public string resolvedInputsJson = "{}";
        public string[] unresolvedInputNames = Array.Empty<string>();
        public bool schemaOnly;
    }

    [Serializable]
    public sealed class FlowArgumentValidationResult
    {
        public bool ok;
        public FlowDiagnostic[] diagnostics = Array.Empty<FlowDiagnostic>();
        public string[] deferredFields = Array.Empty<string>();
        // In-process evidence for the diagnostics sink; never serialized to clients.
        [NonSerialized] public Exception exception;
    }

    /// <summary>Optional framework adapter; business authors continue overriding ValidateArguments only.</summary>
    public interface IFlowEffectiveArgumentValidator
    {
        FlowArgumentValidationResult ValidateEffectiveArguments(FlowArgumentValidationRequest request);
    }

    /// <summary>The existing validation host owns creation and the read-only callback boundary.</summary>
    public interface IFlowEffectiveArgumentValidationHost
    {
        FlowArgumentValidationResult ValidateEffectiveArguments(FlowStepDescriptor descriptor,
            FlowArgumentValidationRequest request, Func<IFlowStep> createStep, out bool supported);
    }

    /// <summary>Expected parameter rejection, retaining its machine-readable code and field path.</summary>
    public sealed class FlowArgumentValidationException : FormatException, IFlowStepFailure
    {
        public string Code { get; }
        public string FieldPath { get; }
        public FlowArgumentValidationException(string code, string fieldPath, string message, Exception inner = null)
            : base(message, inner)
        { Code = code; FieldPath = fieldPath ?? ""; }
    }

    [Serializable]
    public sealed class FlowDeferredArgumentCheck
    {
        public string caseId, selectionId, nodeId, stepId;
        public string[] fields = Array.Empty<string>();
        public string reason = "output_binding";
    }
}
