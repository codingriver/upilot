using System;

namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    public sealed class FlowSourceValidationRequest
    {
        public string sourceFormat;
        public string sourcePath;
        public string sourceText;
        // Missing/null means the document's selection; an explicit empty list is an error.
        public string[] selectionIds;
    }

    [Serializable]
    public class FlowSourceDiagnostic
    {
        public string code, path, message, severity;
        public string stage, sourcePath, caseId, selectionId, nodeId, stepId, argumentPath, valueOrigin;
        // Zero means unavailable, never a guessed source coordinate.
        public int line, column;
    }

    [Serializable]
    public sealed class FlowSourceValidationResult
    {
        // Presentation reuses the compiler's immutable result; never serialize a second plan authority.
        [NonSerialized] public FlowPlan compiledPlan;
        public string contract = "upilot.flow.validation/1";
        public bool ok, started, argumentsComplete, executionSupported;
        public string sourcePath, sourceSha256, authoredPlanJson, planHash, hashFormat, executionRejectionCode;
        // Exact normalized data inventory; unlike selection.inputs, concise YAML retains row values here.
        public string sourceDataSha256;
        public FlowSourceDocumentSummary document;
        public FlowSourceDiagnostic[] diagnostics = Array.Empty<FlowSourceDiagnostic>();
        public FlowDeferredArgumentCheck[] deferredChecks = Array.Empty<FlowDeferredArgumentCheck>();
    }

    [Serializable]
    public sealed class FlowSourceDocumentSummary
    {
        public string name;
        public string subtitle;
        [System.Runtime.Serialization.OptionalField] public string suiteGroup;
        public string[] caseIds = Array.Empty<string>();
        public FlowSourcePreviewCase[] cases = Array.Empty<FlowSourcePreviewCase>();
        public FlowSourceSelectionSummary[] selection = Array.Empty<FlowSourceSelectionSummary>();
    }

    [Serializable]
    public sealed class FlowSourceSelectionSummary
    {
        public string selectionId, caseId, inputsJson, subtitle;
        // Presentation identity only. Invalid or duplicate author IDs must not hide catalog rows.
        public string catalogKey, caseKey;
        public int sourceIndex, tier;
    }
}
